namespace FulcrumFS.Backup;

/// <summary>
/// What a restore does with a file (see <see cref="RestoreEvaluator"/>).
/// </summary>
/// <param name="FileGuid">The <see cref="FileId.Guid"/> of the file.</param>
/// <param name="Outcome">What becomes of the file.</param>
/// <param name="IsInChain"><see langword="true"/> if the chain holds the file's group, and <see langword="false"/> if only a manifest or an indeterminate marker
/// names the file. In a chain that holds deleted files only, that is how a file comes up whose data is in the base of the restore. In a chain that holds
/// all files, one that is not left out has lost its group.</param>
internal readonly record struct RestoreFileResult(Guid FileGuid, RestoreOutcome Outcome, bool IsInChain);

/// <summary>
/// What becomes of a file in a restore.
/// </summary>
internal enum RestoreOutcome : byte
{
    /// <summary>
    /// The file is not in the restored repository.
    /// </summary>
    LeftOut,

    /// <summary>
    /// The file is restored, and nothing is asked about it.
    /// </summary>
    Live,

    /// <summary>
    /// The file is restored and listed as indeterminate, so that the restored database decides whether it stays.
    /// </summary>
    Indeterminate,
}
