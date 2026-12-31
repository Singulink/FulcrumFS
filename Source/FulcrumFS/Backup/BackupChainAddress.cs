namespace FulcrumFS.Backup;

/// <summary>
/// Says which chain of a target is meant: the repository it belongs to, and its own ID.
/// </summary>
internal readonly record struct BackupChainAddress(Guid RepositoryId, Guid ChainId)
{
    /// <summary>
    /// Returns the key of the chain in the root of its target (see <see cref="BackupChainLayout.GetChainKey"/>).
    /// </summary>
    public override string ToString() => BackupChainLayout.GetChainKey(RepositoryId, ChainId);
}

/// <summary>
/// Specifies what opening the writer of a chain does if the target has no such chain, which is one with no <c>chain.info</c>.
/// </summary>
internal enum BackupChainOpenMode
{
    /// <summary>
    /// The writer of a new chain is opened, for its first commit to be that of its <c>chain.info</c>. A chain that is there is opened as it is.
    /// </summary>
    CreateIfMissing,

    /// <summary>
    /// The call fails with <see cref="BackupTargetErrorKind.NotFound"/> and creates nothing, so that a chain that was lost is never silently made again.
    /// </summary>
    Existing,
}
