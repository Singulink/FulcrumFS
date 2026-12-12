using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// A run on the journal that does not get to its end, on the real owner and the real lock: one that loses ownership at each of its checks,
// the two checks of the consume step among them; one whose session ends at a fault of another operation; one that is cancelled; one that the
// instance's dispose stops; one that cannot read its input; and one that finds damage. What follows is the same owner in a new session, or a
// second owner on the same directory. The rows of the plan's 5.5 that need two owners to overlap are in RepoHousekeepingOverlapTests.
[PrefixTestClass]
public sealed class RepoHousekeepingInterruptionTests
{
    // Ownership

    [TestMethod]
    public async Task Run_ThatIsNotTheOwnerAtItsStart_DoesNothing()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var leftover = h.Layout.TempDirectory.CombineDirectory("leftover", PathOptions.None);
        var steps = h.RecordSteps();
        var session = h.Owner.JournalSession!;

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);
        leftover.Create();

        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        var result = await h.RunAsync(h.Due);

        (result.Outcome, result.HasCut, result.MadeItsSteps).ShouldBe((RepoRunStepsOutcome.OwnershipLost, false, false));
        steps.ShouldBeEmpty();

        // The check that failed ended the session and gave the lock up. Not even the working directory is cleared: the new owner's operations
        // have their entries there.
        (session.EndReason, h.Owner.IsLockHeld, leftover.Exists, h.WhereIs(deleted)).ShouldBe((JournalSessionEndReason.LockGivenUp, false, true, "files"));
        h.JournalFiles().ShouldBe(["0000000001.log"]);
    }

    [TestMethod]
    public async Task Run_OnAnInstanceThatDoesNotHoldTheLock_OrIsDisposed_DoesNotStart_AndTakesNothing()
    {
        var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        // A run never takes the lock: only an operation of the application does.
        (await h.RunAsync(h.Due)).Outcome.ShouldBe(RepoRunStepsOutcome.NotOwner);
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.WhereIs(deleted)).ShouldBe((false, false, "files"));

        await h.Owner.DisposeAsync();
        (await h.RunAsync(h.Due)).Outcome.ShouldBe(RepoRunStepsOutcome.Disposed);
    }

    [TestMethod]
    public async Task Run_ThatLosesOwnershipBeforeItClearsTheWorkingDirectory_LeavesTheDirectoryAlone()
    {
        await using var h = await CreateAsync();
        var leftover = h.Layout.TempDirectory.CombineDirectory("leftover", PathOptions.None);
        leftover.Create();

        // The first step took longer than a confirmation stands for.
        h.At(RepoHousekeepingStep.CheckedAndFinished, () =>
        {
            h.Time.Advance(Second);
            RepoOwnerTestHarness.FailNextProbe(h.Owner);
        });

        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.OwnershipLost);
        leftover.Exists.ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.TempCleared), nameof(RepoHousekeepingStep.CutOffWorkedOut), false)]
    [DataRow(nameof(RepoHousekeepingStep.InputRead), nameof(RepoHousekeepingStep.InputRead), false)]
    [DataRow(nameof(RepoHousekeepingStep.DeletionsCarriedOut), nameof(RepoHousekeepingStep.DeletionsCarriedOut), true)]
    public async Task Run_ConfirmsOwnershipBeforeEachStep_AndStopsWhenItIsNotTheOwner(string lostAfterStep, string lastStep, bool wasCarriedOut)
    {
        var lostAfter = Enum.Parse<RepoHousekeepingStep>(lostAfterStep);

        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        var lost = await h.LostAsync(adds: 1);
        var lostTime = h.UtcNow;

        h.Time.Advance(2 * Second);

        var steps = h.RecordSteps();

        // The volume goes away just after a step. The last confirmation is not a moment old, and the next step still asks.
        h.At(lostAfter, () => RepoOwnerTestHarness.FailNextProbe(h.Owner));

        var result = await h.RunAsync(h.Due);

        (result.Outcome, steps[^1], h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.OwnershipLost, Enum.Parse<RepoHousekeepingStep>(lastStep), false));

        // It changed nothing after that, and took nothing back: nothing was consumed, and no lost file was put in place.
        h.WhereIs(deleted).ShouldBe(wasCarriedOut ? "gone" : "files");
        h.LostFiles().ShouldBeEmpty();
        h.JournalFiles().ShouldNotContain(n => n.EndsWith(".carry", StringComparison.Ordinal));
        h.JournalFiles().ShouldContain("0000000001.log");

        // The application's next operation takes the lock again, which starts a new session, and the next run does the same work again from
        // what the journal holds.
        h.Run.StepHook = null;
        await h.Owner.EnsureLockAsync();

        var next = await h.RunToCompletionAsync(h.Due);

        (next.Committed, next.FilesRemoved + next.FilesAlreadyGone, next.LostFilesWritten, h.WhereIs(deleted)).ShouldBe((1, 1, 1, "gone"));
        h.LostFiles().ShouldBe([LostName(lost.Id, lostTime)]);
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_WhoseOwnershipCheckFailsBetweenTwoGroups_StopsThere()
    {
        await using var h = await CreateAsync();
        var files = h.CreateFiles(3);
        int moved = 0;

        await h.CommittedAsync(adds: 0, files);
        h.Time.Advance(2 * Second);

        // The first group takes long, and the volume is gone when the run asks again before the second.
        h.Run.Deletions.MovedHook = _ =>
        {
            if (++moved is 1)
            {
                h.Time.Advance(Second);
                RepoOwnerTestHarness.FailNextProbe(h.Owner);
            }
        };

        var result = await h.RunAsync(h.Due);

        (result.Outcome, result.FilesRemoved, result.CarryNumber, h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 1, null, false));
        (h.WhereIs(files[0]), h.WhereIs(files[1]), h.WhereIs(files[2])).ShouldBe(("gone", "files", "files"));

        // The same lines again: the group that is gone needs nothing, and the rest is carried out.
        await h.Owner.EnsureLockAsync();
        var next = await h.RunToCompletionAsync(h.Due);

        (next.FilesAlreadyGone, next.FilesRemoved).ShouldBe((1, 2));
        h.Read().Lines.ShouldBeEmpty();
    }

    // The two checks of the consume step

    [TestMethod]
    public async Task FirstCheckOfTheConsumeStep_ThatFails_EndsTheRun_WhichHasConsumedNothing()
    {
        await using var h = await CreateAsync();
        var (released, filed, waited) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        string waiting = h.WriteWaiting(h.UtcNow, 7, waited);
        h.NoteWaitingDays();

        await h.CommittedAsync(adds: 0, released);
        var lost = await h.LostAsync(adds: 1);
        var lostTime = h.UtcNow;

        h.Time.Advance(TimeSpan.FromDays(1));
        await h.CommittedAsync(adds: 0, filed);
        var filedTime = h.UtcNow;

        var cutOff = RepoRunCutOff.At(filedTime.AddHours(-1));
        var steps = h.RecordSteps();

        // The lost file and the waiting file that the run wrote are in place, and the volume goes away before the check that precedes the move
        // of the carry.
        h.At(RepoHousekeepingStep.FilesMovedIntoPlace, () => RepoOwnerTestHarness.FailNextProbe(h.Owner));

        var result = await h.RunAsync(cutOff);

        (result.Outcome, result.CarryNumber, steps[^1]).ShouldBe((RepoRunStepsOutcome.OwnershipLost, null, RepoHousekeepingStep.FilesMovedIntoPlace));

        // NOTHING WAS CONSUMED: no carry is in place, the input is as it was, and the waiting file that was carried out is still there.
        h.JournalFiles().ShouldNotContain(n => n.EndsWith(".carry", StringComparison.Ordinal));
        h.JournalFiles().ShouldContain("0000000001.log");
        h.WaitingFiles().ShouldBe([waiting, WaitingName(filedTime, 1)]);
        h.LostFiles().ShouldBe([LostName(lost.Id, lostTime)]);

        // Nor was anything changed in memory: the files of the lost transaction are still in the set.
        (h.Set().Count, h.Owner.IsLockHeld).ShouldBe((1, false));

        // What was acted on stays acted on, which is harmless: the next session reads the same input and does the same work again.
        (h.WhereIs(released), h.WhereIs(waited), h.WhereIs(filed)).ShouldBe(("gone", "gone", "files"));

        h.Run.StepHook = null;
        await h.Owner.EnsureLockAsync();

        var next = await h.RunToCompletionAsync(cutOff);

        // It finds the lost file written already, carries the waiting file out once more, and files the deletion a second time under its own
        // number.
        (next.LostFilesWritten, next.LostFilesAlreadyWritten, next.WaitingFilesRead, next.WaitingFilesDeleted, next.FilesAlreadyGone, next.WaitingFilesWritten)
            .ShouldBe((0, 1, 1, 1, 2, 1));

        h.LostFiles().ShouldBe([LostName(lost.Id, lostTime)]);
        h.WaitingFiles().ShouldBe([WaitingName(filedTime, 1), WaitingName(filedTime, next.CarryNumber!.Value)]);
        h.WaitingDeletions().ShouldBe([filed]);
        h.Read().Lines.ShouldBeEmpty();
        h.Set().ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SecondCheckOfTheConsumeStep_ThatFails_EndsTheRun_WhichDeletesNothingMore(bool anotherOwnerFollows)
    {
        var h = await CreateAsync();

        try
        {
            var (first, waited, stuck) = (h.CreateFile(), h.CreateFile(), h.CreateFile());
            var late = await h.LostAsync(adds: 1, first);

            h.Time.Advance(2 * Second);
            (await h.RunToCompletionAsync(h.Due)).LostFilesWritten.ShouldBe(1);

            string lostFile = h.LostFiles().ShouldHaveSingleItem();
            string waiting = h.WriteWaiting(h.UtcNow, 7, waited, stuck);

            h.NoteWaitingDays();
            await h.CommitLateAsync(late);
            h.Time.Advance(TimeSpan.FromDays(1));

            var held = h.HoldGroup(stuck);
            var steps = h.RecordSteps();

            // The carry is in place, and the volume goes away before the check that follows the move.
            h.At(RepoHousekeepingStep.CarryMoved, () => RepoOwnerTestHarness.FailNextProbe(h.Owner));

            var result = await h.RunAsync(h.Due);

            (result.Outcome, result.CarryNumber, steps[^1]).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 2, RepoHousekeepingStep.CarryMoved));

            // NOTHING WAS DELETED after the check that failed: not the input, not the waiting file that was carried out, and not the lost file
            // of the late commit. What they left unfinished is in the carry that is in place.
            h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.carry", "0000000002.log", "0000000003.log"]);
            h.WaitingFiles().ShouldBe([waiting]);
            h.LostFiles().ShouldBe([lostFile]);
            (h.WhereIs(first), h.WhereIs(waited), h.WhereIs(stuck), h.Owner.IsLockHeld).ShouldBe(("gone", "gone", "files, marked", false));

            var carried = h.CarryLines();

            carried.Count.ShouldBe(2);
            carried.ShouldContain(JournalSegmentLine.ReleasedDeletion(stuck));
            carried.ShouldContain(l => l.Kind == JournalSegmentLineKind.Committed && l.Transaction == late.Id);

            h.Run.StepHook = null;

            if (anotherOwnerFollows)
            {
                // Another owner takes the lock on the directory as the first left it.
                h = await h.RestartAsync();
                held = h.HoldGroup(stuck);
            }
            else
            {
                await h.Owner.EnsureLockAsync();
            }

            // The session start lists the new carry as the one that counts: what is numbered at or below it is left over, and is deleted.
            h.JournalFiles().ShouldBe(["0000000003.carry", "0000000004.log"]);

            // The next run carries the waiting file out once more and finds the lost file again through the C in the carry. Both are harmless:
            // the groups are gone, and the group that is stuck has its line already.
            var next = await h.RunToCompletionAsync(h.Due);

            (next.WaitingFilesRead, next.WaitingFilesDeleted, next.LostFilesReadAsCommitted, next.LostFilesDeleted).ShouldBe((1, 1, 1, 1));
            (next.FilesAlreadyGone, next.StuckGroups, next.DuplicateLines, next.FilesRemoved).ShouldBe((2, 1, 1, 0));

            h.WaitingFiles().ShouldBeEmpty();
            h.LostFiles().ShouldBeEmpty();
            h.ReleasedDeletions().ShouldBe([stuck]);

            held.Dispose();
            await h.SettleAsync(h.Due);

            h.Read().Lines.ShouldBeEmpty();
            (h.WhereIs(stuck), h.WhereIs(late.File)).ShouldBe(("gone", "files"));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // A session that ends by something else

    [TestMethod]
    public async Task Run_WhoseSessionEndsAtAFailedAppendOfAnotherOperation_EndsAsFailed()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var session = h.Owner.JournalSession!;

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        // The volume fills up while the run is between two steps, and an add finds out.
        h.At(RepoHousekeepingStep.InputRead, () =>
        {
            RepoOwnerTestHarness.FailJournalAppends(h.Owner);

            var result = RepoOwnerTestHarness.TryAddAsync(h.Owner, h.Journal.Begin()).GetAwaiter().GetResult().Result;
            result.ShouldBe(JournalAddResult.SessionEnded);
        });

        var run = await h.RunAsync(h.Due);

        // A fault other than a failed ownership check.
        (run.Outcome, session.EndReason, h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.Failed, JournalSessionEndReason.AppendFailed, false));
        run.Error.ShouldBeOfType<IOException>().Message.ShouldBe("The volume is full.");

        (h.WhereIs(deleted), run.CarryNumber).ShouldBe(("files", null));

        await h.Owner.EnsureLockAsync();
        (await h.RunToCompletionAsync(h.Due)).FilesRemoved.ShouldBe(1);
    }

    [TestMethod]
    public async Task Run_WhoseSessionEndsAtAFailedHealthCheck_EndsAsOwnershipLost()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        h.At(RepoHousekeepingStep.InputRead, () => RepoOwnerTestHarness.FailHealthCheck(h.Owner));

        var run = await h.RunAsync(h.Due);

        (run.Outcome, run.Error, h.WhereIs(deleted), run.CarryNumber).ShouldBe((RepoRunStepsOutcome.OwnershipLost, null, "files", null));
    }

    // Cancellation and dispose

    [TestMethod]
    public async Task Run_ThatItsCallerCancelsAfterItsCut_EndsAsCanceled_LeavesNothingUndone_AndTheNextRunConsumesWhatItRead()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        using var cancellation = new CancellationTokenSource();

        await h.CommittedAsync(adds: 0, deleted);
        var lost = await h.LostAsync(adds: 1);
        h.Time.Advance(2 * Second);

        h.At(RepoHousekeepingStep.Cut, cancellation.Cancel);

        var result = await h.RunAsync(h.Due, cancellation.Token);

        (result.Outcome, result.HasCut, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.Canceled, true, null));

        // The session goes on, in the segment that the cut made the active one. The closed segment was flushed by the writer, and the run
        // removed the temporary files that it had written.
        (h.Owner.IsLockHeld, h.ActiveSegmentNumber, h.WhereIs(deleted)).ShouldBe((true, 2, "files"));
        h.JournalFiles().ShouldBe(["0000000001.log", "0000000002.log"]);
        h.LostFiles().ShouldBeEmpty();

        // An operation after the cut appends to the new segment, and is confirmed.
        var after = await h.CommittedAsync(adds: 1);

        // The next run has something to consume although the carry is as it was: the segment that the cut closed.
        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.Committed, next.FilesRemoved, next.LostFilesWritten, next.CarryNumber).ShouldBe((true, 2, 1, 1, 2));
        h.JournalFiles().ShouldBe(["0000000002.carry", "0000000003.log"]);
        h.Read().Lines.ShouldBeEmpty();
        (h.WhereIs(deleted), h.WhereIs(after.File), h.WhereIs(lost.File)).ShouldBe(("gone", "files", "files"));
    }

    [TestMethod]
    public async Task Run_ThatItsCallerCancelsWhileItConsumes_HasItsCarryInPlace_StopsDeletingWhatItActedOn_AndTheNextRunFinishes()
    {
        await using var h = await CreateAsync();
        var files = h.CreateFiles(3);
        using var cancellation = new CancellationTokenSource();
        int deleting = 0;

        // Two waiting files that are due, and a committed deletion in the journal.
        h.WriteWaiting(h.UtcNow.AddDays(-2), 7, files[0]);
        h.WriteWaiting(h.UtcNow.AddDays(-1), 8, files[1]);
        h.NoteWaitingDays();

        await h.CommittedAsync(adds: 0, files[2]);
        h.Time.Advance(2 * Second);

        // The carry is in place and both checks of the consume step have passed. A deletion of many files that were acted on must not hold
        // up whoever waits for the run to return.
        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.WaitingFileDeleting && ++deleting is 1)
                cancellation.Cancel();
        };

        var result = await h.RunAsync(h.Due, cancellation.Token);

        // Everything was carried out and the input was consumed. One waiting file was deleted, and the other is left with nothing in it to do.
        (result.Outcome, result.HasCut, result.FilesRemoved, result.WaitingFilesDeleted).ShouldBe((RepoRunStepsOutcome.Canceled, true, 3, 1));
        result.CarryNumber.ShouldNotBeNull();
        (h.Owner.IsLockHeld, h.WaitingFiles().Count, h.Read().Lines.Count).ShouldBe((true, 1, 0));
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
        files.ShouldAllBe(file => h.WhereIs(file) == "gone");

        // The next run deletes what is left and removes the folders. Whether it remembers the file as carried out or reads it once more, it
        // removes nothing: a deletion that is carried out twice finds its group gone.
        h.Run.StepHook = null;

        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.FilesRemoved, next.WaitingFilesDeleted, next.WaitingFilesNotReadAgain + next.FilesAlreadyGone).ShouldBe((true, 0, 1, 1));
        h.WaitingFiles().ShouldBeEmpty();
        h.WaitingDays().ShouldBeEmpty();
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Run_ThatTheDisposeOfTheOwnerStops_EndsAsDisposed_AndTheDisposeWaitsForIt()
    {
        var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var gate = h.HoldAt(RepoHousekeepingStep.InputRead);
        var run = Task.Run(async () => await h.RunAsync(h.Due));

        gate.WaitUntilReached();

        var dispose = h.Owner.DisposeAsync().AsTask();

        // The lock is given up only when the run has returned.
        await Task.Delay(50);
        (dispose.IsCompleted, h.Owner.IsLockHeld).ShouldBe((false, true));

        gate.Open();

        var result = await run.WaitAsync(RepoOwnerTestHarness.Timeout);
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        (result.Outcome, result.CarryNumber, h.WhereIs(deleted), h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.Disposed, null, "files", false));

        // The next owner reads the same input.
        await using var second = await h.RestartAsync();
        (await second.RunToCompletionAsync(second.Due)).FilesRemoved.ShouldBe(1);
    }

    [TestMethod]
    public async Task Run_IsNotEnteredWhileAnotherRunIsInsideItsSteps()
    {
        await using var h = await CreateAsync();

        await h.OpenAsync(adds: 1);

        var gate = h.HoldAt(RepoHousekeepingStep.StatesRead);
        var run = Task.Run(async () => await h.RunAsync(h.Due));

        gate.WaitUntilReached();

        // The entry belongs to the owner and not to the object that makes the run: another one on the same owner is refused as well.
        (await new RepoHousekeeping(h.Owner, h.Time, RepoRemovalRule.Manual).RunStepsAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.RunInProgress);

        gate.Open();
        (await run.WaitAsync(RepoOwnerTestHarness.Timeout)).Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
    }

    // Faults of the journal's files

    [TestMethod]
    public async Task Run_WhoseInputCannotBeRead_EndsAsFailed_WithNothingConsumed_AndItsSessionAlive()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var segment = JournalSegment.GetFile(h.Directory.Directory, 1);
        string aside = segment.PathExport + ".aside";

        // The segment that the cut closed is gone when it is read.
        h.At(RepoHousekeepingStep.WaitingListed, () => File.Move(segment.PathExport, aside));

        var result = await h.RunAsync(h.Due);

        (result.Outcome, result.HasCut, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.Failed, true, null));
        result.Error.ShouldBeOfType<FileNotFoundException>();

        // A reading that did not finish decides nothing. The session is not ended for it: the next run tries again.
        (h.Owner.IsLockHeld, h.WhereIs(deleted)).ShouldBe((true, "files"));

        File.Move(aside, segment.PathExport);

        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.FilesRemoved, h.WhereIs(deleted)).ShouldBe((true, 1, "gone"));
        h.JournalFiles().ShouldBe(["0000000002.carry", "0000000003.log"]);
    }

    [TestMethod]
    public async Task Run_ThatCannotCreateItsSegment_BecauseTheNameIsTaken_Fails_AndTheNextRunListsAgain()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        // Something creates the next number between the run's listing and its create.
        h.At(RepoHousekeepingStep.JournalListed, () => h.WriteSegment(2));

        var result = await h.RunAsync(h.Due);

        (result.Outcome, result.HasCut, h.Owner.IsLockHeld, h.ActiveSegmentNumber).ShouldBe((RepoRunStepsOutcome.Failed, false, true, 1));
        result.Error.ShouldBeAssignableTo<IOException>();

        // A segment numbered above the active one that holds only its header is input like any closed segment.
        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.FilesRemoved, next.CarryNumber, h.ActiveSegmentNumber).ShouldBe((true, 1, 2, 3));
        h.JournalFiles().ShouldBe(["0000000002.carry", "0000000003.log"]);
    }

    [TestMethod]
    public async Task Run_ThatFindsDamageInItsInput_EndsTheSession_ConsumesNothing_AndTheNextSessionStartMakesTheUnfinishedLost()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var session = h.Owner.JournalSession!;

        var open = await h.OpenAsync(adds: 1);
        var staged = await h.StagedAsync(adds: 1);

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        // Content that is no line and is not the end of a file, in a segment of the input.
        File.WriteAllBytes(JournalSegment.GetFile(h.Directory.Directory, 2).PathExport, [.. JournalSegment.Header, .. "garbage\n"u8]);

        var result = await h.RunAsync(h.Due);

        (result.Outcome, result.HasCut, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.Failed, true, null));
        result.Error.ShouldBeOfType<InvalidDataException>();

        // Damage that a run finds ends the session: it can hide a state line of any transaction, and memory would otherwise go on as if the
        // journal said what memory says.
        (session.EndReason, h.Owner.IsLockHeld).ShouldBe((JournalSessionEndReason.DamageFound, false));

        // Nothing was consumed and nothing acted on.
        h.JournalFiles().ShouldBe(["0000000001.log", "0000000002.log", "0000000003.log"]);
        (h.WhereIs(deleted), h.WhereIs(open.File), h.WhereIs(staged.File)).ShouldBe(("files", "files", "files"));
        h.LostFiles().ShouldBeEmpty();

        RepoOwnerTestHarness.DrainNotices(h.Owner).ShouldContain(n => n.Kind == RepoOwnerNoticeKind.DamagedJournalFile && n.JournalFile == JournalFileName.Segment(2));

        // The transactions ended with their session.
        (await h.Journal.StageAsync(open.Transaction)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);

        // The next session start reads the same input with nothing in memory: every transaction that the readable lines leave unfinished is
        // lost, never rolled back, the one that was never staged included.
        await h.Owner.EnsureLockAsync();

        var set = h.Set();

        (set[open.File].Phase, set[staged.File].Phase, set.Count).ShouldBe((JournalFilePhase.Lost, JournalFilePhase.Lost, 2));
        (h.WhereIs(open.File), h.WhereIs(staged.File)).ShouldBe(("files", "files"));

        // The committed transaction stands, and the run after the start writes the lost files.
        var next = await h.RunToCompletionAsync(h.Due);

        (next.Committed, next.FilesRemoved, next.LostFilesWritten, h.WhereIs(deleted)).ShouldBe((1, 1, 2, "gone"));
        h.LostFiles().Count.ShouldBe(2);
        h.Read().Lines.ShouldBeEmpty();
        h.Set().ShouldBeEmpty();
    }
}
