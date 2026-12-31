namespace FulcrumFS.Backup;

/// <summary>
/// The closing of a chain that gets no more backups (the plan's 9.1 and 10.9): for the chain-level call and for the workers of a repository's targets.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is one commit of <c>chain.info</c>,</b> under the lease of the chain and on the condition that the file is as it was read under that lease. So whatever
/// interrupts it, the chain is open as it was or closed, and closing it again goes on from either.</para>
/// <para>
/// <b>A chain is never opened again,</b> so one that says that it is closed is left alone without its lease being taken. A chain that is being deleted is
/// closed too.</para>
/// <para>
/// <b>The run</b> that is recorded is the one the chain is as of. An apply that was interrupted after its commit can have left a manifest one run ahead of it,
/// which stays and which a restore reads like the others.</para>
/// </remarks>
internal static class BackupChainClose
{
    // Added to the time that a target asks to be given, since a timer can be a little ahead of the clock that the target measures it with.
    private static readonly TimeSpan _leaseMargin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Closes a chain, with one attempt to take its lease.
    /// </summary>
    /// <param name="target">The target.</param>
    /// <param name="address">The chain.</param>
    /// <param name="timeProvider">The system clock, which gives the time of the close if the chain says that it is accepted as it is.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests. A call that is cancelled may have closed the chain.</param>
    /// <returns><see langword="true"/> if the chain is closed now, whoever has closed it; <see langword="false"/> if the target has no such chain.</returns>
    /// <exception cref="BackupTargetException">Another writer holds the chain (<see cref="BackupTargetErrorKind.LeaseHeld"/>), and nothing was changed; or the
    /// target failed in another way. After a failure of the commit it may not be known whether the chain is closed.</exception>
    /// <exception cref="InvalidDataException">The <c>chain.info</c> is damaged or is that of another chain. Nothing was changed.</exception>
    /// <exception cref="NotSupportedException">A newer version of the library wrote the <c>chain.info</c>. Nothing was changed.</exception>
    public static async Task<bool> CloseAsync(
        BackupTarget target, BackupChainAddress address, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var reader = await target.OpenReaderAsync(address, cancellationToken).ConfigureAwait(false);

        await using (reader.ConfigureAwait(false))
        {
            if (await BackupChainInfoReader.TryReadAsync(reader, address, cancellationToken).ConfigureAwait(false) is not { } seen)
                return false;

            if (seen.File.Closing is not null)
                return true;
        }

        BackupChainWriter writer;

        try
        {
            writer = await target.OpenWriterAsync(address, BackupChainOpenMode.Existing, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            return false;
        }

        await using (writer.ConfigureAwait(false))
        {
            // Read again: what was seen without the lease can have changed since.
            if (await BackupChainInfoReader.TryReadAsync(writer, address, cancellationToken).ConfigureAwait(false) is not { } current)
                return false;

            if (current.File.Closing is not null)
                return true;

            // SEAM (the plan's 10.5, phase 5): the time for a chain that asks for a reference source, if the caller has a validated one. Without a time the first
            // trim that has one records it, and the retention of the chain counts from then on, which only keeps the chain for longer.
            DateTime? time = current.File.TimeValidation is BackupTimeValidation.SystemClock ? timeProvider.GetUtcNow().UtcDateTime : null;

            var file = current.File with { Closing = new BackupChainClosing(current.File.AsOf?.Run, time) };
            var content = BackupContent.FromBytes(file.GetContent(Guid.NewGuid()));

            try
            {
                await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustMatch(current.Tag), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
            {
                // Either this commit was carried out before and its answer was lost, or a writer whose lease had ended has written the file. Only what it says
                // now counts, and not whose it is.
                if (await BackupChainInfoReader.TryReadAsync(writer, address, cancellationToken).ConfigureAwait(false) is not { } there)
                    return false;

                if (there.File.Closing is null)
                    throw;
            }

            return true;
        }
    }

    /// <summary>
    /// Closes a chain as <see cref="CloseAsync"/> does. If the lease is held and the target says for how long one that was abandoned still is, this waits for
    /// that long and tries once more, for a caller that has no next time (the plan's 10.1).
    /// </summary>
    public static async Task<bool> CloseWaitingForLeaseAsync(
        BackupTarget target, BackupChainAddress address, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        TimeSpan wait;

        try
        {
            return await CloseAsync(target, address, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex is { Kind: BackupTargetErrorKind.LeaseHeld, RetryAfter: not null })
        {
            wait = ex.RetryAfter.Value + _leaseMargin;
        }

        await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
        return await CloseAsync(target, address, timeProvider, cancellationToken).ConfigureAwait(false);
    }
}
