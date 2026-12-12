using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// Many operations, runs, faults and hand-overs of the lock at once, on the journal and the real lock, with two instances in one process. The
// faults are those that end a session: a failed ownership check, a failed append and a failed flush. What is checked is what the application was
// told: a commit that was reported stands, a rollback that was reported is one, and a transaction is lost only if a call said that it may be.
//
// TWO INSTANCES IN ONE PROCESS ARE TWO PROCESSES AS FAR AS THE LOCKS OF FILES GO: each instance has its own, so nothing orders what one instance
// does with a group against what the other does. That is the case of the plan's 5.5 ("what remains", second row), and the one thing it costs is
// allowed for here and nowhere else: an add whose line was confirmed can create its group just after the other instance, which took the lock in
// between, rolled its transaction back. The group is then listed by no transaction, and stays until a verification pass. See IsOvertaken.
[PrefixTestClass]
public sealed class RepoStressTests
{
    // Set to the seed that a failed run printed, to make the same choices again. The timing of the threads is not part of a seed.
    private const string SeedVariable = "FULCRUMFS_STRESS_SEED";

    // Set to the path of a file to have each run that passed write its log too, and add a line to that file that says what the run did.
    private const string LogVariable = "FULCRUMFS_STRESS_LOG";

    private enum UnitEnd
    {
        // No call said how the transaction ended, or a call said that the journal decides: it may be found lost.
        Unknown,

        // A commit returned and its line is in the journal.
        Committed,

        // A rollback returned, and what it began is finished by itself, by a session start or by a run.
        RolledBack,
    }

    // The workers call the journal as a transaction does: add, delete, stage, the check before the attempt, commit and roll back.
    [TestMethod]
    public Task Stress_EngineOperationsAndRunsWhileTheLockIsLostAndHandedOver_NoFileOfACommittedTransactionIsLostAndNothingIsLeftBehind()
    {
        return new Scenario(throughTransactions: false).RunAsync();
    }

    // The workers are applications: each unit of work is a transaction with its pipeline, its database commit, and its rollback or dispose.
    [TestMethod]
    public Task Stress_TransactionsAndRunsWhileTheLockIsLostAndHandedOver_NoFileOfACommittedTransactionIsLostAndNothingIsLeftBehind()
    {
        return new Scenario(throughTransactions: true).RunAsync();
    }

    // One unit of work, and what the application was told about it.
    private sealed class Unit(int owner)
    {
        private readonly StringBuilder _trace = new();

        public int Owner { get; } = owner;

        public JournalTransactionId Id { get; set; }

        public List<Guid> Adds { get; } = [];

        public List<Guid> Deletions { get; } = [];

        // The files of the adds that were overtaken: the instance lost the lock while the add was under way, and the other instance was taking
        // the lock, or had taken it, by the time the group was made (see IsOvertaken). A group of such an add may be listed by nothing.
        public HashSet<Guid> AddsOvertaken { get; } = [];

        // For the add that is under way: the number of sessions that the other instance had started when the add began, and whether the add
        // was overtaken, which the hook of the transaction's factory finds out at the moment the files are in the group.
        public int OtherSessionsAtAdd { get; set; }

        public bool IsAddOvertaken { get; set; }

        // How long the add that is under way waits between the confirmation of its line and the making of its group, in milliseconds: now and
        // then a while, as on a volume that is slow, so that the add is overtaken more often than once in a few hundred runs.
        public int AddDelay { get; set; }

        // Set while a commit is under way that is to be cancelled once it has staged, before its database commit is called.
        public CancellationTokenSource? CancelAtStaged { get; set; }

        // A staging was begun: from here on a session start can find the transaction staged, and hold it as lost.
        public bool StagingBegun { get; set; }

        // The database commit happened, whatever the application was told about it: from then on the files it added are referenced.
        public bool DatabaseCommitted { get; set; }

        public UnitEnd End { get; set; }

        // Whether the transaction may be found lost: it was staged, and no call said that it is committed with its line written, or rolled back.
        public bool MayBeLost => StagingBegun && End is UnitEnd.Unknown;

        public void Note(string what) => _trace.Append(' ').Append(what);

