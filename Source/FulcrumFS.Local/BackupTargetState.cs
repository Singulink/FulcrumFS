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
    /// The target lacks something, or has no complete full backup yet, and nothing is working on it at the moment. A later housekeeping run continues, unless
    /// <see cref="BackupTargetStatus.Failure"/> says that nothing can be started for the target.
    /// </summary>
    Behind,

    /// <summary>
    /// The instance has no backup services, or its target provider does not know the target.
    /// </summary>
    NotProvided,

    /// <summary>
    /// The chain of backups on the target is not the one that the repository expects there, or not as far as it expects, or it is closed; or the repository's
    /// own record of the target cannot be read. Nothing more is written to the chain, and the repository destroys no deleted file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each later housekeeping run checks the chain again. The state ends when work on the target that began after the target was stopped has succeeded, since
    /// that work has found the chain in order, for example because a volume that had been set back was replaced by the right one. A chain that is not in order
    /// again keeps the target in this state until a new chain is started for the target. A failure to reach the target does not end the state.</para>
    /// <para>
    /// <see cref="BackupTargetStatus.Failure"/> says what was found. <b>Nothing in the chain is to be deleted or changed by hand to make the target go on.</b> That
    /// would hide that the chain differs from the repository, and not make it equal: later backups would go on with a chain that lacks files or has other content
    /// than the repository, and nothing would say so.</para>
    /// <para>
    /// The chain that is there stays readable. This version of the library has no call that starts a new chain for the target;
    /// <c>FileRepo.StartNewBackupChainAsync</c> is planned for it. Until then the repository can get another backup from a target under another ID, added with
    /// <see cref="FileRepo.SetBackupPolicyAsync"/>, and it keeps its deleted files for as long as the target is stopped.</para>
    /// <para>
    /// <b>After a repository was set back to an earlier state,</b> as from an image of its volume or its machine, every target needs a new chain, also one that is
    /// not stopped. A chain that is ahead of the repository is found and stopped. But if the state is from after a housekeeping run had recorded its changes and
    /// from before the chain had them all, or from while the first full backup of the target was being made, the chain can hold other content of a variant than the
    /// repository, and nothing can detect it. The main file of each file is right in either case.</para>
    /// </remarks>
    Stopped,

    /// <summary>
    /// The last work on the target ended with a failure, which a later housekeeping run tries again (see <see cref="BackupTargetStatus.Failure"/>).
    /// </summary>
    Failed,
}
