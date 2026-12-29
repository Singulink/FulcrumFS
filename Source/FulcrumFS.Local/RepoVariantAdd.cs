using System.Diagnostics;

namespace FulcrumFS;

/// <summary>
/// The files of one variant add: the variant and the variants that its pipeline declares, made in working directories of their own from a file of the
/// group and then moved into the group (see <see cref="RepoVariants"/>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RunAsync"/> runs the pipelines in the working directory, under the operation's variant locks and no file lock. A variant that exists
/// already, which only a get-or-add keeps, is not run again: its variants run against the data file it resolves to.
/// <see cref="MoveIn"/> moves the new files into the group, which the operation calls under the file's lock once it has written its touches.</para>
/// <para>
/// <b>Each working directory is reserved</b> (see <see cref="RepoTempDirectory.Reserve"/>) from before it is created until its processing context has
/// been disposed, so that no clearing of the working directory touches it.</para>
/// <para>
/// <b>ACTS BY PATH, WITH NO OWNERSHIP CHECK: the working directories are created, written and deleted.</b> None is needed, for the reason that an add of
/// a transaction gives (see <see cref="RepoFileAdd"/>): the names are never used twice and nothing reads them back. What gives the files a meaning is
/// the move into the group, which has its cover (see <see cref="MoveIn"/>).</para>
/// <para>
/// <b>What is written into the group</b> (see <see cref="RepoGroupEntryName"/>): a data file <c>{variant}[@{g}]{ext}</c> for each variant, and an
/// alias <c>{variant}[@{g}].{source}[@{sg}].{sourceExt}.alias</c> for a variant whose pipeline left its source unchanged, which is always stored as
/// one. An alias names the exact data file its source resolves to, generation included, never another alias. The generation of each new file is
/// given under the file's lock, from the listing read there (see <see cref="AssignGenerations"/>), so the names in the group are known only then.</para>
/// <para>
/// Not thread-safe: one add uses one instance.</para>
/// </remarks>
internal sealed class RepoVariantAdd : IAsyncDisposable
{
    private readonly RepoOwner _owner;
    private readonly FileId _fileId;
    private readonly Func<ProgressValue, ValueTask>? _progressCallback;
    private readonly CancellationToken _cancellationToken;
    private readonly IAbsoluteDirectoryPath _group;

    // Every node, in the order the pipelines ran, which is pre-order: the variant first, then each variant it declares with the variants those declare.
    private readonly List<Node> _nodes = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoVariantAdd"/> class.
    /// </summary>
    public RepoVariantAdd(RepoOwner owner, FileId fileId, Func<ProgressValue, ValueTask>? progressCallback, CancellationToken cancellationToken)
    {
        _owner = owner;
        _fileId = fileId;
        _progressCallback = progressCallback;
        _cancellationToken = cancellationToken;
        _group = owner.Layout.GetGroupDirectory(fileId.Guid);
    }

