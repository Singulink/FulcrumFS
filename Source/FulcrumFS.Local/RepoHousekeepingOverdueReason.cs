namespace FulcrumFS;

/// <summary>
/// Specifies why the housekeeping of a repository is overdue (see <see cref="RepoHousekeepingOverdueInfo.Reason"/>).
/// </summary>
public enum RepoHousekeepingOverdueReason
{
    /// <summary>
    /// When the instance started a session, the last completed housekeeping run that the repository records was more than seven days old.
    /// <see cref="RepoHousekeepingOverdueInfo.LastCompletedRun"/> says when it was. A repository that records no completed run is not overdue by
    /// this.
    /// </summary>
    LastRunTooOld,

    /// <summary>
    /// Under <see cref="HousekeepingSchedule.Manual"/>, the records of the repository's journal that no run has consumed have grown past 16 MB.
    /// <see cref="RepoHousekeepingOverdueInfo.UnconsumedJournalLength"/> says how long they are. It is reported once each time the length passes that
    /// size, and not again until the length is found back under it. Under a schedule that makes runs, a run is made instead.
    /// </summary>
    JournalTooLong,
}
