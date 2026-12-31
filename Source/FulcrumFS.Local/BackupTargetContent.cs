namespace FulcrumFS;

/// <summary>
/// Specifies what the chain of a backup target holds.
/// </summary>
public enum BackupTargetContent
{
    /// <summary>
    /// The chain holds every file of the repository, and each deleted file for the retention of the policy. The repository can be restored from it alone.
    /// </summary>
    AllFiles,

    /// <summary>
    /// The chain holds only the files that were deleted, each for the retention of the policy, and no copy of the files that the repository still has.
    /// </summary>
    DeletedFilesOnly,
}
