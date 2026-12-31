namespace FulcrumFS.Backup;

/// <summary>
/// The lease of a chain on an S3-style service (the plan's 10.11): an object that is only ever written under a condition, and that its holder writes again and
/// again. One that has not changed for a whole <see cref="Period"/> is abandoned, and anybody can take it over.
/// </summary>
/// <remarks>
/// <para>
/// <b>Clocks are never compared.</b> Whoever wants the lease measures with a clock of its own for how long the tag of the object has not changed, and counts
/// from after a reading. The holder counts from before the write that it renewed the lease with. So the holder's time is over first, whatever the clocks say.
/// </para>
/// <para>
/// <b>The holder stops early.</b> It counts its lease as lost once it has not been renewed for <see cref="Validity"/>, and cancels what it has sent. What
/// remains of the period is the time that a request has to come to its end which was under way then.</para>
/// </remarks>
internal sealed class S3Lease
{
    // A tag that no object has, in the form that every service takes.
    private const string NoTag = "\"00000000000000000000000000000000\"";

    // How often a write of the lease is made again because the one before it had been carried out after all.
    private const int MaxOwnConflicts = 3;

    // Far more than the content of a lease has.
    private const int MaxContentLength = 4096;

    /// <summary>
    /// How long a lease that is not renewed is held, for everybody but its holder.
    /// </summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the holder waits before it renews its lease.
    /// </summary>
    public static readonly TimeSpan RenewalInterval = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long the holder goes by a lease that it could not renew.
    /// </summary>
    public static readonly TimeSpan Validity = TimeSpan.FromSeconds(40);

    /// <summary>
    /// How long the holder waits for one renewal. It is half of the time in which the lease can be renewed, so that one request which is never answered, as on
    /// a connection that has gone without a word, leaves the time for another.
    /// </summary>
    public static readonly TimeSpan RenewalTimeout = (Validity - RenewalInterval) / 2;

    /// <summary>
    /// How soon a renewal that failed is made again.
    /// </summary>
    public static readonly TimeSpan RenewalRetryDelay = TimeSpan.FromSeconds(2);

    // How long the giving up of a lease may take. If it fails, the lease ends as an abandoned one does.
    private static readonly TimeSpan _giveUpTimeout = TimeSpan.FromSeconds(10);

    private readonly S3BackupStore _store;
    private readonly string _objectKey;
    private readonly string _processKey;
    private readonly BackupChainAddress _chain;
    private readonly TimeProvider _timeProvider;
    private readonly Guid _writerId = Guid.NewGuid();
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _stopped = new();

    // The tag of the holder's last write. Only one call or the renewal uses it at a time.
    private string _tag = NoTag;

    private Task _renewal = Task.CompletedTask;

    // The timestamp at which the renewal goes on: one that has passed while it is under way, and the last one there is once nothing renews the lease any more.
    private long _renewalDueAt;

    private volatile RenewalTime _renewedAt;
    private volatile bool _isLost;
    private bool _isRemoved;

    private S3Lease(S3BackupStore store, string objectKey, BackupChainAddress chain)
    {
        _store = store;
        _objectKey = objectKey;
        _processKey = store.GetProcessKey(objectKey);
        _chain = chain;
        _timeProvider = store.Settings.TimeProvider;
        _renewedAt = GetTime();
    }

    /// <summary>
    /// Gets a token that is signalled when the lease is gone without having been given up.
    /// </summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Gets a value indicating whether the renewal waits for a time that has not come yet, or has ended.
    /// </summary>
    /// <remarks>
    /// A seam for the tests, which nothing in the library uses. They move the clock, and must not move it past the end of the lease while a renewal is under
    /// way. What it costs is a reading of the clock and a write of a field for each wait of the renewal, and one more write at its end.
    /// </remarks>
    internal bool IsRenewalAtRest => _timeProvider.GetTimestamp() < Volatile.Read(ref _renewalDueAt);