    /// <summary>
    /// Gets a value indicating whether the add made a file: a variant that did not exist.
    /// </summary>
    public bool HasNewFiles
    {
        get
        {
            foreach (var node in _nodes)
            {
                if (!node.IsExisting)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Runs the pipeline of a variant and of each variant it declares, each in a working directory of its own.
    /// </summary>
    /// <param name="source">The data file of the source in the group.</param>
    /// <param name="sourceRootVariantId">The variant whose data file the source is, or <see langword="null"/> for the main file: what an alias of the
    /// variant names.</param>
    /// <param name="sourceRootGeneration">The generation of that data file; 0 for the main file.</param>
    /// <param name="sourceRootExtension">The extension of that data file, with its dot, or empty.</param>
    /// <param name="variantId">The normalized ID of the variant.</param>
    /// <param name="pipeline">The pipeline of the variant.</param>
    /// <param name="existing">The slots of the variants that exist and are kept, for a get-or-add; <see langword="null"/> otherwise.</param>
    public Task RunAsync(
        IAbsoluteFilePath source,
        string? sourceRootVariantId,
        int sourceRootGeneration,
        string sourceRootExtension,
        string variantId,
        FileProcessingPipeline pipeline,
        Dictionary<string, RepoVariantSlot>? existing)
    {
        // The version of the data file is read before the pipeline reads its content.
        var root = new Root(sourceRootVariantId, sourceRootGeneration, sourceRootExtension, FileVersion.Read(source), Node: null);
        return RunNodeAsync(source, root, variantId, pipeline, existing);
    }

    /// <summary>
    /// Flushes each new data file in its working directory, before the move: once it is in the group, a reader's handle, which shares reading and
    /// deletion only, would refuse the write access that a flush needs on Windows. The flush gives the length, which the result keeps.
    /// </summary>
    public void FlushNewDataFiles()
    {
        foreach (var node in _nodes)
        {
            if (!node.IsExisting && !node.IsAlias)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                node.Length = DurableIO.FlushFile(node.Path!);
            }
        }
    }

    /// <summary>
    /// Returns the IDs of the variants that the add makes, in the order the pipelines ran.
    /// </summary>
    public IEnumerable<string> GetNewVariantIds()
    {
        foreach (var node in _nodes)
        {
            if (!node.IsExisting)
                yield return node.VariantId;
        }
    }

    /// <summary>
    /// Returns the variants that exist already and are kept, with the names of their data files or aliases as they were read.
    /// </summary>
    public IEnumerable<(string VariantId, string Name)> GetExistingEntries()
    {
        foreach (var node in _nodes)
        {
            if (node.IsExisting)
                yield return (node.VariantId, node.ExistingName!);
        }
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD, with the listing read under it. Returns <see langword="false"/> if a data file that a new alias names,
    /// other than one that this add makes, is not in the group as it was before the pipelines ran: the source was replaced or removed meanwhile, and
    /// what they made of the old source says nothing about the new one (the plan's 8.3).
    /// </summary>
    /// <remarks>
    /// The name alone does not tell: numbering starts again at 0 once nothing of a variant remains, so a name can come back with other content. The
    /// file's write time and length are compared with it, as the plan's 8.2 has the file service do.
    /// </remarks>
    /// <param name="listing">The listing of the group, read under the file's lock.</param>
    public bool HasAliasTargets(RepoGroupListing listing)
    {
        foreach (var node in _nodes)
        {
            if (node.IsExisting || !node.IsAlias || node.Root.Node is not null)
                continue;

            string name = GetRootName(node.Root);

            if (!listing.HasDataFile(name) || node.Root.Version is not { } version || FileVersion.Read(_group.CombineFile(name, PathOptions.None)) != version)
                return false;
        }

        return true;
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD, with the listing read under it, before anything is written. Gives each new file of the add its
    /// generation: one more than the highest that its variant has in the listing, delete markers included, or 0 if nothing of the variant is there
    /// (the plan's 8.3). Whether the variant may exist is for the caller to decide before this; the generation does not depend on it. An alias then
    /// names the data file of this add at the generation that file gets.
    /// </summary>
    /// <param name="listing">The listing of the group, read under the file's lock.</param>
    /// <exception cref="InvalidOperationException">A variant has the highest generation that a name can have (<see cref="RepoGroupEntryName.MaxGeneration"/>)
    /// in the group already. Nothing was written.</exception>
    public void AssignGenerations(RepoGroupListing listing)
    {
        foreach (var node in _nodes)
        {
            if (node.IsExisting)
                continue;

            var slot = listing.GetSlot(node.VariantId);

            if (slot.Kind is RepoVariantSlotKind.Missing)
            {
                node.Generation = 0;
            }
            else if (slot.Generation < RepoGroupEntryName.MaxGeneration)
            {
                node.Generation = slot.Generation + 1;
            }
            else
            {
                throw new InvalidOperationException(
                    $"File ID '{_fileId}' variant '{node.VariantId}' has reached generation {RepoGroupEntryName.MaxGeneration}, the highest that the " +
                    $"repository can give, so it cannot be stored again until it has been retired and what is left of it in the group has been removed.");
            }
        }
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD, once the generations are given (see <see cref="AssignGenerations"/>) and the touches of the new
    /// variants are written. Moves the new files into the group in the order the pipelines ran, so that a data file is in place before an alias that
    /// names it, and flushes the group's directory. The move of each file commits its variant, and the move of the last file is the commit point of the
    /// add.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ACTS BY PATH: files are moved into the group.</b> The check that the operation made before it took the file's lock covers it.</para>
    /// <para>
    /// A move that fails throws, and the files moved before it stay: each is a variant that its touch covers, and an alias is never moved before the
    /// data file it names. A name that is taken throws too: its generation is above everything of its variant in the listing read under the lock, so
    /// only something outside the repository can have put it there.</para>
    /// </remarks>
    /// <param name="movedHook">The test hook that is called after each move, before the next one (see <see cref="RepoVariants.StepHook"/>);
    /// <see langword="null"/> in all production use.</param>
    /// <exception cref="IOException">A file could not be moved, or the group's directory could not be flushed.</exception>
    public void MoveIn(Action? movedHook = null)
    {
        bool isMoved = false;

        foreach (var node in _nodes)
        {
            if (node.IsExisting)
                continue;

            // No cancellation from here on: an add that has moved one file in moves them all, and does not report as cancelled what it half made.
            var destination = _group.CombineFile(GetGroupEntryName(node), PathOptions.None);
            var result = node.Path!.TryMoveToExclusive(destination);

            if (result.Status is FileMoveStatus.DestinationExists)
            {
                throw new IOException(
                    $"File ID '{_fileId}' has an entry named '{destination.Name}' that the repository did not write, so variant '{node.VariantId}' could " +
                    $"not be stored.");
            }

            result.ThrowIfFailed();

            node.Path = destination;
            isMoved = true;

            movedHook?.Invoke();
        }

        // The entries in the group's directory are made durable before the add returns: the Unix half, since NTFS records them in its log.
        if (isMoved)
            DurableIO.FlushDirectory(_group);
    }

    /// <summary>
    /// Returns the result of the add: each variant in the order the pipelines ran, by the data file it resolves to.
    /// </summary>
    /// <remarks>
    /// Each variant that the add made knows its size (see <see cref="IRepoFile.GetLengthAsync"/>). A new alias of a data file that was there before
    /// the add reads that file's size here, once it has been moved in: the alias keeps the data file in the group. If the size cannot be read, it is
    /// read when it is first needed, as for a variant that existed.
    /// </remarks>
    public List<RepoFileInfo> CreateInfos()
    {
        var infos = new List<RepoFileInfo>(_nodes.Count);

        foreach (var node in _nodes)
        {
            if (node.IsExisting)
            {
                // A variant that existed, which only a get-or-add keeps: the size is read when it is first needed.
                infos.Add(new RepoFileInfo(_fileId, node.VariantId, node.Path!));
            }
            else if (node.IsAlias && node.Root.Node is null)
            {
                var path = _group.CombineFile(GetRootName(node.Root), PathOptions.None);
                long length;

                try
                {
                    length = path.Length;
                }
                catch (IOException)
                {
                    infos.Add(new RepoFileInfo(_fileId, node.VariantId, path));
                    continue;
                }

                infos.Add(new RepoFileInfo(_fileId, node.VariantId, path, length));
            }
            else
            {
                var data = node.IsAlias ? node.Root.Node! : node;
                infos.Add(new RepoFileInfo(_fileId, node.VariantId, data.Path!, data.Length));
            }
        }

        return infos;
    }

    /// <summary>
    /// Disposes the processing contexts, which deletes their working directories, and releases the reservations of those directories.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            try
            {
                if (node.Context is { } context)
                    await context.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // A source that cannot be closed must not replace what the add came to. What is left of the working directory is removed by the next
                // clearing, once its reservation is released.
            }
            finally
            {
                node.Reservation.Dispose();
            }
        }

        _nodes.Clear();
    }

    // The name of a new node in the group at its generation (see RepoGroupEntryName): a data file, or an alias that names the data file its root is.
    private static string GetGroupEntryName(Node node)
    {
        if (!node.IsAlias)
            return RepoGroupEntryName.Data(node.VariantId, node.Generation, node.Extension);

        var root = node.Root;
        int rootGeneration = root.Node?.Generation ?? root.Generation;

        return RepoGroupEntryName.Alias(node.VariantId, node.Generation, root.VariantId, rootGeneration, root.Extension);
    }

    // The name in the group of the data file that a root is: a new data file of this add at its generation, the main file, or the data file of a
    // variant that was there.
    private static string GetRootName(Root root)
    {
        if (root.Node is { } node)
            return GetGroupEntryName(node);

        return root.VariantId is null ? FileRepoPaths.MainFileName + root.Extension : RepoGroupEntryName.Data(root.VariantId, root.Generation, root.Extension);
    }

    private async Task RunNodeAsync(
        IAbsoluteFilePath source,
        Root parentRoot,
        string variantId,
        FileProcessingPipeline pipeline,
        Dictionary<string, RepoVariantSlot>? existing)
    {
        if (existing is not null && existing.TryGetValue(variantId, out var slot))
        {
            // A get-or-add keeps a variant that exists: its variants run against the data file it resolves to, and an alias among them names that file.
            var data = _group.CombineFile(slot.DataName!, PathOptions.None);
            var kept = new Node(variantId, reservation: default)
            {
                IsExisting = true,
                ExistingName = slot.Name,
                Path = data,
                Extension = data.Extension,
                Root = slot.Kind is RepoVariantSlotKind.Alias
                    ? new Root(slot.SourceVariantId, slot.SourceGeneration, slot.SourceExtension!, FileVersion.Read(data), Node: null)
                    : new Root(variantId, slot.Generation, data.Extension, FileVersion.Read(data), Node: null),
            };

            _nodes.Add(kept);

            await RunVariantsAsync(pipeline, data, kept.Root, existing).ConfigureAwait(false);
            return;
        }

        // Reserved before the context can create the directory, and entered in the list at once, so that it is released whatever happens next.
        var node = new Node(variantId, _owner.Temp.Reserve(_fileId.Guid));
        _nodes.Add(node);

        var workingDirectory = node.Reservation.Path;
        var context = new FileProcessingContext(variantId, workingDirectory, source, _cancellationToken);

        node.Context = context;

        await pipeline.ExecuteAsync(context, _progressCallback, knownRepoFileSource: true, isMainPipeline: false).ConfigureAwait(false);

        if (!context.HasChanges)
        {
            // No processor of the pipeline reported a change, which is always so for a pipeline without processors. In place of a second copy of the
            // data, the variant is an empty alias that names the data file its source resolves to, and the result of the pipeline is not read. An alias
            // never names another alias, so the root of the parent is carried down. The variants of this one run against the unchanged source.
            workingDirectory.Create();

            node.IsAlias = true;
            node.Root = parentRoot;
            node.Extension = FileRepoPaths.AliasMarkerExtension;

            // Its name in the group is given by the move, once the generations are known (see AssignGenerations).
            var alias = workingDirectory.CombineFile(variantId + FileRepoPaths.AliasMarkerExtension, PathOptions.None);

            alias.TryCreateNew().ThrowIfFailed();

            // A processor may have left the source open as a stream on the parent's file, which would keep that file from being flushed or removed on
            // Windows.
            await context.ReleaseSourceAsync().ConfigureAwait(false);

            node.Path = alias;

            await RunVariantsAsync(pipeline, source, parentRoot, existing).ConfigureAwait(false);
            return;
        }

        var result = await context.GetSourceAsFileAsync().ConfigureAwait(false);

        // The result has to be in the working directory, so that the move into the group is a rename on one volume.
        if (!context.IsTempWorkingFile(result))
        {
            var workFile = context.GetNewWorkFile(context.Extension);

            workFile.ParentDirectory.Create();
            await result.CopyToAsync(workFile, _cancellationToken).ConfigureAwait(false);
            result = workFile;
            _cancellationToken.ThrowIfCancellationRequested();
        }

        Debug.Assert(context.IsTempWorkingFile(result), "The result of a variant is in its working directory.");

        ThrowIfMarkerExtension(_fileId, variantId, context.Extension);

        node.Extension = context.Extension;
        node.Root = new Root(variantId, 0, context.Extension, Version: null, node);
        node.Path = result;

        await RunVariantsAsync(pipeline, result, node.Root, existing).ConfigureAwait(false);
    }

    /// <summary>
    /// Throws if the result of a variant's pipeline has the extension of an alias, a delete marker or a rebase marker: a data file with it would be read
    /// as one, and a delete marker retires its variant.
    /// </summary>
    /// <param name="fileId">The ID of the file, or <see langword="null"/> for a new file, which has none while its pipelines run.</param>
    /// <param name="variantId">The ID of the variant.</param>
    /// <param name="extension">The extension of the result.</param>
    public static void ThrowIfMarkerExtension(FileId? fileId, string variantId, string extension)
    {
        if (RepoGroupEntry.IsMarkerExtension(extension))
        {
            string variant = fileId is null ? $"Variant '{variantId}' of the new file" : $"File ID '{fileId}' variant '{variantId}'";

            throw new InvalidOperationException(
                $"{variant} cannot be added with the extension '{extension}', which the repository uses for its own entries.");
        }
    }

    private async Task RunVariantsAsync(
        FileProcessingPipeline pipeline, IAbsoluteFilePath source, Root root, Dictionary<string, RepoVariantSlot>? existing)
    {
        foreach (var variant in pipeline.Variants)
        {
            await RunNodeAsync(source, root, variant.VariantId, variant.Pipeline.GetPipeline(), existing).ConfigureAwait(false);
        }
    }

    // The data file that a node resolves to. One that was in the group is known by the parts of its name: its variant, or null for the main file, its
    // generation and its extension, with its version, which is null if it was gone when it was read. A new data file of this add is known by its node,
    // whose generation is given only under the file's lock, and then the other parts are those of the node.
    private readonly record struct Root(string? VariantId, int Generation, string Extension, FileVersion? Version, Node? Node);

    // What tells a data file from another one that gets the same name after it: a data file is never written again once it is in the group.
    private readonly record struct FileVersion(DateTime WriteTimeUtc, long Length)
    {
        public static FileVersion? Read(IAbsoluteFilePath file)
        {
            var info = new FileInfo(file.PathExport);
            return info.Exists ? new(info.LastWriteTimeUtc, info.Length) : null;
        }
    }

    private sealed class Node(string variantId, RepoTempDirectory.Entry reservation)
    {
        public string VariantId { get; } = variantId;

        // The reservation of the node's working directory; none for a variant that existed.
        public RepoTempDirectory.Entry Reservation { get; } = reservation;

        public FileProcessingContext? Context { get; set; }

        // Whether the variant existed and is kept: a get-or-add makes nothing for it. Its data file or alias as it was read.
        public bool IsExisting { get; init; }

        public string? ExistingName { get; init; }

        // Where the node's file is: in its working directory once its pipeline has run, and in the group once it has been moved in. For a variant that
        // existed, the data file it resolves to.
        public IAbsoluteFilePath? Path { get; set; }

        // The extension of the node's file, with its dot, or the extension of an alias.
        public string Extension { get; set; } = string.Empty;

        public bool IsAlias { get; set; }

        // The generation that a new node's file gets in the group (see AssignGenerations).
        public int Generation { get; set; }

        // The data file that the node resolves to. For a new data file that is the node itself.
        public Root Root { get; set; }

        // The length of the data file, from the flush that made it durable.
        public long Length { get; set; } = -1;
    }
}
