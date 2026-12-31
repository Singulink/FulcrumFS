using FulcrumFS.Journal;

namespace FulcrumFS;

// What a run makes of a deletion that its deletion step could not decide, and of a waiting file whose last line a crash cut short, and on
// which confirmation of ownership it removes a group.
[PrefixTestClass]
public sealed class RepoHousekeepingDeletionTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    [TestMethod]
    public async Task Deletion_OfAGroupThatCannotBeLookedAt_IsCarried_AndNotTakenForOneThatIsGone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.CommittedAsync(adds: 0, file);
        h.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        RepoRunStepsResult result;

        // The access to the directory that holds the group is denied, while the files directory itself reads fine.
        using (JournalTestSupport.DenyAccess(h.GetGroupParent(file)))
            result = await h.RunToCompletionAsync(h.Due);

        // Taken for gone, the deletion would have been finished and consumed, with the group still served and nothing recording that it is
        // deleted. It was released and is not finished, so it is carried.
        (result.UnknownFiles, result.FilesAlreadyGone, result.FilesRemoved, result.DeletionsLeft, result.CarriedDeletions).ShouldBe((1, 0, 0, 1, 1));
        h.WhereIs(file).ShouldBe("files");
        h.ReleasedDeletions().ShouldBe([file]);

        var next = await h.RunToCompletionAsync(h.Due);

        (next.FilesRemoved, next.UnknownFiles, h.WhereIs(file)).ShouldBe((1, 0, "gone"));
        h.ReleasedDeletions().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Deletion_WhileTheFilesDirectoryCannotBeRead_IsCarried_AndNothingIsTakenForDone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        var away = h.Layout.FilesDirectory.ParentDirectory!.CombineDirectory("files-away", PathOptions.None);

        await h.CommittedAsync(adds: 0, file);
        h.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        // The volume stops answering for the files directory while the run is inside its steps: every group looks as if it were not there.
        h.At(RepoHousekeepingStep.InputRead, () => h.Layout.FilesDirectory.MoveTo(away));

        RepoRunStepsResult result;

        try
        {
            result = await h.RunToCompletionAsync(h.Due);
        }
        finally
        {
            away.MoveTo(h.Layout.FilesDirectory);
        }

        // "In neither directory" needs the directories to be readable. The deletion is not taken for done.
        (result.UnknownFiles, result.FilesAlreadyGone, result.CarriedDeletions).ShouldBe((1, 0, 1));
        h.WhereIs(file).ShouldBe("files");
        h.ReleasedDeletions().ShouldBe([file]);

        (await h.RunToCompletionAsync(h.Due)).FilesRemoved.ShouldBe(1);
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    public async Task WaitingFile_WithATornTail_HasItsCompleteLinesCarriedOut_AndIsNotTakenForDamaged()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var (file, cutShort) = (h.CreateFile(), h.CreateFile());
        var name = JournalWaitingFileName.ForRun(h.UtcNow, 7);

        // A line that a crash cut short, and zero bytes after it, which are what a file system can leave for a write that was not flushed.
        byte[] tornLine = RepoHousekeepingTestHarness.RecordContent(JournalLine.Delete(cutShort))[JournalRecordFormat.Header.Length..^10];
        byte[] content = [.. RepoHousekeepingTestHarness.RecordContent(JournalLine.Delete(file)), .. tornLine, .. new byte[100]];

        string waiting = h.WriteWaiting(name, content);
        h.NoteWaitingDays();
        h.Time.Advance(_day);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.DamagedWaitingFiles, result.WaitingFilesRead, result.FilesRemoved, result.LostFilesWritten).ShouldBe((0, 1, 1, 0));
        (h.WhereIs(file), h.WhereIs(cutShort)).ShouldBe(("gone", "files"));
        h.WaitingFiles().ShouldNotContain(waiting);
        h.LostFiles().ShouldBeEmpty();
        RepoOwnerTestHarness.DrainNotices(h.Owner).ShouldAllBe(n => n.Kind == RepoOwnerNoticeKind.SessionStarted);
    }

    [TestMethod]
    public async Task AfterALongWaitForAFilesLock_OwnershipIsConfirmedAgain_BeforeTheGroupIsMoved()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.CommittedAsync(adds: 0, file);
        h.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        var due = h.Due;

        // Something holds the file's lock: an add, or a variant operation at its move-in. The run asks for it right after it has read its input.
        using var inputRead = new ManualResetEventSlim();
        h.At(RepoHousekeepingStep.InputRead, inputRead.Set);
        var held = await h.Owner.FileLocks.LockAsync(file);
        var run = Task.Run(() => h.RunAsync(due));

        inputRead.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        await Task.Delay(300);
        run.IsCompleted.ShouldBeFalse();

        // An hour passes while the run waits, and the volume goes away meanwhile. Nothing else in the instance checks: the application is
        // idle, so its health checks have stopped, and nothing cancels the run.
        h.Time.Advance(TimeSpan.FromHours(1));
        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        held.Dispose();

        var result = await run.WaitAsync(RepoOwnerTestHarness.Timeout);

        // The confirmation that the run made before it asked for the lock is an hour old. It is not what the group is removed on.
        (result.Outcome, result.HasCut, result.FilesRemoved, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.OwnershipLost, true, 0, null));
        (h.WhereIs(file), h.Owner.FileLocks.IsLocked(file), h.Owner.IsLockHeld).ShouldBe(("files", false, false));

        // Nothing was consumed, so the deletion is not lost: the instance that has the lock next carries it out.
        await h.Owner.EnsureLockAsync();

        (await h.RunToCompletionAsync(h.Due)).FilesRemoved.ShouldBe(1);
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AfterAWaitForAFilesLock_TheDeletionIsMadeOnAConfirmationThatIsNoOlderThanAnyOther(bool isLongWait)
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        bool insideDeletions = false;
        int checks = 0;

        await h.CommittedAsync(adds: 0, file);
        h.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        var due = h.Due;

        h.Run.StepHook = (step, _) => insideDeletions = step is RepoHousekeepingStep.InputRead || (insideDeletions && step is not RepoHousekeepingStep.DeletionsCarriedOut);

        // The run asks for the file's lock right after it has read its input.
        using var inputRead = new ManualResetEventSlim();
        h.At(RepoHousekeepingStep.InputRead, inputRead.Set);
        var held = await h.Owner.FileLocks.LockAsync(file);
        var run = Task.Run(() => h.RunAsync(due));

        inputRead.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        await Task.Delay(300);
        run.IsCompleted.ShouldBeFalse();

        // Counted from here: the checks that the run makes for the group once it has had the lock.
        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing && insideDeletions)
                checks++;
        };

        if (isLongWait)
            h.Time.Advance(TimeSpan.FromHours(1));

        held.Dispose();

        var result = await run.WaitAsync(RepoOwnerTestHarness.Timeout);

        (result.Outcome, result.FilesRemoved, h.WhereIs(file)).ShouldBe((RepoRunStepsOutcome.Completed, 1, "gone"));

        // After a wait that outlasted the confirmation, ownership is confirmed again before the group is removed. After one that did not,
        // the confirmation stands, as it does for any group.
        checks.ShouldBe(isLongWait ? 1 : 0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InsideTheDeletions_OwnershipIsConfirmedBeforeEachGroup_UnlessTheLastConfirmationIsLessThanASecondOld(bool eachGroupTakesASecond)
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var files = h.CreateFiles(10);
        bool insideDeletions = false;
        bool anyCheckUnderAFilesLock = false;
        int checks = 0;

        await h.CommittedAsync(adds: 0, files);
        h.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        h.Run.StepHook = (step, _) => insideDeletions = step is RepoHousekeepingStep.InputRead || (insideDeletions && step is not RepoHousekeepingStep.DeletionsCarriedOut);

        h.Owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.Probing || !insideDeletions)
                return;

            checks++;
            anyCheckUnderAFilesLock |= files.Any(h.Owner.FileLocks.IsLocked);
        };

        if (eachGroupTakesASecond)
            h.Run.Deletions.MovedHook = _ => h.Time.Advance(RepoHousekeepingTestHarness.Second);

        var result = await h.RunToCompletionAsync(h.Due);

        result.FilesRemoved.ShouldBe(10);

        // The check that precedes the step stands for all ten while it is fresh. Once each group takes a second, every group after the first
        // has its own. No check is ever made while a file's lock is held.
        checks.ShouldBe(eachGroupTakesASecond ? 10 : 1);
        anyCheckUnderAFilesLock.ShouldBeFalse();
    }
}
