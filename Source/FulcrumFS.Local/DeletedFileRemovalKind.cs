namespace FulcrumFS;

/// <summary>
/// The members of the removal rule (see <see cref="DeletedFileRemoval"/>).
/// </summary>
internal enum DeletedFileRemovalKind
{
    /// <summary>
    /// A run removes a deleted file once its deletion is as old as a delay (see <see cref="DeletedFileRemoval.After"/>).
    /// </summary>
    After,

    /// <summary>
    /// A run removes a deleted file once a backup that started after its deletion has completed (see <see cref="DeletedFileRemoval.OnceBackedUp"/>).
    /// </summary>
    OnceBackedUp,

    /// <summary>
    /// The commit that deletes a file removes it, and a run removes what a commit could not (see <see cref="DeletedFileRemoval.AtCommit"/>).
    /// </summary>
    AtCommit,

    /// <summary>
    /// Only a run that is called with a cut-off removes deleted files (see <see cref="DeletedFileRemoval.Manual"/>).
    /// </summary>
    Manual,
}
