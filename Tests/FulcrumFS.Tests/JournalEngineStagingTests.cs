using FulcrumFS.Journal;

namespace FulcrumFS;

// Staging in the journal and the check that precedes each database commit attempt (the plan's 5.2 and 5.4): the deletions still in memory
// and S in one append, the confirmed flush and what follows each answer, the token, and the note of an attempt with its ownership check.
[PrefixTestClass]
public sealed class JournalEngineStagingTests
{
    [TestMethod]
    public async Task Stage_AppendsItsDeletionsAndItsLineInOneWrite_AndReturnsOnlyOnceThatIsFlushedAndOwnershipConfirmedAfterIt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1, deletions: 2);
        var events = new List<string>();
        JournalTransactionState? atAppend = null;

        h.Main.Session!.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending or JournalSessionStep.Flushing)
                events.Add(step is JournalSessionStep.Appending ? "append" : "flush");
        };

        h.Main.Hold!.Checking = () => events.Add("check");

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagingAppended)
                atAppend = transaction.State;
        };

        var result = await h.Engine.StageAsync(transaction);

        // One append, then the flush, then the check that begins after the flush has returned.
        (result.Outcome, result.Error).ShouldBe((JournalStageOutcome.Staged, null));
        events.ShouldBe(["append", "flush", "check"]);

        // Memory holds the state that the appended lines give: staged from the append of S, whether or not the line is confirmed yet.
        atAppend.ShouldBe(JournalTransactionState.Staged);
        (transaction.State, transaction.IsStagingConfirmed, transaction.IsKnownNotCommitted).ShouldBe((JournalTransactionState.Staged, true, true));

        h.Kinds(transaction).ShouldBe("ADDS");
        h.StateOf(transaction).ShouldBe(JournalReadState.Staged);

        // The file is still in the set, as one that a staged transaction is adding.
        h.Main.Files().Values.ShouldHaveSingleItem().Phase.ShouldBe(JournalFilePhase.Staged);
    }

    [TestMethod]
    public async Task Stage_BeforeItsLineIsConfirmed_LetsNoDatabaseCommitAttemptStart()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync();
        Exception? refused = null;

        h.Engine.StepHook = (step, _) =>
        {
            // S is appended and not flushed. An attempt that started here would let the database reference a file whose transaction another
            // owner could still find not staged.
            if (step is JournalStep.StagingAppended)
                refused = Should.Throw<InvalidOperationException>(() => h.Engine.TryBeginAttempt(transaction));
        };

        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        // INVARIANT 3: no attempt starts before S has had its confirmed flush.
        refused.ShouldNotBeNull();
        (transaction.AttemptInFlight, transaction.OutcomeUnknown).ShouldBe((false, false));

        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stage_WhoseFlushIsNotConfirmed_Fails_EndsTheTransactionWithItsSession_AndRollsNothingBack(bool notOwner)
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1, deletions: 1);
        var file = h.Main.FilesOf(transaction).Single();
        using var cancellation = new CancellationTokenSource();

        if (notOwner)
            h.Main.FailNextCheck();
        else
            h.Main.FailNextFlush();

        // Once S is appended, the staging no longer observes its token: a caller is never told "cancelled" about a transaction that is staged.
        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagingAppended)
                cancellation.Cancel();
        };

        var result = await h.Engine.StageAsync(transaction, cancellation.Token);

        result.Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        (result.Error is IOException).ShouldBe(!notOwner);
        h.Main.Session!.EndReason.ShouldBe(notOwner ? JournalSessionEndReason.LockGivenUp : JournalSessionEndReason.FlushFailed);

        // The transaction has ended with its session, and no database commit may run for it.
        (transaction.State, transaction.IsFinished, transaction.IsStagingConfirmed).ShouldBe((JournalTransactionState.Staged, true, false));
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);
        Should.Throw<InvalidOperationException>(() => { _ = h.Engine.CommitAsync(transaction); });

        // The library rolls nothing back and stages nothing again: the line is on disk, the group is where it was, and nothing was appended
        // after the S.
        h.Kinds(transaction).ShouldBe("ADS");
        (h.HasGroup(file), h.Host.Removals.Count).ShouldBe((true, 0));
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        h.Kinds(transaction).ShouldBe("ADS");

        // The next session start reads the S and holds the transaction as lost, also though its database commit never ran: it cannot know that.
        var start = await h.Main.TakeAsync();

        (start.Lost, start.TransactionsMadeLost, start.TransactionsRolledBack).ShouldBe((1, 1, 0));
        (h.StateOf(transaction), h.HasGroup(file), transaction.State).ShouldBe((JournalReadState.Lost, true, JournalTransactionState.Lost));
        h.Main.Files()[file].Phase.ShouldBe(JournalFilePhase.Lost);
    }

    [TestMethod]
    public async Task Stage_WhoseFlushOutlastsTheAgeLimit_SaysThatTheTransactionBecameLost_AndIsNotConfirmed()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1, deletions: 1);
        var file = h.Main.FilesOf(transaction).Single();
        var flushing = new RepoOwnerTestHarness.Gate();
        int flushes = 0;

        h.Main.Session!.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Flushing && Interlocked.Increment(ref flushes) is 1)
                flushing.Enter();
        };

        // The S is appended, and its flush hangs for longer than the longest database commit. A run ends the transaction as lost meanwhile.
        var staging = Task.Run(() => h.Engine.StageAsync(transaction).AsTask());
        flushing.WaitUntilReached();

        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Engine.EndOverAgeStaged().ShouldBe(1);
        transaction.State.ShouldBe(JournalTransactionState.Lost);

        // The flush returns, and is confirmed.
        flushing.Open();
        var result = await staging.WaitAsync(RepoOwnerTestHarness.Timeout);

        // Each result means one thing: the staging answers what the transaction is when its flush has returned, and does not say that it is
        // staged. The session goes on.
        (result.Outcome, result.Error, h.Main.Session.IsEnded).ShouldBe((JournalStageOutcome.BecameLost, null, false));
        (transaction.State, transaction.IsStagingConfirmed, transaction.IsFinished).ShouldBe((JournalTransactionState.Lost, false, true));

        // No database commit is started for it, and none is honoured, since none was started.
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.TransactionEnded);
        Should.Throw<InvalidOperationException>(() => { _ = h.Engine.CommitAsync(transaction); });

        // It is lost in the journal and in memory as any other, with its file kept until a run resolves it.
        (h.Kinds(transaction), h.HasGroup(file), h.Main.Files()[file].Phase).ShouldBe(("ADSL", true, JournalFilePhase.Lost));
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
    }

    [TestMethod]
    public async Task Stage_WhoseAppendFails_Fails_AndTheNextSessionStartRollsTheTransactionBack()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1, deletions: 1);
        var file = h.Main.FilesOf(transaction).Single();

        h.Main.FailAppendsFrom(0);

        var result = await h.Engine.StageAsync(transaction);

        (result.Outcome, result.Error is IOException).ShouldBe((JournalStageOutcome.SessionEnded, true));
        (h.Main.Session!.EndReason, transaction.State, transaction.IsFinished).ShouldBe((JournalSessionEndReason.AppendFailed, JournalTransactionState.Open, true));
        h.Kinds(transaction).ShouldBe("A");

        // The S was never appended, so the next session start finds the transaction not staged and rolls it back.
        await h.Main.TakeAsync();

        (h.StateOf(transaction), h.HasGroup(file), transaction.State).ShouldBe((JournalReadState.Ended, false, JournalTransactionState.Abandoned));
    }

    [TestMethod]
    public async Task Stage_WhoseTokenIsCancelledBeforeAnythingIsAppended_Throws_AndTheTransactionIsStillOpenWithEverythingItHeld()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1, deletions: 1);

        await Should.ThrowAsync<OperationCanceledException>(async () => await h.Engine.StageAsync(transaction, new CancellationToken(canceled: true)));

        (transaction.State, transaction.IsFinished, transaction.PendingDeletionCount).ShouldBe((JournalTransactionState.Open, false, 1));
        h.Kinds(transaction).ShouldBe("A");
        h.Main.Session!.IsEnded.ShouldBeFalse();

        // The caller can commit again, or add more first.
        await h.Main.AddAsync(transaction);
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        h.Kinds(transaction).ShouldBe("AADS");
    }

    [TestMethod]
    public async Task Stage_OfATransactionWhoseSessionHasEnded_Fails_AndWritesNothing()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1, deletions: 1);

        h.Main.Session!.End(JournalSessionEndReason.FlushFailed, new IOException("The volume has gone."));

        var result = await h.Engine.StageAsync(transaction);

        (result.Outcome, result.Error?.Message).ShouldBe((JournalStageOutcome.SessionEnded, "The volume has gone."));
        (transaction.State, h.Kinds(transaction)).ShouldBe((JournalTransactionState.Open, "A"));
    }

    [TestMethod]
    public async Task Stage_OfATransactionThatAddedAndDeletedNothing_WritesNothing_AndStagesItInMemory()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        int checks = h.Main.Hold!.Checks;

        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        (transaction.State, transaction.HasLines, h.Main.Hold.Checks).ShouldBe((JournalTransactionState.Staged, false, checks));
        h.Read().Lines.ShouldBeEmpty();

        // Nothing was flushed, so nothing confirmed ownership: the check before the first attempt makes its own.
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
        h.Main.Hold.Checks.ShouldBe(checks + 1);

        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (transaction.State, h.Engine.TransactionCount).ShouldBe((JournalTransactionState.Committed, 0));
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Stage_OfAStagedTransaction_Throws_AndOfAFinishedOne_SaysThatItHasEnded()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var staged = await h.Main.StagedAsync();
        var committed = await h.Main.StagedAsync();

        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        await Should.ThrowAsync<InvalidOperationException>(async () => await h.Engine.StageAsync(staged));
        (await h.Engine.StageAsync(committed)).Outcome.ShouldBe(JournalStageOutcome.TransactionEnded);
        (h.Kinds(staged), h.Kinds(committed)).ShouldBe(("AS", "ASC"));
    }

    [TestMethod]
    public async Task FirstAttempt_BegunByTheStaging_IsCoveredByItsConfirmedFlush_AndEveryLaterOneMakesAnOwnershipCheck()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync();
        int checks = h.Main.Hold!.Checks;
        bool notedInTheHoldThatConfirms = false;
        long appended = 0;

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagingAppended)
            {
                // The flush takes a while.
                appended = transaction.AttemptTimestamp;
                h.Time.Advance(TimeSpan.FromSeconds(5));
            }
            else if (step is JournalStep.AttemptChecked)
            {
                notedInTheHoldThatConfirms = h.Engine.Lock.IsHeldByCurrentThread && transaction.IsStagingConfirmed && !transaction.AttemptInFlight;
            }
        };

        // The staging begins the first attempt itself, in the hold in which it is confirmed: its confirmed flush is the ownership check of
        // that attempt, and no other check is made for it.
        (await h.Engine.StageAndBeginAttemptAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        (h.Main.Hold.Checks, notedInTheHoldThatConfirms).ShouldBe((checks + 1, true));
        (transaction.AttemptInFlight, transaction.OutcomeUnknown, transaction.IsKnownNotCommitted).ShouldBe((true, false, false));

        // The age of the staging is counted from the start of the attempt, not from the append of its line.
        transaction.AttemptTimestamp.ShouldBe(appended + TimeSpan.FromSeconds(5).Ticks);

        // The delegate threw an exception that the classifier calls definite: the staging is certainly not committed again.
        h.Engine.ReportAttemptFailed(transaction, isDefinite: true);
        transaction.IsKnownNotCommitted.ShouldBeTrue();

        // A second attempt is preceded by a check of its own, with nothing to flush.
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
        h.Main.Hold.Checks.ShouldBe(checks + 2);

        // "Unknown" is never taken back: an attempt that ends any other way makes the staging unknown for the rest of it.
        h.Engine.ReportAttemptFailed(transaction, isDefinite: false);
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
        h.Engine.ReportAttemptFailed(transaction, isDefinite: true);

        (h.Main.Hold.Checks, transaction.OutcomeUnknown, transaction.IsKnownNotCommitted).ShouldBe((checks + 3, true, false));
    }

    [TestMethod]
    public async Task Staging_LeavesNoCoverBehind_AnAttemptThatIsNotBegunByTheStagingItselfMakesItsOwnOwnershipCheck()
    {
        var h = await JournalEngineTestHarness.StartedAsync();

        // A staging that begins no attempt: the call that staged was cancelled before its database commit, or has no database commit.
        var first = await h.Main.StagedAsync();
        int checks = h.Main.Hold!.Checks;

        first.AttemptInFlight.ShouldBeFalse();
        h.Engine.TryBeginAttempt(first).ShouldBe(JournalAttemptResult.Started);
        h.Main.Hold.Checks.ShouldBe(checks + 1);

        // A staging that began its attempt, which was then given up before the database commit was called: nothing ran, so it certainly did
        // not commit. The attempt that comes after it is not covered either.
        var second = await h.Main.AttemptingAsync();

        h.Engine.ReportAttemptFailed(second, isDefinite: true);
        checks = h.Main.Hold.Checks;

        (second.AttemptInFlight, second.IsKnownNotCommitted).ShouldBe((false, true));
        h.Engine.TryBeginAttempt(second).ShouldBe(JournalAttemptResult.Started);
        h.Main.Hold.Checks.ShouldBe(checks + 1);

        // And when that check finds that the instance is no longer the owner, no attempt starts, whichever staging it was.
        var third = await h.Main.StagedAsync();

        h.Main.FailNextCheck();

        h.Engine.TryBeginAttempt(third).ShouldBe(JournalAttemptResult.SessionEnded);
        (third.AttemptInFlight, h.Main.Session!.EndReason).ShouldBe((false, JournalSessionEndReason.LockGivenUp));
    }

    [TestMethod]
    public async Task StagingThatBeginsAnAttempt_OfATransactionThatWroteNothing_MakesTheOwnershipCheckOfAnyAttempt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        int checks = h.Main.Hold!.Checks;

        // No line, so no confirmed flush that the attempt could stand on.
        (await h.Engine.StageAndBeginAttemptAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        (h.Main.Hold.Checks, transaction.AttemptInFlight, h.Kinds(transaction)).ShouldBe((checks + 1, true, string.Empty));

        // When that check fails, the staging says that the session has ended, and no attempt was begun.
        var other = h.Engine.Begin();

        h.Main.FailNextCheck();

        var result = await h.Engine.StageAndBeginAttemptAsync(other);

        (result.Outcome, other.AttemptInFlight, h.Main.Session!.IsEnded).ShouldBe((JournalStageOutcome.SessionEnded, false, true));
    }

    [TestMethod]
    public async Task StagingThatBeginsAnAttempt_WhoseSessionEndsOnceItsFlushIsConfirmed_BeginsNoAttempt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync();

        // The flush of the staging is confirmed, and before the staging has noted its attempt another operation meets a fault.
        h.Main.At(JournalStep.StagingFlushed, () => h.Main.Session!.End(JournalSessionEndReason.AppendFailed, new IOException("The volume is full.")));

        var result = await h.Engine.StageAndBeginAttemptAsync(transaction);

        // No database commit is started for a transaction whose session has ended. The next session start reads the S and holds the
        // transaction as lost.
        (result.Outcome, transaction.AttemptInFlight, transaction.State).ShouldBe((JournalStageOutcome.SessionEnded, false, JournalTransactionState.Staged));
        result.Error.ShouldBeOfType<IOException>();

        // The staging itself was confirmed: it is the note of the attempt that was not made.
        transaction.IsStagingConfirmed.ShouldBeTrue();
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);
        h.Kinds(transaction).ShouldBe("AS");
    }

    [TestMethod]
    public async Task Attempt_NotedAgainWithNoReportBetween_MakesTheStagingUnknown()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync();

        // The stage form: the library sees none of the framework's attempts, so each time the stage is asked for, another attempt is noted.
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
        transaction.OutcomeUnknown.ShouldBeFalse();

        h.Time.Advance(TimeSpan.FromMinutes(1));
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);

        // Two notes with no report between them: the first attempt did not end in a definite failure. And the time is counted from the last.
        (transaction.OutcomeUnknown, transaction.AttemptInFlight).ShouldBe((true, true));
        h.Time.GetElapsedTime(transaction.AttemptTimestamp).ShouldBe(TimeSpan.Zero);
    }

    [TestMethod]
    public async Task Attempt_WhoseOwnershipCheckFails_DoesNotStart_TakesItsNoteBack_AndTheSessionHasEnded()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();
        bool? notedBeforeTheCheck = null;

        h.Engine.ReportAttemptFailed(transaction, isDefinite: true);
        long before = transaction.AttemptTimestamp;

        h.Time.Advance(TimeSpan.FromSeconds(3));
        h.Main.FailNextCheck();

        int checks = h.Main.Hold!.Checks;

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.AttemptNoted)
                notedBeforeTheCheck = transaction.AttemptInFlight && !h.Engine.Lock.IsHeldByCurrentThread && h.Main.Hold.Checks == checks;
        };

        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);

        // The note was made under the journal lock, the check after that hold, and the note was taken back in a second hold: no attempt was
        // made, so the staging is still certainly not committed.
        notedBeforeTheCheck.ShouldBe(true);
        (transaction.AttemptInFlight, transaction.OutcomeUnknown, transaction.AttemptTimestamp).ShouldBe((false, false, before));
        (h.Main.Session!.EndReason, transaction.IsFinished).ShouldBe((JournalSessionEndReason.LockGivenUp, true));

        // Nothing was written for it, and no further attempt starts.
        h.Kinds(transaction).ShouldBe("AS");
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);
    }

    [TestMethod]
    public async Task Attempt_ForATransactionThatBecameLostOrWhoseSessionEnded_DoesNotStart_AndMakesNoCheck()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var overAge = await h.Main.AttemptingAsync();
        var ended = await h.Main.AttemptingAsync();

        // A run ends the first as lost, for its age.
        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Engine.TryBeginAttempt(ended).ShouldBe(JournalAttemptResult.Started);
        h.Engine.EndOverAgeStaged().ShouldBe(1);

        int checks = h.Main.Hold!.Checks;

        // INVARIANT 3: the library starts no database commit for a transaction that has become lost.
        h.Engine.TryBeginAttempt(overAge).ShouldBe(JournalAttemptResult.TransactionEnded);
        overAge.State.ShouldBe(JournalTransactionState.Lost);

        // Nor for one whose session has ended.
        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);
        h.Engine.TryBeginAttempt(ended).ShouldBe(JournalAttemptResult.SessionEnded);

        h.Main.Hold.Checks.ShouldBe(checks);

        // Nor for one that a session start ended as lost.
        await h.Main.TakeAsync();
        h.Engine.TryBeginAttempt(ended).ShouldBe(JournalAttemptResult.TransactionEnded);
        ended.State.ShouldBe(JournalTransactionState.Lost);
    }

    [TestMethod]
    public async Task Attempt_ForATransactionThatIsNotStaged_Throws()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync();

        Should.Throw<InvalidOperationException>(() => h.Engine.TryBeginAttempt(transaction));
        await Should.ThrowAsync<InvalidOperationException>(async () => await h.Engine.CommitAsync(transaction));

        h.Kinds(transaction).ShouldBe("A");
    }

    [TestMethod]
    public async Task Attempt_TheCheckAndTheNoteAreOneHold_SoNothingEndsTheTransactionBetweenThem()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync();
        var file = h.Main.FilesOf(transaction).Single();
        Task<JournalRollbackResult>? ending = null;
        bool lockHeld = false;
        bool endingWaited = false;
        bool notedAtTheCheck = true;

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.AttemptChecked)
            {
                // The check has passed and the start of the attempt has not been noted. A rollback that comes now, as a dispose on another
                // thread does, has to wait until it has been. If the check and the note were two holds, the rollback would be made between
                // them: it would find a staged transaction with no attempt in flight, roll it back and remove its files, and the database
                // commit that then starts would reference files that are gone.
                lockHeld = h.Engine.Lock.IsHeldByCurrentThread;
                notedAtTheCheck = transaction.AttemptInFlight;
                ending = Task.Run(() => h.Engine.RollbackAsync(transaction).AsTask());
                endingWaited = !ending.Wait(TimeSpan.FromMilliseconds(250));
            }
        };

        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);

        var result = await ending.ShouldNotBeNull().WaitAsync(RepoOwnerTestHarness.Timeout);

        (lockHeld, notedAtTheCheck, endingWaited).ShouldBe((true, false, true));

        // The attempt was in flight when the rollback came to look, so the transaction became lost and kept its files, and its commit is
        // honoured.
        (result.Outcome, transaction.State, transaction.RollbackAccepted).ShouldBe((JournalRollbackOutcome.BecameLost, JournalTransactionState.Lost, false));
        h.HasGroup(file).ShouldBeTrue();
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.Kinds(transaction).ShouldBe("ASLC");
    }
}
