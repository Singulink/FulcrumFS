using FulcrumFS.Journal;

namespace FulcrumFS;

// What a housekeeping run asks of the journal, which the run itself is built on later: the hold of its cut with the note of which
// transactions are unfinished in memory, the ending of staged transactions that are over age, the finishing of rollbacks, a lost transaction's
// files leaving the set once its lost file is written, and the copy of the set that a resolution is tested against.
[PrefixTestClass]
public sealed class RepoHousekeepingSupportTests
{
    [TestMethod]
    public async Task Cut_MakesTheNewSegmentTheActiveOne_AndNotesTheTransactionsThatAreUnfinishedInMemory_ButNotALostOne()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync();
        var staged = await h.Main.StagedAsync();
        var lost = await h.Main.AttemptingAsync();
        var committed = await h.Main.AttemptingAsync();
        var rolledBack = await h.Main.OpenAsync();
        var unfinished = await h.Main.OpenAsync();
        var empty = h.Engine.Begin();

        (await h.Engine.RollbackAsync(lost)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Engine.RollbackAsync(rolledBack)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        h.Host.SetStuck(h.Main.FilesOf(unfinished).Single(), true);
        (await h.Engine.RollbackAsync(unfinished)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        // The run creates the next segment outside the journal lock, and makes the cut.
        var listing = JournalListing.Read(h.Directory);
        var next = JournalSegment.Create(h.Directory, listing.NextSegmentNumber);
        var noted = new HashSet<JournalTransactionId>();

        h.Engine.TryCut(next, noted).ShouldBeTrue();

        // Not staged, staged, or being rolled back. The lost one is not noted, although the session still holds it and its file is still in
        // the set: its L decides what the run does with it. The finished ones are in memory nowhere.
        noted.ShouldBe([open.TransactionId, staged.TransactionId, unfinished.TransactionId, empty.TransactionId], ignoreOrder: true);
        h.Main.FilesOf(lost).Count.ShouldBe(1);
        (h.Main.ActiveSegment, h.Main.ActiveSegmentNumber).ShouldBe((next, 2));

        // A line that was appended before the cut is in the segment that the cut closed, and one that is appended after it is in the new one,
        // which the run's listing does not hold.
        (await h.Engine.CommitAsync(staged)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        var closed = JournalReaderTestHarness.Read(listing);

        closed.StateOf(staged.TransactionId).ShouldBe(JournalReadState.Staged);
        closed.StateOf(lost.TransactionId).ShouldBe(JournalReadState.Lost);
        h.StateOf(staged).ShouldBe(JournalReadState.Committed);

        // The flush of the closed segment belongs to the writer: whoever asks next makes it first, and closes the handle.
        (await h.Main.Session!.FlushAsync()).ShouldBe(JournalFlushResult.Confirmed);
        next.FlushedLength.ShouldBe(next.Length);
    }

    [TestMethod]
    public async Task Cut_ByARunThatWasCancelled_OrInASessionThatHasEnded_IsNotMade()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync();
        var noted = new HashSet<JournalTransactionId>();

        using var next = JournalSegment.Create(h.Directory, 2);

        h.Engine.TryCut(next, noted, new CancellationToken(canceled: true)).ShouldBeFalse();
        (noted.Count, h.Main.ActiveSegmentNumber).ShouldBe((0, 1));

        h.Main.Session!.End(JournalSessionEndReason.DamageFound);

        h.Engine.TryCut(next, noted).ShouldBeFalse();
        (noted.Count, open.IsFinished).ShouldBe((0, true));

        // And a journal that has no session makes none.
        var fresh = new JournalEngineTestHarness();
        using var segment = JournalSegment.Create(fresh.Directory, 1);

        fresh.Engine.TryCut(segment, noted).ShouldBeFalse();
    }

    [TestMethod]
    public async Task OverAge_EndsAsLostEveryTransactionThatHasBeenStagedForLongerThanTheLongestDatabaseCommit_AndNoOther()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var limit = h.Options.LongestDatabaseCommit;

        var open = await h.Main.OpenAsync();
        var old = await h.Main.StagedAsync();
        var inFlight = await h.Main.AttemptingAsync();
        var definite = await h.Main.AttemptingAsync();
        h.Engine.ReportAttemptFailed(definite, isDefinite: true);

        h.Time.Advance(limit - TimeSpan.FromSeconds(1));
        h.Engine.EndOverAgeStaged().ShouldBe(0);

        // An attempt that starts restarts the time, and so does a staging that is made later.
        var retried = await h.Main.AttemptingAsync();
        h.Time.Advance(TimeSpan.FromSeconds(2));

        var young = await h.Main.StagedAsync();
        bool testedUnderTheLock = true;
        int tested = 0;

        h.Engine.StepHook = (step, id) =>
        {
            if (step is JournalStep.OverAgeTested)
            {
                tested++;
                testedUnderTheLock &= h.Engine.Lock.IsHeldByCurrentThread;
            }
        };

        h.Engine.EndOverAgeStaged().ShouldBe(3);

        // Always lost, never rolled back, also where every attempt is known not to have committed: a retry that the library cannot see may be
        // running. The test and the L are one hold of the journal lock, so no attempt starts between them.
        (tested, testedUnderTheLock).ShouldBe((3, true));
        new[] { old, inFlight, definite }.ShouldAllBe(t => t.State == JournalTransactionState.Lost && t.IsFinished && !t.RollbackAccepted);
        (open.State, retried.State, young.State).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged, JournalTransactionState.Staged));

        foreach (var transaction in new[] { old, inFlight, definite })
        {
            h.LinesOf(transaction)[^1].ShouldBe(JournalSegmentLine.Lost(transaction.TransactionId, h.UtcNow));
            h.Engine.TryGetLostTimestamp(transaction.TransactionId, out long lostAt).ShouldBeTrue();
            lostAt.ShouldBe(h.Time.GetTimestamp());
            h.Main.Files()[h.LinesOf(transaction)[0].FileGuid].Phase.ShouldBe(JournalFilePhase.Lost);
        }

        // No further database commit is started for one of them, and one that was in flight and returns is written as a late commit.
        h.Engine.TryBeginAttempt(inFlight).ShouldBe(JournalAttemptResult.TransactionEnded);
        (await h.Engine.CommitAsync(inFlight)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        // Nothing is ended twice.
        h.Engine.EndOverAgeStaged().ShouldBe(0);
        h.Engine.ForgetLostTimestamp(old.TransactionId).ShouldBeTrue();
        h.Engine.ForgetLostTimestamp(old.TransactionId).ShouldBeFalse();
    }

    [TestMethod]
    public async Task OverAge_InASessionThatHasEnded_OrWhoseAppendFails_EndsNothingInMemory()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var first = await h.Main.StagedAsync();
        var second = await h.Main.StagedAsync();

        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Main.FailAppendsFrom(0);

        // The first L cannot be appended, which ends the session. Nothing has to be remembered: the next session start finds both staged.
        h.Engine.EndOverAgeStaged().ShouldBe(0);

        (first.State, second.State, h.Main.Session!.EndReason).ShouldBe((JournalTransactionState.Staged, JournalTransactionState.Staged, JournalSessionEndReason.AppendFailed));
        h.Engine.EndOverAgeStaged().ShouldBe(0);
        (h.Kinds(first), h.Kinds(second)).ShouldBe(("AS", "AS"));
    }

    [TestMethod]
    public async Task FinishRollbacks_ConfirmsOwnershipBeforeTheFirstGroup_AndAgainOnlyWhenTheLastConfirmationIsOld()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 4);
        var files = h.Main.FilesOf(transaction);
        int removals = 0;

        foreach (var file in files)
            h.Host.SetStuck(file, true);

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        foreach (var file in files)
            h.Host.SetStuck(file, false);

        int checks = h.Main.Hold!.Checks;

        // The third removal comes more than the recheck interval after the check that the step began with.
        h.Host.Removing = _ =>
        {
            if (++removals is 2)
                h.Time.Advance(h.Options.OwnershipRecheckInterval);
        };

        var result = await h.Engine.FinishRollbacksAsync();

        (result.IsOwner, result.Finished, result.Unfinished).ShouldBe((true, 1, 0));
        (removals, h.Main.Hold.Checks).ShouldBe((4, checks + 2));
        (h.Kinds(transaction), h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe(("AAAAUE", 0, 0));

        // With nothing to finish, the step does no I/O.
        (await h.Engine.FinishRollbacksAsync()).ShouldBe(new JournalRollbacksResult(true, 0, 0));
        h.Main.Hold.Checks.ShouldBe(checks + 2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FinishRollbacks_WhoseOwnershipCheckFails_RemovesNothingMore_AndSaysThatTheRunMustNotGoOn(bool atTheFirstGroup)
    {
        var h = await JournalEngineTestHarness.StartedAsync(new JournalEngineOptions { OwnershipRecheckInterval = TimeSpan.Zero });
        var transaction = await h.Main.OpenAsync(adds: 3);
        var files = h.Main.FilesOf(transaction);

        foreach (var file in files)
            h.Host.SetStuck(file, true);

        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        foreach (var file in files)
            h.Host.SetStuck(file, false);

        // With an interval of zero, the step confirms ownership before each group. The check before the first, or the one before the second,
        // finds the lock lost.
        if (atTheFirstGroup)
            h.Main.FailNextCheck();
        else
            h.Host.Removing = _ => h.LetAnotherInstanceWriteItsId();

        var result = await h.Engine.FinishRollbacksAsync();

        (result.IsOwner, result.Finished).ShouldBe((false, 0));
        (h.Main.Session!.EndReason, files.Count(h.HasGroup)).ShouldBe((JournalSessionEndReason.LockGivenUp, atTheFirstGroup ? 3 : 2));

        // Nothing changed in the set, and the rollback is nobody's: the next session start reads its U and finishes it.
        (h.Main.FilesOf(transaction).Count, transaction.IsBusy, h.Kinds(transaction)).ShouldBe((3, false, "AAAU"));
    }

    [TestMethod]
    public async Task FinishRollbacks_LeavesARollbackThatAnotherThreadIsMaking()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 1);
        var removing = new RepoOwnerTestHarness.Gate();

        h.Host.Removing = _ => removing.Enter();

        var rollback = Task.Run(() => h.Engine.RollbackAsync(transaction).AsTask());
        removing.WaitUntilReached();

        // The rollback is inside the removal of its group. The step of a run finds nothing that is its own to finish.
        int checks = h.Main.Hold!.Checks;
        var result = await h.Engine.FinishRollbacksAsync();

        (result.IsOwner, result.Finished, result.Unfinished, h.Main.Hold.Checks).ShouldBe((true, 0, 0, checks));

        removing.Open();
        (await rollback.WaitAsync(RepoOwnerTestHarness.Timeout)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
    }

    [TestMethod]
    public async Task FinishRollbacks_ThatIsCancelled_LeavesWhatItDidNotReachForTheNextRun()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var first = await h.Main.OpenAsync(adds: 1);
        var second = await h.Main.OpenAsync(adds: 1);
        using var cancellation = new CancellationTokenSource();

        foreach (var file in h.Main.Files().Keys)
            h.Host.SetStuck(file, true);

        (await h.Engine.RollbackAsync(first)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);
        (await h.Engine.RollbackAsync(second)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        foreach (var file in h.Main.Files().Keys)
            h.Host.SetStuck(file, false);

        h.Host.Removing = _ => cancellation.Cancel();

        var result = await h.Engine.FinishRollbacksAsync(cancellation.Token);

        (result.IsOwner, result.Finished, result.Unfinished).ShouldBe((true, 1, 1));
        (h.Engine.TransactionCount, h.Engine.FileCount).ShouldBe((1, 1));

        h.Host.Removing = null;
        (await h.Engine.FinishRollbacksAsync()).Finished.ShouldBe(1);
        (h.Engine.TransactionCount, h.Engine.FileCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task ForgetLost_TakesTheFilesOfALostTransactionOutOfTheSet_OnceARunSaysThatItsLostFileIsWritten()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var lost = await h.Main.AttemptingAsync(adds: 2);
        var other = await h.Main.AttemptingAsync(adds: 1);
        var staged = await h.Main.StagedAsync(adds: 1);

        (await h.Engine.RollbackAsync(lost)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        (await h.Engine.RollbackAsync(other)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);

        // Until the run has written its lost file and put its carry in place, the entry stops a resolution from asking about the files.
        h.Main.Files().Values.Count(s => s.Phase is JournalFilePhase.Lost && s.CanStillBeReferenced).ShouldBe(3);

        // A transaction that is not lost, and one that is not in memory, are passed over.
        h.Engine.ForgetLost([lost.TransactionId, staged.TransactionId, new JournalTransactionId(42)]).ShouldBe(1);

        h.Main.FilesOf(lost).ShouldBeEmpty();
        (h.Engine.TransactionCount, h.Engine.FileCount, staged.State, lost.State).ShouldBe((2, 2, JournalTransactionState.Staged, JournalTransactionState.Lost));

        // The reading of when it became lost is kept: the wait before its resolution is measured from it.
        h.Engine.TryGetLostTimestamp(lost.TransactionId, out _).ShouldBeTrue();
        h.Engine.ForgetLost([lost.TransactionId]).ShouldBe(0);

        // An operation of an ended session changes nothing in the set.
        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);
        h.Engine.ForgetLost([other.TransactionId]).ShouldBe(0);
        h.Main.FilesOf(other).Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task CopyOfTheSet_GivesEachFileWithTheStateOfItsTransaction()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync();
        var staged = await h.Main.StagedAsync();
        var reported = await h.Main.StagedAsync();
        var lost = await h.Main.AttemptingAsync();
        var unfinished = await h.Main.OpenAsync();
        var committed = await h.Main.AttemptingAsync();

        h.Engine.TryMarkReported(reported.TransactionId).ShouldBeTrue();
        (await h.Engine.RollbackAsync(lost)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        h.Host.SetStuck(h.Main.FilesOf(unfinished).Single(), true);
        (await h.Engine.RollbackAsync(unfinished)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        var files = h.Main.Files();

        // (phase, a committed deletion of the file waits for the add, a database commit can still reference the file)
        Check(open, JournalFilePhase.Open, holdsDeletions: true, canBeReferenced: true);
        Check(staged, JournalFilePhase.Staged, holdsDeletions: true, canBeReferenced: true);
        Check(reported, JournalFilePhase.Staged, holdsDeletions: false, canBeReferenced: true);

        // A lost transaction holds no deletion up: its entry stops a resolution from asking about the file, and nothing else.
        Check(lost, JournalFilePhase.Lost, holdsDeletions: false, canBeReferenced: true);

        // Nothing can reference the files of a rollback in progress.
        Check(unfinished, JournalFilePhase.RollingBack, holdsDeletions: false, canBeReferenced: false);

        files.Count.ShouldBe(5);
        files.Values.ShouldNotContain(s => s.TransactionId == committed.TransactionId);

        void Check(JournalTransaction transaction, JournalFilePhase phase, bool holdsDeletions, bool canBeReferenced)
        {
            var status = files.Values.Single(s => s.TransactionId == transaction.TransactionId);

            (status.Phase, status.HoldsDeletions, status.CanStillBeReferenced).ShouldBe((phase, holdsDeletions, canBeReferenced));

            h.Engine.TryGetFileStatus(files.Single(f => f.Value == status).Key, out var single).ShouldBeTrue();
            single.ShouldBe(status);
        }
    }

    [TestMethod]
    public void LostFileName_IsFormattedAndParsedStrictly()
    {
        var time = new DateTime(2026, 11, 11, 2, 0, 4, 987, DateTimeKind.Utc);
        var lost = new JournalLostFileName(new JournalTransactionId(0x4f9c2a7d31b8e605), time);
        var reported = new JournalLostFileName(lost.Transaction, time, isReported: true);

        // The time is kept to the second.
        (lost.ToString(), reported.ToString()).ShouldBe(("4f9c2a7d31b8e605.20261111T020004Z.lost", "4f9c2a7d31b8e605.20261111T020004Z.reported"));
        (lost.Time, lost.IsReported, reported.IsReported).ShouldBe((new DateTime(2026, 11, 11, 2, 0, 4, DateTimeKind.Utc), false, true));
        (lost.Length, reported.Length).ShouldBe((38, JournalLostFileName.MaxLength));

        JournalLostFileName.TryParse(lost.ToString(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(lost);
        JournalLostFileName.TryParse(reported.ToString(), out parsed).ShouldBeTrue();
        (parsed, parsed == lost).ShouldBe((reported, false));

        // A name the repository did not write is not one of its own.
        string[] foreign =
        [
            string.Empty,
            "4f9c2a7d31b8e605.20261111T020004Z",
            "4f9c2a7d31b8e605.20261111T020004Z.lost.bak",
            "4f9c2a7d31b8e605.20261111T020004Z.LOST",
            "4F9C2A7D31B8E605.20261111T020004Z.lost",
            "4f9c2a7d31b8e60.20261111T020004Z.lost",
            "0000000000000000.20261111T020004Z.lost",
            "4f9c2a7d31b8e605-20261111T020004Z.lost",
            "4f9c2a7d31b8e605.20261111T020004.lost",
            "4f9c2a7d31b8e605.20261311T020004Z.lost",
            "4f9c2a7d31b8e605.20261111T020004123Z.lost",
            "0000000001.log",
        ];

        foreign.ShouldAllBe(name => !JournalLostFileName.TryParse(name, out parsed));

        Should.Throw<ArgumentException>(() => new JournalLostFileName(default, time));
        Should.Throw<InvalidOperationException>(() => default(JournalLostFileName).ToString());
    }
}
