namespace FulcrumFS;

/// <summary>
/// Names a chain of backups that gets no more backups and is still open, because it could not be closed yet or because the call that names it closes none. The
/// chain keeps everything it holds and can be restored from, but it takes its space until it is closed.
/// </summary>
public sealed class BackupChainLeftOpen
{
    internal BackupChainLeftOpen(string targetId, Guid chainId, Exception? failure = null)
    {
        TargetId = targetId;
        ChainId = chainId;
        Failure = failure;
    }

    /// <summary>
    /// Gets the ID of the target that holds the chain.
    /// </summary>
    public string TargetId { get; }

    /// <summary>
    /// Gets the ID of the chain.
    /// </summary>
    public Guid ChainId { get; }

    /// <summary>
    /// Gets what the last attempt to close the chain failed with, or <see langword="null"/> if none has failed: the instance has not tried yet, or does not
    /// try.
    /// </summary>
    public Exception? Failure { get; }
}
