using FulcrumFS.Journal;
using static FulcrumFS.JournalEngineTestHarness;

namespace FulcrumFS;

// An instance that has lost the repository lock without knowing it, with the new owner's session start falling inside its window: the rows of
// the table "what remains" of the plan's 5.5. X is the instance that lost the lock and Y the one that took it. Y takes the lock by writing its
// session ID, from which every ownership check of X fails, and then makes its session start; X goes on through the handle it has on its segment,
// which the new owner may have deleted under it.
//
// Every test here needs the two instances to overlap, which the real lock, being exclusive, cannot produce: so they are on the modelled lock
// of the journal's harness, which says what it cannot show. The same rows with the two owners in sequence, where X finds out at its own check
// and Y takes the lock after it, are on the real owner (RepoOwnerJournalEngineTests).
//
// The rename of the journal that kept one record per transaction stopped a stale instance wherever it acted. Here it is stopped only where a
// check is written down, so these tests put Y's start at each point of each operation of X that acts by path.
[PrefixTestClass]
public sealed class JournalEngineStaleInstanceTests
{
    [TestMethod]
    [DataRow("before the append")]
    [DataRow("before the flush")]
    [DataRow("between the flush and the check")]
    public async Task Add_WhoseConfirmedFlushFallsAfterTheOtherInstancesId_CreatesNoGroup(string when)
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = x.Engine.Begin();
        var first = await x.AddAsync(transaction);

        At(x, when, () => y.TakeAsync().GetAwaiter().GetResult());

        var (result, file) = await x.TryAddAsync(transaction);

        // X's check read Y's ID: the add fails, and nothing is created.
        (result, h.HasGroup(file), x.Session!.EndReason).ShouldBe((JournalAddResult.SessionEnded, false, JournalSessionEndReason.LockGivenUp));

        // Y read the first A line, which was confirmed, and rolls the transaction back, whatever it read of the second.
        (h.HasGroup(first), y.Engine.FileCount, y.Engine.TransactionCount, h.StateOf(transaction)).ShouldBe((false, 0, 0, JournalReadState.Ended));
        y.Session!.IsEnded.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Add_ThatCreatesItsGroupJustAfterItsFlushWasConfirmed_WithTheOtherInstancesStartInBetween_LeavesAGroupThatNothingReferences()
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = x.Engine.Begin();

        // Y's start falls between the confirmation of X's A line and the creation of the group.
        var (result, file) = await x.TryAddAsync(transaction, _ => y.TakeAsync().GetAwaiter().GetResult());

        // The add was confirmed, so X created the group. Y saw the A line and rolled the transaction back before the group was there.
        (result, h.HasGroup(file)).ShouldBe((JournalAddResult.Added, true));
        (y.Engine.FileCount, y.Engine.TransactionCount, h.StateOf(transaction)).ShouldBe((0, 0, JournalReadState.Ended));

        // The group is listed by no unfinished transaction, and it is never referenced: X's staging fails, so no database commit runs.
        (await x.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        (await x.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // What is left costs its space, until a verification finds it.
        (h.HasGroup(file), y.Host.Removals.Count).ShouldBe((true, 1));
    }

    [TestMethod]
    [DataRow("before the append", false)]
    [DataRow("before the flush", true)]
    [DataRow("between the flush and the check", true)]
    public async Task Staging_WhoseConfirmedFlushFallsAfterTheOtherInstancesId_Fails_AndNoDatabaseCommitRuns(string when, bool otherReadsTheStaging)
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = await x.OpenAsync(adds: 1, deletions: 1);
        var file = x.FilesOf(transaction).Single();

        At(x, when, () => y.TakeAsync().GetAwaiter().GetResult());

        var result = await x.Engine.StageAsync(transaction);

        // In every order of X's append, its flush and its read of the session ID against Y's write of its ID and Y's listing: X's check comes
        // after Y's write, so the staging fails and the database commit does not run.
        result.Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        x.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);

        // Y decided from what it read. If it read the S, it holds the transaction as lost, also though no database commit ran: it cannot know
        // that. If it listed before the S was appended, it rolled the transaction back, which is as safe: none ran.
        if (otherReadsTheStaging)
        {
            (h.StateOf(transaction), h.HasGroup(file)).ShouldBe((JournalReadState.Lost, true));
            y.Files()[file].Phase.ShouldBe(JournalFilePhase.Lost);
        }
        else
        {
            (h.StateOf(transaction), h.HasGroup(file), y.Engine.FileCount).ShouldBe((JournalReadState.Ended, false, 0));
        }

