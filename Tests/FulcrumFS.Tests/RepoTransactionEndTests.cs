using FulcrumFS.Journal;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// How a transaction over the owner ends without a commit: the table of what a rollback and a dispose do, that neither makes a take, what a call on a
// finished transaction throws, and what the end of a session does to the transactions of the instance (the plan's 5.2, 5.4 and 5.5).
[PrefixTestClass]
public sealed class RepoTransactionEndTests
{
    // What RollbackAsync and a dispose do: the table of 5.4

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NotStaged_IsRolledBack(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        await EndAsync(transaction, dispose);

        // No database commit can have referenced its file, and its deletion, which was never written, is not in force.
        h.KindsOf(journal).ShouldBe("AUE");
        h.HasGroup(added).ShouldBeFalse();
        h.HasGroup(existing).ShouldBeTrue();
        h.TempEntries().ShouldBeEmpty();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
        h.Owner.RunDue.ShouldBe(RepoRunDue.None);
        transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    public async Task NotStaged_MakesNoOwnershipCheck_AndNoFlush()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        int probes = 0;

        h.Owner.StepHook = step => probes += step is RepoOwnerStep.Probing ? 1 : 0;

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        // Nothing references its files, and another owner that read its lines rolls the same transaction back.
        probes.ShouldBe(0);
        h.UnflushedLength().ShouldBeGreaterThan(0);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Staged_AndTheDelegateWasNeverCalled_IsRolledBack(bool dispose)
    {
        // No classifier: nothing has to be classified when no attempt was made.
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.StagedWithoutAttemptAsync();
        var journal = transaction.Journal!;

        await EndAsync(transaction, dispose);

        h.KindsOf(journal).ShouldBe("ASUE");
        h.HasGroup(file).ShouldBeFalse();
        journal.State.ShouldBe(JournalTransactionState.RolledBack);
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 1)]
    [DataRow(true, 3)]
    public async Task Staged_AndEveryAttemptEndedInADefiniteFailure_IsRolledBack(bool dispose, int attempts)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        for (int i = 0; i < attempts; i++)
            await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(new DatabaseFailure(true))));

        await EndAsync(transaction, dispose);

        h.KindsOf(journal).ShouldBe("ASUE");
        h.HasGroup(file).ShouldBeFalse();
        journal.State.ShouldBe(JournalTransactionState.RolledBack);
    }

    [TestMethod]
    public async Task Staged_KnownNotToHaveCommitted_RemovesNoGroupBeforeTheLineThatBeginsItsRollbackIsConfirmed()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: true));
        var journal = transaction.Journal!;
        (string Lines, bool HasGroup) appended = default;
        (long Unflushed, bool HasGroup) removing = default;

        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.RollbackAppended)
                appended = (h.KindsOf(journal), h.HasGroup(file));
        };

        h.Owner.Groups.MovingHook = _ => removing = (h.UnflushedLength(), h.HasGroup(file));

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        // Another owner may have found the transaction staged, so the line is on disk, and the instance was confirmed as the owner after it
        // was, before the first group is touched.
        appended.ShouldBe(("ASU", true));
        removing.ShouldBe((0, true));
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Staged_AndAnAttemptEndedInAFailureThatIsNotDefinite_IsLost(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: false));
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        await EndAsync(transaction, dispose);

        // A line says that it is lost, and its file is kept, indeterminate. The journal holds the transaction, with its file in the set, until a
        // run has written its lost file.
        h.KindsOf(journal).ShouldBe("ASL");
        h.HasGroup(file).ShouldBeTrue();
        journal.State.ShouldBe(JournalTransactionState.Lost);
        h.Journal.IsInMemory(journal.TransactionId).ShouldBeTrue();
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        await h.RunAsync();

        h.LostFiles().Select(l => l.Transaction).ShouldBe([journal.TransactionId]);
        (h.Journal.IsInMemory(journal.TransactionId), h.Journal.FileCount).ShouldBe((false, 0));
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Staged_AndNoClassifierIsSet_IsLost()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: true));
        var journal = transaction.Journal!;

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);

        h.KindsOf(journal).ShouldBe("ASL");
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Staged_OneUnknownAttemptAmongSeveral_IsLost_WhateverTheLastFailureWas()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        // The first attempt commits on the server and the client times out. The retry then fails on a duplicate key precisely because the first
        // one landed, which the classifier calls definite. Rolling back on the strength of that last exception would remove a referenced file.
        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(new DatabaseFailure(false))));
        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(new DatabaseFailure(true))));

        await transaction.DisposeAsync();

        h.KindsOf(journal).ShouldBe("ASL");
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Committed_ARollbackHasNothingToUndo_AndFinishesTheObjectLikeAnyRollback()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        await transaction.DeleteAsync(existing);
        await transaction.CommitAsync(_ => Task.CompletedTask);

        // Nothing is written: the commit stands, with its add and its deletion.
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        h.HasGroup(file).ShouldBeTrue();
        h.KindsOf(journal).ShouldBe("ADSC");

        // A transaction object can be used again only after a commit that succeeded, and a rollback ends that.
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction, "next")))
            .Reason.ShouldBe(RepoTransactionEndReason.RolledBack);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.TryDeleteAsync(existing)))
            .Reason.ShouldBe(RepoTransactionEndReason.RolledBack);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ => Task.CompletedTask)))
            .Reason.ShouldBe(RepoTransactionEndReason.RolledBack);

        // A later rollback or dispose never throws, and changes nothing.
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);
        await transaction.DisposeAsync();

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
        h.HasGroup(file).ShouldBeTrue();
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Committed_ThenASecondBatch_ARollbackUndoesTheSecondOnly()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.CommitAsync(_ => Task.CompletedTask);

        var next = await RepoTransactionTestHarness.AddAsync(transaction, "next");
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        (h.HasGroup(file), h.HasGroup(next)).ShouldBe((true, false));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    public async Task Committed_AndAnAddThatFailedBeforeItsLineSince_ARollbackFinishesTheObject()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.CommitAsync(_ => Task.CompletedTask);

        // The add entered the journal and left it again, having written nothing: its new file ID turned out to be taken.
        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                RepoOwnerTestHarness.CreateGroup(h.Repo.Layout, h.FileBeingAdded().Guid);
        };

        await Should.ThrowAsync<IOException>(() => RepoTransactionTestHarness.AddAsync(transaction, "next"));
        (transaction.EndReason, transaction.Journal).ShouldBe((null, null));

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Committed_ADisposeRemovesNothing_AndFinishesTheObject()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.CommitAsync(_ => Task.CompletedTask);

        await transaction.DisposeAsync();

        h.HasGroup(file).ShouldBeTrue();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
    }

    [TestMethod]
    public async Task NeverUsed_ARollbackFinishesTheObject()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction)))
            .Reason.ShouldBe(RepoTransactionEndReason.RolledBack);
    }

    // A rollback and a dispose make no take, and of a transaction whose session has ended they do nothing

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task SessionEnded_ARollbackOrADisposeDoesNothing_WritesNothing_AndMakesNoTake(bool staged, bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);

        // The staged one is known not to have committed: in its own session it would be rolled back.
        var (transaction, file) = staged ? await h.StagedTransactionAsync(new DatabaseFailure(definite: true)) : await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        string lines = h.KindsOf(journal);
        int takes = 0;

        h.EndSession();
        h.Owner.StepHook = step => takes += step is RepoOwnerStep.TakeStarted ? 1 : 0;

        if (dispose)
            await transaction.DisposeAsync();
        else
            (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // A take would start a session, and all that a new session does for this transaction is end it.
        (takes, h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((0, false, false, 1));
        h.KindsOf(journal).ShouldBe(lines);
        h.HasGroup(file).ShouldBeTrue();

        // The transaction had ended with its session, and says so.
        transaction.EndReason.ShouldBe(staged ? RepoTransactionEndReason.Lost : RepoTransactionEndReason.SessionEnded);

        // The journal decides at the next session start: a transaction that was not staged is rolled back, and a staged one is lost, also one
        // that was known not to have committed, because the new session cannot know that.
        await h.Owner.EnsureLockAsync();

        h.StateInJournal(journal).ShouldBe(staged ? JournalReadState.Lost : JournalReadState.Ended);
        h.HasGroup(file).ShouldBe(staged);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Staged_KnownNotToHaveCommitted_WhoseRollbackIsNotConfirmed_RemovesNothing_MakesNoTake_AndTheNextSessionFinishesIt(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: true));
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        // The instance has lost the lock and has not noticed: the check that follows the flush of the rollback's line is the first to find out.
        RepoOwnerTestHarness.FailNextProbe(h.Owner);

        if (dispose)
            await transaction.DisposeAsync();
        else
            (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // Nothing was removed: another owner may hold the transaction as lost. The call threw nothing and made no take.
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, 1));
        h.KindsOf(journal).ShouldBe("ASU");
        h.HasGroup(file).ShouldBeTrue();
        transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);

        // A commit is not honoured after a rollback that was accepted on the grounds that the transaction did not commit.
        (await h.Journal.CommitAsync(journal)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);

        // The next session reads the line that begins the rollback, and finishes the rollback, which is safe whoever does it.
        await h.Owner.EnsureLockAsync();

        h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
        h.HasGroup(file).ShouldBeFalse();
    }

    // Cancellation

    [TestMethod]
    public async Task Rollback_WithATokenThatIsCancelledAlready_OfAStagedTransactionKnownNotToHaveCommitted_IsNeverLost()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: true));
        var journal = transaction.Journal!;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        h.Owner.TakeRunDue();

        var result = await transaction.RollbackAsync(cancellation.Token);

        // The confirmed flush of the line that begins the rollback does not observe the token. The cancellation after it leaves the rollback
        // unfinished in memory, with its line in the journal, for a run.
        result.Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);
        result.IsCancelled.ShouldBeTrue();
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.RollingBack, "ASU"));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        (await h.RunFirstStepAsync()).Rollbacks.Finished.ShouldBe(1);
        h.KindsOf(journal).ShouldBe("ASUE");
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Rollback_ThrowsACancellationOnlyWhileItWaitsForAnotherCallOnTheTransaction_AndHasThenDoneNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var gate = new RepoOwnerTestHarness.Gate();
        using var cancellation = new CancellationTokenSource();

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                gate.Enter();
        };

        // An add holds the transaction's lock through its pipeline.
        var add = Task.Run(() => RepoTransactionTestHarness.AddAsync(transaction, "second"));
        gate.WaitUntilReached();

        var rollback = transaction.RollbackAsync(cancellation.Token).AsTask();
        rollback.IsCompleted.ShouldBeFalse();
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => rollback);
        transaction.EndReason.ShouldBeNull();

        gate.Open();
        var second = await add;

        (h.HasGroup(first), h.HasGroup(second)).ShouldBe((true, true));
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (h.HasGroup(first), h.HasGroup(second)).ShouldBe((false, false));
    }

    // What a rollback leaves for a run

    [TestMethod]
    public async Task NotStaged_GroupCannotBeRemoved_TheRollbackStaysUnfinishedInMemory_AndARunTriesAgain()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();
        h.Owner.Groups.MovingHook = _ => throw new IOException("A file in the group is open.");

        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        // The line that begins the rollback is in the journal with no line that ends it, and the file stays in the set until its group is gone.
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.RollingBack, "AU"));
        h.Journal.TryGetFileStatus(file.Guid, out var status).ShouldBeTrue();
        status.Phase.ShouldBe(JournalFilePhase.RollingBack);
        h.Owner.Groups.GetState(file.Guid).ShouldBe(RepoGroupState.PendingDeletion);
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);

        h.Owner.Groups.MovingHook = null;
        (await h.RunFirstStepAsync()).Rollbacks.Finished.ShouldBe(1);

        h.KindsOf(journal).ShouldBe("AUE");
        h.HasGroup(file).ShouldBeFalse();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
    }

    // A dispose

    [TestMethod]
    public async Task Dispose_NeverThrows_AlsoWhenTheRollbackDoes()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        // Not a failure of the file system and not a cancellation, so the journal does not take it for one: it lets the exception out.
        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.RollbackGroupsRemoved)
            {
                h.Journal.StepHook = null;
                throw new InvalidOperationException("Something that nothing expects.");
            }
        };

        await transaction.DisposeAsync();

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
        h.KindsOf(journal).ShouldBe("AU");

        // What is left is a run's.
        (await h.RunFirstStepAsync()).Rollbacks.Finished.ShouldBe(1);
        h.KindsOf(journal).ShouldBe("AUE");
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Rollback_ThatThrows_HasFinishedTheTransactionAllTheSame()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var failure = new InvalidOperationException("Something that nothing expects.");

        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.RollbackGroupsRemoved)
            {
                h.Journal.StepHook = null;
                throw failure;
            }
        };

        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.RollbackAsync())).ShouldBeSameAs(failure);

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);
    }

    [TestMethod]
    public async Task Dispose_WaitsForACallOnTheTransactionThatIsStillRunning()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var gate = new RepoOwnerTestHarness.Gate();

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.AddPipelineCompleted)
                gate.Enter();
        };

        var add = Task.Run(() => RepoTransactionTestHarness.AddAsync(transaction));
        gate.WaitUntilReached();

        var dispose = transaction.DisposeAsync().AsTask();
        await Task.Delay(50);
        dispose.IsCompleted.ShouldBeFalse();

        gate.Open();
        var file = await add;
        await dispose;

        // The add finished first, and the dispose then rolled it back.
        h.HasGroup(file).ShouldBeFalse();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
    }

    [TestMethod]
    public async Task Dispose_FromInsideTheDatabaseCommit_DoesNotWaitForItself_AndIsMadeOnceTheCommitIsMade()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        var result = await transaction.CommitAsync(async _ => await transaction.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout, CancellationToken.None));

        // The delegate returned, so the database commit happened and the commit comes first.
        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.KindsOf(journal).ShouldBe("ASC");
        h.HasGroup(file).ShouldBeTrue();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction)))
            .Reason.ShouldBe(RepoTransactionEndReason.Disposed);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Dispose_FromInsideADatabaseCommitThatThenThrows_EndsTheTransactionAsAnyDisposeOfAStagedOne(bool definite)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var failure = new DatabaseFailure(definite);

        var thrown = await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(async _ =>
        {
            await transaction.DisposeAsync();
            throw failure;
        }));

        // The database's exception reaches the caller, and the dispose was made by what the classifier said about it: rolled back after a
        // definite failure, and lost after any other.
        thrown.ShouldBeSameAs(failure);
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
        h.KindsOf(journal).ShouldBe(definite ? "ASUE" : "ASL");
        h.HasGroup(file).ShouldBe(!definite);
    }

    [TestMethod]
    public async Task Dispose_FromInsideTheDatabaseCommitOfACommitWithNothingInIt_FinishesTheObject()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();

        await transaction.CommitAsync(async _ => await transaction.DisposeAsync());

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
    }

    // What a look at the end reason finds while the transaction is being ended

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndReason_WhileARollbackIsUnderWay_IsTheReasonOfTheCall(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        (JournalTransactionState State, RepoTransactionEndReason? Reason) seen = default;

        h.Journal.StepHook = (step, _) =>
        {
            // As another thread would look: the journal has the transaction as one that is being rolled back.
            if (step is JournalStep.RollbackAppended)
                seen = (journal.State, transaction.EndReason);
        };

        await EndAsync(transaction, dispose);

        seen.ShouldBe((JournalTransactionState.RollingBack, dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack));
    }

    [TestMethod]
    public async Task EndReason_OfATransactionWhoseSessionHasEnded_IsTheSameBeforeAndAfterTheNextSessionStart()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (open, _) = await h.OpenTransactionAsync();
        var (staged, _) = await h.StagedTransactionAsync();

        (open.EndReason, staged.EndReason).ShouldBe((null, null));

        h.EndSession();

        // Before the next session start has been through memory, the states are still those of an open and a staged transaction.
        (open.Journal!.State, staged.Journal!.State).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged));
        (open.EndReason, staged.EndReason).ShouldBe((RepoTransactionEndReason.SessionEnded, RepoTransactionEndReason.Lost));

        await h.Owner.EnsureLockAsync();

        (open.Journal.State, staged.Journal.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        (open.EndReason, staged.EndReason).ShouldBe((RepoTransactionEndReason.SessionEnded, RepoTransactionEndReason.Lost));
    }

    // What a call on a finished transaction throws

    [TestMethod]
    [DataRow((int)RepoTransactionEndReason.RolledBack)]
    [DataRow((int)RepoTransactionEndReason.Disposed)]
    [DataRow((int)RepoTransactionEndReason.SessionEnded)]
    [DataRow((int)RepoTransactionEndReason.Lost)]
    public async Task Finished_EveryAddDeletionAndCommitThrowsTheReason_AndARollbackOrADisposeDoesNothing(int reasonValue)
    {
        var reason = (RepoTransactionEndReason)reasonValue;
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = await FinishAsync(h, reason);
        bool called = false;

        transaction.EndReason.ShouldBe(reason);
        int groups = h.GroupCount();
        var lines = h.Repo.ReadJournal().Lines;

        Task DatabaseCommit(CancellationToken token)
        {
            called = true;
            return Task.CompletedTask;
        }

        var calls = new Func<Task>[]
        {
            () => RepoTransactionTestHarness.AddAsync(transaction),
            async () => await transaction.DeleteAsync(existing),
            async () => await transaction.TryDeleteAsync(existing),
            async () => await transaction.CommitAsync(DatabaseCommit),
            async () => await transaction.CommitAsync(0, (_, token) => DatabaseCommit(token)),
            async () => await transaction.CommitWithoutDatabaseAsync(),
        };

        foreach (var call in calls)
            (await Should.ThrowAsync<RepoTransactionFinishedException>(call)).Reason.ShouldBe(reason);

        called.ShouldBeFalse();

        // A rollback and a dispose never throw for a finished transaction, so a catch block that rolls back does not hide what brought it there.
        await transaction.RollbackAsync();
        await transaction.DisposeAsync();
        await transaction.RollbackAsync();

        // The reason is the first one, and nothing was touched.
        transaction.EndReason.ShouldBe(reason);
        h.GroupCount().ShouldBe(groups);
        h.Repo.ReadJournal().Lines.ShouldBe(lines);
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Finished_ACallDoesNotReachTheRepository()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: TimeSpan.FromMilliseconds(300));
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = await FinishAsync(h, RepoTransactionEndReason.RolledBack);

        // The lock cannot be had: a call that asked for it would say so, and a finished transaction says that it is finished.
        h.EndSession();
        using var away = h.FailTakes();

        await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.TryDeleteAsync(existing));
        await Should.ThrowAsync<RepoTransactionFinishedException>(() => RepoTransactionTestHarness.AddAsync(transaction));
        await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ => Task.CompletedTask));

        // One that is not finished does reach it.
        await Should.ThrowAsync<TimeoutException>(async () => await h.Begin().TryDeleteAsync(existing));
    }

    [TestMethod]
    public async Task Finished_AwaitUsingAfterACommitThatThrew_LetsTheFirstExceptionReachTheCaller()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();

        async Task UnitOfWorkAsync()
        {
            await using var transaction = h.Begin();
            await RepoTransactionTestHarness.AddAsync(transaction);

            // The flush of the staging fails.
            RepoOwnerTestHarness.FailNextJournalFlush(h.Owner);

            try
            {
                await transaction.CommitAsync(_ => Task.CompletedTask);
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(UnitOfWorkAsync);

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        ex.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe("The volume has gone.");
    }

    // The end of a session, and the age limit

    [TestMethod]
    public async Task SessionEnd_EndsEveryTransactionOfTheInstanceThatIsInTheJournal_AndNoOther()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (open, openFile) = await h.OpenTransactionAsync();
        var (staged, stagedFile) = await h.StagedTransactionAsync();
        var (committed, committedFile) = await h.OpenTransactionAsync();
        await committed.CommitAsync(_ => Task.CompletedTask);
        var notEntered = h.Begin();
        var openJournal = open.Journal!;
        var stagedJournal = staged.Journal!;

        // The session ends at a fault, and an operation of the application takes the lock again, which starts a new session.
        await h.EndSessionAndTakeAgainAsync();

        h.Owner.SessionCount.ShouldBe(2);

        // The open one is rolled back by the session start: it was never staged, so nothing references its file.
        open.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        h.StateInJournal(openJournal).ShouldBe(JournalReadState.Ended);
        h.HasGroup(openFile).ShouldBeFalse();

        // The staged one is lost: its file is kept until a run resolves it.
        staged.EndReason.ShouldBe(RepoTransactionEndReason.Lost);
        h.StateInJournal(stagedJournal).ShouldBe(JournalReadState.Lost);
        h.HasGroup(stagedFile).ShouldBeTrue();

        // An object that has nothing in the journal had nothing in the session that ended, and goes on in the new one.
        committed.EndReason.ShouldBeNull();
        notEntered.EndReason.ShouldBeNull();
        h.HasGroup(committedFile).ShouldBeTrue();
        h.HasGroup(await RepoTransactionTestHarness.AddAsync(committed, "next")).ShouldBeTrue();
        h.HasGroup(await RepoTransactionTestHarness.AddAsync(notEntered, "first")).ShouldBeTrue();

        // Neither of the two that were ended removes anything itself.
        await open.DisposeAsync();
        await staged.DisposeAsync();
        h.StateInJournal(stagedJournal).ShouldBe(JournalReadState.Lost);
        h.HasGroup(stagedFile).ShouldBeTrue();
    }

    [TestMethod]
    public async Task StagedForLongerThanTheLongestDatabaseCommit_IsEndedAsLostByARun_AndNoFurtherDatabaseCommitIsStarted()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);

        // Every attempt is known not to have committed. It is ended as lost all the same, and never rolled back: an attempt that the library
        // cannot see may be running.
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: true));
        var journal = transaction.Journal!;
        bool called = false;

        h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
        (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Lost);
        h.KindsOf(journal).ShouldBe("ASL");

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        ex.Reason.ShouldBe(RepoTransactionEndReason.Lost);
        called.ShouldBeFalse();

        await transaction.DisposeAsync();
        h.KindsOf(journal).ShouldBe("ASL");
        h.HasGroup(file).ShouldBeTrue();
    }

    private static async Task EndAsync(RepoTransaction transaction, bool dispose)
    {
        if (dispose)
            await transaction.DisposeAsync();
        else
            await transaction.RollbackAsync();
    }

    // A transaction with one added file that is finished for the given reason.
    private static async Task<RepoTransaction> FinishAsync(RepoTransactionTestHarness h, RepoTransactionEndReason reason)
    {
        switch (reason)
        {
            case RepoTransactionEndReason.RolledBack:
            case RepoTransactionEndReason.Disposed:
            {
                var (transaction, _) = await h.OpenTransactionAsync();
                await EndAsync(transaction, dispose: reason is RepoTransactionEndReason.Disposed);
                return transaction;
            }

            default:
            {
                // Not staged, its session ended; and staged, its session ended.
                var (transaction, _) = reason is RepoTransactionEndReason.Lost ? await h.StagedTransactionAsync() : await h.OpenTransactionAsync();

                h.EndSession();
                return transaction;
            }
        }
    }
}
