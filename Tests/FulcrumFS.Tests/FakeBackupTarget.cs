using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// A backup target in memory, for the tests of whatever works on a chain. It keeps the contract (see BackupChainReader and BackupChainWriter) and uses what the
// contract leaves open: a put or a deletion that was not flushed becomes visible when it likes, two of them for one key come in either order, what was not
// flushed when its writer ends stays or goes, chains are listed in any order, streams give what they have in pieces, and a tag is only given where one is
// promised. So a caller that relies on more than the contract fails its tests with some seed.
//
// All of it is decided by a random source with the seed, in the order of the calls: a test whose calls come one after another runs the same way each time. With
// calls that run side by side their order decides as well.
//
// What a test can do beside the contract:
//
// - Fail has a call fail, with any kind of error that it can have, with the outcome that is not known after an Unreachable, or in the middle of it.
// - Calling is called before each call, and can block, crash the writer or change something.
// - CrashWriter ends the writer of a chain as the end of its process does, and TakeLeaseAway ends its lease.
// - GetObjects, SetObject, RemoveObject and RemoveChain look at the storage and change it behind the back of everybody, as another writer or an operator does.
internal sealed class FakeBackupTarget(int seed, TimeProvider? timeProvider = null) : BackupTarget
{
    private readonly Lock _sync = new();
    private readonly Random _random = new(seed);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<BackupChainAddress, Chain> _chains = [];
    private readonly List<FakeBackupFailure> _failures = [];

    // For the message of a test that fails.
    public int Seed { get; } = seed;

    // When what was put or deleted becomes visible.
    public FakeBackupVisibility Visibility { get; init; }

    // How long the lease of a writer that ended without giving it up is still held. Zero is a lock that ends with its holder, as that of a lock file.
    public TimeSpan LeasePeriod { get; init; }

    // The number of objects that a listing looks up at once. What changes between two pages may be in the listing or not.
    public int PageLength { get; init; } = 10;

    // Whether the target gives the checksum of its objects.
    public bool KeepsChecksums { get; init; }

    // Whether each put opens its content twice, as a target does that repeats a put whose first attempt broke off.
    public bool RepeatsPuts { get; init; }

    public bool IsTrimmingItself { get; init; }

    // Called before each call but the giving up of a lease, and before the call changes anything. What it throws comes out of the call.
    public Func<FakeBackupCall, Task>? Calling { get; set; }

    internal override bool TrimsItself => IsTrimmingItself;

    // Has the next calls that match fail.
    public void Fail(FakeBackupFailure failure)
    {
        failure.Validate();

        lock (_sync)
            _failures.Add(failure);
    }

    // Ends the writer that holds the chain as the end of its process does. What it had flushed stays, what can be seen of its puts stays too, and each of its
    // other puts and deletions has reached the target or not. Its lease is held for the lease period. Every later call through it, a dispose apart, throws a
    // FakeBackupCrashException, which nothing but a test expects.
    public void CrashWriter(BackupChainAddress address)
    {
        lock (_sync)
            GetHolder(address).End(FakeWriterState.Crashed);
    }

    // Ends the lease of the writer that holds the chain, as when it was not renewed in time and another took it over. The chain is free then.
    public void TakeLeaseAway(BackupChainAddress address)
    {
        FakeWriter holder;

        lock (_sync)
        {
            holder = GetHolder(address);
            holder.End(FakeWriterState.LeaseLost);
        }

        // Not under the lock: it runs whatever was registered for it.
        holder.SignalLeaseLost();
    }

    // What can be seen of a chain, by key. Empty for one that is not there.
    public IReadOnlyDictionary<string, byte[]> GetObjects(BackupChainAddress address)
    {
        lock (_sync)
        {
            return _chains.TryGetValue(address, out var chain)
                ? chain.Objects.ToDictionary(o => o.Key, o => o.Value.Content, StringComparer.Ordinal)
                : [];
        }
    }

    public void SetObject(BackupChainAddress address, string key, byte[] content)
    {
        lock (_sync)
            GetOrAddChain(address).Objects[key] = CreateObject(key, content);
    }

