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
/// remains of the period is <see cref="SettlingTime"/>, in which a request can still arrive that it had sent. So however a writer ends, nobody else has the
/// chain before the last of its requests has had that time.</para>
/// <list type="table">
/// <listheader><term>Time since the start of the last write that renewed the lease</term><description>What happens</description></listheader>
/// <item><term>0 s</term><description>The holder writes the lease. Whoever watches it counts from here at the earliest.</description></item>
/// <item><term>20 s (<see cref="RenewalInterval"/>)</term><description>It is renewed, and all times begin again. A renewal gets 5 s
/// (<see cref="RenewalTimeout"/>), and one that fails is made again 2 s later (<see cref="RenewalRetryDelay"/>).</description></item>
/// <item><term>20, 27 and 34 s</term><description>The three renewals for which there is time if none of them is answered. The last one ends at 39 s.
/// </description></item>
/// <item><term>27 s, if the renewal of 20 s was carried out after all</term><description>The holder looks at the lease before it writes it again, and finds that
/// write there. The lease counts as renewed at 20 s, and is renewed next at 40 s. So a service that carries every renewal out and takes longer than 5 s for its
/// answer does not cost the lease.</description></item>
/// <item><term>40 s (<see cref="Validity"/>)</term><description>The holder counts the lease as lost, gives up what it has sent and sends nothing more.
/// </description></item>
/// <item><term>40 to 100 s (<see cref="SettlingTime"/>)</term><description>Nobody holds the chain. What the holder had sent can still arrive.</description></item>
/// <item><term>100 s (<see cref="Period"/>)</term><description>Whoever has seen the lease unchanged since the beginning takes it. One who sees it for the
/// first time later than that waits for a whole period from then.</description></item>
/// </list>
/// <para>
/// The same times cover every end of a writer. One that is disposed with all of its requests answered gives the lease up, and the next writer has it at once. One
/// that is disposed while a request may be in flight, one whose process has ended and one that has lost its lease all send nothing more from 40 s on at the
/// latest, so at least <see cref="SettlingTime"/> goes by before anybody else has the chain.</para>
/// <para>
/// <b>Whoever takes over a lease that was not given up ends the uploads that are open under the chain first.</b> The completion of a long one can take minutes, and
/// would otherwise put the object of the old holder there after the new one has deleted or replaced it. R2 documents that nothing can complete an upload once it
/// answers that there is none. AWS documents no such thing of a completion that it is working on when the upload is aborted, so there it is only likely.</para>
/// <para>
/// <b>A machine that slept has lost its lease,</b> because its system time says so. <b>A virtual machine that was paused need not notice:</b> both of its
/// clocks can stand still meanwhile. When it goes on, it takes the lease for its own until the next renewal shows that it is another's, at most 20 s later, and
/// sends what it was about to send. A commit does no harm then, since its condition does not hold once the new holder has written the object. A deletion is
/// sent only within two seconds of a renewal that was answered (see <see cref="ConfirmAsync"/>). A put has neither, and can replace the file or the marker of a variant
/// with an older one.</para>
/// </remarks>
internal sealed class S3Lease
{
    /// <summary>
    /// How long a request that was not answered counts as in flight after it was given up. Its connection was closed then in a way that keeps the system from
    /// delivering what has not arrived (see <see cref="S3HttpClientFactory"/>), and this is the time for a service to come to the end of what has.
    /// </summary>
    /// <remarks>
    /// It is a choice, since no service documents such a time. The one request that is known to take longer is the completion of a very large upload. A writer
    /// that goes on completes or aborts the upload again, and the next writer ends what one that has ended leaves open.
    /// </remarks>
    public static readonly TimeSpan SettlingTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the holder goes by a lease that it could not renew.
    /// </summary>
    public static readonly TimeSpan Validity = TimeSpan.FromSeconds(40);

    /// <summary>
    /// How long a lease that is not renewed is held, for everybody but its holder.
    /// </summary>
    public static readonly TimeSpan Period = Validity + SettlingTime;

    /// <summary>
    /// How long the holder waits before it renews its lease.
    /// </summary>
    public static readonly TimeSpan RenewalInterval = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long the holder waits for one renewal. The time in which the lease can be renewed is enough for three of them with
    /// <see cref="RenewalRetryDelay"/> in between, so two that are never answered, as on a connection that has gone without a word, do not lose the lease.
    /// </summary>
    public static readonly TimeSpan RenewalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How soon a renewal that failed is made again.
    /// </summary>
    public static readonly TimeSpan RenewalRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// For how long a renewal is as good as one that is made right before a deletion, so that deletions which follow each other closely do not each pay for one.
    /// </summary>
    public static readonly TimeSpan ConfirmationTime = TimeSpan.FromSeconds(2);

