using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The model of the independent review of the reclaim. The chains are kept here and not on a target: what a pass brings to a chain is what it reads of the
// repository at that moment, so a group that was destroyed too early is missing in the chain. Which chain a target is to have is known here as well, and is not
// taken from the gate, the cursors or anything else that the reclaim goes by.
//
// The rule: a group may only be destroyed if, for every target of the policy, the chain that the target is to have has applied the first report of the deletion
// and holds the file with what it had, or began (or will begin) its backups at that report or later.
internal sealed class ReclaimReviewModel : IAsyncDisposable
{
    private static readonly string[] _targetIds = ["local", "offsite", "third"];

    private readonly Lock _sync = new();
    private readonly Random _random;
    private readonly RepoOwnerTestHarness _repo = new();
    private readonly RecordingProvider _provider = new();
    private readonly List<RepoOwner> _owners = [];
    private readonly List<TaskCompletionSource> _hanging = [];
    private readonly Dictionary<Guid, IDisposable> _stuck = [];

    private readonly Dictionary<Guid, Chain> _chains = [];
    private readonly Dictionary<string, Guid> _assigned = [];
    private readonly Dictionary<string, Mode> _modes = [];
    private readonly HashSet<string> _policy = [];
    private readonly Dictionary<Guid, long> _firstReported = [];
    private readonly HashSet<Guid> _deleted = [];
    private readonly HashSet<Guid> _namedByLostChangeSets = [];
    private readonly HashSet<Guid> _heldOpen = [];
    private readonly HashSet<Guid> _moved = [];

    // The chains of which the chain itself or the cursor was set back. Where both are, to the same change set, nothing is left that could tell it.
    private readonly HashSet<Guid> _setBack = [];

    private readonly List<string> _log = [];
    private readonly List<string> _violations = [];

    private readonly int _maxDelay;
    private long _reclaimedByResults;
    private bool _isFinishing;

    // The calls about the policy that have not returned: one waits for a chain to be closed, whose target can hang.
    private readonly List<Task> _policyCalls = [];

    public ReclaimReviewModel(int seed)
    {
        _random = new Random(seed);
        _maxDelay = (seed % 3) * 6;
    }

    private enum Mode
    {
        Works,
        Away,
        EndsBeforeCursor,
        EndsHalfWay,
        Hangs,
        CheckHangs,
        NotProvided,
        SetBackAfterwards,
    }

    public int Steps { get; private set; }

    public int Destroyed => _moved.Count;

    public int Detaches { get; private set; }

    public int Deletions => _deleted.Count;

    public int Mismatches { get; private set; }

    public string Log => string.Join(Environment.NewLine, _log);

    private RepoOwner Owner => _owners[^1];

    private RepoBackupTargets Targets => Owner.BackupTargets;

    private RepoLayout Layout => _repo.Layout;

    private RepoHousekeepingTestHarness Run { get; set; } = null!;

    public async Task MakeAsync(int steps)
    {
        await _repo.CreateRepositoryAsync();
        _policy.UnionWith(_targetIds[..(1 + _random.Next(3))]);
        _repo.AttachPolicyOnDisk(NewPolicy([.. _policy]));
        Layout.Backup.ChangesDirectory.Create();
        Layout.Backup.TargetsDirectory.Create();
        _provider.IsUnknown = target => GetMode(target) is Mode.NotProvided;
        await OpenOwnerAsync();
        await RunHousekeepingAsync();

        for (int i = 0; i < steps; i++)
        {
            await MakeStepAsync();
            Steps++;
            ThrowIfViolated();
        }

        await FinishAsync();
        ThrowIfViolated();
    }

    public async ValueTask DisposeAsync()
    {
        ReleaseHanging();

        foreach (var owner in _owners)
            await owner.DisposeAsync();
    }

    // The history

