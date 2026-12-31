namespace FulcrumFS;

/// <summary>
/// The report of a housekeeping run under a backup policy: takes what the run read about each file, in any order, and gives the lines of its change set, in
/// the order of a change set (the plan's 7.2 and 9.2).
/// </summary>
/// <remarks>
/// <para>
/// The run adds a candidate for everything that it reads and that can be reported (<see cref="Add"/>, in any order and as often as it meets it), completes
/// the report once it has read everything (<see cref="Complete"/>), and reads the lines (<see cref="TryRead"/>).</para>
/// <para>
/// <b>The rules.</b> A file that an unreported transaction is adding (<see cref="RepoReportCandidateKind.BeingAdded"/>) is left out entirely. Every other file
/// gets one line at most, by the first of these rules that applies:
/// <list type="number">
/// <item><c>D</c>, if it has a <see cref="RepoReportCandidateKind.Deleted"/> candidate and its group is in the files directory or the retained
/// directory.</item>
/// <item>No line, if it has a <see cref="RepoReportCandidateKind.DeletionReported"/> candidate. An earlier run reported its deletion, and nothing that is
/// reported after a deletion changes it: an <c>I</c> would mark the file in a chain as indeterminate with nothing to come that ends that.</item>
/// <item><c>I</c>, if it is unresolved, its group is in the files directory and it has a main file. A file is unresolved if it has an
/// <see cref="RepoReportCandidateKind.Indeterminate"/> candidate, or if it has a <see cref="RepoReportCandidateKind.Kept"/> or an
/// <see cref="RepoReportCandidateKind.Added"/> candidate and a lost file still lists it. An unresolved file never gets an <c>R</c> or a <c>T</c>, which would
/// end the indeterminate state that something still holds open: without a main file it gets no line.</item>
/// <item><c>R</c>, if it has a <see cref="RepoReportCandidateKind.Kept"/> candidate and its group is in the files directory.</item>
/// <item><c>T</c>, if it has an <see cref="RepoReportCandidateKind.Added"/> candidate and its group is in the files directory.</item>
/// </list>
/// Beside that line, or alone, and whatever rule applied, it gets a <c>V</c> for each variant that a
/// <see cref="RepoReportCandidateKind.VariantChanged"/> candidate names, if its group is in the files directory or the retained directory.</para>
/// <para>
/// <b>The order.</b> The lines come by shard and then by file ID (see <see cref="BackupFileOrder"/>). For one file the <c>V</c> lines come last, by variant
/// ID. No line comes twice. That is the order in which a <see cref="ChangeSetWriter"/> takes them.</para>
/// <para>
/// <b>Memory and files.</b> The candidates are sorted by a <see cref="RepoReportSort"/>, which holds a bounded number of them, and the lines are worked out
/// one at a time as they are read. What that type says about its temporary files holds here: none is left once the last line has been read, a call has
/// failed or been cancelled, or the report has been disposed.</para>
/// <para>
/// The type is not thread-safe.</para>
/// </remarks>
internal sealed class RepoReport : IDisposable
{
    private readonly RepoReportSort _sort;

    private RepoUnresolvedFiles? _unresolvedFiles;
    private Func<Guid, RepoReportGroup>? _findGroup;

    // The next candidate of the sort, if there is one.
    private RepoReportCandidate _next;
    private bool _hasNext;

    // The file whose candidates are being gone through: whether it is left out, where its group is once that has been asked, and the last variant of
    // it that was gone through.
    private Guid _fileGuid;
    private bool _isLeftOut;
    private RepoReportGroup? _group;
    private string? _lastVariantId;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoReport"/> class. Nothing is created yet.
    /// </summary>
    /// <param name="journalDirectory">The journal directory of the repository, which the temporary files of a large report are written to.</param>
    /// <param name="options">The bounds on what is held in memory and open at once.</param>
    /// <param name="cancellationToken">The token that every call on the report observes.</param>
    public RepoReport(IAbsoluteDirectoryPath journalDirectory, RepoReportOptions options, CancellationToken cancellationToken)
    {
        _sort = new RepoReportSort(journalDirectory, options, cancellationToken);
    }

    /// <summary>
    /// Gets what the first call that failed or was cancelled threw, or <see langword="null"/> if none has.
    /// </summary>
    public Exception? Failure => _sort.Failure;

    /// <inheritdoc cref="RepoReportSort.WritingHook"/>
    internal Action<IAbsoluteFilePath>? WritingHook
    {
        get => _sort.WritingHook;
        set => _sort.WritingHook = value;
    }

    /// <summary>
    /// Adds a candidate.
    /// </summary>
    /// <exception cref="IOException">A temporary file could not be written.</exception>
    /// <exception cref="InvalidOperationException">The report has been completed.</exception>
    /// <exception cref="ObjectDisposedException">The report has been disposed, or an earlier call has failed or been cancelled (see <see cref="Failure"/>).
    /// </exception>
    public void Add(in RepoReportCandidate candidate) => _sort.Add(candidate);