    // A tag that no object has, in the form that every service takes.
    private const string NoTag = "\"00000000000000000000000000000000\"";

    // What the key of the lease has added for an object that is never there.
    private const string NoObjectSuffix = ".none";

    // How often a write of the lease is made again because the one before it had been carried out after all.
    private const int MaxOwnConflicts = 3;

    // Far more than the content of a lease has.
    private const int MaxContentLength = 4096;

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

    // Held by whoever writes or removes the object of the lease.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The tag of the holder's last write that was answered. Under the gate, once the lease is renewed.
    private string _tag = NoTag;

    // The writes since then, by their nonces, with the time at which they began. Each may have been carried out, or may still be. Under the gate.
    private readonly Dictionary<Guid, RenewalTime> _openWrites = [];

    private Task _renewal = Task.CompletedTask;

    // The timestamp at which the renewal goes on: one that has passed while it is under way, and the last one there is once nothing renews the lease any more.
    private long _renewalDueAt;

    private volatile RenewalTime _renewedAt;
    private volatile bool _isLost;
    private volatile bool _isRemovalSent;
    private volatile bool _isRemoved;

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
    /// Gets a value indicating whether the object of the lease was removed by its holder.
    /// </summary>
    public bool IsRemoved => _isRemoved;

    /// <summary>
    /// Gets a value indicating whether nothing writes the lease and the renewal waits for a time that has not come yet, or has ended.
    /// </summary>
    /// <remarks>
    /// A seam for the tests, which nothing in the library uses. They move the clock, and must not move it past the end of the lease while a renewal is under
    /// way. What it costs is a reading of the clock and a write of a field for each wait of the renewal, and one more write at its end.
    /// </remarks>
    internal bool IsRenewalAtRest => _gate.CurrentCount > 0 && _timeProvider.GetTimestamp() < Volatile.Read(ref _renewalDueAt);

