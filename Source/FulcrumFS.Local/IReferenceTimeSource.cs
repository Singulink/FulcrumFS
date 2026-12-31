namespace FulcrumFS;

/// <summary>
/// Measures how far the system clock is from a reference that does not depend on it.
/// </summary>
/// <remarks>
/// A backup expires by the times that its runs recorded, so a system clock that is wrong could let backups expire too early. Under a backup policy with
/// <see cref="BackupTimeValidation.ReferenceSource"/>, a time counts only if the system clock was found to be within
/// <see cref="BackupPolicy.AllowedClockOffset"/> of the reference, and what has no such time does not expire.
/// </remarks>
public interface IReferenceTimeSource
{
    /// <summary>
    /// Gets how far the system clock is ahead of the reference.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the measurement, which the source must observe.</param>
    /// <returns>The time that the system clock is ahead of the reference, negative if it is behind, or <see langword="null"/> if the source cannot say at the
    /// moment.</returns>
    ValueTask<TimeSpan?> GetSystemClockOffsetAsync(CancellationToken cancellationToken);
}