    public void RemoveObject(BackupChainAddress address, string key)
    {
        lock (_sync)
            _chains[address].Objects.Remove(key).ShouldBeTrue(key);
    }

    // Removes a chain with everything in it. A writer that holds it goes on with a chain that is empty.
    public void RemoveChain(BackupChainAddress address)
    {
        lock (_sync)
        {
            _chains[address].Objects.Clear();
            _chains[address].Changes.Clear();
        }
    }

    internal override async IAsyncEnumerable<BackupChainAddress> ListChainsAsync(
        Guid? repositoryId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var failure = await BeginAsync(new(FakeBackupOperation.ListChains, default, null), null, cancellationToken);
        BackupChainAddress[] chains;

        lock (_sync)
        {
            chains = [.. _chains.Where(c => c.Value.IsThere && (repositoryId ?? c.Key.RepositoryId) == c.Key.RepositoryId).Select(c => c.Key)];
            _random.Shuffle(chains);
        }

        for (int i = 0; i < chains.Length; i++)
        {
            if (failure?.After == i)
                failure.Throw();

            cancellationToken.ThrowIfCancellationRequested();
            yield return chains[i];
        }

        failure?.Throw();
    }

    internal override async ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        (await BeginAsync(new(FakeBackupOperation.OpenReader, chain, null), null, cancellationToken))?.Throw();
        return new FakeReader(this, chain);
    }

    internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        var failure = await BeginAsync(new(FakeBackupOperation.OpenWriter, chain, null), null, cancellationToken);

        if (failure is { IsCarriedOut: false })
            failure.Throw();

        lock (_sync)
        {
            if (_chains.TryGetValue(chain, out var existing) && GetTimeUntilLeaseIsFree(existing) is { } retryAfter)
            {
                throw new BackupTargetException(BackupTargetErrorKind.LeaseHeld, $"Another writer holds the chain '{chain}'.")
                {
                    RetryAfter = retryAfter > TimeSpan.Zero ? retryAfter : null,
                };
            }

            if (mode is BackupChainOpenMode.Existing && existing is not { IsThere: true })
                throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"There is no chain '{chain}'.");

            var writer = new FakeWriter(this, chain, GetOrAddChain(chain));

            // The answer is lost, and nobody has the writer that holds the lease.
            if (failure is not null)
            {
                writer.End(FakeWriterState.Crashed);
                failure.Throw();
            }

            return writer;
        }
    }

    // --- What a reader and a writer share ---

    // What every call begins with. The user of a chain says whether it can still be used. Returns the failure that the call has to have, if there is one.
    private async ValueTask<FakeBackupFailure?> BeginAsync(FakeBackupCall call, FakeUser? user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        user?.ThrowIfNotUsable();

        if (Calling is { } calling)
            await calling(call);

        cancellationToken.ThrowIfCancellationRequested();

        FakeWriter? writer = null;
        FakeBackupFailure? failure;

        lock (_sync)
        {
            user?.ThrowIfNotUsable();
            ShowSomeChanges();
            failure = TakeFailure(call.Operation, call.Key);

            if (failure?.Kind is BackupTargetErrorKind.LeaseLost)
            {
                writer = GetHolder(call.Chain);
                writer.End(FakeWriterState.LeaseLost);
            }
        }

        if (writer is not null)
        {
            writer.SignalLeaseLost();
            failure!.Throw();
        }

        return failure;
    }

    private async ValueTask<BackupObjectInfo?> TryGetInfoAsync(FakeUser user, string key, CancellationToken cancellationToken)
    {
        (await BeginAsync(new(FakeBackupOperation.GetInfo, user.Address, key), user, cancellationToken))?.Throw();

        lock (_sync)
            return _chains.TryGetValue(user.Address, out var chain) && chain.Objects.TryGetValue(key, out var stored) ? GetInfo(key, stored) : null;
    }

    private async IAsyncEnumerable<BackupObjectInfo> ListAsync(
        FakeUser user, string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var failure = await BeginAsync(new(FakeBackupOperation.List, user.Address, prefix), user, cancellationToken);
        string? last = null;
        int count = 0;

        while (true)
        {
            BackupObjectInfo[] page;

            lock (_sync)
            {
                ShowSomeChanges();

                // A listing gives no tag, which a target is free to leave out.
                page = _chains.TryGetValue(user.Address, out var chain)
                    ? [.. chain.Objects
                        .Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal) && BackupKeyOrder.Compare(o.Key, last) > 0)
                        .Take(PageLength)
                        .Select(o => GetInfo(o.Key, o.Value) with { Tag = null }),]
                    : [];
            }

            foreach (var info in page)
            {
                if (failure?.After == count)
                    failure.Throw();

                cancellationToken.ThrowIfCancellationRequested();
                user.ThrowIfNotUsable();
                count++;

                yield return info;
            }

            if (page.Length < PageLength)
                break;

            last = page[^1].Key;
        }

        failure?.Throw();
    }

    private async ValueTask<BackupObjectStream> OpenReadAsync(FakeUser user, string key, long offset, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        (await BeginAsync(new(FakeBackupOperation.OpenRead, user.Address, key), user, cancellationToken))?.Throw();

        lock (_sync)
        {
            if (!_chains.TryGetValue(user.Address, out var chain) || !chain.Objects.TryGetValue(key, out var stored))
                throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"There is no object '{key}'.");

            if (offset > stored.Content.Length)
                throw new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The object '{key}' is shorter than the offset {offset}.");

            // The content of an object is never changed, so the stream goes on with what it was opened on.
            var content = new FakeReadStream(stored.Content.AsMemory((int)offset), _random.Next(), TakeFailure(FakeBackupOperation.Read, key));
            return new BackupObjectStream(GetInfo(key, stored), content);
        }
    }

    // Reads the content of a put and checks it, as a target does before it shows anything of it.
    private async ValueTask<byte[]> ReadContentAsync(string key, BackupContent content, CancellationToken cancellationToken)
    {
        if (RepeatsPuts)
        {
            await using var firstAttempt = await content.Open(cancellationToken);
            await firstAttempt.ReadAtLeastAsync(new byte[(content.Length / 2) + 1], 1, throwOnEndOfStream: false, cancellationToken);
        }

        await using var stream = await content.Open(cancellationToken);
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = copy.ToArray();

        if (bytes.Length != content.Length)
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.Mismatch, $"The content of '{key}' has {bytes.Length} bytes and was said to have {content.Length}.");
        }

        if (content.Crc32C is { } expected && Crc32C.Compute(bytes) != expected)
            throw new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The content of '{key}' does not have the checksum that was given.");

        return bytes;
    }

    // --- The storage, under the lock ---

    // The tag is made from the content, so that writing the same content again leaves it as it was, as the ETag of a service does.
    private static StoredObject CreateObject(string key, byte[] content)
    {
        string? tag = BackupChainLayout.IsCommitKey(key) ? Convert.ToHexStringLower(SHA256.HashData(content).AsSpan(0, 16)) : null;
        return new(content, tag);
    }

    private BackupObjectInfo GetInfo(string key, StoredObject stored)
    {
        return new(key, stored.Content.Length, stored.Tag, KeepsChecksums ? Crc32C.Compute(stored.Content) : null);
    }

    private Chain GetOrAddChain(BackupChainAddress address)
    {
        if (!_chains.TryGetValue(address, out var chain))
            _chains.Add(address, chain = new Chain());

        return chain;
    }

    private FakeWriter GetHolder(BackupChainAddress address)
    {
        return _chains.GetValueOrDefault(address)?.Holder ?? throw new InvalidOperationException($"No writer holds the chain '{address}'.");
    }

    // Null if the lease can be had. Zero if it cannot and nobody can say for how long.
    private TimeSpan? GetTimeUntilLeaseIsFree(Chain chain)
    {
        if (chain.Holder is not null)
            return LeasePeriod;

        if (chain.AbandonedAt is not { } abandonedAt)
            return null;

        var remaining = LeasePeriod - _timeProvider.GetElapsedTime(abandonedAt);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private FakeBackupFailure? TakeFailure(FakeBackupOperation operation, string? key)
    {
        var failure = _failures.Find(f => f.Operation == operation && (f.Key is null || f.Key == key));

        if (failure is null)
            return null;

        if (failure.Skip > 0)
        {
            failure.Skip--;
            return null;
        }

        if (--failure.Times is 0)
            _failures.Remove(failure);

        return failure;
    }

    private void AddChange(Chain chain, string key, StoredObject? stored)
    {
        var change = new Change(key, stored);
        chain.Changes.Add(change);

        if (Visibility is FakeBackupVisibility.AtOnce || (Visibility is FakeBackupVisibility.Random && _random.Next(3) is 0))
            Show(chain, change);
    }

    // Any call can find that a put or a deletion of before has become visible.
    private void ShowSomeChanges()
    {
        if (Visibility is not FakeBackupVisibility.Random)
            return;

        foreach (var chain in _chains.Values)
        {
            foreach (var change in chain.Changes.ToArray())
            {
                if (!change.IsVisible && _random.Next(8) is 0)
                    Show(chain, change);
            }
        }
    }

    private static void Show(Chain chain, Change change)
    {
        change.IsVisible = true;

        if (change.Stored is { } stored)
        {
            // What can be seen of a put is durable, so it is no change any more.
            chain.Objects[change.Key] = stored;
            chain.Changes.Remove(change);
        }
        else if (chain.Objects.Remove(change.Key, out var deleted))
        {
            change.Deleted = deleted;
        }
    }

    private void Flush(Chain chain)
    {
        // Two for the same key can reach the target in either order.
        var changes = chain.Changes.Where(c => !c.IsVisible).ToArray();
        _random.Shuffle(changes);

        foreach (var change in changes)
            Show(chain, change);

        chain.Changes.Clear();
    }

    // What becomes of the changes that nobody flushed, once nobody can flush them any more.
    private void SettleChanges(Chain chain)
    {
        var changes = chain.Changes.ToArray();
        _random.Shuffle(changes);

        foreach (var change in changes)
        {
            if (_random.Next(2) is 0)
                continue;

            if (!change.IsVisible)
                Show(chain, change);
            else if (change.Deleted is { } deleted)
                chain.Objects.TryAdd(change.Key, deleted);
        }

        chain.Changes.Clear();
    }

    private enum FakeWriterState
    {
        Open,
        Closed,
        LeaseLost,
        Crashed,
    }

    // The tag is null for an object that no commit puts.
    private sealed record StoredObject(byte[] Content, string? Tag);

    // A put, or a deletion if nothing is stored, that was not flushed. A deletion that can be seen keeps what it deleted, which a crash can bring back.
    private sealed class Change(string key, StoredObject? stored)
    {
        public string Key => key;

        public StoredObject? Stored => stored;

        public bool IsVisible { get; set; }

        public StoredObject? Deleted { get; set; }
    }

    private sealed class Chain
    {
        // What can be seen.
        public SortedDictionary<string, StoredObject> Objects { get; } = new(BackupKeyOrder.Comparer);

        // What the holder has put and deleted and not flushed, in the order of its calls.
        public List<Change> Changes { get; } = [];

        public FakeWriter? Holder { get; set; }

        // When a writer ended that did not give its lease up, as a timestamp of the time provider.
        public long? AbandonedAt { get; set; }

        public bool IsThere => Objects.ContainsKey(BackupChainLayout.ChainInfoFileKey);
    }

    private abstract class FakeUser(BackupChainAddress address)
    {
        public BackupChainAddress Address => address;

        public abstract void ThrowIfNotUsable();
    }

    private sealed class FakeReader(FakeBackupTarget target, BackupChainAddress address) : BackupChainReader
    {
        private readonly User _user = new(address);

        public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
        {
            return target.TryGetInfoAsync(_user, key, cancellationToken);
        }

        public override IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, CancellationToken cancellationToken)
        {
            return target.ListAsync(_user, prefix, cancellationToken);
        }

        public override ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
        {
            return target.OpenReadAsync(_user, key, offset, cancellationToken);
        }

        public override ValueTask DisposeAsync()
        {
            _user.IsClosed = true;
            return default;
        }

        private sealed class User(BackupChainAddress address) : FakeUser(address)
        {
            public volatile bool IsClosed;

            public override void ThrowIfNotUsable() => ObjectDisposedException.ThrowIf(IsClosed, typeof(BackupChainReader));
        }
    }

    private sealed class FakeWriter : BackupChainWriter
    {
        private readonly FakeBackupTarget _target;
        private readonly Chain _chain;
        private readonly User _user;
        private readonly CancellationTokenSource _leaseLost = new();

        // Read and written under the lock of the target.
        private int _runningPuts;
        private bool _hasUnflushedPuts;

        private volatile FakeWriterState _state;
        private volatile bool _isChainRemoved;

        // Under the lock of the target.
        public FakeWriter(FakeBackupTarget target, BackupChainAddress address, Chain chain)
        {
            _target = target;
            _chain = chain;
            _user = new User(address, this);
            chain.Holder = this;
            chain.AbandonedAt = null;
        }

        public override CancellationToken LeaseLost => _leaseLost.Token;

        // Under the lock of the target.
        public void End(FakeWriterState state)
        {
            _state = state;
            _target.SettleChanges(_chain);
            _chain.Holder = null;
            _chain.AbandonedAt = state is FakeWriterState.Crashed ? _target._timeProvider.GetTimestamp() : null;
        }

        public void SignalLeaseLost() => _leaseLost.Cancel();

        public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
        {
            return _target.TryGetInfoAsync(_user, key, cancellationToken);
        }

        public override IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, CancellationToken cancellationToken)
        {
            return _target.ListAsync(_user, prefix, cancellationToken);
        }

        public override ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
        {
            return _target.OpenReadAsync(_user, key, offset, cancellationToken);
        }

        public override async ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken)
        {
            if (!BackupChainLayout.IsKey(key) || BackupChainLayout.IsCommitKey(key))
                throw new ArgumentException($"'{key}' is not the key of an object that is put without a commit.", nameof(key));

            var failure = await BeginAsync(FakeBackupOperation.Put, key, cancellationToken);

            lock (_target._sync)
            {
                ThrowIfChainRemoved();

                // Whoever does not know what became of a put has to flush before it deletes anything.
                if (failure?.Kind is BackupTargetErrorKind.Unreachable)
                    _hasUnflushedPuts = true;

                if (failure is { IsCarriedOut: false })
                    failure.Throw();

                _runningPuts++;
            }

            try
            {
                byte[] bytes = await _target.ReadContentAsync(key, content, cancellationToken);

                lock (_target._sync)
                {
                    _user.ThrowIfNotUsable();
                    _target.AddChange(_chain, key, CreateObject(key, bytes));
                    _hasUnflushedPuts = true;
                }
            }
            finally
            {
                lock (_target._sync)
                    _runningPuts--;
            }

            failure?.Throw();
        }

        public override async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            var failure = await BeginAsync(FakeBackupOperation.Flush, null, cancellationToken);

            lock (_target._sync)
            {
                ThrowIfChainRemoved();

                if (failure is null or { IsCarriedOut: true })
                    _target.Flush(_chain);

                failure?.Throw();
                _hasUnflushedPuts = false;
            }
        }

        public override async ValueTask<string> CommitAsync(
            string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
        {
            if (!BackupChainLayout.IsCommitKey(key))
                throw new ArgumentException($"'{key}' is not the key of an object that a commit puts.", nameof(key));

            var failure = await BeginAsync(FakeBackupOperation.Commit, key, cancellationToken);

            if (failure is { IsCarriedOut: false })
                failure.Throw();

            byte[] bytes = await _target.ReadContentAsync(key, content, cancellationToken);

            lock (_target._sync)
            {
                _user.ThrowIfNotUsable();
                ThrowIfChainRemoved();
                _target.Flush(_chain);

                var existing = _chain.Objects.GetValueOrDefault(key);

                bool holds = condition.Kind switch
                {
                    BackupConditionKind.None => true,
                    BackupConditionKind.MustNotExist => existing is null,
                    _ => existing is not null && existing.Tag == condition.Tag,
                };

                var stored = CreateObject(key, bytes);

                if (holds)
                    _chain.Objects[key] = stored;

                // The answer is lost whatever it was.
                failure?.Throw();
                _hasUnflushedPuts = false;

                return holds
                    ? stored.Tag!
                    : throw new BackupTargetException(BackupTargetErrorKind.Conflict, $"The condition of the commit of '{key}' did not hold.");
            }
        }

        public override async ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            foreach (string key in keys)
            {
                if (!BackupChainLayout.IsKey(key) || key is BackupChainLayout.ChainInfoFileKey)
                    throw new ArgumentException($"'{key}' is not the key of an object that can be deleted by itself.", nameof(keys));
            }

            var failure = await BeginAsync(FakeBackupOperation.Delete, null, cancellationToken);

            lock (_target._sync)
            {
                ThrowIfChainRemoved();
                ThrowIfPutIsNotFlushed();

                var failures = new List<BackupDeleteFailure>();
                int count = failure is null or { IsCarriedOut: true } ? keys.Count : Math.Min(failure.After, keys.Count);

                foreach (string key in keys.Take(count))
                {
                    if (_target.TakeFailure(FakeBackupOperation.DeleteKey, key) is { } keyFailure)
                        failures.Add(new(key, keyFailure.CreateException()));
                    else
                        _target.AddChange(_chain, key, null);
                }

                failure?.Throw();
                return failures;
            }
        }

        public override async ValueTask DeleteChainAsync(CancellationToken cancellationToken)
        {
            var failure = await BeginAsync(FakeBackupOperation.DeleteChain, null, cancellationToken);

            lock (_target._sync)
            {
                ThrowIfPutIsNotFlushed();

                string[] keys = [.. _chain.Objects.Keys.Where(k => k is not BackupChainLayout.ChainInfoFileKey)];
                _target._random.Shuffle(keys);

                // The steps that a failure can come after: each key, the flush, and chain.info.
                int steps = failure is null or { IsCarriedOut: true } ? int.MaxValue : failure.After;

                foreach (string key in keys.Take(steps))
                    _target.AddChange(_chain, key, null);

                if (steps > keys.Length)
                    _target.Flush(_chain);

                if (steps > keys.Length + 1)
                    _chain.Objects.Remove(BackupChainLayout.ChainInfoFileKey);

                failure?.Throw();
                _isChainRemoved = true;
            }
        }

        public override ValueTask DisposeAsync()
        {
            lock (_target._sync)
            {
                if (_state is FakeWriterState.Open)
                {
                    // Giving the lease up can fail like any call, and then it ends as that of a writer that crashed. Nobody is told.
                    bool isGivenUp = _target.TakeFailure(FakeBackupOperation.GiveUp, null) is null;
                    End(isGivenUp ? FakeWriterState.Closed : FakeWriterState.Crashed);
                }

                _state = FakeWriterState.Closed;
            }

            return default;
        }

        private async ValueTask<FakeBackupFailure?> BeginAsync(FakeBackupOperation operation, string? key, CancellationToken cancellationToken)
        {
            return await _target.BeginAsync(new(operation, _user.Address, key), _user, cancellationToken);
        }

        private void ThrowIfPutIsNotFlushed()
        {
            if (_runningPuts > 0 || _hasUnflushedPuts)
                throw new InvalidOperationException("A put was not flushed, and a deletion could reach the target before it.");
        }

        private void ThrowIfChainRemoved()
        {
            if (_isChainRemoved)
                throw new InvalidOperationException("The chain was removed through this writer, which can only be disposed.");
        }

        private sealed class User(BackupChainAddress address, FakeWriter writer) : FakeUser(address)
        {
            public override void ThrowIfNotUsable()
            {
                switch (writer._state)
                {
                    case FakeWriterState.Closed:
                        throw new ObjectDisposedException(nameof(BackupChainWriter));
                    case FakeWriterState.LeaseLost:
                        throw new BackupTargetException(BackupTargetErrorKind.LeaseLost, $"The lease of the chain '{Address}' is lost.");
                    case FakeWriterState.Crashed:
                        throw new FakeBackupCrashException();
                }
            }
        }
    }

    // Gives the content in pieces of random lengths, as a network does, and fails after a number of bytes if it has to.
    private sealed class FakeReadStream(ReadOnlyMemory<byte> content, int seed, FakeBackupFailure? failure) : Stream
    {
        private readonly Random _random = new(seed);
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            int end = failure is null ? content.Length : Math.Min(failure.After, content.Length);

            if (_position == end)
                failure?.Throw();

            int length = Math.Min(buffer.Length, end - _position);

            if (length > 1)
                length = _random.Next(1, length + 1);

            content.Span.Slice(_position, length).CopyTo(buffer);
            _position += length;

            return length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

// When a put or a deletion that was not flushed becomes visible at a FakeBackupTarget.
internal enum FakeBackupVisibility
{
    // At any moment, which the random source decides.
    Random,

    // When the call returns.
    AtOnce,

    // At the next flush.
    AtFlush,
}

// What a call of a FakeBackupTarget does.
internal enum FakeBackupOperation
{
    ListChains,
    OpenReader,
    OpenWriter,
    GetInfo,
    List,
    OpenRead,

    // A reading of a stream that was opened. It fails, but is no call of its own.
    Read,

    Put,
    Flush,
    Commit,
    Delete,

    // One key of a deletion, which fails by itself and is in its result. It is no call of its own either.
    DeleteKey,

    DeleteChain,

    // The dispose of a writer. If it fails nobody is told, and the lease is held for its period.
    GiveUp,
}

// A call of a FakeBackupTarget that is about to be made. The chain is the default value for a listing of the chains. The key is the prefix for a listing, and
// null for a call that is about no key or several.
internal readonly record struct FakeBackupCall(FakeBackupOperation Operation, BackupChainAddress Chain, string? Key);

// Has a call of a FakeBackupTarget fail. A lease that is lost this way is lost for good, and LeaseLost is signalled.
internal sealed class FakeBackupFailure(FakeBackupOperation operation, BackupTargetErrorKind kind)
{
    public FakeBackupOperation Operation => operation;

    public BackupTargetErrorKind Kind => kind;

    // The key, or the prefix of a listing, that the call has to be for. Null is any.
    public string? Key { get; init; }

    // The number of calls that match and go through before the first one that fails.
    public int Skip { get; set; }

    // The number of calls that fail.
    public int Times { get; set; } = 1;

    // Whether the call is carried out before its answer is lost. Only for Unreachable: after any other error it is known that nothing was done.
    public bool IsCarriedOut { get; init; }

    // How much the call does before it fails: objects or chains of a listing, bytes of a stream, keys of a deletion, or steps of the removal of a chain, which
    // are its keys, a flush and chain.info.
    public int After { get; init; }

    public BackupTargetException CreateException() => new(kind, $"The test has the call fail ({operation}, {kind}).");

    public void Validate()
    {
        bool isPossible = kind switch
        {
            BackupTargetErrorKind.Conflict => operation is FakeBackupOperation.Commit,
            BackupTargetErrorKind.LeaseHeld => operation is FakeBackupOperation.OpenWriter,
            BackupTargetErrorKind.LeaseLost => operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit or
                FakeBackupOperation.Delete or FakeBackupOperation.DeleteChain,
            BackupTargetErrorKind.Mismatch => operation is FakeBackupOperation.Put or FakeBackupOperation.Commit or FakeBackupOperation.OpenRead,
            _ => true,
        };

        if (!isPossible)
            throw new ArgumentException($"No target answers {operation} with {kind}.");

        if (IsCarriedOut && kind is not BackupTargetErrorKind.Unreachable)
            throw new ArgumentException($"A call that ends with {kind} was not carried out.");
    }

    [DoesNotReturn]
    public void Throw() => throw CreateException();
}

// What every call through a writer throws once the test has crashed it. It stands for the end of the process, so nothing is to catch it but the test.
internal sealed class FakeBackupCrashException() : Exception("The test has ended the process of the writer.");