        // X rolls nothing back and stages nothing again.
        (await x.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        x.Host.Removals.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task DatabaseCommit_InFlightForAStagingThatWasConfirmed_IsHeldAsLostByTheOtherInstance_AndNoFileIsLost(int deletions)
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = await x.OpenAsync(adds: 1, deletions: deletions);
        var file = x.FilesOf(transaction).Single();

        // X's staging is confirmed: its check found its own ID. Y takes the lock in the instant after that check.
        x.At(JournalSessionStep.OwnershipChecked, () => y.TakeAsync().GetAwaiter().GetResult());

        // The first attempt is begun by the staging and covered by its flush, so X's database commit runs, and lands.
        (await x.Engine.StageAndBeginAttemptAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        transaction.AttemptInFlight.ShouldBeTrue();

        // Whatever X acted on, Y read: the S was on disk before X's check, and Y began to read after it.
        (h.StateOf(transaction), y.Files()[file].Phase).ShouldBe((JournalReadState.Lost, JournalFilePhase.Lost));

        // A second attempt at that database commit does not start: the check before it fails.
        x.Engine.ReportAttemptFailed(transaction, isDefinite: false);
        x.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);
        x.Session!.EndReason.ShouldBe(JournalSessionEndReason.LockGivenUp);

        // The commit of the first attempt returns. Its line cannot be written in its own session, and the late commit cannot take the lock
        // while Y holds it.
        x.Host.Taking = () => new(new RepoLockResult(RepoLockStatus.TimedOut));

        var commit = await x.Engine.CommitAsync(transaction);

        (commit.Outcome, commit.IsCommitted).ShouldBe((JournalCommitOutcome.LateCommitFailed, true));

        // The transaction stays lost with Y, and is resolved against the database, which holds the commit. No file is lost.
        (h.StateOf(transaction), h.HasGroup(file), y.Files()[file].Phase).ShouldBe((JournalReadState.Lost, true, JournalFilePhase.Lost));
        y.Host.Removals.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Attempt_ThatComesAfterTheCallThatStagedHasReturned_WithTheOtherInstancesTakeInBetween_DoesNotStart()
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = await x.OpenAsync(adds: 1);
        var file = x.FilesOf(transaction).Single();

        // X's staging is confirmed, and the call that made it returns without a database commit: it was cancelled first.
        (await x.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        // Y takes the lock, reads the S and holds the transaction as lost. X has not noticed: no check of its own has been made since.
        await y.TakeAsync();
        (h.StateOf(transaction), y.Files()[file].Phase, x.Session!.IsEnded).ShouldBe((JournalReadState.Lost, JournalFilePhase.Lost, false));

        // The application commits again. The confirmed flush of the staging does not stand for the check of this attempt: a check is made
        // now, finds Y's ID, and the database commit does not run for a transaction that Y may already be resolving.
        x.Engine.TryBeginAttempt(transaction).ShouldBe(JournalAttemptResult.SessionEnded);

        (transaction.AttemptInFlight, x.Session.EndReason).ShouldBe((false, JournalSessionEndReason.LockGivenUp));
        (h.StateOf(transaction), h.HasGroup(file)).ShouldBe((JournalReadState.Lost, true));
    }

    [TestMethod]
    public async Task Commit_ThatOnlyAdds_ByAnInstanceThatLostTheLock_IsNeverReadByTheOtherInstance_WhichHoldsTheTransactionAsLost()
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = await x.AttemptingAsync(adds: 1);
        var file = x.FilesOf(transaction).Single();

        // Y takes the lock while X's database commit is in flight, and X does not know.
        await y.TakeAsync();

        // A commit that only adds makes no flush and no ownership check: X appends its C through the handle it holds, to a segment that Y has
        // read and deleted, and reports the commit as done.
        (await x.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        x.Session!.IsEnded.ShouldBeFalse();

        // Y never reads that line. It holds the transaction as lost, which costs a question to the resolver and no file.
        (h.StateOf(transaction), h.HasGroup(file), y.Files()[file].Phase).ShouldBe((JournalReadState.Lost, true, JournalFilePhase.Lost));
        y.Engine.TryGetLostTimestamp(transaction.TransactionId, out _).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow("before the append", "lost")]
    [DataRow("before the flush", "rolled back")]
    [DataRow("between the flush and the check", "rolled back")]
    [DataRow("after the check", "rolled back")]
    public async Task Rollback_OfAStagedTransaction_RemovesAGroupOnlyIfItsUWasConfirmed_AndThenTheOtherInstanceSawTheU(string when, string other)
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = await x.StagedAsync(adds: 2);
        var files = x.FilesOf(transaction);

        At(x, when, () => y.TakeAsync().GetAwaiter().GetResult());

        // No attempt was made, so X knows that the transaction did not commit, and rolls it back.
        var result = await x.Engine.RollbackAsync(transaction);

        if (when is "after the check")
        {
            // The U was confirmed, so X goes on to remove the groups, and does not know that it lost the lock. Y saw the U, which was on disk
            // before X's check, and finishes the same rollback.
            result.Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
            x.Host.Removals.Count.ShouldBe(2);
        }
        else
        {
            // The U was not confirmed: X removes nothing.
            result.Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
            x.Host.Removals.ShouldBeEmpty();
        }

        if (other is "lost")
        {
            // Y listed before the U was appended: it found the transaction staged and holds it as lost. Had X removed a group on the strength
            // of a U that Y never read, Y would hold a lost transaction whose files are gone.
            h.StateOf(transaction).ShouldBe(JournalReadState.Lost);
            files.ShouldAllBe(f => h.HasGroup(f) && y.Files()[f].Phase == JournalFilePhase.Lost);
        }
        else
        {
            h.StateOf(transaction).ShouldBe(JournalReadState.Ended);
            files.ShouldAllBe(f => !h.HasGroup(f));
            (y.Engine.FileCount, y.Engine.TransactionCount).ShouldBe((0, 0));
        }

        // No commit is honoured for the transaction by X, whatever its rollback came to.
        (await x.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
    }

    [TestMethod]
    public async Task Rollback_OfATransactionThatWasNeverStaged_ByAnInstanceThatLostTheLock_RemovesGroupsThatTheOtherInstanceRemovesAsWell()
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());
        var transaction = await x.OpenAsync(adds: 2);
        var files = x.FilesOf(transaction);
        int removed = 0;

