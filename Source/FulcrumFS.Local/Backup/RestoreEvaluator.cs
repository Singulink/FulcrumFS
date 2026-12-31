namespace FulcrumFS.Backup;

/// <summary>
/// Says what becomes of each file in a restore, from the manifests of a chain, its indeterminate markers and the groups that it holds (the plan's section 11;
/// see <see cref="RestoreFileRecords"/> for the rules).
/// </summary>
/// <remarks>
/// <para>
/// The caller adds every committed manifest of the chain (<see cref="AddManifest"/>, in any order), also one at or below the run that the chain is trimmed
/// through: an interrupted trim can leave groups that only this manifest says are deleted. The plan of an apply is not a manifest and is not added. The caller
/// then reads the results in step with a walk of the chain's groups (<see cref="EvaluateAsync"/>). <see cref="RestoreSpanCheck"/> says beforehand whether the
/// chain can serve the span.</para>
/// <para>
/// <b>Every file is given that the chain holds or that anything names.</b> A group with no line in a manifest is old and live. A file with no group in the
/// chain is given as well, and <see cref="RestoreFileResult.IsInChain"/> tells the two apart.</para>
/// <para>
/// <b>A deletion that was reported twice.</b> The run after one that was interrupted reports its deletions again. Once the chain is trimmed through the first
/// report, the group is gone and only the second is left, which can lie in the span. So a file without a group whose deletion can be such a repeat is left out
/// (see <see cref="RestoreFileResult.IsLossPossible"/>). That records are gone shows in the headers: a manifest names the run before it, and none that was
/// added covers that run.</para>
/// <para>
/// <b>Rounds.</b> No more than a fixed number of manifests is open at once. When another is added, those that are open are merged into a temporary file, which
/// is itself a manifest, and the temporary files are merged in the same way until those that are left can be read at once. A chain with few manifests
/// needs no file. Apart from a buffer for each open manifest, only the markers are held in memory, at 16 bytes each, and three numbers for each manifest.</para>
/// <para>
/// <b>Damage can show only at the end</b> (see <see cref="ManifestMerge"/>). The results stand once the last has been read. A restore that fails before that
/// must not be completed.</para>
/// <para>
/// <b>No file is left open or left behind</b> once the results have been read to the end, a call has failed or been cancelled, the reading has been given up, or
/// the evaluator has been disposed, except one that could not be deleted. That one, and those that a crash leaves, go with the directory. The type is not
/// thread-safe.</para>
/// </remarks>
internal sealed class RestoreEvaluator : IDisposable
{
    private readonly Guid _chainId;
    private readonly RestoreSpan _span;
    private readonly Guid[] _markers;
    private readonly IAbsoluteDirectoryPath _tempDirectory;
    private readonly RestoreEvaluatorOptions _options;
    private readonly CancellationToken _cancellationToken;

    // The manifests that are open: first those that were added since the last round, and in the end those that the results are read from.
    private ManifestMerge _merge;

    // The temporary files that no merge has opened yet, the one that is being written included.
    private readonly Queue<IAbsoluteFilePath> _pieces = [];

    // The runs that each added manifest covers, and the one that it names before them, or zero.
    private readonly List<(long FirstRun, long LastRun, long PreviousRun)> _manifestRuns = [];

    private bool _isCompleted;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RestoreEvaluator"/> class. Nothing is created yet.
    /// </summary>
    /// <param name="chainId">The ID of the chain, which each of its manifests must name.</param>
    /// <param name="span">The runs of the restore.</param>
    /// <param name="markers">The <see cref="FileId.Guid"/> of each file that the chain holds an indeterminate marker for, in any order. They are listed by
    /// file ID and not in the order of the groups (see <see cref="BackupFileOrder"/>), so they are held and sorted.</param>
    /// <param name="tempDirectory">An existing directory for the temporary files, which belongs to the restore.</param>
    /// <param name="options">The bounds on what is open and held in memory at once.</param>
    /// <param name="cancellationToken">The token that every call on the evaluator observes.</param>
    public RestoreEvaluator(
        Guid chainId, RestoreSpan span, IEnumerable<Guid> markers, IAbsoluteDirectoryPath tempDirectory, RestoreEvaluatorOptions options,
        CancellationToken cancellationToken)
    {
        if (span == default)
            throw new ArgumentException("The default value is not a span.", nameof(span));

        options.Validate();

        _chainId = chainId;
        _span = span;
        _markers = [.. markers];
        _markers.AsSpan().Sort(BackupFileOrder.Compare);
        _tempDirectory = tempDirectory;
        _options = options;
        _cancellationToken = cancellationToken;
        _merge = new ManifestMerge(chainId, options.BufferSize);
    }

