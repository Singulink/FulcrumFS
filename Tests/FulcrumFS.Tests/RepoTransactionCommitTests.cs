using FulcrumFS.Journal;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// The commit of a transaction over the owner: the staging and its table of failures, the database commit attempt by attempt, and what a commit comes
// to once its database commit has returned (the plan's 5.4).
[PrefixTestClass]
public sealed class RepoTransactionCommitTests
{
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    // The commit, as it goes when nothing fails

    [TestMethod]
    public async Task Commit_AddsOnly_RunsTheDelegateOnceTheTransactionIsStaged_AndLeavesItsLinesForARun()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();
        (string Lines, long Unflushed, JournalTransactionState State) duringCommit = default;
        int calls = 0;

        var result = await transaction.CommitAsync(_ =>
        {
            calls++;
            duringCommit = (h.KindsOf(journal), h.UnflushedLength(), journal.State);
            return Task.CompletedTask;
        });

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        calls.ShouldBe(1);

        // The database commit ran only once the line of the staging was on disk.
        duringCommit.ShouldBe(("AS", 0, JournalTransactionState.Staged));

        // A commit consumes nothing: its lines stay in the journal until a run leaves them out of its carry. The line of a commit that only adds
        // is not flushed.
        h.KindsOf(journal).ShouldBe("ASC");
        h.UnflushedLength().ShouldBeGreaterThan(0);
        h.ReadMain(file).ShouldBe("content");
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));

        // The transaction is empty and free for its next batch.
        transaction.Journal.ShouldBeNull();
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task Commit_WithADeletion_WritesTheDeletionAtTheStaging_ConfirmsItsLine_AndLeavesTheFileToARun()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        // The deletion is held in memory until the transaction is staged.
        h.KindsOf(journal).ShouldBe("A");

        var result = await transaction.CommitAsync(_ => Task.CompletedTask);

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.KindsOf(journal).ShouldBe("ADSC");
        h.AddsOf(journal).ShouldBe([added.Guid]);
        h.DeletionsOf(journal).ShouldBe([existing.Guid]);

        // A commit that holds a deletion waits for the confirmed flush of its line.
        h.UnflushedLength().ShouldBe(0);

        // The deletion is carried out by a run, not by the commit: the file is still there.
        h.HasGroup(existing).ShouldBeTrue();
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        await h.RunAsync(RepoRunCutOff.Everything);

        h.HasGroup(existing).ShouldBeFalse();
        h.HasGroup(added).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Commit_UnderAPolicy_IsTheSameCommit()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(backupPolicy: true);
        var (transaction, added) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // A commit no longer reads whether a policy is attached: it leaves its lines for a run either way.
        h.KindsOf(journal).ShouldBe("ASC");
        h.AddsOf(journal).ShouldBe([added.Guid]);
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);
    }

    [TestMethod]
    public async Task Commit_ThenASecondBatchOnTheSameObject_HasATransactionIdOfItsOwn()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, first) = await h.OpenTransactionAsync();
        var firstBatch = transaction.Journal!;

        await transaction.CommitAsync(_ => Task.CompletedTask);

        FileId second = await RepoTransactionTestHarness.AddAsync(transaction, "second");
        await transaction.DeleteAsync(existing);
        var secondBatch = transaction.Journal!;

        secondBatch.TransactionId.ShouldNotBe(firstBatch.TransactionId);
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        h.KindsOf(firstBatch).ShouldBe("ASC");
        h.KindsOf(secondBatch).ShouldBe("ADSC");
        h.AddsOf(secondBatch).ShouldBe([second.Guid]);
        h.DeletionsOf(secondBatch).ShouldBe([existing.Guid]);
        h.HasGroup(first).ShouldBeTrue();
        h.ReadMain(second).ShouldBe("second");
    }

    [TestMethod]
    public async Task Commit_WithState_PassesTheStateAndTheTokenToTheDelegate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        object state = new();
        object? seenState = null;
        CancellationToken seenToken = default;

        var result = await transaction.CommitAsync(
            state,
            (s, token) =>
            {
                seenState = s;
                seenToken = token;
                return Task.CompletedTask;
            },
            cancellation.Token);

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        seenState.ShouldBeSameAs(state);
        seenToken.ShouldBe(cancellation.Token);
    }

    // A commit with nothing in it

    [TestMethod]
    public async Task Commit_WithNothingInIt_RunsTheDelegate_AndReachesNeitherTheJournalNorTheLock()
    {
        // The volume is away: the base directory holds no repository, so a take would fail for the whole access wait.
        var repo = new RepoOwnerTestHarness();
        await using var owner = repo.NewOwner();
        await using var h = RepoTransactionTestHarness.For(repo, owner);
        var transaction = h.Begin();
        int calls = 0;

        var result = await transaction.CommitAsync(_ =>
        {
            calls++;
            return Task.CompletedTask;
        });

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        calls.ShouldBe(1);
        (await transaction.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        (owner.IsLockHeld, owner.IsTakeInProgress, owner.SessionCount).ShouldBe((false, false, 0));
        owner.Journal.TransactionCount.ShouldBe(0);
        repo.BaseDirectory.GetChildEntries().ShouldBeEmpty();
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task Commit_WithNothingInIt_WhoseDelegateThrows_RethrowsAndLeavesTheTransactionUsable()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var transaction = h.Begin();
        var failure = new DatabaseFailure();

        var thrown = await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(failure)));

        thrown.ShouldBeSameAs(failure);
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();

        var file = await RepoTransactionTestHarness.AddAsync(transaction);
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Commit_WithNothingInIt_AndATokenThatIsCancelledAlready_DoesNotRunTheDelegate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        using var cancellation = new CancellationTokenSource();
        bool called = false;
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(async () => await transaction.CommitAsync(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            cancellation.Token));

        called.ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
    }

    // The lock first

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_WhenTheLockCannotBeHadInTime_WhileItsSessionGoesOn_ThrowsTheStagingException_AndTheTransactionIsAsItWas(bool staged)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: _shortWait);
        var (transaction, file) = staged ? await h.StagedTransactionAsync() : await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var state = staged ? JournalTransactionState.Staged : JournalTransactionState.Open;
        bool called = false;

        // An instance that has not been used for a while waits for one ownership check before it goes on, and the volume does not answer that
        // check within the access wait. The session has not ended: nothing has failed.
        h.MakeIdle();
        var check = RepoOwnerTestHarness.HoldAt(h.Owner, RepoOwnerStep.Probing);

        // Not the wait's own timeout: the database commit can throw one too, and a call site has to be able to tell "the database commit was
        // not run" by the type. The timeout is inside.
        var ex = await Should.ThrowAsync<RepoTransactionStagingException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        ex.InnerException.ShouldBeOfType<TimeoutException>();

        // The transaction is as it was before the call, and what is known about its attempts is untouched.
        called.ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
        (journal.State, journal.Session.IsEnded).ShouldBe((state, false));
        h.KindsOf(journal).ShouldBe(staged ? "AS" : "A");
        h.HasGroup(file).ShouldBeTrue();

        // The volume answers, the check passes, and the session goes on: the commit can be made again.
        check.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.HealthChecksActive);

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (h.Owner.SessionCount, h.KindsOf(journal)).ShouldBe((1, "ASC"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_OfATransactionWhoseSessionHasEnded_Throws_DoesNotRunTheDelegate_AndMakesNoTake(bool staged)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = staged ? await h.StagedTransactionAsync() : await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        bool called = false;

        h.EndSession();

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        // A transaction that was not staged has ended with its session, and a staged one is lost. Nothing is staged again, and the commit does
        // not make the take: the application's next operation does.
        ex.Reason.ShouldBe(staged ? RepoTransactionEndReason.Lost : RepoTransactionEndReason.SessionEnded);
        called.ShouldBeFalse();
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, 1));
        h.KindsOf(journal).ShouldBe(staged ? "AS" : "A");
        h.HasGroup(file).ShouldBeTrue();

        // The next session start decides from the journal: a transaction that was not staged is rolled back, and a staged one is held as lost.
        await h.Owner.EnsureLockAsync();

        h.HasGroup(file).ShouldBe(staged);
        h.StateInJournal(journal).ShouldBe(staged ? JournalReadState.Lost : JournalReadState.Ended);
        transaction.EndReason.ShouldBe(staged ? RepoTransactionEndReason.Lost : RepoTransactionEndReason.SessionEnded);
    }

    // Staging: the table of 5.4

    [TestMethod]
    public async Task Staging_WhoseConfirmedFlushFindsThatTheInstanceIsNotTheOwner_EndsTheTransactionWithItsSession_AndStagesNothingAgain()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        bool called = false;
        h.Owner.TakeRunDue();

        // The instance has lost the lock and has not noticed: the check that follows the flush of the staging is the first to find out.
        RepoOwnerTestHarness.FailNextProbe(h.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        called.ShouldBeFalse();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        // The library makes no take, stages nothing again and rolls nothing back.
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, 1));
        h.KindsOf(journal).ShouldBe("AS");
        h.HasGroup(file).ShouldBeTrue();
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        // The next session start reads the staging and holds the transaction as lost, although its database commit never ran: it cannot know.
        await h.Owner.EnsureLockAsync();

        h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
        h.HasGroup(file).ShouldBeTrue();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);
    }

    [TestMethod]
    public async Task Staging_WhoseFlushFails_EndsTheSession_RollsNothingBack_AndIsNotACancellation_WhateverTheTokenSays()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        using var cancellation = new CancellationTokenSource();
        bool called = false;

        // The token is cancelled once the line of the staging is appended, and the flush of that line fails.
        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagingAppended)
            {
                cancellation.Cancel();
                RepoOwnerTestHarness.FailNextJournalFlush(h.Owner);
            }
        };

        // Not a cancellation: a caller is never told "cancelled" about a transaction that is staged.
        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            cancellation.Token));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        ex.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe("The volume has gone.");
        called.ShouldBeFalse();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        // Nothing was rolled back, and no commit is honoured for a staging that never returned as staged.
        (journal.State, journal.IsStagingConfirmed, journal.Session.IsEnded).ShouldBe((JournalTransactionState.Staged, false, true));
        h.HasGroup(file).ShouldBeTrue();
        h.Owner.IsLockHeld.ShouldBeFalse();
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Staging_WhoseAppendFails_EndsTheSession_AndTheNextSessionStartRollsTheTransactionBack()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;
        bool called = false;

        RepoOwnerTestHarness.FailJournalAppends(h.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        ex.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe("The volume is full.");
        called.ShouldBeFalse();
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Open, "A"));

        // The journal holds no staging, so the next session start rolls the transaction back, and its deletion means nothing.
        await h.Owner.EnsureLockAsync();

        h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
        h.HasGroup(file).ShouldBeFalse();
        h.HasGroup(existing).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Staging_WhoseFlushOutlastsTheLongestDatabaseCommit_IsEndedAsLostByARun_AndTheDelegateIsNotRun()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        bool called = false;

        // The flush of the staging hangs for longer than the longest database commit, and a run ends the staging as lost meanwhile.
        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagingAppended)
            {
                h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
                h.RunFirstStepAsync().GetAwaiter().GetResult().EndedOverAge.ShouldBe(1);
            }
        };

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        // The session goes on. The transaction is lost, no database commit is started for it, and none is honoured.
        ex.Reason.ShouldBe(RepoTransactionEndReason.Lost);
        called.ShouldBeFalse();
        (h.Owner.IsLockHeld, journal.State, h.KindsOf(journal)).ShouldBe((true, JournalTransactionState.Lost, "ASL"));
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Staging_CancelledBeforeAnythingIsAppended_LeavesTheTransactionOpen()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        using var cancellation = new CancellationTokenSource();
        bool called = false;
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(async () => await transaction.CommitAsync(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            cancellation.Token));

        called.ShouldBeFalse();
        transaction.EndReason.ShouldBeNull();
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Open, "A"));

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(file).ShouldBeTrue();
    }

    // A database commit, attempt by attempt

    [TestMethod]
    public async Task Attempt_CancellationSeenBeforeTheDelegateIsCalled_IsNotAnAttempt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();

        // The helper asserts that the delegate was not called and that the transaction is staged.
        var (transaction, file) = await h.StagedWithoutAttemptAsync();
        var journal = transaction.Journal!;

        // No attempt was noted, so the staging is still certainly not committed: a dispose rolls it back, with no classifier set.
        journal.IsKnownNotCommitted.ShouldBeTrue();
        await transaction.DisposeAsync();

        h.KindsOf(journal).ShouldBe("ASUE");
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Attempt_DelegateThrows_TheExceptionIsRethrown_TheTransactionStaysStaged_AndTheCommitCanBeMadeAgain()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var conflict = new DatabaseFailure(definite: true);
        int calls = 0;

        // The retry of a concurrency conflict: the first attempt fails, the second commits.
        Task DatabaseCommit(CancellationToken token) => ++calls is 1 ? Task.FromException(conflict) : Task.CompletedTask;

        (await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(DatabaseCommit))).ShouldBeSameAs(conflict);

        transaction.EndReason.ShouldBeNull();
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Staged, "AS"));

        (await transaction.CommitAsync(DatabaseCommit)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // The transaction is staged once, whatever the number of attempts.
        calls.ShouldBe(2);
        h.KindsOf(journal).ShouldBe("ASC");
        h.HasGroup(file).ShouldBeTrue();
        transaction.Journal.ShouldBeNull();
    }

    [TestMethod]
    public async Task Attempt_DelegateThatThrowsSynchronously_IsAnAttemptLikeAnyOther()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var failure = new DatabaseFailure();

        (await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => throw failure))).ShouldBeSameAs(failure);

        journal.State.ShouldBe(JournalTransactionState.Staged);
        journal.IsKnownNotCommitted.ShouldBeFalse();

        await transaction.DisposeAsync();

        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Lost, "ASL"));
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Attempt_NothingCanBeAddedOrDeletedWhileTheTransactionIsStaged()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, _) = await h.StagedTransactionAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => RepoTransactionTestHarness.AddAsync(transaction)))
            .ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("while it is staged");

        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.DeleteAsync(existing)))
            .ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("while it is staged");

        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.TryDeleteAsync(existing)))
            .ShouldBeOfType<InvalidOperationException>();

        // It is still staged and can still be committed.
        transaction.EndReason.ShouldBeNull();
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.TempEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Attempt_AfterTheFirst_WhoseOwnershipCheckFails_TheDelegateIsNotRun_AndTheTransactionIsLost()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.StagedTransactionAsync();
        var journal = transaction.Journal!;
        bool called = false;

        // Another instance took the lock since the first attempt, and holds the transaction as lost. This instance has not noticed: the check
        // that precedes its second attempt is the first to find out.
        RepoOwnerTestHarness.FailNextProbe(h.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        ex.Reason.ShouldBe(RepoTransactionEndReason.Lost);
        called.ShouldBeFalse();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Lost);

        // The note of the attempt was taken back: no attempt was made. Nothing was written, and nothing is removed.
        (journal.AttemptInFlight, journal.Session.IsEnded, h.Owner.SessionCount).ShouldBe((false, true, 1));
        h.KindsOf(journal).ShouldBe("AS");
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Commit_AgainAfterACallThatStagedAndWasCancelledBeforeItsAttempt_MakesAnOwnershipCheckBeforeTheDelegateRuns()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();

        // The first call staged the transaction and was cancelled before its database commit was called. The confirmed flush of its staging
        // was the ownership check of the attempt that it never made, and of no other.
        var (transaction, file) = await h.StagedWithoutAttemptAsync();
        var journal = transaction.Journal!;
        int probes = 0;
        int probesAtTheDelegate = -1;

        (journal.AttemptInFlight, journal.IsKnownNotCommitted).ShouldBe((false, true));

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                probes++;
        };

        // The commit is made again: one check, before the delegate runs.
        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ =>
        {
            probesAtTheDelegate = probes;
            return Task.FromException(new DatabaseFailure());
        }));

        probesAtTheDelegate.ShouldBe(1);
        h.Owner.StepHook = null;

        // Another instance has taken the lock since, and holds the transaction as lost. This instance has not noticed. The check finds out,
        // and the delegate is not run.
        var (second, secondFile) = await h.StagedWithoutAttemptAsync();
        bool called = false;

        RepoOwnerTestHarness.FailNextProbe(h.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await second.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        (ex.Reason, called, second.Journal!.AttemptInFlight, second.Journal.Session.IsEnded).ShouldBe((RepoTransactionEndReason.Lost, false, false, true));
        (h.HasGroup(file), h.HasGroup(secondFile)).ShouldBe((true, true));
    }

    [TestMethod]
    public async Task Attempt_FirstOfAStaging_MakesNoOwnershipCheckOfItsOwn_AndEachLaterOneMakesOne()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, _) = await h.OpenTransactionAsync();
        var probes = new List<int>();
        int calls = 0;
        int probeCount = 0;

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                probeCount++;
        };

        Task DatabaseCommit(CancellationToken token)
        {
            probes.Add(probeCount);
            return ++calls < 3 ? Task.FromException(new DatabaseFailure(definite: true)) : Task.CompletedTask;
        }

        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(DatabaseCommit));
        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(DatabaseCommit));
        await transaction.CommitAsync(DatabaseCommit);

        // One check for the confirmed flush of the staging, which covers the first attempt, and one before each attempt after it.
        probes.ShouldBe([1, 2, 3]);
    }

    [TestMethod]
    public async Task Attempt_ACallOnTheTransactionFromInsideTheDelegate_Throws()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, file) = await h.OpenTransactionAsync();

        var result = await transaction.CommitAsync(async _ =>
        {
            // Each is refused before it would wait for the transaction's lock, which the commit holds across the delegate.
            const string expected = "while its database commit is running";

            (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.TryDeleteAsync(existing))).Message.ShouldContain(expected);
            (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.DeleteAsync(existing))).Message.ShouldContain(expected);
            (await Should.ThrowAsync<InvalidOperationException>(() => RepoTransactionTestHarness.AddAsync(transaction))).Message.ShouldContain(expected);
            (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.RollbackAsync())).Message.ShouldContain(expected);
            (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitWithoutDatabaseAsync())).Message.ShouldContain(expected);

            (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitAsync(_ => Task.CompletedTask)))
                .Message.ShouldContain(expected);
        });

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(file).ShouldBeTrue();
        h.HasGroup(existing).ShouldBeTrue();
        h.TempEntries().ShouldBeEmpty();
    }

    // The classifier

    [TestMethod]
    public async Task Classifier_IsAskedAboutEachExceptionOfTheDelegate_ButNotAboutACancellation()
    {
        var asked = new List<Exception>();

        await using var h = await RepoTransactionTestHarness.CreateAsync(ex =>
        {
            asked.Add(ex);
            return true;
        });

        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var conflict = new DatabaseFailure(definite: true);

        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(conflict)));

        asked.ShouldBe([conflict]);
        journal.IsKnownNotCommitted.ShouldBeTrue();

        // A cancellation once the delegate has been called is unknown, whatever a classifier would say: the commit can have landed.
        await Should.ThrowAsync<OperationCanceledException>(async () => await transaction.CommitAsync(_ => Task.FromCanceled(new CancellationToken(true))));

        asked.ShouldBe([conflict]);
        journal.IsKnownNotCommitted.ShouldBeFalse();

        await transaction.DisposeAsync();

        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Lost, "ASL"));
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Classifier_ThatThrows_MakesTheAttemptUnknown_AndIsNoted()
    {
        var classifierFailure = new InvalidOperationException("The classifier is broken.");
        await using var h = await RepoTransactionTestHarness.CreateAsync(_ => throw classifierFailure);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var failure = new DatabaseFailure(definite: true);

        // The caller gets the database's exception, not the classifier's.
        (await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(failure)))).ShouldBeSameAs(failure);

        h.Factory.ClassifierFailureCount.ShouldBe(1);
        h.Factory.LastClassifierFailure.ShouldBeSameAs(classifierFailure);
        journal.IsKnownNotCommitted.ShouldBeFalse();

        await transaction.DisposeAsync();

        journal.State.ShouldBe(JournalTransactionState.Lost);
        h.HasGroup(file).ShouldBeTrue();
    }

    // Once the database commit has returned

    [TestMethod]
    public async Task AfterTheDatabaseCommit_TheTokenIsNotObserved()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        using var cancellation = new CancellationTokenSource();

        var result = await transaction.CommitAsync(
            _ =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            },
            cancellation.Token);

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.KindsOf(journal).ShouldBe("ASC");
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_InItsOwnSession_TheCommitMakesNoTakeAndNoOwnershipCheck_WhenItOnlyAdds()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        int probesAfterTheDelegate = 0;
        bool returned = false;

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing && returned)
                probesAfterTheDelegate++;
        };

        var result = await transaction.CommitAsync(_ =>
        {
            returned = true;
            return Task.CompletedTask;
        });

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (probesAfterTheDelegate, h.Owner.SessionCount).ShouldBe((0, 1));
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_SessionEndedMeanwhile_TheCommitIsWrittenAsALateCommit_WhichMakesTheTake()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        var result = await transaction.CommitAsync(_ =>
        {
            h.EndSession();
            return Task.CompletedTask;
        });

        // The take starts a new session, which holds the staged transaction as lost, and the commit that arrives for it appends its line to
        // that session. Nothing failed as far as the caller is concerned.
        (result.Outcome, result.CompletionFailed).ShouldBe((JournalCommitOutcome.CommittedLate, false));
        (h.Owner.IsLockHeld, h.Owner.SessionCount).ShouldBe((true, 2));
        h.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
        h.Journal.IsLateCommitNoted(journal.TransactionId).ShouldBeTrue();
        h.HasGroup(file).ShouldBeTrue();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_TransactionMadeLostByASessionStart_IsCommittedLate_ItsDeletionIsCarriedOut_AndTheObjectCanBeUsedAgain()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;

        var result = await transaction.CommitAsync(async _ =>
        {
            // The session ended while the database commit was in flight, and another operation of the instance has taken the lock again: the
            // new session holds the transaction as lost.
            await h.EndSessionAndTakeAgainAsync();

            journal.State.ShouldBe(JournalTransactionState.Lost);
            h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
        });

        // The database commit happened, so the commit is honoured, with the confirmed flush that a commit with a deletion waits for.
        result.Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
        h.UnflushedLength().ShouldBe(0);
        h.HasGroup(file).ShouldBeTrue();

        // A run reads the transaction as committed: its deletion is carried out, and it is not written as lost.
        await h.RunAsync(RepoRunCutOff.Everything);

        (h.HasGroup(existing), h.HasGroup(file)).ShouldBe((false, true));
        h.LostFiles().ShouldBeEmpty();

        // The caller saw a commit succeed.
        transaction.EndReason.ShouldBeNull();
        var next = await RepoTransactionTestHarness.AddAsync(transaction, "next");
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(next).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_TransactionEndedAsOverAgeByARun_IsCommittedLate_InItsOwnSession_WithNoTake()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        var result = await transaction.CommitAsync(async _ =>
        {
            // The database commit hangs for longer than the longest database commit, and a run ends the staging as lost.
            h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
            (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);

            (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Lost, "ASL"));
        });

        result.Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        (h.KindsOf(journal), h.Owner.SessionCount).ShouldBe(("ASLC", 1));
        h.HasGroup(file).ShouldBeTrue();
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_InstanceDisposed_TheLateCommitFails_TheCallReturns_AndNothingOnDiskIsTouched()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        var result = await transaction.CommitAsync(async _ => await h.Owner.DisposeAsync());

        // The session ended with the dispose, so this is a late commit whose take cannot be made. The call returns all the same.
        (result.Outcome, result.IsCommitted, result.CompletionFailed).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, true));
        result.Error.ShouldBeOfType<ObjectDisposedException>();
        h.KindsOf(journal).ShouldBe("AS");
        h.HasGroup(file).ShouldBeTrue();

        // The call freed the object for its next batch, and the dispose of the owner has ended it, as it ends every transaction of the owner
        // (decision 155).
        transaction.Journal.ShouldBeNull();
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        // Nothing tries it again in this instance. The next owner finds the transaction staged and holds it as lost, and keeps its file.
        await using var next = await h.Repo.OpenNewOwnerAsync(create: false);

        h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_LineCannotBeWritten_AndTheTakeCannotBeMade_TheLateCommitFailsOnce_AndTheTransactionStaysLost()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: _shortWait);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        IDisposable? away = null;
        h.Owner.TakeRunDue();

        var result = await transaction.CommitAsync(_ =>
        {
            // The volume goes away once the database commit has returned: the append of the commit's line fails, which ends the session, and
            // the take that the late commit asks for fails for the whole access wait.
            RepoOwnerTestHarness.FailJournalAppends(h.Owner);
            away = h.FailTakes();

            return Task.CompletedTask;
        });

        // The commit never fails loudly: the call returns, and says that its completion failed, which is what the completion-failed event is
        // raised from. It was tried once.
        (result.Outcome, result.IsCommitted, result.CompletionFailed).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, true));
        result.Error.ShouldBeOfType<TimeoutException>();
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        // The transaction object is free for its next batch, and a dispose of it removes nothing: the batch is committed for its caller.
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();
        await transaction.DisposeAsync();
        h.HasGroup(file).ShouldBeTrue();

        // Nothing is kept to be written later: once the volume is back, the next session start finds the transaction staged and holds it as
        // lost, and no run writes its commit.
        away!.Dispose();

        // The short access wait is for the take that fails. This take succeeds, and on a loaded machine it can take longer than that, so it gets
        // the usual wait.
        (await h.Owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
        await h.RunAsync();

        h.StateInJournal(journal).ShouldBeNull();
        h.LostFiles().Select(l => l.Transaction).ShouldBe([journal.TransactionId]);
        h.HasGroup(file).ShouldBeTrue();
    }

    // The commit with no database commit

    [TestMethod]
    public async Task CommitWithoutDatabase_StagesAndCommits()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;
        var atStaged = new List<(string Lines, long Unflushed)>();

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.Staged)
                atStaged.Add((h.KindsOf(journal), h.UnflushedLength()));
        };

        var result = await transaction.CommitWithoutDatabaseAsync();

        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        atStaged.ShouldBe([("ADS", 0)]);
        h.KindsOf(journal).ShouldBe("ADSC");
        h.AddsOf(journal).ShouldBe([added.Guid]);
        h.DeletionsOf(journal).ShouldBe([existing.Guid]);
        transaction.Journal.ShouldBeNull();
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task CommitWithoutDatabase_OfATransactionWhoseSessionHasEnded_Throws_AndCommitsNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        h.EndSession();

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitWithoutDatabaseAsync());

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        (h.KindsOf(journal), h.Owner.SessionCount).ShouldBe(("A", 1));

        await h.Owner.EnsureLockAsync();
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task CommitWithoutDatabase_OfAStagedTransactionKnownNotToHaveCommitted_IsRefused_AndItsDeletionIsNotCarriedOut()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;

        // The database definitely did not commit: the row that references the file is still there.
        await Should.ThrowAsync<DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(new DatabaseFailure(definite: true))));
        journal.IsKnownNotCommitted.ShouldBeTrue();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitWithoutDatabaseAsync());

        ex.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("through CommitAsync");

        // Nothing was committed. The transaction is as it was: staged, known not to have committed, and no line commits its deletion.
        transaction.EndReason.ShouldBeNull();
        (journal.State, journal.IsKnownNotCommitted).ShouldBe((JournalTransactionState.Staged, true));
        h.KindsOf(journal).ShouldBe("DS");

        // So a dispose still rolls it back, and the file stays, whatever a run is told to remove.
        await transaction.DisposeAsync();

        h.KindsOf(journal).ShouldBe("DSUE");
        await h.RunAsync(RepoRunCutOff.Everything);
        h.HasGroup(existing).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CommitWithoutDatabase_OfAStagedTransaction_IsRefusedBeforeAnythingIsAskedFor(bool attempted)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();

        // Staged by a database commit that threw, or by one that was never reached.
        var (transaction, file) = attempted ? await h.StagedTransactionAsync() : await h.StagedWithoutAttemptAsync();
        var journal = transaction.Journal!;

        // Refused for what the transaction is, before the lock is asked for: an instance that has not been used for a while would otherwise
        // make an ownership check first.
        h.MakeIdle();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitWithoutDatabaseAsync()))
            .ShouldBeOfType<InvalidOperationException>();

        (h.Owner.HealthChecksActive, h.Owner.IsTakeInProgress).ShouldBe((false, false));
        transaction.EndReason.ShouldBeNull();
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Staged, "AS"));
        h.HasGroup(file).ShouldBeTrue();
    }

    // What a look at the end reason finds while a commit is being made

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndReason_BetweenTheJournalsCommitAndTheNextBatch_IsNoEnd(bool late)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        (JournalTransactionState State, RepoTransactionEndReason? Reason, bool HasJournal) seen = default;

        h.Factory.StepHook = (step, committing) =>
        {
            // As another thread would look: the journal has finished the transaction, and the object is about to be free for its next batch.
            if (step is RepoTransactionStep.JournalCommitReturned)
                seen = (journal.State, committing.EndReason, committing.Journal is not null);
        };

        await transaction.CommitAsync(_ =>
        {
            // In its own session, or as a late commit, in a session that the commit's own take started.
            if (late)
                h.EndSession();

            return Task.CompletedTask;
        });

        seen.ShouldBe((JournalTransactionState.Committed, null, true));
        transaction.EndReason.ShouldBeNull();
    }
}
