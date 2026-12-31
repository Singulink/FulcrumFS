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

    private bool _isInSpan;
    private bool _isResolvedAfterSpan;

    /// <summary>
    /// Adds a line about the file.
    /// </summary>
    public void Add(in ManifestLine line, RestoreSpan span)
    {
        if (line.Kind is ManifestLineKind.Added)
            _addedIn = GetEarlier(_addedIn, line.Run);
        else if (line.Kind is ManifestLineKind.Deleted)
            _deletedIn = GetEarlier(_deletedIn, line.Run);
        else
            _isResolvedAfterSpan |= line.Run > span.LastRun;

        _isInSpan |= span.Contains(line.Run);
    }

    /// <summary>
    /// Returns what becomes of the file: the first of these rules that applies.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>It was deleted before the span: left out.</item>
    /// <item>It was added after the span: left out. If it is recorded as added more than once, the first time counts, as the file was there from then on.</item>
    /// <item>It was added, deleted or resolved in the span: indeterminate.</item>
    /// <item>It was backed up unresolved and nothing has ended that, or it was resolved after the span: indeterminate.</item>
    /// <item>Anything else, a deletion after the span and a file without a line included: live.</item>
    /// </list>
    /// </remarks>
    /// <param name="span">The span that the lines were added with.</param>
    /// <param name="isMarked">Whether the chain holds the indeterminate marker of the file.</param>
    public readonly RestoreOutcome GetOutcome(RestoreSpan span, bool isMarked)
    {
        if ((_deletedIn > 0 && _deletedIn < span.FirstRun) || _addedIn > span.LastRun)
            return RestoreOutcome.LeftOut;

        return _isInSpan || isMarked || _isResolvedAfterSpan ? RestoreOutcome.Indeterminate : RestoreOutcome.Live;
    }

    private static long GetEarlier(long earliest, long run) => earliest is 0 ? run : Math.Min(earliest, run);
}
