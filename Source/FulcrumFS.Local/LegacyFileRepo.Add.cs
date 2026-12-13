using System.Diagnostics;
using System.Globalization;

namespace FulcrumFS;

/// <content>
/// Contains the implementation of add functionality for the file repository (main file via transaction + variants), including the recursive auto-variant
/// runner and the batch-move commit step.
/// </content>
partial class LegacyFileRepo
{
    private enum VariantAddMode
    {
        Add,
        Try,
        GetOrAdd,
    }

    private sealed class StagedNode
    {
        public required string? VariantId;
        public required IAbsoluteFilePath Path;
        public required string Extension;
        public required FileProcessingContext? Context;
        public required bool IsExisting;

        /// <summary>
        /// The variant ID of the actual on-disk data file this node resolves to (or <see cref="FileRepoPaths.MainFileName"/> for the main file). For a data
        /// node, this equals <see cref="VariantId"/> (or <c>$main</c>). For an alias node, this is inherited from the parent and identifies the data file the
        /// alias points to.
        /// </summary>
        public required string RootVariantId;

        /// <summary>
        /// The extension (with leading dot, or empty) of the actual on-disk data file this node resolves to.
        /// </summary>
        public required string RootExtension;

        /// <summary>
        /// The length of the data file this node wrote, taken from the handle that flushed it to disk, or -1 for an alias marker, a node that already existed,
        /// or before the flush.
        /// </summary>
        public long Length = -1;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Public variant-add API
    // ---------------------------------------------------------------------------------------------------------------

    /// <inheritdoc cref="AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> AddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return AddVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <summary>
    /// Adds a new file variant (and any nested auto-variants declared by the pipeline) to an existing file in the repository.
    /// </summary>
    /// <param name="fileId">The ID of the main file to which the variant will be added.</param>
    /// <param name="variantId">The ID of the top-level variant to be added.</param>
    /// <param name="sourceVariantId">The ID of the source variant, or <see langword="null"/> to use the main file as the source.</param>
    /// <param name="pipeline">The pipeline provider used to process the top-level variant.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the operation.</param>
    /// <returns>The list of stored variants in pre-order (top-level first, then nested in declaration order). Variants whose pipelines stored an alias due to
    /// <see cref="FileProcessingPipeline.AliasWhenVariantSourceUnchanged"/> are included in the list with the resolved data file path.</returns>
    /// <exception cref="InvalidOperationException">A variant in the requested tree already exists, or the repository was opened read-only.</exception>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> AddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        TaskWithProgress<IReadOnlyList<RepoFileInfo>?> result = new(cancellationToken, async (ct, progressCallback) => await RunVariantAddAsync(fileId, variantId, sourceVariantId, pipeline, VariantAddMode.Add, progressCallback, ct).ConfigureAwait(false));

        // We just check it is non-null in Debug via a continuation, and cast it with a nullable suppression, to save the overhead of CastTo.
#if DEBUG
        result.AddPostTask(async (isSuccessful, result) =>
        {
            if (isSuccessful) Debug.Assert(result is not null, "Add mode should never return null.");
        });
#endif

        return result!;
    }

    /// <inheritdoc cref="GetOrAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return GetOrAddVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <summary>
    /// Adds new file variants where they do not already exist, processing missing variants through their pipelines and keeping existing ones unchanged. Each
    /// declared variant ID in the tree is represented in the returned list; variants whose pipelines stored an alias due to
    /// <see cref="FileProcessingPipeline.AliasWhenVariantSourceUnchanged"/> resolve transparently to their source.
    /// </summary>
    /// <remarks>
    /// Variants whose pipelines opt into <see cref="FileProcessingPipeline.AliasWhenVariantSourceUnchanged"/> remain addressable after the add: an alias
    /// marker is stored that transparently resolves to the variant's source on fetch operations. Nested variants of the aliased variant still run against the
    /// unchanged parent source.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The repository was opened read-only and a variant in the requested tree would have to be added.</exception>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> GetOrAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        TaskWithProgress<IReadOnlyList<RepoFileInfo>?> result = new(cancellationToken, (ct, progressCallback) => RunVariantAddAsync(fileId, variantId, sourceVariantId, pipeline, VariantAddMode.GetOrAdd, progressCallback, ct));

        // We just check it is non-null in Debug via a continuation, and cast it with a nullable suppression, to save the overhead of CastTo.
#if DEBUG
        result.AddPostTask(async (isSuccessful, result) =>
        {
            if (isSuccessful) Debug.Assert(result is not null, "GetOrAdd mode should never return null.");
        });
#endif

