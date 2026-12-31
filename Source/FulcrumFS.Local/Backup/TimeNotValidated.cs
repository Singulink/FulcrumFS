namespace FulcrumFS.Backup;

/// <summary>
/// Why a time was not validated, and what is known of the source, for an operator who has to tell a source that does not answer from a clock that is wrong.
/// </summary>
/// <param name="Reason">The reason.</param>
internal sealed record TimeNotValidated(TimeNotValidatedReason Reason)
{
    /// <summary>
    /// Gets how far the system clock was ahead of the reference when the source last said so, whether or not that still counts, or <see langword="null"/> if it never
    /// has.
    /// </summary>
    public TimeSpan? LastOffset { get; init; }

    /// <summary>
    /// Gets when the source was asked for <see cref="LastOffset"/>, by the system clock as it was then, in UTC.
    /// </summary>
    public DateTime? LastOffsetAskedAt { get; init; }

    /// <summary>
    /// Gets what the source threw at the last question, or <see langword="null"/> if it threw nothing in the time that it had.
    /// </summary>
    public Exception? LastException { get; init; }

    /// <summary>
    /// Gets the time from which the next look asks the source again, by the system clock of this look, in UTC; or <see langword="null"/> if the source is being asked,
    /// has not returned from a question that is over, or is not there.
    /// </summary>
    public DateTime? NextTryAt { get; init; }
}

/// <summary>
/// The reasons for which a time is not validated.
/// </summary>
internal enum TimeNotValidatedReason
{
    /// <summary>
    /// The instance has no reference time source.
    /// </summary>
    NoSource,

    /// <summary>
    /// The source is being asked, and there is no answer yet, or the last one is too old.
    /// </summary>
    NoAnswerYet,

    /// <summary>
    /// The source threw an exception, or answered that it cannot say.
    /// </summary>
    Failed,

    /// <summary>
    /// The source did not answer in time. Its call has returned since.
    /// </summary>
    TimedOut,

    /// <summary>
    /// The source did not answer in time, and its call has still not returned. It is not asked again before it has.
    /// </summary>
    CallNotReturned,

    /// <summary>
    /// The source answered, and the system clock is further from the reference than is allowed.
    /// </summary>
    OffsetNotAllowed,

    /// <summary>
    /// The system clock was set since the source was asked, or could not be read together with the monotonic clock, and there is no answer from after that.
    /// </summary>
    ClockStepped,
}
