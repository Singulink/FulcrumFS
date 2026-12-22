using FulcrumFS.Journal;

namespace FulcrumFS;

// The rollback of transactions that are idle (the plan's 5.4, decision 177), as the journal makes it for the first step of a run: which transactions
// it takes, the one hold in which a call or the rollback comes first, and what it leaves in memory and in the journal.
[PrefixTestClass]
public sealed class JournalEngineIdleTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan Limit = new JournalEngineOptions().LongestTransactionIdle;

    [TestMethod]
    public async Task RollBackIdle_BeginsTheRollbackOfEveryOpenTransactionThatIsIdleForLongerThanTheLimit_AndOfNoOther()
    {
        var h = await JournalEngineTestHarness.StartedAsync();

        // Three that are not staged and through which no call is being made, one with a call under way, and one that is staged.
        var adding = await IdleAsync(h, adds: 2);
        var writtenOut = await IdleAsync(h, adds: 1, deletions: 1);
        var empty = await IdleAsync(h, adds: 0, deletions: 1);
        var inCall = await h.Main.OpenAsync();
        var staged = await h.Main.StagedAsync();
        h.Engine.EndCall(staged);

        var files = h.Main.FilesOf(adding);

        // Over the limit is more than the limit.
        h.Time.Advance(Limit);
        h.Engine.RollBackIdle().ShouldBe(0);

        h.Time.Advance(Tick);
        var young = await IdleAsync(h, adds: 1);
        bool testedUnderTheLock = true;
        int tested = 0;

        h.Engine.StepHook = (step, id) =>
        {
            if (step is JournalStep.IdleTested)
            {
                tested++;
                testedUnderTheLock &= h.Engine.Lock.IsHeldByCurrentThread;
            }
        };

        h.Engine.RollBackIdle().ShouldBe(3);

        // The test and the U are one hold of the journal lock, so no call begins between them.
        (tested, testedUnderTheLock).ShouldBe((3, true));
        new[] { adding, writtenOut, empty }.ShouldAllBe(t => t.IsFinished && t.IsRolledBackAsIdle && t.PendingDeletionCount == 0);
        new[] { inCall, staged, young }.ShouldAllBe(t => !t.IsFinished && !t.IsRolledBackAsIdle);

        // One with lines is a rollback that is unfinished and that no thread is making: nothing has been removed yet. One with nothing in the
        // journal has nothing to undo.
        (adding.State, adding.IsBusy, h.Kinds(adding)).ShouldBe((JournalTransactionState.RollingBack, false, "AAU"));
        (writtenOut.State, writtenOut.IsBusy, h.Kinds(writtenOut)).ShouldBe((JournalTransactionState.RollingBack, false, "AU"));
        (empty.State, h.Kinds(empty), h.Engine.IsInMemory(empty.TransactionId)).ShouldBe((JournalTransactionState.RolledBack, string.Empty, false));
        h.Main.FilesOf(adding).ShouldBe(files, ignoreOrder: true);
        files.ShouldAllBe(f => h.HasGroup(f));

        // The next part of the step finishes them, and nothing is rolled back twice.
        h.Engine.RollBackIdle().ShouldBe(0);
        (await h.Engine.FinishRollbacksAsync()).ShouldBe(new JournalRollbacksResult(IsOwner: true, 2, 0));
        (adding.State, h.Kinds(adding), h.Engine.IsInMemory(adding.TransactionId)).ShouldBe((JournalTransactionState.RolledBack, "AAUE", false));
        files.ShouldAllBe(f => !h.HasGroup(f));
        h.Engine.TransactionCount.ShouldBe(3);
    }

    [TestMethod]
    public async Task RollBackIdle_CountsTheTimeFromTheEndOfTheLastCall_AndNotWhileOneIsUnderWay()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await IdleAsync(h, adds: 1);

        // A call that lasts for longer than the limit, and came just before it was over.
        h.Time.Advance(Limit);
        h.Engine.BeginCall(transaction);
        h.Time.Advance(10 * Limit);
        h.Engine.RollBackIdle().ShouldBe(0);

        // Its end is when the time begins, whatever the call did.
        h.Engine.EndCall(transaction);
        h.Engine.RollBackIdle().ShouldBe(0);
        h.Time.Advance(Limit);
        h.Engine.RollBackIdle().ShouldBe(0);
        transaction.State.ShouldBe(JournalTransactionState.Open);

        h.Time.Advance(Tick);
        h.Engine.RollBackIdle().ShouldBe(1);
        transaction.State.ShouldBe(JournalTransactionState.RollingBack);

        // What the caller asks for after that changes nothing.
        h.Engine.BeginCall(transaction);
        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.TransactionEnded);
        (await h.Engine.AddAsync(transaction, JournalEngineTestHarness.NewFile())).ShouldBe(JournalAddResult.TransactionEnded);
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.TransactionEnded);
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);
        h.Engine.EndCall(transaction);
        h.Kinds(transaction).ShouldBe("AU");
    }

    [TestMethod]
    public async Task RollBackIdle_LeavesATransactionWhoseCallComesAfterTheFirstLook()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var first = await IdleAsync(h, adds: 1);
        var second = await IdleAsync(h, adds: 1);
        JournalTransaction? called = null;

        h.Time.Advance(Limit + Tick);

        // Both are found idle at the first look. While one of them is being ended, a call of the other comes. The hook is raised with the journal lock
        // held, which the note of a call needs, so the note is written here as the call writes it once it has the lock.
        h.Engine.StepHook = (step, id) =>
        {
            if (step is JournalStep.IdleTested && called is null)
            {
                called = id == first.TransactionId ? second : first;
                called.IsInCall = true;
            }
        };

        h.Engine.RollBackIdle().ShouldBe(1);

        called.ShouldNotBeNull().State.ShouldBe(JournalTransactionState.Open);
        (h.Kinds(called), called.IsRolledBackAsIdle).ShouldBe(("A", false));
    }

    [TestMethod]
    public async Task RollBackIdle_AgainstCallsThatComeAtTheSameMoment_EitherLeavesTheTransactionOrIsFoundByTheCall()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        int rolledBack = 0;
        int left = 0;

        for (int round = 0; round < 200; round++)
        {
            var transaction = await IdleAsync(h, adds: 0, deletions: 1);
            var file = h.CreateExistingFile();
            using var start = new Barrier(2);

            h.Time.Advance(Limit + Tick);

            var call = Task.Run(() =>
            {
                start.SignalAndWait();
                h.Engine.BeginCall(transaction);

                return h.Engine.Delete(transaction, file);
            });

            start.SignalAndWait();
            int count = h.Engine.RollBackIdle();

            // Never both: a call that goes on in a transaction that is being rolled back, or a rollback under a call.
            (await call).ShouldBe(count is 1 ? JournalDeleteResult.TransactionEnded : JournalDeleteResult.Recorded);

            if (count is 1)
                rolledBack++;
            else
                left++;

            h.Engine.EndCall(transaction);
            await h.Engine.RollbackAsync(transaction);
        }

        (rolledBack + left, h.Engine.TransactionCount, h.Engine.HeldDeletionCount).ShouldBe((200, 0, 0));
    }

    [TestMethod]
    public async Task RollBackIdle_WhoseAppendFails_OrInASessionThatHasEnded_ChangesNothingInMemory()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var first = await IdleAsync(h, adds: 1);
        var second = await IdleAsync(h, adds: 1);

        h.Time.Advance(Limit + Tick);
        h.Main.FailAppendsFrom(0);

        // The first U cannot be appended, which ends the session: the next session start finds both not staged and rolls them back.
        h.Engine.RollBackIdle().ShouldBe(0);

        (first.State, second.State, h.Main.Session!.EndReason)
            .ShouldBe((JournalTransactionState.Open, JournalTransactionState.Open, JournalSessionEndReason.AppendFailed));
        (first.IsRolledBackAsIdle, second.IsRolledBackAsIdle).ShouldBe((false, false));
        h.Engine.RollBackIdle().ShouldBe(0);
        (h.Kinds(first), h.Kinds(second)).ShouldBe(("A", "A"));

        (await h.Main.TakeAsync()).TransactionsRolledBack.ShouldBe(2);
    }

    [TestMethod]
    public async Task RollBackIdle_OfATransactionWhoseSessionEndsBeforeItsGroupsAreRemoved_IsFinishedByTheNextSessionStart()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await IdleAsync(h, adds: 1);
        var file = h.Main.FilesOf(transaction).ShouldHaveSingleItem();

        h.Time.Advance(Limit + Tick);
        h.Engine.RollBackIdle().ShouldBe(1);

        var start = await h.Main.TakeAsync();

        // Its U was read, so it is a rollback to finish and not one that the start decides.
        (start.TransactionsRolledBack, start.RollbacksFinished, h.HasGroup(file)).ShouldBe((0, 1, false));
        (transaction.IsFinished, transaction.IsRolledBackAsIdle).ShouldBe((true, true));
    }

    // A transaction with the specified number of added files and of deletions, not staged, whose last call has ended.
    private static async Task<JournalTransaction> IdleAsync(JournalEngineTestHarness h, int adds, int deletions = 0)
    {
        var transaction = await h.Main.OpenAsync(adds, deletions);
        h.Engine.EndCall(transaction);

        return transaction;
    }
}
