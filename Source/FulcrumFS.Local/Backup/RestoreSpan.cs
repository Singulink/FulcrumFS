namespace FulcrumFS.Backup;

/// <summary>
/// The runs of a restore, from the first through the last (the plan's sections 11 and 11.1): everything that was added, deleted or resolved in them is put to
/// the restored database. <see cref="RestoreSpanFinder"/> suggests one, and <see cref="RestoreSpanCheck"/> says whether a chain can serve it.
/// </summary>
/// <remarks>
/// The span is empty if its first run is one above its last, and a restore then gives back exactly what the chain holds as of the last run. The default value
/// is not a span.
/// </remarks>
internal readonly record struct RestoreSpan
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RestoreSpan"/> struct.
    /// </summary>
    /// <param name="firstRun">The first run of the span, or the number after <paramref name="lastRun"/> for an empty span.</param>
    /// <param name="lastRun">The run that the repository is restored as of.</param>
    /// <exception cref="ArgumentException">A number is not that of a run, or the runs are not in order.</exception>
    public RestoreSpan(long firstRun, long lastRun)
    {
        BackupText.ThrowIfNotRun(lastRun);
        ArgumentOutOfRangeException.ThrowIfLessThan(firstRun, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstRun, lastRun + 1);

        FirstRun = firstRun;
        LastRun = lastRun;
    }

    /// <summary>
    /// Gets the first run of the span. One above the last if the span is empty.
    /// </summary>
    public long FirstRun { get; }

    /// <summary>
    /// Gets the last run of the span.
    /// </summary>
    public long LastRun { get; }

    /// <summary>
    /// Gets a value indicating whether the span has no run.
    /// </summary>
    public bool IsEmpty => FirstRun > LastRun;

    /// <summary>
    /// Returns <see langword="true"/> if the run is in the span.
    /// </summary>
    public bool Contains(long run) => run >= FirstRun && run <= LastRun;
}
