namespace FulcrumFS;

/// <summary>
/// The delete modes of FulcrumFS 2.x, which said when the deletion of a file took effect. They remain only as the type of the obsolete
/// <c>FileRepoOptions.DeleteMode</c> option, which no longer takes any of them: the removal of deleted files is set with
/// <c>FileRepoOptions.DeletedFileRemoval</c>.
/// </summary>
public enum DeleteMode
{
    /// <summary>
    /// In FulcrumFS 2.x, a deletion took effect when its operation or transaction completed.
    /// </summary>
    Immediate,

    /// <summary>
    /// In FulcrumFS 2.x, a deletion was marked when its operation or transaction completed, and the file was removed by a later cleaning.
    /// </summary>
    DeferredUntilClean,

    /// <summary>
    /// In FulcrumFS 2.x, the deletion of a file was deferred as with <see cref="DeferredUntilClean"/>, and the deletion of a variant took effect at
    /// once.
    /// </summary>
    DeferredFilesOnly,
}
