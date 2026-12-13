namespace FulcrumFS;

/// <summary>
/// Specifies what started a housekeeping run (see <see cref="FileRepoRunResult.Trigger"/>).
/// </summary>
public enum FileRepoRunTrigger
{
    /// <summary>
    /// The application called the housekeeping of the repository.
    /// </summary>
    Called,

    /// <summary>
    /// The repository instance started the run by its housekeeping schedule (see <see cref="HousekeepingSchedule"/>).
    /// </summary>
    Scheduled,
}