    /// <summary>
    /// Gets or sets the test hook that is given the stream of each temporary file that is written and returns the one to write to.
    /// <see langword="null"/> in all production use.
    /// </summary>
    internal Func<Stream, Stream>? WritingHook { get; set; }

    /// <summary>
    /// Adds a manifest.
    /// </summary>
    /// <param name="name">What the manifest is called in the message of an exception that says it is damaged, such as its key.</param>
    /// <param name="stream">The manifest, which the evaluator reads from its current position and disposes, also if this method throws.</param>
    /// <exception cref="InvalidDataException">The file is not a manifest, is damaged or is the manifest of another chain, or one that was added before is
    /// damaged.</exception>
    /// <exception cref="NotSupportedException">The manifest is of a newer version of the format.</exception>
    /// <exception cref="IOException">A manifest could not be read, or a temporary file could not be written.</exception>
    /// <exception cref="InvalidOperationException">The results have been asked for.</exception>
    public void AddManifest(string name, Stream stream)
    {
        try
        {
            EnsureAdding();
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        try
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (_merge.Count == _options.MaxOpenManifests)
                WriteOpenManifests();

            var header = _merge.Add(name, stream);
            _manifestRuns.Add((header.FirstRun, header.LastRun, header.Previous?.Run ?? 0));
        }
        catch
        {
            stream.Dispose();
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Ends the adding, and gives the result for each file, in the order of the groups. It is read once, and the evaluator is disposed when the reading ends.
    /// </summary>
    /// <param name="groups">The <see cref="FileId.Guid"/> of each group that the chain holds, each once, in the order of a walk of the chain (see
    /// <see cref="BackupFileOrder"/>). The walk goes on only once the result for a group has been taken, so the caller can copy the group from where the walk
    /// stands.</param>
    /// <exception cref="InvalidOperationException">The results have been asked for already.</exception>
    /// <remarks>
    /// The reading throws an <see cref="InvalidDataException"/> if a manifest is damaged or the groups are not in order, and an
    /// <see cref="IOException"/> if a manifest could not be read or a temporary file could not be written or read.
    /// </remarks>
    public IAsyncEnumerable<RestoreFileResult> EvaluateAsync(IAsyncEnumerable<Guid> groups)
    {
        EnsureAdding();
        _isCompleted = true;

        return ReadResultsAsync(groups);
    }

    /// <summary>
    /// Closes every manifest, and deletes every temporary file that is left.
    /// </summary>
    public void Dispose()
    {
        _isDisposed = true;
        _merge.Dispose();

        while (_pieces.TryDequeue(out var piece))
        {
            try
            {
                piece.TryDelete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static Guid? GetEarlier(Guid? x, Guid? y)
    {
        if (x is not { } first || y is not { } second)
            return x ?? y;

        return BackupFileOrder.Compare(first, second) <= 0 ? x : y;
    }

    private async IAsyncEnumerable<RestoreFileResult> ReadResultsAsync(IAsyncEnumerable<Guid> groups)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        try
        {
            MergePieces();
            long lastMissingRun = GetLastMissingRunBeforeSpan();

            var walk = groups.GetAsyncEnumerator(_cancellationToken);

            await using (walk.ConfigureAwait(false))
            {
                Guid? group = await walk.MoveNextAsync().ConfigureAwait(false) ? walk.Current : null;
                bool hasLine = _merge.TryRead(out var line);
                int markerIndex = 0;

                while (true)
                {
                    ObjectDisposedException.ThrowIf(_isDisposed, this);
                    _cancellationToken.ThrowIfCancellationRequested();

                    Guid? marker = markerIndex < _markers.Length ? _markers[markerIndex] : null;

                    if (GetEarlier(GetEarlier(group, hasLine ? line.FileGuid : null), marker) is not { } fileGuid)
                        break;

                    bool isInChain = group == fileGuid;
                    bool isMarked = marker == fileGuid;
                    var records = default(RestoreFileRecords);

                    while (hasLine && line.FileGuid == fileGuid)
                    {
                        records.Add(line, _span);
                        hasLine = _merge.TryRead(out line);
                    }

                    // The keys of the markers are unique, so there is one at most. A list that had one twice would give the file twice.
                    while (markerIndex < _markers.Length && _markers[markerIndex] == fileGuid)
                        markerIndex++;

                    var outcome = records.GetOutcome(_span, isMarked);
                    bool isLossPossible = outcome is not RestoreOutcome.LeftOut && !isInChain && !isMarked && records.CanRepeatDeletionOf(lastMissingRun);

                    yield return new RestoreFileResult(fileGuid, isLossPossible ? RestoreOutcome.LeftOut : outcome, isInChain)
                    {
                        HasDeletion = records.HasDeletion,
                        IsLossPossible = isLossPossible,
                    };

                    if (isInChain)
                    {
                        group = await walk.MoveNextAsync().ConfigureAwait(false) ? walk.Current : null;

                        // The lines of a group that comes too late have been passed already, and it would be taken for one that has none.
                        if (group is { } next && BackupFileOrder.Compare(fileGuid, next) >= 0)
                            throw new InvalidDataException($"The groups of the chain are not listed in order: '{next}' comes after '{fileGuid}'.");
                    }
                }
            }
        }
        finally
        {
            Dispose();
        }
    }

    // The last run before the span that a manifest names as the one before it and that none covers, or zero. It was trimmed, or its manifest is lost. One in the
    // span cannot have been trimmed.
    private long GetLastMissingRunBeforeSpan()
    {
        long lastMissingRun = 0;
        long coveredThrough = 0;

        foreach (var (_, lastRun, previousRun) in _manifestRuns.Order())
        {
            if (previousRun > coveredThrough && previousRun < _span.FirstRun)
                lastMissingRun = previousRun;

            coveredThrough = Math.Max(coveredThrough, lastRun);
        }

        return lastMissingRun;
    }

    // Merges temporary files, if there are any, until those that are left can be read at once, and opens these.
    private void MergePieces()
    {
        if (_pieces.Count is 0)
            return;

        if (_merge.Count > 0)
            WriteOpenManifests();

        while (_pieces.Count > _options.MaxOpenManifests)
        {
            // As many as can be open at once, or fewer if that is enough for the last merge.
            OpenPieces(Math.Min(_options.MaxOpenManifests, _pieces.Count - _options.MaxOpenManifests + 1));
            WriteOpenManifests();
        }

        OpenPieces(_pieces.Count);
    }

    private void OpenPieces(int count)
    {
        for (int i = 0; i < count; i++)
        {
            var piece = _pieces.Peek();

            // Closing the stream deletes the file, so from here on it goes with the merge.
            var stream = piece.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.DeleteOnClose);

            _pieces.Dequeue();
            _merge.Add(piece.Name, stream);
        }
    }

    // Merges the manifests that are open into a temporary file, which comes last, and closes them.
    private void WriteOpenManifests()
    {
        var piece = _tempDirectory.CombineFile($"{Guid.NewGuid():D}.tmp", PathOptions.None);

        // Before the file is created, so that it is deleted whatever fails from here on.
        _pieces.Enqueue(piece);

        using (var file = piece.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0))
        using (var writer = new ManifestWriter(WritingHook?.Invoke(file) ?? file, _merge.Header, _options.BufferSize))
        {
            while (_merge.TryRead(out var line))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                writer.Write(line);
            }

            // Nothing reads the byte change of a temporary file.
            writer.Complete(0);
        }

        _merge.Dispose();
        _merge = new ManifestMerge(_chainId, _options.BufferSize);
    }

    private void EnsureAdding()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        if (_isCompleted)
            throw new InvalidOperationException("The results have been asked for.");
    }
}
