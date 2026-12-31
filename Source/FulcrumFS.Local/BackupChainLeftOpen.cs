namespace FulcrumFS;

/// <summary>
/// Names a chain of backups that gets no more backups and that a call could not close, because its target could not be reached in time. The chain keeps
/// everything it holds and can be restored from, but it takes its space until it is closed.
/// </summary>
public sealed class BackupChainLeftOpen
{
    internal BackupChainLeftOpen(string targetId, Guid chainId)
    {
        TargetId = targetId;
        ChainId = chainId;
    }

    /// <summary>
    /// Gets the ID of the target that holds the chain.
    /// </summary>
    public string TargetId { get; }

    /// <summary>
    /// Gets the ID of the chain.
    /// </summary>
    public Guid ChainId { get; }
}
