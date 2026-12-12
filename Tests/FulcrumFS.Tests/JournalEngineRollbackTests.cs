using FulcrumFS.Journal;

namespace FulcrumFS;

// Rollback and dispose in the journal, and becoming lost (the plan's 5.4): U, the groups removed under the files' locks, and E; the
// confirmed U of a transaction whose S was appended; B after a report; L for a staged transaction that may have committed; and the row for a
// transaction whose session has ended, which is nothing, and no take.
[PrefixTestClass]
public sealed class JournalEngineRollbackTests
{
    [TestMethod]
    public async Task Rollback_OfATransactionThatWasNeverStaged_AppendsU_RemovesItsGroups_AndAppendsE_WithNoFlushAndNoCheck()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 2, deletions: 1);
        var files = h.Main.FilesOf(transaction);
        var events = new List<string>();
        int checks = h.Main.Hold!.Checks;

        h.Main.Session!.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending or JournalSessionStep.Flushing)
                events.Add(step is JournalSessionStep.Appending ? "append" : "flush");
        };

        h.Host.Removing = _ => events.Add("remove");

        var result = await h.Engine.RollbackAsync(transaction);

        // No ownership check: nothing references its files, and another owner that read its lines rolls the same transaction back.
        (result.Outcome, result.Error, result.IsLeftToRun).ShouldBe((JournalRollbackOutcome.RolledBack, null, false));
        events.ShouldBe(["append", "remove", "remove", "append"]);
        h.Main.Hold.Checks.ShouldBe(checks);

        // The deletion lines of a rolled-back transaction mean nothing: none was written, and the file it meant to delete is where it was.
        h.Kinds(transaction).ShouldBe("AAUE");
        h.StateOf(transaction).ShouldBe(JournalReadState.Ended);
        files.ShouldAllBe(f => !h.HasGroup(f));
        h.Host.Removals.ShouldBe(files, ignoreOrder: true);

        (transaction.State, transaction.IsFinished, h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((JournalTransactionState.RolledBack, true, 0, 0));
    }

    [TestMethod]
    public async Task Rollback_OfATransactionWithNothingInTheJournal_WritesNothing()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();

        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        (transaction.State, h.Engine.TransactionCount).ShouldBe((JournalTransactionState.RolledBack, 0));
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Rollback_OfAStagedTransactionKnownNotToHaveCommitted_RemovesNoGroupBeforeItsUIsConfirmed()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync(adds: 2);
        var files = h.Main.FilesOf(transaction);
        var events = new List<string>();
        (JournalTransactionState State, int Groups, bool Accepted)? atAppend = null;

        h.Main.Session!.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending or JournalSessionStep.Flushing)
                events.Add(step is JournalSessionStep.Appending ? "append" : "flush");
        };

        h.Main.Hold!.Checking = () => events.Add("check");
        h.Host.Removing = _ => events.Add("remove");

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.RollbackAppended)
                atAppend = (transaction.State, files.Count(h.HasGroup), transaction.RollbackAccepted);
        };

        // No attempt was noted since the staging, so the library knows that no attempt can have committed.
        var result = await h.Engine.RollbackAsync(transaction);

        // INVARIANT: no group is removed for a staged transaction before its U is confirmed. Another owner may have found the transaction
        // staged, and finishes the same rollback only if it reads the U.
        result.Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        events.ShouldBe(["append", "flush", "check", "remove", "remove", "append"]);
        atAppend.ShouldBe((JournalTransactionState.RollingBack, 2, true));

        h.Kinds(transaction).ShouldBe("AASUE");
        files.ShouldAllBe(f => !h.HasGroup(f));
        (transaction.State, h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((JournalTransactionState.RolledBack, 0, 0));
    }

    [TestMethod]
    public async Task Rollback_OfAStagedTransaction_WhoseEveryAttemptFailedDefinitely_RollsItBack()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();
        var file = h.Main.FilesOf(transaction).Single();

        h.Engine.ReportAttemptFailed(transaction, isDefinite: true);
        h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
        h.Engine.ReportAttemptFailed(transaction, isDefinite: true);

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (h.Kinds(transaction), h.HasGroup(file)).ShouldBe(("ASUE", false));
    }

    [TestMethod]
    [DataRow("in flight")]
    [DataRow("unknown")]
    [DataRow("unknown then definite")]
    public async Task Rollback_OfAStagedTransactionThatMayHaveCommitted_MakesItLost_WithAnLLineInTheSameHold(string attempt)
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync(adds: 2, deletions: 1);
        var files = h.Main.FilesOf(transaction);
        int appends = 0;
        int flushes = 0;
        int checks = h.Main.Hold!.Checks;

        if (attempt is not "in flight")
            h.Engine.ReportAttemptFailed(transaction, isDefinite: false);

        if (attempt is "unknown then definite")
        {
            // The first attempt timed out after it landed, and the retry failed on a duplicate key precisely because it had.
            h.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
            h.Engine.ReportAttemptFailed(transaction, isDefinite: true);
            checks++;
        }

        h.Main.Session!.StepHook = (step, _) =>
        {
            appends += step is JournalSessionStep.Appending ? 1 : 0;
            flushes += step is JournalSessionStep.Flushing ? 1 : 0;
        };

        h.Time.Advance(TimeSpan.FromSeconds(90));

        var result = await h.Engine.RollbackAsync(transaction);

        // Lost, never rolled back: one line, not flushed, and no check.
        (result.Outcome, result.FilesAreIndeterminate, result.IsLeftToRun).ShouldBe((JournalRollbackOutcome.BecameLost, true, false));
        (appends, flushes, h.Main.Hold.Checks, h.Host.Removals.Count).ShouldBe((1, 0, checks, 0));

        h.LinesOf(transaction)[^1].ShouldBe(JournalSegmentLine.Lost(transaction.TransactionId, h.UtcNow));
        h.Kinds(transaction).ShouldBe("AADSL");
        h.StateOf(transaction).ShouldBe(JournalReadState.Lost);

        // The transaction is finished. The files it added stay in the set, marked lost, until a run has written its lost file, and a monotonic
        // reading says when it became lost.
        (transaction.State, transaction.IsFinished, transaction.RollbackAccepted).ShouldBe((JournalTransactionState.Lost, true, false));
        h.Main.FilesOf(transaction).ShouldBe(files, ignoreOrder: true);
        h.Main.Files().Values.ShouldAllBe(s => s.Phase == JournalFilePhase.Lost && s.CanStillBeReferenced && !s.HoldsDeletions);
        files.ShouldAllBe(f => h.HasGroup(f));

        h.Engine.TryGetLostTimestamp(transaction.TransactionId, out long lostAt).ShouldBeTrue();
        lostAt.ShouldBe(h.Time.GetTimestamp());

        // A second rollback, and a dispose after a rollback, find it lost and do nothing.
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        h.Kinds(transaction).ShouldBe("AADSL");
    }

    [TestMethod]
    public async Task Rollback_OnTheCallersWord_RollsBackAStagedTransactionWhoseOutcomeIsUnknown()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();
        var file = h.Main.FilesOf(transaction).Single();

        // The rollback of the stage object: a hook reports that the database rolled back.
        (await h.Engine.RollbackAsync(transaction, callerKnowsNotCommitted: true)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        (h.Kinds(transaction), h.HasGroup(file), transaction.RollbackAccepted).ShouldBe(("ASUE", false, true));
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rollback_OfAStagedTransaction_WhoseUIsNotConfirmed_RemovesNothing_AndTheNextSessionFinishesIt(bool notOwner)
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync(adds: 2);
        var files = h.Main.FilesOf(transaction);

        if (notOwner)
            h.Main.FailNextCheck();
        else
            h.Main.FailNextFlush();

        // A dispose never throws for this, and the token of the confirmation is not observed.
        var result = await h.Engine.RollbackAsync(transaction, cancellationToken: new CancellationToken(canceled: true));

        (result.Outcome, result.FilesAreIndeterminate).ShouldBe((JournalRollbackOutcome.SessionEnded, false));
        h.Main.Session!.EndReason.ShouldBe(notOwner ? JournalSessionEndReason.LockGivenUp : JournalSessionEndReason.FlushFailed);

        // Nothing was removed: another owner may hold the transaction as lost.
        files.ShouldAllBe(f => h.HasGroup(f));
        h.Host.Removals.ShouldBeEmpty();
        (transaction.State, transaction.IsBusy, transaction.RollbackAccepted, transaction.IsFinished).ShouldBe((JournalTransactionState.RollingBack, false, true, true));
        h.Kinds(transaction).ShouldBe("AASU");

        // The next session reads the U and finishes the rollback, which is safe: a U is appended only once the transaction is known not to
        // have committed.
        var start = await h.Main.TakeAsync();

        (start.TransactionsRolledBack, start.TransactionsMadeLost, start.RollbacksFinished).ShouldBe((0, 0, 1));
        files.ShouldAllBe(f => !h.HasGroup(f));
        (h.StateOf(transaction), h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((JournalReadState.Ended, 0, 0));

        // A commit that still arrives is refused: its rollback had been accepted.
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
    }

    [TestMethod]
    public async Task Rollback_OfAStagedTransaction_WhoseUnconfirmedUDoesNotSurvive_IsHeldAsLostByTheNextSession_AndNoCommitIsHonoured()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync();
        var file = h.Main.FilesOf(transaction).Single();

        h.Main.FailNextFlush();
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // A power loss drops the U, which was never flushed.
        var segment = h.Main.ActiveSegment;
        var crashed = h.Main;
        var restarted = h.Restart(crashed);

        h.Truncate(segment.File.Name, segment.Length - JournalSegmentFormat.StateLineLength);
        h.Kinds(transaction).ShouldBe("AS");

        var start = await restarted.TakeAsync();

        start.TransactionsMadeLost.ShouldBe(1);
        (h.StateOf(transaction), h.HasGroup(file)).ShouldBe((JournalReadState.Lost, true));
        restarted.Files()[file].Phase.ShouldBe(JournalFilePhase.Lost);

        // The transaction object of the instance that rolled it back refuses a commit, whatever the rollback came to.
        (await crashed.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
    }

    [TestMethod]
    public async Task Rollback_OfAStagedTransactionThatARunHasReported_AppendsB_AndRemovesNoGroup()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync(adds: 2, deletions: 1);
        var files = h.Main.FilesOf(transaction);
        int flushes = 0;
        int checks = h.Main.Hold!.Checks;

        h.Engine.TryMarkReported(transaction.TransactionId).ShouldBeTrue();
        h.Main.Files().Values.ShouldAllBe(s => s.IsReported && !s.HoldsDeletions);

        h.Main.Session!.StepHook = (step, _) => flushes += step is JournalSessionStep.Flushing ? 1 : 0;
        h.Time.Advance(TimeSpan.FromSeconds(7));

        var result = await h.Engine.RollbackAsync(transaction);

        // Its groups may have copies in the chains, so they are not removed directly: B with the time, not flushed, and its files leave the set
        // in the same hold. A run takes each of its adds as a deletion recorded at that time.
        (result.Outcome, result.IsLeftToRun).ShouldBe((JournalRollbackOutcome.SentThroughRun, true));
        (flushes, h.Main.Hold.Checks, h.Host.Removals.Count).ShouldBe((0, checks, 0));

        h.LinesOf(transaction)[^1].ShouldBe(JournalSegmentLine.RolledBackAfterReport(transaction.TransactionId, h.UtcNow));
        h.Kinds(transaction).ShouldBe("AADSB");
        h.StateOf(transaction).ShouldBe(JournalReadState.RolledBackAfterReport);

        files.ShouldAllBe(f => h.HasGroup(f));
        (transaction.State, h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((JournalTransactionState.RolledBack, 0, 0));
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
    }

    [TestMethod]
    public async Task Mark_AndTheBeginningOfARollback_AreOneHold_SoATransactionGetsBOrU_NeverBoth()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync();
        bool? markedAfterU = null;

        // A run tries to mark the transaction just after its rollback has begun to remove its groups directly.
        h.Engine.StepHook = (step, id) =>
        {
            if (step is JournalStep.RollbackAppended)
                markedAfterU = h.Engine.TryMarkReported(id);
        };

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        markedAfterU.ShouldBe(false);
        h.Kinds(transaction).ShouldBe("ASUE");

        // A transaction that is not staged is never marked either.
        var open = await h.Main.OpenAsync();
        h.Engine.TryMarkReported(open.TransactionId).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Rollback_OfAFinishedTransaction_DoesNothing_AndSaysHowItEnded()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var committed = await h.Main.AttemptingAsync();
        var rolledBack = await h.Main.OpenAsync();
        var abandoned = await h.Main.OpenAsync();

        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Engine.RollbackAsync(rolledBack)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        (await h.Engine.RollbackAsync(committed)).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyCommitted);
        (await h.Engine.RollbackAsync(rolledBack)).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);

        h.Main.Hold!.GiveUp();
        await h.Main.TakeAsync();

        // One that a session start abandoned was rolled back by that start.
        (await h.Engine.RollbackAsync(abandoned)).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);
        (h.Kinds(committed), h.StateOf(rolledBack), h.StateOf(abandoned)).ShouldBe(("ASC", null, JournalReadState.Ended));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rollback_OfATransactionWhoseSessionHasEnded_DoesNothing_WritesNothing_AndMakesNoTake(bool staged)
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = staged ? await h.Main.StagedAsync(adds: 2) : await h.Main.OpenAsync(adds: 2);
        var files = h.Main.FilesOf(transaction);
        int takes = 0;

        h.Host.Taking = () =>
        {
            takes++;
            return new(new RepoLockResult(RepoLockStatus.Held));
        };

        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);
        string before = h.Kinds(transaction);

        var result = await h.Engine.RollbackAsync(transaction);

        // The journal decides at the next session start. A take here would start a session whose only effect on this transaction is to end it.
        (result.Outcome, takes, h.Host.Removals.Count).ShouldBe((JournalRollbackOutcome.SessionEnded, 0, 0));

        // A staged transaction with no attempt noted is known not to have committed, so its rollback is accepted even though it did nothing.
        (h.Kinds(transaction), transaction.State, transaction.RollbackAccepted).ShouldBe((before, staged ? JournalTransactionState.Staged : JournalTransactionState.Open, staged));
        h.Main.FilesOf(transaction).ShouldBe(files, ignoreOrder: true);
        files.ShouldAllBe(f => h.HasGroup(f));

        h.Host.Taking = null;
        await h.Main.TakeAsync();

        // Not staged is rolled back, and staged is lost.
        h.StateOf(transaction).ShouldBe(staged ? JournalReadState.Lost : JournalReadState.Ended);
        files.ShouldAllBe(f => h.HasGroup(f) == staged);

        // A commit that still arrives is refused when the rollback was accepted.
        if (staged)
            (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
    }

    [TestMethod]
    public async Task Rollback_ThatIsCancelledWhileItWaitsForAFilesLock_ReturnsHowFarItGot_AndARunFinishesIt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync(adds: 2);
        var files = h.Main.FilesOf(transaction);
        using var cancellation = new CancellationTokenSource();

        // Something holds the lock of one of the files, as a variant pipeline can for minutes.
        var held = await h.Host.FileLocks.LockAsync(files[1]);

        h.Host.Removing = _ => cancellation.Cancel();

        var result = await h.Engine.RollbackAsync(transaction, cancellationToken: cancellation.Token);

        // The rollback does not throw the cancellation. Its U was confirmed, one group is gone, and the rest is left in memory for a run:
        // never lost.
        (result.Outcome, result.IsCancelled, result.IsLeftToRun).ShouldBe((JournalRollbackOutcome.Unfinished, true, true));
        (transaction.State, transaction.IsBusy).ShouldBe((JournalTransactionState.RollingBack, false));
        h.Kinds(transaction).ShouldBe("AASU");

        var left = h.Main.FilesOf(transaction).ShouldHaveSingleItem();
        (h.HasGroup(left), files.Count(h.HasGroup)).ShouldBe((true, 1));

        held.Dispose();
        h.Host.Removing = null;

        var finished = await h.Engine.FinishRollbacksAsync();

        (finished.Finished, finished.Unfinished).ShouldBe((1, 0));
        (h.Kinds(transaction), h.HasGroup(left), h.Engine.TransactionCount).ShouldBe(("AASUE", false, 0));
    }

    [TestMethod]
    public async Task Rollback_WithATokenThatIsAlreadyCancelled_OfAStagedTransactionKnownNotToHaveCommitted_IsNeverLost()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.StagedAsync();

        var result = await h.Engine.RollbackAsync(transaction, cancellationToken: new CancellationToken(canceled: true));

        // Rolled back, or left unfinished with its confirmed U for a run.
        result.Outcome.ShouldBeOneOf(JournalRollbackOutcome.RolledBack, JournalRollbackOutcome.Unfinished);
        h.StateOf(transaction).ShouldBeOneOf(JournalReadState.RollingBack, JournalReadState.Ended);
        transaction.State.ShouldBeOneOf(JournalTransactionState.RollingBack, JournalTransactionState.RolledBack);

        var segment = h.Main.ActiveSegment;
        segment.FlushedLength.ShouldBeGreaterThanOrEqualTo(segment.Length - JournalSegmentFormat.StateLineLength);

        (await h.Engine.FinishRollbacksAsync()).Unfinished.ShouldBe(0);
        h.StateOf(transaction).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public async Task Rollback_WhoseSessionEndsWhileItRemovesGroups_RemovesNothingMore_AndTheNextSessionFinishesIt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 3);
        var files = h.Main.FilesOf(transaction);
        int removals = 0;

        // A health check on another thread fails while the first group is being removed.
        h.Host.Removing = _ =>
        {
            if (++removals is 1)
                h.Main.Hold!.GiveUp();
        };

        var result = await h.Engine.RollbackAsync(transaction);

        // An instance that has found that it is no longer the owner changes nothing more, in the repository or in the set.
        (result.Outcome, removals, files.Count(h.HasGroup)).ShouldBe((JournalRollbackOutcome.SessionEnded, 1, 2));
        (transaction.State, transaction.IsBusy, h.Main.FilesOf(transaction).Count).ShouldBe((JournalTransactionState.RollingBack, false, 3));
        h.Kinds(transaction).ShouldBe("AAAU");

        h.Host.Removing = null;
        var start = await h.Main.TakeAsync();

        (start.RollbacksFinished, files.Count(h.HasGroup), h.Engine.FileCount).ShouldBe((1, 0, 0));
        h.StateOf(transaction).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public async Task Rollback_WhoseEndLineCannotBeAppended_HasRemovedItsGroups_AndTheNextSessionFindsNothingLeft()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1);
        var file = h.Main.FilesOf(transaction).Single();

        // The U is appended, and the E is not.
        h.Main.FailAppendsFrom(1);

        var result = await h.Engine.RollbackAsync(transaction);

        (result.Outcome, h.HasGroup(file), h.Main.Session!.EndReason).ShouldBe((JournalRollbackOutcome.SessionEnded, false, JournalSessionEndReason.AppendFailed));
        h.Kinds(transaction).ShouldBe("AU");

        var start = await h.Main.TakeAsync();

        (start.RollbacksFinished, h.StateOf(transaction)).ShouldBe((1, JournalReadState.Ended));
    }

    [TestMethod]
    public async Task Rollback_WhoseFirstLineCannotBeAppended_RemovesNothing()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync();
        var staged = await h.Main.AttemptingAsync();
        var files = h.Main.Files().Keys.ToList();

        h.Main.FailAppendsFrom(0);

        // The U of the first, and then the L of the second in a session that the first failure ended.
        (await h.Engine.RollbackAsync(open)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        (await h.Engine.RollbackAsync(staged)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        (open.State, staged.State, h.Host.Removals.Count).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged, 0));
        files.ShouldAllBe(f => h.HasGroup(f));
        (h.Kinds(open), h.Kinds(staged)).ShouldBe(("A", "AS"));
    }

    [TestMethod]
    public async Task Lost_WhoseLineCannotBeAppended_ChangesNothingInMemory_AndTheNextSessionStartMakesTheTransactionLost()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.AttemptingAsync();
        var file = h.Main.FilesOf(transaction).Single();

        h.Main.FailAppendsFrom(0);

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // Nothing has to be remembered: the journal holds the transaction staged.
        (transaction.State, h.Kinds(transaction)).ShouldBe((JournalTransactionState.Staged, "AS"));
        h.Engine.TryGetLostTimestamp(transaction.TransactionId, out _).ShouldBeFalse();

        await h.Main.TakeAsync();

        (h.StateOf(transaction), h.HasGroup(file), transaction.State).ShouldBe((JournalReadState.Lost, true, JournalTransactionState.Lost));

        // It became lost without a rollback that was accepted, so a commit that still arrives is honoured.
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
    }
}
