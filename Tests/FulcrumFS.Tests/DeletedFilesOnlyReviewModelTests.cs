using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// A target of all files and one of deleted files only beside each other, with everything that the two models of slice X1 have apart: transactions that stay
// unresolved, are lost, commit late or are rolled back after a report, runs that fail at any step, groups that cannot be moved, sessions that end inside a call,
// targets that are away for many runs, faults and lost answers of either target, chains that are begun again, and the reclaim, which destroys what both have.
//
// What has to hold for the chain of deleted files only is written here from the plan (9.3, 10.3, 10.12 and section 11), and not taken from the author's models.
[PrefixTestClass]
public sealed class DeletedFilesOnlyReviewModelTests
{
    private const string FullId = "full";
    private const string BinId = "bin";

    public required TestContext TestContext { get; set; }

    // The number of histories can be set, for a longer search by hand.
    private static int Histories => GetNumber("REVIEW_X1_HISTORIES", 24);

    private static int FirstSeed => GetNumber("REVIEW_X1_SEED", 1);

    private static int GetNumber(string name, int otherwise)
    {
        return int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : otherwise;
    }

    [TestMethod]
    public async Task EachChainHasWhatItIsTo_AndNothingIsDestroyedThatOneOfThemLacks()
    {
        var totals = new Totals();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int made = 0;

        for (int seed = FirstSeed; seed < FirstSeed + Histories && watch.Elapsed < TimeSpan.FromMinutes(9); seed++)
        {
            await using var model = await Model.CreateAsync(seed, totals);

            try
            {
                await model.PlayAsync();
            }
            catch (Exception ex)
            {
                throw new ShouldAssertException($"seed {seed}: {ex}\n{string.Join('\n', model.Log.TakeLast(150))}");
            }

            made++;
        }

        TestContext.WriteLine($"{made} histories in {watch.Elapsed.TotalSeconds:F0} s: {totals}");
        totals.Spans.ShouldBeGreaterThan(made);
        totals.Destroyed.ShouldBeGreaterThan(made);
        totals.KeptForOne.ShouldBeGreaterThan(made / 2);
        totals.Unresolved.ShouldBeGreaterThan(made);
    }

    private sealed class Totals
    {
        public int Operations;
        public int DuringAPass;
        public int Runs;
        public int FailedRuns;
        public int Faults;
        public int SessionEnds;
        public int Restarts;
        public int Chains;
        public int Destroyed;
        public int KeptForOne;
        public long Checks;
        public long Spans;
        public long Files;
        public long Unresolved;
        public long SettledBeforeTheBase;
        public long NeverThere;

        public override string ToString()
        {
            return $"{Operations} operations, {DuringAPass} inside a pass; {Runs} runs, {FailedRuns} failed; {Faults} faults; {SessionEnds} sessions ended inside " +
                $"a call, {Restarts} between passes; {Chains} chains; {Destroyed} groups destroyed, {KeptForOne} states with a group kept for one target alone; " +
                $"{Checks} states checked with {Spans} spans, {Files} referenced files and {Unresolved} unresolved ones in them; " +
                $"{SettledBeforeTheBase} unresolved at the end of the span and settled when the base read the journal; " +
                $"{NeverThere} live by a D after the span although the database never referenced them up to its end.";
        }
    }

    private enum State
    {
        Open,
        Staged,
        Lost,

        // The session of the transaction has ended after it was staged: nobody can commit it in the repository, and its database commit may land all the same.
        Abandoned,
    }

    private sealed class Tx(JournalTransaction journal)
    {
        public JournalTransaction Journal => journal;

        public List<Guid> Adds { get; } = [];

        public List<Guid> Deletes { get; } = [];

        public State State { get; set; }

        public bool HasLanded { get; set; }

        public bool CanLand { get; set; } = true;
    }

    // When the database came to reference a file and when it ceased to, on the one clock of the model.
    private sealed class Row
    {
        public long? From { get; set; }

        public long? Until { get; set; }

        public Tx? DeletedBy { get; set; }

        // The content of the variant that a reader has to get, or null for none.
        public string? Variant { get; set; }
    }

    private sealed class Model(int seed, Totals totals) : IAsyncDisposable
    {
        private static readonly BackupPolicyTarget[] _policyTargets = [new(FullId), new(BinId) { Content = BackupTargetContent.DeletedFilesOnly }];

