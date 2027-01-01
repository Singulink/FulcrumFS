namespace FulcrumFS;

/// <summary>
/// Specifies why the system clock could not be validated as a chain of backups asks for (see <see cref="BackupTimeNotValidated"/>).
/// </summary>
public enum BackupTimeNotValidatedReason
{
    /// <summary>
    /// The chain asks for a reference time source, and none was given. The system clock is never used in its place. Make the call with a source, such as an
    /// <see cref="SntpTimeSource"/>.
    /// </summary>
    NoTimeSource,

    /// <summary>
    /// The source threw an exception, which is in <see cref="BackupTimeNotValidated.Exception"/>, or answered that it cannot say, in which case there is none.
    /// For a source that asks servers, see whether the machine can reach them.
    /// </summary>
    SourceFailed,

    /// <summary>
    /// The source did not answer within 10 seconds.
    /// </summary>
    SourceTimedOut,

    /// <summary>
    /// The source did not answer within 10 seconds, and that call has still not returned although it was cancelled. The process does not ask the source again
    /// before it has, so this does not pass by itself if the source hangs: start the process again, and correct a source of your own.
    /// </summary>
    SourceNotReturned,

    /// <summary>
    /// The source answered, and the system clock is further from the reference than <see cref="BackupChainInfo.AllowedClockOffset"/> of the chain.
    /// <see cref="BackupTimeNotValidated.MeasuredOffset"/> says how far. Set the clock of the machine right.
    /// </summary>
    ClockTooFarOff,

    /// <summary>
    /// The system clock was set while it was being checked, or could not be read reliably, and it cannot be checked again yet.
    /// </summary>
    ClockWasSet,

    /// <summary>
    /// There is no answer that is recent enough, and the source cannot be asked yet, since it was asked twice in the last minute.
    /// </summary>
    NoRecentAnswer,
}
