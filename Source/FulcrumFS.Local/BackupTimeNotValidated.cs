using System.Diagnostics;

namespace FulcrumFS;

/// <summary>
/// Says why the system clock could not be validated as a chain of backups asks for, and what is known of the reference time source (see
/// <see cref="BackupChainTrimResult.TimeNotValidated"/>).
/// </summary>
public sealed class BackupTimeNotValidated
{
    internal BackupTimeNotValidated(TimeNotValidated notValidated)
    {
        Reason = notValidated.Reason switch
        {
            TimeNotValidatedReason.NoSource => BackupTimeNotValidatedReason.NoTimeSource,
            TimeNotValidatedReason.NoAnswerYet => BackupTimeNotValidatedReason.NoRecentAnswer,
            TimeNotValidatedReason.Failed => BackupTimeNotValidatedReason.SourceFailed,
            TimeNotValidatedReason.TimedOut => BackupTimeNotValidatedReason.SourceTimedOut,
            TimeNotValidatedReason.CallNotReturned => BackupTimeNotValidatedReason.SourceNotReturned,
            TimeNotValidatedReason.OffsetNotAllowed => BackupTimeNotValidatedReason.ClockTooFarOff,
            TimeNotValidatedReason.ClockStepped => BackupTimeNotValidatedReason.ClockWasSet,
            _ => throw new UnreachableException($"Unexpected reason '{notValidated.Reason}'."),
        };

        MeasuredOffset = notValidated.LastOffset;
        MeasuredAt = notValidated.LastOffsetAskedAt;
        Exception = notValidated.LastException;
        NextTryAt = notValidated.NextTryAt;
    }

    /// <summary>
    /// Gets the reason.
    /// </summary>
    public BackupTimeNotValidatedReason Reason { get; }

    /// <summary>
    /// Gets how far the system clock was ahead of the reference when the source last said so, negative if it was behind, or <see langword="null"/> if the
    /// source has not answered in this process. With any other reason than <see cref="BackupTimeNotValidatedReason.ClockTooFarOff"/> it is of an earlier answer
    /// that does not count any more.
    /// </summary>
    public TimeSpan? MeasuredOffset { get; }

    /// <summary>
    /// Gets when the source was asked for <see cref="MeasuredOffset"/>, by the system clock as it was then, or <see langword="null"/> if there is none.
    /// </summary>
    public DateTimeOffset? MeasuredAt { get; }

    /// <summary>
    /// Gets what the source threw when it was last asked, or <see langword="null"/> if it threw nothing.
    /// </summary>
    public Exception? Exception { get; }

    /// <summary>
    /// Gets when this process asks the source again at the earliest, by the system clock, or <see langword="null"/> if that is not known or there is no source.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A source that did not help is left alone for a minute, and for longer after each further time, up to 14 minutes. <b>A call before this time gives the
    /// same reason again, without the source being asked.</b> So a source that fails holds back every chain and every repository in the process that needs it
    /// for that long.</para>
    /// <para>
    /// <b>Use the same instance of a source of your own for all calls.</b> The process knows it by the instance, so a new one for each call is asked each time,
    /// and shares neither an answer nor this time with the others. Instances of <see cref="SntpTimeSource"/> that have the same servers count as one.</para>
    /// </remarks>
    public DateTimeOffset? NextTryAt { get; }
}
