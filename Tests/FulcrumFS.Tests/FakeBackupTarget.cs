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
// Some options make it a target of another kind, each of which leaves its callers less than the one before: IsWriteOnce (the remote backup service),
// LeasePeriod with WatchesLease (an S3-style service), and YieldsCalls, with which calls that run side by side really do.
//
// What a test can do beside the contract:
//
// - Fail has a call fail, with any kind of error that it can have, or loses its answer: before it was carried out, after it was, or while it is still on its
//   way (see FakeBackupFailure). It can also have a call come to no end until it is cancelled, once it was carried out.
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
    private readonly List<FakeBackupCall> _refusedCalls = [];

    // For the message of a test that fails.
    public int Seed { get; } = seed;

    // When what was put or deleted becomes visible.
    public FakeBackupVisibility Visibility { get; init; }

    // How long the lease of a writer that ended without giving it up is still held. Zero is a lock that ends with its holder, as that of a lock file.
    public TimeSpan LeasePeriod { get; init; }

    // Whether nobody can say when a writer has ended that did not give its lease up, so that the period begins only once another one has asked for the lease and
    // was refused. So it is with a lease that is an object of an S3-style service.
    public bool WatchesLease { get; init; }

    // Whether a caller is held to what the remote backup service allows a client (the plan's 10.10). What breaks a rule is Refused and is noted in RefusedCalls:
    //
    // - In a group a client puts main files, data files, aliases and delete markers, and deletes all of these but main files. Any other name is refused.
    // - A main file that is there is never replaced. One of the same length, and of the same checksum where both are known, is put with success and writes
    //   nothing. Any other is refused.
    // - A manifest is committed only with MustNotExist, so one that is there is a Conflict. No client deletes one.
    // - No client removes a chain.
    // - A client commits a chain.info only with the run trimmed through and the deletion mark as they are there, and with the record of the runs that were sealed
    //   before a time as it is there or without it. To take that record away only puts off that something expires. Content that is no chain.info is not looked at.
    //
    // In two points this is stricter than what the plan says so far, so that a caller that rests on either is found. The service has to refuse the put of a name
    // that is no entry of a group, and not only its deletion. And it has to refuse the commit of a manifest under any condition but MustNotExist, also if the
    // same content is there. The sentences that 10.10 needs: "A client puts nothing in a group but main files, data files, aliases and delete markers." and "A
    // manifest is committed with MustNotExist only. One that is there is a Conflict, whatever it holds, and the client reads it to see whether it is its own."
    //
    // The service itself does all of it, in its trims and when it removes a chain (see AsService).
    public bool IsWriteOnce { get; init; }

    // Whether each call gives its thread up at its start and between its steps, so that others get in between. Otherwise nearly every call is done when it
    // returns. What the random source decides is then no longer the same each time.
    public bool YieldsCalls { get; init; }

    // Whether the target itself cannot be found, as a directory whose volume is away or a bucket that does not exist.
    public bool IsMissing { get; set; }

    // The number of objects that a listing looks up at once. What changes between two pages may be in the listing or not.
    public int PageLength { get; init; } = 10;

    // Whether the target gives the checksum of its objects.
    public bool KeepsChecksums { get; init; }

    // Whether each put opens its content twice, as a target does that repeats a put whose first attempt broke off.
    public bool RepeatsPuts { get; init; }

    public bool IsTrimmingItself { get; init; }

    // Called before each call but the giving up of a lease, and before the call changes anything. What it throws comes out of the call. The removal of a chain
    // calls it before each of its steps as well.
    public Func<FakeBackupCall, Task>? Calling { get; set; }

    // The calls that broke a rule of IsWriteOnce. One of the operation DeleteKey is a key of a deletion.
    public FakeBackupCall[] RefusedCalls
    {
        get {
            lock (_sync)
                return [.. _refusedCalls];
        }
    }

    // The same target for the service that is behind it, which is held to no rule of IsWriteOnce and trims.
    public BackupTarget AsService => field ??= new ServiceView(this);

    internal override bool TrimsItself => IsTrimmingItself;

    // Has the next calls that match fail.
    public void Fail(FakeBackupFailure failure)
    {
        failure.Validate();

        lock (_sync)
            _failures.Add(failure);
    }

    // Takes a failure back that has calls fail which are still to come.
    public void Stop(FakeBackupFailure failure)
    {
        lock (_sync)
            _failures.Remove(failure);
    }

    // Has everything arrive that is still on its way (see FakeBackupFailure.IsLate). A flush leaves nothing of the kind.
    public void DeliverLateRequests()
    {
        lock (_sync)
        {
            foreach (var chain in _chains.Values)
            {
                foreach (var commit in chain.LateCommits.ToArray())
                    Arrive(chain, commit);

                foreach (var change in chain.Changes.Where(c => c is { IsLate: true, IsVisible: false }).ToArray())
                    Show(chain, change);
            }
        }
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
            _chains[address].LateCommits.Clear();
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

    internal override ValueTask<BackupChainWriter> OpenWriterAsync(BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        return OpenWriterAsync(chain, mode, isClient: IsWriteOnce, cancellationToken);
    }

    private async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, bool isClient, CancellationToken cancellationToken)
    {
        var failure = await BeginAsync(new(FakeBackupOperation.OpenWriter, chain, null), null, cancellationToken);

        if (failure is { IsCarriedOut: false })
            failure.Throw();

        lock (_sync)
        {
            // Whoever holds it: no wait brings a chain back.
            if (mode is BackupChainOpenMode.Existing && _chains.GetValueOrDefault(chain) is not { IsThere: true })
                throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"There is no chain '{chain}'.");

            if (_chains.TryGetValue(chain, out var existing) && GetTimeUntilLeaseIsFree(existing) is { } retryAfter)
            {
                throw new BackupTargetException(BackupTargetErrorKind.LeaseHeld, $"Another writer holds the chain '{chain}'.")
                {
                    RetryAfter = retryAfter > TimeSpan.Zero ? retryAfter : null,
                };
            }

            var writer = new FakeWriter(this, chain, GetOrAddChain(chain), isClient);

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
        await YieldAsync();

        if (Calling is { } calling)
            await calling(call);

        cancellationToken.ThrowIfCancellationRequested();

        FakeWriter? writer = null;
        FakeBackupFailure? failure;

        lock (_sync)
        {
            user?.ThrowIfNotUsable();

            if (IsMissing)
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is not there.");

            ShowSomeChanges();
            failure = TakeFailure(call.Operation, call.Key);

            // Otherwise the call ends the lease once it was carried out.
            if (failure is { Kind: BackupTargetErrorKind.LeaseLost, IsCarriedOut: false })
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

    // Lets other calls get in between.
    private async ValueTask YieldAsync()
    {
        if (YieldsCalls)
            await Task.Yield();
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
            await YieldAsync();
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
            var content = new FakeReadStream(stored.Content.AsMemory((int)offset), _random.Next(), TakeFailure(FakeBackupOperation.Read, key), YieldsCalls);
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

    // The kind of an entry of a group, or null for a key that is not in a group.
    private static RepoGroupEntryKind? GetEntryKind(string key)
    {
        return key.StartsWith(BackupChainLayout.FilesDirectoryKey + "/", StringComparison.Ordinal)
            ? RepoGroupEntry.Parse(key[(key.LastIndexOf('/') + 1)..]).Kind
            : null;
    }

    // Whether it is a name that a client of the remote backup service neither puts nor deletes.
    private static bool IsForeign(string key)
    {
        return GetEntryKind(key) is not
            (null or RepoGroupEntryKind.Main or RepoGroupEntryKind.Data or RepoGroupEntryKind.Alias or RepoGroupEntryKind.DeleteMarker);
    }

    private static bool IsManifest(string key)
    {
        return BackupRunFileName.TryParse(key.AsSpan(key.LastIndexOf('/') + 1), out var file) && file.Kind is BackupRunFileKind.Manifest;
    }

    private BackupTargetException Refuse(FakeBackupOperation operation, BackupChainAddress address, string? key)
    {
        _refusedCalls.Add(new(operation, address, key));
        return new BackupTargetException(BackupTargetErrorKind.Refused, $"The target does not allow the call {operation} for '{key ?? address.ToString()}'.");
    }

    // Null if the lease can be had. Zero if it cannot and nobody can say for how long.
    private TimeSpan? GetTimeUntilLeaseIsFree(Chain chain)
    {
        if (chain.Holder is not null)
            return LeasePeriod;

        if (chain.AbandonedAt is null)
            return null;

        if (WatchesLease && !chain.IsAbandonmentSeen)
        {
            chain.IsAbandonmentSeen = true;
            chain.AbandonedAt = _timeProvider.GetTimestamp();
        }

        long abandonedAt = chain.AbandonedAt.Value;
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

    // One that is late is still on its way when its call has failed.
    private void AddChange(Chain chain, string key, StoredObject? stored, bool isLate = false)
    {
        var change = new Change(key, stored, isLate);
        chain.Changes.Add(change);

        if (isLate)
            return;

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

            foreach (var commit in chain.LateCommits.ToArray())
            {
                if (_random.Next(8) is 0)
                    Arrive(chain, commit);
            }
        }
    }

    // A commit that was still on its way. Its condition counts now, and nobody gets to know what came of it.
    private void Arrive(Chain chain, LateCommit commit)
    {
        chain.LateCommits.Remove(commit);

        var existing = chain.Objects.GetValueOrDefault(commit.Key);

        if (Holds(commit.Condition, existing) &&
            !(commit.IsOfClient && commit.Key is BackupChainLayout.ChainInfoFileKey && ChangesWhatIsOfTheService(existing, commit.Stored)))
        {
            chain.Objects[commit.Key] = commit.Stored;
        }
    }

    // Whether a commit changes what only the service writes in chain.info.
    private static bool ChangesWhatIsOfTheService(StoredObject? existing, StoredObject stored)
    {
        if (BackupChainInfoFile.Parse(stored.Content).File is not { } after)
            return false;

        var before = existing is null ? null : BackupChainInfoFile.Parse(existing.Content).File;

        return after.TrimmedThrough != before?.TrimmedThrough || after.IsBeingDeleted != (before?.IsBeingDeleted ?? false) ||
            (after.SealedBefore is not null && after.SealedBefore != before?.SealedBefore);
    }

    private static bool Holds(BackupCondition condition, StoredObject? existing)
    {
        return condition.Kind switch
        {
            BackupConditionKind.None => true,
            BackupConditionKind.MustNotExist => existing is null,
            _ => existing is not null && existing.Tag == condition.Tag,
        };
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
        // Nothing that was sent before takes effect after a flush.
        foreach (var commit in chain.LateCommits.ToArray())
            Arrive(chain, commit);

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
        foreach (var commit in chain.LateCommits.ToArray())
        {
            if (_random.Next(2) is 0)
                Arrive(chain, commit);
        }

        chain.LateCommits.Clear();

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
    private sealed class Change(string key, StoredObject? stored, bool isLate)
    {
        public string Key => key;

        public StoredObject? Stored => stored;

        public bool IsLate => isLate;

        public bool IsVisible { get; set; }

        public StoredObject? Deleted { get; set; }
    }

    // A commit whose request is still on its way.
    private sealed record LateCommit(string Key, StoredObject Stored, BackupCondition Condition, bool IsOfClient);

    private sealed class Chain
    {
        // What can be seen.
        public SortedDictionary<string, StoredObject> Objects { get; } = new(BackupKeyOrder.Comparer);

        // What the holder has put and deleted and not flushed, in the order of its calls.
        public List<Change> Changes { get; } = [];

        public List<LateCommit> LateCommits { get; } = [];

        public FakeWriter? Holder { get; set; }

        // When a writer ended that did not give its lease up, as a timestamp of the time provider.
        public long? AbandonedAt { get; set; }

        // Whether somebody knows since then that the writer has ended or no longer renews its lease (see WatchesLease).
        public bool IsAbandonmentSeen { get; set; }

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
        private readonly bool _isClient;
        private readonly CancellationTokenSource _leaseLost = new();

        // Never disposed: it has no timer, and a call can still use its token.
        private readonly CancellationTokenSource _ended = new();

        // Read and written under the lock of the target. A put counts as not flushed until a flush that began after it has ended.
        private int _runningPuts;
        private int _putCount;
        private int _flushedPutCount;

        private volatile FakeWriterState _state;
        private volatile bool _isChainRemoved;

        // Under the lock of the target.
        public FakeWriter(FakeBackupTarget target, BackupChainAddress address, Chain chain, bool isClient)
        {
            _target = target;
            _chain = chain;
            _isClient = isClient;
            _user = new User(address, this);
            chain.Holder = this;
            chain.AbandonedAt = null;
        }

        public override CancellationToken LeaseLost => _leaseLost.Token;

        // Under the lock of the target. Who gives a lease up and fails knows that nobody renews it, and need not find out.
        public void End(FakeWriterState state, bool isSeen = false)
        {
            _state = state;
            _target.SettleChanges(_chain);
            _chain.Holder = null;
            _chain.AbandonedAt = state is FakeWriterState.Crashed ? _target._timeProvider.GetTimestamp() : null;
            _chain.IsAbandonmentSeen = isSeen;

            // Not here: what waits for it goes on without the lock.
            _ = _ended.CancelAsync();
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
                if (failure is { Kind: BackupTargetErrorKind.Unreachable })
                    _putCount++;

                if (failure is { HasEffect: false })
                    failure.Throw();

                _runningPuts++;
            }

            try
            {
                byte[] bytes = await _target.ReadContentAsync(key, content, cancellationToken);
                await _target.YieldAsync();

                lock (_target._sync)
                {
                    _user.ThrowIfNotUsable();

                    if (!_isClient || IsToBeWritten(key, content, bytes))
                        _target.AddChange(_chain, key, CreateObject(key, bytes), failure is { IsLate: true });

                    _putCount++;
                }
            }
            finally
            {
                lock (_target._sync)
                    _runningPuts--;
            }

            await EndAsync(failure, cancellationToken);
        }

        public override async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            var failure = await BeginAsync(FakeBackupOperation.Flush, null, cancellationToken);

            lock (_target._sync)
            {
                _user.ThrowIfNotUsable();
                ThrowIfChainRemoved();

                if (failure is null or { HasEffect: true })
                    _target.Flush(_chain);

                if (failure is null)
                    _flushedPutCount = _putCount;
            }

            await EndAsync(failure, cancellationToken);
        }

        public override async ValueTask<string> CommitAsync(
            string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
        {
            if (!BackupChainLayout.IsCommitKey(key))
                throw new ArgumentException($"'{key}' is not the key of an object that a commit puts.", nameof(key));

            var failure = await BeginAsync(FakeBackupOperation.Commit, key, cancellationToken);

            if (failure is { HasEffect: false })
                failure.Throw();

            lock (_target._sync)
            {
                _user.ThrowIfNotUsable();
                ThrowIfChainRemoved();

                if (_isClient && IsManifest(key) && condition.Kind is not BackupConditionKind.MustNotExist)
                    throw _target.Refuse(FakeBackupOperation.Commit, _user.Address, key);

                _target.Flush(_chain);

                if (failure is null)
                    _flushedPutCount = _putCount;
            }

            byte[] bytes = await _target.ReadContentAsync(key, content, cancellationToken);
            await _target.YieldAsync();
            var stored = CreateObject(key, bytes);
            BackupTargetException? exception = null;

            lock (_target._sync)
            {
                _user.ThrowIfNotUsable();
                ThrowIfChainRemoved();

                var existing = _chain.Objects.GetValueOrDefault(key);

                if (failure is { IsLate: true })
                    _chain.LateCommits.Add(new(key, stored, condition, _isClient));
                else if (!Holds(condition, existing))
                    exception = new(BackupTargetErrorKind.Conflict, $"The condition of the commit of '{key}' did not hold.");
                else if (_isClient && key is BackupChainLayout.ChainInfoFileKey && ChangesWhatIsOfTheService(existing, stored))
                    exception = _target.Refuse(FakeBackupOperation.Commit, _user.Address, key);
                else
                    _chain.Objects[key] = stored;
            }

            // The answer is lost whatever it was.
            await EndAsync(failure, cancellationToken);
            return exception is null ? stored.Tag! : throw exception;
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
                _user.ThrowIfNotUsable();
                ThrowIfChainRemoved();
                ThrowIfPutIsNotFlushed();
            }

            var failures = new List<BackupDeleteFailure>();
            int count = failure is null or { HasEffect: true } ? keys.Count : Math.Min(failure.After, keys.Count);

            foreach (string key in keys.Take(count))
            {
                lock (_target._sync)
                {
                    _user.ThrowIfNotUsable();
                    Delete(key, failure is { IsLate: true }, failures);
                }

                await _target.YieldAsync();
            }

            await EndAsync(failure, cancellationToken);
            return failures;
        }

        public override async ValueTask DeleteChainAsync(CancellationToken cancellationToken)
        {
            var failure = await BeginAsync(FakeBackupOperation.DeleteChain, null, cancellationToken);
            string[] keys;

            lock (_target._sync)
            {
                _user.ThrowIfNotUsable();
                ThrowIfPutIsNotFlushed();

                if (_isClient)
                    throw _target.Refuse(FakeBackupOperation.DeleteChain, _user.Address, null);

                keys = [.. _chain.Objects.Keys.Where(k => k is not BackupChainLayout.ChainInfoFileKey)];
                _target._random.Shuffle(keys);
            }

            // The steps, before each of which the call can end: each key, the flush, and chain.info.
            string?[] steps = [.. keys, null, BackupChainLayout.ChainInfoFileKey];
            int count = failure is null or { HasEffect: true } ? steps.Length : Math.Min(failure.After, steps.Length);

            foreach (string? key in steps.Take(count))
            {
                await _target.YieldAsync();

                if (_target.Calling is { } calling)
                    await calling(new(FakeBackupOperation.DeleteChainStep, _user.Address, key));

                cancellationToken.ThrowIfCancellationRequested();

                lock (_target._sync)
                {
                    _user.ThrowIfNotUsable();

                    if (key is null)
                        _target.Flush(_chain);
                    else if (key is BackupChainLayout.ChainInfoFileKey)
                        _chain.Objects.Remove(key);
                    else
                        _target.AddChange(_chain, key, null);
                }
            }

            await EndAsync(failure, cancellationToken);
            _isChainRemoved = true;
        }

        public override ValueTask DisposeAsync()
        {
            lock (_target._sync)
            {
                if (_state is FakeWriterState.Open)
                {
                    // Giving the lease up can fail like any call, and then it ends as that of a writer that crashed. Nobody is told.
                    bool isGivenUp = _target.TakeFailure(FakeBackupOperation.GiveUp, null) is null;
                    End(isGivenUp ? FakeWriterState.Closed : FakeWriterState.Crashed, isSeen: true);
                }

                _state = FakeWriterState.Closed;
            }

            return default;
        }

        private async ValueTask<FakeBackupFailure?> BeginAsync(FakeBackupOperation operation, string? key, CancellationToken cancellationToken)
        {
            return await _target.BeginAsync(new(operation, _user.Address, key), _user, cancellationToken);
        }

        // Fails a call that has done what it was to do, if it has to fail.
        private async ValueTask EndAsync(FakeBackupFailure? failure, CancellationToken cancellationToken)
        {
            if (failure is null)
                return;

            if (failure.WaitsForCancellation)
            {
                failure.SetCarriedOut();
                using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, source.Token);
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _user.ThrowIfNotUsable();
                    throw;
                }
            }

            if (failure is { Kind: BackupTargetErrorKind.LeaseLost, IsCarriedOut: true })
            {
                lock (_target._sync)
                {
                    _user.ThrowIfNotUsable();
                    End(FakeWriterState.LeaseLost);
                }

                SignalLeaseLost();
            }

            failure.Throw();
        }

        // One key of a deletion. Under the lock of the target.
        private void Delete(string key, bool isLate, List<BackupDeleteFailure> failures)
        {
            if (_isClient && (IsManifest(key) || IsForeign(key) || GetEntryKind(key) is RepoGroupEntryKind.Main))
            {
                failures.Add(new(key, _target.Refuse(FakeBackupOperation.DeleteKey, _user.Address, key)));
                return;
            }

            var failure = _target.TakeFailure(FakeBackupOperation.DeleteKey, key);

            if (failure is not null)
                failures.Add(new(key, failure.CreateException()));

            if (failure is null or { HasEffect: true })
                _target.AddChange(_chain, key, null, isLate || failure is { IsLate: true });
        }

        // Whether the put of a client is to write anything. A main file that is there stays. Throws if the put is not allowed. Under the lock of the target.
        private bool IsToBeWritten(string key, BackupContent content, byte[] bytes)
        {
            if (IsForeign(key))
                throw _target.Refuse(FakeBackupOperation.Put, _user.Address, key);

            // What was put and not flushed counts as well.
            var existing = GetEntryKind(key) is RepoGroupEntryKind.Main
                ? _chain.Objects.GetValueOrDefault(key) ?? _chain.Changes.FindLast(c => c.Key == key)?.Stored
                : null;

            if (existing is null)
                return true;

            // The target knows the checksum of its object only if it keeps them. Other content of the same length is not told apart without one.
            bool isTheSame = existing.Content.Length == bytes.Length &&
                (content.Crc32C is null || !_target.KeepsChecksums || Crc32C.Compute(existing.Content) == content.Crc32C);

            return isTheSame ? false : throw _target.Refuse(FakeBackupOperation.Put, _user.Address, key);
        }

        private void ThrowIfPutIsNotFlushed()
        {
            if (_runningPuts > 0 || _putCount > _flushedPutCount)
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

    private sealed class ServiceView(FakeBackupTarget target) : BackupTarget
    {
        internal override bool TrimsItself => false;

        internal override IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken)
        {
            return target.ListChainsAsync(repositoryId, cancellationToken);
        }

        internal override ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
        {
            return target.OpenReaderAsync(chain, cancellationToken);
        }

        internal override ValueTask<BackupChainWriter> OpenWriterAsync(BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
        {
            return target.OpenWriterAsync(chain, mode, isClient: false, cancellationToken);
        }
    }

    // Gives the content in pieces of random lengths, as a network does, and fails after a number of bytes if it has to.
    private sealed class FakeReadStream(ReadOnlyMemory<byte> content, int seed, FakeBackupFailure? failure, bool yields) : Stream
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

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (yields)
                await Task.Yield();

            return Read(buffer.Span);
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

    // One step of the removal of a chain, which Calling sees: a key, null for the flush, and chain.info. It does not fail by itself (see After).
    DeleteChainStep,

    // The dispose of a writer. If it fails nobody is told, and the lease is held for its period.
    GiveUp,
}

// A call of a FakeBackupTarget that is about to be made. The chain is the default value for a listing of the chains. The key is the prefix for a listing, and
// null for a call that is about no key or several.
internal readonly record struct FakeBackupCall(FakeBackupOperation Operation, BackupChainAddress Chain, string? Key);

// Has a call of a FakeBackupTarget fail. A lease that is lost this way is lost for good, and LeaseLost is signalled.
internal sealed class FakeBackupFailure(FakeBackupOperation operation, BackupTargetErrorKind kind)
{
    private readonly TaskCompletionSource _carriedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeBackupOperation Operation => operation;

    public BackupTargetErrorKind Kind => kind;

    // The key, or the prefix of a listing, that the call has to be for. Null is any.
    public string? Key { get; init; }

    // The number of calls that match and go through before the first one that fails.
    public int Skip { get; set; }

    // The number of calls that fail.
    public int Times { get; set; } = 1;

    // Whether the call is carried out before its answer is lost. Only for Unreachable and LeaseLost: after any other error it is known that nothing was done.
    public bool IsCarriedOut { get; init; }

    // Whether the request is still on its way when the call fails, and takes effect at any moment until the end of the next flush or the end of the writer, also
    // after newer calls. Only for Unreachable, and a put, a commit, a deletion or a key of one.
    public bool IsLate { get; init; }

    // Whether the call, once it was carried out, comes to no end before it is cancelled. It throws what a call throws that was cancelled, and no error.
    public bool WaitsForCancellation { get; init; }

    // How much the call does before it fails: objects or chains of a listing, bytes of a stream, keys of a deletion, or steps of the removal of a chain, which
    // are its keys, a flush and chain.info.
    public int After { get; init; }

    // Whether what the call was to do is done, now or later.
    public bool HasEffect => IsCarriedOut || IsLate;

    // Completes when a call that waits for its cancellation was carried out.
    public Task CarriedOut => _carriedOut.Task;

    public void SetCarriedOut() => _carriedOut.TrySetResult();

    public BackupTargetException CreateException() => new(kind, $"The test has the call fail ({operation}, {kind}).");

    public void Validate()
    {
        bool isPossible = kind switch
        {
            BackupTargetErrorKind.Conflict => operation is FakeBackupOperation.Commit,
            BackupTargetErrorKind.LeaseHeld => operation is FakeBackupOperation.OpenWriter,
            BackupTargetErrorKind.LeaseLost => operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit or
                FakeBackupOperation.Delete or FakeBackupOperation.DeleteChain,
            BackupTargetErrorKind.Mismatch => operation is FakeBackupOperation.Put or FakeBackupOperation.Commit or FakeBackupOperation.OpenRead or
                FakeBackupOperation.Read,
            _ => operation is not FakeBackupOperation.DeleteChainStep,
        };

        if (!isPossible)
            throw new ArgumentException($"No target answers {operation} with {kind}.");

        if (IsCarriedOut && kind is not (BackupTargetErrorKind.Unreachable or BackupTargetErrorKind.LeaseLost))
            throw new ArgumentException($"A call that ends with {kind} was not carried out.");

        if (IsLate && (IsCarriedOut || kind is not BackupTargetErrorKind.Unreachable || operation is not (FakeBackupOperation.Put or FakeBackupOperation.Commit or
            FakeBackupOperation.Delete or FakeBackupOperation.DeleteKey)))
        {
            throw new ArgumentException($"A request of the call {operation} that ends with {kind} cannot be on its way.");
        }

        if (WaitsForCancellation && (!IsCarriedOut || kind is not BackupTargetErrorKind.Unreachable || operation is not (FakeBackupOperation.Put or
            FakeBackupOperation.Flush or FakeBackupOperation.Commit or FakeBackupOperation.Delete or FakeBackupOperation.DeleteChain)))
        {
            throw new ArgumentException($"The call {operation} cannot wait for its cancellation once it was carried out.");
        }
    }

    [DoesNotReturn]
    public void Throw() => throw CreateException();
}

// What every call through a writer throws once the test has crashed it. It stands for the end of the process, so nothing is to catch it but the test.
internal sealed class FakeBackupCrashException() : Exception("The test has ended the process of the writer.");