        return result!;
    }

    /// <inheritdoc cref="TryAddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>?> TryAddVariantAsync(
        FileId fileId,
        string variantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return TryAddVariantAsync(fileId, variantId, sourceVariantId: null, pipeline, cancellationToken);
    }

    /// <summary>
    /// Tries to add a new file variant (and any nested auto-variants declared by the pipeline) to an existing file in the repository.
    /// </summary>
    /// <remarks>
    /// The operation is strict and all-or-nothing: any collision aborts the entire add.
    /// </remarks>
    /// <returns>The stored variants, or <see langword="null"/> if any declared variant ID in the tree already exists or if any per-variant lock cannot be
    /// acquired immediately.</returns>
    /// <exception cref="InvalidOperationException">The repository was opened read-only.</exception>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>?> TryAddVariantAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return new(cancellationToken, (ct, progressCallback) => RunVariantAddAsync(fileId, variantId, sourceVariantId, pipeline, VariantAddMode.Try, progressCallback, ct));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Variant-add core
    // ---------------------------------------------------------------------------------------------------------------

    private const int MaxAddRebaseRollForwardAttempts = 8;

    private async ValueTask<IReadOnlyList<RepoFileInfo>?> RunVariantAddAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector rootSelector,
        VariantAddMode mode,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        variantId = VariantId.Normalize(variantId);
        sourceVariantId = sourceVariantId is null ? null : VariantId.Normalize(sourceVariantId);

        // GetOrAdd can still return variants that exist from its lock-free fast path below; it throws only once it would have to add one.
        if (mode is not VariantAddMode.GetOrAdd)
            ThrowIfReadOnly();

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        IAbsoluteFilePath sourceFile = null;
        FileProcessingPipeline rootPipeline;

        if (rootSelector is IFileProcessingPipelineProvider provider)
        {
            rootPipeline = provider.GetPipeline();
        }
        else
        {
            // The root selector is not a provider, so we need to resolve the source file to obtain the extension for pipeline resolution.
            // Locate the source file to obtain the extension used to resolve the root pipeline.

            sourceFile = await FindSourceFileAsync().ConfigureAwait(false);
            rootPipeline = rootSelector.GetPipeline(sourceFile.Extension);
        }

        // Lock-free fast path for GetOrAdd: if every declared variant already exists on disk, return them directly without acquiring any locks. The check is
        // racy (a concurrent delete could remove a variant after the check), but that is consistent with the best-effort guarantees this API already provides
        // under concurrent access. Alias markers count as "exists" and are resolved transparently.

        if (mode is VariantAddMode.GetOrAdd)
        {
            var fastPathResults = new List<RepoFileInfo>();
            if (await TryCollectExistingVariantsAsync(fileId, variantId, rootPipeline, fastPathResults).ConfigureAwait(false))
                return fastPathResults;

            // Everything past the fast path takes locks and may write: a variant is missing, or a slot needs repair or has pending retirement cleanup.
            ThrowIfReadOnly();
        }

        // A pending rebase marker observed while resolving the source forces an optimistic rollforward-and-restart (honoring the whole-system invariant that
        // no add/delete plans while a rebase marker exists - see the alias-resolution block below), so the whole add runs under a restart loop, in which the
        // rollforwards are bounded. A restart because the source was promoted or re-pointed while it was being resolved (see the same block) is not: each
        // of those means that the source's slot changed, and it does not count as an attempt.
        for (int rollForwardAttempts = 0; ;)
        {
            if (rollForwardAttempts >= MaxAddRebaseRollForwardAttempts)
            {
                throw new IOException(
                    $"Unable to resolve a stable source for file ID '{fileId}' after {MaxAddRebaseRollForwardAttempts} attempts due to concurrent rebase " +
                    $"activity. Retry the operation.");
            }

            // Re-resolve the source on each iteration; a prior restart may have rewritten it to a resolved data file, and a rollforward may have re-pointed it.
            sourceFile = null;

            // Discover every variant ID being created in the tree (the user-provided root variant ID plus the statically declared nested variants). These are
            // the IDs that participate in collision detection, since they are the ones the add brings into existence.

            var createdVariantIds = new SortedSet<string>(StringComparer.Ordinal) { variantId };
            AddVariantIds(rootPipeline, createdVariantIds);

            // The full lock set additionally includes the source variant (if any) so it cannot be removed concurrently while we may be writing an alias marker
            // that depends on it. The source is expected to already exist (it is a precondition, not a collision), so it is locked and gated against retirement
            // but excluded from collision detection. Note that when the source is itself an alias, the chain-compression invariant means our staged aliases
            // will reference the resolved root, which we additionally lock below once we've inspected the source file on disk.

            var allVariantIds = new SortedSet<string>(createdVariantIds, StringComparer.Ordinal);

            if (sourceVariantId is not null)
                allVariantIds.Add(sourceVariantId);

            var locks = new List<KeyLock<(FileId, string?)>>(allVariantIds.Count + 1);
            var stagedNodes = new List<StagedNode>();

            // Broken alias markers discovered along the way (during collision-check or under-lock TOCTOU in RunNodeAsync) are not deleted in-place: a Try
            // mode collision elsewhere, a needed rollforward, or any downstream exception would otherwise destroy evidence on disk before the add has actually
            // succeeded. Instead they are collected here and physically removed only just before the batch move (which uses overwrite-false and so requires the
            // slot to be empty for variants being recreated). On any abort, the markers remain on disk and the next attempt re-detects them.
            var brokenMarkersToDelete = new List<IAbsoluteFilePath>();

            bool needRollForward = false;
            bool sourceChanged = false;

            try
            {
                // Acquire per-variant locks in sorted order for deadlock-freedom.

                var lockTimeout = mode is VariantAddMode.GetOrAdd ? Timeout.InfiniteTimeSpan : TimeSpan.Zero;

                foreach (string vid in allVariantIds)
                {
                    try
                    {
                        locks.Add(await _fileSync.LockAsync((fileId, vid), lockTimeout, cancellationToken).ConfigureAwait(false));
                    }
                    catch (TimeoutException) when (mode is VariantAddMode.Try)
                    {
                        return null;
                    }
                }

                // Re-check disk existence for every declared variant ID under the locks. Also check for in-group delete markers (folded into FindDataFile's out
                // param): if a delete marker is present, the slot still has unsettled retirement state on disk and cannot accept an add until the cleaner finishes
                // physical removal. This is a state conflict (not a collision and not a transient retry case), so even TryAdd fails fast rather than swallowing
                // it. Once cleanup completes, callers may add under the same ID again - see RepoVariantPendingCleanupException remarks.

                var existingByVariantId = new Dictionary<string, IAbsoluteFilePath>(StringComparer.Ordinal);

                // The marker of the source variant, if the source is a dangling alias: the source resolution below then needs no further read to know it.
                string? danglingSourceMarkerName = null;

                foreach (string vid in allVariantIds)
                {
                    // The slot is read until it is steady, as a fetch of the variant reads it, and not once: our lock on the variant keeps the foreground
                    // from changing the slot, but the cleaner takes no variant locks. While it finishes a retirement that a crash interrupted, it can
                    // promote this alias to a data file, or re-point it, and then remove the source's data file, between our read of the marker and our
                    // look at its source. Taking the marker of such a read for a dangling alias would report corruption that is not there, and then treat
                    // as empty a slot that holds a live variant.
                    var slot = await ReadVariantSlotAsync(fileId, vid).ConfigureAwait(false);

                    switch (slot.Kind)
                    {
                        case VariantSlotKind.Retired:
                            throw CreatePendingCleanupException(fileId, vid);

                        case VariantSlotKind.Missing:
                            break;

                        case VariantSlotKind.MalformedAlias:
                            // A malformed marker (filename unparseable) is treated as an empty slot: the marker is queued for deletion under the lock and
                            // the MalformedAlias corruption event fires.
                            await CorruptionDetected.RaiseMalformedAliasAsync(fileId, slot.File!.Name).ConfigureAwait(false);
                            brokenMarkersToDelete.Add(slot.File);
                            break;

                        case VariantSlotKind.DanglingAlias:
                            // A dangling alias marker (one whose source data file is missing, and still was when the slot was read again) is treated as
                            // an empty slot rather than a collision: the marker has no resolvable backing data, so an add over it is a self-healing
                            // operation. Delete the marker under the lock and raise the corruption event so monitoring/repair tooling sees it. The add
                            // then proceeds as if the slot had been empty all along. This is so whether or not the source is retired, as it is for the
                            // fetches: a retirement keeps the data file of a retired source for as long as an alias that is not retired names it.
                            await CorruptionDetected.RaiseDanglingAliasAsync(fileId, vid, slot.SourceVariantId).ConfigureAwait(false);
                            brokenMarkersToDelete.Add(slot.File!);

                            if (vid == sourceVariantId)
                                danglingSourceMarkerName = slot.File!.Name;

                            break;

                        default:
                            // A data file, or an alias that resolves: the variant exists. An alias whose source is retired with its data file still
                            // there is among them - that is in-progress retirement, not corruption, and the alias stays as it is (if it is the source of
                            // this add, the source-resolution branch downstream picks up a pending rebase and rolls it forward).
                            existingByVariantId[vid] = slot.File!;
                            break;
                    }
                }

                if (mode is not VariantAddMode.GetOrAdd)
                {
                    // Add/Try mode: a created variant ID that already exists is a collision. The source variant ID is deliberately excluded; it is required to
                    // already exist to serve as a source, so its presence is never a collision.

                    string? firstCollision = createdVariantIds.FirstOrDefault(existingByVariantId.ContainsKey);

                    if (firstCollision is not null)
                    {
                        if (mode is VariantAddMode.Try)
                            return null;

                        throw new InvalidOperationException($"File ID '{fileId}' variant '{firstCollision}' already exists.");
                    }
                }

                // Open the source file stream that the root pipeline will read from. If the source on disk is an alias marker, resolve it transparently so the
                // pipeline reads from the real data file; track the resolved root for any alias markers we may write for this variant or its descendants.
                sourceFile ??= await FindSourceFileAsync().ConfigureAwait(false);

                // Defaults are only meaningful on the staging path below; when a rollforward is needed they are left unused.
                string parentRootVariantId = FileRepoPaths.MainFileName;
                string parentRootExtension = string.Empty;

                if (sourceFile.Extension is FileRepoPaths.AliasMarkerExtension)
                {
                    if (!RepoFileSystem.TryParseAliasMarker(sourceFile, out _, out string? rootVid, out string? rootExt))
                    {
                        // Source alias marker is malformed: treat as nonexistent. Fire the corruption event and surface a plain not-found.
                        await CorruptionDetected.RaiseMalformedAliasAsync(fileId, sourceFile.Name).ConfigureAwait(false);
                        throw new RepoFileNotFoundException(
                            sourceVariantId is null
                                ? $"File ID '{fileId}' was not found."
                                : $"File ID '{fileId}' or its source variant '{sourceVariantId}' was not found.");
                    }

                    // Additionally lock the resolved root if it differs from the (already-locked) sourceVariantId, so the underlying data file cannot be
                    // deleted concurrently. Acquired out of sorted order - acceptable because no other locks remain to be taken at this point in the flow.
                    if (rootVid is not null && !allVariantIds.Contains(rootVid))
                    {
                        try
                        {
                            locks.Add(await _fileSync.LockAsync((fileId, rootVid), lockTimeout, cancellationToken).ConfigureAwait(false));
                        }
                        catch (TimeoutException) when (mode is VariantAddMode.Try)
                        {
                            return null;
                        }
                    }

                    // Probe the resolved root under its lock. FindDataFile also surfaces - for free - any pending rebase naming the root as the source: a
                    // crash-interrupted (or in-progress, cross-process) retirement of the root that is being replaced by a chosen survivor. Binding the new
                    // variant to the doomed root could leave our freshly-written alias dangling once the cleaner finishes that rebase and removes the root.
                    // Honor the whole-system invariant instead: drop our locks (in the finally), roll the rebase forward to completion under its own locks,
                    // then restart and re-resolve against the settled, single-head subtree. (No locks are held across the rollforward, so no out-of-order
                    // acquisition is possible.)
                    DebugStepHook?.Invoke(DebugStep.VariantAliasMarkerRead);

                    var (resolved, _, rootRebaseChosen) = await _fs.FindDataFileAsync(fileId, rootVid).ConfigureAwait(false);

                    if (rootRebaseChosen is not null)
                    {
                        if (rootVid is null)
                        {
                            throw new InvalidOperationException(
                                $"File ID '{fileId}' has a rebase marker naming the main file as a source, which is invalid. This indicates repository " +
                                $"corruption.");
                        }

                        needRollForward = true;
                    }
                    else if (resolved is null || resolved.State is not EntryState.Exists)
                    {
                        // The root's data file is missing. Our locks on the source and the root keep the foreground away, but not the cleaner, which
                        // takes no variant locks: finishing a retirement of the root, it may have promoted or re-pointed the source and then removed the
                        // root's data file since we read the source's marker. The source is then live under another name, and not found only by the marker
                        // we hold. So its slot is read again until it is steady, with our read as the one before, as for the variants being added above.
                        // A source that the collision check already found dangling under this marker needs no further read.
                        var sourceSlot = sourceFile.Name == danglingSourceMarkerName
                            ? new VariantSlot(VariantSlotKind.DanglingAlias, sourceFile)
                            : await ReadVariantSlotAsync(fileId, sourceVariantId!, sourceFile.Name).ConfigureAwait(false);

                        switch (sourceSlot.Kind)
                        {
                            case VariantSlotKind.Data:
                            case VariantSlotKind.Alias:
                                // The source was promoted or re-pointed. Drop our locks (in the finally) and restart, so that the add checks its variants
                                // and takes its locks, the new root's among them, against the group as it is now. The slot changed, so this is not counted
                                // as an attempt: only something that changes the source without end keeps the add restarting.
                                sourceChanged = true;
                                break;

                            case VariantSlotKind.DanglingAlias:
                                // The same marker with the root still missing: the source is a dangling alias.
                                throw new RepoFileNotFoundException(
                                    $"File ID '{fileId}' source variant '{sourceVariantId}' alias points to missing data file.");

                            case VariantSlotKind.MalformedAlias:
                                // Source alias marker is malformed: treat as nonexistent. Fire the corruption event and surface a plain not-found.
                                await CorruptionDetected.RaiseMalformedAliasAsync(fileId, sourceSlot.File!.Name).ConfigureAwait(false);
                                throw new RepoFileNotFoundException($"File ID '{fileId}' or its source variant '{sourceVariantId}' was not found.");

                            default:
                                throw new RepoFileNotFoundException($"File ID '{fileId}' or its source variant '{sourceVariantId}' was not found.");
                        }
                    }
                    else
                    {
                        parentRootVariantId = rootVid ?? FileRepoPaths.MainFileName;
                        parentRootExtension = rootExt;

                        sourceFile = resolved;
                    }
                }
                else
                {
                    parentRootVariantId = sourceVariantId ?? FileRepoPaths.MainFileName;
                    parentRootExtension = sourceFile.Extension;
                }

                if (!needRollForward && !sourceChanged)
                {
                    // Run the tree against the resolved source data file directly. Passing the file path (rather than a pre-opened stream) lets each
                    // processor consume the source in whatever form is optimal for it: a file-based processor (e.g. one that shells out to ffmpeg) reads the
                    // path with no intermediate copy, while a stream-based processor opens it on demand. It also lets the pipeline treat the source as a known
                    // repo file and skip any defensive buffering.

                    await RunNodeAsync(
                        fileId,
                        streamSource: null,
                        fileSource: sourceFile,
                        parentRootVariantId,
                        parentRootExtension,
                        variantId,
                        rootPipeline,
                        mode,
                        existingByVariantId,
                        stagedNodes,
                        brokenMarkersToDelete,
                        progressCallback,
                        cancellationToken).ConfigureAwait(false);

                    // Physically remove any broken alias markers under the slots we are about to fill. The batch move uses overwrite-false, so a stale marker
                    // at a variant slot would otherwise fail the move. Deferring to this point ensures we only destroy the evidence once we are committed to
                    // completing the add. A failure here must propagate before the batch move begins so we do not end up half-moved with a broken marker
                    // still blocking a slot.
                    foreach (var marker in brokenMarkersToDelete)
                        marker.Delete();

                    // Batch-move into files/.

                    await BatchMoveVariantsAsync(fileId, stagedNodes, cancellationToken).ConfigureAwait(false);

                    return CreateAddedFileInfos(fileId, stagedNodes);
                }
            }
            finally
            {
                // Always dispose contexts (cleans up temp dirs). Safe to call regardless of move outcome since context Dispose doesn't touch files/.
                foreach (var node in stagedNodes)
                {
                    if (node.Context is not null)
                    {
                        try { await node.Context.DisposeAsync().ConfigureAwait(false); }
                        catch { }
                    }
                }

                locks.ReverseDisposeAll();
            }

            // Our locks are released. A source that was promoted or re-pointed needs nothing rolled forward: restart against the group as it is now.
            if (sourceChanged)
                continue;

            // Roll the observed pending rebase forward to completion (under its own locks) and restart, so the next iteration resolves the source against a
            // settled, single-head subtree.
            rollForwardAttempts++;
            await RollForwardPendingRebasesAsync(fileId, cancellationToken).ConfigureAwait(false);
        }

        async ValueTask<IAbsoluteFilePath> FindSourceFileAsync()
        {
            // Retirement of sourceVariantId is already ruled out: the add path has gated every declared variant ID (including sources) against delete markers
            // under locks before reaching the staging runner.
            var (file, _, _) = await _fs.FindDataFileAsync(fileId, sourceVariantId).ConfigureAwait(false);
            return file ??
                throw new RepoFileNotFoundException(
                    sourceVariantId is null
                        ? $"File ID '{fileId}' was not found."
                        : $"File ID '{fileId}' or its source variant '{sourceVariantId}' was not found.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Recursive runner
    // ---------------------------------------------------------------------------------------------------------------

    // The number of the last working directory that RunNodeAsync made for a context, shared by every repository in the process.
    private static long _lastWorkingDirNumber;

    /// <summary>
    /// Executes a pipeline node and all of its nested variants. The node may be the top-level variant (when called from the variant-add path), a nested
    /// variant in a pipeline's <see cref="FileProcessingPipeline.Variants"/>, or the main pipeline of a transactional add.
    /// </summary>
    /// <remarks>
    /// Exactly one of <paramref name="streamSource"/> or <paramref name="fileSource"/> must be non-null. The context of a stream-sourced node takes the stream
    /// over. The runner appends to <paramref name="stagedNodes"/>; the caller is responsible for disposing all node contexts in the accumulated list (the
    /// runner does not roll back on failure).
    /// </remarks>
    private async Task RunNodeAsync(
        FileId fileId,
        AddSourceStream? streamSource,
        IAbsoluteFilePath? fileSource,
        string parentRootVariantId,
        string parentRootExtension,
        string? variantId,
        FileProcessingPipeline pipeline,
        VariantAddMode mode,
        Dictionary<string, IAbsoluteFilePath>? existingByVariantId,
        List<StagedNode> stagedNodes,
        List<IAbsoluteFilePath>? brokenMarkersToDelete,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        Debug.Assert((streamSource is null) != (fileSource is null), "Exactly one of streamSource or fileSource must be non-null.");

        // GetOrAdd: if this variant already exists on disk, register it and recurse children against the existing file (resolving an alias marker if needed).
        if (variantId is not null && mode is VariantAddMode.GetOrAdd && existingByVariantId!.TryGetValue(variantId, out var existingFile))
        {
            // The data file the existing variant resolves to, with its extension and the variant whose data file it is (the variant itself, or the source
            // of an alias). It stays null if the slot turns out not to hold a variant after all, which is then created below.
            IAbsoluteFilePath? existingData = null;
            string existingExtension = string.Empty;
            string existingRootVariantId = variantId;

            if (existingFile.Extension is not FileRepoPaths.AliasMarkerExtension)
            {
                existingData = existingFile;
                existingExtension = existingFile.Extension;
            }
            else if (!RepoFileSystem.TryParseAliasMarker(existingFile, out _, out string? aliasSourceVid, out string? aliasSourceExt))
            {
                // Malformed marker: treat as nonexistent. Fire the corruption event, queue the marker for deletion, and fall through to recreation.
                await CorruptionDetected.RaiseMalformedAliasAsync(fileId, existingFile.Name).ConfigureAwait(false);
                brokenMarkersToDelete?.Add(existingFile);
            }
            else
            {
                var resolved = _fs.GetDataFile(fileId, aliasSourceExt, aliasSourceVid);

                if (resolved.State is EntryState.Exists)
                {
                    existingData = resolved;
                    existingExtension = aliasSourceExt;
                    existingRootVariantId = aliasSourceVid ?? FileRepoPaths.MainFileName;
                }
                else
                {
                    // The alias source disappeared between the collision check and this point, during which the pipelines of this variant's parents ran.
                    // The source variant is not in our lock set (it is not a created/source variant for this add), and the cleaner takes no variant locks
                    // in any case: finishing a retirement of the source, it promotes or re-points this alias before it removes the source's data file. So
                    // the marker we hold may be one that has been replaced, and the slot is read again until it is steady, with the collision check's read
                    // as the one before. Only the same marker with its source still missing is a dangling alias: queue the marker for deletion just before
                    // the batch move, raise the corruption event, and let the variant be recreated below. A slot that holds a data file or an alias that
                    // resolves by now is the existing variant, and is neither reported nor replaced.
                    var slot = await ReadVariantSlotAsync(fileId, variantId, existingFile.Name).ConfigureAwait(false);

                    switch (slot.Kind)
                    {
                        case VariantSlotKind.Data:
                            existingData = slot.DataFile;
                            existingExtension = slot.File!.Extension;
                            break;

                        case VariantSlotKind.Alias:
                            existingData = slot.DataFile;
                            existingExtension = slot.SourceExtension!;
                            existingRootVariantId = slot.SourceVariantId ?? FileRepoPaths.MainFileName;
                            break;

                        case VariantSlotKind.Retired:
                            throw CreatePendingCleanupException(fileId, variantId);

                        case VariantSlotKind.MalformedAlias:
                            await CorruptionDetected.RaiseMalformedAliasAsync(fileId, slot.File!.Name).ConfigureAwait(false);
                            brokenMarkersToDelete?.Add(slot.File);
                            break;

                        case VariantSlotKind.DanglingAlias:
                            await CorruptionDetected.RaiseDanglingAliasAsync(fileId, variantId, slot.SourceVariantId).ConfigureAwait(false);
                            brokenMarkersToDelete?.Add(slot.File!);
                            break;
                    }
                }
            }

            if (existingData is not null)
            {
                stagedNodes.Add(new StagedNode
                {
                    VariantId = variantId,
                    Path = existingData,
                    Extension = existingExtension,
                    Context = null,
                    IsExisting = true,
                    RootVariantId = existingRootVariantId,
                    RootExtension = existingExtension,
                });

                await RunChildrenAsync(fileId, existingData, existingRootVariantId, existingExtension, pipeline.Variants, mode, existingByVariantId, stagedNodes, brokenMarkersToDelete, progressCallback, cancellationToken).ConfigureAwait(false);
                return;
            }

            existingByVariantId.Remove(variantId);
        }

        // Create a context with a working directory of its own in temp, named after the file and variant so that temp stays readable, and made unique by a
        // number. A directory that cannot be removed when its context is disposed (on Windows, while something still has a file in it open, such as an
        // external tool's child process that has not exited) stays until temp is next emptied. A later context of the same variant of the same file would
        // otherwise find the earlier one's work files and alias marker there under the names it creates its own with, and fail. A number that is unique within
        // the process is enough: only the instance that holds the repository lock works in temp, and its first initialization empties temp of what other
        // processes left in it.
        long workingDirNumber = Interlocked.Increment(ref _lastWorkingDirNumber);
        string fileIdAndVariant = CleanupDirectoryFormat.GetFileIdAndVariantName(fileId, variantId);
        string workingDirName = string.Create(CultureInfo.InvariantCulture, $"{fileIdAndVariant} {workingDirNumber}");
        var tempWorkingDir = _tempDirectory.CombineDirectory(workingDirName, PathOptions.None);
        FileProcessingContext context;

        if (streamSource is not null)
            context = streamSource.CreateContext(fileId, variantId, tempWorkingDir, parentRootExtension, cancellationToken);
        else
            context = new FileProcessingContext(fileId, variantId, tempWorkingDir, fileSource!, cancellationToken);

        IAbsoluteFilePath? stagedResult;

        try
        {
            await pipeline.ExecuteAsync(context, progressCallback, knownRepoFileSource: fileSource is not null, isMainPipeline: variantId is null).ConfigureAwait(false);

            stagedResult = await context.GetSourceAsFileAsync().ConfigureAwait(false);

            // Make sure the staged result is inside the temp working dir so the batch-move is a same-volume rename.
            if (!context.IsTempWorkingFile(stagedResult))
            {
                var workFile = context.GetNewWorkFile(context.Extension);
                workFile.ParentDirectory.Create();
                await stagedResult.CopyToAsync(workFile, cancellationToken).ConfigureAwait(false);
                stagedResult = workFile;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (FileSourceUnchangedException) when (variantId is not null && pipeline.AliasWhenVariantSourceUnchanged)
        {
            // Variant pipeline produced no changes: instead of storing a duplicate data file, stage a zero-byte alias marker that points to the resolved root
            // data file for the parent. The marker becomes a first-class addressable variant on disk and lets future GetOrAdd fast-paths succeed for this
            // variant. Children still run against the unchanged parent source.

            IAbsoluteFilePath aliasStaged;
            IAbsoluteFilePath childSource;

            // The catch below, which disposes the context when the pipeline fails, does not see an exception thrown from this block, so until the context is
            // handed to the staged node a failure disposes it here. It would otherwise keep its working directory in temp, and a source it owns open.
            try
            {
                tempWorkingDir.Create();
                string aliasName = BuildAliasFileName(variantId, parentRootVariantId, parentRootExtension);
                aliasStaged = tempWorkingDir.CombineFile(aliasName, PathOptions.None);

                using (var stream = aliasStaged.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // Zero-byte marker; nothing to write.
                }

                // Children run against the unchanged parent data. For a file-sourced node, which every variant node is, that is fileSource directly; for a
                // stream-sourced node the parent data would have to be materialized from the context. Either way the context owns tempWorkingDir (which holds
                // the staged alias marker, and possibly the materialized source), so once the marker is staged the context is handed to the staged node and
                // disposed in the outer finally only after the batch-move has relocated the marker out of the temp dir.
                childSource = fileSource ?? await context.GetSourceAsFileAsync().ConfigureAwait(false);

                // A processor may have left the source open as a stream on the parent's data file, which would block that file's flush to disk on Windows.
                await context.ReleaseSourceAsync().ConfigureAwait(false);
            }
            catch
            {
                // A failure to dispose the context must not replace the failure that is thrown.
                try { await context.DisposeAsync().ConfigureAwait(false); }
                catch { }

                throw;
            }

            stagedNodes.Add(new StagedNode
            {
                VariantId = variantId,
                Path = aliasStaged,
                Extension = FileRepoPaths.AliasMarkerExtension,
                Context = context,
                IsExisting = false,
                RootVariantId = parentRootVariantId,
                RootExtension = parentRootExtension,
            });

            await RunChildrenAsync(fileId, childSource, parentRootVariantId, parentRootExtension, pipeline.Variants, mode, existingByVariantId, stagedNodes, brokenMarkersToDelete, progressCallback, cancellationToken).ConfigureAwait(false);

            return;
        }
        catch
        {
            // A failure to dispose the context must not replace the failure that is thrown.
            try { await context.DisposeAsync().ConfigureAwait(false); }
            catch { }

            throw;
        }

        string thisRootVariantId = variantId ?? FileRepoPaths.MainFileName;
        string thisRootExtension = context.Extension;

        stagedNodes.Add(new StagedNode
        {
            VariantId = variantId,
            Path = stagedResult,
            Extension = context.Extension,
            Context = context,
            IsExisting = false,
            RootVariantId = thisRootVariantId,
            RootExtension = thisRootExtension,
        });

        await RunChildrenAsync(fileId, stagedResult, thisRootVariantId, thisRootExtension, pipeline.Variants, mode, existingByVariantId, stagedNodes, brokenMarkersToDelete, progressCallback, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunChildrenAsync(
        FileId fileId,
        IAbsoluteFilePath parentSource,
        string parentRootVariantId,
        string parentRootExtension,
        IReadOnlyList<FileProcessingVariant> variants,
        VariantAddMode mode,
        Dictionary<string, IAbsoluteFilePath>? existingByVariantId,
        List<StagedNode> stagedNodes,
        List<IAbsoluteFilePath>? brokenMarkersToDelete,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (variants.Count is 0)
            return;

        foreach (var v in variants)
        {
            var childPipeline = v.Pipeline.GetPipeline();

            await RunNodeAsync(
                fileId,
                streamSource: null,
                fileSource: parentSource,
                parentRootVariantId,
                parentRootExtension,
                v.VariantId,
                childPipeline,
                mode,
                existingByVariantId,
                stagedNodes,
                brokenMarkersToDelete,
                progressCallback,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds an alias marker filename of the form <c>{variantId}.{sourceVariantId}.{sourceExt}.alias</c>.
    /// </summary>
    private static string BuildAliasFileName(string variantId, string sourceVariantId, string sourceExtension)
    {
        string extPart = sourceExtension.Length is 0 ? string.Empty : sourceExtension[1..];
        return $"{variantId}.{sourceVariantId}.{extPart}{FileRepoPaths.AliasMarkerExtension}";
    }

    /// <summary>
    /// Walks the static variant tree in pre-order, attempting to locate every declared variant on disk. Returns <see langword="true"/> if every variant in the
    /// tree (including the root) was found and appended to <paramref name="results"/>; otherwise returns <see langword="false"/> with the partial results left
    /// in an undefined state (the caller should discard them). Alias markers are resolved transparently; the returned <see cref="RepoFileInfo.Path"/> always
    /// references a real data file. Each slot is read until it is steady, as a fetch of the variant reads it, so an alias that a retirement of its source
    /// promoted or re-pointed while it was being read is found as the variant it is now. A dangling alias (source data file missing, and still missing with
    /// the same marker when the slot is read again) aborts the fast path so the locked path can report it and recreate the variant.
    /// </summary>
    private async ValueTask<bool> TryCollectExistingVariantsAsync(FileId fileId, string rootVariantId, FileProcessingPipeline rootPipeline, List<RepoFileInfo> results)
    {
        if (!await TryAppendAsync(rootVariantId).ConfigureAwait(false))
            return false;

        foreach (var v in rootPipeline.AllVariants)
        {
            if (!await TryAppendAsync(v.VariantId).ConfigureAwait(false))
                return false;
        }

        return true;

        async ValueTask<bool> TryAppendAsync(string variantId)
        {
            var slot = await ReadVariantSlotAsync(fileId, variantId).ConfigureAwait(false);

            // Anything but a variant that exists aborts the fast path. Pending retirement cleanup: the locked path throws
            // RepoVariantPendingCleanupException under the lock. A malformed or dangling alias: the locked path reports it and recreates the variant.
            if (slot.Kind is not (VariantSlotKind.Data or VariantSlotKind.Alias))
                return false;

            results.Add(new RepoFileInfo(fileId, variantId, slot.DataFile!));
            return true;
        }
    }

    private static RepoVariantPendingCleanupException CreatePendingCleanupException(FileId fileId, string variantId) =>
        new(
            $"File ID '{fileId}' variant '{variantId}' has pending retirement cleanup state on disk and cannot be added under the same ID until " +
            $"cleanup completes. Reusing a retired variant ID is an advanced scenario - consult the FileRepo.DeleteVariantsAsync " +
            $"documentation before relying on this behavior.");

    /// <summary>
    /// Adds the variant IDs of every entry in the pipeline's pre-validated flat variant tree to <paramref name="destination"/>. Throws
    /// <see cref="ArgumentException"/> if any of them collides with an ID already in the set (typically the caller-supplied root variant ID).
    /// </summary>
    private static void AddVariantIds(FileProcessingPipeline pipeline, SortedSet<string> destination)
    {
        foreach (var v in pipeline.AllVariants)
        {
            if (!destination.Add(v.VariantId))
                throw new ArgumentException($"Pipeline variants processing tree contains duplicate variant ID '{v.VariantId}'.", nameof(pipeline));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Batch move (variant path, non-transactional)
    // ---------------------------------------------------------------------------------------------------------------

    private async Task BatchMoveVariantsAsync(FileId fileId, List<StagedNode> stagedNodes, CancellationToken cancellationToken)
    {
        var fileDir = _fs.GetFileDirectory(fileId);
        var failed = new List<(StagedNode Node, Exception Ex)>();
        var moved = new List<StagedNode>();

        // Flush each new data file at its temp path, before the move: once moved, a concurrent reader's handle (which shares only reading and deletion) would
        // refuse the write access the flush needs on Windows. That leaves the rename itself unflushed on Windows, which is acceptable because a variant that
        // vanishes in a power loss is recreatable. Alias markers are zero-byte; the directory flush below covers them. The flush reports the length, which
        // the returned infos are seeded with: the move does not change it.
        foreach (var node in stagedNodes)
        {
            if (!node.IsExisting && node.Extension is not FileRepoPaths.AliasMarkerExtension)
            {
                cancellationToken.ThrowIfCancellationRequested();
                node.Length = DurableIO.FlushFile(node.Path);
            }
        }

        bool anyMoved = false;

        foreach (var node in stagedNodes)
        {
            if (node.IsExisting)
            {
                moved.Add(node);
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var dest = GetStagedDestination(node, fileDir, fileId);

            try
            {
                node.Path.MoveTo(dest, overwrite: false);
                node.Path = dest;
                moved.Add(node);
                anyMoved = true;
            }
            catch (DirectoryNotFoundException) when (fileDir.State is EntryState.ParentExists)
            {
                // The file directory was deleted concurrently. Treat the variant as successfully added; cleanup of the (already-deleted) file group has
                // already taken the file with it.
                node.Path = dest;
                moved.Add(node);
            }
            catch (Exception ex)
            {
                failed.Add((node, ex));
            }
        }

        // Make the new entries in the group directory durable before the add returns (the Unix half; NTFS records them in its log).
        if (anyMoved)
        {
            try
            {
                DurableIO.FlushDirectory(fileDir);
            }
            catch (IOException) when (fileDir.State is EntryState.ParentExists)
            {
                // The file directory was deleted concurrently (see above), so there is nothing left to make durable.
            }
        }

        if (failed.Count is 0)
            return;

        string movedIds = string.Join(", ", moved.Where(m => !m.IsExisting).Select(m => m.VariantId ?? "(main)"));
        string failedIds = string.Join(", ", failed.Select(f => f.Node.VariantId ?? "(main)"));

        throw new AggregateException(
            $"Failed to move {failed.Count} variant(s) into the repository (succeeded: [{movedIds}]; failed: [{failedIds}]).",
            failed.Select(f => f.Ex));
    }

    private IAbsoluteFilePath GetStagedDestination(StagedNode node, IAbsoluteDirectoryPath fileDir, FileId fileId)
    {
        if (node.Extension is FileRepoPaths.AliasMarkerExtension)
        {
            Debug.Assert(node.VariantId is not null, "Alias staged nodes must have a variant ID (main file is never aliased).");
            string? sourceVariantIdOrNull = node.RootVariantId == FileRepoPaths.MainFileName ? null : node.RootVariantId;
            return _fs.GetAliasMarker(fileDir, node.VariantId, sourceVariantIdOrNull, node.RootExtension);
        }

        return _fs.GetDataFile(fileId, node.Extension, node.VariantId);
    }

    /// <summary>
    /// Creates the infos an add returns for its staged nodes, in their order, once the nodes have been moved into their file group. Every file the add stored
    /// knows its size, so that a caller recording it costs no further I/O; a node that already existed (a get-or-add) reads its size on demand like a fetched
    /// file.
    /// </summary>
    private List<RepoFileInfo> CreateAddedFileInfos(FileId fileId, List<StagedNode> stagedNodes)
    {
        var infos = new List<RepoFileInfo>(stagedNodes.Count);

        foreach (var node in stagedNodes)
        {
            if (node.IsExisting)
                infos.Add(new RepoFileInfo(fileId, node.VariantId, node.Path));
            else if (node.Extension is FileRepoPaths.AliasMarkerExtension)
                infos.Add(CreateAddedAliasInfo(fileId, node, stagedNodes));
            else
                infos.Add(new RepoFileInfo(fileId, node.VariantId, node.Path, node.Length));
        }

        return infos;
    }

    /// <summary>
    /// Creates the info an add returns for an alias it stored. Aliases are addressable variants but resolve transparently to their root data file, so they are
    /// reported by the path and size of that file (the marker itself is never surfaced to callers).
    /// </summary>
    private RepoFileInfo CreateAddedAliasInfo(FileId fileId, StagedNode alias, List<StagedNode> stagedNodes)
    {
        // A root this add stored is one of its data nodes, whose length the flush captured. That is always the case in a transactional add.
        foreach (var node in stagedNodes)
        {
            if (!node.IsExisting && node.Extension is not FileRepoPaths.AliasMarkerExtension && node.RootVariantId == alias.RootVariantId)
            {
                Debug.Assert(node.Extension == alias.RootExtension, "An alias must have the extension of the data node it resolves to.");
                return new RepoFileInfo(fileId, alias.VariantId, node.Path, node.Length);
            }
        }

        // The root was stored before this add: it is the source of a variant add, or a variant that a get-or-add found already stored. One metadata read both
        // confirms that it is there and gives its length, so the alias knows its size like the rest of the result. If it is missing, which only a concurrent
        // deletion of the whole file group can cause (the root is locked against retirement), the marker is reported and the size is left to be read on demand.
        var root = _fs.GetDataFile(fileId, alias.RootExtension, alias.RootVariantId == FileRepoPaths.MainFileName ? null : alias.RootVariantId);
        var rootInfo = new FileInfo(root.PathExport);

        return rootInfo.Exists ? new RepoFileInfo(fileId, alias.VariantId, root, rootInfo.Length) : new RepoFileInfo(fileId, alias.VariantId, alias.Path);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Transactional main + variants (called by TxnAddAsync)
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Adds a new main file (and any auto-variants declared by the pipeline) to the repository. Creates an indeterminate marker for the file and keeps an
    /// exclusive handle on it open so that an active transaction can be detected by cleanup operations, and so that no other transaction records a deletion
    /// of the file in the marker. The caller hands the returned marker handle back when the transaction commits or rolls back the add (see
    /// <see cref="TxnCommitAddAsync(FileId, IAsyncDisposable?, AccessWaitBudget)"/> and
    /// <see cref="TxnRollbackAddAsync(FileId, IAsyncDisposable?, AccessWaitBudget?)"/>), which releases it in the same step in which the marker or the file
    /// is removed, and disposes it if it lets go of the file without finishing. The processing context of the main file takes the source stream over.
    /// </summary>
    internal async Task<(RepoFileGroupInfo Group, IAsyncDisposable IndeterminateMarker)> AddTransactionalAsyncCore(
        FileId fileId,
        AddSourceStream source,
        string extension,
        IFileProcessingPipelineSelector rootSelector,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        extension = FileExtension.Normalize(extension);
        var rootPipeline = rootSelector.GetPipeline(extension);

        // Validate variant id uniqueness in the static tree. Main itself has no variant id, so we just walk children.
        var declaredIds = new SortedSet<string>(StringComparer.Ordinal);
        AddVariantIds(rootPipeline, declaredIds);

        var stagedNodes = new List<StagedNode>();
        bool succeeded = false;
        IAsyncDisposable? markerHandle = null;

        try
        {
            // Run the main pipeline and any auto-variants. No variant locks needed: the file ID is freshly minted and not externally visible. The main file is
            // its own root for any child aliases.
            await RunNodeAsync(
                fileId,
                streamSource: source,
                fileSource: null,
                parentRootVariantId: FileRepoPaths.MainFileName,
                parentRootExtension: extension,
                variantId: null,
                rootPipeline,
                VariantAddMode.Add,
                existingByVariantId: null,
                stagedNodes,
                brokenMarkersToDelete: null,
                progressCallback,
                cancellationToken).ConfigureAwait(false);

            // Batch-move under indeterminate marker.
            markerHandle = await BatchMoveTransactionalAsync(fileId, stagedNodes, cancellationToken).ConfigureAwait(false);

            succeeded = true;

            // Build group result. The first staged node is always the main file (variant id null).
            Debug.Assert(stagedNodes.Count >= 1 && stagedNodes[0].VariantId is null, "Main file must be the first staged node in a transactional add.");

            var infos = CreateAddedFileInfos(fileId, stagedNodes);
            return (new RepoFileGroupInfo(infos[0], infos.Skip(1)), markerHandle);
        }
        finally
        {
            foreach (var node in stagedNodes)
            {
                if (node.Context is not null)
                {
                    try { await node.Context.DisposeAsync().ConfigureAwait(false); }
                    catch { }
                }
            }

            if (!succeeded && markerHandle is not null)
            {
                try { await markerHandle.DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private async Task<IAsyncDisposable> BatchMoveTransactionalAsync(FileId fileId, List<StagedNode> stagedNodes, CancellationToken cancellationToken)
    {
        Debug.Assert(stagedNodes.Count >= 1 && stagedNodes[0].VariantId is null, "Transactional add must produce a main file as the first staged node.");

        var indeterminateMarker = _fs.GetIndeterminateMarker(fileId);
        var fileDir = _fs.GetFileDirectory(fileId);

        const string message = "A transaction has tentatively added this file.";
        var markerHandle = await _fs.CreateExclusiveMarkerAsync(indeterminateMarker, "TRANSACTION PENDING ADD", message).ConfigureAwait(false);

        try
        {
            Debug.Assert(fileDir.State is EntryState.ParentExists or EntryState.ParentDoesNotExist, "File group dir is in an unexpected state.");
            fileDir.Create();

            foreach (var node in stagedNodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Debug.Assert(!node.IsExisting, "Transactional add should never produce pre-existing staged nodes.");

                var dest = GetStagedDestination(node, fileDir, fileId);
                node.Path.MoveTo(dest, overwrite: false);
                node.Path = dest;
            }

            // The add must be durable before its file ID is handed out. Flushing each data file at its destination covers its data, its metadata and the
            // rename into place, and by journal order the indeterminate marker created above. Nobody else can see the file ID yet, so nothing holds these
            // files open. Alias markers are zero-byte; the directory flushes cover them. The flush reports the length, which the returned infos are seeded
            // with.
            foreach (var node in stagedNodes)
            {
                if (node.Extension is not FileRepoPaths.AliasMarkerExtension)
                    node.Length = DurableIO.FlushFile(node.Path);
            }

            // The Unix half: the entries in the group directory and in every directory above it up to and including the files directory, because
            // fileDir.Create() may have created the group directory and both shard levels, and a directory's entry is made durable by flushing its parent.
            for (var dir = fileDir; !dir.Equals(_fs.FilesDirectory); dir = dir.ParentDirectory!)
                DurableIO.FlushDirectory(dir);

            DurableIO.FlushDirectory(_fs.FilesDirectory);

            return markerHandle;
        }
        catch
        {
            await markerHandle.DisposeAsync().ConfigureAwait(false);

            if (!fileDir.TryDelete(recursive: true, out var ex) || !indeterminateMarker.TryDelete(out ex))
                await _fs.LogToOptionalMarkerAsync(indeterminateMarker, "ABORTED ADD CLEANUP FAILED", ex!).ConfigureAwait(false);

            throw;
        }
    }
}
