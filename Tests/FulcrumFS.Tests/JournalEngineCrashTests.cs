using FulcrumFS.Journal;

namespace FulcrumFS;

// A crash, and a fault, at every point of every operation of the journal: each scenario is run once for each point at which an append, a
// flush or an ownership check can fail, and a new session is then started on what is on disk. What that session makes of it is checked against
// the plan by what the surviving lines say, and against what the scenario was told by the journal before:
//
// - no group exists whose A line is not on disk (invariant 2);
// - a transaction whose database commit ran is never rolled back, and its files are never removed (invariant 3, and the guarantee);
// - a commit or a rollback that was reported as done stays done;
// - not staged is rolled back, staged is lost, committed stands, and a rollback with a readable U is finished.
//
// Three ways to the new session. A crash: the process is gone, the tail that was never flushed is cut at several offsets, and a new instance
// starts. A crash whose recovering start is itself interrupted at each of its steps, and made again. And a fault that the process survives: the
// same owner takes the lock again, which is run on the real owner of a repository, since the take, and the late commit's use of it, are the
// owner's.
[PrefixTestClass]
public sealed class JournalEngineCrashTests
{
    // More than any scenario has of any of them, so the last points are runs that no fault interrupts.
    private const int MaxFaultIndex = 7;

    private static readonly string[] _faultKinds = ["append", "flush", "check"];

    private static readonly JournalStep[] _startSteps =
    [
        JournalStep.SessionTransactionsEnded,
        JournalStep.SessionInputListed,
        JournalStep.SessionInputRead,
        JournalStep.SessionCarryMoved,
        JournalStep.SessionInputDeleted,
        JournalStep.SessionSegmentCreated,
        JournalStep.SessionEntered,
    ];

    [TestMethod]
    [DataRow("commit")]
    [DataRow("commit adds only")]
    [DataRow("rollback open")]
    [DataRow("rollback staged")]
    [DataRow("definite failure")]
    [DataRow("dispose then late commit")]
    public async Task CrashAtEveryPoint_ThenANewSessionInANewProcess_ComesToWhatThePlanSays(string scenario)
    {
        foreach (string kind in _faultKinds)
        {
            for (int index = 0; index <= MaxFaultIndex; index++)
            {
                // The tail that was never flushed is lost whole, in part, by one byte, or not at all.
                foreach (double cut in new[] { 0, 1.0, 0.5, -1 })
                {
                    string point = $"{scenario}, {kind} {index} fails, cut {cut}";
                    var h = await JournalEngineTestHarness.StartedAsync();
                    var x = h.Main;

                    // A late commit finds another instance holding the lock: the process is on its way out.
                    x.Host.Taking = () => new(new RepoLockResult(RepoLockStatus.TimedOut));

                    var bystanders = await AddBystandersAsync(new ModelRig(h, x));
                    InjectFault(x, kind, index);

                    var run = await RunAsync(new ModelRig(h, x), scenario);

                    // The crash. The process is gone, and with a power loss so is what it never flushed.
                    var segment = x.ActiveSegment;
                    var y = h.Restart(x);
                    long unflushed = segment.Length - segment.FlushedLength;

                    long lost = cut switch
                    {
                        0 => 0,
                        -1 => Math.Min(1, unflushed),
                        _ => (long)(unflushed * cut),
                    };

                    if (lost > 0)
                        h.Truncate(segment.File.Name, segment.Length - lost);

                    var before = h.Read();
                    before.IsDamaged.ShouldBeFalse(point);

                    // INVARIANT 2: every group that was created is listed by a line that is on disk.
                    var listed = before.Lines.Where(l => l.Kind is JournalSegmentLineKind.Add).Select(l => l.FileGuid).ToHashSet();
                    run.Created.ShouldAllBe(f => listed.Contains(f), point);

                    await y.TakeAsync();

                    await CheckAsync(new ModelRig(h, y), run, bystanders, before, point);
                }
            }
        }
    }

