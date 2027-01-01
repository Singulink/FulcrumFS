namespace FulcrumFS;

/// <summary>
/// Specifies why a chain of backups cannot serve a restore to a point in time (see <see cref="SuggestedRestoreSpan.Refusal"/>).
/// </summary>
public enum RestoreSpanRefusal
{
    /// <summary>
    /// The first full backup of the chain has not completed, so nothing can be restored from the chain. Use another chain.
    /// </summary>
    FirstBackupNotCompleted,

    /// <summary>
    /// The point, less the margin, is before the first run that the chain can be restored from. Files that were deleted between the two are not in the chain. A
    /// later point, or an older chain, can serve.
    /// </summary>
    BeforeFirstRestorableRun,

    /// <summary>
    /// The chain has removed files whose deletion is older than its retention, and some of them can have been deleted after the point, less the margin. A later
    /// point, or a chain with a longer retention, can serve.
    /// </summary>
    Trimmed,

    /// <summary>
    /// The chain is being deleted, so some of its files can be gone. Use another chain.
    /// </summary>
    BeingDeleted,

    /// <summary>
    /// The chain holds the record of a run of another chain, which was put there by mistake. Take it out, and put the chain's own record back if there is a copy
    /// of it. A restore refuses the chain as well, and its message names the record.
    /// </summary>
    RecordOfAnotherChain,

    /// <summary>
    /// The point, less the margin, is before every time that a run can have.
    /// </summary>
    PointTooEarly,
}
