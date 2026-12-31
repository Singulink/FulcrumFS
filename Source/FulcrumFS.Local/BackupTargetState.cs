namespace FulcrumFS;

/// <summary>
/// Specifies the state of a backup target (see <see cref="BackupTargetStatus.State"/>).
/// </summary>
public enum BackupTargetState
{
    /// <summary>
    /// The target has everything that the repository's housekeeping runs have reported to its backup.
    /// </summary>
    UpToDate,

    /// <summary>
    /// Changes are being copied to the target.
    /// </summary>
    ApplyRunning,

    /// <summary>
    /// The first full backup of the target is being made. The target cannot be restored from until it is complete.
    /// </summary>
    BaseRunning,

    /// <summary>
    /// The target lacks something, or has no complete full backup yet, and nothing is working on it at the moment. A later housekeeping run continues.
    /// </summary>
    Behind,

    /// <summary>
    /// The instance has no backup services, or its target provider does not know the target.
    /// </summary>
    NotProvided,

    /// <summary>
    /// The chain of backups on the target is not the one that the repository expects there, or not as far as it expects, or it is closed. Nothing more is
    /// written to it, and the repository destroys no deleted file until a new chain is started for the target.
    /// </summary>
    Stopped,

    /// <summary>
    /// The last work on the target ended with a failure, which a later housekeeping run tries again (see <see cref="BackupTargetStatus.Failure"/>).
    /// </summary>
    Failed,
}