    /// <summary>
    /// Ends the adding. The lines can then be read.
    /// </summary>
    /// <param name="unresolvedFiles">The map of unresolved files, which is complete and does not change while the lines are read. A lost file in it that is
    /// marked as gone (<see cref="RepoUnresolvedFiles.LostFile.IsGone"/>) lists nothing: the run marks so, or leaves out, the lost files of a late commit
    /// that it read as committed, which it deletes only after the report.</param>
    /// <param name="findGroup">Says where the group of a file is. It is asked once at most for each file, and only for one that can get a line. It throws if
    /// it cannot tell, which fails the reading: nothing is left out of a report because a volume did not answer.</param>
    /// <exception cref="IOException">A temporary file could not be written or read.</exception>
    /// <exception cref="InvalidDataException">A temporary file does not hold what was written to it.</exception>
    /// <exception cref="InvalidOperationException">The report has been completed already.</exception>
    /// <exception cref="ObjectDisposedException">The report has been disposed, or an earlier call has failed or been cancelled (see <see cref="Failure"/>).
    /// </exception>
    public void Complete(RepoUnresolvedFiles unresolvedFiles, Func<Guid, RepoReportGroup> findGroup)
    {
        _sort.Complete();

        _unresolvedFiles = unresolvedFiles;
        _findGroup = findGroup;

        ReadNext();
    }

    /// <summary>
    /// Reads the next line of the report. Returns <see langword="false"/> when there are no more.
    /// </summary>
    /// <exception cref="IOException">A temporary file could not be read.</exception>
    /// <exception cref="InvalidDataException">A temporary file does not hold what was written to it.</exception>
    /// <exception cref="InvalidOperationException">The report has not been completed.</exception>
    /// <exception cref="ObjectDisposedException">The report has been disposed, or an earlier call has failed or been cancelled (see <see cref="Failure"/>):
    /// what was read until then is not the whole report.</exception>
    public bool TryRead(out ChangeSetLine line)
    {
        _sort.ThrowIfDisposed();

        if (_findGroup is null)
            throw new InvalidOperationException("The report has not been completed.");

        try
        {
            while (_hasNext)
            {
                if (_next.FileGuid != _fileGuid ? TryStartFile(out line) : TryReadVariant(out line))
                    return true;
            }
        }
        catch (Exception ex)
        {
            // The sort knows of its own failures, and not of a group that could not be looked for.
            _sort.Fail(ex);
            throw;
        }

        line = default;
        return false;
    }

    /// <summary>
    /// Closes and deletes every temporary file that is left.
    /// </summary>
    public void Dispose() => _sort.Dispose();

    // Goes through the candidates of the next file up to those that name a variant, which come last, and gives the line that they come to, if any.
    private bool TryStartFile(out ChangeSetLine line)
    {
        _fileGuid = _next.FileGuid;
        _isLeftOut = false;
        _group = null;
        _lastVariantId = null;

        bool isDeleted = false;
        bool isDeletionReported = false;
        bool isIndeterminate = false;
        bool isKept = false;
        bool isAdded = false;

        while (_hasNext && _next.FileGuid == _fileGuid && _next.Kind is not RepoReportCandidateKind.VariantChanged)
        {
            _isLeftOut |= _next.Kind is RepoReportCandidateKind.BeingAdded;
            isDeleted |= _next.Kind is RepoReportCandidateKind.Deleted;
            isDeletionReported |= _next.Kind is RepoReportCandidateKind.DeletionReported;
            isIndeterminate |= _next.Kind is RepoReportCandidateKind.Indeterminate;
            isKept |= _next.Kind is RepoReportCandidateKind.Kept;
            isAdded |= _next.Kind is RepoReportCandidateKind.Added;

            ReadNext();
        }

        line = default;

        // A deletion that was reported already holds back every line but another D.
        if (_isLeftOut || !(isDeleted || (!isDeletionReported && (isIndeterminate || isKept || isAdded))))
            return false;

        var group = GetGroup();

        if (group is RepoReportGroup.NotFound)
            return false;

        if (isDeleted)
        {
            line = ChangeSetLine.Deleted(_fileGuid);
        }
        else if (group is RepoReportGroup.Retained)
        {
            // The other rules are about a group in the files directory. This one was moved out by a deletion that an earlier run reported.
            return false;
        }
        else if (isIndeterminate || IsListedByLostFile(_fileGuid))
        {
            if (group is RepoReportGroup.InFilesWithoutMainFile)
                return false;

            line = ChangeSetLine.Indeterminate(_fileGuid);
        }
        else
        {
            line = isKept ? ChangeSetLine.Resolved(_fileGuid) : ChangeSetLine.Added(_fileGuid);
        }

        return true;
    }

    // Goes through one candidate that names a variant of the file, and gives its line unless the file gets none or the variant has had it.
    private bool TryReadVariant(out ChangeSetLine line)
    {
        // Every candidate of this kind has one.
        string variantId = _next.VariantId!;
        ReadNext();

        if (_isLeftOut || variantId == _lastVariantId || GetGroup() is RepoReportGroup.NotFound)
        {
            line = default;
            return false;
        }

        _lastVariantId = variantId;
        line = ChangeSetLine.VariantChanged(_fileGuid, variantId);

        return true;
    }

    private void ReadNext() => _hasNext = _sort.TryRead(out _next);

    private RepoReportGroup GetGroup() => _group ??= _findGroup!(_fileGuid);

    private bool IsListedByLostFile(Guid fileGuid)
    {
        var lostFiles = _unresolvedFiles!.LostFiles;

        foreach (int index in _unresolvedFiles.GetListers(fileGuid))
        {
            if (!lostFiles[index].IsGone)
                return true;
        }

        return false;
    }
}