    private async Task MakeStepAsync()
    {
        switch (_random.Next(26))
        {
            case 0 or 1 or 2 or 3 or 4:
                await DeleteAsync(1 + _random.Next(3), isStuck: _random.Next(4) is 0);
                break;
            case 5 or 6 or 7 or 8:
                await RunHousekeepingAsync();
                break;
            case 9 or 10 or 11:
                await SettleAsync();
                break;
            case 12 or 13:
                string target = _targetIds[_random.Next(3)];
                var mode = (Mode)_random.Next(8);
                Note($"{target}: {mode}");

                lock (_sync)
                    _modes[target] = mode;

                break;
            case 14:
                Note("all work");

                lock (_sync)
                    _modes.Clear();

                ReleaseHanging();
                break;
            case 15:
                ReleaseStuck();
                break;
            case 16:
                await ChangePolicyAsync([.. _targetIds.Where(_ => _random.Next(3) > 0).DefaultIfEmpty("local")], null);
                break;
            case 17:
                string renewed = _targetIds[_random.Next(3)];

                if (_policy.Contains(renewed))
                    await ChangePolicyAsync([.. _policy], renewed);

                break;
            case 18:
                Note("session lost");
                Lose(Owner);

                if (_random.Next(2) is 0)
                    await Owner.EnsureLockAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

                break;
            case 19:
                await TakeOverAsync(_random.Next(2) is 0, null);
                break;
            case 20:
                await TakeOverAsync(isDisposed: true, Tamper);
                break;
            case 21:
                Tick();

                // Something outside the library holds some of the retained groups open from here on, or none.
                lock (_sync)
                {
                    _heldOpen.Clear();

                    if (_random.Next(2) is 0)
                        _heldOpen.UnionWith(_deleted.Where(_ => _random.Next(4) is 0));

                    Note($"{_heldOpen.Count} groups are held open");
                }

                break;
            case 22:
                await Task.Delay(_random.Next(15));
                break;
            case 23:
                // Without a policy for a while, or for as long as the next call takes.
                await DetachAsync();

                if (_random.Next(2) is 0)
                    await ChangePolicyAsync([.. _targetIds.Where(_ => _random.Next(3) > 0).DefaultIfEmpty("local")], null);

                break;
            case 24:
                Tick();
                await ChangePolicyAsync([.. _targetIds.Where(_ => _random.Next(3) > 0).DefaultIfEmpty("local")], null);
                break;
            default:
                // An ownership check that fails wherever the reclaim or a pass is.
                Note("next probe fails");
                RepoOwnerTestHarness.FailNextProbe(Owner);
                break;
        }
    }

    // Everything works again. A target that is stopped gets another chain, as an operator gives it one.
    private async Task FinishAsync()
    {
        Note("finish");

        lock (_sync)
        {
            _isFinishing = true;
            _heldOpen.Clear();
            _modes.Clear();
        }

        ReleaseHanging();
        ReleaseStuck();
        await Owner.EnsureLockAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        for (int i = 0; i < 8; i++)
        {
            // Nothing starts for a target before the work on it that was cancelled has returned, whose state does not say so.
            await Task.Delay((2 * _maxDelay) + 10);

            // Another deletion moves the gate on, past a change set that is damaged.
            if (i < 5)
                await DeleteAsync(1, isStuck: false);

            Tick();
            await RunHousekeepingAsync();

            if (Owner.BackupPolicy is null)
                await ChangePolicyAsync(["local", "third"], null);

            await SettleAsync();

            foreach (var status in Targets.GetStatuses().Where(s => s.State is BackupTargetState.Stopped))
                await ChangePolicyAsync([.. _policy], status.TargetId);
        }

        await RunHousekeepingAsync();
        await SettleAsync();
        await Task.WhenAll(_policyCalls).WaitAsync(RepoOwnerTestHarness.Timeout);
        Note(string.Join(Environment.NewLine, Targets.GetStatuses().Select(s => $"{s.TargetId}: {s.State}, {s.AppliedThroughRun}, {s.Failure?.Message}")));

        lock (_sync)
        {
            foreach (var file in RetainedGroups().Except(_namedByLostChangeSets))
                Violate($"the group of {file} is left for ever");

            foreach (string target in _policy)
            {
                if (!_assigned.TryGetValue(target, out var id) || _chains[id] is not { AsOf: not null } chain)
                {
                    Violate($"{target} has no chain");
                    continue;
                }

                foreach (var file in _deleted.Where(f => _firstReported.GetValueOrDefault(f) > chain.BaseRun && !_namedByLostChangeSets.Contains(f)))
                {
                    if (chain.Files.GetValueOrDefault(file) != ContentOf(file))
                        Violate($"{target} does not hold {file}, whose deletion was first reported by the run {_firstReported[file]}, in {chain}");
                }
            }

            // What the results have said, and what is left to say.
            long counted = _reclaimedByResults + _owners.Sum(o => o.BackupTargets.TakeReclaimed().FilesRemoved);

            if (counted != _moved.Count)
                Violate($"{counted} files were said to be reclaimed, and {_moved.Count} were");
        }
    }

