using System.Collections.Concurrent;
using System.Diagnostics;
using FulcrumFS.Journal;

namespace FulcrumFS;

// What a run under a backup policy does with the staged transactions before its cut (the plan's 7.1 and 7.2): the note, the wait for them to finish,
// and the marks that the cut sets. The tests make the three steps themselves, as a run does (see RepoHousekeepingReportTests for the run).
//
// THE RULE that everything here comes to: a transaction that a cut reported as staged is never rolled back directly afterwards, and one that no cut
// reported never has a B line. A transaction is made to finish at each point around the three steps, by each way in which one can finish.
//
// The journal's clock has manual timers, so a wait ends by its time only when a test moves the clock.
[PrefixTestClass]
public sealed class JournalEngineReportTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    // The ways in which a staged transaction finishes.
    public enum Ending
    {
        // Its database commit landed: C.
        Commit,

        // It is known not to have committed: U, its groups are removed, and E. Or B once a run has reported it.
        Rollback,

        // It is rolled back or disposed of while its database commit may have happened: L.
        BecomesLost,

        // The first step of a run ends it for its age: L.
        OverAge,
    }

    // The points around the three steps at which it does.
    public enum Point
    {
        BeforeTheNote,
        BetweenTheNoteAndTheWait,
        DuringTheWait,
        BetweenTheWaitAndTheCut,
        AfterTheCut,
    }

    public static IEnumerable<object[]> Races
    {
        get {
            foreach (var ending in Enum.GetValues<Ending>())
            {
                foreach (var point in Enum.GetValues<Point>())
                    yield return [ending, point];
            }
        }
    }

    // The races around the three steps

    [TestMethod]
    [DynamicData(nameof(Races))]
    public async Task Transaction_ThatFinishesAtAPointAroundTheCut_IsReportedByItsOutcomeOrMarked_AndNeverBoth(Ending ending, Point point)
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await StagedToEndAsync(h, ending);
        var file = h.Main.FilesOf(transaction).Single();
        var other = await h.Main.StagedAsync();
        JournalEngineTestHarness.MarkReported(h.Engine, other);

        if (point is Point.BeforeTheNote)
            await EndAsync(h, transaction, ending);

        if (point is Point.BetweenTheNoteAndTheWait)
            h.Main.At(JournalStep.StagedNoted, () => EndAsync(h, transaction, ending).WaitAsync(Timeout).GetAwaiter().GetResult());

        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Engine.WaitForStagedAsync(note).AsTask();

        // Only a transaction that was staged at the note and has not finished holds the wait up. The other one was marked by an earlier run.
        bool isWaiting = point is Point.DuringTheWait or Point.BetweenTheWaitAndTheCut or Point.AfterTheCut;
        wait.IsCompleted.ShouldBe(!isWaiting);

        if (point is Point.DuringTheWait)
            await EndAsync(h, transaction, ending);
        else if (isWaiting)
            h.Time.Advance(JournalEngine.StagedWait);

        // The end of the last transaction ends the wait: the clock has not moved.
        (await wait.WaitAsync(Timeout)).ShouldBe(point is not (Point.BetweenTheWaitAndTheCut or Point.AfterTheCut));

        if (point is Point.BetweenTheWaitAndTheCut)
            await EndAsync(h, transaction, ending);

        var (listing, unfinished) = Cut(h, note);
        var input = JournalReaderTestHarness.Read(listing);
        bool isReported = point is Point.AfterTheCut;

        // The one that finished before the cut has the line that says so in the input of the run, and is not marked. The one that did not is staged in
        // the input, and marked.
        note.Reported.ShouldBe(isReported ? [transaction.TransactionId, other.TransactionId] : [other.TransactionId], ignoreOrder: true);
        (transaction.IsReported, unfinished.Contains(transaction.TransactionId)).ShouldBe((isReported, isReported));
        input.StateOf(transaction.TransactionId).ShouldBe(isReported ? JournalReadState.Staged : EndState(ending, isReported: false));

        if (isReported)
            await EndAsync(h, transaction, ending, isReported: true);

        // A rollback after the report is a B and removes nothing; one before it removes the group.
        h.StateOf(transaction).ShouldBe(EndState(ending, isReported));
        h.HasGroup(file).ShouldBe(ending is not Ending.Rollback || isReported);
        transaction.AwaitedBy.ShouldBeNull();
    }

    [TestMethod]
    public async Task Add_IsInTheInputOrInTheWatchThatTheCutStarts_AndNeverInBoth()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = h.Engine.Begin();
        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        (await h.Engine.WaitForStagedAsync(note)).ShouldBeTrue();
        var (before, after, afterTheStop) = (JournalEngineTestHarness.NewFile(), JournalEngineTestHarness.NewFile(), JournalEngineTestHarness.NewFile());

        note.AddsSinceCut.ShouldBeNull();
        (await h.Engine.AddAsync(transaction, before)).ShouldBe(JournalAddResult.Added);

        var input = JournalReaderTestHarness.Read(Cut(h, note).Listing);
        var watch = note.AddsSinceCut.ShouldNotBeNull();
        (await h.Engine.AddAsync(transaction, after)).ShouldBe(JournalAddResult.Added);

        input.Lines.Where(l => l.Kind is JournalSegmentLineKind.Add).Select(l => l.FileGuid).ShouldBe([before]);
        (watch.Contains(before), watch.Contains(after)).ShouldBe((false, true));

        // The run stops it once it is done.
        h.Engine.StopWatchingAdds(watch);
        (await h.Engine.AddAsync(transaction, afterTheStop)).ShouldBe(JournalAddResult.Added);
        watch.Contains(afterTheStop).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Rollback_ThatWaitsForTheLockDuringTheCut_FindsTheMark()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();
        var note = await NotedAndWaitedAsync(h);
        Task<JournalRollbackResult>? rollback = null;
        var isStarting = new ManualResetEventSlim();
        bool isInTheHold = false;

        // The rollback begins once the segment has been switched and before anything is marked. It gets no further than the lock until the hold of the
        // cut has ended, and finds the mark then.
        h.Main.At(JournalStep.SegmentSwitched, () =>
        {
            isInTheHold = h.Engine.Lock.IsHeldByCurrentThread;
            transaction.IsReported.ShouldBeFalse();

            rollback = Task.Run(async () =>
            {
                isStarting.Set();
                return await h.Engine.RollbackAsync(transaction);
            });

            isStarting.Wait(Timeout).ShouldBeTrue();
        });

        Cut(h, note);

        isInTheHold.ShouldBeTrue();
        note.Reported.ShouldBe([transaction.TransactionId]);
        (await rollback!.WaitAsync(Timeout)).Outcome.ShouldBe(JournalRollbackOutcome.SentThroughRun);
        h.Kinds(transaction).ShouldBe("ASB");
    }

    [TestMethod]
    public async Task Commit_ThatWaitsForTheLockDuringTheCut_IsReportedAsStaged_AndLeavesItsLineForTheNextRun()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.AttemptingAsync();
        var note = await NotedAndWaitedAsync(h);
        Task<JournalCommitResult>? commit = null;
        var isStarting = new ManualResetEventSlim();
        bool isInTheHold = false;

        // As for the rollback above: the commit gets no further than the lock until the hold of the cut has ended.
        h.Main.At(JournalStep.SegmentSwitched, () =>
        {
            isInTheHold = h.Engine.Lock.IsHeldByCurrentThread;
            transaction.IsReported.ShouldBeFalse();

            commit = Task.Run(async () =>
            {
                isStarting.Set();
                return await h.Engine.CommitAsync(transaction);
            });

            isStarting.Wait(Timeout).ShouldBeTrue();
        });

        var (listing, unfinished) = Cut(h, note);
        (await commit!.WaitAsync(Timeout)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // Its C is after the cut, so this run does not see it and has to report the transaction as staged. The next run finds the C and reports the
        // adds.
        isInTheHold.ShouldBeTrue();
        (transaction.IsReported, unfinished.Contains(transaction.TransactionId)).ShouldBe((true, true));
        note.Reported.ShouldBe([transaction.TransactionId]);
        JournalReaderTestHarness.Read(listing).StateOf(transaction.TransactionId).ShouldBe(JournalReadState.Staged);
        (h.Kinds(transaction), h.StateOf(transaction)).ShouldBe(("ASC", JournalReadState.Committed));
    }

    [TestMethod]
    public async Task Rollback_ThatHasBegunToRemoveItsGroups_IsNotMarkedByACutThatNotedItBefore()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();
        var note = await NotedAndWaitedAsync(h);
        HashSet<JournalTransactionId>? unfinished = null;

        // The cut comes between the U of the rollback and its removals. The transaction is unfinished at the cut and not reported, so the run leaves its
        // files out.
        h.Main.At(JournalStep.RollbackAppended, () => unfinished = Cut(h, note).Unfinished);

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        unfinished.ShouldBe([transaction.TransactionId]);
        note.Reported.ShouldBeEmpty();
        transaction.IsReported.ShouldBeFalse();
        h.Kinds(transaction).ShouldBe("ASUE");
    }

    // What the note holds

    [TestMethod]
    public async Task Transaction_StagedAfterTheNote_IsNeitherWaitedForNorMarked_AndItsRollbackRemovesItsGroups()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.OpenAsync();
        var file = h.Main.FilesOf(transaction).Single();

        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        var wait = h.Engine.WaitForStagedAsync(note);
        wait.IsCompletedSuccessfully.ShouldBeTrue();
        (await wait).ShouldBeTrue();

        // It is unfinished at the cut and not reported.
        Cut(h, note).Unfinished.ShouldBe([transaction.TransactionId]);
        (note.Reported.Count, transaction.IsReported).ShouldBe((0, false));

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (h.Kinds(transaction), h.HasGroup(file)).ShouldBe(("ASUE", false));
    }

    [TestMethod]
    public async Task Transaction_WhoseStagingWaitsForItsFlush_IsNotedAndWaitedFor()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.OpenAsync();
        JournalStagedNote? note = null;

        // The S is appended, and the staging has not asked for its flush: the application's database commit has not begun.
        h.Main.At(JournalStep.StagingAppended, () => note = h.Engine.TryNoteStaged());

        (await h.Engine.StageAndBeginAttemptAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        var wait = h.Engine.WaitForStagedAsync(note.ShouldNotBeNull()).AsTask();
        wait.IsCompleted.ShouldBeFalse();

        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await wait.WaitAsync(Timeout)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Transaction_ThatIsStagedAndWroteNoLine_IsNotNoted()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var empty = h.Engine.Begin();

        (await h.Engine.StageAsync(empty)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        var note = await NotedAndWaitedAsync(h, advances: false);
        Cut(h, note);

        (note.Reported.Count, empty.IsReported).ShouldBe((0, false));
        (await h.Engine.RollbackAsync(empty)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        h.Kinds(empty).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Timestamps_AreThoseOfTheNoteAndOfTheCut_ByTheMonotonicClock()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        await h.Main.StagedAsync();

        long notedAt = h.Time.GetTimestamp();
        var note = await NotedAndWaitedAsync(h);

        // A system clock that jumps is not in them.
        h.Time.UtcNow += TimeSpan.FromDays(1);
        h.Time.Advance(Second);
        Should.Throw<InvalidOperationException>(() => note.CutTimestamp);

        Cut(h, note);

        note.NotedTimestamp.ShouldBe(notedAt);
        note.CutTimestamp.ShouldBe(notedAt + (JournalEngine.StagedWait + Second).Ticks);
    }

    // The wait

    [TestMethod]
    public async Task Wait_EndsFiveSecondsAfterTheNote_AndNotATickBefore()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.AttemptingAsync();

        JournalEngine.StagedWait.ShouldBe(TimeSpan.FromSeconds(5));

        // The time is counted from the note, whenever the wait begins.
        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        h.Time.Advance(2 * Second);

        var wait = h.Engine.WaitForStagedAsync(note).AsTask();
        h.Time.ManualTimersSet.ShouldBe(1);

        h.Time.Advance((3 * Second) - Tick);
        (wait.IsCompleted, h.Time.ManualTimersSet).ShouldBe((false, 1));

        h.Time.Advance(Tick);
        (await wait.WaitAsync(Timeout)).ShouldBeFalse();
        (transaction.State, h.Time.ManualTimersSet).ShouldBe((JournalTransactionState.Staged, 0));

        // With the time gone already, it does not begin.
        var late = h.Engine.TryNoteStaged().ShouldNotBeNull();
        h.Time.Advance(JournalEngine.StagedWait);

        var none = h.Engine.WaitForStagedAsync(late);
        none.IsCompletedSuccessfully.ShouldBeTrue();
        (await none).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Wait_EndsWithTheLastOfTheTransactions()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var first = await h.Main.AttemptingAsync();
        var second = await h.Main.StagedAsync();
        var third = await h.Main.AttemptingAsync();

        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Engine.WaitForStagedAsync(note).AsTask();

        (await h.Engine.CommitAsync(first)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Engine.RollbackAsync(second)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        // The source of the wait is completed in the hold that ends the last one, so this is no matter of time.
        (note.AllFinished.IsCompleted, wait.IsCompleted).ShouldBe((false, false));

        (await h.Engine.RollbackAsync(third)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        (await wait.WaitAsync(Timeout)).ShouldBeTrue();

        // The timer goes too, just after the wait has returned.
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Time.ManualTimersSet is 0);
    }

    [TestMethod]
    public async Task Transaction_ThatAnEarlierRunMarked_IsReportedAgain_AndNotWaitedFor()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var hanging = await h.Main.AttemptingAsync();

        Cut(h, await NotedAndWaitedAsync(h));
        hanging.IsReported.ShouldBeTrue();

        // Nothing else is staged: the second run does not wait.
        var second = await NotedAndWaitedAsync(h, advances: false);
        Cut(h, second);
        second.Reported.ShouldBe([hanging.TransactionId]);

        // Another one is, and the third run waits for that one alone.
        var healthy = await h.Main.AttemptingAsync();
        var third = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Engine.WaitForStagedAsync(third).AsTask();

        wait.IsCompleted.ShouldBeFalse();
        (await h.Engine.CommitAsync(healthy)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await wait.WaitAsync(Timeout)).ShouldBeTrue();

        Cut(h, third);
        third.Reported.ShouldBe([hanging.TransactionId]);

        // It becomes lost, and is decided by its L from then on.
        (await h.Engine.RollbackAsync(hanging)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        var fourth = await NotedAndWaitedAsync(h, advances: false);
        Cut(h, fourth);
        fourth.Reported.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Wait_ThatIsCancelled_Throws_MarksNothing_AndTheNextRunWaitsForTheTransactionAnew()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();
        using var cancellation = new CancellationTokenSource();

        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Engine.WaitForStagedAsync(note, cancellation.Token).AsTask();

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await wait.WaitAsync(Timeout));
        h.Time.ManualTimersSet.ShouldBe(0);

        // A cut does not take a note that was not waited for.
        Should.Throw<InvalidOperationException>(() => Cut(h, note));
        (transaction.IsReported, h.Main.ActiveSegmentNumber).ShouldBe((false, 1));

        // Cancelled before it began.
        var cancelled = h.Engine.TryNoteStaged().ShouldNotBeNull();
        await Should.ThrowAsync<OperationCanceledException>(async () => await h.Engine.WaitForStagedAsync(cancelled, cancellation.Token));

        // The next run's note takes the place of the ones that were given up.
        var next = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var nextWait = h.Engine.WaitForStagedAsync(next).AsTask();
        nextWait.IsCompleted.ShouldBeFalse();

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (await nextWait.WaitAsync(Timeout)).ShouldBeTrue();
        note.AllFinished.IsCompleted.ShouldBeFalse();
    }

    // The end of the session, a session start and a dispose

    [TestMethod]
    public async Task SessionStart_DuringTheWait_EndsIt_AndACutDoesNotTakeTheNoteOfTheSessionBefore()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.AttemptingAsync();
        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Engine.WaitForStagedAsync(note).AsTask();

        // The owner cancels the run and waits for it before it starts a session. The journal alone does not hang if it did not.
        await h.Main.TakeAsync();
        (await wait.WaitAsync(Timeout)).ShouldBeTrue();

        using var next = NextSegment(h);
        var unfinished = new HashSet<JournalTransactionId>();

        h.Engine.TryCut(next, unfinished, note).ShouldBeFalse();
        (note.IsCut, unfinished.Count, transaction.IsReported, transaction.State).ShouldBe((false, 0, false, JournalTransactionState.Lost));

        // The one that the start found staged is lost, and the first note of the new session holds nothing.
        var fresh = await NotedAndWaitedAsync(h, advances: false);
        Cut(h, fresh);
        fresh.Reported.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Session_ThatEndsAroundTheNote_GivesNoNote_AndNoCut()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();
        var open = await h.Main.OpenAsync();
        var note = await NotedAndWaitedAsync(h);

        // The append of another transaction's line fails, which ends the session.
        h.Main.FailAppendsFrom(0);
        (await h.Engine.StageAsync(open)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);

        using var next = NextSegment(h);
        h.Engine.TryCut(next, [], note).ShouldBeFalse();
        (note.IsCut, transaction.IsReported).ShouldBe((false, false));
        h.Engine.TryNoteStaged().ShouldBeNull();

        // Nor does a journal that has no session.
        new JournalEngineTestHarness().Engine.TryNoteStaged().ShouldBeNull();
    }

    [TestMethod]
    public async Task Rollback_OfAMarkedTransaction_WhoseLineCannotBeAppended_RemovesNothing_AndTheTransactionIsLost()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();
        var file = h.Main.FilesOf(transaction).Single();

        Cut(h, await NotedAndWaitedAsync(h));
        transaction.IsReported.ShouldBeTrue();

        // The B.
        h.Main.FailAppendsFrom(0);
        var result = await h.Engine.RollbackAsync(transaction);

        (result.Outcome, result.Error).ShouldBe((JournalRollbackOutcome.SessionEnded, h.Main.Session!.EndError));
        (h.Main.Session.IsEnded, h.Main.Session.EndReason).ShouldBe((true, JournalSessionEndReason.AppendFailed));
        (h.HasGroup(file), h.Host.Removals.Count, h.Kinds(transaction)).ShouldBe((true, 0, "AS"));

        await h.Main.TakeAsync();

        // The journal holds it staged, so it is lost, and its files are kept. The rollback was accepted all the same: no commit is honoured after it.
        (transaction.State, h.StateOf(transaction)).ShouldBe((JournalTransactionState.Lost, JournalReadState.Lost));
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
        (h.HasGroup(file), h.Host.Removals.Count, h.StateOf(transaction)).ShouldBe((true, 0, JournalReadState.Lost));
    }

    [TestMethod]
    public async Task Cut_ThatIsNotMade_MarksNothing_AndOneThatIsMadeTakesTheNoteOnce()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();
        var note = await NotedAndWaitedAsync(h);

        using (var next = NextSegment(h))
            h.Engine.TryCut(next, [], note, new CancellationToken(canceled: true)).ShouldBeFalse();

        (note.IsCut, note.Reported.Count, transaction.IsReported).ShouldBe((false, 0, false));

        Cut(h, note);
        (note.IsCut, transaction.IsReported).ShouldBe((true, true));
        Should.Throw<InvalidOperationException>(() => Cut(h, note));
    }

    [TestMethod]
    public async Task Cut_WithoutANote_MarksNothing_AndSetsNoTimer()
    {
        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var transaction = await h.Main.StagedAsync();

        Cut(h, note: null).Unfinished.ShouldBe([transaction.TransactionId]);

        (transaction.IsReported, transaction.AwaitedBy, h.Time.ManualTimersSet).ShouldBe((false, null, 0));
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        h.Kinds(transaction).ShouldBe("ASUE");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Owner_ThatIsDisposedOrLosesTheLockDuringTheWait_CancelsIt_AndWaitsForTheRunToReturn(bool isDisposed)
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var tx = await h.StagedAsync();

        h.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        var note = h.Journal.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Journal.WaitForStagedAsync(note, run!.CancellationToken).AsTask();
        wait.IsCompleted.ShouldBeFalse();

        Task after;

        if (isDisposed)
        {
            after = h.Owner.DisposeAsync().AsTask();
        }
        else
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            after = h.Owner.EnsureLockAsync().AsTask();
        }

        await Should.ThrowAsync<OperationCanceledException>(async () => await wait.WaitAsync(Timeout));

        // The session start and the dispose have not gone past the run, so nothing has ended the transaction.
        (after.IsCompleted, tx.Transaction.State, tx.Transaction.IsReported).ShouldBe((false, JournalTransactionState.Staged, false));

        run.Dispose();
        await after.WaitAsync(Timeout);

        if (!isDisposed)
            tx.Transaction.State.ShouldBe(JournalTransactionState.Lost);
    }

    // Everything at once

    [TestMethod]
    public async Task Stress_TransactionsThatFinishWhileRunsCut_AreEachReportedAsTheyEnd()
    {
        const int Workers = 6;
        const int Cuts = 60;

        var h = await JournalEngineTestHarness.StartedAsync(hasManualTimers: true);
        var staged = new ConcurrentBag<JournalTransactionId>();
        var ended = new ConcurrentBag<(JournalTransaction Transaction, JournalRollbackOutcome? Rollback)>();
        var reported = new HashSet<JournalTransactionId>();
        using var stop = new CancellationTokenSource();

        // Half of the transactions stay staged until the hold of a cut has switched the segment, so that they are finished in a race with that hold.
        // Before a wait that is not cut short they are let go as well.
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void LetGo() => Interlocked.Exchange(ref letGo, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();

        h.Engine.StepHook = (step, _) =>
        {
            if (step is JournalStep.SegmentSwitched)
                LetGo();
        };

        var workers = Enumerable.Range(0, Workers).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);

            while (!stop.IsCancellationRequested)
            {
                // Read before the staging, so that whatever is let go after a note includes every transaction in the note.
                var isLetGo = Volatile.Read(ref letGo).Task;
                bool isAttempting = random.Next(2) is 0;
                var transaction = isAttempting ? await h.Main.AttemptingAsync() : await h.Main.StagedAsync();
                staged.Add(transaction.TransactionId);

                if (random.Next(2) is 0)
                    await isLetGo.WaitAsync(stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                for (int i = random.Next(4); i > 0; i--)
                    await Task.Yield();

                if (isAttempting && random.Next(2) is 0)
                {
                    (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
                    ended.Add((transaction, null));
                }
                else
                {
                    ended.Add((transaction, (await h.Engine.RollbackAsync(transaction)).Outcome));
                }
            }
        })).ToArray();

        try
        {
            // The workers can be slow to start on a busy machine, so the cuts go on until some transaction has ended and some has been reported.
            long started = Stopwatch.GetTimestamp();

            for (int cut = 0; cut < Cuts || ended.IsEmpty || reported.Count is 0; cut++)
            {
                Stopwatch.GetElapsedTime(started).ShouldBeLessThan(Timeout);
                var stagedBefore = staged.ToArray();
                var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
                var wait = h.Engine.WaitForStagedAsync(note).AsTask();

                // Every other wait is cut short by its time, so that there is something to mark.
                if (cut % 2 is 0)
                    h.Time.Advance(JournalEngine.StagedWait);
                else
                    LetGo();

                await wait.WaitAsync(Timeout);
                var (listing, unfinished) = Cut(h, note);
                var input = JournalReaderTestHarness.Read(listing);

                // What the run reports as staged is staged in what it reads, and is unfinished.
                note.Reported.ShouldAllBe(id => input.StateOf(id) == JournalReadState.Staged && unfinished.Contains(id));

                // And the converse: one that was staged before the note is finished in what the run reads, or the run reports it as staged. None is
                // missed. No carry is written here, so the input of each cut holds every transaction since the first.
                stagedBefore.Where(id => input.StateOf(id) == JournalReadState.Staged && !note.Reported.Contains(id)).ShouldBeEmpty();
                reported.UnionWith(note.Reported);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(workers).WaitAsync(Timeout);
        }

        var lines = h.Read().Lines.ToLookup(line => line.Transaction);
        ended.ShouldNotBeEmpty();
        reported.ShouldNotBeEmpty();

        foreach (var (transaction, rollback) in ended)
        {
            string kinds = string.Concat(lines[transaction.TransactionId].Select(line => (char)line.Kind));
            bool isReported = reported.Contains(transaction.TransactionId);

            transaction.IsReported.ShouldBe(isReported);

            kinds.ShouldBe(rollback switch
            {
                null => "ASC",
                JournalRollbackOutcome.BecameLost => "ASL",
                JournalRollbackOutcome.SentThroughRun when isReported => "ASB",
                JournalRollbackOutcome.RolledBack when !isReported => "ASUE",
                _ => $"nothing: {rollback} of a transaction that was{(isReported ? null : " not")} reported",
            });
        }
    }

    // A staged transaction that is ready to finish in the specified way.
    private static async Task<JournalTransaction> StagedToEndAsync(JournalEngineTestHarness h, Ending ending)
    {
        var transaction = ending is Ending.Rollback ? await h.Main.StagedAsync() : await h.Main.AttemptingAsync();

        // Before any wait begins, so that only the end of the transaction ends it.
        if (ending is Ending.OverAge)
            h.Time.Advance(h.Options.LongestDatabaseCommit + Tick);

        return transaction;
    }

    private static async Task EndAsync(JournalEngineTestHarness h, JournalTransaction transaction, Ending ending, bool isReported = false)
    {
        switch (ending)
        {
            case Ending.Commit:
                (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
                break;

            case Ending.Rollback:
                (await h.Engine.RollbackAsync(transaction)).Outcome
                    .ShouldBe(isReported ? JournalRollbackOutcome.SentThroughRun : JournalRollbackOutcome.RolledBack);
                break;

            case Ending.BecomesLost:
                (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
                break;

            default:
                h.Engine.EndOverAgeStaged().ShouldBe(1);
                break;
        }
    }

    private static JournalReadState EndState(Ending ending, bool isReported) => ending switch
    {
        Ending.Commit => JournalReadState.Committed,
        Ending.Rollback => isReported ? JournalReadState.RolledBackAfterReport : JournalReadState.Ended,
        _ => JournalReadState.Lost,
    };

    // The first two steps of a run. The clock is moved past the wait, unless the test says that there is nothing to wait for.
    private static async Task<JournalStagedNote> NotedAndWaitedAsync(JournalEngineTestHarness h, bool advances = true)
    {
        var note = h.Engine.TryNoteStaged().ShouldNotBeNull();
        var wait = h.Engine.WaitForStagedAsync(note).AsTask();

        wait.IsCompleted.ShouldBe(!advances);

        if (advances)
            h.Time.Advance(JournalEngine.StagedWait);

        await wait.WaitAsync(Timeout);
        return note;
    }

    private static JournalSegment NextSegment(JournalEngineTestHarness h)
    {
        return JournalSegment.Create(h.Directory, JournalListing.Read(h.Directory).NextSegmentNumber);
    }

    // The cut of a run: its listing, which does not hold the segment that it creates, and the transactions that were unfinished.
    private static (JournalListing Listing, HashSet<JournalTransactionId> Unfinished) Cut(JournalEngineTestHarness h, JournalStagedNote? note)
    {
        var listing = JournalListing.Read(h.Directory);
        var next = JournalSegment.Create(h.Directory, listing.NextSegmentNumber);
        var unfinished = new HashSet<JournalTransactionId>();
        bool isCut = false;

        try
        {
            isCut = h.Engine.TryCut(next, unfinished, note);
        }
        finally
        {
            if (!isCut)
            {
                next.Dispose();
                next.File.Delete();
            }
        }

        isCut.ShouldBeTrue();
        return (listing, unfinished);
    }
}