        private readonly RepoOwnerTestHarness _owners = new();
        private readonly TestFileResolver _resolver = new();
        private readonly Random _random = new(seed);

        private readonly Dictionary<string, FakeBackupTarget> _targets = new[] { FullId, BinId }.ToDictionary(id => id, id => new FakeBackupTarget(seed + id.Length)
        {
            Visibility = (FakeBackupVisibility)(seed % 3),
            PageLength = 1 + (seed % 5),
            RepeatsPuts = seed % 7 is 0,
        });

        private readonly HashSet<string> _away = [FullId, BinId];
        private readonly Dictionary<Guid, Row> _rows = [];
        private readonly List<Tx> _transactions = [];
        private readonly SortedDictionary<long, (long Note, long Cut)> _runs = [];

        // What each change set says of each file.
        private readonly SortedDictionary<long, Dictionary<Guid, ChangeSetLineKind>> _lines = [];

        // The first and the last run that reported the deletion of a file. The reclaim, which goes beside everything else, reads it.
        private readonly ConcurrentDictionary<Guid, (long First, long Last)> _reported = [];
        private readonly ConcurrentQueue<string> _violations = new();

        // Only one flow does things at a time: that of the test, or that of a call to one of the targets, which its pass waits for.
        private readonly SemaphoreSlim _flow = new(1);

        // The files whose outcome the journal has, by the answer of the resolver or the end of their transaction; and these with the newest run that was sealed,
        // when the base of the chain of deleted files only last read the journal.
        private readonly HashSet<Guid> _settled = [];
        private (long Sealed, HashSet<Guid> Settled) _atBase = (0, []);

        private RepoHousekeepingTestHarness _housekeeping = null!;
        private RepoVariants _variants = null!;
        private long _clock;
        private long _note;
        private long _cut;
        private long _sealing;
        private int _failIn;
        private int _budget;
        private string _checked = string.Empty;

        public List<string> Log { get; } = [];

        private RepoOwner Owner => _housekeeping.Owner;

        private JournalEngine Journal => Owner.Journal;

        private RepoLayout Layout => _owners.Layout;

        public static async Task<Model> CreateAsync(int seed, Totals totals)
        {
            var model = new Model(seed, totals);
            model._resolver.Answer = f =>
            {
                model._settled.Add(f);
                return model.IsReferenced(f) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
            };

            await model._owners.CreateRepositoryAsync();
            model._owners.AttachPolicyOnDisk(Policy with { Targets = [.. _policyTargets] });
            model.Layout.Backup.ChangesDirectory.Create();
            model.Layout.Backup.TargetsDirectory.Create();
            await model.OpenAsync();

            return model;
        }

        public async Task PlayAsync()
        {
            foreach (var (id, target) in _targets)
                target.Calling = call => CallAsync(id, call);

            for (int i = 0; i < 5; i++)
                await AddAndCommitAsync();

            for (int i = _random.Next(20); i > 0; i--)
                await StepAsync();

            // One of the two is there first, now and then.
            _away.Clear();

            if (_random.Next(2) is 0)
                _away.Add(_random.Next(3) is 0 ? FullId : BinId);

            totals.Chains += 2;

            for (int part = 0; part < 3; part++)
            {
                _budget = _random.Next(10, 35);

                for (int pass = 0; pass < 6; pass++)
                {
                    await RunAsync();
                    await WaitForPassesAsync();
                    await DoAsync(() =>
                    {
                        CheckBin();
                        return Task.CompletedTask;
                    });

                    if (_random.Next(5) is 0)
                    {
                        await RestartAsync();
                    }
                    else
                    {
                        await DoAsync(async () =>
                        {
                            for (int i = _random.Next(4); i > 0; i--)
                                await StepAsync();
                        });

                        await WaitForPassesAsync();
                    }

                    if (_random.Next(4) is 0)
                    {
                        string id = _random.Next(3) is 0 ? FullId : BinId;

                        if (!_away.Remove(id))
                            _away.Add(id);

                        Log.Add($"away: {string.Join(' ', _away)}");
                    }
                }

                // A chain is begun again, now and then, which has nothing of what was deleted before.
                if (part is 1 && _random.Next(2) is 0)
                {
                    string id = _random.Next(3) is 0 ? FullId : BinId;
                    totals.Chains++;
                    await _housekeeping.DisposeAsync();
                    Layout.Backup.GetCursorFile(id).TryDelete();
                    Layout.Backup.GetBaseFile(id).TryDelete();
                    Log.Add($"a new chain for {id}");
                    await OpenAsync();
                }
            }

            await SettleAsync();
        }