    private async Task DeleteAsync(int count, bool isStuck)
    {
        if (!await Owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout).AsTask().ContinueWith(t => t.Result.Status is RepoLockStatus.Held))
            return;

        var files = new Guid[count];

        for (int i = 0; i < count; i++)
        {
            files[i] = RepoHousekeepingTestHarness.NewFileId();
            var group = Layout.GetGroupDirectory(files[i]);
            group.Create();
            File.WriteAllText(group.CombineFile("$main.txt", PathOptions.None).PathExport, "main " + files[i]);
            File.WriteAllText(group.CombineFile("thumbnail.jpg", PathOptions.None).PathExport, "thumbnail " + files[i]);
        }

        // Noted before, since a commit whose outcome is not known can stand.
        lock (_sync)
            _deleted.UnionWith(files);

        if (isStuck)
            _stuck[files[0]] = Run.HoldGroup(files[0]);

        Note($"delete {string.Join(", ", files)}{(isStuck ? ", the first is stuck" : string.Empty)}");

        try
        {
            await Run.CommittedAsync(deletes: files);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The session ended meanwhile: the files stay, and nothing is to become of them.
            Note($"not deleted: {ex.GetType().Name}");

            lock (_sync)
                _deleted.ExceptWith(files);
        }
    }

    private async Task RunHousekeepingAsync()
    {
        var result = await Run.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.Timeout);
        Note($"run: {result.Outcome}, sealed {result.SealedRun}, {result.FilesReclaimed} reclaimed, {result.ReclaimFailure?.GetType().Name}");
        _reclaimedByResults += result.FilesReclaimed;
    }

    // Waits until nothing is under way, or for a while if a call to a target hangs.
    private async Task SettleAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();

        while (!IsIdle())
        {
            lock (_sync)
            {
                if (_hanging.Count > 0 && watch.ElapsedMilliseconds > 150)
                    return;
            }

            watch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout, "nothing came to an end");
            await Task.Delay(2);
        }

        Note("settled");

        bool IsIdle() => !Targets.IsReclaiming &&
            Targets.GetStatuses().All(s => s.State is not (BackupTargetState.ApplyRunning or BackupTargetState.BaseRunning)) && !Targets.IsReclaiming;
    }

    private void Tick() => _repo.Time.Advance(TimeSpan.FromSeconds(_random.Next(3)));

    private static void Lose(RepoOwner owner)
    {
        if (owner.IsLockHeld)
        {
            RepoOwnerTestHarness.FailNextProbe(owner);
            owner.RunHealthCheck();
        }
    }

    // Another process, after the one before has ended or has lost the lock without knowing what becomes of its work.
    private async Task TakeOverAsync(bool isDisposed, Action? whileClosed)
    {
        Note(isDisposed ? "restart" : "another instance");
        ReleaseStuck();

        if (isDisposed)
        {
            ReleaseHanging();
            await Owner.DisposeAsync();
        }
        else
        {
            Lose(Owner);
        }

        whileClosed?.Invoke();
        await OpenOwnerAsync();
    }

    private async Task OpenOwnerAsync()
    {
        var work = new Work(this);
        var owner = _repo.NewOwner(backupServices: _provider.ToServices(), backupTargetWork: work);
        work.Owner = owner;

        // Right before the rename, inside the gate and under the lock of the file.
        owner.Groups.MovingRetainedHook = file =>
        {
            CheckBeforeMove(file);
            Pause();

            lock (_sync)
            {
                if (_heldOpen.Contains(file))
                    throw new IOException("Something holds a file of the group open.");
            }
        };

        owner.BackupTargets.ReclaimHook = (step, file) =>
        {
            if (step is BackupReclaimStep.GroupMoved)
            {
                lock (_sync)
                {
                    if (!_moved.Add(file))
                        Violate($"{file} was destroyed twice");
                }
            }

            Pause();
        };

        owner.StepHook = step => OnOwnerStep(owner, step);
        _owners.Add(owner);
        (await owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
        Run = RepoHousekeepingTestHarness.Over(_repo, owner);

        Run.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.ChangeSetCommitted)
                ReadChangeSets(owner);
        };

        void Pause()
        {
            int delay;

            lock (_sync)
                delay = _random.Next(3) is 0 ? _random.Next(_maxDelay + 1) : 0;

            if (delay > 0)
                Thread.Sleep(delay);
        }
    }

    // Sets a policy with these targets, or starts a new chain for one of them. What the model knows changes where the call has made the change (see OnOwnerStep).
    private Task ChangePolicyAsync(string[] targets, string? renewed)
    {
        Note($"policy: {string.Join(", ", targets)}, new chain: {renewed}");

        return CallAsync(renewed is null
            ? Owner.SetBackupPolicyAsync(NewPolicy(targets), BackupPolicyChanges.RemoveTargets, CancellationToken.None)
            : Owner.StartNewBackupChainAsync(renewed, CancellationToken.None));
    }

    private Task DetachAsync()
    {
        Note("detach");
        return CallAsync(Owner.RemoveBackupPolicyAsync(CancellationToken.None));
    }

    // Waits for a call about the policy, or for a while if a call to a target hangs, for which it waits at its end.
    private async Task CallAsync(Task call)
    {
        var observed = ObserveAsync();
        _policyCalls.Add(observed);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        while (!observed.IsCompleted)
        {
            lock (_sync)
            {
                if (_hanging.Count > 0 && watch.ElapsedMilliseconds > 150)
                    return;
            }

            watch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout, "the call did not return");
            await Task.Delay(2);
        }

        await observed;

        async Task ObserveAsync()
        {
            try
            {
                await call;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
            {
                // The session was lost, the provider does not know the target, or the policy is another one by now.
                Note($"the call failed: {ex.GetType().Name}, {ex.Message}");
            }
        }
    }

    private void OnOwnerStep(RepoOwner owner, RepoOwnerStep step)
    {
        lock (_sync)
        {
            if (owner != Owner)
                return;

            switch (step)
            {
                case RepoOwnerStep.PolicyFileWritten:
                    // An attach is in force a moment later, and nothing is destroyed before. What is on disk is gone by: another call can have been begun since, when
                    // the model did not wait for the one that makes this change.
                    var policy = BackupPolicyFile.Parse(File.ReadAllBytes(Layout.Backup.PolicyFile.PathExport)).File.ShouldNotBeNull().Policy;
                    GiveUp(_policy.Except(policy.Targets.Select(t => t.Id)));
                    _policy.Clear();
                    _policy.UnionWith(policy.Targets.Select(t => t.Id));
                    break;

                case RepoOwnerStep.TargetCursorDropped:
                    GiveUp(_assigned.Keys.Where(t => !Layout.Backup.GetCursorFile(t).Exists && !Layout.Backup.GetBaseFile(t).Exists));
                    break;

                case RepoOwnerStep.DetachBegun:
                    GiveUp(_targetIds);
                    _policy.Clear();
                    Detaches++;
                    break;
            }
        }

        void GiveUp(IEnumerable<string> targets)
        {
            foreach (string target in targets.ToList())
                _assigned.Remove(target);
        }
    }

    // What becomes of the files and the chains while no instance is open.
    private void Tamper()
    {
        lock (_sync)
        {
            string target = _targetIds[_random.Next(3)];
            var cursor = Layout.Backup.GetCursorFile(target);
            var changeSets = SealedChangeSets.FileNames(Layout).FindAll(n => n.EndsWith(".changes", StringComparison.Ordinal));
            _assigned.TryGetValue(target, out var chainId);

            switch (_random.Next(8))
            {
                case 0 when cursor.Exists:
                    Note($"{target}: the cursor is damaged");
                    File.WriteAllText(cursor.PathExport, "damaged");
                    break;

                case 1 when cursor.Exists:
                    // A new chain is begun, and the one before is not the target's any more.
                    Note($"{target}: the cursor is lost");
                    cursor.Delete();
                    Layout.Backup.GetBaseFile(target).TryDelete();
                    _assigned.Remove(target);
                    break;

                case 2 when _chains.TryGetValue(chainId, out var chain) && chain.Older is { } older && _setBack.Add(chainId):
                    Note($"{target}: the chain is set back to {older}");
                    _chains[chainId] = older.Copy();
                    break;

                case 3 when _chains.TryGetValue(chainId, out _) && cursor.Exists:
                    Note($"{target}: the chain is lost");
                    _chains[chainId] = new Chain(target, chainId, 0) { IsLost = true };
                    break;

                case 4 when _chains.TryGetValue(chainId, out var ahead) && cursor.Exists && _setBack.Add(chainId):
                    // The cursor is an older one, as after a restore of the repository's own files.
                    if (ahead.Older?.AsOf is { } asOf)
                    {
                        Note($"{target}: the cursor is set back to {asOf}");
                        BackupKeyFile.Write(cursor, new BackupCursorFile(chainId, BackupTargetContent.AllFiles, asOf).GetContent());
                    }

                    break;

                case 5 when cursor.Exists && _chains.TryGetValue(chainId, out var behind) && behind.AsOf is { } last:
                    Note($"{target}: the cursor is ahead of the chain");
                    var next = new ChangeSetReference(last.Run + 1, Guid.NewGuid());
                    BackupKeyFile.Write(cursor, new BackupCursorFile(chainId, BackupTargetContent.AllFiles, next).GetContent());
                    break;

                case 6 or 7 when changeSets.Count > 0:
                    string name = changeSets[_random.Next(changeSets.Count)];
                    string path = Layout.Backup.ChangesDirectory.CombineFile(name, PathOptions.None).PathExport;

                    try
                    {
                        _namedByLostChangeSets.UnionWith(ReadChangeSet(path).Lines.Select(l => l.FileGuid));
                    }
                    catch (InvalidDataException)
                    {
                    }

                    if (_random.Next(2) is 0)
                    {
                        Note($"{name} is lost");
                        File.Delete(path);
                    }
                    else
                    {
                        Note($"{name} is damaged");
                        byte[] content = File.ReadAllBytes(path);
                        content[_random.Next(content.Length)] ^= 1;

                        // The instance that was closed can still be reading it, and shares it for being deleted.
                        File.Delete(path);
                        File.WriteAllBytes(path, content);
                    }

                    break;
            }
        }
    }

    // The rule

    private void CheckBeforeMove(Guid file)
    {
        if (!Layout.GetRetainedGroupDirectory(file).Exists)
            return;

        lock (_sync)
        {
            if (!_firstReported.TryGetValue(file, out long run))
            {
                Violate($"{file} is destroyed, and no change set has reported its deletion");
                return;
            }

            foreach (string target in _policy)
            {
                // Without a chain it begins its backups later than the report, and with one it begins them at the base.
                if (!_assigned.TryGetValue(target, out var id) || run <= _chains[id].BaseRun)
                    continue;

                if (_chains[id].Files.GetValueOrDefault(file) != ContentOf(file))
                    Violate($"{file} is destroyed, whose deletion the run {run} has reported, and {target} lacks it in {_chains[id]}");
            }
        }
    }

    private static string ContentOf(Guid file) => $"main {file}|thumbnail {file}";

    private void Violate(string what)
    {
        lock (_sync)
        {
            _violations.Add(what);
            Note("VIOLATION: " + what);
        }
    }

    private void ThrowIfViolated()
    {
        lock (_sync)
        {
            if (_violations.Count > 0)
                throw new AssertFailedException(string.Join(Environment.NewLine, _violations));
        }
    }

    private void Note(string what)
    {
        lock (_sync)
            _log.Add(what);
    }

    private Mode GetMode(string target)
    {
        lock (_sync)
            return _modes.GetValueOrDefault(target);
    }

    private void ReleaseHanging()
    {
        lock (_sync)
        {
            _hanging.ForEach(h => h.TrySetResult());
            _hanging.Clear();
        }
    }

    private void ReleaseStuck()
    {
        if (_stuck.Count > 0)
        {
            Note("nothing is stuck");
            Owner.Groups.MovingHook = null;
            _stuck.Clear();
        }
    }

    private List<Guid> RetainedGroups()
    {
        var names = Directory.EnumerateDirectories(Layout.RetainedDirectory.PathExport, "*", SearchOption.AllDirectories).Select(d => Path.GetFileName(d)!);
        return [.. names.Where(n => Guid.TryParse(n, out _)).Select(Guid.Parse)];
    }

    private static (ChangeSetHeader Header, List<ChangeSetLine> Lines) ReadChangeSet(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = ChangeSetReader.Open(stream);
        var lines = new List<ChangeSetLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        return (reader.Header, lines);
    }

    // The change sets that are there and whole. The first report of each deletion is noted as soon as it is sealed.
    private List<(ChangeSetHeader Header, List<ChangeSetLine> Lines)> ReadChangeSets(RepoOwner owner)
    {
        var all = new List<(ChangeSetHeader Header, List<ChangeSetLine> Lines)>();

        foreach (string name in SealedChangeSets.FileNames(owner.Layout).Where(n => n.EndsWith(".changes", StringComparison.Ordinal)))
        {
            try
            {
                all.Add(ReadChangeSet(owner.Layout.Backup.ChangesDirectory.CombineFile(name, PathOptions.None).PathExport));
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FileNotFoundException)
            {
            }
        }

        lock (_sync)
        {
            foreach (var (header, lines) in all)
            {
                foreach (var line in lines.Where(l => l.Kind is ChangeSetLineKind.Deleted))
                {
                    if (!_firstReported.TryGetValue(line.FileGuid, out long known) || header.Reference.Run < known)
                        _firstReported[line.FileGuid] = header.Reference.Run;
                }
            }
        }

        return all;
    }

    // The targets, as one instance reaches them

    private sealed class Work(ReclaimReviewModel model) : IBackupTargetWork, IBackupChainCheck
    {
        private readonly HashSet<string> _working = [];

        public RepoOwner Owner { get; set; } = null!;

        public Task<BackupTargetHoldings> GetHoldingsAsync(BackupTarget target, BackupTargetRequest request, CancellationToken cancellationToken)
        {
            lock (model._sync)
            {
                if (model.GetMode(request.TargetId) is Mode.Away)
                    throw new IOException("The target is away.");

                long highest = model._chains.Values.Where(c => c.TargetId == request.TargetId).Max(c => (long?)(c.AsOf?.Run ?? c.BaseRun)) ?? 0;
                return Task.FromResult(new BackupTargetHoldings(highest, []));
            }
        }

        public Task CloseChainAsync(BackupTarget target, BackupTargetRequest request, Guid chainId, CancellationToken cancellationToken)
        {
            lock (model._sync)
            {
                if (model.GetMode(request.TargetId) is Mode.Away)
                    throw new IOException("The target is away.");

                if (model._policy.Contains(request.TargetId) && model._assigned.TryGetValue(request.TargetId, out var id) && id == chainId)
                    model.Violate($"the chain {chainId} is closed, and {request.TargetId} gets its backups there");

                if (model._chains.TryGetValue(chainId, out var chain))
                {
                    if (chain.IsLeased)
                        throw new BackupTargetException(BackupTargetErrorKind.LeaseHeld, "Another writer holds the chain.");

                    chain.IsClosed = true;
                }
            }

            return Task.CompletedTask;
        }

        public async Task MakePassAsync(BackupTarget target, BackupTargetPass pass, CancellationToken cancellationToken)
        {
            string name = $"  [{model._owners.IndexOf(Owner)}] {pass.TargetId} through {pass.Through.Run}";
            var position = pass.Position;
            model.Note($"{name}: begins at {position.Cursor?.AsOf.Run ?? 0}, base {position.Base?.Run.Run}, {model.GetMode(pass.TargetId)}");

            using var working = Begin(pass.TargetId);

            try
            {
                await MakePassCoreAsync(pass, cancellationToken);
                model.Note($"{name}: ends at {pass.Position.Cursor?.AsOf.Run}, {pass.Position.Cursor?.ChainId}");
            }
            catch (Exception ex)
            {
                model.Note($"{name}: {ex.GetType().Name}, {ex.Message}");
                throw;
            }
        }

        private async Task MakePassCoreAsync(BackupTargetPass pass, CancellationToken cancellationToken)
        {
            var mode = model.GetMode(pass.TargetId);
            var changeSets = model.ReadChangeSets(Owner);
            await ReachAsync(mode is Mode.Hangs, mode is Mode.Away);

            Chain chain;
            bool hasCursor = pass.Position.Cursor is not null;

            if (pass.Position is { Cursor: null, Base: null })
            {
                var begun = new BackupBaseFile(Guid.NewGuid(), pass.Target.Content, pass.Through);

                // The chain is that of the target as soon as the base file is written, and not before.
                lock (model._sync)
                    model._chains.Add(begun.ChainId, new Chain(pass.TargetId, begun.ChainId, begun.Run.Run));

                using (pass.EnterGate())
                {
                }

                await pass.WriteBaseAsync(begun);
            }

            var position = pass.Position;
            var chainId = position.Cursor?.ChainId ?? position.Base?.ChainId ?? throw new OperationCanceledException();
            using var lease = Lease(chainId, out chain);

            // What the repository has on disk says which chain is that of the target, as the instance that has the repository found it. An instance that has lost
            // the repository can still finish a write that it was at, and says nothing here.
            lock (model._sync)
            {
                if (model.Owner == Owner && !pass.CancellationToken.IsCancellationRequested)
                    model._assigned[pass.TargetId] = chainId;
            }

            if (!hasCursor)
            {
                await DelayAsync();
                chain.AsOf = position.Base!.Run;

                if (mode is Mode.EndsBeforeCursor)
                    throw new IOException("The target went away.");

                await pass.WriteCursorAsync(new BackupCursorFile(chainId, pass.Target.Content, chain.AsOf.Value));
            }

            var cursor = pass.Position.Cursor ?? throw new OperationCanceledException();
            var pending = changeSets.FindAll(c => c.Header.Reference.Run > cursor.AsOf.Run && c.Header.Reference.Run <= pass.Through.Run);
            var last = cursor.AsOf;

            foreach (var (header, _) in pending)
            {
                if (header.Previous != last)
                    throw Stop($"The change set {header.Reference} does not follow {last}.");

                last = header.Reference;
            }

            if (last != pass.Through)
                throw Stop("A change set is missing or damaged.");

            if (chain.AsOf != cursor.AsOf)
            {
                if (pending.Count is 0 || chain.AsOf != pending[0].Header.Reference)
                    throw Stop($"The chain is as of {chain.AsOf} and the cursor {cursor.AsOf}.");

                pending.RemoveAt(0);
                await pass.WriteCursorAsync(cursor with { AsOf = chain.AsOf.Value });
            }

            if (pass.Position.Base is not null)
                await pass.RemoveBaseAsync();

            foreach (var (header, lines) in pending)
            {
                lock (model._sync)
                    chain.Older = chain.Copy();

                foreach (var line in lines.Where(l => l.Kind is ChangeSetLineKind.Deleted))
                    await CopyAsync(line.FileGuid);

                if (mode is Mode.EndsHalfWay)
                    throw new IOException("The target went away.");

                await DelayAsync();
                chain.AsOf = header.Reference;

                if (mode is Mode.EndsBeforeCursor)
                    throw new IOException("The target went away.");

                await DelayAsync();
                await pass.WriteCursorAsync(pass.Position.Cursor! with { AsOf = header.Reference });
            }

            // The volume of the target is set back, after the last thing that the pass finds of it.
            if (mode is Mode.SetBackAfterwards && chain.Older is { } older)
            {
                lock (model._sync)
                {
                    if (model._setBack.Add(chainId))
                        model._chains[chainId] = older.Copy();
                }
            }

            // Until the call returns it can be cancelled or not.
            async Task ReachAsync(bool hangs, bool isAway)
            {
                await DelayAsync();

                if (hangs)
                    await model.HangAsync();

                if (isAway)
                    throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");
            }

            async Task CopyAsync(Guid file)
            {
                using var fileLock = await Owner.FileLocks.LockAsync(file, RepoOwnerTestHarness.Timeout, cancellationToken);

                foreach (var group in new[] { Owner.Layout.GetGroupDirectory(file), Owner.Layout.GetRetainedGroupDirectory(file) })
                {
                    if (!group.Exists)
                        continue;

                    string content = string.Join('|', new[] { "$main.txt", "thumbnail.jpg" }
                        .Select(n => File.ReadAllText(group.CombineFile(n, PathOptions.None).PathExport)));

                    lock (model._sync)
                        chain.Files[file] = content;

                    return;
                }

                lock (model._sync)
                {
                    if (!chain.Files.ContainsKey(file) && model._firstReported[file] > chain.BaseRun &&
                        model._assigned.GetValueOrDefault(pass.TargetId) == chain.Id && !pass.CancellationToken.IsCancellationRequested)
                    {
                        model.Violate($"{pass.TargetId} was to get {file}, which is gone, in {chain}");
                    }
                }
            }
        }

        // Compares the chain as the plan's 9.3 has it. It holds the lease as the real one does.
        public async Task CheckAsync(BackupTarget target, BackupTargetRequest request, BackupChainPosition expected, CancellationToken cancellationToken)
        {
            using var working = Begin(request.TargetId);
            await DelayAsync();
            var mode = model.GetMode(request.TargetId);

            if (mode is Mode.CheckHangs)
                await model.HangAsync();

            if (mode is Mode.Away)
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");

            using var lease = Lease(expected.ChainId, out var chain);

            if (chain.AsOf is null || (chain.AsOf != expected.AsOf && chain.AsOf != expected.Next))
            {
                lock (model._sync)
                    model.Mismatches++;

                throw Stop($"The chain is as of {chain.AsOf} and not of {expected.AsOf} or {expected.Next}.");
            }

            await DelayAsync();
        }

        private static BackupTargetStoppedException Stop(string message) => new(message);

        // One instance never works on a target in two places at once. Two instances can, of which one has lost the repository: the lease is between them.
        private WorkHold Begin(string targetId)
        {
            lock (model._sync)
            {
                if (!_working.Add(targetId))
                    model.Violate($"two passes or checks were made for {targetId} at the same time");
            }

            return new WorkHold(model, _working, targetId);
        }

        private LeaseHold Lease(Guid chainId, out Chain chain)
        {
            lock (model._sync)
            {
                if (!model._chains.TryGetValue(chainId, out chain!) || chain.IsLost)
                    throw Stop("The chain is not on the target.");

                if (chain.IsClosed)
                    throw Stop("The chain is closed.");

                if (chain.IsLeased)
                    throw new BackupTargetException(BackupTargetErrorKind.LeaseHeld, "Another writer holds the chain.");

                chain.IsLeased = true;
                return new LeaseHold(model, chain);
            }
        }

        private Task DelayAsync()
        {
            int delay;

            lock (model._sync)
                delay = model._random.Next(2) is 0 ? model._random.Next(model._maxDelay + 1) : 0;

            return delay is 0 ? Task.CompletedTask : Task.Delay(delay, CancellationToken.None);
        }
    }

    private Task HangAsync()
    {
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_sync)
        {
            if (_isFinishing)
                return Task.CompletedTask;

            _hanging.Add(hanging);
        }

        return hanging.Task;
    }

    private sealed class WorkHold(ReclaimReviewModel model, HashSet<string> working, string targetId) : IDisposable
    {
        public void Dispose()
        {
            lock (model._sync)
                working.Remove(targetId);
        }
    }

    private sealed class LeaseHold(ReclaimReviewModel model, Chain chain) : IDisposable
    {
        public void Dispose()
        {
            lock (model._sync)
                chain.IsLeased = false;
        }
    }

    private sealed class Chain(string targetId, Guid id, long baseRun)
    {
        public string TargetId { get; } = targetId;

        public Guid Id { get; } = id;

        public long BaseRun { get; } = baseRun;

        public ChangeSetReference? AsOf { get; set; }

        public Dictionary<Guid, string> Files { get; private init; } = [];

        // What it was before the last change set that it got.
        public Chain? Older { get; set; }

        public bool IsClosed { get; set; }

        public bool IsLost { get; init; }

        public bool IsLeased { get; set; }

        public Chain Copy() => new(TargetId, Id, BaseRun) { AsOf = AsOf, Files = new(Files) };

        public override string ToString() => $"the chain {Id} of the base {BaseRun} as of {AsOf}";
    }
}
