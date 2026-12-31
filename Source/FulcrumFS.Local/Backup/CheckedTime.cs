namespace FulcrumFS.Backup;

/// <summary>
/// A reading of the clock with whether the time was validated (the plan's 10.5): what a look at the clock answers (see <see cref="ReferenceTimeValidation"/>).
/// </summary>
/// <param name="UtcNow">The time of the system clock as it is, in UTC. It is never corrected by an offset that was measured.</param>
/// <param name="Timestamp">The reading of the monotonic clock that belongs to <paramref name="UtcNow"/>.</param>
/// <param name="ValidatedBy">What the clock was validated against, or <see langword="null"/> if it was not.</param>
/// <remarks>
/// <para>
/// <b>What was validated is this reading and no other.</b> The clock can be set right before the look or right after it, so a caller that needs a validated time uses
/// <paramref name="UtcNow"/>, and takes no reading of its own.</para>
/// <para>
/// <b>The time of an earlier moment</b> is worked out from this reading, and not from the system clock as it was then: the caller keeps the reading of the monotonic
/// clock at that moment, <c>then</c>, from the clock that the validation is on, and takes <c>UtcNow - clock.GetElapsedTime(then, Timestamp)</c>. That is validated
/// exactly when this is, whatever became of the system clock in between, and moments stay in their order. The monotonic clock is read right before the
/// system clock, so the result is never early, and in a time that is validated it is late by <see cref="ClockReading.MaxGap"/> at most.</para>
/// </remarks>
internal readonly record struct CheckedTime(DateTime UtcNow, long Timestamp, BackupTimeValidation? ValidatedBy)
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CheckedTime"/> struct for a time that was not validated.
    /// </summary>
    public CheckedTime(ClockReading reading, TimeNotValidated notValidated) : this(reading.UtcNow, reading.Timestamp, null) => NotValidated = notValidated;

    /// <summary>
    /// Gets a value indicating whether the time was validated.
    /// </summary>
    public bool IsValidated => ValidatedBy is not null;

    /// <summary>
    /// Gets why the time was not validated, or <see langword="null"/> if it was.
    /// </summary>
    public TimeNotValidated? NotValidated { get; }
}
