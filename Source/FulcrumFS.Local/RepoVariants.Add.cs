namespace FulcrumFS;

/// <content>
/// The add of a variant, in its three forms.
/// </content>
internal sealed partial class RepoVariants
{
    // The most times an add starts again from its source because what it made no longer fits the group, before it gives up. Each time means that the
    // group changed under it, which only another instance can do while this one holds the variant locks.
    private const int MaxRestarts = 8;

    private enum AddMode
    {
        Add,
        Try,
        GetOrAdd,
    }

    /// <summary>
    /// Adds a variant of a file from its main file or from another variant, processing it through a pipeline, with the variants that the pipeline
    /// declares.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The ID of the variant, which is normalized. It has at most <see cref="MaxVariantIdLength"/> (100) characters, and so
    /// does the ID of each variant that the pipeline declares.</param>
    /// <param name="sourceVariantId">The ID of the source variant, or <see langword="null"/> for the main file. It is not held to the length of a new
    /// ID: a variant that format version 2 added with a longer one is a source like any other.</param>
    /// <param name="pipeline">The pipeline, or the selector that chooses it by the extension of the source.</param>
    /// <param name="cancellationToken">A token that cancels the add.</param>
    /// <returns>The variants that the add stored, in pre-order: the variant first, then each variant it declares with the variants those declare. An
    /// alias is given by the data file it resolves to.</returns>
    /// <remarks>
    /// <para>
    /// The public add of a variant (<see cref="FileRepo.AddVariantAsync(FileId, string, string?, IFileProcessingPipelineSelector, CancellationToken)"/>
    /// and its other forms) is this, and documents it as <see cref="IFileRepo"/> does.</para>
    /// <para>
    /// In order:</para>
    /// <list type="number">
    /// <item>The instance must not be disposed, and the variant IDs are checked: the tree may not name a variant twice, and each ID has at most
    /// <see cref="MaxVariantIdLength"/> characters. The ID of the variant is checked before anything else, and those that the pipeline declares once
    /// it is chosen.</item>
    /// <item>The lock is made sure of, which is the implicit open of an instance that is not open yet, before the group is read for anything, the
    /// choice of the pipeline by the extension of the source included. Then the floor of free space (see
    /// <see cref="RepoOwner.EnsureFreeSpaceForAdd"/>).</item>
    /// <item>The locks of the variants it creates and of its source are taken, in ordinal order, and only if they are free.</item>
    /// <item>The group is read: the file must exist, no variant it creates may exist, and none may be retired and not yet tidied away; the source must
    /// exist. A malformed or dangling alias in the slot of a variant it creates is an empty slot. Two entries of one of those variants, or of the
    /// source, fail the add.</item>
    /// <item>The pipelines run in working directories of their own, under no file lock, and their data files are flushed there.</item>
    /// <item>The lock is made sure of again, ownership is confirmed, and the file's lock is taken.</item>
    /// <item>Under it the group is read again. A variant that has come to exist, or an alias whose data file has gone, makes the add start again from
    /// its source. Then a touch is written for each variant it creates, a malformed or dangling alias in their slots is removed, and the files are
    /// moved in, which is the commit point. The group is tidied, and the file's lock given back.</item>
    /// <item>What the owner has queued is raised, and then the damage that the add found in the group, as its own corruption event: a malformed or
    /// dangling alias, or two entries of one variant, in a slot that it read (see <see cref="RepoEvents.RaiseOwnCorruption"/>). What a handler of the
    /// latter throws comes out of an add that succeeded, which stands all the same.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="ArgumentException">The ID of the variant, or of a variant that the pipeline declares, has more than
    /// <see cref="MaxVariantIdLength"/> characters, or the pipeline's tree names a variant twice. Nothing was done.</exception>
    /// <exception cref="RepoFileNotFoundException">The file, or its source variant, does not exist. A source that is a malformed or dangling alias does
    /// not exist.</exception>
    /// <exception cref="RepoCorruptedException">A variant that the add creates, or its source, has two entries in the group. Nothing was done.
    /// </exception>
    /// <exception cref="InvalidOperationException">A variant that the add creates exists already.</exception>
    /// <exception cref="RepoVariantPendingCleanupException">A variant that the add creates is retired and its leftover has not been tidied away yet,
    /// which a later run does, or its data file stays because an alias of a variant that is not retired names it.</exception>
    /// <exception cref="TimeoutException">A variant's lock is held by another operation, or the repository lock could not be had within the usual
    /// access wait.</exception>
    /// <exception cref="RepoInsufficientFreeSpaceException">The free space of the repository's volume is below the floor.</exception>
    /// <exception cref="IOException">The add failed, which includes an ownership check that failed before it changed the group.</exception>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> AddAsync(
        FileId fileId, string variantId, string? sourceVariantId, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken = default)
    {
        return new(cancellationToken, async (token, progressCallback) =>
            (await AddCoreAsync(fileId, variantId, sourceVariantId, pipeline, AddMode.Add, progressCallback, token).ConfigureAwait(false))!);
    }

    /// <summary>
    /// Adds a variant of a file as <see cref="AddAsync"/> does, unless a lock of a variant is held or a variant that it creates exists already, in which
    /// case it adds nothing and returns <see langword="null"/>.
    /// </summary>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>?> TryAddAsync(
        FileId fileId, string variantId, string? sourceVariantId, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken = default)
    {
        return new(cancellationToken, async (token, progressCallback) =>
            await AddCoreAsync(fileId, variantId, sourceVariantId, pipeline, AddMode.Try, progressCallback, token).ConfigureAwait(false));
    }

    /// <summary>
    /// Returns the variant of a file and the variants that its pipeline declares, adding those that do not exist as <see cref="AddAsync"/> does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If every one of them exists, they are returned from one read of the group, made once the lock is made sure of as for every operation, without the
    /// locks of the variants or a floor of free space. Otherwise the add waits for the variant locks, keeps the variants that exist, and runs the
    /// pipelines of the others against the data file of their parent.</para>
    /// <para>
    /// The IDs are held to <see cref="MaxVariantIdLength"/> characters as those of an add are, whether the variants exist or not: a call whose
    /// arguments are valid for one file is valid for every file. A variant that format version 2 added with a longer ID is fetched.</para>
    /// </remarks>
    public TaskWithProgress<IReadOnlyList<RepoFileInfo>> GetOrAddAsync(
        FileId fileId, string variantId, string? sourceVariantId, IFileProcessingPipelineSelector pipeline, CancellationToken cancellationToken = default)
    {
        return new(cancellationToken, async (token, progressCallback) =>
            (await AddCoreAsync(fileId, variantId, sourceVariantId, pipeline, AddMode.GetOrAdd, progressCallback, token).ConfigureAwait(false))!);
    }

    // The variants that an add brings into existence, in pre-order, which is the order its pipelines run in: the variant and every variant its pipeline
    // declares. Each that the pipeline declares is checked here, before anything is done: the tree names no variant twice, and no ID is longer than a
    // new one may be. The variant's own ID is checked before the pipeline is chosen.
    private static List<string> GetDeclaredVariants(string variantId, FileProcessingPipeline pipeline)
    {
        var declared = new List<string>(pipeline.AllVariants.Count + 1) { variantId };

        foreach (var variant in pipeline.AllVariants)
        {
            if (variant.VariantId == variantId)
                throw new ArgumentException($"Pipeline variants processing tree contains duplicate variant ID '{variant.VariantId}'.", nameof(pipeline));

            ThrowIfTooLongForAdd(variant.VariantId, nameof(pipeline));
            declared.Add(variant.VariantId);
        }

        return declared;
    }

    // The limit on the ID of a new variant (decision 81), which is checked where a variant is defined and nowhere else, so that a variant that format
    // version 2 added with a longer ID is still read, fetched, retired and tidied by it.
    internal static void ThrowIfTooLongForAdd(string variantId, string paramName)
    {
        if (variantId.Length > MaxVariantIdLength)
        {
            throw new ArgumentException(
                $"The ID of a new variant can have at most {MaxVariantIdLength} characters, and '{variantId}' has {variantId.Length}.", paramName);
        }
    }

    private async Task<IReadOnlyList<RepoFileInfo>?> AddCoreAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector selector,
        AddMode mode,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        // First, and in the asynchronous part of the work, as for every operation of the public class (see FileRepo.ThrowIfDisposed).
        if (_owner.IsDisposed)
            throw new ObjectDisposedException(RepoOwner.DisposedObjectName);

        // The damage that the add finds in the group, each once, which it raises at its end as its own corruption event.
        var found = new List<RepoGroupDamage>();
        IReadOnlyList<RepoFileInfo>? result;

        try
        {
            result = await AddWithRestartsAsync(fileId, variantId, sourceVariantId, selector, mode, found, progressCallback, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            _owner.Events.RaiseQueued();
            _owner.Events.RaiseOwnCorruption(found, isCallFailing: true);
            throw;
        }

        _owner.Events.RaiseQueued();
        _owner.Events.RaiseOwnCorruption(found, isCallFailing: false);

        return result;
    }

    private async Task<IReadOnlyList<RepoFileInfo>?> AddWithRestartsAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        IFileProcessingPipelineSelector selector,
        AddMode mode,
        List<RepoGroupDamage> found,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        variantId = Utilities.VariantId.Normalize(variantId);
        sourceVariantId = sourceVariantId is null ? null : Utilities.VariantId.Normalize(sourceVariantId);

        // The source is read, not defined, and is not held to the limit.
        ThrowIfTooLongForAdd(variantId, nameof(variantId));

        var listing = new RepoGroupListing();

        for (int restarts = 0; ; restarts++)
        {
            if (restarts > MaxRestarts)
            {
                throw new IOException(
                    $"File ID '{fileId}' kept changing under the add of variant '{variantId}', which started again {MaxRestarts} times and then gave " +
                    $"up. Retry the operation.");
            }

            // Before the group is read for anything: an instance that is not open yet is opened, as for a fetch (the plan's 5.5), so that a repository
            // that cannot be reached is a timeout and not a file that is not found.
            await _owner.EnsureLockAsync(cancellationToken).ConfigureAwait(false);

            var pipeline = SelectPipeline(fileId, sourceVariantId, selector, listing, found);
            var declared = GetDeclaredVariants(variantId, pipeline);

            // A get-or-add whose variants all exist returns them from one read, with no lock. A read that finds a variant missing, or a slot that is
            // not steady, goes on to take the locks.
            if (mode is AddMode.GetOrAdd && TryGetExisting(fileId, declared, listing, found) is { } existing)
                return existing;

            // The floor of free space: the first thing an add does before its pipeline writes anything to the working directory (decision 119).
            _owner.EnsureFreeSpaceForAdd();

            var attempt = await AddLockedAsync(
                fileId, variantId, sourceVariantId, pipeline, declared, mode, listing, found, progressCallback, cancellationToken).ConfigureAwait(false);

            if (!attempt.IsRestart)
                return attempt.Result;
        }
    }

    // The pipeline of the variant: the provider's, or the one that the selector chooses by the extension of the data file that the source resolves to,
    // which is read without a lock.
    private FileProcessingPipeline SelectPipeline(
        FileId fileId, string? sourceVariantId, IFileProcessingPipelineSelector selector, RepoGroupListing listing, List<RepoGroupDamage> found)
    {
        if (selector is IFileProcessingPipelineProvider provider)
            return provider.GetPipeline();

        if (listing.ReadSteady(_owner.Layout, fileId.Guid, sourceVariantId is null ? [] : [sourceVariantId]) is not RepoGroupState.Live)
            throw CreateGroupNotFoundException(fileId);

        var source = ResolveSource(fileId, sourceVariantId, listing, found);
        return selector.GetPipeline(source.Extension);
    }

    // The infos of every declared variant if all of them exist, from a steady read of the group; otherwise null. A slot that holds a malformed or a
    // dangling alias is one that does not exist here: the add under the locks reads it again and reports it. A slot that holds two entries fails the
    // add here, as it does under the locks, before the add looks at the free space or waits for a lock.
    private List<RepoFileInfo>? TryGetExisting(FileId fileId, List<string> declared, RepoGroupListing listing, List<RepoGroupDamage> found)
    {
        if (listing.ReadSteady(_owner.Layout, fileId.Guid, declared) is not RepoGroupState.Live)
            return null;

        var infos = new List<RepoFileInfo>(declared.Count);

        foreach (string declaredId in declared)
        {
            var slot = listing.GetSlot(declaredId);

            if (slot.Kind is RepoVariantSlotKind.Duplicate)
                throw RepoGroupDamage.AddFromSlot(found, fileId, declaredId, slot)!.Value.CreateException();

            if (!slot.Exists)
                return null;

            infos.Add(new RepoFileInfo(fileId, declaredId, GetGroupFile(fileId.Guid, slot.DataName!)));
        }

        return infos;
    }

    // The data file that the source resolves to in the listing, with the variant whose data file it is and its extension: what an alias names. A source
    // that holds damage is noted, for the add's own corruption event.
    private (IAbsoluteFilePath File, string RootVariantId, string Extension) ResolveSource(
        FileId fileId, string? sourceVariantId, RepoGroupListing listing, List<RepoGroupDamage> found)
    {
        if (sourceVariantId is null)
        {
            var main = listing.GetMainSlot();

            if (main.Kind is RepoVariantSlotKind.Duplicate)
                throw RepoGroupDamage.AddFromSlot(found, fileId, null, main)!.Value.CreateException();

            if (main.Kind is not RepoVariantSlotKind.Data)
                throw CreateFileNotFoundException(fileId);

            var file = GetGroupFile(fileId.Guid, main.Name!);
            return (file, FileRepoPaths.MainFileName, file.Extension);
        }

        var slot = listing.GetSlot(sourceVariantId);
        var damage = RepoGroupDamage.AddFromSlot(found, fileId, sourceVariantId, slot);

        switch (slot.Kind)
        {
            case RepoVariantSlotKind.Data:
            {
                var file = GetGroupFile(fileId.Guid, slot.Name!);
                return (file, sourceVariantId, file.Extension);
            }

            case RepoVariantSlotKind.Alias:
                return (GetGroupFile(fileId.Guid, slot.DataName!), slot.SourceVariantId ?? FileRepoPaths.MainFileName, slot.SourceExtension!);

            case RepoVariantSlotKind.DanglingAlias:
                throw new RepoFileNotFoundException($"File ID '{fileId}' source variant '{sourceVariantId}' alias points to missing data file.");

            case RepoVariantSlotKind.Duplicate:
                throw damage!.Value.CreateException();

            default:
                // Missing, retired, or a malformed alias. A retired source does not exist: it is unreadable from the moment it is retired (decision 66).
                throw new RepoFileNotFoundException($"File ID '{fileId}' or its source variant '{sourceVariantId}' was not found.");
        }
    }

    // The add under its variant locks. Returns its result, or that it starts again from its source, with every lock given back.
    private async Task<AddAttempt> AddLockedAsync(
        FileId fileId,
        string variantId,
        string? sourceVariantId,
        FileProcessingPipeline pipeline,
        List<string> declared,
        AddMode mode,
        RepoGroupListing listing,
        List<RepoGroupDamage> found,
        Func<ProgressValue, ValueTask>? progressCallback,
        CancellationToken cancellationToken)
    {
        var fileGuid = fileId.Guid;

        // The source is locked with the variants that the add creates, so that it cannot be retired while the pipelines read it.
        var lockIds = new SortedSet<string>(declared, StringComparer.Ordinal);

        if (sourceVariantId is not null)
            lockIds.Add(sourceVariantId);

        List<KeyLock<(Guid File, string Variant)>> locks;

        try
        {
            locks = await LockVariantsAsync(fileGuid, lockIds, mode is AddMode.GetOrAdd ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException) when (mode is AddMode.Try)
        {
            return new(Result: null);
        }

        try
        {
            if (listing.ReadSteady(_owner.Layout, fileGuid, lockIds) is not RepoGroupState.Live)
                throw CreateGroupNotFoundException(fileId);

            // The slots of the variants that the add creates: those that exist are kept by a get-or-add and collide otherwise, a malformed or dangling
            // alias is an empty slot whose alias is removed before the move, and two entries fail the add before anything is written. The damage is
            // noted for the add's own corruption event.
            Dictionary<string, RepoVariantSlot>? existing = null;
            List<string>? broken = null;

            foreach (string declaredId in declared)
            {
                var slot = listing.GetSlot(declaredId);
                var damage = RepoGroupDamage.AddFromSlot(found, fileId, declaredId, slot);

                switch (slot.Kind)
                {
                    case RepoVariantSlotKind.Retired:
                        throw CreatePendingCleanupException(fileId, declaredId, listing);

                    case RepoVariantSlotKind.Duplicate:
                        throw damage!.Value.CreateException();

                    case RepoVariantSlotKind.MalformedAlias or RepoVariantSlotKind.DanglingAlias:
                        (broken ??= []).Add(slot.Name!);
                        break;

                    case RepoVariantSlotKind.Data or RepoVariantSlotKind.Alias:
                        (existing ??= new(StringComparer.Ordinal)).Add(declaredId, slot);
                        break;
                }
            }

            if (mode is not AddMode.GetOrAdd && existing is not null)
            {
                if (mode is AddMode.Try)
                    return new(Result: null);

                foreach (string declaredId in declared)
                {
                    if (existing.ContainsKey(declaredId))
                        throw new InvalidOperationException($"File ID '{fileId}' variant '{declaredId}' already exists.");
                }
            }

            var source = ResolveSource(fileId, sourceVariantId, listing, found);
            var add = new RepoVariantAdd(_owner, fileId, progressCallback, cancellationToken);

            try
            {
                await add.RunAsync(source.File, source.RootVariantId, source.Extension, variantId, pipeline, mode is AddMode.GetOrAdd ? existing : null)
                    .ConfigureAwait(false);

                // Out of the file's lock, which covers only the step from the touch to the change.
                add.FlushNewDataFiles();

                StepHook?.Invoke(RepoVariantStep.AddPipelinesCompleted, fileGuid);

                // Every variant existed by the time the locks were had: a get-or-add that the read without a lock did not find whole.
                if (!add.HasNewFiles)
                    return new(add.CreateInfos());

                // The pipelines can have run for minutes, in which the session can have ended. The next operation of the application makes the take, and
                // this is one, as the add of a transaction has it. Not under the file's lock: a take waits for the locks of the files that its session
                // start removes.
                await _owner.EnsureLockAsync(cancellationToken).ConfigureAwait(false);

                using (await LockFileAsync(fileGuid, cancellationToken).ConfigureAwait(false))
                {
                    if (!CheckLocked(fileId, add, broken, listing))
                        return AddAttempt.Restart;

                    StepHook?.Invoke(RepoVariantStep.AddFileLocked, fileGuid);

                    // ACTS BY PATH: the touches are written, the broken aliases removed and the files moved into the group. The check made before the
                    // file's lock was taken covers it (see LockFileAsync).
                    var touches = new List<TouchMarker>();

                    foreach (var entry in add.GetNewEntries())
                        touches.Add(TouchMarker.ForVariant(fileGuid, entry.VariantId));

                    WriteTouches(touches);

                    StepHook?.Invoke(RepoVariantStep.AddTouched, fileGuid);

                    // A broken alias that something outside the library holds open can stay listed after this, where the file system removes a
                    // name only once its last handle is closed: the slot then reads as two entries until that handle is closed.
                    if (broken is not null)
                    {
                        foreach (string name in broken)
                            GetGroupFile(fileGuid, name).Delete(ignoreNotFound: true);
                    }

                    add.MoveIn();

                    StepHook?.Invoke(RepoVariantStep.AddMovedIn, fileGuid);

                    // Straight after the commit point, under the file's lock (decision 66). What it cannot remove waits for the run that the touches bring.
                    RepoGroupTidy.TidyLocked(_owner, fileGuid, listing);
                }

                return new(add.CreateInfos());
            }
            finally
            {
                await add.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseVariants(locks);
        }
    }

    // MUST BE CALLED WITH THE FILE'S LOCK HELD. Reads the group again, which nothing in this instance can have changed under the variant locks, so that
    // what another instance did while this one may not have owned the repository is seen before anything is written (the plan's 8.3). Returns false if
    // the add has to start again from its source: a slot that it fills is no longer as it was read, a variant that it kept is no longer there, or a data
    // file that one of its aliases names has gone, so that what the pipelines made of the old source says nothing about the new one.
    private bool CheckLocked(FileId fileId, RepoVariantAdd add, List<string>? broken, RepoGroupListing listing)
    {
        if (listing.Read(_owner.Layout, fileId.Guid) is not RepoGroupState.Live)
            throw CreateGroupNotFoundException(fileId);

        foreach (var (variantId, name) in add.GetExistingEntries())
        {
            if (listing.GetSlot(variantId) is not { Exists: true } slot || slot.Name != name)
                return false;
        }

        foreach (var entry in add.GetNewEntries())
        {
            var slot = listing.GetSlot(entry.VariantId);

            if (slot.Kind is not RepoVariantSlotKind.Missing && !(slot.Kind is RepoVariantSlotKind.MalformedAlias or RepoVariantSlotKind.DanglingAlias &&
                broken is not null && broken.Contains(slot.Name!)))
            {
                return false;
            }

            if (entry.IsAlias && !listing.HasDataFile(entry.Target) && !IsNewDataFile(add, entry.Target))
                return false;
        }

        return true;

        static bool IsNewDataFile(RepoVariantAdd add, string name)
        {
            foreach (var entry in add.GetNewEntries())
            {
                if (!entry.IsAlias && entry.Name == name)
                    return true;
            }

            return false;
        }
    }

    // Why a retired variant's ID cannot be added. While an alias of a variant that is not retired names the data file of the retired variant, that file
    // stays, since no alias is promoted (decision 30), and it has the name that a new data file of the ID would take: no run frees the ID, only the
    // retirement of those variants does. Otherwise a leftover waits for the tidy.
    private static RepoVariantPendingCleanupException CreatePendingCleanupException(FileId fileId, string variantId, RepoGroupListing listing)
    {
        string? dataName = null;

        for (int i = 0; i < listing.Count; i++)
        {
            if (listing[i] is { Kind: RepoGroupEntryKind.Data } entry && entry.VariantId == variantId)
                dataName = entry.Name;
        }

        List<string>? naming = null;

        for (int i = 0; dataName is not null && i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry.Kind is RepoGroupEntryKind.Alias && entry.AliasTarget == dataName && entry.VariantId != variantId &&
                listing.GetSlot(entry.VariantId!).Kind is not RepoVariantSlotKind.Retired)
            {
                (naming ??= []).Add(entry.VariantId!);
            }
        }

        if (naming is not null)
        {
            naming.Sort(StringComparer.Ordinal);

            return new(
                $"File ID '{fileId}' variant '{variantId}' is retired, and its data file is still the data of the variants that are aliases of it: " +
                $"'{string.Join("', '", naming)}'. The ID cannot be added again until those variants are retired too.");
        }

        return new(
            $"File ID '{fileId}' variant '{variantId}' is retired, and what its retirement left in the group has not been removed yet, which the next " +
            $"housekeeping run does. The ID cannot be added again until then.");
    }

    // What one attempt of an add came to: its result, which is null for a try that added nothing, or that it starts again.
    private readonly record struct AddAttempt(IReadOnlyList<RepoFileInfo>? Result, bool IsRestart = false)
    {
        public static AddAttempt Restart => new(null, IsRestart: true);
    }
}
