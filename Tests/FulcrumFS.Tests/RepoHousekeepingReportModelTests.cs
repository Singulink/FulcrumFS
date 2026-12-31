using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The report of a run under a backup policy against a model (the plan's 7.2): random transactions, touches, late commits, runs that are refused, stopped
// at any step or crossed by other operations, new sessions and restarts, with a resolver that answers from a model of the database. What the change sets
// that the runs seal say of each file in the end has to be what the database says.
[PrefixTestClass]
public sealed class RepoHousekeepingReportModelTests
{
    [TestMethod]
    public async Task CommittedReports_OfRandomWork_SayInTheEndWhatTheDatabaseSays()
    {
        int seeds = int.TryParse(Environment.GetEnvironmentVariable("REPORT_MODEL_SEEDS"), out int count) ? count : 25;
        int first = int.TryParse(Environment.GetEnvironmentVariable("REPORT_MODEL_FIRST"), out int start) ? start : 1;
        var failures = new List<string>();
        var totals = new SortedDictionary<string, int>(StringComparer.Ordinal);

        await Parallel.ForAsync(first, first + seeds, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (seed, _) =>
        {
            var model = new Model(seed, totals);

            try
            {
                await model.RunAsync();
            }
            catch (Exception ex)
            {
                lock (failures)
                    failures.Add($"seed {seed}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Model.", StringComparison.Ordinal))}\n{model.Tail}");
            }
        });

        Console.WriteLine(string.Join(", ", totals.Select(t => $"{t.Key}={t.Value}")));
        failures.ShouldBeEmpty(string.Join("\n----\n", failures.Take(6)));
    }

    private sealed class ModelFile(Guid id, ModelTx? adder)
    {
        public Guid Id => id;

        public ModelTx? Adder => adder;

        public bool IsDeletedInDatabase { get; set; }

        public bool IsReferenced => (Adder is null || Adder.HasLanded) && !IsDeletedInDatabase;

        public char Last { get; set; } = '-';

        // The number of the run in which each variant was last touched, and in which it was last reported.
        public Dictionary<string, int> Touched { get; } = [];

        public Dictionary<string, int> Reported { get; } = [];
    }

    private sealed class ModelTx(JournalTransaction transaction)
    {
        public JournalTransaction Transaction => transaction;

        public List<ModelFile> Adds { get; } = [];

        public List<ModelFile> Deletes { get; } = [];

        public bool IsAttempted { get; set; }

        public bool HasLanded { get; set; }

        public bool IsOver { get; set; }
    }

    private sealed class Model(int seed, SortedDictionary<string, int> totals)
    {
        private readonly Random _random = new(seed);
        private readonly Dictionary<Guid, ModelFile> _files = [];
        private readonly List<ModelTx> _txs = [];
        private readonly List<string> _log = [];
        private readonly TestFileResolver _resolver = new();
        private RepoHousekeepingTestHarness _h = null!;
        private int _run;
        private bool _draining;
        private bool _inHook;
        private bool _hasOperatedInRun;
        private bool _isChangeSetDamaged;
        private long _lastRead;

        public string Tail => string.Join("\n", _log.TakeLast(70));

        public async Task RunAsync()
        {
            _resolver.Answer = id => _files[id].IsReferenced ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
            _resolver.Inside = (_, _) => !_draining && Chance(15) ? throw new IOException("The database is away.") : Task.CompletedTask;
            _h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = _random.Next(1, 6), SealFileWait = TimeSpan.Zero }, resolver: _resolver);

            try
            {
                Attach();

                for (int i = 0; i < 6; i++)
                    AddFile(_h.CreateFile(), null);

                for (int i = 0; i < 45; i++)
                {
                    if (Chance(28))
                        await RunHousekeepingAsync();
                    else if (Chance(5))
                        await NewSessionAsync();
                    else
                        await OperateAsync();
                }

                await DrainAsync();
                Check();
            }
            finally
            {
                await _h.DisposeAsync();
            }
        }

        private bool Chance(int percent) => _random.Next(100) < percent;

        private void Log(string what)
        {
            _log.Add($"[{_run}{(_inHook ? "*" : string.Empty)}] {what}");
            string key = what.Split(' ')[0];

            lock (totals)
                totals[key] = totals.GetValueOrDefault(key) + 1;
        }

        private static string Short(Guid id) => id.ToString("N")[^6..];

        private ModelFile AddFile(Guid id, ModelTx? adder)
        {
            var file = new ModelFile(id, adder);
            _files.Add(id, file);
            return file;
        }

        private void Attach()
        {
            _h.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.StagedNoted)
                    _h.Time.Advance(JournalEngine.StagedWait);
            };
        }

        // Goes through the change sets that were committed since the last call, whatever became of the runs that sealed them.
        private void ReadChangeSets()
        {
            // Read once it is whole again.
            if (_isChangeSetDamaged)
                return;

            foreach (var changeSet in new SealedChangeSets(_h).All.Where(c => c.Header.Reference.Run > _lastRead))
            {
                _lastRead = changeSet.Header.Reference.Run;
                ReadChangeSet(changeSet.Lines);
            }
        }

        private void ReadChangeSet(List<ChangeSetLine> lines)
        {
            Log("sealed " + string.Join(" ", lines.Select(l => $"{(char)l.Kind}{Short(l.FileGuid)}{(l.VariantId is { } v ? "/" + v : string.Empty)}")));

            foreach (var line in lines)
            {
                var file = _files[line.FileGuid];
                char kind = (char)line.Kind;

                // A file whose transaction was never staged is in no report.
                (file.Adder?.Transaction.State is JournalTransactionState.Open).ShouldBeFalse($"{kind} {Short(file.Id)} of an open transaction");

                if (line.VariantId is { } variantId)
                {
                    file.Reported[variantId] = _run;
                    continue;
                }

                if (kind is 'D')
                    file.IsReferenced.ShouldBeFalse($"D {Short(file.Id)} of a file that the database references");
                else if (kind is 'T')
                    file.Adder.ShouldNotBeNull().HasLanded.ShouldBeTrue($"T {Short(file.Id)} of a file that was never added");

                if (file.Last is 'D')
                    kind.ShouldBe('D', $"{kind} {Short(file.Id)} after its deletion was reported");

                file.Last = kind;
            }
        }

        private async Task OperateAsync()
        {
            int choice = _random.Next(100);
            var open = _txs.Where(t => t.Transaction.State is JournalTransactionState.Open && !t.IsOver).ToList();
            var staged = _txs.Where(t => t.Transaction.State is JournalTransactionState.Staged && !t.IsOver).ToList();
            var lost = _txs.Where(t => t.Transaction.State is JournalTransactionState.Lost && !t.IsOver && t.HasLanded).ToList();

            if (choice < 25 || (open.Count is 0 && choice < 45))
            {
                var tx = new ModelTx(_h.Journal.Begin());
                _txs.Add(tx);
                Log($"begin {_txs.Count - 1}");
                await ExtendAsync(tx);
            }
            else if (choice < 35 && open.Count > 0)
            {
                await ExtendAsync(open[_random.Next(open.Count)]);
            }
            else if (choice < 55 && open.Count > 0)
            {
                await StageAsync(open[_random.Next(open.Count)]);
            }
            else if (choice < 60 && open.Count > 0)
            {
                await RollBackAsync(open[_random.Next(open.Count)]);
            }
            else if (choice < 78 && staged.Count > 0)
            {
                await FinishAsync(staged[_random.Next(staged.Count)]);
            }
            else if (choice < 86 && lost.Count > 0)
            {
                var tx = lost[_random.Next(lost.Count)];
                var outcome = (await _h.Journal.CommitAsync(tx.Transaction)).Outcome;
                tx.IsOver = true;
                Log($"lateCommit {_txs.IndexOf(tx)} {outcome}");
            }
            else if (choice < 95)
            {
                Touch();
            }
            else if (!_inHook)
            {
                _h.Time.Advance(TimeSpan.FromMinutes(_random.Next(1, 40)));
                Log("time");
            }
        }

        private async Task ExtendAsync(ModelTx tx)
        {
            for (int i = _random.Next(0, 3); i > 0; i--)
            {
                var file = AddFile(await _h.AddAsync(tx.Transaction), tx);
                tx.Adds.Add(file);
                Log($"add {_txs.IndexOf(tx)} {Short(file.Id)}");
            }

            for (int i = _random.Next(0, 3); i > 0; i--)
            {
                // A file that the database holds, or that another transaction is still adding.
                var candidates = _files.Values
                    .Where(f => f.Adder != tx && !tx.Deletes.Contains(f) && (f.IsReferenced || (f.Adder is { IsAttempted: false, IsOver: false } a && a.Transaction.State <= JournalTransactionState.Staged)))
                    .ToList();

                if (candidates.Count is 0)
                    break;

                var file = candidates[_random.Next(candidates.Count)];
                _h.Journal.Delete(tx.Transaction, file.Id).ShouldBe(JournalDeleteResult.Recorded);
                tx.Deletes.Add(file);
                Log($"delete {_txs.IndexOf(tx)} {Short(file.Id)}");
            }
        }

        private async Task StageAsync(ModelTx tx)
        {
            if (Chance(25))
            {
                (await _h.Journal.StageAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
                Log($"stage {_txs.IndexOf(tx)}");
                return;
            }

            (await _h.Journal.StageAndBeginAttemptAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            tx.IsAttempted = true;
            tx.HasLanded = Chance(75);
            Log($"attempt {_txs.IndexOf(tx)} landed={tx.HasLanded}");

            if (tx.HasLanded)
            {
                foreach (var file in tx.Deletes)
                    file.IsDeletedInDatabase = true;
            }
        }

        private async Task FinishAsync(ModelTx tx)
        {
            if (tx.HasLanded && Chance(65))
            {
                var outcome = (await _h.Journal.CommitAsync(tx.Transaction)).Outcome;
                tx.IsOver = true;
                Log($"commit {_txs.IndexOf(tx)} {outcome}");
            }
            else
            {
                await RollBackAsync(tx);
            }
        }

        private async Task RollBackAsync(ModelTx tx)
        {
            var outcome = (await _h.Journal.RollbackAsync(tx.Transaction)).Outcome;
            Log($"rollback{outcome} {_txs.IndexOf(tx)}");
        }

        private void Touch()
        {
            var files = _files.Values.Where(f => _h.WhereIs(f.Id) is "files").ToList();

            if (files.Count is 0)
                return;

            var file = files[_random.Next(files.Count)];
            string variantId = Chance(50) ? "thumb" : "large";

            _h.Layout.Touched.TryCreate(TouchMarker.ForVariant(file.Id, variantId));
            file.Touched[variantId] = _run;
            Log($"touch {Short(file.Id)}/{variantId}");
        }

        private async Task NewSessionAsync()
        {
            Log("newSession");

            if (Chance(50))
            {
                RepoOwnerTestHarness.FailNextProbe(_h.Owner);
                _h.Owner.RunHealthCheck();
                await _h.Owner.EnsureLockAsync();

                return;
            }

            await RestartAsync();
        }

        private async Task RestartAsync()
        {
            Log("restart");
            _h = await _h.RestartAsync();
            Attach();

            foreach (var tx in _txs)
                tx.IsOver = true;
        }

        private async Task RunHousekeepingAsync()
        {
            _run++;
            int seen = 0;
            int crashAt = Chance(35) ? _random.Next(1, 55) : int.MaxValue;
            bool crashed = false;
            int chance = Chance(60) ? 12 : 0;
            bool faults = Chance(30);
            _hasOperatedInRun = false;

            // Where the seal fails, if it does: before its change set is committed, or once it is there.
            RepoHousekeepingStep? sealFailsAt = Chance(15)
                ? _random.Next(3) switch
                {
                    0 => RepoHousekeepingStep.ChangeSetWriting,
                    1 => RepoHousekeepingStep.ChangeSetWritten,
                    _ => RepoHousekeepingStep.ChangeSetFlushed,
                }
                : Chance(10) ? RepoHousekeepingStep.ChangeSetMoved : null;

            _h.Run.StepHook = (step, _) =>
            {
                // Read as soon as it is committed, before anything else happens.
                if (step is RepoHousekeepingStep.ChangeSetCommitted)
                    ReadChangeSets();

                if (crashed || ++seen >= crashAt)
                {
                    if (!crashed)
                        Log($"crash at {step}");

                    crashed = true;
                    throw new SimulatedCrashException();
                }

                if (step == sealFailsAt)
                {
                    Log(step is RepoHousekeepingStep.ChangeSetMoved ? "sealedThenFailed" : "refused");
                    throw new IOException("The volume is full.");
                }

                // Taken for a file that something holds: it cannot be read, or not be deleted or renamed.
                if (faults && Chance(25) && step is RepoHousekeepingStep.LostFileTesting or RepoHousekeepingStep.LostFileMapping or RepoHousekeepingStep.LostFileOpening or
                    RepoHousekeepingStep.WaitingFileOpening or RepoHousekeepingStep.LostFileResolving or RepoHousekeepingStep.WaitingFileDeleting or
                    RepoHousekeepingStep.LostFileDeleting or RepoHousekeepingStep.ResolvedLostFileDeleting or RepoHousekeepingStep.LostFileRenamingToReported or
                    RepoHousekeepingStep.FlaggedLostFileDeleting or RepoHousekeepingStep.TouchRemoving)
                {
                    Log($"fault at {step}");
                    throw new IOException("Something holds the file.");
                }

                // The two that are raised under the lock of a file.
                if (chance > 0 && step is not (RepoHousekeepingStep.TouchedGroupTidying or RepoHousekeepingStep.TouchRemoving) && Chance(chance))
                {
                    _inHook = true;
                    _hasOperatedInRun = true;
                    Log($"at {step}");
                    OperateAsync().WaitAsync(RepoOwnerTestHarness.Timeout).GetAwaiter().GetResult();
                    _inHook = false;
                }
            };

            // A lost file or a waiting file that can be read and not be deleted or renamed.
            var journalFiles = Directory.EnumerateFiles(_h.Directory.LostDirectory.PathExport)
                .Concat(Directory.EnumerateFiles(_h.Directory.WaitingDirectory.PathExport, "*", SearchOption.AllDirectories)).ToList();

            var open = Chance(25) && journalFiles.Count > 0
                ? File.Open(journalFiles[_random.Next(journalFiles.Count)], FileMode.Open, FileAccess.Read, FileShare.Read)
                : null;

            if (open is not null)
                Log($"heldOpen {Path.GetFileName(open.Name)}");

            var held = Chance(15) && _files.Count > 0 ? _h.HoldGroup(_files.Keys.ElementAt(_random.Next(_files.Count))) : null;

            var obstacle = Chance(25) ? Obstruct() : null;

            try
            {
                var result = await _h.RunAsync(RepoRunCutOff.None);
                Log($"notSealed{result.NotSealed}");
                ReadChangeSets();
                Log($"run{result.Outcome} {result.Error?.Message}");

                if (result is { Outcome: RepoRunStepsOutcome.Completed, HasCut: true, UnreadableWaitingFiles: 0 } && !_hasOperatedInRun && !_isChangeSetDamaged)
                    CheckPrompt();
            }
            catch (SimulatedCrashException)
            {
            }
            finally
            {
                _inHook = false;
                _h.Run.StepHook = null;

                // In the reverse order: each hold of a group gives back the hook that it found.
                obstacle?.Dispose();
                held?.Dispose();
                open?.Dispose();
                _isChangeSetDamaged = false;
            }

            ReadChangeSets();

            if (crashed && Chance(60))
                await RestartAsync();
        }

        // What keeps a run from sealing, or backup/seq from being replaced, until the returned object is disposed: a file that names the last number is damaged
        // or held, or the group of a file cannot be listed.
        private IDisposable? Obstruct()
        {
            var backup = _h.Layout.Backup;
            var sequenceFile = backup.SequenceFile;
            string? newest = Directory.Exists(backup.ChangesDirectory.PathExport)
                ? Directory.EnumerateFiles(backup.ChangesDirectory.PathExport, "*.changes").Order(StringComparer.Ordinal).LastOrDefault()
                : null;

            switch (_random.Next(4))
            {
                case 0 when sequenceFile.Exists:
                    Log("obstacleSequenceDamaged");
                    return new Replaced(sequenceFile.PathExport, "garbage\n"u8.ToArray());

                case 1 when newest is not null:
                    Log("obstacleChangeSetDamaged");
                    _isChangeSetDamaged = true;
                    return new Replaced(newest, "garbage\n"u8.ToArray());

                case 2 when sequenceFile.Exists:
                    Log("obstacleSequenceHeld");
                    return File.Open(sequenceFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read);

                case 3:
                    var files = _files.Values.Where(f => _h.WhereIs(f.Id) is "files").ToList();

                    if (files.Count is 0)
                        return null;

                    // Not moved meanwhile: the access could not be given back at the place that it was taken from.
                    var id = files[_random.Next(files.Count)].Id;
                    var hold = _h.HoldGroup(id);

                    try
                    {
                        var denial = JournalTestSupport.DenyAccess(_h.Layout.GetGroupDirectory(id));
                        Log("obstacleGroup");

                        return new Both(hold, denial);
                    }
                    catch (AssertInconclusiveException)
                    {
                        // A process that the denial does not hold for goes without this obstacle, and has the others.
                        hold.Dispose();
                        return null;
                    }

                default:
                    return null;
            }
        }

        // After a run that was crossed by nothing: what was finished before it has been reported as what it was, and nothing of an open transaction has.
        private void CheckPrompt()
        {
            Log("prompt");

            foreach (var file in _files.Values)
            {
                var deleters = _txs.Where(t => t.Deletes.Contains(file)).ToList();
                string what = $"prompt {Short(file.Id)} last={file.Last} where={_h.WhereIs(file.Id)}";

                // What became of the transactions of an earlier process is the resolver's to say.
                if (deleters.Append(file.Adder).Any(t => t is { IsOver: true } && t.Transaction.State is not JournalTransactionState.Committed))
                    continue;

                if (file.Adder is { Transaction.State: JournalTransactionState.Open or JournalTransactionState.RollingBack })
                {
                    file.Last.ShouldBe('-', what);
                    continue;
                }

                if (file.Adder is { Transaction.State: not JournalTransactionState.Committed })
                    continue;

                if (deleters.Any(t => t.Transaction.State is JournalTransactionState.Committed))
                    file.Last.ShouldBe('D', what);
                else if (deleters.All(t => t.Transaction.State is JournalTransactionState.Open or JournalTransactionState.RolledBack))
                    (file.Adder is null ? "-R" : "TR").ShouldContain(file.Last, what);
            }
        }

        private async Task DrainAsync()
        {
            _draining = true;
            Log("drain");

            foreach (var tx in _txs.Where(t => !t.IsOver))
            {
                if (tx.Transaction.State is JournalTransactionState.Open)
                    await RollBackAsync(tx);
                else if (tx.Transaction.State is JournalTransactionState.Staged)
                    await FinishAsync(tx);
            }

            for (int i = 0; i < 7; i++)
            {
                _run++;
                _h.Time.Advance(TimeSpan.FromHours(1));

                // Something to consume, so that every run cuts. In half of the histories there is nothing, and the runs have to find what is left themselves.
                if (seed % 2 is 0)
                {
                    await _h.RunToCompletionAsync(RepoRunCutOff.None);
                    ReadChangeSets();
                    continue;
                }

                var tx = new ModelTx(_h.Journal.Begin()) { IsAttempted = true, HasLanded = true, IsOver = true };
                tx.Adds.Add(AddFile(await _h.AddAsync(tx.Transaction), tx));
                (await _h.Journal.StageAndBeginAttemptAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
                (await _h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
                await _h.RunToCompletionAsync(RepoRunCutOff.None);
                ReadChangeSets();
            }
        }

        private void Check()
        {
            new SealedChangeSets(_h).ShouldMakeOneRow();

            _h.LostFiles().ShouldBeEmpty();
            _h.WaitingFiles().ShouldBeEmpty();

            foreach (var file in _files.Values)
            {
                string where = _h.WhereIs(file.Id);
                string what = $"{Short(file.Id)} last={file.Last} where={where} adder={(file.Adder is { } a ? _txs.IndexOf(a) : -1)}";

                if (file.IsReferenced)
                {
                    where.ShouldBe("files", what);
                    (file.Adder is null ? "-R" : "TR").ShouldContain(file.Last, what);

                    foreach (var (variantId, run) in file.Touched)
                        file.Reported.GetValueOrDefault(variantId, -1).ShouldBeGreaterThanOrEqualTo(run, $"V of {what}/{variantId}");
                }
                else
                {
                    new[] { "retained", "gone" }.ShouldContain(where, what);
                    file.Last.ShouldBe(where is "retained" ? 'D' : '-', what);
                }
            }

            var touches = new List<TouchMarker>();
            _h.Layout.Touched.List(touches);
            touches.ShouldBeEmpty();
        }

        private sealed class Both(IDisposable first, IDisposable second) : IDisposable
        {
            public void Dispose()
            {
                second.Dispose();
                first.Dispose();
            }
        }

        // A file with other content, which gets its own back unless something has written it meanwhile.
        private sealed class Replaced : IDisposable
        {
            private readonly string _path;
            private readonly byte[] _original;
            private readonly byte[] _replacement;

            public Replaced(string path, byte[] replacement)
            {
                (_path, _original, _replacement) = (path, File.ReadAllBytes(path), replacement);
                File.WriteAllBytes(path, replacement);
            }

            public void Dispose()
            {
                if (File.Exists(_path) && File.ReadAllBytes(_path).AsSpan().SequenceEqual(_replacement))
                    File.WriteAllBytes(_path, _original);
            }
        }
    }
}
