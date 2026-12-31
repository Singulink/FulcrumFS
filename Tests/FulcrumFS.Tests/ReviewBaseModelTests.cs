using System.Globalization;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// A second model of the base of a chain, written from the plan (sections 7, 9.3, 10.3 and 11) for the review of the base. It differs from BackupBaseWorld in what
// it can do: a run fails at every step that there is, the session ends inside a call to the target and another one goes on, a call ends with an answer that is
// lost or with the lease, a database commit lands after the process that staged it has ended, two lost deletions of one file, and one chain after another on the
// same target. What a restore gives back is what RestoreSpanCheck and RestoreEvaluator say, for every chain that the target has.
[PrefixTestClass]
public sealed class ReviewBaseModelTests
{
    public required TestContext TestContext { get; set; }

    // The number of histories can be set, for a longer search by hand.
    private static int Histories =>
        int.TryParse(Environment.GetEnvironmentVariable("REVIEW_BASE_HISTORIES"), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 24;

    private static int FirstSeed =>
        int.TryParse(Environment.GetEnvironmentVariable("REVIEW_BASE_SEED"), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 1;

    [TestMethod]
    public async Task EveryRestoreThatAChainAccepts_HasEveryFileThatTheDatabaseReferences()
    {
        var totals = new Totals();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int made = 0;

        for (int seed = FirstSeed; seed < FirstSeed + Histories && watch.Elapsed < TimeSpan.FromMinutes(13); seed++)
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

        TestContext.WriteLine($"{made} histories: {totals}");
        totals.Spans.ShouldBeGreaterThan(made);
        totals.MovesWithoutSeal.ShouldBeGreaterThan(made / 2);
        totals.ChainsBeforeTheCursor.ShouldBeGreaterThan(made / 4);
        totals.Reclaimed.ShouldBeGreaterThan(made);
    }

    private sealed record Totals
    {
        public int Operations { get; set; }

        public int DuringAPass { get; set; }

        public int Runs { get; set; }

        public int FailedRuns { get; set; }

        public int Faults { get; set; }

        public int SessionEnds { get; set; }

        public int Restarts { get; set; }

        public int Bases { get; set; }

        public int MovesWithoutSeal { get; set; }

        public int TotalsOfABase { get; set; }

        public int ChainsBeforeTheCursor { get; set; }

        public long Checks { get; set; }

        public long Spans { get; set; }

        public long Files { get; set; }

        public long Orphans { get; set; }

        public int Reclaimed { get; set; }

        public override string ToString()
        {
            return $"{Operations} operations, {DuringAPass} of them inside a pass; {Runs} runs, {FailedRuns} of them failed at a step, and " +
                $"{MovesWithoutSeal} after a move and before the seal; {Faults} faults of the target; " +
                $"{SessionEnds} sessions ended inside a call and {Restarts} between passes; {Bases} chains; {Checks} states checked, " +
                $"{ChainsBeforeTheCursor} of them with a complete chain and no cursor; {Spans} spans and {Files} files in them, " +
                $"{TotalsOfABase} byte totals of a base; {Reclaimed} deleted groups reclaimed; {Orphans} files restored as " +
                "settled that nothing references (the plan's exception).";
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
        private readonly RepoOwnerTestHarness _owners = new();
        private readonly TestFileResolver _resolver = new();
        private readonly Random _random = new(seed);
        private readonly FakeBackupTarget _target = new(seed)
        {
            Visibility = (FakeBackupVisibility)(seed % 3),
            PageLength = 1 + (seed % 5),
            RepeatsPuts = seed % 7 is 0,
        };

        private readonly Dictionary<Guid, Row> _rows = [];
        private readonly List<Tx> _transactions = [];
        private readonly SortedDictionary<long, (long Note, long Cut)> _runs = [];
        private readonly HashSet<BackupChainAddress> _chains = [];
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _wronglyReclaimed = new();

        private RepoHousekeepingTestHarness _housekeeping = null!;
        private RepoVariants _variants = null!;
        private long _clock;
        private long _note;
        private long _cut;
        private long _sealing;
        private int _failIn;
        private RepoHousekeepingStep? _failAt;
        private bool _isQuietUntilTheCursor;
        private int _budget;

        // Whether a call to the target is doing things to the repository.
        private volatile bool _isBusy;

        private readonly Dictionary<BackupChainAddress, string> _checked = [];

        public List<string> Log { get; } = [];

        private RepoOwner Owner => _housekeeping.Owner;

        private JournalEngine Journal => Owner.Journal;

        private RepoLayout Layout => _owners.Layout;

        private bool HasCursor => Layout.Backup.GetCursorFile(TargetId).Exists;

        private BackupTargetStatus Status => Owner.BackupTargets.GetStatuses().Single();

        public static async Task<Model> CreateAsync(int seed, Totals totals)
        {
            var model = new Model(seed, totals);
            model._resolver.Answer = f => model.IsReferenced(f) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
            await model._owners.CreateRepositoryAsync();
            model._owners.AttachPolicyOnDisk(Policy);
            model.Layout.Backup.ChangesDirectory.Create();
            model.Layout.Backup.TargetsDirectory.Create();
            await model.OpenAsync();

            return model;
        }

        public async Task PlayAsync()
        {
            // Files that are there before the policy has a chain, with runs that no chain of this target ever sees.
            _target.Calling = _ => throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "Away.");

            for (int i = 0; i < 4; i++)
                await AddAndCommitAsync();

            for (int i = _random.Next(20); i > 0; i--)
                await StepAsync();

            _target.Calling = CallAsync;

            for (int chain = 0; chain < 2; chain++)
            {
                totals.Bases++;
                _budget = _random.Next(10, 45);

                for (int pass = 0; pass < 6; pass++)
                {
                    await RunAsync();
                    await WaitForPassAsync();
                    await CheckAsync();

                    if (_random.Next(5) is 0)
                        await RestartAsync();
                    else if (_random.Next(2) is 0)
                        await StepAsync();
                }

                // The first chain is left as it is, complete or not, and the target gets another one.
                if (chain is 0)
                {
                    await _housekeeping.DisposeAsync();
                    Layout.Backup.GetCursorFile(TargetId).TryDelete();
                    Layout.Backup.GetBaseFile(TargetId).TryDelete();
                    Log.Add("a new chain");
                    await OpenAsync();
                }
            }

            await SettleAsync();
        }

        // --- The repository ---

        private async Task OpenAsync()
        {
            foreach (var tx in _transactions.ToList())
                Abandon(tx);

            var work = new LateWork();
            var services = new FileRepoBackupServices(BackupTargetProvider.Create((_, _) => new(_target)), null);
            var owner = _owners.NewOwner(resolver: _resolver, backupServices: services, backupTargetWork: work);
            work.Work = new BackupTargetWork(owner, _owners.Time) { MaxBatchGroups = 1 + (seed % 4) };
            await owner.OpenAsync(create: false);
            _housekeeping = RepoHousekeepingTestHarness.Over(_owners, owner);
            _variants = new RepoVariants(owner);

            // The deleted groups that the target has are destroyed, as in an application, and none while a base is still to be completed, which can need it. That no
            // file is missing for it is what the restores say.
            owner.BackupTargets.ReclaimHook = (step, file) =>
            {
                if (step is not BackupReclaimStep.GroupMoved)
                    return;

                totals.Reclaimed++;

                if (!HasCursor)
                    _wronglyReclaimed.Enqueue($"{file} was destroyed while the target had no cursor");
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
                    _runs.Add(_sealing, (_note, _cut));

                if (step == _failAt)
                {
                    _failAt = null;
                    Log.Add($"  fails at {step}, which was chosen");
                    throw new IOException($"The run fails at {step}.");
                }

                // Any step at all, and not one that was chosen.
                if (_failIn > 0 && --_failIn is 0)
                {
                    Log.Add($"  fails at {step}");
                    throw new IOException($"The run fails at {step}.");
                }
            };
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
            _failIn = fails ? _random.Next(1, 42) : 0;
            var result = await _housekeeping.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.LongTimeout);

            if (fails && _failIn is 0)
                totals.FailedRuns++;

            _failIn = 0;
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

        // A pass that was cancelled is over to the status at once, while the call that ended its session may still be starting the next one. A reclaim is waited for as
        // well. The next pass waits for its look at the chain, and where the clock of the model jumps meanwhile, that look seems to have lasted for as long, so
        // the target is said to be behind and not to be at work.
        private async Task WaitForPassAsync()
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => IsQuiet() && !Owner.BackupTargets.IsReclaiming && IsQuiet(), RepoOwnerTestHarness.LongTimeout);
            _wronglyReclaimed.ShouldBeEmpty();

            // Nothing here comes from another history, so nothing may stop the target.
            Status.State.ShouldNotBe(BackupTargetState.Stopped, $"{Status.Failure}");

            bool IsQuiet() => !_isBusy && !Owner.BackupTargets.IsCheckingChain &&
                Status.State is not (BackupTargetState.BaseRunning or BackupTargetState.ApplyRunning);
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
                await Journal.CommitAsync(tx.Journal);

            Remove(tx);
        }

        private async Task RollBackAsync(Tx tx, bool isCertain)
        {
            Log.Add($"roll back {Name(tx)}, {(isCertain ? "certain" : "uncertain")}");
            await Journal.RollbackAsync(tx.Journal, callerKnowsNotCommitted: isCertain);

            if (isCertain)
                Remove(tx);
            else
                tx.State = State.Lost;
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
                    await AddAndCommitAsync();
                    break;
                case 3 or 4:
                    var deletion = await BeginAsync(0, 1);
                    await StageAsync(deletion);
                    Land(deletion);
                    await CommitAsync(deletion);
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
                case 14 or 15 or 16:
                    await RunAsync(fails: true);
                    break;
                case 17:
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

        // The hole that the second reading of the journal closes: a run moves the group of a deleted file out of the way of the walk and fails before its seal, and
        // no other run comes before the base is over. The deletion was committed, was committed late, or is the answer of the resolver.
        private async Task MoveWithoutSealAsync()
        {
            var tx = await BeginAsync(0, 1 + _random.Next(2));
            await StageAsync(tx);
            Land(tx);
            int kind = _random.Next(3);

            if (kind > 0)
                await RollBackAsync(tx, isCertain: false);

            if (kind is 2)
                PassTime();
            else
                await CommitAsync(tx);

            RepoHousekeepingStep[] steps =
            [
                RepoHousekeepingStep.DeletionsCarriedOut, RepoHousekeepingStep.ReportCompleted, RepoHousekeepingStep.ChangeSetWritten,
                RepoHousekeepingStep.ChangeSetFlushed, RepoHousekeepingStep.ChangeSetMoved,
            ];

            totals.MovesWithoutSeal++;
            _failAt = steps[_random.Next(steps.Length)];
            await RunAsync();
            _failAt = null;
            _isQuietUntilTheCursor = true;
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

        // --- The target ---

        private async Task CallAsync(FakeBackupCall call)
        {
            // The look of a reclaim at the chain, which comes in a flow of its own, beside that of the test.
            if (Owner.BackupTargets.IsCheckingChain)
                return;

            if (Address is { } address)
                _chains.Add(address);

            await CheckAsync();

            if (HasCursor)
                _isQuietUntilTheCursor = false;

            if (_isBusy || _isQuietUntilTheCursor || _budget is 0 || Address is null ||
                call.Operation is FakeBackupOperation.ListChains or FakeBackupOperation.OpenReader)
            {
                return;
            }

            _isBusy = true;

            try
            {
                if (!HasCursor && _random.Next(12) is 0)
                {
                    await MoveWithoutSealAsync();
                    await CheckAsync();
                    return;
                }

                for (int i = _random.Next(3); i > 0 && _budget > 0; i--)
                {
                    _budget--;
                    totals.DuringAPass++;
                    await StepAsync();
                    await CheckAsync();
                }

                // Nothing of the retained directory may go while the target has no cursor.
                if (!HasCursor)
                    Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();

                // The answer to the last write of the base is lost: the chain can be restored from, and the repository does not know it.
                if (!HasCursor && call is { Operation: FakeBackupOperation.Commit, Key: BackupChainLayout.ChainInfoFileKey } &&
                    _target.GetObjects(call.Chain).Keys.Any(k => k.EndsWith(".manifest", StringComparison.Ordinal)) && _random.Next(5) is not 0)
                {
                    totals.Faults++;
                    Log.Add("the answer to the last write of the base is lost");
                    _target.Fail(new(call.Operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = true });
                    return;
                }

                if (call.Operation is FakeBackupOperation.OpenWriter || _random.Next(14) is not 0)
                    return;

                totals.Faults++;
                int fault = _random.Next(6);
                Log.Add($"fault {fault} at {call.Operation} {call.Key}");

                switch (fault)
                {
                    case 0:
                        _target.CrashWriter(call.Chain);
                        break;
                    case 1:
                        _target.TakeLeaseAway(call.Chain);
                        break;
                    case 2:
                        _target.Fail(new(call.Operation, BackupTargetErrorKind.Unreachable));
                        break;
                    case 3:
                        _target.Fail(new(call.Operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = true });
                        break;
                    case 4 when call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit:
                        _target.Fail(new(call.Operation, BackupTargetErrorKind.OutOfSpace));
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
                _isBusy = false;
            }
        }

        private BackupChainAddress? Address
        {
            get {
                var position = BackupTargetPosition.Read(Layout.Backup, Policy.Targets[0]);
                return (position.Cursor?.ChainId ?? position.Base?.ChainId) is { } chain ? new(_owners.Layout.ReadInfoFile().RepositoryId!.Value, chain) : null;
            }
        }

        // --- The property ---

        private async Task CheckAsync()
        {
            foreach (var chain in _chains)
                await CheckAsync(chain);
        }

        // For each span that the chain accepts: a database at any point after every run before the span had made its cut is one that the operator may have
        // restored. Each file that such a database references, and that had landed there before the last run of the span noted what was staged, is restored.
        private async Task CheckAsync(BackupChainAddress address)
        {
            var objects = _target.GetObjects(address);

            if (!objects.TryGetValue(BackupChainLayout.ChainInfoFileKey, out byte[]? content) ||
                BackupChainInfoFile.Parse(content).File is not { AsOf: { } asOf } info)
            {
                return;
            }

            var chain = new SortedDictionary<string, string>(objects.ToDictionary(o => o.Key, o => Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);
            string state = $"{address} {_clock} {string.Join(' ', chain.Where(o => !o.Key.StartsWith("files/", StringComparison.Ordinal)).Select(o => o.Value))} " +
                string.Join(' ', chain.Keys);

            if (_checked.GetValueOrDefault(address) == state)
                return;

            _checked[address] = state;
            totals.Checks++;

            if (!HasCursor && address == Address)
                totals.ChainsBeforeTheCursor++;

            // The total of the base is exact. An apply after an interruption can let it drift, which is known (the plan's 16.4, slice T3).
            if (HasCursor && address == Address && chain.Keys.Count(k => k.StartsWith("backups/", StringComparison.Ordinal)) is 1)
            {
                totals.TotalsOfABase++;
                chain.Where(o => o.Key.StartsWith("files/", StringComparison.Ordinal)).Sum(o => (long)o.Value.Length).ShouldBe(info.Bytes, "the bytes");
            }

            var headers = chain.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)).Select(o => ParseManifest(o.Value).Header).ToList();
            long newest = Math.Max(asOf.Run, headers.Max(h => h.LastRun));

            // A pending plan is taken for a manifest after every span; one at or below the newest run is a leftover.
            var plan = chain.Where(o => o.Key.EndsWith(".plan", StringComparison.Ordinal)).Where(o => ParseManifest(o.Value).Header.LastRun > newest).ToList();

            foreach (var (key, text) in plan)
            {
                // The last lines of the two differ, so it is written again.
                var (header, lines, _) = ParseManifest(text);
                chain[key.Replace(".plan", ".manifest", StringComparison.Ordinal)] = Encoding.UTF8.GetString(RestoreTestHarness.Write(header, lines));
            }

            for (long last = Math.Max(1, info.FirstRestorableRun!.Value - 1); last <= newest; last++)
            {
                // Every first run for the newest last run, and some for the others.
                for (long first = 1; first <= last + 1; first++)
                {
                    if (RestoreSpanCheck.Check(info, headers, first, last) is not RestoreSpanProblem.None || (last != newest && _random.Next(6) is not 0))
                        continue;

                    await CheckSpanAsync(address, chain, new RestoreSpan(first, last));
                }
            }
        }

        private async Task CheckSpanAsync(BackupChainAddress address, SortedDictionary<string, string> chain, RestoreSpan span)
        {
            totals.Spans++;
            long from = _runs.Where(r => r.Key < span.FirstRun).Max(r => r.Value.Cut);
            long known = _runs[span.LastRun].Note;
            var results = (await BackupChainRestoreTests.EvaluateAsync(address.ChainId, _owners.Root.CombineDirectory("review", PathOptions.None), chain, span))
                .ToDictionary(r => r.FileGuid);

            foreach (var (file, row) in _rows)
            {
                bool isRestored = results.TryGetValue(file, out var result) && result.Outcome is not RestoreOutcome.LeftOut;

                if (row.From <= known && !(row.Until <= from))
                {
                    totals.Files++;
                    string at = $"{file}, referenced from {row.From} to {row.Until}, in the span {span.FirstRun} to {span.LastRun} (from {from}, known {known})";
                    isRestored.ShouldBeTrue(at);
                    result.IsInChain.ShouldBeTrue(at);
                }
                else if (isRestored && result.Outcome is RestoreOutcome.Live && !IsReferenced(file))
                {
                    totals.Orphans++;
                }
            }
        }

        // Everything comes to its end, and then the chain is what the repository is.
        private async Task SettleAsync()
        {
            Log.Add("settle");
            _budget = 0;

            foreach (var tx in _transactions.ToList())
            {
                if (tx.HasLanded)
                    await CommitAsync(tx);
                else if (tx.State is State.Open or State.Staged)
                    await RollBackAsync(tx, isCertain: tx.State is State.Open);
            }

            PassTime();

            for (int i = 0; i < 5; i++)
            {
                await RunAsync();
                await WaitForPassAsync();
            }

            Status.State.ShouldBe(BackupTargetState.UpToDate, $"{Status.Failure}");
            await CheckAsync();

            var address = Address.ShouldNotBeNull();
            var chain = new SortedDictionary<string, string>(
                _target.GetObjects(address).ToDictionary(o => o.Key, o => Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);

            MarkersOf(chain).ShouldBeEmpty();
            long newest = ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]).AsOf!.Value.Run;
            var results = await BackupChainRestoreTests.EvaluateAsync(
                address.ChainId, _owners.Root.CombineDirectory("review", PathOptions.None), chain, new RestoreSpan(newest + 1, newest));

            results.ShouldAllBe(r => r.IsInChain && r.Outcome != RestoreOutcome.Indeterminate);
            var live = results.Where(r => r.Outcome is RestoreOutcome.Live).Select(r => r.FileGuid).ToHashSet();
            var groups = GroupsOf(chain);

            foreach (var (file, row) in _rows.Where(r => IsReferenced(r.Key)))
            {
                live.Remove(file).ShouldBeTrue($"{file} is referenced");
                var newestEntry = groups[file].Files.Select(f => (Entry: RepoGroupEntry.Parse(f.Key), f.Value)).Where(f => f.Entry.VariantId is "thumb")
                    .OrderByDescending(f => f.Entry.Generation).ThenBy(f => f.Entry.Kind is RepoGroupEntryKind.DeleteMarker ? 0 : 1).FirstOrDefault();

                string? variant = newestEntry.Value is { Length: > 0 } text ? text : null;
                variant.ShouldBe(row.Variant, $"the variant of {file}");
            }

            live.ShouldBeEmpty("files that nothing references and that are settled");
        }

        private static string Name(Tx tx) => $"+{string.Join('+', tx.Adds)} -{string.Join('-', tx.Deletes)}";

        public async ValueTask DisposeAsync()
        {
            _target.Calling = null;
            await _housekeeping.DisposeAsync();
        }
    }
}
