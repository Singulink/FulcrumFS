namespace FulcrumFS.Backup;

/// <summary>
/// What a restore does with a file (see <see cref="RestoreEvaluator"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Whether the chain has lost a group</b> can only be asked where <see cref="IsInChain"/> is <see langword="false"/>. Then:</para>
/// <list type="bullet">
/// <item><b><see cref="IsMarkerOnly"/> is <see langword="true"/>:</b> the file is indeterminate, and the chain need not have held the group. A base puts the
/// markers of its indeterminate files before it copies their groups, so the marker of a file that was gone by then has none. The restore skips the file and
/// reports no damage: if the chain has lost the group after all, only the size of the chain shows it, as with any file without a record.</item>
/// <item><b>The file is not left out otherwise, and the chain holds all files:</b> the chain has lost the group.</item>
/// <item><b>The file is not left out otherwise, and the chain holds deleted files only:</b> the chain has lost the group if <see cref="HasDeletion"/> is
/// <see langword="true"/>, as it has held it from the run that deleted the file. Otherwise it never held it, and the data is in the base of the
/// restore.</item>
/// <item><b>The file is left out, and <see cref="IsLossPossible"/> is <see langword="true"/>:</b> nothing is proven. Either the file was deleted before the
/// span and a trim has removed its group, or the chain has lost the group of a file that the restored database can reference.</item>
/// <item><b>The file is left out, and <see cref="IsLossPossible"/> is <see langword="false"/>:</b> the restore needs no group of it, and nothing is said about
/// one.</item>
/// </list>
/// <para>
/// A lost group that nothing names has no result at all: that of a file that has been live since the base, or whose records were trimmed.</para>
/// </remarks>
/// <param name="FileGuid">The <see cref="FileId.Guid"/> of the file.</param>
/// <param name="Outcome">What becomes of the file.</param>
/// <param name="IsInChain"><see langword="true"/> if the chain holds the file's group, and <see langword="false"/> if only a manifest or an indeterminate marker
/// names the file. The remarks say when that means that the chain has lost the group.</param>
internal readonly record struct RestoreFileResult(Guid FileGuid, RestoreOutcome Outcome, bool IsInChain)
{
    /// <summary>
    /// Gets a value indicating whether a manifest says that the file was deleted, in whichever run.
    /// </summary>
    public bool HasDeletion { get; init; }

    /// <summary>
    /// Gets a value indicating whether the file is left out only because its group is not in the chain and the reason cannot be known: the manifests that are
    /// left say that it was deleted in the span or after it, and that can be the repeat of a deletion whose record and group were trimmed. A restore should
    /// say so, since the group can also have been lost.
    /// </summary>
    public bool IsLossPossible { get; init; }

    /// <summary>
    /// Gets a value indicating whether an indeterminate marker is all that the chain has of the file: neither its group nor a line of a manifest.
    /// </summary>
    public bool IsMarkerOnly { get; init; }
}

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
