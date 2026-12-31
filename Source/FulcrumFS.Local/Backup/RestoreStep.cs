namespace FulcrumFS.Backup;

/// <summary>
/// The points of a restore at which its test hook is called (see <see cref="RestoreWriter.StepHook"/>). An exception thrown from the hook fails the restore
/// there. No production code uses it.
/// </summary>
internal enum RestoreStep
{
    /// <summary>
    /// The chain is held, and nothing of it has been read.
    /// </summary>
    ChainOpened,

    /// <summary>
    /// The manifests and the plan are in local files, the runs have been found to be ones that the chain can serve, and nothing has been created in the
    /// destination.
    /// </summary>
    ManifestsCopied,

    /// <summary>
    /// The directories of the repository are there and empty.
    /// </summary>
    DirectoriesCreated,

    /// <summary>
    /// A group is about to be copied. Raised with the path of its directory.
    /// </summary>
    GroupCopying,

    /// <summary>
    /// A file of a group has been written and not flushed. Raised with the key that it has in the chain.
    /// </summary>
    FileWritten,

    /// <summary>
    /// A lost file is in place. Raised with its name.
    /// </summary>
    LostFilePlaced,

    /// <summary>
    /// Every group and every lost file is in place and flushed. <c>chain.info</c> has not been read again.
    /// </summary>
    FilesCompleted,

    /// <summary>
    /// <c>chain.info</c> has been read again and still allows the restore. The info file has not been written.
    /// </summary>
    ChainInfoReadAgain,

    /// <summary>
    /// The info file is in place, and the base directory has not been flushed.
    /// </summary>
    InfoFileMoved,
}