    /// <summary>
    /// Takes the lease of a chain. It does not wait for one that is held. The lease is not renewed before <see cref="StartRenewing"/>.
    /// </summary>
    /// <exception cref="BackupTargetException">Another writer holds the lease, or a request failed.</exception>
    public static async Task<S3Lease> TakeAsync(S3BackupStore store, string objectKey, BackupChainAddress chain, CancellationToken cancellationToken)
    {
        var lease = new S3Lease(store, objectKey, chain);
        var condition = BackupCondition.MustNotExist;
        IReadOnlyList<S3OpenUpload> openUploads = [];
        bool isGivenUp = false;

        if (await lease.ReadAsync(cancellationToken).ConfigureAwait(false) is { } current)
        {
            isGivenUp = current.Content.IsGivenUp;

            if (!isGivenUp && S3LeaseWatch.Observe(lease._processKey, current.Tag, Period, lease._timeProvider) is var remaining && remaining > TimeSpan.Zero)
                throw lease.CreateHeldException(remaining);

            condition = BackupCondition.MustMatch(current.Tag);
        }

        // A new chain has none, and costs a request here. It shows whether the service can list them and the credentials have the right to it, which would
        // otherwise come out when a writer has ended in the middle of its work. Before the lease is taken, so that everything stays as it is if they have not.
        if (!isGivenUp)
            openUploads = await lease.ListUploadsAsync(cancellationToken).ConfigureAwait(false);

        // Counted from before the first attempt. All of them together take less than the lease is valid for.
        var time = lease.GetTime();

        try
        {
            var content = new S3LeaseContent(lease._writerId, IsGivenUp: false);
            lease._tag = await lease.WriteAsync(condition, content, RenewalTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
        {
            // Another writer was faster, or the holder is alive after all.
            throw lease.CreateHeldException(Period, ex);
        }

        lease._renewedAt = time;
        S3LeaseWatch.Forget(lease._processKey);

        try
        {
            await lease.AbortUploadsAsync(openUploads, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The next writer has to do it, which it does not where the lease was given up.
            await lease.GiveUpAsync(canRequestsBeInFlight: true).ConfigureAwait(false);
            throw;
        }

        return lease;
    }

    /// <summary>
    /// Checks that the service goes by the conditions of a put and by those of the completion of an upload, by two of each that write the lease and have to
    /// fail. A service that ignores them has no commits and no leases, and no chain is started on it.
    /// </summary>
    /// <remarks>
    /// This finds a service that lacks conditional writes. It does not show that those of one that has them are atomic.
    /// </remarks>
    /// <exception cref="BackupTargetException">The service ignores a condition (<see cref="BackupTargetErrorKind.Unsupported"/>), or a request failed in
    /// another way.</exception>
    public async Task TestConditionsAsync(CancellationToken cancellationToken)
    {
        foreach (bool isInParts in (bool[])[false, true])
        {
            foreach (var condition in (BackupCondition[])[BackupCondition.MustNotExist, BackupCondition.MustMatch(NoTag)])
            {
                try
                {
                    var content = new S3LeaseContent(_writerId, IsGivenUp: false);
                    await WriteAsync(condition, content, RenewalTimeout, cancellationToken, isInParts).ConfigureAwait(false);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
                {
                    continue;
                }

                string what = isInParts ? "completion of an upload" : "put";

                throw new BackupTargetException(
                    BackupTargetErrorKind.Unsupported, $"The service ignores the condition of the {what}, so no backups can be kept on it.");
            }
        }
    }

    /// <summary>
    /// Begins to renew the lease until it is lost, given up or removed.
    /// </summary>
    public void StartRenewing() => _renewal = Task.Run(RenewAsync);

    /// <summary>
    /// Throws if the lease is lost, which it also is once it was not renewed in time. One that its holder removed is not lost.
    /// </summary>
    public void ThrowIfLost()
    {
        if (_isRemoved)
            return;

        if (!_isLost && GetRemainingValidity() <= TimeSpan.Zero)
            Lose();

        if (_isLost)
            throw new BackupTargetException(BackupTargetErrorKind.LeaseLost, $"The lease of the chain '{_chain}' is lost.");
    }

    /// <summary>
    /// Renews the lease now and returns once that was answered, unless it was renewed within <see cref="ConfirmationTime"/>. It is called right before each
    /// request that deletes something, which has no condition of its own, so that none is sent by a holder that does not know yet that another has the chain.
    /// </summary>
    /// <exception cref="BackupTargetException">The lease is lost, or whether it is could not be found out.</exception>
    public async Task ConfirmAsync(CancellationToken cancellationToken)
    {
        ThrowIfLost();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (Validity - GetRemainingValidity() >= ConfirmationTime &&
                !await TryWriteOwnAsync(isGivenUp: false, RenewalTimeout, cancellationToken).ConfigureAwait(false))
            {
                Lose();
            }
        }
        finally
        {
            _gate.Release();
        }

        ThrowIfLost();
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
    /// by itself, so that nobody else holds the chain before the request has had its <see cref="SettlingTime"/>.</param>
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
                await _gate.WaitAsync(timeoutSource.Token).ConfigureAwait(false);

                try
                {
                    if (await TryWriteOwnAsync(isGivenUp: true, RenewalTimeout, timeoutSource.Token).ConfigureAwait(false))
                        return;
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex) when (ex is BackupTargetException or OperationCanceledException)
            {
            }
        }

        // This process knows that nobody renews it any more, so its next writer need not begin to watch it.
        S3LeaseWatch.Observe(_processKey, _tag, Period, _timeProvider);
    }

    /// <summary>
    /// Deletes the object of the lease, which is the last one of a chain that is removed. If it fails the lease is still renewed and the call can be made again.
    /// It has succeeded as well if the object is another writer's by now, which only happens once this holder's is gone.
    /// </summary>
    /// <remarks>
    /// <b>Another writer can have the lease as soon as this one is deleted,</b> so a request that is repeated because its answer was lost must not delete what is
    /// there by then. It has the tag of this holder's lease as its condition, and a service that ignores the conditions of deletions, which not all of them
    /// have, gets the request once only, right after the lease was renewed. Which kind of service it is shows a deletion of an object that is never there: with
    /// a condition it must fail, and without one it succeeds.
    /// </remarks>
    /// <exception cref="BackupTargetException">A request failed.</exception>
    public async Task RemoveAsync(S3ChainUser user, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (!_isRemoved)
            {
                await RemoveCoreAsync(user, cancellationToken).ConfigureAwait(false);
                _isRemoved = true;
            }

            await _stopped.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RemoveCoreAsync(S3ChainUser user, CancellationToken cancellationToken)
    {
        if (await _store.HasConditionalDeletionAsync(_objectKey + NoObjectSuffix, NoTag, cancellationToken).ConfigureAwait(false))
        {
            string? triedTag = null;

            // The tag is an older one if a renewal was carried out whose answer was lost. If the one that is there fails too, the service does not take it here in
            // the form in which it gives it.
            while (triedTag != _tag)
            {
                _isRemovalSent = true;
                triedTag = _tag;

                if (await _store.TryDeleteAsync(user, _objectKey, _tag, cancellationToken).ConfigureAwait(false) ||
                    !await TryReadOwnAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }

        if (!await TryWriteOwnAsync(isGivenUp: false, RenewalTimeout, cancellationToken).ConfigureAwait(false))
            return;

        _isRemovalSent = true;

        try
        {
            await _store.DeleteOnceAsync(user, _objectKey, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unreachable)
        {
            if (await TryReadOwnAsync(cancellationToken).ConfigureAwait(false))
                throw;
        }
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
                        if (!await TryRenewAsync(linkedSource.Token).ConfigureAwait(false))
                        {
                            // Whoever has asked for its removal finds that it is gone.
                            if (_isRemovalSent)
                                _isRemoved = true;
                            else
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

    // Returns false if the lease is another's by now, or is gone. A confirmation can have renewed it already.
    private async Task<bool> TryRenewAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (GetTimeUntilRenewal() > TimeSpan.Zero)
                return true;

            // An earlier renewal can have been carried out although it got no answer in time. If it was, there is time until the next.
            if (_openWrites.Count > 0)
            {
                if (!await TryReadOwnAsync(cancellationToken).ConfigureAwait(false))
                    return false;

                if (GetTimeUntilRenewal() > TimeSpan.Zero)
                    return true;
            }

            return await TryWriteOwnAsync(isGivenUp: false, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Writes the lease as its holder, under the gate. Returns false if it is another's by now, or is gone. A conflict can also come from an earlier write of this
    // holder that was carried out although its call failed, also long after that: it is found by the ID of the writer, and the lease is written over it.
    private async Task<bool> TryWriteOwnAsync(bool isGivenUp, TimeSpan? requestTimeout, CancellationToken cancellationToken)
    {
        for (int i = 0; i < MaxOwnConflicts; i++)
        {
            var content = new S3LeaseContent(_writerId, isGivenUp);
            var time = GetTime();
            _openWrites.Add(content.Nonce, time);

            try
            {
                _tag = await WriteAsync(BackupCondition.MustMatch(_tag), content, requestTimeout, cancellationToken).ConfigureAwait(false);
                _renewedAt = time;
                _openWrites.Clear();

                return true;
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict || S3Failure.IsMissingObject(ex))
            {
                if (!await TryReadOwnAsync(cancellationToken).ConfigureAwait(false))
                    return false;
            }
        }

        return false;
    }

    // Nobody has to know of a write that was not answered: one that comes late finds that its condition does not hold.
    private Task<string> WriteAsync(
        BackupCondition condition, S3LeaseContent content, TimeSpan? requestTimeout, CancellationToken cancellationToken, bool isInParts = false)
    {
        var write = new S3Write(S3ChainUser.Anyone, _objectKey)
        {
            Condition = condition,
            IsPaced = true,
            RequestTimeout = requestTimeout,
            IsInParts = isInParts,
        };

        return _store.PutAsync(write, BackupContent.FromBytes(content.GetBytes()), cancellationToken);
    }

    // Looks at the lease, under the gate. Returns false if it is another's or is gone. If it has a later write of this holder than the last one that was answered,
    // the holder goes on from that one. Whoever watches the lease has seen it after it began, so the lease is held from its beginning on. The other writes had the
    // same tag for their condition, or an older one, and come to nothing now.
    private async Task<bool> TryReadOwnAsync(CancellationToken cancellationToken)
    {
        if (await ReadAsync(cancellationToken).ConfigureAwait(false) is not { } current || current.Content.WriterId != _writerId)
            return false;

        if (current.Tag != _tag)
        {
            _tag = current.Tag;

            if (_openWrites.TryGetValue(current.Content.Nonce, out var time))
                _renewedAt = time;

            _openWrites.Clear();
        }

        return true;
    }

    private async Task<IReadOnlyList<S3OpenUpload>> ListUploadsAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _store.ListUploadsAsync(_objectKey[..^S3ChainObjects.LeaseKey.Length], cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.AccessDenied)
        {
            throw CreateUploadsException("list the multipart uploads of the bucket (s3:ListBucketMultipartUploads)", ex);
        }
    }

    private async Task AbortUploadsAsync(IReadOnlyList<S3OpenUpload> uploads, CancellationToken cancellationToken)
    {
        foreach (var upload in uploads)
        {
            // Nothing else renews the lease yet, and there can be many.
            await ConfirmAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await _store.AbortUploadAsync(upload, cancellationToken).ConfigureAwait(false);
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.AccessDenied)
            {
                throw CreateUploadsException("abort multipart uploads (s3:AbortMultipartUpload)", ex);
            }
        }
    }

    private BackupTargetException CreateUploadsException(string right, BackupTargetException exception)
    {
        string message = $"A writer of the chain '{_chain}' that goes on after one which has not given it up has to end the uploads of that one. " +
            $"The credentials need the right to {right}. {exception.Message}";

        return new(BackupTargetErrorKind.AccessDenied, message, exception);
    }

    private async Task<(string Tag, S3LeaseContent Content)?> ReadAsync(CancellationToken cancellationToken)
    {
        BackupObjectStream stream;

        try
        {
            stream = await _store.OpenReadAsync(S3ChainUser.Anyone, _objectKey, _objectKey, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (S3Failure.IsMissingObject(ex))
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
