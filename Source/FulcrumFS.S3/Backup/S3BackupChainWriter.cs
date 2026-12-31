using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// Writes a chain on an S3-style service, and holds its lease (the plan's 10.11).
/// </summary>
/// <remarks>
/// <para>
/// <b>A put is durable and visible when it returns,</b> and so is a deletion, so a flush has nothing to write. What it has to see to is the order: a request
/// that got no answer may still be carried out, after a later one for the same key.</para>
/// <para>
/// <b>Nothing says when such a request is over.</b> The writer has given it up and closed its connection by then, so that nothing more of it arrives, but no
/// service says for how long it still works on a request that had arrived. So it counts as in flight for <see cref="S3Lease.SettlingTime"/>, and whatever has to
/// come after it waits for that: a flush, a commit, a deletion, and the next writer, in this process and in any other, to whom the lease is not given up (see
/// <see cref="S3Lease"/>). Where every request was answered nothing waits.</para>
/// <para>
/// <b>A deletion has no condition,</b> and one that is sent by a writer that has lost its lease without knowing it could remove what the next one has put. So the
/// lease is confirmed right before each request that deletes something, which costs a write of the lease unless the last one is less than two seconds old.</para>
/// </remarks>
internal sealed class S3BackupChainWriter : BackupChainWriter
{
    private const string OnlyLeaseIsLeft = "The chain itself had been deleted before, and only the object of its lease is left.";

    private readonly S3BackupStore _store;
    private readonly S3ChainObjects _objects;
    private readonly S3Lease _lease;
    private readonly User _user;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _closed = new();
    private readonly CancellationTokenSource _ended;
    private readonly Lock _sync = new();

    // Under the lock. A put counts as not flushed from its end until a flush that began later has ended.
    private int _runningWrites;
    private int _runningPuts;
    private long _putCount;
    private long _flushedPutCount;
    private long? _lastUnansweredAt;

    // The next writer ends it (see S3Lease), if it finds that this one has not given the lease up.
    private bool _hasOpenUpload;

    private volatile bool _isClosed;
    private volatile bool _isContentRemoved;
    private volatile bool _isChainRemoved;

    /// <summary>
    /// Initializes a new instance of the <see cref="S3BackupChainWriter"/> class, and begins to renew the lease.
    /// </summary>
    /// <param name="store">The bucket.</param>
    /// <param name="prefix">The key of the chain in the bucket, with a <c>/</c> at its end.</param>
    /// <param name="lease">The lease, which the writer owns from now on.</param>
    public S3BackupChainWriter(S3BackupStore store, string prefix, S3Lease lease)
    {
        _store = store;
        _lease = lease;
        _user = new User(this);
        _objects = new S3ChainObjects(store, prefix, _user);
        _timeProvider = store.Settings.TimeProvider;
        _ended = CancellationTokenSource.CreateLinkedTokenSource(lease.Lost, _closed.Token);
        lease.StartRenewing();
    }

    /// <inheritdoc/>
    public override CancellationToken LeaseLost => _lease.Lost;

    /// <summary>
    /// Gets a value indicating whether no renewal of the lease is under way, for the tests (see <see cref="S3Lease.IsRenewalAtRest"/>).
    /// </summary>
    internal bool IsLeaseRenewalAtRest => _lease.IsRenewalAtRest;