        public override string ToString()
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"unit {Id} of owner {Owner}: +[{string.Join(',', Adds)}] -[{string.Join(',', Deletions)}] staged={StagingBegun} db={DatabaseCommitted} end={End}:{_trace}");
        }
    }

    private sealed class Scenario(bool throughTransactions)
    {
        // The wait of a worker for the lock, and the access wait of the instances, which bounds a late commit's one take. Both are short, so that
        // an instance that has been displaced gives up while the other one works.
        private static readonly TimeSpan _takeWait = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan _accessWait = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan _limit = TimeSpan.FromSeconds(120);

        private readonly int _seed = GetSeed();
        private readonly RepoOwnerTestHarness _h = new();
        private readonly ConcurrentQueue<Unit> _units = new();
        private readonly ConcurrentQueue<string> _log = new();
        private readonly ConcurrentQueue<string> _violations = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // The files of the transactions whose database commit happened, which a later transaction may delete. A file is taken out by the one
        // transaction that deletes it, and comes back if the database commit of that transaction did not happen.
        private readonly ConcurrentQueue<Guid> _pool = new();

        // The unit of work of each transaction that a worker has under way, for the hook of the factories.
        private readonly ConcurrentDictionary<RepoTransaction, Unit> _unitsByTransaction = new();

        // What the operations of the two instances raised as queued: an operation takes the reports of damage off the queue as it raises them.
        private readonly ConcurrentQueue<RepoOwnerNotice> _raised = new();

        private RepoOwner _first = null!;
        private RepoOwner _second = null!;
        private RepoHousekeeping _firstRun = null!;
        private RepoHousekeeping _secondRun = null!;
        private RepoTransactionFactory _firstFactory = null!;
        private RepoTransactionFactory _secondFactory = null!;

        // The instance whose application is using it. The other one is a standby: its workers wait, as those of an application that is not serving
        // requests do, so that it takes no lock.
        private RepoOwner _active = null!;

        private int _committed;
        private int _lateCommits;
        private int _lateCommitsFailed;
        private int _rolledBack;
        private int _lossesOfTheLock;
        private int _appendFaults;
        private int _flushFaults;
        private int _handOvers;
        private int _runs;
        private int _cuts;

        // What the end looked like, for the line that says what a run did.
        private int _lostAtTheEnd;
        private int _lostFilesAtTheEnd;
        private int _lostFilesOfLateCommits;
        private int _groupsAtTheEnd;
        private int _groupsNothingLists;
        private int _deletionsCarriedOut;

        public async Task RunAsync()
        {
            Console.WriteLine($"Seed: {_seed}");

            try
            {
                await RunCoreAsync();
            }
            catch (Exception ex)
            {
                throw new AssertFailedException(
                    $"The stress test failed with seed {_seed} (set {SeedVariable} to make the same choices again). The repository is kept at " +
                    $"'{_h.BaseDirectory.PathDisplay}', and what was done is in '{WriteLog(ex)}'.{Environment.NewLine}{ex.Message}",
                    ex);
            }
        }

        private static int GetSeed()
        {
            return int.TryParse(Environment.GetEnvironmentVariable(SeedVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed)
                ? seed
                : Random.Shared.Next();
        }

        private async Task RunCoreAsync()
        {
            await _h.CreateRepositoryAsync();

            _first = _h.NewRealTimeOwner(_accessWait);
            _second = _h.NewRealTimeOwner(_accessWait);
            _firstRun = new RepoHousekeeping(_first, TimeProvider.System, RepoRemovalRule.Manual);
            _secondRun = new RepoHousekeeping(_second, TimeProvider.System, RepoRemovalRule.Manual);

            _first.Events.CorruptionDetected = _raised.Enqueue;
            _second.Events.CorruptionDetected = _raised.Enqueue;

            var options = new RepoTransactionOptions { IsDefiniteDatabaseCommitFailure = RepoTransactionTestHarness.DatabaseFailure.IsDefinite };

            _firstFactory = new RepoTransactionFactory(_first, options) { StepHook = OnTransactionStep };
            _secondFactory = new RepoTransactionFactory(_second, options) { StepHook = OnTransactionStep };
            _active = _first;

            var tasks = new List<Task>();

            foreach (var owner in new[] { _first, _first, _first, _second, _second, _second })
            {
                var random = new Random(_seed + tasks.Count);
                tasks.Add(Task.Run(() => throughTransactions ? TransactionWorkerAsync(owner, random) : EngineWorkerAsync(owner, random)));
            }

            tasks.Add(Task.Run(() => DisturbAsync(new Random(_seed + 100))));
            tasks.Add(Task.Run(() => RunsAsync(new Random(_seed + 200))));

            // Until enough has happened of each kind, or something has gone wrong.
            while (!HasDoneEnough() && _clock.Elapsed < _limit && _violations.IsEmpty && !tasks.Exists(t => t.IsCompleted))
                await Task.Delay(20);

            await _stop.CancelAsync();
            await Task.WhenAll(tasks).WaitAsync(RepoOwnerTestHarness.Timeout * 3);

            _violations.ShouldBeEmpty();
            HasDoneEnough().ShouldBeTrue("the test did too little to show anything: " + Counts());

            // A dispose raises what is still queued.
            await _first.DisposeAsync();
            await _second.DisposeAsync();

            var notices = _raised.ToList();

            // Whoever opens the repository next, and its first run, finish everything that was left.
            await using var next = _h.NewRealTimeOwner(RepoOwnerTestHarness.Timeout);
            await next.EnsureLockAsync();

            var run = new RepoHousekeeping(next, TimeProvider.System, RepoRemovalRule.Manual);
            var last = await run.RunStepsAsync(RepoRunCutOff.Everything);

            Log($"last run: {Describe(last)}");
            last.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, last.Error?.ToString());
            notices.AddRange(RepoOwnerTestHarness.DrainNotices(next));

            Verify(next, notices, last);

            // One thing takes the runs after (the plan's 7.1): a transaction that was committed late, and whose lost file a run had written
            // that was then interrupted. The run that reads its lines carries its commit, the next one finds the lost file by that commit,
            // reads it as the committed transaction it is and deletes it, and the one after that drops the commit. Nothing of a committed
            // transaction is left then.
            for (int i = 0; i < 3; i++)
            {
                var after = await run.RunStepsAsync(RepoRunCutOff.Everything);

                Log($"run after: {Describe(after)}");
                after.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, after.Error?.ToString());
            }

            VerifySettled(next);

            // For whoever wants to see what a run that passed did.
            if (Environment.GetEnvironmentVariable(LogVariable) is { Length: > 0 } summary)
            {
                string kind = throughTransactions ? "transactions" : "engine";
                File.AppendAllText(summary, $"{kind}: seed {_seed}: {Counts()}; log: {WriteLog(null)}{Environment.NewLine}");
            }
        }

        private bool HasDoneEnough()
        {
            return Volatile.Read(ref _committed) >= 120 && Sessions() >= 10 && Volatile.Read(ref _handOvers) >= 4
                && Volatile.Read(ref _cuts) >= 5 && Volatile.Read(ref _appendFaults) >= 2 && Volatile.Read(ref _flushFaults) >= 2;
        }

        private RepoOwner Other(RepoOwner owner) => ReferenceEquals(owner, _first) ? _second : _first;

        // Whether an add was overtaken: its instance lost the lock while the add was under way, and the other instance was taking the lock, or
        // had taken it since the add began, at the moment this is asked, which is the moment the group of the add has been made.
        //
        // That is the one case in which a group may be left that nothing lists (the plan's 5.5). The line of the add was confirmed, so the
        // other instance reads it and rolls the transaction back; if it does that before the group is there, it finds no group, and the group
        // that is made afterwards is nobody's. The two instances have each their own locks of files, so the lock that orders an add against a
        // rollback of its transaction within one instance orders nothing here.
        //
        // It is asked as late as it can be, so that it says no more than it must. If the other instance had not begun its take when the group
        // was made, the group was there before that instance listed anything, and its rollback has to remove it: that add is not overtaken,
        // and a group it leaves is a failure. A session that ended for a fault of this instance alone, after which this instance takes the
        // lock again, is no case of it either: there the lock of the file orders the add and the rollback.
        //
        // It says yes in one case more than the plan's race, and the check at the end cannot tell it apart: the other instance is only in the
        // middle of a take when the group is made, and this instance, whose session ended for a fault of its own, takes the lock back first.
        // Its own rollback then has to remove the group, and a group that it left would pass here unreported.
        private bool IsOvertaken(RepoOwner owner, JournalSession session, int otherSessionsAtAdd)
        {
            if (!session.IsEnded)
                return false;

            var other = Other(owner);
            return other.IsTakeInProgress || other.SessionCount != otherSessionsAtAdd;
        }

        // The hook of the transactions' factories: what a worker cannot see from outside a call.
        private void OnTransactionStep(RepoTransactionStep step, RepoTransaction transaction)
        {
            if (!_unitsByTransaction.TryGetValue(transaction, out var unit))
                return;

            if (step is RepoTransactionStep.AddLineConfirmed)
            {
                if (unit.AddDelay > 0)
                    Thread.Sleep(unit.AddDelay);
            }
            else if (step is RepoTransactionStep.AddFilesMoved)
            {
                // The files of an add are in its group.
                if (transaction.Journal is { } journal && IsOvertaken(unit.Owner is 1 ? _first : _second, journal.Session, unit.OtherSessionsAtAdd))
                    unit.IsAddOvertaken = true;
            }
            else if (step is RepoTransactionStep.Staged)
            {
                // The call that stages is cancelled before its database commit is called.
                unit.CancelAtStaged?.Cancel();
            }
        }

        private int Sessions() => (_first?.SessionCount ?? 0) + (_second?.SessionCount ?? 0);

        private string Counts()
        {
            var culture = CultureInfo.InvariantCulture;

            return string.Create(culture, $"{_units.Count} units, {_committed} committed ({_lateCommits} late, {_lateCommitsFailed} with a late ")
                + string.Create(culture, $"commit that failed), {_rolledBack} rolled back, {Sessions()} sessions, {_lossesOfTheLock} losses of the ")
                + string.Create(culture, $"lock, {_appendFaults} failed appends, {_flushFaults} failed flushes, ")
                + string.Create(culture, $"{_handOvers} hand-overs, {_runs} runs that completed, {_cuts} with a cut, in ")
                + string.Create(culture, $"{_clock.Elapsed.TotalSeconds:F1} s; at the end {_lostAtTheEnd} lost transactions in the journal, ")
                + string.Create(culture, $"{_lostFilesAtTheEnd} lost files ({_lostFilesOfLateCommits} of late commits, which the runs after ")
                + string.Create(culture, $"removed), {_groupsAtTheEnd} groups ({_groupsNothingLists} that nothing lists, of adds that were ")
                + string.Create(culture, $"overtaken), {_deletionsCarriedOut} files deleted");
        }

        // The workers on the journal

        private async Task EngineWorkerAsync(RepoOwner owner, Random random)
        {
            while (!_stop.IsCancellationRequested)
            {
                if (!ReferenceEquals(Volatile.Read(ref _active), owner))
                {
                    await Task.Delay(1);
                    continue;
                }

                // The lock first, as every operation of a transaction makes sure of it. One that cannot get it within its wait fails, and the
                // application tries again.
                if (!(await owner.TryEnsureLockAsync(_takeWait)).IsHeld)
                    continue;

                var journal = owner.Journal;
                var transaction = journal.Begin();
                var unit = NewUnit(owner, transaction.TransactionId);
                bool usable = true;

                for (int i = random.Next(1, 4); i > 0 && usable; i--)
                    usable = await TryAddAsync(owner, transaction, unit, random);

                for (int i = random.Next(0, 3); i > 0 && usable && _pool.TryDequeue(out var file); i--)
                {
                    using var fileLock = await owner.FileLocks.LockAsync(file);

                    // The database commit that referenced the file happened, and no transaction whose database commit happened has deleted it.
                    if (!_h.HasGroup(file))
                        _violations.Enqueue($"The file {file} of a committed transaction was gone when {unit.Id} came to delete it.");

                    var result = journal.Delete(transaction, file);

                    if (result is JournalDeleteResult.Recorded)
                    {
                        unit.Deletions.Add(file);
                    }
                    else
                    {
                        _pool.Enqueue(file);
                        usable = Unusable(unit, "delete", result);
                    }
                }

                int choice = random.Next(100);

                // Rolled back before it is staged, which is also what a dispose does after an operation that failed.
                if (!usable || choice < 15)
                {
                    NoteRollback(unit, await journal.RollbackAsync(transaction), mayHaveCommitted: false);
                    Finish(unit);
                    continue;
                }

                // A staging that a database commit follows begins the first attempt itself, as a commit around a database commit has it do:
                // its confirmed flush is the ownership check of that attempt, and of no other.
                bool beginsAttempt = choice >= 30;

                unit.StagingBegun = true;

                var stage = beginsAttempt ? await journal.StageAndBeginAttemptAsync(transaction) : await journal.StageAsync(transaction);

                // Rolled back while it is staged and no database commit has been attempted, or after a staging that did not come to be: by the
                // application, or by the dispose of its transaction.
                if (Note(unit, "stage", stage.Outcome) is not JournalStageOutcome.Staged || !beginsAttempt)
                {
                    NoteRollback(unit, await journal.RollbackAsync(transaction), mayHaveCommitted: false);
                    Finish(unit);
                    continue;
                }

                if (random.Next(10) is 0)
                {
                    // The call that staged is cancelled before its database commit is called: the attempt that the staging began never ran,
                    // which the journal is told. The application gives up, or commits again, which begins an attempt with a check of its own.
                    journal.ReportAttemptFailed(transaction, isDefinite: true);
                    unit.Note("attempt:not made");

                    if (random.Next(3) is 0 || !await TryBeginAttemptAsync(owner, transaction, unit))
                    {
                        NoteRollback(unit, await journal.RollbackAsync(transaction), mayHaveCommitted: false);
                        Finish(unit);
                        continue;
                    }
                }

                // The database commit runs here, and sometimes takes a while.
                if (random.Next(4) is 0)
                    await Task.Delay(random.Next(1, 15));

                // It fails in a way that proves that nothing was committed, and the transaction is rolled back.
                if (choice < 40)
                {
                    journal.ReportAttemptFailed(transaction, isDefinite: true);
                    NoteRollback(unit, await journal.RollbackAsync(transaction), mayHaveCommitted: false);
                    Finish(unit);
                    continue;
                }

                // It fails in a way that proves nothing, as a connection that drops does: the server may have committed, and sometimes has.
                if (choice < 55)
                {
                    journal.ReportAttemptFailed(transaction, isDefinite: false);
                    unit.DatabaseCommitted = random.Next(2) is 0;
                    unit.Note(unit.DatabaseCommitted ? "attempt:failed and committed" : "attempt:failed with nothing proven");

                    // The application gives up, or it looks into the database, finds its commit there and confirms it.
                    if (!unit.DatabaseCommitted || random.Next(2) is 0 || !await TryBeginAttemptAsync(owner, transaction, unit))
                    {
                        NoteRollback(unit, await journal.RollbackAsync(transaction), mayHaveCommitted: true);
                        Finish(unit);
                        continue;
                    }
                }

                // From here on the files are referenced, whatever becomes of the lock and of the journal.
                unit.DatabaseCommitted = true;

                NoteCommit(unit, await journal.CommitAsync(transaction));
                Finish(unit);
            }
        }

        // An add on the journal as a transaction makes it: under the file's lock, the journal first, and the group only once the journal says
        // that the line is confirmed. Returns false if the transaction cannot be used any more.
        private async Task<bool> TryAddAsync(RepoOwner owner, JournalTransaction transaction, Unit unit, Random random)
        {
            var file = FileId.CreateSequential().Guid;
            int otherSessions = Other(owner).SessionCount;

            using var fileLock = await owner.FileLocks.LockAsync(file);
            var result = await owner.Journal.AddAsync(transaction, file);

            if (result is not JournalAddResult.Added)
                return Unusable(unit, "add", result);

            // Now and then the volume is slow between the confirmation of the line and the making of the group, which is when an add can
            // be overtaken.
            if (random.Next(8) is 0)
                await Task.Delay(random.Next(5, 40));

            try
            {
                RepoOwnerTestHarness.CreateGroup(owner.Layout, file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The group went away while it was being made, between its directory and its file. Only the other instance does that: its
                // session start rolled the transaction back. The add fails after its line, and does what a transaction does then: it removes
                // what it made, under the file's lock, and tells the journal.
                bool isOvertaken = IsOvertaken(owner, transaction.Session, otherSessions);
                var discarded = owner.Journal.DiscardAdd(transaction, file, owner.Groups.Remove(file));

                unit.Note($"add:{ex.GetType().Name}/{discarded}");
                unit.AddsOvertaken.Add(file);

                if (!isOvertaken)
                    _violations.Enqueue($"The group of {file} went away while {unit.Id} made it, and no other instance was taking the lock: {ex.Message}");

                return false;
            }

            unit.Adds.Add(file);

            if (IsOvertaken(owner, transaction.Session, otherSessions))
            {
                unit.AddsOvertaken.Add(file);
                unit.Note("add:overtaken");
            }

            return true;
        }

        // The check that precedes a database commit attempt, as a transaction makes it: the lock, which may take it again and start a session
        // that ends the transaction, and then the journal's own check.
        private async Task<bool> TryBeginAttemptAsync(RepoOwner owner, JournalTransaction transaction, Unit unit)
        {
            if (!(await owner.TryEnsureLockAsync(_takeWait)).IsHeld)
            {
                unit.Note("attempt:no lock");
                return false;
            }

            return Note(unit, "attempt", owner.Journal.TryBeginAttempt(transaction)) is JournalAttemptResult.Started;
        }

        // The workers that are applications

        private async Task TransactionWorkerAsync(RepoOwner owner, Random random)
        {
            var factory = ReferenceEquals(owner, _first) ? _firstFactory : _secondFactory;

            while (!_stop.IsCancellationRequested)
            {
                if (!ReferenceEquals(Volatile.Read(ref _active), owner))
                {
                    await Task.Delay(1);
                    continue;
                }

                var unit = NewUnit(owner, default);
                var transaction = factory.Begin();

                _unitsByTransaction[transaction] = unit;

                try
                {
                    await WorkAsync(owner, transaction, unit, random);
                }
                catch (Exception ex) when (ex is RepoTransactionFinishedException or IOException or TimeoutException or UnauthorizedAccessException)
                {
                    // An operation could not get the lock, or the transaction is finished: its session ended, or it was ended as lost. Or an
                    // add failed on the file system, which the other instance brings about when it clears the working directory or rolls the
                    // transaction back while the add is under way. The unit of work is given up, and the application runs it again on a
                    // new transaction.
                    unit.Note(ex is RepoTransactionFinishedException finished ? "finished:" + finished.Reason : ex.GetType().Name);
                }
                finally
                {
                    if (unit.Id.IsDefault && transaction.Journal is { } journal)
                        unit.Id = journal.TransactionId;

                    await transaction.DisposeAsync();
                    _unitsByTransaction.TryRemove(transaction, out _);
                    Finish(unit);
                }
            }
        }

        private async Task WorkAsync(RepoOwner owner, RepoTransaction transaction, Unit unit, Random random)
        {
            for (int i = random.Next(1, 4); i > 0; i--)
            {
                unit.OtherSessionsAtAdd = Other(owner).SessionCount;
                unit.IsAddOvertaken = false;
                unit.AddDelay = random.Next(8) is 0 ? random.Next(5, 40) : 0;

                var file = (await RepoTransactionTestHarness.AddAsync(transaction)).Guid;

                unit.Adds.Add(file);

                if (unit.IsAddOvertaken)
                {
                    unit.AddsOvertaken.Add(file);
                    unit.Note("add:overtaken");
                }
            }

            for (int i = random.Next(0, 3); i > 0 && _pool.TryDequeue(out var file); i--)
            {
                bool deleted;

                try
                {
                    deleted = await transaction.TryDeleteAsync(new FileId(file));
                }
                catch
                {
                    _pool.Enqueue(file);
                    throw;
                }

                // The database commit that referenced the file happened, and no transaction whose database commit happened has deleted it.
                if (deleted)
                    unit.Deletions.Add(file);
                else
                    _violations.Enqueue($"The file {file} of a committed transaction was not there for a transaction to delete.");
            }

            // The transaction entered the journal at its first add. A commit gives the object back for its next batch, so the ID is read now.
            unit.Id = transaction.Journal.ShouldNotBeNull().TransactionId;
            int choice = random.Next(100);

            if (choice < 10)
            {
                NoteRollback(unit, await transaction.RollbackAsync(), mayHaveCommitted: false);
                return;
            }

            // Left to the dispose.
            if (choice < 15)
                return;

            unit.StagingBegun = true;

            if (choice < 25)
            {
                // No database at all: the commit is what the journal says it is.
                var result = await transaction.CommitWithoutDatabaseAsync();

                unit.DatabaseCommitted = result.IsCommitted;
                NoteCommit(unit, result);
                return;
            }

            if (random.Next(10) is 0)
            {
                // The call that stages is cancelled before its database commit is called, as when a request times out. The transaction stays
                // staged, and the commit that is made again below makes an ownership check of its own before its delegate runs.
                using var cancellation = new CancellationTokenSource();
                bool ran = false;

                unit.CancelAtStaged = cancellation;

                try
                {
                    await transaction.CommitAsync(
                        _ =>
                        {
                            ran = true;
                            return Task.CompletedTask;
                        },
                        cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    unit.Note("commit:cancelled before its attempt");
                }
                finally
                {
                    unit.CancelAtStaged = null;
                }

                if (ran)
                {
                    _violations.Enqueue($"The database commit of {unit.Id} ran in a call that was cancelled before it.");
                    unit.DatabaseCommitted = true;
                    return;
                }
            }

            // What the database commit does: it commits, it fails in a way that proves that nothing was committed, or it fails in a way that
            // proves nothing, as a connection that drops does, after which the server may have committed, and sometimes has.
            bool definite = choice is >= 25 and < 35;
            bool unknown = choice is >= 35 and < 50;
            bool commits = (!definite && !unknown) || (unknown && random.Next(2) is 0);
            int delay = random.Next(4) is 0 ? random.Next(1, 15) : 0;

            try
            {
                var result = await transaction.CommitAsync(async token =>
                {
                    if (delay > 0)
                        await Task.Delay(delay, token);

                    // From here on the files are referenced, whatever becomes of the lock and of the journal.
                    unit.DatabaseCommitted = commits;

                    if (definite || unknown)
                        throw new RepoTransactionTestHarness.DatabaseFailure(definite);
                });

                NoteCommit(unit, result);
                return;
            }
            catch (RepoTransactionTestHarness.DatabaseFailure)
            {
                unit.Note(definite ? "db:failed" : commits ? "db:failed and committed" : "db:failed with nothing proven");
            }

            // The database commit threw, and the transaction stays staged. The application rolls back, leaves it to the dispose, or commits
            // again: the retry after a conflict, and the confirmation of a commit that it found in the database.
            switch (random.Next(3))
            {
                case 0:
                    NoteRollback(unit, await transaction.RollbackAsync(), mayHaveCommitted: unknown);
                    break;

                case 1:
                    break;

                default:
                    var result = await transaction.CommitAsync(_ =>
                    {
                        unit.DatabaseCommitted = true;
                        return Task.CompletedTask;
                    });

                    NoteCommit(unit, result);
                    break;
            }
        }

        // What the application was told

        private Unit NewUnit(RepoOwner owner, JournalTransactionId id)
        {
            var unit = new Unit(ReferenceEquals(owner, _first) ? 1 : 2) { Id = id };

            _units.Enqueue(unit);
            return unit;
        }

        private static T Note<T>(Unit unit, string what, T result)
            where T : notnull
        {
            unit.Note(what + ":" + result);
            return result;
        }

        // A result that says that an operation did not come to be: the transaction cannot be used any more.
        private static bool Unusable(Unit unit, string what, object result)
        {
            unit.Note(what + ":" + result);
            return false;
        }

        private void NoteCommit(Unit unit, JournalCommitResult result)
        {
            unit.Note("commit:" + result.Outcome + (result.Error is { } error ? "(" + error.GetType().Name + ")" : string.Empty));

            // Once the database commit has happened the journal honours it, whatever became of the lock and of the transaction meanwhile.
            if (unit.DatabaseCommitted && !result.IsCommitted)
                _violations.Enqueue($"The commit of {unit.Id} was refused although its database commit had happened: {result.Outcome}.");

            switch (result.Outcome)
            {
                case JournalCommitOutcome.Committed:
                    unit.End = UnitEnd.Committed;
                    break;

                case JournalCommitOutcome.CommittedLate:
                    unit.End = UnitEnd.Committed;
                    Interlocked.Increment(ref _lateCommits);
                    break;

                case JournalCommitOutcome.LateCommitFailed:
                    // The commit stands and its line could not be written: the transaction stays lost, which the result says.
                    Interlocked.Increment(ref _lateCommitsFailed);
                    break;
            }
        }

        private void NoteRollback(Unit unit, JournalRollbackResult result, bool mayHaveCommitted)
        {
            unit.Note("rollback:" + result.Outcome);

            switch (result.Outcome)
            {
                case JournalRollbackOutcome.RolledBack:
                case JournalRollbackOutcome.Unfinished:
                case JournalRollbackOutcome.SentThroughRun:
                case JournalRollbackOutcome.AlreadyRolledBack:
                    // The files it added are removed, now or by a run. That is never done to a transaction whose database commit may have
                    // happened: those become lost, and keep their files.
                    if (mayHaveCommitted || unit.DatabaseCommitted)
                        _violations.Enqueue($"The transaction {unit.Id} was rolled back although its database commit may have happened: {result.Outcome}.");

                    unit.End = UnitEnd.RolledBack;
                    Interlocked.Increment(ref _rolledBack);
                    break;

                case JournalRollbackOutcome.AlreadyCommitted:
                    _violations.Enqueue($"The rollback of {unit.Id} found it committed, and no commit of it was ever asked for.");
                    break;

                default:
                    // It became lost, or its session has ended and the journal decides at the next session start.
                    break;
            }
        }

        private void Finish(Unit unit)
        {
            if (unit.DatabaseCommitted)
            {
                foreach (var file in unit.Adds)
                    _pool.Enqueue(file);

                Interlocked.Increment(ref _committed);
            }
            else
            {
                // Nothing that the transaction deleted may be removed, so another transaction can delete it.
                foreach (var file in unit.Deletions)
                    _pool.Enqueue(file);
            }

            Log(unit.ToString());
        }

        // The losses of the lock, and the runs

        private async Task DisturbAsync(Random random)
        {
            var standby = _second;
            int committedBefore = 0;

            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(random.Next(1, 10));

                // An operation of the instance that is not in use, which was under way when it lost the lock, may take the lock back: a late
                // commit makes one take. Nothing of that instance would ever give it up again, and the instance in use would wait for good, so
                // the volume goes away from it once more. Sometimes that is before its late commit is written, and sometimes after.
                if (standby.IsLockHeld)
                {
                    RepoOwnerTestHarness.FailNextProbe(standby);
                    standby.RunHealthCheck();
                    Interlocked.Increment(ref _lossesOfTheLock);
                    Log($"owner {(ReferenceEquals(standby, _first) ? 1 : 2)}, which is not in use, had taken the lock back and lost it again");
                }

                // The application gets something done between two losses of the lock, however slow the volume's flushes are.
                int committed = Volatile.Read(ref _committed);

                if (committed - committedBefore < 3)
                    continue;

                committedBefore = committed;

                var holder = Volatile.Read(ref _active);
                int kind = random.Next(10);

                if (kind < 4)
                {
                    // The volume fills up, or fails a flush: the next append, or the next flush, of the instance in use fails, in the middle
                    // of whatever its operations and its run are doing. That ends the session, as every fault does, and the next operation of
                    // the same instance takes the lock again and starts a new one, which reads the journal as it would after a crash.
                    var step = kind < 2 ? JournalSessionStep.Appending : JournalSessionStep.Flushing;

                    if (FailNext(holder, step))
                        Log($"owner {(ReferenceEquals(holder, _first) ? 1 : 2)}: the next {(kind < 2 ? "append" : "flush")} of its session fails");

                    continue;
                }

                bool handOver = random.Next(3) is 0;

                if (handOver)
                    Volatile.Write(ref _active, standby);

                // The volume drops and comes back: the next ownership check of the holder fails. Half of the time that is a health check, made
                // at once. Otherwise it is whichever check comes first in the middle of what the operations and the run are doing: the one of a
                // confirmed flush, the one before a database commit attempt, or one of a run.
                RepoOwnerTestHarness.FailNextProbe(holder);

                if (random.Next(2) is 0)
                    await Task.Delay(random.Next(1, 30));

                holder.RunHealthCheck();
                Interlocked.Increment(ref _lossesOfTheLock);
                Log($"owner {(ReferenceEquals(holder, _first) ? 1 : 2)} lost the lock{(handOver ? ", and the other instance is the one in use" : string.Empty)}");

                if (!handOver)
                    continue;

                // And this time the other instance gets there first, and starts a session over the holder's transactions. An operation of the
                // holder that was under way may take the lock back before that, for a late commit or for the check before an attempt: the
                // volume stays away from the holder until the other instance has the lock.
                var wait = Stopwatch.StartNew();

                while (!standby.IsLockHeld && wait.Elapsed < RepoOwnerTestHarness.Timeout && !_stop.IsCancellationRequested)
                {
                    if (holder.IsLockHeld)
                    {
                        RepoOwnerTestHarness.FailNextProbe(holder);
                        holder.RunHealthCheck();
                    }

                    await Task.Delay(1);
                }

                if (standby.IsLockHeld)
                {
                    Interlocked.Increment(ref _handOvers);
                    Log($"owner {(ReferenceEquals(standby, _first) ? 1 : 2)} has the lock");
                }

                standby = holder;
            }
        }

        // Makes the next append, or the next flush, of the session that the instance has now fail, once. Returns false if it has none.
        private bool FailNext(RepoOwner owner, JournalSessionStep at)
        {
            if (owner.JournalSession is not { IsEnded: false } session)
                return false;

            var previous = session.StepHook;
            int reached = 0;

            session.StepHook = (step, segment) =>
            {
                previous?.Invoke(step, segment);

                if (step != at || Interlocked.Increment(ref reached) is not 1)
                    return;

                if (at is JournalSessionStep.Appending)
                {
                    Interlocked.Increment(ref _appendFaults);
                    Log($"owner {(ReferenceEquals(owner, _first) ? 1 : 2)}: an append failed");

                    throw new IOException("The volume is full.");
                }

                Interlocked.Increment(ref _flushFaults);
                Log($"owner {(ReferenceEquals(owner, _first) ? 1 : 2)}: a flush failed");

                throw new IOException("The volume has gone.");
            };

            return true;
        }

        private async Task RunsAsync(Random random)
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(random.Next(5, 40));

                // The run of the instance in use, and now and then the one of the other instance, which is refused or finds out that it is not
                // the owner.
                var owner = Volatile.Read(ref _active);

                if (random.Next(8) is 0)
                    owner = ReferenceEquals(owner, _first) ? _second : _first;

                var run = ReferenceEquals(owner, _first) ? _firstRun : _secondRun;
                var result = await run.RunStepsAsync(random.Next(3) is 0 ? RepoRunCutOff.None : RepoRunCutOff.Everything);

                Log($"run of owner {(ReferenceEquals(owner, _first) ? 1 : 2)}: {Describe(result)}");

                if (result.DamagedLostFiles + result.DamagedWaitingFiles > 0)
                    _violations.Enqueue($"A run found damage: {Describe(result)}.");

                if (result.Outcome is RepoRunStepsOutcome.Completed)
                {
                    Interlocked.Increment(ref _runs);

                    if (result.HasCut)
                        Interlocked.Increment(ref _cuts);
                }
            }
        }

        private static string Describe(RepoRunStepsResult result)
        {
            var culture = CultureInfo.InvariantCulture;

            return string.Create(culture, $"{result.Outcome} cut={result.HasCut} lines={result.InputLines} committed={result.Committed} ")
                + string.Create(culture, $"ended={result.Ended} lostFiles={result.LostFilesWritten} lateCommits={result.LateCommits} ")
                + string.Create(culture, $"removed={result.FilesRemoved} left={result.DeletionsLeft} temp={result.TempEntriesLeft} ")
                + string.Create(culture, $"rollbacks={result.RollbacksFinished}/{result.RollbacksUnfinished} ")
                + string.Create(culture, $"damaged={result.DamagedLostFiles}/{result.DamagedWaitingFiles} ")
                + $"error={result.Error?.GetType().Name}: {result.Error?.Message}";
        }

        // What must hold at the end

        private void Verify(RepoOwner next, List<RepoOwnerNotice> notices, RepoRunStepsResult last)
        {
            var problems = new List<string>();
            var units = new Dictionary<JournalTransactionId, Unit>();

            foreach (var unit in _units)
            {
                if (!unit.Id.IsDefault && !units.TryAdd(unit.Id, unit))
                    problems.Add($"Two units of work had the transaction {unit.Id}.");
            }

            // The journal reads without damage, and nothing reported any.
            var reading = _h.ReadJournal();

            if (reading.IsDamaged || reading.DamagedFiles.Count > 0)
                problems.Add($"The journal holds damage: {string.Join(", ", reading.DamagedFiles)}.");

            foreach (var notice in notices)
            {
                if (notice.Kind is RepoOwnerNoticeKind.DamagedJournalFile or RepoOwnerNoticeKind.DamagedLostFile or RepoOwnerNoticeKind.DamagedWaitingFile)
                    problems.Add($"Damage was reported: {notice.Kind} {notice.JournalFile}{notice.LostFile}{notice.WaitingFile}.");
            }

            if (last.DamagedLostFiles + last.DamagedWaitingFiles > 0)
                problems.Add($"The last run found damage: {Describe(last)}.");

            // Every transaction was finished one way or the other, but for the lost ones, which wait for a run that can ask the database, with
            // their files kept. A transaction is lost only if a call said that it may be: a staging that did not come to be, a commit whose late
            // commit failed, or a rollback or a dispose of a staged transaction that became lost or whose session had ended.
            void CheckLost(JournalTransactionId id, string where)
            {
                if (!units.TryGetValue(id, out var unit))
                    problems.Add($"The lost transaction {id} in {where} is of no unit of work.");
                else if (!unit.MayBeLost)
                    problems.Add($"The transaction in {where} is lost, and no call said that it may be: {unit}.");
            }

            foreach (var (id, status) in reading.Transactions)
            {
                if (status.State is JournalReadState.Lost)
                {
                    _lostAtTheEnd++;
                    CheckLost(id, "the journal");
                }
                else if (status.State is JournalReadState.NotStaged or JournalReadState.Staged or JournalReadState.RollingBack)
                {
                    problems.Add($"The transaction {id} was left {status.State} in the journal: {(units.TryGetValue(id, out var unit) ? unit : null)}.");
                }
            }

            var set = new Dictionary<Guid, JournalFileStatus>();
            next.Journal.CopyFilesTo(set);

            foreach (var (file, status) in set)
            {
                if (status.Phase is JournalFilePhase.Lost)
                    CheckLost(status.TransactionId, "the set of files");
                else
                    problems.Add($"The file {file} of the transaction {status.TransactionId} was left in the set as {status.Phase}.");
            }

            var lostFiles = new List<JournalLostFileName>();
            _h.Layout.Journal.ListLostFiles(lostFiles);

            _lostFilesAtTheEnd = lostFiles.Count;

            foreach (var name in lostFiles)
            {
                // A lost file that an interrupted run wrote for a transaction whose commit then came late is not the file of a lost
                // transaction: the journal carries the commit, by which the next run finds the file and removes it. That it does is checked
                // once the runs after have been made.
                if (reading.Transactions.TryGetValue(name.Transaction, out var status) && status.State is JournalReadState.LateCommit
                    && next.Journal.IsLateCommitNoted(name.Transaction) && units.TryGetValue(name.Transaction, out var late)
                    && late.End is UnitEnd.Committed)
                {
                    _lostFilesOfLateCommits++;
                    continue;
                }

                CheckLost(name.Transaction, $"the lost file '{name}'");
            }

            // No file of a transaction whose database commit happened was removed, unless a transaction whose database commit happened deleted
            // it. And nothing else is left: every group is of such a transaction or of one that may be lost, with the one exception that two
            // instances without common locks of files bring: the group of an add that was overtaken, whose transaction did not commit, may
            // be there although nothing lists it (see IsOvertaken). Nothing lists the files of the unit of work that made it either.
            var committedAdds = new HashSet<Guid>();
            var committedDeletions = new HashSet<Guid>();
            var writtenAdds = new HashSet<Guid>();
            var writtenDeletions = new HashSet<Guid>();
            var kept = new HashSet<Guid>();
            var overtaken = new HashSet<Guid>();

            foreach (var unit in _units)
            {
                if (unit.DatabaseCommitted)
                {
                    committedAdds.UnionWith(unit.Adds);
                    committedDeletions.UnionWith(unit.Deletions);
                }

                if (unit.End is UnitEnd.Committed)
                {
                    writtenAdds.UnionWith(unit.Adds);
                    writtenDeletions.UnionWith(unit.Deletions);
                }

                if (unit.DatabaseCommitted || unit.MayBeLost)
                    kept.UnionWith(unit.Adds);
                else
                    overtaken.UnionWith(unit.AddsOvertaken);
            }

            foreach (var file in committedAdds)
            {
                if (!committedDeletions.Contains(file) && !_h.HasGroup(file))
                    problems.Add($"The file {file} of a committed transaction is gone, and no committed transaction deleted it: {UnitsOf(file)}");
            }

            foreach (string group in Directory.EnumerateDirectories(_h.Layout.FilesDirectory.PathExport)
                .SelectMany(Directory.EnumerateDirectories)
                .SelectMany(Directory.EnumerateDirectories))
            {
                _groupsAtTheEnd++;

                if (!Guid.TryParse(Path.GetFileName(group), out var file))
                    problems.Add($"The directory '{group}' is no group.");
                else if (kept.Contains(file))
                    continue;
                else if (overtaken.Contains(file))
                    _groupsNothingLists++;
                else
                    problems.Add($"The group '{group}' was left behind: {UnitsOf(file)}");
            }

            // The deletions of the transactions that committed with their line written are carried out by the run that was given everything,
            // where the transaction that added the file is one of those too.
            foreach (var file in writtenDeletions)
            {
                if (!writtenAdds.Contains(file))
                    continue;

                if (_h.HasGroup(file))
                    problems.Add($"The file {file} was deleted by a committed transaction and is still there: {UnitsOf(file)}");
                else
                    _deletionsCarriedOut++;
            }

            // Nothing is left in the working directory.
            foreach (var entry in _h.Layout.TempDirectory.GetChildEntries())
                problems.Add($"The working directory holds '{entry.Name}'.");

            problems.ShouldBeEmpty();
        }

        // What must hold once the runs after the last one have been made: every lost file is of a transaction that may be lost, the journal
        // carries no late commit any more, and nothing was taken away meanwhile.
        private void VerifySettled(RepoOwner next)
        {
            var problems = new List<string>();
            var units = _units.Where(u => !u.Id.IsDefault).ToDictionary(u => u.Id);
            var reading = _h.ReadJournal();
            var lostFiles = new List<JournalLostFileName>();

            _h.Layout.Journal.ListLostFiles(lostFiles);

            if (reading.IsDamaged || reading.DamagedFiles.Count > 0)
                problems.Add($"The journal holds damage after the runs that followed: {string.Join(", ", reading.DamagedFiles)}.");

            foreach (var name in lostFiles)
            {
                if (!units.TryGetValue(name.Transaction, out var unit) || !unit.MayBeLost)
                    problems.Add($"The lost file '{name}' is still there after the runs that followed, and its transaction is not lost: {unit}.");
            }

            foreach (var (id, status) in reading.Transactions)
            {
                if (status.State is JournalReadState.Lost)
                {
                    if (!units.TryGetValue(id, out var unit) || !unit.MayBeLost)
                        problems.Add($"The transaction {id} is lost in the journal after the runs that followed, and no call said that it may be: {unit}.");
                }
                else if (status.State is JournalReadState.LateCommit or JournalReadState.NotStaged or JournalReadState.Staged or JournalReadState.RollingBack)
                {
                    problems.Add($"The journal still holds the transaction {id} as {status.State} after the runs that followed.");
                }
            }

            foreach (var unit in _units)
            {
                if (!unit.DatabaseCommitted)
                    continue;

                foreach (var file in unit.Adds)
                {
                    if (!_h.HasGroup(file) && !_units.Any(u => u.DatabaseCommitted && u.Deletions.Contains(file)))
                        problems.Add($"The file {file} of a committed transaction was removed by the runs that followed: {UnitsOf(file)}");
                }
            }

            foreach (var notice in RepoOwnerTestHarness.DrainNotices(next))
            {
                if (notice.Kind is not RepoOwnerNoticeKind.SessionStarted)
                    problems.Add($"The runs that followed reported {notice.Kind} {notice.JournalFile}{notice.LostFile}{notice.WaitingFile}.");
            }

            problems.ShouldBeEmpty();
        }

        private string UnitsOf(Guid file)
        {
            return string.Join(" | ", _units.Where(u => u.Adds.Contains(file) || u.Deletions.Contains(file)).Select(u => u.ToString()));
        }

        private void Log(string text) => _log.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{_clock.ElapsedMilliseconds,7} {text}"));

        // Everything that was done, for the report of a failure.
        private string WriteLog(Exception? failure)
        {
            string path = _h.BaseDirectory.ParentDirectory!.CombineFile(_h.BaseDirectory.Name + ".stress.log", PathOptions.None).PathExport;

            try
            {
                File.WriteAllLines(path, [$"seed {_seed}", Counts(), failure?.ToString() ?? "passed", .. _violations, .. _log]);
            }
            catch (IOException ex)
            {
                return "(the log could not be written: " + ex.Message + ")";
            }

            return path;
        }
    }
}
