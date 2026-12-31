using FulcrumFS.Journal;

namespace FulcrumFS;

// The journal over the owner of a repository, with the real lock, session file and groups: the session start that each take makes, what it
// hands on, the take that a late commit makes, and a take that fails at each point and is made again, by the same instance and by another.
[PrefixTestClass]
public sealed class RepoOwnerJournalEngineTests
{
    [TestMethod]
    public async Task SecondOwner_OnTheDirectoryOfOneThatStopped_RollsBackWhatWasNotStaged_AndHoldsWhatWasStagedAsLost()
    {
        var h = new RepoOwnerTestHarness();
        Guid openFile, stagedFile, committedFile, deletedFile;
        JournalTransactionId open, staged, committed;

        await using (var first = h.NewOwner())
        {
            await first.OpenAsync(create: true);
            deletedFile = h.CreateExistingFile();

            var t1 = first.Journal.Begin();
            var t2 = first.Journal.Begin();
            var t3 = first.Journal.Begin();

            (open, openFile) = (t1.TransactionId, await AddAsync(first, t1));
            (staged, stagedFile) = (t2.TransactionId, await AddAsync(first, t2));
            (committed, committedFile) = (t3.TransactionId, await AddAsync(first, t3));

            first.Journal.Delete(t3, deletedFile).ShouldBe(JournalDeleteResult.Recorded);
            (await first.Journal.StageAsync(t2)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            (await first.Journal.StageAsync(t3)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            first.Journal.TryBeginAttempt(t3).ShouldBe(JournalAttemptResult.Started);
            (await first.Journal.CommitAsync(t3)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

            // The instance stops. Disposing it appends nothing for the transactions it has in memory: it writes no L.
        }

        Read(h).Lines.ShouldNotContain(l => l.Kind == JournalSegmentLineKind.Lost || l.Kind == JournalSegmentLineKind.RollingBack);

        await using var second = h.NewOwner();
        await second.OpenAsync(create: false);

        // The second instance does not ask whose lines it finds: everything pending in the journal is abandoned.
        var reading = Read(h);

        (reading.StateOf(open), reading.StateOf(staged), reading.StateOf(committed))
            .ShouldBe((JournalReadState.Ended, JournalReadState.Lost, JournalReadState.Committed));

        (h.HasGroup(openFile), h.HasGroup(stagedFile), h.HasGroup(committedFile), h.HasGroup(deletedFile)).ShouldBe((false, true, true, true));
        h.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).Order().ShouldBe(["0000000001.carry", "0000000002.log"]);

        second.Journal.TryGetFileStatus(stagedFile, out var status).ShouldBeTrue();
        (status.TransactionId, status.Phase, second.Journal.FileCount).ShouldBe((staged, JournalFilePhase.Lost, 1));

        // What the start found is queued for the next operation to raise, and a run is noted as due.
        var start = RepoOwnerTestHarness.DrainNotices(second).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        var journal = start.Journal;

        (start.IsFirstSession, start.LeftUnfinishedWork).ShouldBe((true, false));
        (journal.Abandoned, journal.Lost, journal.TransactionsRolledBack, journal.TransactionsMadeLost, journal.RollbacksFinished, journal.LostFiles)
            .ShouldBe((0, 0, 1, 1, 1, 0));

        second.RunDue.ShouldBe(RepoRunDue.SessionStarted);
        (second.JournalSession, second.JournalSession!.IsEnded).ShouldBe((second.Journal.Session, false));
    }

    [TestMethod]
    public async Task Layout_RequiresTheDirectoriesOfTheLostFilesAndTheWaitingFiles_AndACreatingOpenRestoresThem()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        var journal = h.Layout.Journal;
        (journal.LostDirectory.Exists, journal.WaitingDirectory.Exists).ShouldBe((true, true));

        // Nothing of the journal that kept one record for each transaction is created or required.
        journal.Directory.CombineDirectory("done", PathOptions.None).Exists.ShouldBeFalse();

        foreach (var directory in new[] { journal.LostDirectory, journal.WaitingDirectory })
        {
            directory.Delete();

            await using var owner = h.NewOwner();

            await Should.ThrowAsync<DirectoryNotFoundException>(() => owner.TakeOnceAsync());
            owner.IsLockHeld.ShouldBeFalse();

            await owner.OpenAsync(create: true);
            (owner.IsLockHeld, directory.Exists).ShouldBe((true, true));
        }
    }

    [TestMethod]
    public async Task LateCommit_AfterTheSessionEnded_MakesTheTakeThroughTheOwner_AndIsWrittenInTheNewSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = owner.Journal.Begin();
        var file = await AddAsync(owner, transaction);

        owner.Journal.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        (await owner.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        owner.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);

        // A health check fails while the database commit is in flight: the session ends, and the lock is given up.
        var first = owner.JournalSession!;
        RepoOwnerTestHarness.FailHealthCheck(owner);
        (first.IsEnded, owner.IsLockHeld).ShouldBe((true, false));

        // The database commit returns. The commit makes the take, which starts a new session, and writes its lone C there.
        var result = await owner.Journal.CommitAsync(transaction);

        (result.Outcome, owner.IsLockHeld, owner.SessionCount).ShouldBe((JournalCommitOutcome.CommittedLate, true, 2));
        owner.JournalSession.ShouldNotBeSameAs(first);

        var reading = Read(h);

        (reading.StateOf(transaction.TransactionId), reading.Transactions[transaction.TransactionId].WasLost).ShouldBe((JournalReadState.Committed, true));
        (h.HasGroup(file), owner.Journal.FileCount, owner.Journal.IsLateCommitNoted(transaction.TransactionId)).ShouldBe((true, 0, true));

        // The session start that the take made is handed on as any other.
        var starts = RepoOwnerTestHarness.DrainNotices(owner).Select(n => n.SessionStart.ShouldNotBeNull()).ToList();

        starts.Select(s => s.Number).ShouldBe([1, 2]);
        (starts[1].Journal.Lost, starts[1].Journal.TransactionsMadeLost).ShouldBe((1, 1));
    }

