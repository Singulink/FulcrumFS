using System.Collections.Concurrent;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The reclaim against a model of what each target has (the plan's 9.3): random histories of deletions, runs, targets that are behind, away, held up, stopped, taken
// away and added, chains that were set back or are others, cursors that are damaged or name something else, sessions that end, processes that stop, and runs and
// reclaims that are cut short anywhere. The model of a target copies the deleted groups of each change set that it gets, and looks for them as an apply does.
//
// Two things are held against it. A group that a reclaim destroys was copied by every target of the policy at that moment, or was deleted before the base of that
// target; until then it is there with every file. And once nothing is wrong any more, a few runs leave no deleted group, no change set and no line for one.
[PrefixTestClass]
public sealed class RepoBackupTargetsReclaimModelTests
{
    private const int Steps = 45;

    private static readonly string[] _allTargets = ["local", "offsite", "third"];

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(10)]
    public async Task NothingThatATargetNeedsIsDestroyed_AndEverythingElseIsInTheEnd(int seed)
    {
        await using var history = await History.CreateAsync(seed);

        for (int i = 0; i < Steps; i++)
            await history.StepAsync();

        await history.EndAsync();
        TestContext.WriteLine($"{history.Deleted} files deleted in {history.Sealed} change sets, {history.Destroyed} groups destroyed");
    }

    // What a target has: which change set it is as of, the run of its base, and the deleted files that it has a copy of.
    private sealed record Chain(Guid Id, long BaseRun, ChangeSetReference AsOf, HashSet<Guid> Held)
    {
        public Chain Copy() => this with { Held = [.. Held] };

        public bool HasOrNeverNeeds(Guid file, long reportedIn) => Held.Contains(file) || reportedIn <= BaseRun;
    }

    private sealed class Target
    {
        // What is on the target now, and what was there before something was done to it.
        public Chain? Chain { get; set; }

        public Chain? Good { get; set; }

        // An earlier state of it, as a snapshot of its volume has it.
        public Chain? Snapshot { get; set; }

        // Whether it was added while a reclaim was inside the gate, perhaps, which then finishes the one group that it is at. The target needs nothing that was
        // deleted before its base.
        public bool MayMissOne { get; set; }

        public bool IsAway { get; set; }

        // Ends its next pass after so many change sets, before it writes the cursor for the last of them.
        public int? EndsAfter { get; set; }

        public ScriptedBackupTargetWork.HeldPass? Held { get; set; }

        // The cursor as it was before something was done to it.
        public byte[]? Cursor { get; set; }
    }

    private sealed class History : IAsyncDisposable
    {
        private readonly Lock _sync = new();
        private readonly Random _random;
        private readonly int _seed;
        private readonly List<string> _log = [];
        private readonly Dictionary<string, Target> _targets = _allTargets.ToDictionary(t => t, _ => new Target());
        private readonly ConcurrentQueue<string> _violations = new();

        private readonly HashSet<Guid> _deleted = [];
        private readonly HashSet<Guid> _destroyed = [];
        private readonly Dictionary<Guid, long> _reported = [];
        private readonly ConcurrentDictionary<Guid, bool> _stuck = [];
        private readonly ConcurrentDictionary<Guid, bool> _heldRetained = [];

        private ReclaimTestHarness _h = null!;
        private HashSet<string> _policy = ["local", "offsite"];
        private RepoHousekeepingStep? _runEndsAt;
        private int _reclaimEndsAfter = int.MaxValue;

        private History(int seed)
        {
            _seed = seed;
            _random = new Random(seed);
        }

        public int Deleted => _deleted.Count;

        public int Destroyed => _destroyed.Count;

        public int Sealed { get; private set; }

        public static async Task<History> CreateAsync(int seed)
        {
            var history = new History(seed);
            history._h = await ReclaimTestHarness.OpenAsync("local", "offsite");
            history.SetHooks();

            return history;
        }

        public async Task StepAsync()
        {
            int kind = _random.Next(100);

            if (kind < 28)
                await DeleteAsync();
            else if (kind < 58)
                await RunAsync();
            else if (kind < 63)
                Toggle("away", t => t.IsAway = !t.IsAway);
            else if (kind < 68)
                Toggle("hold", Hold);
            else if (kind < 73)
                Toggle("cut short", t => t.EndsAfter = _random.Next(3));
            else if (kind < 78)
                await ChangeChainAsync();
            else if (kind < 83)
                ChangeHolds();
            else if (kind < 86)
                await LoseSessionAsync();
            else if (kind < 90)
                await RestartAsync();
            else if (kind < 93)
                Note($"the next run ends at {_runEndsAt = PickStep()}");
            else if (kind < 96)
                Note($"the next reclaim ends after {_reclaimEndsAfter = _random.Next(6)}");
            else
                await ChangePolicyAsync();

            await CheckAsync();
        }

        // Nothing is wrong any more, and everything goes in a few runs.
        public async Task EndAsync()
        {
            _runEndsAt = null;
            _reclaimEndsAfter = int.MaxValue;
            _stuck.Clear();
            _heldRetained.Clear();

            foreach (var target in _targets.Values)
            {
                target.IsAway = false;
                target.EndsAfter = null;
                target.Held?.Release();
                target.Held = null;
            }

            await _h.SettleAsync();

            foreach (var target in _targets.Values)
            {
                lock (_sync)
                {
                    target.Chain = target.Good ?? target.Chain;
                    target.Good = null;
                }
            }

            await ReopenAsync(MendCursors);

            for (int run = 0; run < 4; run++)
                (await _h.RunAndSettleAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed, Describe());

            // One that cuts, for the lines of the deletions that were stuck.
            await _h.Run.CommittedAsync(adds: 1);
            await _h.RunAndSettleAsync();
            await _h.RunAndSettleAsync();
            await CheckAsync();

            _h.RetainedGroups.ShouldBeEmpty(Describe());
            _h.ChangeSets.ShouldBeEmpty(Describe());
            _h.ReportedDeletions.ShouldBeEmpty(Describe());
            _h.TempEntries.ShouldBeEmpty(Describe());
            _destroyed.ShouldBe(_deleted, ignoreOrder: true, Describe());
            _h.Targets.IsWorkDue.ShouldBeFalse(Describe());
        }

        public ValueTask DisposeAsync() => _h.DisposeAsync();

        // Steps

        private async Task DeleteAsync()
        {
            var files = _h.CreateFiles(_random.Next(1, 4));

            if (_random.Next(4) is 0)
                _stuck[files[0]] = true;

            lock (_sync)
                _deleted.UnionWith(files);

            Note($"delete {files.Length}, {_stuck.Count} stuck");
            await _h.Run.CommittedAsync(adds: _random.Next(2), files);
        }

        private async Task RunAsync()
        {
            bool settles = _random.Next(3) > 0;
            Note(settles ? "run" : "run, and go on");
            await _h.RunAsync();

            if (settles)
                await SettleAsync();
        }

        private void Toggle(string what, Action<Target> change)
        {
            string id = Pick(_policy);
            Note($"{what}: {id}");
            change(_targets[id]);
        }

        private void Hold(Target target)
        {
            if (target.Held is { } held)
            {
                held.Release();
                target.Held = null;
            }
            else
            {
                target.Held = _h.Work.HoldNext(_targets.Single(t => t.Value == target).Key);
            }
        }

        // An operator or a fault does something to what is on a target, or puts it right again. Nothing works on the target then.
        private async Task ChangeChainAsync()
        {
            await SettleAsync();
            string id = Pick(_policy);
            var target = _targets[id];

            // One that waits for a pass that is held up can have looked at the chain already.
            if (_h.Targets.IsReclaiming)
                return;

            lock (_sync)
            {
                if (target.Held is { IsEntered: true } || target.Chain is not { } chain)
                    return;

                if (target.Good is { } good)
                {
                    Note($"{id} is as it was");
                    (target.Chain, target.Good) = (good, null);
                }
                else if (target.Snapshot is null || target.Snapshot.Id != chain.Id || !(target.Snapshot.AsOf.Run < _h.Backup.StatusOf(id).AppliedThroughRun))
                {
                    // One that is set back no further than to its cursor is in order, and would go on from there.
                    Note($"snapshot of {id} at {chain.AsOf.Run}");
                    target.Snapshot = chain.Copy();
                }
                else if (_random.Next(3) is 0)
                {
                    Note($"{id} has another chain");
                    (target.Good, target.Chain) = (chain, chain.Copy() with { Id = Guid.NewGuid() });
                }
                else
                {
                    Note($"{id} set back from {chain.AsOf.Run} to {target.Snapshot.AsOf.Run}");
                    (target.Good, target.Chain) = (chain, target.Snapshot.Copy());
                }
            }
        }

        private void ChangeHolds()
        {
            if (_random.Next(2) is 0)
            {
                Note("nothing is held any more");
                _stuck.Clear();
                _heldRetained.Clear();
            }
            else if (_h.RetainedGroups is { Count: > 0 } retained)
            {
                Note("a retained group is held");
                _heldRetained[Pick(retained)] = true;
            }
        }

        private async Task LoseSessionAsync()
        {
            Note("the session ends");
            await _h.Run.LoseAndRetakeLockAsync();
        }

        private async Task RestartAsync()
        {
            int what = _random.Next(4);

            await ReopenAsync(() =>
            {
                MendCursors();
                string id = Pick(_policy);
                var file = _h.Layout.Backup.GetCursorFile(id);

                if (what > 1 || !file.Exists)
                    return;

                byte[] content = File.ReadAllBytes(file.PathExport);
                _targets[id].Cursor = content;
                Note(what is 0 ? $"the cursor of {id} is damaged" : $"the cursor of {id} names another change set");
                var cursor = BackupCursorFile.Parse(content).File.ShouldNotBeNull();

                File.WriteAllBytes(
                    file.PathExport,
                    what is 0 ? content[..^12] : (cursor with { AsOf = new ChangeSetReference(cursor.AsOf.Run, Guid.NewGuid()) }).GetContent());
            });
        }

        private async Task ReopenAsync(Action whileClosed)
        {
            Note("restart");
            await _h.RestartAsync(whileClosed);
            SetHooks();
        }

        private void MendCursors()
        {
            foreach (var (id, target) in _targets)
            {
                if (target.Cursor is { } content)
                    File.WriteAllBytes(_h.Layout.Backup.GetCursorFile(id).PathExport, content);

                target.Cursor = null;
            }
        }

        // As the removal of a target is to do it: the policy first, and then the files of the target. One that is added again starts a new chain.
        private async Task ChangePolicyAsync()
        {
            string id = Pick(_allTargets);
            var target = _targets[id];

            if (!_policy.Contains(id))
            {
                Note($"add {id}");
                target.MayMissOne = _h.Targets.IsReclaiming;
                await _h.Backup.ChangeTargetsAsync([.. _policy, id]);

                lock (_sync)
                    _policy = [.. _policy, id];
            }
            else if (_policy.Count > 1)
            {
                Note($"remove {id}");

                lock (_sync)
                    _policy = [.. _policy.Where(t => t != id)];

                await _h.Backup.ChangeTargetsAsync([.. _policy]);
                _h.Layout.Backup.GetCursorFile(id).Delete();
                _h.Layout.Backup.GetBaseFile(id).Delete();

                lock (_sync)
                    (target.Chain, target.Good, target.Snapshot, target.Cursor) = (null, null, null, null);
            }

            // The policy file is what the next session goes by.
            BackupKeyFile.Write(_h.Layout.Backup.PolicyFile, new BackupPolicyFile(_h.Owner.BackupPolicy!).GetContent());
        }

        // What a target does

        private async Task ApplyAsync(Target target, BackupTargetPass pass)
        {
            if (target.IsAway)
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");

            if (pass.StartsBase && pass.Position.HasNoChain)
            {
                var file = new BackupBaseFile(Guid.NewGuid(), pass.Target.Content, pass.Through);
                await pass.WriteBaseAsync(file);
            }

            if (pass.Position.Cursor is null)
            {
                var begun = pass.Position.Base.ShouldNotBeNull();

                Change(() => target.Chain = new Chain(begun.ChainId, begun.Run.Run, begun.Run, []));

                await pass.WriteCursorAsync(new BackupCursorFile(begun.ChainId, pass.Target.Content, begun.Run));
            }

            if (pass.Position.Base is not null)
                await pass.RemoveBaseAsync();

            var cursor = pass.Position.Cursor.ShouldNotBeNull();
            var changeSets = new SealedChangeSets(_h.Layout).All.Where(c => c.Header.Reference.Run > cursor.AsOf.Run && c.Header.Reference.Run <= pass.Through.Run).ToList();
            Match(target, cursor.ChainId, cursor.AsOf, changeSets is [var first, ..] ? first.Header.Reference : null);
            int applied = 0;

            foreach (var changeSet in changeSets)
            {
                // As an apply finds it whose chain is one change set ahead of a cursor that something was done to.
                if (changeSet.Header.Previous != cursor.AsOf && target.Cursor is not null)
                    throw new BackupTargetStoppedException("The change set does not follow the cursor.");

                if (changeSet.Header.Previous != cursor.AsOf)
                    _violations.Enqueue($"the change set after {cursor.AsOf.Run} is gone, and {pass.TargetId} lacks it");

                foreach (var line in changeSet.Lines.Where(l => l.Kind is ChangeSetLineKind.Deleted))
                    Copy(target, pass, line.FileGuid, changeSet.Header.Reference);

                Change(() => target.Chain = target.Chain! with { AsOf = changeSet.Header.Reference });

                if (target.EndsAfter == applied++)
                {
                    target.EndsAfter = null;
                    throw new IOException("Cut short after the commit on the target.");
                }

                await pass.WriteCursorAsync(cursor = cursor with { AsOf = changeSet.Header.Reference });
            }

            if (cursor.AsOf != pass.Through)
                _violations.Enqueue($"the change sets up to {pass.Through.Run} are gone, and {pass.TargetId} has only those up to {cursor.AsOf.Run}");

            // Another pass may work on the chain already, of the next session, or of another process where this one was closed.
            void Change(Action change)
            {
                lock (_sync)
                {
                    pass.CancellationToken.ThrowIfCancellationRequested();
                    change();
                }
            }
        }

        // As an apply: the group is copied under the lock of the file, unless it is in neither tree, and then the chain has to have it.
        private void Copy(Target target, BackupTargetPass pass, Guid file, ChangeSetReference changeSet)
        {
            string id = pass.TargetId;
            using var fileLock = _h.Owner.FileLocks.Lock(file);
            pass.CancellationToken.ThrowIfCancellationRequested();
            bool isWhole = _h.IsWhole(file);

            if (!isWhole && _h.WhereIs(file) is not "gone")
                _violations.Enqueue($"{id} finds a part of the group of {file} at {changeSet.Run}");

            lock (_sync)
            {
                pass.CancellationToken.ThrowIfCancellationRequested();

                if (isWhole)
                    target.Chain!.Held.Add(file);
                else if (!target.Chain!.HasOrNeverNeeds(file, _reported[file]))
                    _violations.Enqueue($"{id} needs the group of {file} at {changeSet.Run}, and it is gone");
            }
        }

        private void Match(Target target, Guid chainId, ChangeSetReference asOf, ChangeSetReference? next)
        {
            lock (_sync)
            {
                if (target.Chain is not { } chain || chain.Id != chainId || (chain.AsOf != asOf && chain.AsOf != next))
                    throw new BackupTargetStoppedException("The chain does not match the cursor.");
            }
        }

        private void SetHooks()
        {
            foreach (var (id, target) in _targets)
                _h.Work.Script(id, pass => ApplyAsync(target, pass));

            _h.Work.ChainCheck = (id, expected, _) =>
            {
                if (_targets[id].IsAway)
                    throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");

                Match(_targets[id], expected.ChainId, expected.AsOf, expected.Next);
                return Task.CompletedTask;
            };

            _h.Owner.Groups.MovingHook = file => ThrowIfHeld(_stuck, file);

            _h.Owner.Groups.MovingRetainedHook = file =>
            {
                CountReclaimPoint();
                ThrowIfHeld(_heldRetained, file);
            };

            _h.Targets.ReclaimHook = (step, file) =>
            {
                if (step is BackupReclaimStep.GroupMoved)
                    NoteDestroyed(file);

                CountReclaimPoint();
            };

            _h.Run.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ChangeSetCommitted)
                    NoteSealed();

                if (step == _runEndsAt)
                {
                    _runEndsAt = null;
                    throw new SimulatedCrashException();
                }
            };

            void CountReclaimPoint()
            {
                if (Interlocked.Decrement(ref _reclaimEndsAfter) >= 0)
                    return;

                _reclaimEndsAfter = int.MaxValue;
                throw new SimulatedCrashException();
            }

            static void ThrowIfHeld(ConcurrentDictionary<Guid, bool> held, Guid file)
            {
                if (held.ContainsKey(file))
                    throw new IOException("Something holds a file of the group open.");
            }
        }

        private void NoteSealed()
        {
            var newest = new SealedChangeSets(_h.Layout).All[^1];

            lock (_sync)
            {
                Sealed++;

                foreach (var line in newest.Lines.Where(l => l.Kind is ChangeSetLineKind.Deleted))
                    _reported.TryAdd(line.FileGuid, newest.Header.Reference.Run);
            }
        }

        // The group has just left the retained directory. Inside the gate, so the policy and the targets are as they were when that was decided.
        private void NoteDestroyed(Guid file)
        {
            lock (_sync)
            {
                if (!_destroyed.Add(file))
                    _violations.Enqueue($"{file} was destroyed twice");

                foreach (string id in _policy)
                {
                    if (_targets[id] is { Chain: null, MayMissOne: true } added)
                        added.MayMissOne = false;
                    else if (!_reported.TryGetValue(file, out long reportedIn) || _targets[id].Chain?.HasOrNeverNeeds(file, reportedIn) is not true)
                        _violations.Enqueue($"{file} was destroyed, and {id} does not have it");
                }
            }
        }

        // Checks

        private async Task CheckAsync()
        {
            List<Guid> missing;

            lock (_sync)
                missing = [.. _deleted.Except(_destroyed)];

            missing.RemoveAll(_h.IsWhole);

            if (missing.Count > 0)
            {
                // A reclaim has moved them since, and has noted that by the time that it is seen to have ended.
                await RepoOwnerTestHarness.WaitUntilAsync(() =>
                {
                    bool isReclaiming = _h.Targets.IsReclaiming;

                    lock (_sync)
                        missing.RemoveAll(_destroyed.Contains);

                    return missing.Count is 0 || !isReclaiming;
                });

                foreach (var file in missing)
                    _violations.Enqueue($"{file} is not there any more, and no reclaim has destroyed it as a whole");
            }

            _violations.ShouldBeEmpty(Describe());
        }

        // Waits for everything that is under way but for the passes that are held up, and a reclaim that waits for one of those.
        private Task SettleAsync() => RepoOwnerTestHarness.WaitUntilAsync(() => IsQuiet() && (!_h.Targets.IsReclaiming || IsHeldUp()) && IsQuiet());

        private bool IsHeldUp() => !_h.Targets.IsCheckingChain && _policy.Any(id => _targets[id].Held is { IsEntered: true });

        private bool IsQuiet() => _h.Targets.GetStatuses().All(
            s => s.State is not (BackupTargetState.ApplyRunning or BackupTargetState.BaseRunning) || _targets[s.TargetId].Held is { IsEntered: true });

        private T Pick<T>(IEnumerable<T> values)
        {
            var list = values.Order().ToList();
            return list[_random.Next(list.Count)];
        }

        private RepoHousekeepingStep PickStep()
        {
            var steps = Enum.GetValues<RepoHousekeepingStep>();
            return steps[_random.Next(steps.Length)];
        }

        private void Note(string step) => _log.Add(step);

        private string Describe() => $"seed {_seed}: {string.Join("; ", _log)}";
    }
}
