namespace FulcrumFS;

/// <summary>
/// Measures how far the system clock is from a reference that does not depend on it.
/// </summary>
/// <remarks>
/// A backup expires by the times that its runs recorded, so a system clock that is wrong could let backups expire too early. Under a backup policy with
/// <see cref="BackupTimeValidation.ReferenceSource"/>, a time counts only if the system clock was found to be within
/// <see cref="BackupPolicy.AllowedClockOffset"/> of the reference, and what has no such time does not expire.
/// <para>
/// All repositories in the process that are given the same source share its answers, and while it answers it is asked a few times a day: when a repository that needs
/// it is opened, before the last answer is a day old, before backups are removed, and when the system clock was set or has drifted. After a call that did not help,
/// because the source threw, answered nothing or took longer than 10 seconds, or because the system clock was too far off, the next one is made after a minute, and
/// after more and more minutes, up to 14, if that does not help either; where a repository is opened or its backup policy is set, always after a minute. Whatever
/// happens, also if the system clock is set again and again, there are never more than two calls in any minute.</para>
/// <para>
/// The source is called in the background, one call at a time. After 10 seconds the token of a call is cancelled and what the call still answers is not used, but the
/// source is not called again before the call has returned. A call belongs to no repository: it can outlive the one that it was made for, and go on after that was
/// disposed.</para>
/// </remarks>
public interface IReferenceTimeSource
{
    /// <summary>
    /// Measures how far the system clock is ahead of the reference.
    /// </summary>
    /// <remarks>
    /// The offset must be measured during this call, against the system clock as it is read during this call. An offset from an earlier measurement must not be
    /// returned: it would be taken as true for the clock of now, also if the clock was set since.
    /// </remarks>
    /// <param name="cancellationToken">A token that cancels the measurement, which the source must observe.</param>
    /// <returns>The time that the system clock is ahead of the reference, negative if it is behind, or <see langword="null"/> if the source cannot say at the
    /// moment.</returns>
    ValueTask<TimeSpan?> GetSystemClockOffsetAsync(CancellationToken cancellationToken);
}