        private async Task DoAsync(Func<Task> action)
        {
            await _flow.WaitAsync();

            try
            {
                await action();
            }
            finally
            {
                _flow.Release();
            }
        }

        // --- The repository ---

        private async Task OpenAsync()
        {
            foreach (var tx in _transactions.ToList())
                Abandon(tx);

            var work = new LateWork();
            var services = new FileRepoBackupServices(BackupTargetProvider.Create((request, _) => new(_targets[request.TargetId])), null);
            var owner = _owners.NewOwner(resolver: _resolver, backupServices: services, backupTargetWork: work);
            work.Work = new BackupTargetWork(owner, _owners.Time) { MaxBatchGroups = 1 + (seed % 4) };
            await owner.OpenAsync(create: false);
            owner.BaseJournalReadingHook = () =>
            {
                if (PositionOf(BinId).Cursor is null)
                    _atBase = (_lines.Count is 0 ? 0 : _lines.Keys.Last(), [.. _settled]);
            };

            _housekeeping = RepoHousekeepingTestHarness.Over(_owners, owner);
            _variants = new RepoVariants(owner);

            owner.BackupTargets.ReclaimHook = (step, file) =>
            {
                if (step is BackupReclaimStep.GroupMoved)
                    CheckDestroyed(file);
            };

            owner.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.StagedNoted)
                {
                    _note = ++_clock;
                    _owners.Time.Advance(TimeSpan.FromSeconds(6));
                }
            };

