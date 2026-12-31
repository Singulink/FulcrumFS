namespace FulcrumFS;

/// <summary>
/// What the repository knows of the chain of a target.
/// </summary>
/// <param name="ChainId">The ID of the chain.</param>
/// <param name="Content">What the policy says that the chain holds.</param>
/// <param name="AsOf">The last change set that the chain has, by the cursor.</param>
/// <param name="Next">The change set after that one, or <see langword="null"/> if the repository has none. A chain that is as of it is in order: an apply that
/// was interrupted has not written the cursor.</param>
internal sealed record BackupChainPosition(Guid ChainId, BackupTargetContent Content, ChangeSetReference AsOf, ChangeSetReference? Next);