    [TestMethod]
    [DataRow("commit")]
    [DataRow("commit adds only")]
    [DataRow("rollback open")]
    [DataRow("rollback staged")]
    [DataRow("definite failure")]
    [DataRow("dispose then late commit")]
    public async Task CrashAtEveryPoint_ThenAStartThatIsInterruptedAtEachOfItsSteps_AndMadeAgain_ComesToWhatThePlanSays(string scenario)
    {
        for (int index = 0; index <= MaxFaultIndex; index++)
        {
            foreach (var step in _startSteps)
            {
                string point = $"{scenario}, append {index} fails, the start is interrupted at {step}";
                var h = await JournalEngineTestHarness.StartedAsync();
                var x = h.Main;

                x.Host.Taking = () => new(new RepoLockResult(RepoLockStatus.TimedOut));

                var bystanders = await AddBystandersAsync(new ModelRig(h, x));
                InjectFault(x, "append", index);

                var run = await RunAsync(new ModelRig(h, x), scenario);

                // The crash, and then a crash of the process that recovers from it, inside its session start.
                var y = h.Restart(x);
                var before = h.Read();

                y.At(step, () => throw new IOException("The volume went away."));
                await Should.ThrowAsync<IOException>(() => y.TakeAsync());

                // Nothing that may be referenced was removed by a start that did not finish.
                if (run.DatabaseCommitted)
                    run.Created.ShouldAllBe(f => h.HasGroup(f), point);

                var z = h.Restart(y);
                await z.TakeAsync();

                // Every step of a start can be repeated: what the second start comes to is what the lines that the crash left say.
                await CheckAsync(new ModelRig(h, z), run, bystanders, before, point);
            }
        }
    }

    [TestMethod]
    [DataRow("commit")]
    [DataRow("commit adds only")]
    [DataRow("rollback open")]
    [DataRow("rollback staged")]
    [DataRow("definite failure")]
    [DataRow("dispose then late commit")]
    public async Task FaultAtEveryPoint_ThenANewSessionOfTheSameOwner_ComesToWhatThePlanSays_AndTheOldTransactionChangesNothing(string scenario)
    {
        foreach (string kind in _faultKinds)
        {
            for (int index = 0; index <= MaxFaultIndex; index++)
            {
                string point = $"{scenario}, {kind} {index} fails";
                var h = new RepoOwnerTestHarness();

                await using var owner = h.NewOwner();
                await owner.OpenAsync(create: true);

                var rig = new OwnerRig(h, owner);
                var first = owner.JournalSession!;

                var bystanders = await AddBystandersAsync(rig);
                InjectFault(owner, kind, index);

                // A late commit makes the take, through the owner, as the next operation of the application would.
                var run = await RunAsync(rig, scenario);
                bool tookAgain = owner.SessionCount > 1;

                var before = rig.Read();

                // A fault that was not met is met by nothing that follows.
                owner.StepHook = null;

                if (!tookAgain)
                {
                    // The next operation of the application makes the take. A run that no fault interrupted ends its session here, at a health
                    // check, so that every point is followed by a new session.
                    if (!first.IsEnded)
                        RepoOwnerTestHarness.FailHealthCheck(owner);

                    await owner.EnsureLockAsync();
                }

                (owner.SessionCount, first.IsEnded, owner.IsLockHeld).ShouldBe((2, true, true), point);
                await CheckAsync(rig, run, bystanders, tookAgain ? null : before, point);

                // The transaction of the session that ended is finished, and nothing that is asked of it changes anything: on disk, in the set,
                // or in what the new session holds.
                var lines = rig.Read().Lines;
                var files = rig.Files();
                var transaction = run.Transaction;
                var journal = owner.Journal;

                transaction.IsFinished.ShouldBeTrue(point);
                (await journal.AddAsync(transaction, JournalEngineTestHarness.NewFile())).ShouldNotBe(JournalAddResult.Added, point);
                journal.Delete(transaction, rig.CreateExistingFile()).ShouldNotBe(JournalDeleteResult.Recorded, point);
                journal.DiscardAdd(transaction, JournalEngineTestHarness.NewFile(), JournalGroupRemoval.Removed).ShouldNotBe(JournalDiscardResult.Discarded, point);
                (await journal.StageAsync(transaction)).Outcome.ShouldNotBe(JournalStageOutcome.Staged, point);
                journal.TryBeginAttempt(transaction).ShouldNotBe(JournalAttemptResult.Started, point);
                (await journal.RollbackAsync(transaction)).Outcome.ShouldBeOneOf(
                    JournalRollbackOutcome.SessionEnded, JournalRollbackOutcome.AlreadyCommitted, JournalRollbackOutcome.AlreadyRolledBack,
                    JournalRollbackOutcome.BecameLost);

                rig.Read().Lines.ShouldBe(lines, point);
                rig.Files().ShouldBe(files, ignoreOrder: true, point);
                (owner.SessionCount, owner.JournalSession!.IsEnded).ShouldBe((2, false), point);
            }
        }
    }