            _housekeeping.Run.StepHook = (step, name) =>
            {
                if (step is RepoHousekeepingStep.Cut)
                    _cut = ++_clock;
                else if (step is RepoHousekeepingStep.ChangeSetWriting)
                    _sealing = long.Parse(name!.Split('.')[0], CultureInfo.InvariantCulture);
                else if (step is RepoHousekeepingStep.ChangeSetMoved)
                    NoteSealed();

                if (_failIn > 0 && --_failIn is 0)
                {
                    Log.Add($"  fails at {step}");
                    throw new IOException($"The run fails at {step}.");
                }
            };
        }

        private void NoteSealed()
        {
            _runs.Add(_sealing, (_note, _cut));
            var lines = _lines[_sealing] = [];

            foreach (var line in BackupChangedFile.ReadAll(Layout.Backup.GetChangeSetFile(_sealing)))
            {
                if (line.Kind is { } kind)
                    lines.Add(line.FileGuid, kind);

                if (line.Kind is ChangeSetLineKind.Deleted)
                    _reported.AddOrUpdate(line.FileGuid, (_sealing, _sealing), (_, r) => (r.First, _sealing));
            }

            Log.Add($"  sealed {_sealing}: {string.Join(' ', lines.Select(l => $"{(char)l.Value}:{l.Key}"))}");
        }

        private void Abandon(Tx tx)
        {
            if (tx.State is State.Open)
                Remove(tx);
            else
                tx.State = State.Abandoned;
        }

        private void Remove(Tx tx)
        {
            _transactions.Remove(tx);

            foreach (var file in tx.Deletes.Where(f => _rows[f].DeletedBy == tx))
                _rows[file].DeletedBy = null;
        }

        private async Task RestartAsync()
        {
            totals.Restarts++;
            Log.Add("restart");
            await _housekeeping.DisposeAsync();
            await OpenAsync();
        }

        private async Task RunAsync(bool fails = false)
        {
            totals.Runs++;

            if (fails)
                _failIn = _random.Next(1, 42);

            var result = await _housekeeping.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.LongTimeout);

            if (fails)
            {
                totals.FailedRuns += _failIn is 0 ? 1 : 0;
                _failIn = 0;
            }

            Log.Add($"run {result.Outcome}, sealed {result.SealedRun}");

            // Some of the failures end the session.
            if (!Owner.IsLockHeld)
                await StartSessionAsync();
        }

        private async Task StartSessionAsync()
        {
            foreach (var tx in _transactions.ToList())
                Abandon(tx);

            await Owner.EnsureLockAsync();
        }

        private async Task WaitForPassesAsync()
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => IsQuiet() && !Owner.BackupTargets.IsReclaiming && IsQuiet(), RepoOwnerTestHarness.LongTimeout);
            _violations.ShouldBeEmpty();

            foreach (var status in Owner.BackupTargets.GetStatuses())
                status.State.ShouldNotBe(BackupTargetState.Stopped, $"{status.TargetId}: {status.Failure}");

            bool IsQuiet() => _flow.CurrentCount is 1 && !Owner.BackupTargets.IsCheckingChain &&
                Owner.BackupTargets.GetStatuses().All(s => s.State is not (BackupTargetState.BaseRunning or BackupTargetState.ApplyRunning));
        }

        private bool IsReferenced(Guid file) => _rows.TryGetValue(file, out var row) && row is { From: not null, Until: null };

        private async Task<Tx> BeginAsync(int adds, int deletes)
        {
            var tx = new Tx(Journal.Begin());

            for (int i = 0; i < adds; i++)
            {
                var file = await RepoOwnerTestHarness.AddAsync(Owner, tx.Journal);
                tx.Adds.Add(file);
                _rows.Add(file, new Row());
            }

            // Also files whose own transaction the repository does not know as committed yet.
            var candidates = _rows.Where(r => IsReferenced(r.Key) && r.Value.DeletedBy is null).Select(r => r.Key).Order().ToArray();
            _random.Shuffle(candidates);

            foreach (var file in candidates.Length > 2 ? candidates.Take(deletes) : [])
            {
                Journal.Delete(tx.Journal, file).ShouldBe(JournalDeleteResult.Recorded);
                tx.Deletes.Add(file);
                _rows[file].DeletedBy = tx;
            }

            _transactions.Add(tx);
            _settled.ExceptWith(tx.Deletes);
            Log.Add($"begin +{string.Join('+', tx.Adds)} -{string.Join('-', tx.Deletes)}");

            return tx;
        }

        private async Task StageAsync(Tx tx)
        {
            (await Journal.StageAndBeginAttemptAsync(tx.Journal)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            tx.State = State.Staged;
            Log.Add($"stage {Name(tx)}");
        }

        private void Land(Tx tx)
        {
            long now = ++_clock;
            tx.HasLanded = true;

            foreach (var file in tx.Adds)
                _rows[file].From = now;

            foreach (var file in tx.Deletes)
                _rows[file].Until = now;

            Log.Add($"land {Name(tx)} at {now}");
        }

        private async Task CommitAsync(Tx tx)
        {
            Log.Add($"commit {Name(tx)}");

            if (tx.State is not State.Abandoned)
            {
                await Journal.CommitAsync(tx.Journal);
                _settled.UnionWith([.. tx.Adds, .. tx.Deletes]);
            }

            Remove(tx);
        }

        private async Task RollBackAsync(Tx tx, bool isCertain)
        {
            Log.Add($"roll back {Name(tx)}, {(isCertain ? "certain" : "uncertain")}");
            await Journal.RollbackAsync(tx.Journal, callerKnowsNotCommitted: isCertain);

            if (isCertain)
            {
                Remove(tx);
                _settled.UnionWith([.. tx.Adds, .. tx.Deletes]);
            }
            else
            {
                tx.State = State.Lost;
            }
        }

        private async Task AddAndCommitAsync()
        {
            var tx = await BeginAsync(1, 0);
            await StageAsync(tx);
            Land(tx);
            await CommitAsync(tx);
        }

        private async Task StepAsync()
        {
            totals.Operations++;
            var tx = _transactions.Count > 0 ? _transactions[_random.Next(_transactions.Count)] : null;

            switch (_random.Next(20))
            {
                case 0 or 1:
                    await BeginAsync(_random.Next(3), _random.Next(3));
                    break;
                case 2:
                    // Added and deleted between two runs, now and then.
                    await AddAndCommitAsync();

                    if (_random.Next(3) is 0)
                        await DeleteAsync(_rows.Keys.Last());

                    break;
                case 3 or 4:
                    await DeleteAsync(null);
                    break;
                case 5 or 6 or 7 or 8 or 9 or 10 when tx is not null:
                    await AdvanceAsync(tx);
                    break;
                case 11 or 12:
                    await ChangeVariantAsync();
                    break;
                case 13 when _random.Next(3) is 0:
                    PassTime();
                    break;
                case 14 or 15:
                    await RunAsync(fails: true);
                    break;
                case 16 or 17:
                    Owner.Groups.MovingHook = _ =>
                    {
                        if (_random.Next(2) is 0)
                            throw new IOException("Held open.");
                    };

                    await RunAsync(fails: _random.Next(2) is 0);
                    Owner.Groups.MovingHook = null;
                    break;
                default:
                    await RunAsync();
                    break;
            }
        }

        private async Task DeleteAsync(Guid? file)
        {
            var deletion = await BeginAsync(0, file is null ? 1 : 0);

            if (file is { } one)
            {
                Journal.Delete(deletion.Journal, one).ShouldBe(JournalDeleteResult.Recorded);
                deletion.Deletes.Add(one);
                _rows[one].DeletedBy = deletion;
            }

            await StageAsync(deletion);
            Land(deletion);
            await CommitAsync(deletion);
        }

        private async Task AdvanceAsync(Tx tx)
        {
            if (tx.State is State.Open)
            {
                if (_random.Next(5) is 0)
                    await RollBackAsync(tx, isCertain: true);
                else
                    await StageAsync(tx);
            }
            else if (tx is { HasLanded: false, CanLand: true } && _random.Next(2) is 0)
            {
                Land(tx);
            }
            else if (tx.HasLanded)
            {
                if (tx.State is State.Staged && _random.Next(3) is 0)
                    await RollBackAsync(tx, isCertain: false);
                else
                    await CommitAsync(tx);
            }
            else if (tx.State is State.Staged)
            {
                await RollBackAsync(tx, isCertain: _random.Next(2) is 0);
            }
        }

        // The longest database commit is over: what has not landed never will, and lost files can be resolved.
        private void PassTime()
        {
            foreach (var tx in _transactions.ToList())
            {
                tx.CanLand = false;

                if (tx.State is State.Lost or State.Abandoned && !tx.HasLanded)
                    Remove(tx);
            }

            _owners.Time.Advance(TimeSpan.FromMinutes(31));
            Log.Add("31 minutes");
        }

        private async Task ChangeVariantAsync()
        {
            // Of a file that the repository has as committed.
            var files = _rows.Where(r => IsReferenced(r.Key) && r.Value.DeletedBy is null && _transactions.TrueForAll(t => !t.Adds.Contains(r.Key)))
                .Select(r => r.Key).Order().ToArray();

            if (files.Length is 0)
                return;

            var file = files[_random.Next(files.Length)];

            if (_random.Next(4) is 0)
            {
                await _variants.RetireAsync(new FileId(file), ["thumb"]);
                _rows[file].Variant = null;
            }
            else
            {
                // Always one byte, so that nothing but a V line tells one from another at the same generation.
                string content = _random.Next(10).ToString(CultureInfo.InvariantCulture);
                await _variants.ReplaceAsync(new FileId(file), "thumb", null, RepoVariantsTestHarness.Data(content));
                _rows[file].Variant = content;
            }

            Log.Add($"variant {_rows[file].Variant} of {file}");
        }

        // --- The targets ---

        private async Task CallAsync(string id, FakeBackupCall call)
        {
            // The look of a reclaim at the chain comes in a flow of its own.
            if (Owner.BackupTargets.IsCheckingChain)
                return;

            if (_away.Contains(id))
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "Away.");

            // What a run or a step asks for that something else waits for, and what comes while another flow does things.
            if (call.Operation is FakeBackupOperation.ListChains or FakeBackupOperation.OpenReader || !_flow.Wait(0))
                return;

            try
            {
                CheckBin();

                if (_budget is 0)
                    return;

                for (int i = _random.Next(3); i > 0 && _budget > 0; i--)
                {
                    _budget--;
                    totals.DuringAPass++;
                    await StepAsync();
                    CheckBin();
                }

                if (_policyTargets.Any(t => PositionOf(t.Id).Cursor is null))
                    Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();

                if (call.Operation is FakeBackupOperation.OpenWriter || _random.Next(14) is not 0)
                    return;

                totals.Faults++;
                int fault = _random.Next(6);
                Log.Add($"fault {fault} at {id} {call.Operation} {call.Key}");

                switch (fault)
                {
                    case 0:
                        _targets[id].CrashWriter(call.Chain);
                        break;
                    case 1:
                        _targets[id].TakeLeaseAway(call.Chain);
                        break;
                    case 2:
                        _targets[id].Fail(new(call.Operation, BackupTargetErrorKind.Unreachable));
                        break;
                    case 3:
                        _targets[id].Fail(new(call.Operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = true });
                        break;
                    case 4 when call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit:
                        _targets[id].Fail(new(call.Operation, BackupTargetErrorKind.OutOfSpace));
                        break;
                    default:
                        // The session ends while the pass is in the call, and the next one starts at once.
                        totals.SessionEnds++;
                        RepoOwnerTestHarness.FailHealthCheck(Owner);
                        await StartSessionAsync();
                        break;
                }
            }
            finally
            {
                _flow.Release();
            }
        }

        private BackupTargetPosition PositionOf(string id) => BackupTargetPosition.Read(Layout.Backup, _policyTargets.Single(t => t.Id == id));

        // The chain that the repository goes on with, complete or not.
        private SortedDictionary<string, string>? ReadChain(string id)
        {
            var position = PositionOf(id);

            if ((position.Cursor?.ChainId ?? position.Base?.ChainId) is not { } chain)
                return null;

            var objects = _targets[id].GetObjects(new(_owners.Layout.ReadInfoFile().RepositoryId!.Value, chain));
            return new(objects.ToDictionary(o => o.Key, o => Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);
        }

        private static List<(ManifestHeader Header, ManifestLine[] Lines, long BytesChange)> ReadManifests(SortedDictionary<string, string> chain, string kind = ".manifest")
        {
            return [.. chain.Where(o => o.Key.EndsWith(kind, StringComparison.Ordinal)).Select(o => ParseManifest(o.Value))];
        }

        // --- What has to hold ---

        // At the moment at which a group has left the retained directory for good: each target has it whole, or has begun its chain at a run that reported its
        // deletion already, or after one.
        private void CheckDestroyed(Guid file)
        {
            Interlocked.Increment(ref totals.Destroyed);

            try
            {
                var (first, _) = _reported[file];

                foreach (var target in _policyTargets)
                {
                    if (PositionOf(target.Id).Cursor is null)
                    {
                        _violations.Enqueue($"{file} was destroyed while '{target.Id}' had no cursor");
                        continue;
                    }

                    var chain = ReadChain(target.Id)!;
                    var manifests = ReadManifests(chain);
                    long baseRun = manifests.Min(m => m.Header.LastRun);

                    if (first > baseRun && !IsHeldWhole(chain, manifests, file, out string? problem))
                        _violations.Enqueue($"{file}, reported in the run {first}, was destroyed, and '{target.Id}' with the base {baseRun} {problem}");
                }
            }
            catch (Exception ex)
            {
                _violations.Enqueue($"{file}: {ex}");
            }
        }

        private bool IsHeldWhole(
            SortedDictionary<string, string> chain, List<(ManifestHeader Header, ManifestLine[] Lines, long BytesChange)> manifests, Guid file, out string? problem)
        {
            string prefix = BackupChainLayout.GetGroupKey(file) + "/";
            var held = chain.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(o => o.Key[prefix.Length..], o => o.Value);
            string? variant = held.Select(f => (Entry: RepoGroupEntry.Parse(f.Key), f.Value)).Where(f => f.Entry.VariantId is "thumb")
                .OrderByDescending(f => f.Entry.Generation).ThenBy(f => f.Entry.Kind is RepoGroupEntryKind.DeleteMarker ? 0 : 1).FirstOrDefault().Value;

            variant = variant is { Length: > 0 } ? variant : null;
            problem = null;

            if (!manifests.Exists(m => m.Lines.Any(l => l.Kind is ManifestLineKind.Deleted && l.FileGuid == file)))
                problem = "has no D for it";
            else if (!held.Keys.Any(k => k.StartsWith("$main", StringComparison.Ordinal)))
                problem = "has no main file of it";
            else if (variant != _rows[file].Variant)
                problem = $"has the variant '{variant}' and not '{_rows[file].Variant}'";

            return problem is null;
        }

        private void CheckBin()
        {
            _violations.ShouldBeEmpty();

            if (ReadChain(BinId) is not { } chain || !chain.TryGetValue(BackupChainLayout.ChainInfoFileKey, out string? text))
                return;

            string state = $"{_clock} {PositionOf(BinId).Cursor} {string.Join(' ', chain.Where(o => !o.Key.StartsWith("files/", StringComparison.Ordinal)).Select(o => o.Value))} " +
                string.Join(' ', chain.Keys);

            if (state == _checked)
                return;

            _checked = state;
            totals.Checks++;
            var info = ParseInfo(text);
            var manifests = ReadManifests(chain);
            var plans = ReadManifests(chain, ".plan");
            var held = GroupsOf(chain).Keys.ToHashSet();
            var deleted = manifests.SelectMany(m => m.Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();

            // Nothing that is live: each group is one of a file whose deletion a run has reported.
            held.ShouldBeSubsetOf(deleted.Concat(plans.SelectMany(m => m.Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid)));
            held.ShouldAllBe(f => _reported.ContainsKey(f));

            foreach (var file in deleted)
                IsHeldWhole(chain, manifests, file, out string? problem).ShouldBeTrue($"{file} {problem}");

            if (info.AsOf is not { } asOf)
            {
                held.ShouldBeEmpty();
                return;
            }

            var headers = manifests.ConvertAll(m => m.Header);
            long baseRun = headers.Min(h => h.LastRun);
            long newest = Math.Max(asOf.Run, headers.Max(h => h.LastRun));
            var records = manifests.SelectMany(m => m.Lines).ToLookup(l => l.FileGuid);
            var markers = MarkersOf(chain).ToHashSet();

            // Whatever its manifests go through, and nothing that was reported before.
            foreach (var (file, (first, _)) in _reported)
            {
                if (first > baseRun && first <= newest)
                    deleted.ShouldContain(file, $"reported in {first}, base {baseRun}, newest {newest}");
            }

            if (_policyTargets.All(t => PositionOf(t.Id).Cursor is not null) && _reported.Keys.Any(f => Layout.GetRetainedGroupDirectory(f).Exists))
                CountKeptForOne(deleted);

            for (long last = Math.Max(1, info.FirstRestorableRun!.Value - 1); last <= newest; last++)
            {
                for (long first = 1; first <= last + 1; first++)
                {
                    if (RestoreSpanCheck.Check(info, headers, first, last) is not RestoreSpanProblem.None || (last != newest && _random.Next(5) is not 0))
                        continue;

                    CheckSpan(new RestoreSpan(first, last), baseRun, records, markers, deleted);
                }
            }
        }

        private void CountKeptForOne(HashSet<Guid> inBin)
        {
            var inFull = ReadManifests(ReadChain(FullId)!).SelectMany(m => m.Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();

            if (_reported.Keys.Any(f => Layout.GetRetainedGroupDirectory(f).Exists && inBin.Contains(f) != inFull.Contains(f)))
                totals.KeptForOne++;
        }

        private void CheckSpan(RestoreSpan span, long baseRun, ILookup<Guid, ManifestLine> records, HashSet<Guid> markers, HashSet<Guid> deleted)
        {
            totals.Spans++;
            long from = _runs.Where(r => r.Key < span.FirstRun).Max(r => r.Value.Cut);
            long known = _runs[span.LastRun].Note;

            foreach (var (file, row) in _rows)
            {
                string at = $"{file} in the span {span.FirstRun} to {span.LastRun}, base {baseRun}, referenced {row.From} to {row.Until}, from {from}, known {known}, " +
                    $"marked {markers.Contains(file)}: {string.Join(" | ", records[file])}";

                var outcome = DeletedFilesOnlyReviewTests.Outcome([.. records[file]], markers.Contains(file), span, BackupTargetContent.DeletedFilesOnly);

                // What the database can reference is not left out, and is there: in the chain, or in the repository, which is the base of the restore.
                if (row.From <= known && !(row.Until <= from))
                {
                    totals.Files++;
                    outcome.ShouldNotBe(RestoreOutcome.LeftOut, at);
                    (deleted.Contains(file) || Layout.GetGroupDirectory(file).Exists || Layout.GetRetainedGroupDirectory(file).Exists ||
                        ReadManifests(ReadChain(BinId)!).Exists(m => m.Lines.Any(l => l.Kind is ManifestLineKind.Deleted && l.FileGuid == file))).ShouldBeTrue(at);
                }

                if (outcome is RestoreOutcome.LeftOut)
                    continue;

                // What a run of the span has settled is asked about.
                if (_lines.Any(l => span.Contains(l.Key) && l.Value.GetValueOrDefault(file, ChangeSetLineKind.Indeterminate) is not ChangeSetLineKind.Indeterminate))
                    outcome.ShouldBe(RestoreOutcome.Indeterminate, $"a line in the span: {at}");

                var (lastRun, lastKind) = _lines.Where(l => l.Key <= span.LastRun && l.Value.ContainsKey(file)).Select(l => (l.Key, (ChangeSetLineKind?)l.Value[file]))
                    .LastOrDefault();

                // What was unresolved at the end of the span is asked about.
                if (lastKind is ChangeSetLineKind.Indeterminate)
                {
                    if (outcome is RestoreOutcome.Indeterminate)
                    {
                        totals.Unresolved++;
                    }
                    else
                    {
                        // Only what the journal had settled when the base read it can have no trace, and only until a change set says so, which no span ends before.
                        bool isUnreported = _atBase.Settled.Contains(file) && lastRun <= _atBase.Sealed &&
                            !_lines.Any(l => l.Key > span.LastRun && l.Key <= _atBase.Sealed && l.Value.ContainsKey(file));

                        isUnreported.ShouldBeTrue($"unresolved since {lastRun}: {at}");
                        totals.SettledBeforeTheBase++;
                    }
                }

                // A file that nothing said to be there by the end of the span, and that is there by a deletion after it.
                if (outcome is RestoreOutcome.Live && deleted.Contains(file) && lastKind is null && !(row.From <= known))
                    totals.NeverThere++;
            }
        }

        // Everything comes to its end: each deletion since the base of a chain is in it, whole, and nothing is left in the repository that is deleted.
        private async Task SettleAsync()
        {
            Log.Add("settle");
            _budget = 0;
            _away.Clear();

            foreach (var tx in _transactions.ToList())
            {
                if (tx.HasLanded)
                    await CommitAsync(tx);
                else if (tx.State is State.Open or State.Staged)
                    await RollBackAsync(tx, isCertain: tx.State is State.Open);
            }

            PassTime();

            for (int i = 0; i < 6; i++)
            {
                await RunAsync();
                await WaitForPassesAsync();
            }

            Owner.BackupTargets.GetStatuses().ShouldAllBe(s => s.State == BackupTargetState.UpToDate && s.FilesLeftOut == 0);
            await DoAsync(() =>
            {
                CheckBin();
                return Task.CompletedTask;
            });

            _reported.Keys.Where(f => Layout.GetRetainedGroupDirectory(f).Exists || Layout.GetGroupDirectory(f).Exists).ShouldBeEmpty();

            foreach (var file in _rows.Keys.Where(IsReferenced))
                Layout.GetGroupDirectory(file).Exists.ShouldBeTrue($"{file} is referenced");

            foreach (var target in _policyTargets)
            {
                var chain = ReadChain(target.Id).ShouldNotBeNull();
                var manifests = ReadManifests(chain);
                long baseRun = manifests.Min(m => m.Header.LastRun);
                MarkersOf(chain).ShouldBeEmpty(target.Id);
                BackupsOf(chain).ShouldAllBe(b => b.EndsWith(".manifest", StringComparison.Ordinal));

                foreach (var (file, (first, _)) in _reported.Where(r => r.Value.First > baseRun))
                    IsHeldWhole(chain, manifests, file, out string? problem).ShouldBeTrue($"{file}, reported in {first}, base {baseRun}, '{target.Id}' {problem}");

                foreach (var file in _rows.Keys.Where(IsReferenced))
                {
                    GroupsOf(chain).ContainsKey(file).ShouldBe(target.Content is BackupTargetContent.AllFiles, $"{file} is referenced, '{target.Id}'");

                    // The database is that of now, so nothing leaves the file out or asks about it.
                    long newest = manifests.Max(m => m.Header.LastRun);
                    DeletedFilesOnlyReviewTests.Outcome(chain, file, new RestoreSpan(newest + 1, newest), target.Content).ShouldBe(RestoreOutcome.Live);
                }
            }

            var bin = ReadChain(BinId)!;
            ParseInfo(bin[BackupChainLayout.ChainInfoFileKey]).Bytes.ShouldBe(GroupsOf(bin).Values.Sum(Size), "the bytes");
        }

        private static string Name(Tx tx) => $"+{string.Join('+', tx.Adds)} -{string.Join('-', tx.Deletes)}";

        public async ValueTask DisposeAsync()
        {
            foreach (var target in _targets.Values)
                target.Calling = null;

            await _housekeeping.DisposeAsync();
            _flow.Dispose();
        }
    }
}