    /// <inheritdoc/>
    public override async ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
    {
        return await RunAsync(ct => _objects.TryGetInfoAsync(key, ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        var objects = _objects.ListAsync(prefix, source.Token).GetAsyncEnumerator(source.Token);
        await using var objectsDisposal = objects.ConfigureAwait(false);

        while (await RunAsync(_ => objects.MoveNextAsync().AsTask(), cancellationToken).ConfigureAwait(false))
            yield return objects.Current;
    }

    /// <inheritdoc/>
    public override async ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
    {
        return await RunAsync(ct => _objects.OpenReadAsync(key, offset, ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken)
    {
        if (!BackupChainLayout.IsKey(key) || BackupChainLayout.IsCommitKey(key))
            throw new ArgumentException($"'{key}' is not the key of an object that is put without a commit.", nameof(key));

        var write = new S3Write(_user, _objects.GetObjectKey(key));

        await RunWriteAsync(async ct =>
        {
            ThrowIfChainRemoved();

            lock (_sync)
                _runningPuts++;

            bool isPut = false;

            try
            {
                await _store.PutAsync(write, content, ct).ConfigureAwait(false);
                isPut = true;
            }
            finally
            {
                lock (_sync)
                {
                    _runningPuts--;

                    if (isPut || write.HasUnansweredRequest)
                        _putCount++;
                }
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        await RunAsync(async ct =>
        {
            ThrowIfChainRemoved();
            await FlushCoreAsync(ct).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask<string> CommitAsync(
        string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
    {
        if (!BackupChainLayout.IsCommitKey(key))
            throw new ArgumentException($"'{key}' is not the key of an object that a commit puts.", nameof(key));

        return await RunWriteAsync(async ct =>
        {
            ThrowIfChainRemoved();
            await FlushCoreAsync(ct).ConfigureAwait(false);

            var write = new S3Write(_user, _objects.GetObjectKey(key)) { Condition = condition, IsPaced = true };
            return await _store.PutAsync(write, content, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        foreach (string key in keys)
        {
            if (!BackupChainLayout.IsKey(key) || key is BackupChainLayout.ChainInfoFileKey)
                throw new ArgumentException($"'{key}' is not the key of an object that can be deleted by itself.", nameof(keys));
        }

        return await RunWriteAsync(async ct =>
        {
            ThrowIfChainRemoved();
            ThrowIfPutIsNotFlushed();
            await WaitUntilSettledAsync(ct).ConfigureAwait(false);

            int prefixLength = _objects.GetObjectKey(string.Empty).Length;
            var failures = await _store.DeleteAsync(_user, [.. keys.Select(_objects.GetObjectKey)], ct).ConfigureAwait(false);

            return (IReadOnlyList<BackupDeleteFailure>)[.. failures.Select(f => f with { Key = f.Key[prefixLength..] })];
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// If it fails, the kind is that of the request that failed, and the message says what of the chain is gone by then.
    /// </remarks>
    public override async ValueTask DeleteChainAsync(CancellationToken cancellationToken)
    {
        string? progress = _isContentRemoved ? OnlyLeaseIsLeft : null;

        try
        {
            await RunWriteAsync(async ct =>
            {
                ThrowIfPutIsNotFlushed();

                // Made again after its answer was lost. The chain may be another writer's by now.
                if (_isChainRemoved)
                    return true;

                // The same goes for what comes before the last step, once that was reached.
                if (!_isContentRemoved)
                {
                    await WaitUntilSettledAsync(ct).ConfigureAwait(false);
                    await _objects.DeleteContentAsync(count => progress = $"{count} object(s) of the chain had been deleted before.", ct).ConfigureAwait(false);
                    await WaitUntilSettledAsync(ct).ConfigureAwait(false);

                    string infoObjectKey = _objects.GetObjectKey(BackupChainLayout.ChainInfoFileKey);

                    foreach (var failure in await _store.DeleteAsync(_user, [infoObjectKey], ct).ConfigureAwait(false))
                        throw failure.Exception;

                    _isContentRemoved = true;
                    progress = OnlyLeaseIsLeft;
                }

                await WaitUntilSettledAsync(ct).ConfigureAwait(false);
                await _lease.RemoveAsync(_user, ct).ConfigureAwait(false);
                _isChainRemoved = true;

                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (_isContentRemoved && ex.Kind is BackupTargetErrorKind.LeaseLost)
        {
            // Nothing of the chain is left, and whatever is there of a lease is another writer's or runs out.
            _isChainRemoved = true;
        }
        catch (BackupTargetException ex) when (progress is not null)
        {
            throw new BackupTargetException(ex.Kind, $"{ex.Message} {progress}", ex) { RetryAfter = ex.RetryAfter };
        }
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        bool canRequestsBeInFlight;

        lock (_sync)
        {
            if (_isClosed)
                return;

            _isClosed = true;
            canRequestsBeInFlight = _runningWrites > 0 || _hasOpenUpload || GetTimeUntilSettled() > TimeSpan.Zero;
        }

        await _closed.CancelAsync().ConfigureAwait(false);

        await _lease.GiveUpAsync(canRequestsBeInFlight).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the writer as the end of its process does, for the tests: nothing more is sent and the lease is not given up.
    /// </summary>
    internal async ValueTask InterruptAsync()
    {
        lock (_sync)
            _isClosed = true;

        await _closed.CancelAsync().ConfigureAwait(false);
        await _lease.AbandonAsync().ConfigureAwait(false);
    }

    // Runs a call until the caller cancels it, the lease is lost or the writer is disposed.
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _user.ThrowIfNotUsable();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);

        try
        {
            return await call(source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Not cancelled by the caller, unless this throws nothing.
            cancellationToken.ThrowIfCancellationRequested();
            _user.ThrowIfNotUsable();
            throw;
        }
    }

    private async Task<T> RunWriteAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        lock (_sync)
            _runningWrites++;

        try
        {
            return await RunAsync(call, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
                _runningWrites--;
        }
    }

    private async Task FlushCoreAsync(CancellationToken cancellationToken)
    {
        long putCount;

        lock (_sync)
            putCount = _putCount;

        await WaitUntilSettledAsync(cancellationToken).ConfigureAwait(false);
        _user.ThrowIfNotUsable();

        lock (_sync)
            _flushedPutCount = Math.Max(_flushedPutCount, putCount);
    }

    // Returns once no request of this writer that was not answered can be in flight any more.
    private async Task WaitUntilSettledAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan remaining;

            lock (_sync)
                remaining = GetTimeUntilSettled();

            if (remaining <= TimeSpan.Zero)
                return;

            await Task.Delay(remaining, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    // Under the lock.
    private TimeSpan GetTimeUntilSettled()
    {
        return _lastUnansweredAt is { } lastUnansweredAt ? S3Lease.SettlingTime - _timeProvider.GetElapsedTime(lastUnansweredAt) : TimeSpan.Zero;
    }

    private void ThrowIfPutIsNotFlushed()
    {
        lock (_sync)
        {
            if (_runningPuts > 0 || _putCount > _flushedPutCount)
                throw new InvalidOperationException("A put was not flushed, and a deletion could reach the target before it.");
        }
    }

    private void ThrowIfChainRemoved()
    {
        if (_isChainRemoved || _lease.IsRemoved)
            throw new InvalidOperationException("The chain was removed through this writer, which can only be disposed.");
    }

    private sealed class User(S3BackupChainWriter writer) : S3ChainUser
    {
        public override void ThrowIfNotUsable()
        {
            ObjectDisposedException.ThrowIf(writer._isClosed, typeof(BackupChainWriter));

            // Its lease is gone with the chain, and was not lost.
            if (!writer._isChainRemoved)
                writer._lease.ThrowIfLost();
        }

        public override Task ConfirmAsync(CancellationToken cancellationToken) => writer._lease.ConfirmAsync(cancellationToken);

        public override void NoteUnansweredWrite()
        {
            lock (writer._sync)
                writer._lastUnansweredAt = writer._timeProvider.GetTimestamp();
        }

        public override void NoteOpenUpload()
        {
            lock (writer._sync)
                writer._hasOpenUpload = true;
        }
    }
}
