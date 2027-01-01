namespace FulcrumFS.Backup;

/// <summary>
/// What a target holds for a repository, as it was before a new chain is made there (see <see cref="IBackupTargetWork.GetHoldingsAsync"/>).
/// </summary>
/// <param name="HighestRun">The highest run number that the target holds: that of the newest committed manifest of all chains of the repository there, closed ones
/// included, or zero if it holds none.</param>
/// <param name="OpenChains">The chains of the repository there that are not closed. One whose <c>chain.info</c> cannot be read is not among them.</param>
internal sealed record BackupTargetHoldings(long HighestRun, IReadOnlyList<BackupChainInfo> OpenChains);
