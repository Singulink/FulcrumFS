using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;
using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// Step 7 of a run, the touched groups (the plan's 7.1, 7.3 and 7.5): the touches are listed once, each touched group is tidied under the file's lock
// alone, only the listed touches are removed, and a group that keeps a leftover gets the touch of the group. With a variant operation at each of its
// steps, and with the run stopped, cancelled or no longer the owner inside the step.
[PrefixTestClass]
public sealed class RepoHousekeepingTouchedTests
{
    // Where the step is

    [TestMethod]
    public async Task Run_ThatMakesNoCut_TidiesTheTouchedGroups()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        var steps = h.Housekeeping.RecordSteps();
        var result = await h.RunAsync();
        var touched = result.TouchedGroups;

        result.HasCut.ShouldBeFalse();
        (touched.IsListed, touched.TouchesListed, touched.GroupsTidied, touched.TouchesRemoved).ShouldBe((true, 1, 1, 1));
        steps.ShouldContain(RepoHousekeepingStep.TouchesListed);
        steps[^1].ShouldBe(RepoHousekeepingStep.TouchedGroupsTidied);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_ThatCuts_ListsTheTouchesInItsThirdStep_AndTidiesTheGroupsAfterItsConsumeStep()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        var steps = h.Housekeeping.RecordSteps();
        var touched = (await h.RunWithCutAsync()).TouchedGroups;

        (touched.TouchesListed, touched.GroupsTidied, touched.TouchesRemoved).ShouldBe((1, 1, 1));

        int listed = steps.IndexOf(RepoHousekeepingStep.TouchesListed);

