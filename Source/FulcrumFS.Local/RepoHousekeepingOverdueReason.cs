namespace FulcrumFS;

/// <summary>
/// Specifies why the housekeeping of a repository is overdue (see <see cref="RepoHousekeepingOverdueInfo.Reason"/>).
/// </summary>
public enum RepoHousekeepingOverdueReason
{
    /// <summary>
    /// When the instance started a session, the last completed housekeeping run that the repository records was more than seven days old.
    /// <see cref="RepoHousekeepingOverdueInfo.LastCompletedRun"/> says when it was. Where the repository records no completed run, the time it was created
    /// stands in for one, so a repository that was created more than seven days ago and whose housekeeping has never completed a run is overdue by
    /// this; an upgrade from format version 1 or 2 records its own time, so that a repository is not overdue by this as soon as it is upgraded.
    /// </summary>
    LastRunTooOld,

    /// <summary>
    /// Under <see cref="HousekeepingSchedule.Manual"/>, the records of the repository's journal that no run has consumed have grown past 16 MB.
    /// <see cref="RepoHousekeepingOverdueInfo.UnconsumedJournalLength"/> says how long they are. It is reported once each time the length passes that
    /// size, and not again until the length is found back under it. Under a schedule that makes runs, a run is made instead.
    /// </summary>
    JournalTooLong,
}
