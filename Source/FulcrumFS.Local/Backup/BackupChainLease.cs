namespace FulcrumFS.Backup;

/// <summary>
/// Opens the writer of a chain for whoever has no next time, such as a chain-level call and a restore (the plan's 10.1). A run tries again at its next time, and
/// opens the writer itself.
/// </summary>
internal static class BackupChainLease
{
    /// <summary>
    /// What is added to the time that a target asks to be given before its lease can be had, since a timer can be a little ahead of the clock that the target
    /// measures it with.
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Opens the writer of a chain that exists. If the lease is held and the target says for how long one that was abandoned still is, this waits for that long and
    /// tries once more.
    /// </summary>
    /// <param name="target">The target.</param>
    /// <param name="address">The chain.</param>
    /// <param name="timeProvider">The clock that the wait is made on.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <exception cref="BackupTargetException">The target has no such chain (<see cref="BackupTargetErrorKind.NotFound"/>), another writer holds it and may go on
    /// (<see cref="BackupTargetErrorKind.LeaseHeld"/>), or the target failed in another way.</exception>
    public static async ValueTask<BackupChainWriter> OpenWriterWaitingAsync(
        BackupTarget target, BackupChainAddress address, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try
        {
            return await target.OpenWriterAsync(address, BackupChainOpenMode.Existing, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex is { Kind: BackupTargetErrorKind.LeaseHeld, RetryAfter: { } retryAfter })
        {
            await Task.Delay(retryAfter + Margin, timeProvider, cancellationToken).ConfigureAwait(false);
        }

        return await target.OpenWriterAsync(address, BackupChainOpenMode.Existing, cancellationToken).ConfigureAwait(false);
    }
}