    // A transaction that committed a deletion before the scenario began, whose commit was therefore confirmed, and one that is open beside it
    // and is never touched again.
    private static async Task<(JournalTransaction Committed, Guid CommittedFile, JournalTransaction Open, Guid OpenFile)> AddBystandersAsync(Rig rig)
    {
        var committed = rig.Engine.Begin();
        var committedFile = await AddAsync(committed);

        rig.Engine.Delete(committed, rig.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        (await rig.Engine.StageAsync(committed)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        rig.Engine.TryBeginAttempt(committed).ShouldBe(JournalAttemptResult.Started);
        (await rig.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        var open = rig.Engine.Begin();
        return (committed, committedFile, open, await AddAsync(open));

        async Task<Guid> AddAsync(JournalTransaction transaction)
        {
            var (result, file) = await rig.TryAddAsync(transaction);

            result.ShouldBe(JournalAddResult.Added);
            return file;
        }
    }

    // Makes the append, the flush or the ownership check with the specified index fail, counted from zero over those made from now on. An
    // append goes on failing, as on a volume that is full or gone, and a flush or a check fails once, which ends the session all the same.
    private static void InjectFault(JournalEngineTestHarness.Instance x, string kind, int index)
    {
        if (kind is "append" or "flush")
        {
            InjectFault(x.Session!, kind, index);
            return;
        }

        var hold = x.Hold!;
        var isOwner = hold.IsOwner;
        int failing = hold.Checks + index + 1;

        hold.IsOwner = number => number != failing && isOwner(number);
    }

    // The same on the real owner, where a check that fails is a lock handle that has died: its probe throws.
    private static void InjectFault(RepoOwner owner, string kind, int index)
    {
        if (kind is "append" or "flush")
        {
            InjectFault(owner.JournalSession!, kind, index);
            return;
        }

        int probes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing && Interlocked.Increment(ref probes) == index + 1)
                throw new IOException("The volume has gone.");
        };
    }

    private static void InjectFault(JournalSession session, string kind, int index)
    {
        int count = 0;

        session.StepHook = (step, _) =>
        {
            if (kind is "append" && step is JournalSessionStep.Appending && Interlocked.Increment(ref count) > index)
                throw new IOException("The volume is full.");

            if (kind is "flush" && step is JournalSessionStep.Flushing && Interlocked.Increment(ref count) == index + 1)
                throw new IOException("The volume has gone.");
        };
    }

    // One unit of work, as a public transaction drives it: whatever fails ends it with a dispose, and a commit never fails loudly.
    private static async Task<Run> RunAsync(Rig rig, string scenario)
    {
        var journal = rig.Engine;
        var transaction = journal.Begin();
        var run = new Run(transaction);
        int adds = scenario is "commit" or "commit adds only" or "rollback open" ? 2 : 1;

        for (int i = 0; i < adds; i++)
        {
            var (result, file) = await rig.TryAddAsync(transaction);

            if (result is not JournalAddResult.Added)
                return await DisposeAsync();

            run.Created.Add(file);
        }

        if (scenario is "commit")
        {
            if (journal.Delete(transaction, rig.CreateExistingFile()) is not JournalDeleteResult.Recorded)
                return await DisposeAsync();

            run.HasDeletion = true;
        }

        if (scenario is "rollback open")
            return await DisposeAsync();

        if ((await journal.StageAsync(transaction)).Outcome is not JournalStageOutcome.Staged)
            return await DisposeAsync();

        // No attempt was made: the library knows that the database did not commit.
        if (scenario is "rollback staged")
            return await DisposeAsync();

        if (journal.TryBeginAttempt(transaction) is not JournalAttemptResult.Started)
            return await DisposeAsync();

        if (scenario is "definite failure")
        {
            journal.ReportAttemptFailed(transaction, isDefinite: true);
            return await DisposeAsync();
        }

        // The database commit runs, and lands.
        run.DatabaseCommitted = true;

        // The transaction is disposed while its outcome is unknown, and the stage object's commit comes after that.
        if (scenario is "dispose then late commit")
            run.Rollback = await journal.RollbackAsync(transaction);

        run.Commit = await journal.CommitAsync(transaction);
        return run;

        async Task<Run> DisposeAsync()
        {
            run.Rollback = await journal.RollbackAsync(transaction);
            return run;
        }
    }

    // Checks what a new session made of the journal against the plan.
    private static async Task CheckAsync(
        Rig rig,
        Run run,
        (JournalTransaction Committed, Guid CommittedFile, JournalTransaction Open, Guid OpenFile) bystanders,
        JournalReaderTestHarness.Reading? before,
        string point)
    {
        await FinishHeldRollbacksAsync(rig, run, bystanders, point);

        var after = rig.Read();
        var files = rig.Files();
        var id = run.Transaction.TransactionId;
        JournalReadState? state = after.Transactions.TryGetValue(id, out var status) ? status.State : null;
        bool groupsExist = run.Created.All(rig.HasGroup);
        bool groupsGone = !run.Created.Any(rig.HasGroup);
        var inSet = files.Where(f => f.Value.TransactionId == id).ToList();

        after.IsDamaged.ShouldBeFalse(point);
        rig.Session!.IsEnded.ShouldBeFalse(point);

        // The bystanders: the commit that was confirmed stands, with its file, and the transaction that was open is rolled back.
        after.StateOf(bystanders.Committed.TransactionId).ShouldBe(JournalReadState.Committed, point);
        rig.HasGroup(bystanders.CommittedFile).ShouldBeTrue(point);
        rig.HasGroup(bystanders.OpenFile).ShouldBeFalse(point);
        after.Transactions.GetValueOrDefault(bystanders.Open.TransactionId).State.ShouldBeOneOf(JournalReadState.Ended, JournalReadState.NotStaged);

        // What the start decided, by what the lines that were on disk said.
        if (before is not null)
        {
            JournalReadState? found = before.Transactions.TryGetValue(id, out var was) ? was.State : null;

            var expected = found switch
            {
                null => (JournalReadState?)null,
                JournalReadState.NotStaged or JournalReadState.RollingBack => JournalReadState.Ended,
                JournalReadState.Staged => JournalReadState.Lost,
                JournalReadState.Ended => null,
                _ => found,
            };

            state.ShouldBe(expected, point);
        }

        // By what it came to: a transaction that is rolled back has no group left, and one that is lost or committed has every group it created.
        switch (state)
        {
            case null or JournalReadState.Ended:
                groupsGone.ShouldBeTrue(point);
                inSet.ShouldBeEmpty(point);
                break;

            case JournalReadState.Lost:
                groupsExist.ShouldBeTrue(point);
                inSet.ShouldAllBe(f => f.Value.Phase == JournalFilePhase.Lost, point);
                run.Created.ShouldAllBe(f => files.ContainsKey(f), point);
                break;

            case JournalReadState.Committed:
                groupsExist.ShouldBeTrue(point);
                inSet.ShouldBeEmpty(point);
                break;

            default:
                throw new ShouldAssertException($"The transaction was left as {state}: {point}");
        }

        // THE GUARANTEE. A transaction whose database commit ran is never rolled back: its files are there, committed or indeterminate.
        if (run.DatabaseCommitted)
        {
            state.ShouldBeOneOf([JournalReadState.Committed, JournalReadState.Lost], point);
            groupsExist.ShouldBeTrue(point);
        }

        // A commit that was reported as done stays done. One that holds a deletion was confirmed, and stands whatever was lost of the tail. One
        // that only adds was not flushed: it stands, or its transaction is lost, and the database holds the commit.
        if (run.Commit is { Outcome: JournalCommitOutcome.Committed or JournalCommitOutcome.CommittedLate })
        {
            if (run.HasDeletion)
                state.ShouldBe(JournalReadState.Committed, point);
            else
                state.ShouldBeOneOf([JournalReadState.Committed, JournalReadState.Lost], point);
        }

        // A commit whose line could not be written leaves the transaction lost, unless the line had reached the disk all the same.
        if (run.Commit is { Outcome: JournalCommitOutcome.LateCommitFailed })
            state.ShouldBeOneOf([JournalReadState.Committed, JournalReadState.Lost], point);

        // A rollback that was reported as done stays done.
        if (run.Rollback is { Outcome: JournalRollbackOutcome.RolledBack })
        {
            state.ShouldBeOneOf([null, JournalReadState.Ended], point);
            groupsGone.ShouldBeTrue(point);
        }

        // A transaction that the journal said became lost is lost, unless a commit came for it afterwards.
        if (run.Rollback is { Outcome: JournalRollbackOutcome.BecameLost } && run.Commit is null)
            state.ShouldBe(JournalReadState.Lost, point);
    }

    // Something outside the process (a virus scanner, say) can hold a file of a group open for a moment after it was written. A session start
    // cannot move such a group, and leaves it as specified: where it is, with its deleted marker, and its transaction rolling back, for a run
    // to finish. Each group that a rollback left is checked to be left that way, and a run then finishes the rollback, so that what the check
    // that follows sees is what the plan says.
    private static async Task FinishHeldRollbacksAsync(
        Rig rig,
        Run run,
        (JournalTransaction Committed, Guid CommittedFile, JournalTransaction Open, Guid OpenFile) bystanders,
        string point)
    {
        for (int attempt = 0; ; attempt++)
        {
            var reading = rig.Read();
            var held = new List<Guid>();

            AddHeld(bystanders.Open.TransactionId, [bystanders.OpenFile]);
            AddHeld(run.Transaction.TransactionId, run.Created);

            if (held.Count is 0)
                return;

            held.ShouldAllBe(f => rig.IsPendingDeletion(f), point);
            attempt.ShouldBeLessThan(10, $"the rollbacks were never finished: {point}");

            if (attempt > 0)
                await Task.Delay(100);

            await rig.FinishRollbacksAsync();

            void AddHeld(JournalTransactionId id, IEnumerable<Guid> files)
            {
                if (reading.Transactions.TryGetValue(id, out var status) && status.State is JournalReadState.RollingBack)
                    held.AddRange(files.Where(rig.HasGroup));
            }
        }
    }

    private sealed class Run(JournalTransaction transaction)
    {
        public JournalTransaction Transaction { get; } = transaction;

        // The files whose groups were created, which happens only when the journal says that the add is confirmed.
        public List<Guid> Created { get; } = [];

        public bool HasDeletion { get; set; }

        // Whether the application's database commit ran, which happens only when the journal says that the staging is confirmed and the
        // attempt may start.
        public bool DatabaseCommitted { get; set; }

        public JournalCommitResult? Commit { get; set; }

        public JournalRollbackResult? Rollback { get; set; }
    }

    // What a scenario and its check need of the repository that the journal is over: the model of the journal's own harness, or the real owner.
    private abstract class Rig
    {
        public abstract JournalEngine Engine { get; }

        // The session that the last take started.
        public abstract JournalSession? Session { get; }

        // An add as a transaction makes it: under the file's lock, the journal first and the group only if the journal says so.
        public abstract Task<(JournalAddResult Result, Guid File)> TryAddAsync(JournalTransaction transaction);

        public abstract Guid CreateExistingFile();

        public abstract bool HasGroup(Guid fileGuid);

        // Whether the group is there with its whole-file delete marker, as a removal that could not move it leaves it.
        public abstract bool IsPendingDeletion(Guid fileGuid);

        // Finishes the rollbacks that are unfinished in memory, as the first step of a run does.
        public abstract Task FinishRollbacksAsync();

        public abstract JournalReaderTestHarness.Reading Read();

        public Dictionary<Guid, JournalFileStatus> Files()
        {
            var files = new Dictionary<Guid, JournalFileStatus>();
            Engine.CopyFilesTo(files);
            return files;
        }
    }

    private sealed class ModelRig(JournalEngineTestHarness h, JournalEngineTestHarness.Instance instance) : Rig
    {
        public override JournalEngine Engine => instance.Engine;

        public override JournalSession? Session => instance.Session;

        public override Task<(JournalAddResult Result, Guid File)> TryAddAsync(JournalTransaction transaction) => instance.TryAddAsync(transaction);

        public override Guid CreateExistingFile() => h.CreateExistingFile();

        public override bool HasGroup(Guid fileGuid) => h.HasGroup(fileGuid);

        // The model's groups are never held by anything outside the process.
        public override bool IsPendingDeletion(Guid fileGuid) => false;

        public override async Task FinishRollbacksAsync() => await instance.Engine.FinishRollbacksAsync();

        public override JournalReaderTestHarness.Reading Read() => h.Read();
    }

    private sealed class OwnerRig(RepoOwnerTestHarness h, RepoOwner owner) : Rig
    {
        public override JournalEngine Engine => owner.Journal;

        public override JournalSession? Session => owner.JournalSession;

        public override Task<(JournalAddResult Result, Guid File)> TryAddAsync(JournalTransaction transaction)
        {
            return RepoOwnerTestHarness.TryAddAsync(owner, transaction);
        }

        public override Guid CreateExistingFile() => h.CreateExistingFile();

        public override bool HasGroup(Guid fileGuid) => h.HasGroup(fileGuid);

        public override bool IsPendingDeletion(Guid fileGuid) => owner.Groups.GetState(fileGuid) is RepoGroupState.PendingDeletion;

        public override async Task FinishRollbacksAsync()
        {
            owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

            using (run)
                await owner.Journal.FinishRollbacksAsync(run!.CancellationToken);
        }

        public override JournalReaderTestHarness.Reading Read() => h.ReadJournal();
    }
}
