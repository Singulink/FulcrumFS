namespace FulcrumFS.Backup;

/// <summary>
/// What the manifests of a chain say about one file, as far as the outcome of a restore depends on it (the table of the plan's section 11). The lines are
/// added in any order, and one that is added twice changes nothing. The default value has no line.
/// </summary>
internal struct RestoreFileRecords
{
    // The earliest run of a line of the kind, zero if there is none.
    private long _addedIn;
    private long _deletedIn;
    private long _resolvedIn;

    // The latest run of a line that says that the file was there.
    private long _lastPresentIn;

    private bool _isInSpan;
    private bool _isResolvedAfterSpan;

    /// <summary>
    /// Gets a value indicating whether there is a line that says that the file was deleted.
    /// </summary>
    public readonly bool HasDeletion => _deletedIn > 0;

    /// <summary>
    /// Gets a value indicating whether there is a line about the file.
    /// </summary>
    public readonly bool HasLine => _addedIn > 0 || _deletedIn > 0 || _resolvedIn > 0;

    /// <summary>
    /// Adds a line about the file.
    /// </summary>
    public void Add(in ManifestLine line, RestoreSpan span)
    {
        if (line.Kind is ManifestLineKind.Added)
        {
            _addedIn = GetEarlier(_addedIn, line.Run);
        }
        else if (line.Kind is ManifestLineKind.Deleted)
        {
            _deletedIn = GetEarlier(_deletedIn, line.Run);
        }
        else
        {
            _resolvedIn = GetEarlier(_resolvedIn, line.Run);
            _isResolvedAfterSpan |= line.Run > span.LastRun;
        }

        if (line.Kind is not ManifestLineKind.Deleted)
            _lastPresentIn = Math.Max(_lastPresentIn, line.Run);

        _isInSpan |= span.Contains(line.Run);
    }

    /// <summary>
    /// Returns what becomes of the file: the first of these rules that applies.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>It was deleted before the span: left out.</item>
    /// <item>It was added after the span: left out. If it is recorded as added more than once, the first time counts, as the file was there from then on. None
    /// counts if the file was resolved in an earlier run, as it was there by then: a chain that holds deleted files only records an add again when an
    /// interrupted run reports it twice and the first report has ended that the file was unresolved.</item>
    /// <item>It was added, deleted or resolved in the span: indeterminate.</item>
    /// <item>It was backed up unresolved and nothing has ended that, or it was resolved after the span: indeterminate.</item>
    /// <item>Anything else, a deletion after the span and a file without a line included: live.</item>
    /// </list>
    /// </remarks>
    /// <param name="span">The span that the lines were added with.</param>
    /// <param name="isMarked">Whether the chain holds the indeterminate marker of the file.</param>
    public readonly RestoreOutcome GetOutcome(RestoreSpan span, bool isMarked)
    {
        bool isResolvedBeforeAdd = _resolvedIn > 0 && _resolvedIn < _addedIn;

        if ((_deletedIn > 0 && _deletedIn < span.FirstRun) || (_addedIn > span.LastRun && !isResolvedBeforeAdd))
            return RestoreOutcome.LeftOut;

        return _isInSpan || isMarked || _isResolvedAfterSpan ? RestoreOutcome.Indeterminate : RestoreOutcome.Live;
    }

    /// <summary>
    /// Returns <see langword="true"/> if each deletion that there is a line of can be the repeat of one whose record and group were trimmed, as a run reports it
    /// after one that was interrupted: nothing says that the file was still there after the last run that was trimmed.
    /// </summary>
    /// <param name="trimmedThrough">The run that the chain has been trimmed through, or <see langword="null"/> if nothing was trimmed yet.</param>
    public readonly bool CanRepeatTrimmedDeletion(long? trimmedThrough) => HasDeletion && _lastPresentIn <= trimmedThrough;

    private static long GetEarlier(long earliest, long run) => earliest is 0 ? run : Math.Min(earliest, run);
}