    [TestMethod]
    public async Task LateCommit_WhileAnotherInstanceHoldsTheLockForLongerThanTheAccessWait_FailsOnce_AndTheCallReturns()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner(accessWait: TimeSpan.FromMilliseconds(300));

        // The short wait is for the late commit's take alone. The take that opens the repository has no bound, so that a machine under load
        // cannot make it run out, and nothing between it and the commit waits for a take: the lock is held until the check fails.
        await owner.TakeOnceAsync(create: true);

        var transaction = owner.Journal.Begin();
        var file = await AddAsync(owner, transaction);

        (await owner.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        owner.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // Another instance takes the lock, finds the transaction staged, and holds it as lost.
        await using var other = h.NewOwner();
        await other.OpenAsync(create: false);

        var result = await owner.Journal.CommitAsync(transaction).AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        // The take was not complete within the access wait, which was the late commit's one try. The call returns all the same, and its
        // caller raises the event that reports the failure.
        (result.Outcome, result.IsCommitted, result.CompletionFailed, owner.IsLockHeld).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, true, false));
        result.Error.ShouldBeOfType<TimeoutException>();
        (await owner.Journal.CommitAsync(transaction)).ShouldBe(result);

        // The transaction stays lost with the other instance, and its file is kept: the database holds the commit, and a resolution says so.
        other.Journal.TryGetFileStatus(file, out var status).ShouldBeTrue();
        (status.Phase, h.HasGroup(file), Read(h).StateOf(transaction.TransactionId)).ShouldBe((JournalFilePhase.Lost, true, JournalReadState.Lost));
    }

    [TestMethod]
    public async Task Commit_OnAnOwnerThatHasBeenDisposed_Returns_TouchesNothing_AndTheNextOwnerHoldsTheTransactionAsLost()
    {
        var h = new RepoOwnerTestHarness();
        var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = owner.Journal.Begin();
        var file = await AddAsync(owner, transaction);

        (await owner.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        owner.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);

        await owner.DisposeAsync();

        var names = h.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).ToList();
        var result = await owner.Journal.CommitAsync(transaction);

        result.Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        result.Error.ShouldBeOfType<ObjectDisposedException>();
        h.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).ShouldBe(names);

        // A rollback or a dispose of the transaction does nothing either, and makes no take: its session has ended.
        (await owner.Journal.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        h.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).ShouldBe(names);

        await using var next = h.NewOwner();
        await next.OpenAsync(create: false);

        (Read(h).StateOf(transaction.TransactionId), h.HasGroup(file)).ShouldBe((JournalReadState.Lost, true));
    }

    [TestMethod]
    [DataRow(nameof(JournalStep.SessionTransactionsEnded), false)]
    [DataRow(nameof(JournalStep.SessionInputListed), true)]
    [DataRow(nameof(JournalStep.SessionInputRead), false)]
    [DataRow(nameof(JournalStep.SessionCarryMoved), true)]
    [DataRow(nameof(JournalStep.SessionInputDeleted), false)]
    [DataRow(nameof(JournalStep.SessionSegmentCreated), true)]
    [DataRow(nameof(JournalStep.SessionEntered), false)]
    [DataRow(nameof(JournalStep.SessionEntered), true)]
    public async Task Take_ThatFailsAtAPointOfItsSessionStart_GivesTheLockUp_AndIsMadeAgain_ByTheSameInstanceOrByAnother(string step, bool byAnother)
    {
        var where = Enum.Parse<JournalStep>(step);
        var h = new RepoOwnerTestHarness();
        Guid openFile, stagedFile;
        JournalTransactionId open, staged;

        await using (var earlier = h.NewOwner())
        {
            await earlier.OpenAsync(create: true);

            var t1 = earlier.Journal.Begin();
            var t2 = earlier.Journal.Begin();

            (open, openFile) = (t1.TransactionId, await AddAsync(earlier, t1));
            (staged, stagedFile) = (t2.TransactionId, await AddAsync(earlier, t2));
            (await earlier.Journal.StageAsync(t2)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        }

        await using var owner = h.NewOwner();
        bool failed = false;

        owner.Journal.StepHook = (at, _) =>
        {
            if (at == where && !failed)
            {
                failed = true;
                throw new IOException("The volume went away.");
            }
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        // The take holds nothing: the session that it had created, if it had, has ended, and the lock is free for anybody.
        (owner.IsLockHeld, owner.IsTakeInProgress, owner.JournalSession, owner.SessionCount).ShouldBe((false, false, null, 0));
        owner.Journal.Session?.IsEnded.ShouldBe(true);
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // Nothing that could be referenced was removed by a start that did not finish.
        h.HasGroup(stagedFile).ShouldBeTrue();

        await using var other = h.NewOwner();
        var next = byAnother ? other : owner;

        await next.EnsureLockAsync();

        // Every step can be repeated: the start is run again from the beginning, and comes to what one that was not interrupted comes to.
        var reading = Read(h);

        (reading.StateOf(open), reading.StateOf(staged)).ShouldBe((JournalReadState.Ended, JournalReadState.Lost));
        (h.HasGroup(openFile), h.HasGroup(stagedFile)).ShouldBe((false, true));

        next.Journal.TryGetFileStatus(stagedFile, out var status).ShouldBeTrue();
        (status.Phase, next.Journal.FileCount, next.JournalSession!.IsEnded).ShouldBe((JournalFilePhase.Lost, 1, false));

        var names = h.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal).ToList();

        names.Count.ShouldBe(2);
        (names[0].EndsWith(".carry", StringComparison.Ordinal), names[1].EndsWith(".log", StringComparison.Ordinal)).ShouldBe((true, true));
    }

    [TestMethod]
    public async Task SessionStart_WhoseOwnershipCheckFindsTheLockHandleDead_FailsTheTake_HavingMovedDeletedAndRemovedNothing()
    {
        var h = new RepoOwnerTestHarness();
        Guid file;

        await using (var earlier = h.NewOwner())
        {
            await earlier.OpenAsync(create: true);
            file = await AddAsync(earlier, earlier.Journal.Begin());
        }

        await using var owner = h.NewOwner();
        var steps = new List<RepoOwnerStep>();

        // The volume goes away after the start has read its input and before its check.
        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionInputRead)
            {
                owner.StepHook = steps.Add;
                RepoOwnerTestHarness.FailNextProbe(owner);
            }
        };

        var error = await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        error.Message.ShouldContain("Nothing was moved, deleted or removed");
        (owner.IsLockHeld, owner.JournalSession, h.HasGroup(file)).ShouldBe((false, null, true));

        var names = h.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).ToList();

        names.ShouldContain("0000000001.log");
        names.ShouldNotContain("0000000001.carry");
        names.Count.ShouldBe(2);

        // The next take removes the temporary file that this one left, and decides.
        owner.Journal.StepHook = null;
        owner.StepHook = null;
        await owner.EnsureLockAsync();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart!.Journal;

        (start.TransactionsRolledBack, start.TemporaryFilesRemoved, h.HasGroup(file)).ShouldBe((1, 1, false));
    }

    [TestMethod]
    public async Task SessionStart_HandsOnDamageOnceForEachFile_AndMakesARunDueSoonerForARollbackItCouldNotFinish()
    {
        var h = new RepoOwnerTestHarness();
        Guid file;
        JournalTransactionId transaction;

        await using (var earlier = h.NewOwner())
        {
            await earlier.OpenAsync(create: true);

            var t = earlier.Journal.Begin();
            (transaction, file) = (t.TransactionId, await AddAsync(earlier, t));

            // The rollback of the transaction has begun.
            using var journal = earlier.JournalSession!.EnterLock();
            journal.TryAppend(JournalReaderTestHarness.Bytes(JournalSegmentLine.RollingBack(transaction)), out _).ShouldBeTrue();
        }

        // Something that is no line is in the segment.
        File.AppendAllText(JournalSegment.GetFile(h.Layout.Journal.Directory, 1).PathExport, "not a line\n");

        await using var owner = h.NewOwner();

        // An add of the session before still holds the lock of the file.
        var held = await owner.FileLocks.LockAsync(file);

        await owner.OpenAsync(create: false);

        var notices = RepoOwnerTestHarness.DrainNotices(owner);
        var damage = notices.Where(n => n.Kind is RepoOwnerNoticeKind.DamagedJournalFile).ShouldHaveSingleItem();
        var start = notices.Select(n => n.SessionStart).Single(s => s is not null)!;

        // The report of the damage comes before the notice of the start, and the start says that it left work for a run.
        (damage.JournalFile, notices[0].Kind, notices.Count).ShouldBe((JournalFileName.Segment(1), RepoOwnerNoticeKind.DamagedJournalFile, 2));
        (start.Journal.IsDamaged, start.Journal.RollbacksUnfinished, start.LeftUnfinishedWork).ShouldBe((true, 1, true));
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork);

        // The rollback with a readable U is finished as the rollback it is, by a run, once the file's lock is free.
        (h.HasGroup(file), owner.Journal.FileCount).ShouldBe((true, 1));
        held.Dispose();

        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
            (await owner.Journal.FinishRollbacksAsync(run!.CancellationToken)).Finished.ShouldBe(1);

        (h.HasGroup(file), owner.Journal.FileCount, Read(h).StateOf(transaction)).ShouldBe((false, 0, JournalReadState.Ended));
    }

    [TestMethod]
    public async Task ConfirmedFlush_OfAnOperation_IsMadeAgainstTheOwnersHold_AndAFailedOneEndsTheTransactionWithItsSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        await owner.OpenAsync(create: true);

        var transaction = owner.Journal.Begin();
        var file = await AddAsync(owner, transaction);

        // The lock handle dies. The staging's confirmed flush finds out: the probe of its check fails.
        RepoOwnerTestHarness.FailNextProbe(owner);

        var result = await owner.Journal.StageAsync(transaction);

        (result.Outcome, owner.IsLockHeld, transaction.IsFinished).ShouldBe((JournalStageOutcome.SessionEnded, false, true));
        (await owner.Journal.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        (owner.IsLockHeld, owner.IsTakeInProgress).ShouldBe((false, false));

        // The application's next operation makes the take, which starts a new session. That session read the S, and holds the transaction as
        // lost.
        await owner.EnsureLockAsync();

        owner.Journal.TryGetFileStatus(file, out var status).ShouldBeTrue();
        (status.Phase, h.HasGroup(file), owner.SessionCount).ShouldBe((JournalFilePhase.Lost, true, 2));

        var fresh = owner.Journal.Begin();
        (await AddAsync(owner, fresh)).ShouldNotBe(file);
    }

    [TestMethod]
    [DataRow("add")]
    [DataRow("staging")]
    [DataRow("second attempt")]
    [DataRow("staged rollback")]
    [DataRow("commit with a deletion")]
    public async Task Operation_WhoseOwnershipCheckFindsTheLockHandleDead_AndTheOwnerThatTakesTheLockAfterIt_ComeToWhatThePlanSays(string operation)
    {
        var h = new RepoOwnerTestHarness();
        await using var x = h.NewOwner(accessWait: TimeSpan.FromMilliseconds(300));
        await using var y = h.NewOwner();

        // One take with the usual bound of the tests: the access wait is short for the late commit below, and an open is bounded by it.
        await x.TakeOnceAsync(create: true).WaitAsync(RepoOwnerTestHarness.Timeout);

        // The rows of the plan's table of what an instance that loses the lock can still do, in the order that the real lock allows: X finds out
        // at the check of its operation, gives the lock up, and Y takes it and reads what X left.
        var transaction = x.Journal.Begin();
        var file = await AddAsync(x, transaction);
        var expected = JournalReadState.Ended;
        bool keepsGroup = false;

        switch (operation)
        {
            case "add":
                // No group is created, and Y rolls the transaction back.
                RepoOwnerTestHarness.FailNextProbe(x);

                var (added, second) = await RepoOwnerTestHarness.TryAddAsync(x, transaction);
                (added, h.HasGroup(second)).ShouldBe((JournalAddResult.SessionEnded, false));
                break;

            case "staging":
                // No database commit runs. The S is on disk, so Y holds the transaction as lost: it cannot know that none ran.
                RepoOwnerTestHarness.FailNextProbe(x);

                (await x.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
                x.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);
                (expected, keepsGroup) = (JournalReadState.Lost, true);
                break;

            case "second attempt":
                // The check before the attempt fails and the attempt does not start. The first attempt may have committed: lost.
                (await x.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
                x.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
                x.Journal.ReportAttemptFailed(transaction, isDefinite: false);
                RepoOwnerTestHarness.FailNextProbe(x);

                x.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);
                (transaction.AttemptInFlight, transaction.OutcomeUnknown).ShouldBe((false, true));
                (expected, keepsGroup) = (JournalReadState.Lost, true);
                break;

            case "staged rollback":
                // X removes nothing, because its U is not confirmed. Y reads the U, which is on disk, and finishes the same rollback.
                (await x.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
                RepoOwnerTestHarness.FailNextProbe(x);

                (await x.Journal.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
                h.HasGroup(file).ShouldBeTrue();
                break;

            default:
                // The confirmed flush of the C fails, and the late commit that follows cannot take the lock while Y holds it: Y takes it in
                // the moment before X asks.
                x.Journal.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
                (await x.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
                x.Journal.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.Started);
                RepoOwnerTestHarness.FailNextProbe(x);

                x.Journal.StepHook = (step, _) =>
                {
                    if (step is JournalStep.LateCommitTaking)
                        y.OpenAsync(create: false).GetAwaiter().GetResult();
                };

                var commit = await x.Journal.CommitAsync(transaction);

                (commit.Outcome, commit.IsCommitted, x.SessionCount).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, 1));
                commit.Error.ShouldBeOfType<TimeoutException>();

                // Its C had reached the disk, though it was not confirmed, so Y reads the commit, which the database holds. Had it not, Y
                // would hold the transaction as lost. Either way the file is kept.
                (expected, keepsGroup) = (JournalReadState.Committed, true);
                break;
        }

        (x.IsLockHeld, x.JournalSession).ShouldBe((false, null));

        if (!y.IsLockHeld)
            await y.OpenAsync(create: false);

        (Read(h).StateOf(transaction.TransactionId), h.HasGroup(file)).ShouldBe((expected, keepsGroup));

        y.Journal.TryGetFileStatus(file, out var status).ShouldBe(expected is JournalReadState.Lost);
        status.Phase.ShouldBe(expected is JournalReadState.Lost ? JournalFilePhase.Lost : default);

        // X's transaction is finished, and a dispose of it by X does nothing, whatever it says of how the transaction ended, and changes nothing
        // that Y holds.
        transaction.IsFinished.ShouldBeTrue();
        (await x.Journal.RollbackAsync(transaction)).Outcome.ShouldBeOneOf(
            JournalRollbackOutcome.SessionEnded, JournalRollbackOutcome.AlreadyRolledBack, JournalRollbackOutcome.AlreadyCommitted);
        (Read(h).StateOf(transaction.TransactionId), h.HasGroup(file), y.JournalSession!.IsEnded).ShouldBe((expected, keepsGroup, false));
    }

    [TestMethod]
    public async Task Transaction_BegunInASessionWhoseStartThenFails_EndsWithThatSession_AndTheNextStartRollsItBack()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        JournalTransaction? straggler = null;
        Guid file = default;
        bool failed = false;

        // An operation that made sure of the lock earlier reaches the journal while a later take is in step 6 of its session start: the
        // journal has that session already. The start then fails.
        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionEntered && !failed)
            {
                failed = true;
                straggler = owner.Journal.Begin();
                file = AddAsync(owner, straggler).GetAwaiter().GetResult();

                throw new IOException("The volume went away.");
            }
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync(create: true));

        // The transaction was begun in a session that has ended, and its add was confirmed under the hold of the take that failed.
        straggler.ShouldNotBeNull();
        (owner.IsLockHeld, straggler.Session!.IsEnded, straggler.IsFinished, h.HasGroup(file)).ShouldBe((false, true, true, true));
        (await owner.Journal.StageAsync(straggler)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        (await owner.Journal.RollbackAsync(straggler)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // Its line is in the segment of that session, which the next start reads: not staged, so rolled back.
        await owner.EnsureLockAsync();

        (Read(h).StateOf(straggler.TransactionId), h.HasGroup(file), straggler.State).ShouldBe((JournalReadState.Ended, false, JournalTransactionState.Abandoned));
        (owner.Journal.TransactionCount, owner.Journal.FileCount).ShouldBe((0, 0));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SessionStart_ThatCannotListTheLostFilesOrTheWaitingFiles_FailsTheTake_WhichIsMadeAgain(bool lostFiles)
    {
        var h = new RepoOwnerTestHarness();
        Guid file;
        JournalTransactionId transaction;

        await using (var earlier = h.NewOwner())
        {
            await earlier.OpenAsync(create: true);

            var open = earlier.Journal.Begin();
            (transaction, file) = (open.TransactionId, await AddAsync(earlier, open));
        }

        await using var owner = h.NewOwner();
        var directory = lostFiles ? h.Layout.Journal.LostDirectory : h.Layout.Journal.WaitingDirectory;
        bool removed = false;

        // The directory is there when the take verifies the layout, and cannot be listed when the start comes to it: by then the start has put
        // its carry in place and acted on it.
        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionEntered && !removed)
            {
                removed = true;
                directory.Delete();
            }
        };

        await Should.ThrowAsync<DirectoryNotFoundException>(() => owner.TakeOnceAsync());

        (owner.IsLockHeld, owner.JournalSession, owner.Journal.Session!.IsEnded, h.HasGroup(file)).ShouldBe((false, null, true, false));
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // The take is made again once the directory can be listed, and repeats work that is harmless to repeat: the rollback is finished.
        directory.Create();
        await owner.EnsureLockAsync();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart!.Journal;

        (start.TransactionsRolledBack, start.RollbacksFinished, start.LostFiles).ShouldBe((0, 0, 0));
        Read(h).Transactions.ContainsKey(transaction).ShouldBeFalse();
        (owner.IsLockHeld, owner.Journal.FileCount).ShouldBe((true, 0));
    }

    // An add as a transaction over the owner makes it on the journal: under the file's lock, the journal first, and the group only once
    // the journal says that the line is confirmed.
    private static async Task<Guid> AddAsync(RepoOwner owner, JournalTransaction transaction)
    {
        var fileGuid = FileId.CreateSequential().Guid;

        using var fileLock = await owner.FileLocks.LockAsync(fileGuid);

        (await owner.Journal.AddAsync(transaction, fileGuid)).ShouldBe(JournalAddResult.Added);
        RepoOwnerTestHarness.CreateGroup(owner.Layout, fileGuid);

        return fileGuid;
    }

    private static JournalReaderTestHarness.Reading Read(RepoOwnerTestHarness h)
    {
        return JournalReaderTestHarness.Read(JournalListing.Read(h.Layout.Journal.Directory));
    }
}
