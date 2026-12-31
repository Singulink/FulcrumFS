using System.Diagnostics;

namespace FulcrumFS;

/// <summary>
/// The files of one add of a transaction of a format version 3 repository: the main file and the variants that its pipeline declares, made in
/// working directories of their own and then moved into the group of the new file.
/// </summary>
/// <remarks>
/// <para>
/// An add has two halves, and this type is both without the journal between them. <see cref="RunAsync"/> runs the pipelines in the working
/// directory, with no lock held and nothing in the journal: until the files are moved in, an add has nothing on disk but its working directories.
/// <see cref="MoveIn"/> creates the group and moves the files into it, which the transaction calls under the file's lock once the line of the add
/// is in the journal and has had its confirmed flush.</para>
/// <para>
/// <b>Each working directory is reserved</b> (see <see cref="RepoTempDirectory.Reserve"/>) from before it is created until its processing context
/// has been disposed, which deletes it, so that no clearing of the working directory by a session start or a run touches it. Its name has never
/// been used, so an add that runs across a change of session goes on using it.</para>
/// <para>
/// <b>The new file has no ID while the pipelines run.</b> The transaction generates it once their results are ready, and gives it to
/// <see cref="MoveIn"/>. The working directories are named after an ID of the add's own, which nothing else uses.</para>
/// <para>
/// <b>ACTS BY PATH, WITH NO OWNERSHIP CHECK: the working directories are created, written and deleted.</b> None is needed, so an add makes none
/// before its pipeline. A working directory has a name that is never used twice, whichever instance made it, and nothing reads a name back: it
/// is used only through the path that was handed out here. So one that an instance without the repository lock creates changes nothing for the
/// owner, whose session start and runs clear whatever they have not reserved themselves, and deleting it removes nothing that anyone else made.
/// What gives the files a meaning is the move into the group, which has its cover (see <see cref="MoveIn"/>).</para>
/// <para>
/// <b>What is written into the group</b> are the generation 0 names of format version 3 (see <see cref="RepoGroupEntryName"/>), which are what format
/// version 2 writes for a new file: the main file <c>$main{ext}</c>, a data file <c>{variant}{ext}</c> for each variant, and an alias
/// <c>{variant}.{source}.{sourceExt}.alias</c> for a variant whose pipeline left its source unchanged, which is always stored as one. Nothing of
/// the file exists yet, so every variant of it starts at generation 0.</para>
/// <para>
/// Not thread-safe: one add uses one instance, under the lock of its transaction.</para>
/// </remarks>
internal sealed class RepoFileAdd : IAsyncDisposable
{
    private readonly RepoOwner _owner;
    private readonly Func<ProgressValue, ValueTask>? _progressCallback;
    private readonly CancellationToken _cancellationToken;

    // What the names of the working directories of the add begin with, so that they can be told from those of another add.
    private readonly Guid _workingId = Guid.NewGuid();

