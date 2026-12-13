namespace FulcrumFS;

/// <summary>
/// Describes the warning that the housekeeping of a repository is overdue, which the repository's <see cref="FileRepo.HousekeepingOverdue"/> event
/// reports.
/// </summary>
/// <remarks>
/// Every repository needs housekeeping runs, also one that only adds files: the journal keeps the records of every transaction until a run consumes
/// them, and opening the repository reads what no run has consumed. The warning tells an application whose runs do not happen, because its
/// housekeeping schedule is <see cref="HousekeepingSchedule.Manual"/> and it does not run housekeeping itself, or because its processes exit before a
/// scheduled run comes. It needs no run to be given.
/// </remarks>
public sealed class RepoHousekeepingOverdueInfo
{
    internal RepoHousekeepingOverdueInfo(RepoHousekeepingOverdueReason reason, DateTimeOffset? lastCompletedRun, long? unconsumedJournalLength)
    {
        Reason = reason;
        LastCompletedRun = lastCompletedRun;
        UnconsumedJournalLength = unconsumedJournalLength;
    }

    /// <summary>
    /// Gets why the housekeeping is overdue.
    /// </summary>
    public RepoHousekeepingOverdueReason Reason { get; }

    /// <summary>
    /// Gets the time of the last completed housekeeping run that the repository records, or the time that stands in for it, for
    /// <see cref="RepoHousekeepingOverdueReason.LastRunTooOld"/>; <see langword="null"/> otherwise.
    /// </summary>
    /// <remarks>
    /// Two times stand in for a run. A repository that records no completed run, because housekeeping has never completed one or the record of the last
    /// was lost, has the time it was created, as its info file says. A repository that was upgraded from format version 1 or 2 has the time of the
    /// upgrade until a run completes, if it recorded no run before.
    /// </remarks>
    public DateTimeOffset? LastCompletedRun { get; }

    /// <summary>
    /// Gets the length, in bytes, of the records of the repository's journal that no run has consumed, for
    /// <see cref="RepoHousekeepingOverdueReason.JournalTooLong"/>; <see langword="null"/> otherwise.
    /// </summary>
    public long? UnconsumedJournalLength { get; }
}