    /// <summary>
    /// Takes the lease of a chain. It does not wait for one that is held. The lease is not renewed before <see cref="StartRenewing"/>.
    /// </summary>
    /// <exception cref="BackupTargetException">Another writer holds the lease, or a request failed.</exception>
    public static async Task<S3Lease> TakeAsync(S3BackupStore store, string objectKey, BackupChainAddress chain, CancellationToken cancellationToken)
    {
        var lease = new S3Lease(store, objectKey, chain);
        var condition = BackupCondition.MustNotExist;

        if (await lease.ReadAsync(cancellationToken).ConfigureAwait(false) is { } current)
        {
            if (!current.Content.IsGivenUp)
            {
                var remaining = S3LeaseWatch.Observe(lease._processKey, current.Tag, Period, lease._timeProvider);

                if (remaining > TimeSpan.Zero)
                    throw lease.CreateHeldException(remaining);
            }

            condition = BackupCondition.MustMatch(current.Tag);
        }

        var time = lease.GetTime();

        try
        {
            lease._tag = await lease.WriteAsync(condition, isGivenUp: false, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
        {
            // Another writer was faster, or the holder is alive after all.
            throw lease.CreateHeldException(Period, ex);
        }

        lease._renewedAt = time;
        S3LeaseWatch.Forget(lease._processKey);

        return lease;
    }

    /// <summary>
    /// Checks that the service goes by the conditions of a write, by two writes of the lease that have to fail. A service that ignores them has no commits and
    /// no leases, and no chain is started on it.
    /// </summary>
    /// <remarks>
    /// This finds a service that lacks conditional writes. It does not show that those of one that has them are atomic.
    /// </remarks>
    /// <exception cref="BackupTargetException">The service ignores a condition (<see cref="BackupTargetErrorKind.Unsupported"/>), or a request failed in
    /// another way.</exception>
    public async Task TestConditionsAsync(CancellationToken cancellationToken)
    {
        foreach (var condition in (BackupCondition[])[BackupCondition.MustNotExist, BackupCondition.MustMatch(NoTag)])
        {
            try
            {
                await WriteAsync(condition, isGivenUp: false, cancellationToken).ConfigureAwait(false);
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
            {
                continue;
            }

            throw new BackupTargetException(
                BackupTargetErrorKind.Unsupported, "The service ignores the condition of a write, so no backups can be kept on it.");
        }
    }

    /// <summary>
    /// Begins to renew the lease until it is lost, given up or removed.
    /// </summary>
    public void StartRenewing() => _renewal = Task.Run(RenewAsync);

    /// <summary>
    /// Throws if the lease is lost, which it also is once it was not renewed in time.
    /// </summary>
    public void ThrowIfLost()
    {
        if (!_isLost && GetRemainingValidity() <= TimeSpan.Zero)
            Lose();

        if (_isLost)
            throw new BackupTargetException(BackupTargetErrorKind.LeaseLost, $"The lease of the chain '{_chain}' is lost.");
    }

    /// <summary>
    /// Ends the lease without telling anybody, as the end of the process does.
    /// </summary>
    public async ValueTask AbandonAsync()
    {
        await _stopped.CancelAsync().ConfigureAwait(false);
        await _renewal.ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the lease up, so that the next writer can have it at once. It does not throw. If it fails, the lease ends as an abandoned one does. One that is lost
    /// or was removed is left as it is.
    /// </summary>
    /// <param name="canRequestsBeInFlight">Whether a request that the holder has sent may still be carried out. The lease is not given up then but left to end
    /// by itself, so that nobody else holds the chain before the request must have come to its end.</param>
    public async ValueTask GiveUpAsync(bool canRequestsBeInFlight)
    {
        await AbandonAsync().ConfigureAwait(false);

        if (_isLost || _isRemoved)
            return;

        if (!canRequestsBeInFlight)
        {
            using var timeoutSource = new CancellationTokenSource(_giveUpTimeout);

            try
            {
                if (await TryWriteOwnAsync(isGivenUp: true, timeoutSource.Token).ConfigureAwait(false))
                    return;
            }
            catch (Exception ex) when (ex is BackupTargetException or OperationCanceledException)
            {
            }
        }

        // This process knows that nobody renews it any more, so its next writer need not begin to watch it.
        S3LeaseWatch.Observe(_processKey, _tag, Period, _timeProvider);
    }

    /// <summary>
    /// Deletes the object of the lease, which is the last one of a chain that is removed. If it fails the call can be made again.
    /// </summary>
    /// <exception cref="BackupTargetException">The request failed.</exception>
    public async Task RemoveAsync(S3ChainUser user, CancellationToken cancellationToken)
    {
        // A renewal could only fail once the object is gone.
        await AbandonAsync().ConfigureAwait(false);

        foreach (var failure in await _store.DeleteAsync(user, [_objectKey], cancellationToken).ConfigureAwait(false))
            throw failure.Exception;

        _isRemoved = true;
    }

    private async Task RenewAsync()
    {
        var delay = GetTimeUntilRenewal();

        try
        {
            while (true)
            {
                // The timer is set before the time is told, so that whoever moves the clock then reaches it.
                var wait = Task.Delay(delay, _timeProvider, _stopped.Token);
                Volatile.Write(ref _renewalDueAt, _timeProvider.GetTimestamp() + (long)(delay.TotalSeconds * _timeProvider.TimestampFrequency));
                await wait.ConfigureAwait(false);

                if (GetRemainingValidity() is var remaining && remaining > TimeSpan.Zero)
                {
                    using var timeoutSource = new CancellationTokenSource(remaining < RenewalTimeout ? remaining : RenewalTimeout, _timeProvider);
                    using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(timeoutSource.Token, _stopped.Token);

                    try
                    {
                        if (!await TryWriteOwnAsync(isGivenUp: false, linkedSource.Token).ConfigureAwait(false))
                        {
                            Lose();
                            return;
                        }

                        delay = GetTimeUntilRenewal();
                    }
                    catch (Exception ex) when (ex is BackupTargetException || (ex is OperationCanceledException && !_stopped.IsCancellationRequested))
                    {
                        // Whatever it is, it may be over soon.
                        delay = RenewalRetryDelay;
                    }
                }

                remaining = GetRemainingValidity();

                if (remaining <= TimeSpan.Zero)
                {
                    Lose();
                    return;
                }

                if (delay > remaining)
                    delay = remaining;
            }
        }
        catch (OperationCanceledException) when (_stopped.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _renewalDueAt, long.MaxValue);
        }
    }

    // Writes the lease as its holder. Returns false if it is another's by now, or is gone. A conflict can also come from an earlier write of this holder that
    // was carried out although its call failed. The lease is held since then, but counts as renewed only by a write whose answer has come.
    private async Task<bool> TryWriteOwnAsync(bool isGivenUp, CancellationToken cancellationToken)
    {
        for (int i = 0; i < MaxOwnConflicts; i++)
        {
            var time = GetTime();

            try
            {
                _tag = await WriteAsync(BackupCondition.MustMatch(_tag), isGivenUp, cancellationToken).ConfigureAwait(false);
                _renewedAt = time;

                return true;
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
            {
                if (await ReadAsync(cancellationToken).ConfigureAwait(false) is not { } current || current.Content.WriterId != _writerId)
                    return false;

                _tag = current.Tag;
            }
        }

        return false;
    }

    private Task<string> WriteAsync(BackupCondition condition, bool isGivenUp, CancellationToken cancellationToken)
    {
        // Nobody has to know of a write that was not answered: one that comes late finds that its condition does not hold.
        var write = new S3Write(S3ChainUser.Anyone, _objectKey) { Condition = condition, IsPaced = true };
        return _store.PutAsync(write, BackupContent.FromBytes(new S3LeaseContent(_writerId, isGivenUp).GetBytes()), cancellationToken);
    }

    private async Task<(string Tag, S3LeaseContent Content)?> ReadAsync(CancellationToken cancellationToken)
    {
        BackupObjectStream stream;

        try
        {
            stream = await _store.OpenReadAsync(S3ChainUser.Anyone, _objectKey, _objectKey, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.InnerException is { } inner && S3Failure.IsMissingObject(inner))
        {
            return null;
        }

        await using (stream.ConfigureAwait(false))
        {
            byte[] buffer = new byte[MaxContentLength];
            int length = await stream.Content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);

            return (stream.Info.Tag!, S3LeaseContent.Parse(buffer.AsSpan(0, length)));
        }
    }

    private void Lose()
    {
        _isLost = true;

        // Not on this thread: it runs whatever was registered for it. A second call does nothing.
        _ = _lost.CancelAsync();
    }

    // Counted from the last renewal, so that one that took long does not put off the next.
    private TimeSpan GetTimeUntilRenewal()
    {
        var delay = GetRemainingValidity() - (Validity - RenewalInterval);
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    private RenewalTime GetTime() => new(_timeProvider.GetTimestamp(), _timeProvider.GetUtcNow());

    // The monotonic clock of some systems stands still while the machine sleeps, and the lease does not. So the system time counts as well, if it has advanced
    // more. If it was set forward, the lease ends early, which costs no more than the rest of the work under it.
    private TimeSpan GetRemainingValidity()
    {
        var renewedAt = _renewedAt;
        var elapsed = _timeProvider.GetElapsedTime(renewedAt.Timestamp);
        var systemElapsed = _timeProvider.GetUtcNow() - renewedAt.SystemTime;

        return Validity - (systemElapsed > elapsed ? systemElapsed : elapsed);
    }

    private BackupTargetException CreateHeldException(TimeSpan retryAfter, Exception? innerException = null)
    {
        return new(BackupTargetErrorKind.LeaseHeld, $"Another writer holds the chain '{_chain}', or has ended without giving it up.", innerException)
        {
            RetryAfter = retryAfter,
        };
    }

    private sealed record RenewalTime(long Timestamp, DateTimeOffset SystemTime);
}
