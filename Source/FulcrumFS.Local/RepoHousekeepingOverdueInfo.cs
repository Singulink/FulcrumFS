namespace FulcrumFS;

// SEAM (the version 3 FileRepo class): the summary names the repository's HousekeepingOverdue event in prose. It refers to the event by cref once that
// exists.

/// <summary>
/// Describes the warning that the housekeeping of a repository is overdue, which the repository's <c>HousekeepingOverdue</c> event reports.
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
    /// Gets the time of the last completed housekeeping run that the repository records, for
    /// <see cref="RepoHousekeepingOverdueReason.LastRunTooOld"/>; <see langword="null"/> otherwise.
    /// </summary>
    public DateTimeOffset? LastCompletedRun { get; }

    /// <summary>
    /// Gets the length, in bytes, of the records of the repository's journal that no run has consumed, for
    /// <see cref="RepoHousekeepingOverdueReason.JournalTooLong"/>; <see langword="null"/> otherwise.
    /// </summary>
    public long? UnconsumedJournalLength { get; }
}