        // Y takes the lock, reads the two A lines and no S, and rolls the transaction back, at the moment X removes its first group.
        x.Host.Removing = _ =>
        {
            if (++removed is 1)
                y.TakeAsync().GetAwaiter().GetResult();
        };

        // X makes no ownership check for this rollback: nothing references its files, and both instances do the same.
        (await x.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        files.ShouldAllBe(f => !h.HasGroup(f));
        (y.Engine.FileCount, h.StateOf(transaction), x.Session!.IsEnded).ShouldBe((0, JournalReadState.Ended, false));
    }

    [TestMethod]
    public async Task Cut_ByAnInstanceThatLostTheLock_CollidesWithTheOtherInstancesSegment()
    {
        var h = await StartedAsync();
        var (x, y) = (h.Main, h.NewInstance());

        await x.OpenAsync(adds: 1);
        await y.TakeAsync();

        // Y's start wrote its carry under X's segment number and created the next segment, which is the number X's cut would take.
        long next = x.ActiveSegmentNumber + 1;

        y.ActiveSegmentNumber.ShouldBe(next);
        Should.Throw<IOException>(() => JournalSegment.Create(h.Directory, next));

        // And once X's session has ended, at the check that precedes a run's step, no cut is made.
        x.Session!.ConfirmOwnership().ShouldBeFalse();

        var segment = JournalSegment.Create(h.Directory, next + 1);
        var unfinished = new HashSet<JournalTransactionId>();

        (x.Engine.TryCut(segment, unfinished), unfinished.Count).ShouldBe((false, 0));
        segment.Dispose();
    }

