using FulcrumFS.Journal;

namespace FulcrumFS;

// The late commit of the journal over the owner of a repository, with the real lock: every commit whose C cannot be written in its own
// session, and every commit that returns for a lost transaction, with the take that it makes through the owner or does not make.
//
// These are on the real owner because the take is the owner's, and so is the moment at which the owner knows that a session has ended. A
// session ends by itself and answers the callers that waited for a flush before the owner has forgotten the hold. A model of the lock in which
// giving up is one step cannot show a commit that asks for the lock in that moment.
[PrefixTestClass]
public sealed class RepoOwnerLateCommitTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateCommit_InTheMomentBetweenTheEndOfItsSessionAndTheForgettingOfTheHold_IsNotToldThatTheLockIsHeld_AndMakesTheTake(
        bool waitsForItsFlush)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: 1);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();
        var first = owner.JournalSession!;
        var flushing = new RepoOwnerTestHarness.Gate();
        using var appended = new ManualResetEventSlim();
        using var inTheMoment = new ManualResetEventSlim();
        Task<JournalCommitResult>? commit = null;
        Task<JournalAddResult>? add = null;

        if (waitsForItsFlush)
        {
            // Another add makes the shared flush and is held inside it, so the commit appends its C and waits for a flush that it does not make
            // itself: it is answered by whoever ends the session, on another thread.
            int flushes = 0;

            first.StepHook = (step, _) =>
            {
                if (step is JournalSessionStep.Flushing && Interlocked.Increment(ref flushes) is 1)
                    flushing.Enter();
            };

            var other = owner.Journal.Begin();
            add = Task.Run(async () => (await RepoOwnerTestHarness.TryAddAsync(owner, other)).Result);
            flushing.WaitUntilReached();

            owner.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.CommitAppended)
                    appended.Set();

                // The commit asks for the lock only once the health check is in the moment. Left to itself it can get there first: its take
                // then gives the hold up on the commit's own thread, where the hook below would wait for the commit that is running it.
                else if (step is JournalStep.LateCommitTaking)
                    inTheMoment.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
            };

            commit = Task.Run(() => owner.Journal.CommitAsync(transaction).AsTask());
            appended.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        }

        JournalCommitResult result = default;
        bool? heldInTheMoment = null;
        int entered = 0;

        // The session has ended and its waiters have been answered, and the instance has not forgotten the hold yet. The commit goes on to its
        // late commit in that moment, or is made in it, and asks the owner for the lock.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockGivingUp && Interlocked.Exchange(ref entered, 1) is 0)
            {
                heldInTheMoment = owner.IsLockHeld;
                inTheMoment.Set();
                commit ??= owner.Journal.CommitAsync(transaction).AsTask();
                result = commit.WaitAsync(RepoOwnerTestHarness.Timeout).GetAwaiter().GetResult();
            }
        };

        // A health check finds the lock handle dead.
        RepoOwnerTestHarness.FailNextProbe(owner);
        owner.RunHealthCheck();

        // The owner did not say that the lock was held on the strength of what it still remembered. The commit waited for the take, which gave
        // the old hold up and started a new session, and wrote its line there: the one try was made with a take.
        heldInTheMoment.ShouldBe(false);
        (result.Outcome, result.Error, owner.SessionCount, owner.IsLockHeld).ShouldBe((JournalCommitOutcome.CommittedLate, null, 2, true));
        (first.IsEnded, owner.JournalSession!.IsEnded).ShouldBe((true, false));
        owner.JournalSession.ShouldNotBeSameAs(first);

        // The C that was appended in the first session did not count, and the new session read it all the same: the late commit repeats it. A
        // commit that came after the session had ended wrote none, and the new session held the transaction as lost until its late commit.
        h.KindsInJournal(transaction).ShouldBe(waitsForItsFlush ? "ADSCC" : "ADSLC");
        (h.ReadJournal().StateOf(transaction.TransactionId), h.HasGroup(file)).ShouldBe((JournalReadState.Committed, true));
        owner.Journal.IsLateCommitNoted(transaction.TransactionId).ShouldBeTrue();

        flushing.Open();

        if (add is not null)
            (await add.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalAddResult.SessionEnded);
    }

    [TestMethod]
    public async Task Owner_BetweenTheEndOfItsSessionAndTheForgettingOfItsHold_SaysToNobodyThatTheLockIsHeld()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var first = owner.JournalSession!;
        (bool Held, RepoRunEntry Run, bool Confirmed)? inTheMoment = null;
        Task? asked = null;
        int entered = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockGivingUp && Interlocked.Exchange(ref entered, 1) is 0)
            {
                // A scheduled run, which must not take the lock, looks and tries to enter. A run asks for a confirmation that is allowed to be an
                // hour old, and the last one is a moment old.
                bool held = owner.IsLockHeld;
                var entry = owner.TryEnterRun(out var run);
                run?.Dispose();

                inTheMoment = (held, entry, owner.ConfirmOwnership(TimeSpan.FromHours(1)));

                // An operation of the application asks for the lock.
                asked = owner.EnsureLockAsync().AsTask();
                asked.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
            }
        };

        // The session ends by itself: an append fails. No ownership check has failed, and the lock handle works.
        RepoOwnerTestHarness.FailJournalAppends(owner);

        using (var journal = first.EnterLock())
            journal.TryAppend("E 0000000000000001\n"u8, out _).ShouldBeFalse();

        // Nobody was told that the lock is held for a session that has ended: not whoever looks, not a run, and not a check that goes by an
        // earlier confirmation. The operation waited for a take, which started a new session.
        inTheMoment.ShouldBe((false, RepoRunEntry.NotOwner, false));
        asked.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();

        (first.EndReason, owner.SessionCount, owner.IsLockHeld).ShouldBe((JournalSessionEndReason.AppendFailed, 2, true));
        (owner.JournalSession!.IsEnded, ReferenceEquals(owner.JournalSession, first)).ShouldBe((false, false));
        owner.ConfirmOwnership().ShouldBeTrue();
    }

    [TestMethod]
    public async Task IdleInstance_WhoseSessionHasEnded_DoesNotResumeOnItsCheck_AndTakesTheLockAgain()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var first = owner.JournalSession!;
        Task? asked = null;
        int entered = 0;

        // The instance has not been used for a health-check interval: it stops its checks and goes on holding the lock.
        h.Time.Advance(TimeSpan.FromHours(2));
        owner.RunHealthCheck();
        (owner.HealthChecksActive, owner.IsLockHeld).ShouldBe((false, true));

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockGivingUp && Interlocked.Exchange(ref entered, 1) is 0)
            {
                // The next operation of the application waits for one ownership check, which takes the place of a take. The lock handle works
                // and the session file holds the instance's own ID: the check would pass.
                asked = owner.EnsureLockAsync().AsTask();
                asked.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
            }
        };

        // A flush of the idle instance's session fails, as that of a rollback or of a late commit can, which make no take.
        first.End(JournalSessionEndReason.FlushFailed, new IOException("The volume has gone."));

        // An ended session counts as a failed check: there is none to go on with. The take was made, and started a new session.
        asked.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
        (owner.SessionCount, owner.IsLockHeld, owner.HealthChecksActive).ShouldBe((2, true, true));
        (owner.JournalSession!.IsEnded, ReferenceEquals(owner.JournalSession, first)).ShouldBe((false, false));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_WithADeletion_WhoseFlushIsNotConfirmed_IsWrittenAsALateCommit_WhichIsItsOneFurtherTry(bool notOwner)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: 1);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();
        var first = owner.JournalSession!;

        if (notOwner)
            RepoOwnerTestHarness.FailNextProbe(owner);
        else
            RepoOwnerTestHarness.FailNextJournalFlush(owner);

        var result = await owner.Journal.CommitAsync(transaction);

        // The session ended, the commit made the take, which started a new session, and its lone C was appended there and confirmed. Nothing
        // failed as far as the caller is concerned.
        (result.Outcome, result.IsCommitted, result.CompletionFailed, result.Error).ShouldBe((JournalCommitOutcome.CommittedLate, true, false, null));
        first.EndReason.ShouldBe(notOwner ? JournalSessionEndReason.LockGivenUp : JournalSessionEndReason.FlushFailed);
        (owner.SessionCount, owner.IsLockHeld, owner.JournalSession!.IsEnded, transaction.State).ShouldBe((2, true, false, JournalTransactionState.Committed));

        // The first C was on disk, though it did not count, so the session start read the transaction as committed and carried it as it is. The
        // late commit's C, in the new session, repeats it, which changes nothing.
        h.KindsInJournal(transaction).ShouldBe("ADSCC");
        (h.ReadJournal().StateOf(transaction.TransactionId), h.HasGroup(file), owner.Journal.FileCount).ShouldBe((JournalReadState.Committed, true, 0));
        owner.Journal.IsLateCommitNoted(transaction.TransactionId).ShouldBeTrue();

        // And a third session reads the two lines as one commit.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        await owner.EnsureLockAsync();

        (h.ReadJournal().StateOf(transaction.TransactionId), h.HasGroup(file), owner.Journal.FileCount).ShouldBe((JournalReadState.Committed, true, 0));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task Commit_WhoseAppendFails_IsWrittenAsALateCommit_WithOrWithoutADeletion(int deletions)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: deletions);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();
        JournalFilePhase? heldAs = null;

        RepoOwnerTestHarness.FailJournalAppends(owner);

        owner.Journal.StepHook = (step, _) =>
        {
            // The new session read the S and no C, and holds the transaction as lost, with its file in the set.
            if (step is JournalStep.SessionEntered && owner.Journal.TryGetFileStatus(file, out var status))
                heldAs = status.Phase;
        };

        var result = await owner.Journal.CommitAsync(transaction);

        (result.Outcome, owner.SessionCount, owner.IsLockHeld).ShouldBe((JournalCommitOutcome.CommittedLate, 2, true));
        heldAs.ShouldBe(JournalFilePhase.Lost);

        // In the hold that appended the lone C, the transaction's files left the set, and the ID was noted until a run has acted on it.
        (owner.Journal.FileCount, owner.Journal.TransactionCount, owner.Journal.IsLateCommitNoted(transaction.TransactionId)).ShouldBe((0, 0, true));
        owner.Journal.TryGetLostTimestamp(transaction.TransactionId, out _).ShouldBeFalse();

        // In the journal the transaction was lost and then committed.
        h.KindsInJournal(transaction).ShouldBe(deletions is 0 ? "ASLC" : "ADSLC");

        var status = h.ReadJournal().Transactions[transaction.TransactionId];
        (status.State, status.WasLost, h.HasGroup(file)).ShouldBe((JournalReadState.Committed, true, true));
    }

    [TestMethod]
    public async Task LateCommit_AfterItsSessionEnded_InASessionThatAnotherOperationStartedMeanwhile_MakesNoTakeOfItsOwn()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 2);
        var files = RepoOwnerTestHarness.FilesInSet(owner, transaction);

        // The session ends while the database commit is in flight, and another operation of the application makes the take.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        await owner.EnsureLockAsync();

        (owner.SessionCount, transaction.State).ShouldBe((2, JournalTransactionState.Lost));
        RepoOwnerTestHarness.FilesInSet(owner, transaction).ShouldBe(files, ignoreOrder: true);
        owner.Journal.TryGetLostTimestamp(transaction.TransactionId, out _).ShouldBeTrue();

        // The database commit returns. The same instance holds the lock, in a new session.
        var result = await owner.Journal.CommitAsync(transaction);

        (result.Outcome, owner.SessionCount).ShouldBe((JournalCommitOutcome.CommittedLate, 2));
        (owner.Journal.FileCount, owner.Journal.TransactionCount, transaction.State).ShouldBe((0, 0, JournalTransactionState.Committed));
        h.KindsInJournal(transaction).ShouldBe("AASLC");
        files.ShouldAllBe(f => h.HasGroup(f));

        // The commit is not made again.
        (await owner.Journal.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.KindsInJournal(transaction).ShouldBe("AASLC");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task LateCommit_InItsOwnSession_AfterTheTransactionBecameLost_AppendsItsLoneLine_AndMakesNoTake(int deletions)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: deletions);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();
        var session = owner.JournalSession!;
        int flushes = 0;

        // A run ends the transaction as lost while its database commit is in flight.
        h.Time.Advance(TimeSpan.FromMinutes(31));
        owner.Journal.EndOverAgeStaged().ShouldBe(1);
        transaction.State.ShouldBe(JournalTransactionState.Lost);

        session.StepHook = (step, _) => flushes += step is JournalSessionStep.Flushing ? 1 : 0;

        var result = await owner.Journal.CommitAsync(transaction);

        // The session goes on, so the lone C is appended to it, confirmed if the commit holds a deletion. No take was made.
        (result.Outcome, flushes, owner.SessionCount).ShouldBe((JournalCommitOutcome.CommittedLate, deletions, 1));
        (owner.JournalSession, session.IsEnded).ShouldBe((session, false));
        (owner.Journal.FileCount, owner.Journal.TransactionCount, owner.Journal.IsLateCommitNoted(transaction.TransactionId)).ShouldBe((0, 0, true));

        h.KindsInJournal(transaction).ShouldBe(deletions is 0 ? "ASLC" : "ADSLC");
        (h.ReadJournal().StateOf(transaction.TransactionId), h.HasGroup(file)).ShouldBe((JournalReadState.Committed, true));
    }

    [TestMethod]
    public async Task LateCommit_InItsOwnSession_WhoseConfirmationFails_HasFailed_AndMakesNoTake()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: 1);

        h.Time.Advance(TimeSpan.FromMinutes(31));
        owner.Journal.EndOverAgeStaged().ShouldBe(1);
        RepoOwnerTestHarness.FailNextJournalFlush(owner);

        var result = await owner.Journal.CommitAsync(transaction);

        // The append was the late commit's one try, and its confirmation failed. The session has ended, and nothing took the lock again.
        result.Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        result.Error.ShouldBeOfType<IOException>();
        (owner.SessionCount, owner.IsLockHeld, owner.IsTakeInProgress).ShouldBe((1, false, false));
        (await owner.Journal.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        owner.SessionCount.ShouldBe(1);
    }

    [TestMethod]
    public async Task LateCommit_IsRefused_AfterARollbackThatWasAccepted_WhateverThatRollbackCameTo_AndMakesNoTake()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var rolledBack = await h.OpenTransactionAsync(owner);
        var notConfirmed = await h.OpenTransactionAsync(owner);

        (await owner.Journal.StageAsync(rolledBack)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        (await owner.Journal.StageAsync(notConfirmed)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        // No attempt was made for either, so each is known not to have committed, and its rollback is accepted.
        (await owner.Journal.RollbackAsync(rolledBack)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        RepoOwnerTestHarness.FailNextProbe(owner);
        (await owner.Journal.RollbackAsync(notConfirmed)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        owner.IsLockHeld.ShouldBeFalse();

        // No commit is honoured for a transaction whose rollback was accepted: no attempt can be in flight for it. That holds also for the one
        // whose U was not confirmed, which the next session may come to hold as lost. Neither takes the lock.
        (await owner.Journal.CommitAsync(rolledBack)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
        (await owner.Journal.CommitAsync(notConfirmed)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);

        (owner.SessionCount, owner.IsLockHeld, owner.IsTakeInProgress).ShouldBe((1, false, false));
        (h.KindsInJournal(rolledBack), h.KindsInJournal(notConfirmed)).ShouldBe(("ASUE", "ASU"));
    }

    [TestMethod]
    public async Task Commit_OfATransactionThatASessionStartAbandoned_IsRefused()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.OpenTransactionAsync(owner);

        RepoOwnerTestHarness.FailHealthCheck(owner);
        await owner.EnsureLockAsync();

        transaction.State.ShouldBe(JournalTransactionState.Abandoned);
        (await owner.Journal.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
        owner.SessionCount.ShouldBe(2);
    }

    [TestMethod]
    public async Task LateCommit_ThatRacesASessionStart_WaitsForTheTakeThatIsUnderWay_AndAppendsToTheNewSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: 1);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();
        var moved = new RepoOwnerTestHarness.Gate();
        int reached = 0;

        // The session ends, and the take that another operation makes is held up after its carry is in place.
        RepoOwnerTestHarness.FailHealthCheck(owner);

        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionCarryMoved && Interlocked.Increment(ref reached) is 1)
                moved.Enter();
        };

        var operation = Task.Run(() => owner.EnsureLockAsync().AsTask());
        moved.WaitUntilReached();

        // The late commit waits for the take that is under way, as every operation does: there is one take at a time.
        var commit = owner.Journal.CommitAsync(transaction).AsTask();

        (commit.IsCompleted, owner.IsTakeInProgress).ShouldBe((false, true));
        h.KindsInJournal(transaction).ShouldBe("ADSL");

        moved.Open();

        (await commit.WaitAsync(RepoOwnerTestHarness.Timeout)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        await operation.WaitAsync(RepoOwnerTestHarness.Timeout);

        // The start held the transaction as lost, and the commit took its files out of the set and noted its ID.
        (owner.SessionCount, owner.Journal.FileCount, owner.Journal.IsLateCommitNoted(transaction.TransactionId)).ShouldBe((2, 0, true));
        (h.KindsInJournal(transaction), h.HasGroup(file)).ShouldBe(("ADSLC", true));
    }

    [TestMethod]
    public async Task LateCommit_WhoseTakeFailsInAWayThatTryingAgainDoesNotMend_FailsWithWhatTheTakeFailedWith()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner);

        // The session ends, and the info file is not one that this library can read when the take is made.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        File.WriteAllText(h.Layout.InfoFilePath.PathExport, "this is not an info file\n");

        var result = await owner.Journal.CommitAsync(transaction);

        (result.Outcome, result.IsCommitted, owner.IsLockHeld).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, false));
        result.Error.ShouldBeOfType<InvalidDataException>();
        h.KindsInJournal(transaction).ShouldBe("AS");
    }

    [TestMethod]
    public async Task LateCommit_ForATransactionThatTheSessionHoldsAsARollback_IsNotReportedAsWritten()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();
        var segment = JournalSegment.GetFile(h.Layout.Journal.Directory, 1);

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // What cannot come about while the journal is what the instance wrote: the S, which had its confirmed flush, is not there when the next
        // session reads, as after the repository directory was swapped under the instance. That session finds the transaction not staged, and
        // cannot remove its group yet.
        using (var stream = new FileStream(segment.PathExport, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            stream.SetLength(stream.Length - JournalSegmentFormat.StateLineLength);

        owner.Groups.MovingHook = _ => throw new IOException("A file of the group is open.");
        await owner.EnsureLockAsync();

        owner.Journal.TryGetFileStatus(file, out var status).ShouldBeTrue();
        status.Phase.ShouldBe(JournalFilePhase.RollingBack);

        var result = await owner.Journal.CommitAsync(transaction);

        // A C after a U counts for nothing, so none is appended, and the commit is not said to have been written: its caller reports the
        // failure.
        result.Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        result.Error.ShouldBeOfType<InvalidDataException>();
        (h.KindsInJournal(transaction), owner.Journal.IsLateCommitNoted(transaction.TransactionId)).ShouldBe(("AU", false));
    }

    [TestMethod]
    public async Task LateCommit_WhoseNewSessionEndsBeforeItsLineIsConfirmed_HasFailed_AndTheNextStartReadsWhatIsThere()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = await h.AttemptingTransactionAsync(owner, adds: 1, deletions: 1);
        var file = RepoOwnerTestHarness.FilesInSet(owner, transaction).Single();

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // The take succeeds, and the session that it started ends at the confirmation of the lone C: a second end of the session.
        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.LateCommitAppended)
                RepoOwnerTestHarness.FailNextProbe(owner);
        };

        var result = await owner.Journal.CommitAsync(transaction);

        (result.Outcome, owner.SessionCount, owner.IsLockHeld).ShouldBe((JournalCommitOutcome.LateCommitFailed, 2, false));
        (await owner.Journal.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        (owner.SessionCount, owner.IsTakeInProgress).ShouldBe((2, false));

        // The line was appended, so the next start reads the transaction as committed, and notes its late commit again until a run has acted on
        // it. Had the line been lost, the transaction would have stayed lost: either way the file is kept.
        owner.Journal.StepHook = null;
        await owner.EnsureLockAsync();

        var status = h.ReadJournal().Transactions[transaction.TransactionId];

        (status.State, status.WasLost, h.HasGroup(file), owner.Journal.FileCount).ShouldBe((JournalReadState.Committed, true, true, 0));
        owner.Journal.IsLateCommitNoted(transaction.TransactionId).ShouldBeTrue();
    }
}
