namespace FulcrumFS;

/// <summary>
/// Specifies how a housekeeping run ended (see <see cref="FileRepoRunResult.Outcome"/>).
/// </summary>
/// <remarks>
/// <see cref="Completed"/>, <see cref="NotSealed"/> and <see cref="BackupNotConfigured"/> count as completed runs: such a run records its time in the
/// repository, where it can, as the time of the last completed run, and <see cref="FileRepoRunResult.ConsecutiveFailures"/> starts again at zero.
/// <see cref="NotOwner"/> and <see cref="Disposed"/> leave that count as it was. Every other outcome counts as a run that did not complete.
/// </remarks>
public enum FileRepoRunOutcome
{
    /// <summary>
    /// Every step of the run that applies to the repository was made.
    /// </summary>
    Completed,

    /// <summary>
    /// The repository has a backup policy and the run had something to report to its backup, but committed no change set. No run of this version of
    /// the library ends this way: it does not make backups yet, and a run under a backup policy ends as <see cref="BackupNotConfigured"/>.
    /// </summary>
    NotSealed,

    /// <summary>
    /// The repository has a backup policy and the instance has no backup services. In this version of the library, which does not make backups yet, every
    /// run under a backup policy ends this way, whatever services the instance has. The run made only its first steps, which end the transactions
    /// that stayed staged for too long, finish the rollbacks that were left unfinished, clear the repository's working directory and resolve the
    /// indeterminate files that are due, if the instance has a resolver. It stopped there and removed no deleted file: a file that the resolver answered
    /// <see cref="IndeterminateResolution.Delete"/> for is removed by a later run, as any other deleted file.
    /// </summary>
    BackupNotConfigured,

    /// <summary>
    /// A scheduled run did not start, because the instance did not hold the repository's lock. A scheduled run never takes the lock: the
    /// application's next operation on the repository does, and a run follows it.
    /// </summary>
    NotOwner,

    /// <summary>
    /// The run stopped because a check found that the instance no longer owns the repository, whatever the reason, a volume that went away
    /// included, which ended the instance's session. The run changed nothing after that and took nothing back. <see cref="FileRepoRunResult.Failure"/>
    /// holds the failure that the run met, if it met one.
    /// </summary>
    OwnershipLost,

    /// <summary>
    /// A called run could not start: the repository could not be opened, or its lock could not be taken within the access wait of the instance.
    /// <see cref="FileRepoRunResult.Failure"/> holds the failure of an attempt that failed outright, or a <see cref="TimeoutException"/> for one that
    /// was not complete in time, with the last failure inside it if there was one.
    /// </summary>
    Unavailable,

    /// <summary>
    /// Every caller of a called run cancelled it after it had started. The run stopped where it next checked for cancellation.
    /// </summary>
    Canceled,

    /// <summary>
    /// The run stopped because the repository instance was disposed.
    /// </summary>
    Disposed,

    /// <summary>
    /// The run ended with a failure: a file of the repository's journal that it reads as its input could not be read, a file that it writes in the
    /// journal could not be written, a write or a flush of the journal failed, the run found damage in its input, or an exception that the library
    /// did not expect. <see cref="FileRepoRunResult.Failure"/> holds the failure, and <see cref="FileRepoRunResult.UnreadableInputFile"/> names an
    /// input file that could not be read.
    /// </summary>
    Failed,
}
