using FulcrumFS.Journal;

namespace FulcrumFS;

// The commit of the journal (the plan's 5.4): C with the time, confirmed if the transaction holds a deletion, and what of the late commit
// is the journal's alone, with no take of the lock in it. Every case of the late commit in which a session ends and the lock is taken again, or
// is not, is tested on the real owner (RepoOwnerLateCommitTests): the take is the owner's, and so is the moment at which it knows that a
// session has ended.
[PrefixTestClass]
public sealed class JournalEngineCommitTests
{
    [TestMethod]
    public async Task Commit_ThatOnlyAdds_AppendsItsLine_AndWaitsForNoFlushAndNoOwnershipCheck()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync(adds: 2);
        var files = h.Main.FilesOf(transaction);
        int flushes = 0;
        int checks = h.Main.Hold!.Checks;

        h.Main.Session!.StepHook = (step, _) => flushes += step is JournalSessionStep.Flushing ? 1 : 0;
        h.Time.Advance(TimeSpan.FromMilliseconds(2500));

        var result = await h.Engine.CommitAsync(transaction);

        (result.Outcome, result.IsCommitted, result.CompletionFailed).ShouldBe((JournalCommitOutcome.Committed, true, false));
        (flushes, h.Main.Hold.Checks).ShouldBe((0, checks));

        // The time of the system clock at commit, to the second.
        h.LinesOf(transaction)[^1].ShouldBe(JournalSegmentLine.Committed(transaction.TransactionId, h.UtcNow));
        h.LinesOf(transaction)[^1].Time.ShouldBe(JournalEngineTestHarness.StartTime.UtcDateTime.AddSeconds(2));
        h.Kinds(transaction).ShouldBe("AASC");
        h.StateOf(transaction).ShouldBe(JournalReadState.Committed);

        // The transaction is finished: its files left the set in the hold that appended the line, and their groups are files.
        (transaction.State, h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((JournalTransactionState.Committed, 0, 0));
        files.ShouldAllBe(f => h.HasGroup(f));

        // The line is not on disk for certain. A power loss that drops it leaves the transaction staged, which the next session start makes lost.
        var segment = h.Main.ActiveSegment;
        segment.FlushedLength.ShouldBeLessThan(segment.Length);
    }

    [TestMethod]
    public async Task Commit_ThatHoldsADeletion_WaitsForTheConfirmedFlushOfItsLine()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync(adds: 1, deletions: 1);
        var events = new List<string>();
        int? filesAtAppend = null;

        h.Main.Session!.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending or JournalSessionStep.Flushing)
                events.Add(step is JournalSessionStep.Appending ? "append" : "flush");
        };

        h.Main.Hold!.Checking = () => events.Add("check");

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.CommitAppended)
                filesAtAppend = h.Engine.FileCount;
        };

        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        events.ShouldBe(["append", "flush", "check"]);
        filesAtAppend.ShouldBe(0);
        h.Kinds(transaction).ShouldBe("ADSC");

        var segment = h.Main.ActiveSegment;
        segment.FlushedLength.ShouldBe(segment.Length);
    }

    [TestMethod]
    public async Task Commit_IsMadeOnce_AndACallThatComesAfterItIsToldWhatItCameTo()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();

        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyCommitted);

        h.Kinds(transaction).ShouldBe("ASC");
    }

    [TestMethod]
    public async Task LateCommit_AfterARunHasForgottenTheLostTransaction_StillAppendsItsLine()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();
        var file = h.Main.FilesOf(transaction).Single();

        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Engine.EndOverAgeStaged().ShouldBe(1);

        // A run has written its lost file, and its carry is in place: the session no longer holds the transaction.
        h.Engine.ForgetLost([transaction.TransactionId]).ShouldBe(1);
        (h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((0, 0));

        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        h.Engine.IsLateCommitNoted(transaction.TransactionId).ShouldBeTrue();
        (h.Kinds(transaction), h.HasGroup(file)).ShouldBe(("ASLC", true));
    }

    [TestMethod]
    public async Task LateCommit_IsHonoured_ForATransactionThatBecameLostByADisposeWithAnAttemptInFlight()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();

        // A dispose while the outcome of the database commit is unknown: lost, not rolled back, and no rollback was accepted.
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        transaction.RollbackAccepted.ShouldBeFalse();

        // The stage object's commit after the transaction was disposed: the database commit it reports has happened.
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.Kinds(transaction).ShouldBe("ASLC");
    }

    [TestMethod]
    public async Task LateCommit_WhoseHostThrowsFromTheTake_NeverFailsLoudly()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();

        // The owner of a repository answers a take that failed and throws nothing. The journal does not rely on that: a commit returns after its
        // database commit whatever its host does. This is the one case here that the real owner cannot be made to show.
        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);
        h.Host.Taking = () => throw new InvalidOperationException("The host is broken.");

        var result = await h.Engine.CommitAsync(transaction);

        (result.Outcome, result.IsCommitted, result.CompletionFailed).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, true));
        result.Error.ShouldBeOfType<InvalidOperationException>();
        (await h.Engine.CommitAsync(transaction)).ShouldBe(result);
    }
}