    // Every node whose context was created, in the order the pipelines ran: the main file first. A node is in the list from the moment its working
    // directory is reserved, so that one dispose releases everything whatever the add came to.
    private readonly List<Node> _nodes = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoFileAdd"/> class.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="progressCallback">A callback that receives the progress of the pipelines, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">A token that cancels the pipelines and the move.</param>
    public RepoFileAdd(RepoOwner owner, Func<ProgressValue, ValueTask>? progressCallback, CancellationToken cancellationToken)
    {
        _owner = owner;
        _progressCallback = progressCallback;
        _cancellationToken = cancellationToken;
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="MoveIn"/> found a group under the new file's ID that it had not created: the ID is taken by
    /// another file. The add has then put nothing into that group, and whoever cleans up after the add must leave the group alone.
    /// </summary>
    public bool FoundForeignGroup { get; private set; }

    /// <summary>
    /// Creates the exception of an add whose new file ID turned out to be taken.
    /// </summary>
    public static IOException CreateIdTakenException(FileId fileId)
    {
        return new IOException($"The new file ID '{fileId}' is already in use in the repository. Nothing was added, and the add can be made again.");
    }

    /// <summary>
    /// Throws if the tree of variants that a pipeline declares names a variant twice, or names one whose ID is longer than a new variant's can be
    /// (<see cref="RepoVariants.MaxVariantIdLength"/>).
    /// </summary>
    public static void ValidateVariants(FileProcessingPipeline pipeline)
    {
        if (pipeline.Variants.Count is 0)
            return;

        AddVariantIds(pipeline, new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>
    /// Runs the pipeline of the main file and of each variant it declares, each in a working directory of its own.
    /// </summary>
    /// <param name="source">The source stream, which the processing context of the main file takes over.</param>
    /// <param name="extension">The normalized extension of the source.</param>
    /// <param name="pipeline">The pipeline of the main file.</param>
    public Task RunAsync(AddSourceStream source, string extension, FileProcessingPipeline pipeline)
    {
        return RunNodeAsync(source, fileSource: null, FileRepoPaths.MainFileName, extension, variantId: null, pipeline);
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD, once the line of the add is in the journal and has had its confirmed flush. Creates the group,
    /// moves the files into it and makes them durable, and returns the result of the add.
    /// </summary>
    /// <param name="fileId">The ID of the new file, which the line of the add lists.</param>
    /// <param name="hook">Called once the files are in the group and not flushed yet, for the tests; <see langword="null"/> in production use.</param>
    /// <remarks>
    /// <para>
    /// <b>ACTS BY PATH: the group is created and files are moved into it. The confirmed flush of the line of the add covers it,</b> which is the
    /// caller's to have waited for (see <see cref="JournalEngine.AddAsync"/>): the line was on disk, and the instance was the owner by a check
    /// that began after it was, so any instance that took the repository lock since reads the line and rolls the transaction back.</para>
    /// <para>
    /// The add must be durable before its file ID is handed out. Each data file is flushed at its destination, which covers its data, its metadata
    /// and the rename into place. Nobody else can see the file ID yet, so nothing holds these files open. Then the directories are flushed, from
    /// the group up to and including the files directory, because creating the group may have created both shard levels, and the entry of a
    /// directory is made durable by flushing the directory that holds it. That last flush is what makes the move durable.</para>
    /// <para>
    /// <b>The moves say what was there,</b> and nothing is looked at first. The main file is moved before the group is created. For a new file
    /// that move finds no directory to move into, and only then is the group created, with the directories above it that are missing, and the
    /// move made again. A move that succeeds at once, that finds its name taken, or that could only be made by copying, has found a group that
    /// this add did not create: the ID is taken by another file, although the caller's look before the line found none, which takes another
    /// process in the repository. The add then takes back the one file it may have moved, says so in <see cref="FoundForeignGroup"/> and
    /// throws.</para>
    /// <para>
    /// If this throws for any other reason, the group may be there in part. The caller removes it, under the same hold of the file's lock.</para>
    /// </remarks>
    /// <exception cref="IOException">The files could not be moved or flushed, or the ID is taken (see <see cref="FoundForeignGroup"/>).</exception>
    public RepoFileGroupInfo MoveIn(FileId fileId, Action? hook)
    {
        Debug.Assert(_nodes.Count >= 1 && _nodes[0].VariantId is null, "The main file is the first node of an add.");

        var layout = _owner.Layout;
        var group = layout.GetGroupDirectory(fileId.Guid);

        bool isGroupCreated = false;

        foreach (var node in _nodes)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            var source = node.Path!;
            var destination = group.CombineFile(GetGroupEntryName(node), PathOptions.None);
            var result = source.TryMoveToExclusive(destination);

            if (!isGroupCreated)
            {
                if (result.Status is FileMoveStatus.Moved)
                {
                    // Into a directory that this add did not create. The file is taken back, so that nothing of this add is left in the group.
                    destination.TryDelete();
                    FoundForeignGroup = true;
                }
                else if (result.Status is FileMoveStatus.DestinationDirectoryNotFound)
                {
                    // What a new file finds: there is no group yet. Creating it creates the directories above it that are missing.
                    group.Create();
                    isGroupCreated = true;
                    result = source.TryMoveToExclusive(destination);
                }
                else if (result.Status is FileMoveStatus.RequiresCopy)
                {
                    // A move is only refused for that into a directory that is there, and this add did not create it.
                    FoundForeignGroup = true;
                }
            }

            // A name that is taken in a group that this add has just created is another file's too: nothing of this add has that name.
            if (FoundForeignGroup || result.Status is FileMoveStatus.DestinationExists)
            {
                FoundForeignGroup = true;
                throw CreateIdTakenException(fileId);
            }

            result.ThrowIfFailed();

            node.Path = destination;
        }

        hook?.Invoke();

        // An alias is an empty file: the flush of the group's directory covers it. The flush of a data file gives its length, which the result
        // keeps, so that a caller that records it costs no further I/O.
        foreach (var node in _nodes)
        {
            if (!node.IsAlias)
                node.Length = DurableIO.FlushFile(node.Path!);
        }

        // On Windows the flushes of the data files, which were moved in before, have covered the directories (see the remarks of DurableIO).
        for (var directory = group; !directory.Equals(layout.FilesDirectory); directory = directory.ParentDirectory!)
            DurableIO.FlushDirectory(directory, isCoveredByFileFlush: true);

        DurableIO.FlushDirectory(layout.FilesDirectory, isCoveredByFileFlush: true);

        var main = CreateInfo(fileId, _nodes[0]);

        if (_nodes.Count is 1)
            return new RepoFileGroupInfo(main, []);

        var variants = new RepoFileInfo[_nodes.Count - 1];

        for (int i = 1; i < _nodes.Count; i++)
            variants[i - 1] = CreateInfo(fileId, _nodes[i]);

        return new RepoFileGroupInfo(main, variants);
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
                // A source that cannot be closed must not replace what the add came to. What is left of the working directory is removed by the
                // next clearing, once its reservation is released.
            }
            finally
            {
                node.Reservation.Dispose();
            }
        }

        _nodes.Clear();
    }

    private static void AddVariantIds(FileProcessingPipeline pipeline, HashSet<string> variantIds)
    {
        foreach (var variant in pipeline.Variants)
        {
            RepoVariants.ThrowIfTooLongForAdd(variant.VariantId, nameof(pipeline));

            if (!variantIds.Add(variant.VariantId))
                throw new ArgumentException($"Pipeline variants processing tree contains duplicate variant ID '{variant.VariantId}'.", nameof(pipeline));

            AddVariantIds(variant.Pipeline.GetPipeline(), variantIds);
        }
    }

    // The name of a node in the group, at generation 0: "$main{ext}" or "{variant}{ext}" for a data file, and "{variant}.{source}.{sourceExt}.alias"
    // for an alias, where the source is "$main" or the ID of the variant whose data file the alias resolves to (see RepoGroupEntryName).
    private static string GetGroupEntryName(Node node)
    {
        if (node.VariantId is null)
            return FileRepoPaths.MainFileName + node.Extension;

        if (!node.IsAlias)
            return RepoGroupEntryName.Data(node.VariantId, 0, node.Extension);

        string? sourceVariantId = node.RootVariantId is FileRepoPaths.MainFileName ? null : node.RootVariantId;
        return RepoGroupEntryName.Alias(node.VariantId, 0, sourceVariantId, 0, node.RootExtension);
    }

    // Runs the pipeline of one node, the main file or a variant, and then those of the variants it declares, which take its result as their
    // source. Exactly one of the two sources is given: the stream for the main file, and the result of its parent for a variant.
    private async Task RunNodeAsync(
        AddSourceStream? streamSource,
        IAbsoluteFilePath? fileSource,
        string parentRootVariantId,
        string parentRootExtension,
        string? variantId,
        FileProcessingPipeline pipeline)
    {
        Debug.Assert((streamSource is null) != (fileSource is null), "Exactly one of the two sources is given.");

        // Reserved before the context can create the directory, and entered in the list at once, so that it is released whatever happens next.
        var node = new Node(variantId, _owner.Temp.Reserve(_workingId));
        _nodes.Add(node);

        var workingDirectory = node.Reservation.Path;

        var context = streamSource is not null
            ? streamSource.CreateContext(variantId, workingDirectory, parentRootExtension, _cancellationToken)
            : new FileProcessingContext(variantId, workingDirectory, fileSource!, _cancellationToken);

        node.Context = context;

        // A main pipeline that changed nothing throws here if its mode says so, and is otherwise stored as it is: the main file is never an alias.
        await pipeline.ExecuteAsync(context, _progressCallback, knownRepoFileSource: fileSource is not null, isMainPipeline: variantId is null)
            .ConfigureAwait(false);

        if (variantId is not null && !context.HasChanges)
        {
            // No processor of the variant's pipeline reported a change, which is always so for a pipeline without processors. In place of a second copy
            // of the data, the variant is an empty alias that names the data file its source resolves to, and the result of the pipeline is not read.
            // An alias never names another alias, so the root of the parent is carried down. The variants of this one run against the unchanged source.
            workingDirectory.Create();

            node.IsAlias = true;
            node.RootVariantId = parentRootVariantId;
            node.RootExtension = parentRootExtension;
            node.Extension = FileRepoPaths.AliasMarkerExtension;

            var alias = workingDirectory.CombineFile(GetGroupEntryName(node), PathOptions.None);

            alias.TryCreateNew().ThrowIfFailed();

            // A processor may have left the source open as a stream on the parent's file, which would keep that file from being flushed on Windows.
            await context.ReleaseSourceAsync().ConfigureAwait(false);

            node.Path = alias;

            await RunVariantsAsync(pipeline, fileSource!, parentRootVariantId, parentRootExtension).ConfigureAwait(false);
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

        // The main file is known by its name, so it may have any extension.
        if (variantId is not null)
            RepoVariantAdd.ThrowIfMarkerExtension(fileId: null, variantId, context.Extension);

        node.Extension = context.Extension;
        node.RootVariantId = variantId ?? FileRepoPaths.MainFileName;
        node.RootExtension = context.Extension;
        node.Path = result;

        await RunVariantsAsync(pipeline, result, node.RootVariantId, node.RootExtension).ConfigureAwait(false);
    }

    private async Task RunVariantsAsync(FileProcessingPipeline pipeline, IAbsoluteFilePath source, string rootVariantId, string rootExtension)
    {
        foreach (var variant in pipeline.Variants)
        {
            await RunNodeAsync(streamSource: null, source, rootVariantId, rootExtension, variant.VariantId, variant.Pipeline.GetPipeline())
                .ConfigureAwait(false);
        }
    }

    // The file that an add returns for a node. An alias is an addressable variant that resolves to its data file, so it is given by the path and the
    // size of that file, which is always one that this add stored: the alias itself is never handed out.
    private RepoFileInfo CreateInfo(FileId fileId, Node node)
    {
        if (!node.IsAlias)
            return new RepoFileInfo(fileId, node.VariantId, node.Path!, node.Length);

        foreach (var root in _nodes)
        {
            if (!root.IsAlias && root.RootVariantId == node.RootVariantId)
                return new RepoFileInfo(fileId, node.VariantId, root.Path!, root.Length);
        }

        throw new UnreachableException("An alias of a new file always resolves to a data file of the same add.");
    }

    private sealed class Node(string? variantId, RepoTempDirectory.Entry reservation)
    {
        public string? VariantId { get; } = variantId;

        // The reservation of the node's working directory.
        public RepoTempDirectory.Entry Reservation { get; } = reservation;

        public FileProcessingContext? Context { get; set; }

        // Where the node's file is: in its working directory once its pipeline has run, and in the group once it has been moved in.
        public IAbsoluteFilePath? Path { get; set; }

        // The extension of the node's file, with its dot, or the extension of an alias.
        public string Extension { get; set; } = string.Empty;

        public bool IsAlias { get; set; }

        // The data file that the node resolves to: "$main" or a variant ID, and that file's extension. For a data file that is the node itself.
        public string RootVariantId { get; set; } = FileRepoPaths.MainFileName;

        public string RootExtension { get; set; } = string.Empty;

        // The length of the data file, from the flush that made it durable.
        public long Length { get; set; } = -1;
    }
}
