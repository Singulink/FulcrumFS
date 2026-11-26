using System.Collections.Concurrent;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// Operations running through a run on the journal: adds, stagings, commits and rollbacks that are appended before, during and after
// the cut, the commit that lands between the note of the cut-off and the cut, the segment that the cut closes, and runs that are made while
// transactions go on.
[PrefixTestClass]
public sealed class RepoHousekeepingOperationsTests
{
    [TestMethod]
    public async Task Operations_AppendedBeforeTheCut_AreReadByTheRun_AndThoseAppendedAfterIt_ByTheNext()
    {
        await using var h = await CreateAsync();
        var files = h.CreateFiles(6);

        await h.CommittedAsync(adds: 0, files[0]);

        // Unfinished at the cut, and finished after it.
        var stagedBefore = await h.StagedAsync(adds: 1);
        var openBefore = await h.OpenAsync(adds: 1);
        Tx? openAtCut = null;

        h.Time.Advance(2 * Second);

        h.Run.StepHook = (step, _) =>
        {
            switch (step)
            {
                case RepoHousekeepingStep.SegmentCreated:
                    // The next segment is there and is not the active one yet: these lines are in the segment that the cut closes.
                    Sync(h.CommittedAsync(adds: 0, files[1]));
                    openAtCut = Sync(h.OpenAsync(adds: 1));
                    break;

                case RepoHousekeepingStep.Cut:
                    // Just after the cut, before the run has asked for the flush of the closed segment: these are in the new segment.
                    Sync(h.CommittedAsync(adds: 0, files[2]));

                    h.Journal.TryBeginAttempt(stagedBefore.Transaction).ShouldBe(JournalAttemptResult.Started);
                    Sync(h.Journal.CommitAsync(stagedBefore.Transaction).AsTask()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
                    Sync(h.Journal.RollbackAsync(openBefore.Transaction).AsTask()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
                    break;

                case RepoHousekeepingStep.InputRead:
                    Sync(h.CommittedAsync(adds: 0, files[3]));
                    break;

                case RepoHousekeepingStep.CarryMoved:
                    Sync(h.CommittedAsync(adds: 0, files[4]));
                    break;
            }
        };

        var first = await h.RunToCompletionAsync(h.Due);
        h.Run.StepHook = null;

        await h.CommittedAsync(adds: 0, files[5]);

        // The run read what was appended before its cut: two commits, and three transactions that were unfinished in memory at the cut,
        // which it carried as they were although two of them had finished by the time it read them.
        (first.Committed, first.UnfinishedCarried, first.Ended, first.FilesRemoved, first.DeletionsFiled, first.CarryLines).ShouldBe((2, 3, 0, 1, 1, 4));

        // The commit that landed after the cut-off was worked out is read by this run and not released by it.
        h.WhereIs(files[0]).ShouldBe("gone");
        files[1..].ShouldAllBe(f => h.WhereIs(f) == "files");
        h.WaitingDeletions().ShouldBe([files[1]]);

        (h.Kinds(stagedBefore), h.Kinds(openBefore), h.Kinds(openAtCut!)).ShouldBe(("ASC", "AUE", "A"));
        (h.WhereIs(stagedBefore.File), h.WhereIs(openBefore.File), h.WhereIs(openAtCut!.File)).ShouldBe(("files", "gone", "files"));
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);

        h.Time.Advance(2 * Second);

        // The next run reads the lines that were carried together with the lines that finished them, and everything that was appended since.
        var second = await h.RunToCompletionAsync(h.Due);

        (second.Committed, second.Ended, second.UnfinishedCarried, second.FilesRemoved, second.WaitingFilesRead).ShouldBe((5, 1, 1, 5, 1));
        files.ShouldAllBe(f => h.WhereIs(f) == "gone");
        h.Read().Lines.ShouldBe([JournalSegmentLine.Add(openAtCut.Id, openAtCut.File)]);
        (h.Set().Count, h.WhereIs(stagedBefore.File)).ShouldBe((1, "files"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_ThatLandsBetweenTheNoteOfTheCutOffAndTheCut_IsReadByTheRun_AndNotReleasedByItsCutOff(bool clockMovesOn)
    {
        await using var h = await CreateAsync();
        var (before, between) = (h.CreateFile(), h.CreateFile());

        await h.CommittedAsync(adds: 0, before);
        h.Time.Advance(2 * Second);

        var cutOffTime = h.UtcNow;

        h.At(RepoHousekeepingStep.CutOffWorkedOut, () =>
        {
            Sync(h.CommittedAsync(adds: 0, between));

            // A cut-off that was worked out after the cut, at this later time, would release the deletion.
            if (clockMovesOn)
                h.Time.Advance(TimeSpan.FromMinutes(1));
        });

        var result = await h.RunToCompletionAsync(h.Due);

        // The cut-off is the one that was worked out before the cut, which is always the earlier one, and so always safe.
        (result.CutOff, result.Committed, result.FilesRemoved, result.DeletionsFiled).ShouldBe((RepoRunCutOff.At(cutOffTime), 2, 1, 1));
        (h.WhereIs(before), h.WhereIs(between)).ShouldBe(("gone", "files"));
        h.WaitingFiles().ShouldBe([WaitingName(cutOffTime, 1)]);
    }

    [TestMethod]
    public async Task ClosedSegment_IsFlushedAndClosedByTheWriter_BeforeALineOfItsSuccessorIsAnswered_AndBeforeTheRunDeletesIt()
    {
        await using var h = await CreateAsync();
        var session = h.Owner.JournalSession!;
        var events = new List<string>();
        var closed = JournalSegment.GetFile(h.Directory.Directory, 1);

        // A commit that only adds waits for no flush, so the segment holds a line that no flush has covered when the run cuts.
        await h.CommittedAsync(adds: 1);

        session.StepHook = (step, segment) => events.Add($"{step} {segment.Number}");

        // An add just after the cut, before the run has asked for the flush: its line is in the new segment.
        h.At(RepoHousekeepingStep.Cut, () =>
        {
            events.Add("cut");
            Sync(h.OpenAsync(adds: 1));
            events.Add("answered");
        });

        h.At(RepoHousekeepingStep.InputDeleted, () => events.Add($"input deleted, {(closed.Exists ? "there" : "gone")}"));

        await h.RunToCompletionAsync(h.Due);

        // The flush of the closed segment belongs to the writer: the shared flush that the add asked for made it first, closed the handle,
        // and only then flushed the new segment and answered. The run, which asked next, found nothing left to do.
        events.ShouldBe(["cut", "Appending 2", "Flushing 1", "Closing 1", "Flushing 2", "Flushed 2", "OwnershipChecked 2", "answered", "input deleted, gone"]);

        // On Windows a file that is deleted while a handle is open on it keeps its name: the segment is gone because its handle was closed.
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
    }

    [TestMethod]
    public async Task Run_ThatIsInterruptedBetweenItsCutAndTheFlushOfTheClosedSegment_LeavesThatFlushToTheWriter_AndNothingUndone()
    {
        await using var h = await CreateAsync();
        var session = h.Owner.JournalSession!;
        var deleted = h.CreateFile();
        var events = new List<string>();

        await h.CommittedAsync(adds: 1, deleted);
        await h.CommittedAsync(adds: 1);
        h.Time.Advance(2 * Second);

        h.CrashAt(RepoHousekeepingStep.Cut);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(h.Due));
        h.Run.StepHook = null;

        (h.Owner.IsLockHeld, h.ActiveSegmentNumber).ShouldBe((true, 2));

        // The next shared flush makes the flush of the closed segment first, whoever asks for it.
        session.StepHook = (step, segment) => events.Add($"{step} {segment.Number}");
        await h.OpenAsync(adds: 1);

        events.ShouldBe(["Appending 2", "Flushing 1", "Closing 1", "Flushing 2", "Flushed 2", "OwnershipChecked 2"]);

        // And the next run consumes what the interrupted one's cut closed.
        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.Committed, next.FilesRemoved, next.UnfinishedCarried, next.CarryNumber).ShouldBe((true, 2, 1, 1, 2));
        h.JournalFiles().ShouldBe(["0000000002.carry", "0000000003.log"]);
        h.WhereIs(deleted).ShouldBe("gone");
    }

    [TestMethod]
    public async Task Runs_MadeWhileTransactionsAddDeleteCommitAndRollBack_LoseNothing_AndRemoveOnlyWhatACommitDeleted()
    {
        const int Workers = 4;
        const int Rounds = 24;

        await using var h = await CreateAsync();
        var victims = h.CreateFiles(Workers * Rounds);
        var (deleted, kept, added, rolledBack) = (new ConcurrentBag<Guid>(), new ConcurrentBag<Guid>(), new ConcurrentBag<Guid>(), new ConcurrentBag<Guid>());
        int cuts = 0;
        bool isDone = false;

        var workers = Enumerable.Range(0, Workers).Select(worker => Task.Run(async () =>
        {
            for (int round = 0; round < Rounds; round++)
            {
                var victim = victims[(worker * Rounds) + round];

                if (round % 4 is 3)
                {
                    // Rolled back: its add goes, and the file that it meant to delete stays.
                    var tx = await h.OpenAsync(adds: 1, victim);
                    (await h.Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

                    rolledBack.Add(tx.File);
                    kept.Add(victim);
                }
                else
                {
                    var tx = await h.CommittedAsync(adds: 1, victim);

                    added.Add(tx.File);
                    deleted.Add(victim);
                }
            }
        })).ToArray();

        // Every committed deletion is due, with no comparison of times, so that what a run removes does not depend on the clock.
        var runs = Task.Run(async () =>
        {
            while (!Volatile.Read(ref isDone))
            {
                var result = await h.RunAsync(RepoRunCutOff.Everything);

                result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, result.Error?.ToString());
                cuts += result.HasCut ? 1 : 0;
            }
        });

        await Task.WhenAll(workers).WaitAsync(RepoOwnerTestHarness.Timeout);
        Volatile.Write(ref isDone, true);
        await runs.WaitAsync(RepoOwnerTestHarness.Timeout);

        await h.SettleAsync(RepoRunCutOff.Everything);

        (deleted.Count, kept.Count, added.Count, rolledBack.Count).ShouldBe((72, 24, 72, 24));
        cuts.ShouldBeGreaterThan(0);

        deleted.ShouldAllBe(f => h.WhereIs(f) == "gone");
        kept.ShouldAllBe(f => h.WhereIs(f) == "files");
        added.ShouldAllBe(f => h.WhereIs(f) == "files");
        rolledBack.ShouldAllBe(f => h.WhereIs(f) == "gone");

        // Nothing is left pending anywhere, and the journal is one carry and one segment.
        h.Read().Lines.ShouldBeEmpty();
        h.LostFiles().ShouldBeEmpty();
        h.WaitingFiles().ShouldBeEmpty();
        h.Set().ShouldBeEmpty();
        h.JournalFiles().Count.ShouldBe(2);
    }

    private static T Sync<T>(Task<T> task) => task.WaitAsync(RepoOwnerTestHarness.Timeout).GetAwaiter().GetResult();
}
