namespace FulcrumFS;

/// <summary>
/// Names backup runs whose record is missing from a chain or cannot be read (see <see cref="RestoreResult.Gaps"/> and <see cref="SuggestedRestoreSpan.Gaps"/>): those after <see cref="AfterRun"/> up to
/// and including <see cref="ThroughRun"/>.
/// </summary>
public sealed class BackupChainGap
{
    internal BackupChainGap(long? afterRun, long throughRun, bool isDamaged)
    {
        AfterRun = afterRun;
        ThroughRun = throughRun;
        IsDamaged = isDamaged;
    }

    /// <summary>
    /// Gets the run before the gap: the newest that the chain has a record of or had one of until it was trimmed, or the last run of the gap before this one.
    /// <see langword="null"/> if there is none.
    /// </summary>
    public long? AfterRun { get; }

    /// <summary>
    /// Gets the last run of the gap, whose own record is certainly missing or damaged. Of the runs between the two it cannot be said which the chain ever got,
    /// since run numbers can have gaps.
    /// </summary>
    public long ThroughRun { get; }

    /// <summary>
    /// Gets a value indicating whether the chain has a record of <see cref="ThroughRun"/> that cannot be used, because it is damaged, cannot be read or is that
    /// of another run; and not none.
    /// </summary>
    public bool IsDamaged { get; }

    internal static BackupChainGap Create(RestoreHole hole) => new(hole.AfterRun > 0 ? hole.AfterRun : null, hole.ThroughRun, hole.IsDamaged);
}
