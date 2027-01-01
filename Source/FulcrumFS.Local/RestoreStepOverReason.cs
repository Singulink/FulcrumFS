namespace FulcrumFS;

/// <summary>
/// Specifies why the recorded times of a backup run did not count when the runs of a restore were looked for (see
/// <see cref="BackupRunsSteppedOver.Reason"/>).
/// </summary>
public enum RestoreStepOverReason
{
    /// <summary>
    /// The clock of the machine was not validated when the run recorded its times: the reference time source did not answer, or the clock was further from it
    /// than the backup policy allows (see <see cref="BackupPolicy.TimeValidation"/>).
    /// </summary>
    NotValidated,

    /// <summary>
    /// The run says that it finished reading before a time that an earlier run recorded, so one of the two is wrong.
    /// </summary>
    OutOfOrder,

    /// <summary>
    /// The chain has the run or had it, and has no record of it that can be used.
    /// </summary>
    NoManifest,
}