    [TestMethod]
    public async Task SessionStart_ByAnInstanceThatLostTheLockAfterItWroteItsIdAndBeforeItListed_FailsAtItsCheck_HavingChangedNothing()
    {
        var h = new JournalEngineTestHarness();
        var (x, y) = (h.Main, h.NewInstance());
        Guid a = h.NewAddedFile(), b = h.NewAddedFile(), yFile = Guid.Empty;
        JournalTransaction? yTransaction = null;

        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2)));

        // X has written its session ID. Before it lists, it loses the lock: Y takes it, makes its whole session start, and begins a transaction
        // that adds a file.
        x.At(JournalStep.SessionTransactionsEnded, () =>
        {
            y.TakeAsync().GetAwaiter().GetResult();

            yTransaction = y.Engine.Begin();
            yFile = y.AddAsync(yTransaction).GetAwaiter().GetResult();
        });

        string[] names = [];
        x.At(JournalStep.SessionInputListed, () => names = [.. h.FileNames()]);

        // X lists Y's carry and Y's active segment, in which Y's transaction is not staged, and reads them. The check before its carry is
        // moved finds Y's ID.
        var error = await Should.ThrowAsync<IOException>(() => x.TakeAsync());

        error.Message.ShouldContain("Nothing was moved, deleted or removed");
        names.ShouldBe(["0000000001.carry", "0000000002.log"]);

        // Without that check X would have written a carry numbered at Y's active segment, deleted that segment, and removed the group of the
        // file that Y's transaction is adding.
        h.FileNames().Where(n => !n.EndsWith(".tmp", StringComparison.Ordinal)).ShouldBe(names);
        (h.HasGroup(yFile), h.HasGroup(b), x.Host.Removals.Count).ShouldBe((true, true, 0));

        // Y goes on, and commits the file.
        (await y.Engine.StageAsync(yTransaction!)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        y.Engine.TryBeginAttempt(yTransaction!).ShouldBe(JournalAttemptResult.Started);
        (await y.Engine.CommitAsync(yTransaction!)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        (h.StateOf(yTransaction!), h.HasGroup(yFile), h.StateOf(Tx(2)), h.HasGroup(a)).ShouldBe((JournalReadState.Committed, true, JournalReadState.Lost, false));
    }

    [TestMethod]
    [DataRow(nameof(JournalStep.SessionTransactionsEnded), "fails")]
    [DataRow(nameof(JournalStep.SessionInputListed), "fails")]
    [DataRow(nameof(JournalStep.SessionInputRead), "fails")]
    [DataRow(nameof(JournalStep.SessionCarryMoved), "fails")]
    [DataRow(nameof(JournalStep.SessionInputDeleted), "fails")]
    [DataRow(nameof(JournalStep.SessionSegmentCreated), "is stale")]
    [DataRow(nameof(JournalStep.SessionEntered), "is stale")]
    public async Task SecondInstance_ThatStartsWhileTheFirstIsInAStepOfItsStart_AndTheFirst_ComeToOneOutcome(string step, string first)
    {
        var where = Enum.Parse<JournalStep>(step);
        var h = new JournalEngineTestHarness();
        var (x, y) = (h.Main, h.NewInstance());
        Guid a = h.NewAddedFile(), b = h.NewAddedFile(), c = h.NewAddedFile();

        h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), a));
        h.WriteSegment(3, JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2)), JournalSegmentLine.Add(Tx(3), c), JournalSegmentLine.Staged(Tx(3)));
        h.WriteSegment(4, JournalSegmentLine.Committed(Tx(3), StartTime.UtcDateTime));

        // X's start is at that step when it loses the lock, and Y takes it and makes its own start, to the end.
        x.At(where, () => y.TakeAsync().GetAwaiter().GetResult());

        if (first is "fails")
        {
            // Before its check, X's check finds Y's ID. After it, X finds that Y has created the segment that X was about to create.
            await Should.ThrowAsync<IOException>(() => x.TakeAsync());
            x.Session.ShouldBeNull();
        }
        else
        {
            // X had created its segment, which Y read as an empty one and deleted. X finishes its start through the handle it holds, and acts
            // on the decisions of its carry, which Y's carry holds as well. It finds out at its next check.
            await x.TakeAsync();

            var stale = x.Engine.Begin();
            (await x.TryAddAsync(stale)).Result.ShouldBe(JournalAddResult.SessionEnded);
        }

        // One outcome, whoever did the work: the transaction that was not staged is rolled back, the staged one is lost, and the committed one
        // stands. No group of a transaction that may be referenced was removed by either.
        (h.HasGroup(a), h.HasGroup(b), h.HasGroup(c)).ShouldBe((false, true, true));
        (h.StateOf(Tx(2)), h.StateOf(Tx(3))).ShouldBe((JournalReadState.Lost, JournalReadState.Committed));
        h.StateOf(Tx(1)).ShouldBeOneOf(null, JournalReadState.Ended, JournalReadState.RollingBack);

        // Y is the owner, with what its carry holds in memory, and goes on.
        (y.Session!.IsEnded, y.IsOwner).ShouldBe((false, true));
        y.Files().Where(f => f.Value.Phase is JournalFilePhase.Lost).Select(f => f.Key).ShouldBe([b]);

        (await y.Engine.FinishRollbacksAsync()).Unfinished.ShouldBe(0);
        h.StateOf(Tx(1)).ShouldBeOneOf(null, JournalReadState.Ended);

        var transaction = await y.AttemptingAsync(adds: 1, deletions: 1);
        (await y.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // One carry counts, and one segment above it is the active one.
        var listing = JournalListing.Read(h.Directory);
        listing.Input.Select(n => n.Kind).ShouldBe([JournalFileKind.Carry, JournalFileKind.Segment]);
        listing.Input[1].Number.ShouldBe(y.ActiveSegmentNumber);
    }

    // Runs something once at a point of the next operation of an instance that appends one line and waits for its confirmed flush.
    private static void At(Instance x, string when, Action action)
    {
        switch (when)
        {
            case "before the append":
                // Raised with X's journal lock held. The other instance has a journal lock of its own.
                x.At(JournalSessionStep.Appending, action);
                break;

            case "before the flush":
                x.At(JournalSessionStep.Flushing, action);
                break;

            case "between the flush and the check":
                x.At(JournalSessionStep.Flushed, action);
                break;

            case "after the check":
                x.At(JournalSessionStep.OwnershipChecked, action);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(when));
        }
    }
}