        steps.IndexOf(RepoHousekeepingStep.ClosedSegmentFlushed).ShouldBeLessThan(listed);
        listed.ShouldBeLessThan(steps.IndexOf(RepoHousekeepingStep.Consumed));
        steps.IndexOf(RepoHousekeepingStep.Consumed).ShouldBeLessThan(steps.IndexOf(RepoHousekeepingStep.TouchedGroupTidying));
        steps[^1].ShouldBe(RepoHousekeepingStep.TouchedGroupsTidied);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_WithNoTouches_HasNothingToDo()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.IsListed, touched.TouchesListed, touched.GroupsTidied, touched.TouchesRemoved).ShouldBe((true, 0, 0, 0));
    }

    // The groups that are not there to tidy

    [TestMethod]
    public async Task Run_RemovesTheTouchesOfAGroupThatIsGone_HasTheWholeFileDeleteMarker_OrIsInTheRetainedDirectory()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var (marked, retained) = (h.CreateFile(), h.CreateFile());
        var gone = FileId.CreateSequential();

        h.WriteTouch(gone, "thumb");
        h.WriteTouch(gone);
        h.WriteTouch(marked, "thumb");
        h.WriteTouch(retained, "thumb");

        h.MarkDeleted(marked);
        h.MoveToRetained(retained);

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.GroupsGone, touched.GroupsStuckOrRetained, touched.GroupsTidied, touched.TouchesRemoved).ShouldBe((2, 1, 0, 4));
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_RemovesTheTouchesOfAGroupThatItsDeletionStepLeavesStuck_InThatStep()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.Housekeeping.CommittedAsync(adds: 0, file.Guid);
        h.Housekeeping.Time.Advance(2 * Second);

        var steps = h.Housekeeping.RecordSteps();

        using (h.Housekeeping.HoldGroup(file.Guid))
        {
            var result = await h.Housekeeping.RunToCompletionAsync(h.Housekeeping.Due);

            (result.StuckGroups, result.TouchedGroups.GroupsStuckOrRetained, result.TouchedGroups.TouchesRemoved).ShouldBe((1L, 1, 1));
        }

        steps.IndexOf(RepoHousekeepingStep.TouchRemoving).ShouldBeLessThan(steps.IndexOf(RepoHousekeepingStep.Consumed));
        steps.ShouldNotContain(RepoHousekeepingStep.TouchedGroupTidying);
        h.Touches().ShouldBeEmpty();

        // The group gets no new touch: to a variant operation it is not there.
        await Should.ThrowAsync<RepoFileNotFoundException>(() => h.AddAsync(file, "other"));
        (await h.RetireAsync(file, "thumb")).ShouldBeEmpty();
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_KeepsTheTouchesOfAFileThatATransactionIsStillAdding_UntilTheAddHasFinished()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();

        var open = await h.Housekeeping.OpenAsync(adds: 1);
        var staged = await h.Housekeeping.StagedAsync(adds: 1);

        h.WriteTouch(new FileId(open.File), "thumb");
        h.WriteTouch(new FileId(staged.File), "thumb");

        var first = (await h.RunAsync()).TouchedGroups;

        (first.GroupsBeingAdded, first.TouchesRemoved).ShouldBe((2, 0));
        h.Touches().Count.ShouldBe(2);

        (await h.Housekeeping.Journal.StageAsync(open.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        (await h.Housekeeping.Journal.CommitAsync(open.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Housekeeping.Journal.CommitAsync(staged.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        var second = (await h.RunAsync()).TouchedGroups;

        (second.GroupsBeingAdded, second.GroupsTidied, second.TouchesRemoved).ShouldBe((0, 2, 2));
        h.Touches().ShouldBeEmpty();
    }

    // What the tidy removes, and what it leaves

    [TestMethod]
    public async Task Run_RemovesTheRebaseMarkersOfFormatVersion2_AndTheLeftoversOfARetirement()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "big.txt", "big");
        h.WriteEntry(file, "big.del");
        h.WriteEntry(file, "big.small.rebase");
        h.WriteEntry(file, "big.$main.txt.alias");
        h.WriteEntry(file, "thumb.txt", "thumb");
        h.WriteEntry(file, "notes.md.bak");
        h.WriteTouch(file);

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.LeftoversRemoved, touched.LeftoversLeft, touched.TouchesRemoved).ShouldBe((4, 0, 1));
        h.Entries(file).ShouldBe(["$main.txt", "notes.md.bak", "thumb.txt"]);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_KeepsTheDeleteMarkerOfAVariant_WhileAnEntryOfItIsStillListedAfterItsRemoval()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "thumb.txt", "thumb");
        h.WriteEntry(file, "thumb.del");
        h.WriteTouch(file, "thumb");

        // What a file system does that keeps the name of a deleted file while a reader has it open: the removal succeeds, and the variant still has an
        // entry in the next listing, which is a leftover that is left.
        h.Owner.LeftoverRemovingHook = (_, name) =>
        {
            if (name is "thumb.txt")
                h.WriteEntry(file, "thumb.png", "held");
        };

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.LeftoversRemoved, touched.LeftoversLeft, touched.GroupsLeftForNextRun).ShouldBe((1, 1, 1));
        h.Entries(file).ShouldBe(["$main.txt", "thumb.del", "thumb.png"]);
        h.ReadVariant(file, "thumb").ShouldBeNull();
        h.Touches().ShouldBe([TouchName(file)]);
    }

    [TestMethod]
    public async Task Run_WritesTheTouchOfAGroupThatKeepsALeftover_BeforeItRemovesTheListedTouches()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        using (h.HoldLeftover(file, "thumb.txt"))
        {
            await h.RetireAsync(file, "thumb");

            List<string>? atTheRemoval = null;
            h.Housekeeping.At(RepoHousekeepingStep.TouchRemoving, () => atTheRemoval = h.Touches());

            await h.RunAsync();

            // The group is never without a touch while it holds a leftover.
            atTheRemoval.ShouldBe([TouchName(file), TouchName(file, "thumb")]);
            h.Touches().ShouldBe([TouchName(file)]);
        }
    }

    [TestMethod]
    public async Task Run_LeavesWhatIsNotATouch_InTheTouchedDirectory()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        File.WriteAllText(h.Layout.Touched.Directory.CombineFile("not a touch", PathOptions.None).PathExport, string.Empty);
        h.WriteTouch(file, "thumb");

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesListed, touched.ForeignEntries, touched.TouchesRemoved).ShouldBe((1, 1, 1));
        h.Touches().ShouldBe(["not a touch"]);
    }

    [TestMethod]
    public async Task Run_WithoutATouchedDirectory_ReportsIt_AndMakesItsOtherSteps()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();

        h.Layout.Touched.Directory.Delete();

        var touched = (await h.RunWithCutAsync()).TouchedGroups;

        (touched.IsListed, touched.ListingError is not null, touched.GroupsTidied).ShouldBe((false, true, 0));
    }

    [TestMethod]
    public async Task Run_ThatCannotRemoveATouch_LeavesItForTheNextRun()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        h.Housekeeping.At(RepoHousekeepingStep.TouchRemoving, () => throw new IOException("Something holds the touch open."));

        var first = (await h.RunAsync()).TouchedGroups;

        (first.GroupsTidied, first.TouchesRemoved, first.TouchesNotRemoved).ShouldBe((1, 0, 1));
        h.Touches().ShouldBe([TouchName(file, "thumb")]);

        (await h.RunAsync()).TouchedGroups.TouchesRemoved.ShouldBe(1);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_ThatCannotLookAtAGroup_LeavesItsTouches()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        h.Housekeeping.At(RepoHousekeepingStep.TouchedGroupTidying, () => throw new IOException("The group cannot be listed."));

        (await h.RunAsync()).TouchedGroups.GroupsNotReached.ShouldBe(1);
        h.Touches().ShouldBe([TouchName(file, "thumb")]);
    }

    // A variant operation that meets the run

    [TestMethod]
    [DataRow(nameof(RepoVariantStep.AddPipelinesCompleted), true)]
    [DataRow(nameof(RepoVariantStep.AddFileLocked), false)]
    [DataRow(nameof(RepoVariantStep.AddTouched), false)]
    [DataRow(nameof(RepoVariantStep.AddMovedIn), false)]
    [DataRow(nameof(RepoVariantStep.RetirementFileLocked), false)]
    [DataRow(nameof(RepoVariantStep.RetirementTouched), false)]
    [DataRow(nameof(RepoVariantStep.RetirementMarked), false)]
    public async Task Run_ThatMeetsAVariantOperationAtAStep_TidiesTheGroupOnlyOutsideTheFilesLock(string stepName, bool isReached)
    {
        var step = Enum.Parse<RepoVariantStep>(stepName);
        bool isAdd = step <= RepoVariantStep.AddMovedIn;

        await using var h = await RepoVariantsTestHarness.CreateAsync(new RepoHousekeepingOptions { FileLockWait = TimeSpan.FromMilliseconds(200) });
        var file = h.CreateFile();

        // An earlier add left its touch, so that the run lists the group.
        await h.AddAsync(file, "earlier");

        if (!isAdd)
            await h.AddAsync(file, "thumb");

        RepoTouchedGroupsResult? met = null;
        h.At(step, () => met = h.RunAsync().GetAwaiter().GetResult().TouchedGroups);

        if (isAdd)
            await h.AddAsync(file, "thumb");
        else
            (await h.RetireAsync(file, "thumb")).ShouldBe(["thumb"]);

        met.ShouldNotBeNull();

        if (isReached)
        {
            // The pipeline holds no file's lock: the run tidied the group and removed the touch it listed. The add's touch came after.
            (met.GroupsTidied, met.GroupsNotReached, met.TouchesRemoved).ShouldBe((1, 0, 1));
            h.Touches().ShouldBe([TouchName(file, "thumb")]);
        }
        else
        {
            // The operation held the file's lock longer than the run waits: the group and every touch of it are left for the next run.
            (met.GroupsTidied, met.GroupsNotReached, met.TouchesRemoved).ShouldBe((0, 1, 0));
            h.Touches().ShouldBe([TouchName(file, "earlier"), TouchName(file, "thumb")]);
        }

        var next = (await h.RunAsync()).TouchedGroups;

        (next.GroupsTidied, next.LeftoversLeft).ShouldBe((1, 0));
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(isAdd ? ["$main.txt", "earlier.txt", "thumb.txt"] : ["$main.txt", "earlier.txt"]);
    }

    [TestMethod]
    public async Task Run_ThatWaitsForTheFilesLockOfAnAdd_TidiesTheGroupAfterTheChange_AndRemovesTheAddsTouch()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        // The add has written its touch and holds the file's lock. The run lists the touch and waits for the lock.
        var gate = h.HoldAt(RepoVariantStep.AddTouched);
        var add = Task.Run(() => h.AddAsync(file, "thumb"));

        gate.WaitUntilReached();

        var listed = new ManualResetEventSlim();
        h.Housekeeping.At(RepoHousekeepingStep.TouchesListed, listed.Set);

        var run = Task.Run(() => h.RunAsync());

        listed.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        await Task.Delay(50);
        run.IsCompleted.ShouldBeFalse();

        gate.Open();

        await add.WaitAsync(RepoOwnerTestHarness.Timeout);
        var touched = (await run.WaitAsync(RepoOwnerTestHarness.Timeout)).TouchedGroups;

        (touched.GroupsTidied, touched.TouchesRemoved).ShouldBe((1, 1));
        h.Touches().ShouldBeEmpty();
        h.ReadVariant(file, "thumb").ShouldBe("thumb");
    }

    [TestMethod]
    public async Task Operation_ThatWaitsForTheFilesLockOfTheRunsTidy_WritesItsTouchAfterTheListing_WhichTheRunLeavesForTheNextRun()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");

        // The run holds the file's lock in the tidy of the group.
        var gate = h.Housekeeping.HoldAt(RepoHousekeepingStep.TouchedGroupTidying);
        var run = Task.Run(() => h.RunAsync());

        gate.WaitUntilReached();

        var retire = Task.Run(() => h.RetireAsync(file, "thumb"));
        var add = Task.Run(() => h.AddAsync(file, "other"));

        await Task.Delay(50);
        (retire.IsCompleted, add.IsCompleted).ShouldBe((false, false));

        gate.Open();

        (await run.WaitAsync(RepoOwnerTestHarness.Timeout)).TouchedGroups.TouchesRemoved.ShouldBe(1);
        (await retire.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(["thumb"]);
        await add.WaitAsync(RepoOwnerTestHarness.Timeout);

        // The listed touch of "thumb" went before the retirement wrote it again.
        h.Touches().ShouldBe([TouchName(file, "other"), TouchName(file, "thumb")]);

        (await h.RunAsync()).TouchedGroups.TouchesRemoved.ShouldBe(2);
        h.Entries(file).ShouldBe(["$main.txt", "other.txt"]);
    }

    [TestMethod]
    public async Task Run_LeavesATouchThatIsWrittenAfterItsListing_ForTheNextRun()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var (listed, late) = (h.CreateFile(), h.CreateFile());

        await h.AddAsync(listed, "first");

        var gate = h.Housekeeping.HoldAt(RepoHousekeepingStep.TouchesListed);
        var run = Task.Run(() => h.RunWithCutAsync());

        gate.WaitUntilReached();

        // One touch on a group that the run lists, and one on a group that it does not.
        await h.AddAsync(listed, "second");
        await h.AddAsync(late, "thumb");

        gate.Open();

        var touched = (await run.WaitAsync(RepoOwnerTestHarness.Timeout)).TouchedGroups;

        (touched.TouchesListed, touched.GroupsTidied, touched.TouchesRemoved).ShouldBe((1, 1, 1));
        h.Touches().ShouldBe(new[] { TouchName(listed, "second"), TouchName(late, "thumb") }.Order(StringComparer.Ordinal));

        (await h.RunAsync()).TouchedGroups.TouchesRemoved.ShouldBe(2);
        h.Touches().ShouldBeEmpty();
    }

    // A run that stops inside the step

    [TestMethod]
    public async Task Run_CanceledInsideTheStep_EndsAsCanceled_AndTheNextRunTidiesTheGroupsItDidNotReach()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var files = new[] { h.CreateFile(), h.CreateFile() };
        using var cancellation = new CancellationTokenSource();

        foreach (var file in files)
            await h.AddAsync(file, "thumb");

        h.Housekeeping.At(RepoHousekeepingStep.TouchRemoving, cancellation.Cancel);

        var result = await h.Housekeeping.RunAsync(RepoRunCutOff.None, cancellation.Token);

        (result.Outcome, result.TouchedGroups.GroupsTidied, result.TouchedGroups.TouchesRemoved).ShouldBe((RepoRunStepsOutcome.Canceled, 1, 1));
        h.Touches().Count.ShouldBe(1);

        (await h.RunAsync()).TouchedGroups.TouchesRemoved.ShouldBe(1);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_WhoseOwnershipCheckFailsBeforeTheStep_OrBetweenTwoGroups_StopsThere_AndLeavesTheTouches()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var files = new[] { h.CreateFile(), h.CreateFile() };

        foreach (var file in files)
            await h.AddAsync(file, "thumb");

        // Before the step: the volume is gone when the run asks after its listing.
        h.Housekeeping.At(RepoHousekeepingStep.TouchesListed, () => RepoOwnerTestHarness.FailNextProbe(h.Owner));

        var before = await h.Housekeeping.RunAsync(RepoRunCutOff.None);

        (before.Outcome, before.TouchedGroups.TouchesRemoved, h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 0, false));
        h.Touches().Count.ShouldBe(2);

        // Between two groups: the first took long, and the volume is gone when the run asks again before the second.
        await h.Owner.EnsureLockAsync();
        h.Housekeeping.At(RepoHousekeepingStep.TouchRemoving, () =>
        {
            h.Housekeeping.Time.Advance(Second);
            RepoOwnerTestHarness.FailNextProbe(h.Owner);
        });

        var between = await h.Housekeeping.RunAsync(RepoRunCutOff.None);

        (between.Outcome, between.TouchedGroups.TouchesRemoved, h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.OwnershipLost, 1, false));
        h.Touches().Count.ShouldBe(1);

        await h.Owner.EnsureLockAsync();
        (await h.RunAsync()).TouchedGroups.TouchesRemoved.ShouldBe(1);
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_ThatTheDisposeOfTheOwnerStopsInsideTheStep_EndsAsDisposed()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var files = new[] { h.CreateFile(), h.CreateFile() };

        foreach (var file in files)
            await h.AddAsync(file, "thumb");

        var gate = h.Housekeeping.HoldAt(RepoHousekeepingStep.TouchedGroupTidying);
        var run = Task.Run(() => h.Housekeeping.RunAsync(RepoRunCutOff.None));

        gate.WaitUntilReached();

        var dispose = h.Owner.DisposeAsync().AsTask();

        await Task.Delay(50);
        dispose.IsCompleted.ShouldBeFalse();

        gate.Open();

        var result = await run.WaitAsync(RepoOwnerTestHarness.Timeout);
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        (result.Outcome, result.TouchedGroups.GroupsTidied).ShouldBe((RepoRunStepsOutcome.Disposed, 1));
        h.Touches().Count.ShouldBe(1);
    }
}
