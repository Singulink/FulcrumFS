namespace FulcrumFS.Backup;

/// <summary>
/// The closing of a chain that gets no more backups (the plan's 9.1 and 10.9): for the chain-level call and for the workers of a repository's targets.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is one commit of <c>chain.info</c>,</b> under the lease of the chain and on the condition that the file is as it was read under that lease. So whatever
/// interrupts it, the chain is open as it was or closed, and closing it again goes on from either.</para>
/// <para>
/// <b>A chain is never opened again,</b> so one that says that it is closed is left alone. A chain that is being deleted is closed too. That is said only under
/// the lease all the same: what a reader without it sees can be of a writer that ended before it was durable, and only the opening of the next writer makes it
/// so.</para>
/// <para>
/// <b>The run</b> that is recorded is the one the chain is as of. An apply that was interrupted after its commit can have left a manifest one run ahead of it,
/// which stays and which a restore reads like the others.</para>
/// <para>
/// <b>The time</b> decides when the chain is deleted whole, so one that is too early would cost the chain. None is recorded where the chain asks for a reference
/// source, nor where the clock is behind the newest times that <c>chain.info</c> and the newest manifest have: the chain is kept, and the first trim with a
/// validated time records it. A clock that is ahead cannot be told, and keeps the chain for longer. One that was behind at the last run already is not told
/// either: that takes the headers of all manifests, which the trim reads, and the trim is what compares the time with them.</para>
/// </remarks>
internal static class BackupChainClose
{
    /// <summary>
    /// What is added to the time that a target asks to be given before its lease can be had, since a timer can be a little ahead of the clock that the target
    /// measures it with.
    /// </summary>
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Closes a chain, with one attempt to take its lease.
    /// </summary>
    /// <param name="target">The target.</param>
    /// <param name="address">The chain.</param>
    /// <param name="timeProvider">The system clock, which gives the time of the close if the chain says that it is accepted as it is and has no later time.
    /// </param>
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
            if (await BackupChainInfoReader.TryReadAsync(reader, address, cancellationToken).ConfigureAwait(false) is null)
                return false;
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
            DateTime? time = current.File.TimeValidation is BackupTimeValidation.SystemClock
                ? await TryGetTimeAsync(writer, current.File, timeProvider, cancellationToken).ConfigureAwait(false)
                : null;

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
            wait = ex.RetryAfter.Value + LeaseMargin;
        }

        await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
        return await CloseAsync(target, address, timeProvider, cancellationToken).ConfigureAwait(false);
    }

    // The time of the system clock, or null if the chain has a later one, which the clock must then have been set back from, or if that cannot be told. The
    // newest manifest is looked at even if chain.info is behind it, and whether its time was validated or not.
    private static async ValueTask<DateTime?> TryGetTimeAsync(
        BackupChainWriter writer, BackupChainInfoFile file, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        // Rounded as the times of the chain are, so that a close in the same second as the seal of a run is not taken for one before it.
        var now = BackupTime.RoundUp(timeProvider.GetUtcNow().UtcDateTime);

        if (now < file.SealedBefore?.Time || now < file.TrimmedThrough?.Time)
            return null;

        try
        {
            long newestRun = 0;

            await foreach (long run in BackupTargetWork.ListManifestsAsync(writer, cancellationToken).ConfigureAwait(false))
                newestRun = run;

            return newestRun > 0 && now < await ReadSealTimeAsync(writer, newestRun, cancellationToken).ConfigureAwait(false) ? null : now;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException || (ex is BackupTargetException { Kind: var kind } && IsLasting(kind)))
        {
            // Manifests that cannot be listed or read do not keep the chain from being closed: it could never be, and would never go.
            return null;
        }
    }

    // Whether a later attempt to read an object can be expected to fail in the same way.
    private static bool IsLasting(BackupTargetErrorKind kind)
    {
        return kind is BackupTargetErrorKind.NotFound or BackupTargetErrorKind.AccessDenied or BackupTargetErrorKind.Refused or BackupTargetErrorKind.Mismatch
            or BackupTargetErrorKind.Unsupported;
    }

    // Reads no more of the manifest than its header can have.
    private static async ValueTask<DateTime> ReadSealTimeAsync(BackupChainWriter writer, long run, CancellationToken cancellationToken)
    {
        byte[] start = new byte[BackupLineFormat.MinBufferSize];
        int length;

        var source = await writer.OpenReadAsync(BackupChainLayout.GetManifestKey(run), 0, cancellationToken).ConfigureAwait(false);

        await using (source.ConfigureAwait(false))
            length = await source.Content.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);

        using var stream = new MemoryStream(start, 0, length);
        using var reader = ManifestReader.Open(stream, BackupLineFormat.MinBufferSize);

        return reader.Header.Times.SealedAt;
    }
}
