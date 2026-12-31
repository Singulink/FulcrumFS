using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The contract of a run over its steps (the plan's 7.8): the call and the scheduled run, how calls overlap and join, whose token cancels
// what, the outcomes, the result with what the instance counts in memory, the last run, and the hand-off to the event that reports a run.
// The steps themselves are tested through RunStepsAsync in the other RepoHousekeeping test classes.
[PrefixTestClass]
public sealed class RepoHousekeepingContractTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;

    // The call and its result

    [TestMethod]
    public async Task Call_MakesARun_WhoseResultIsHandedToTheEvent_KeptAsTheLastRun_AndReturned()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var deleted = h.CreateFile();

        h.Run.LastRun.ShouldBeNull();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var startedAt = h.Time.GetUtcNow();
        var cutOff = h.Due;

        // The steps take three seconds by the monotonic clock.
        h.At(RepoHousekeepingStep.CheckedAndFinished, () => h.Time.Advance(3 * Second));

        var result = await CallAsync(h, cutOff);

        (result.Outcome, result.Trigger, result.StartedAt, result.Duration, result.Failure)
            .ShouldBe((FileRepoRunOutcome.Completed, FileRepoRunTrigger.Called, startedAt, 3 * Second, null));
        (result.RepositoryId, result.HasBackupPolicy, result.ConsecutiveFailures).ShouldBe((h.Owner.RepositoryId, false, 0));
        (result.CutOff, result.FilesRemoved, result.StuckFileCount, result.OldestStuckRuns).ShouldBe((cutOff, 1, 0, 0));
        (result.UnconsumedJournalLength, result.DeletionDaysWaiting, result.OldestDeletionDayWaiting, result.UnreadableInputFile)
            .ShouldBe((0, 0, null, null));
        (result.LateCommitsFailed, result.ClassifierFailureCount, result.LastClassifierFailure).ShouldBe((0, 0, null));
        result.Steps.ShouldNotBeNull().HasEntered.ShouldBeTrue();

        // A run that left nothing makes no run due, a called run takes no place of the scheduler, and no resolver is set yet.
        (result.ResolutionSkipped, result.NextRunDue, result.Overran, result.EventHandlerExceptions.Count)
            .ShouldBe((ResolutionSkipReason.NoResolver, null, false, 0));

        h.Run.LastRun.ShouldBeSameAs(result);
        reports.Results.ShouldBe([result]);
        h.WhereIs(deleted).ShouldBe("gone");
    }

    [TestMethod]
    public async Task Call_ThatCannotTakeTheLock_EndsAsUnavailable_AndTheCountOfRunsThatDidNotCompleteGoesOnUntilOneCompletes()
    {
        await using var h = await CreateAsync();
        await using var other = h.Owners.NewOwner(accessWait: TimeSpan.FromSeconds(1));
        var run = new RepoHousekeeping(other, h.Time);
        var reports = new Reports(other);

        // The first owner holds the lock: an unreachable repository is an outcome, not an exception.
        var first = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (first.Outcome, first.Steps, first.ConsecutiveFailures, first.RepositoryId, other.IsLockHeld)
            .ShouldBe((FileRepoRunOutcome.Unavailable, null, 1, Guid.Empty, false));
        first.Failure.ShouldBeOfType<TimeoutException>().InnerException.ShouldBeAssignableTo<IOException>();
        (first.Duration, first.CutOff).ShouldBe((TimeSpan.Zero, RepoRunCutOff.None));

        var second = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (second.Outcome, second.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Unavailable, 2));

        // Once the lock can be had, a run that completes starts the count again. The short access wait is for the takes that fail. This one succeeds, and on
        // a loaded machine it can take longer than that, so it is made first with the usual wait. A call that takes the lock itself is tested below.
        await h.Owner.DisposeAsync();
        (await other.TryEnsureLockAsync(Timeout)).Status.ShouldBe(RepoLockStatus.Held);

        var third = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (third.Outcome, third.ConsecutiveFailures, third.RepositoryId, other.IsLockHeld)
            .ShouldBe((FileRepoRunOutcome.Completed, 0, h.Owner.RepositoryId, true));
        reports.Results.ShouldBe([first, second, third]);
        run.LastRun.ShouldBeSameAs(third);
    }

    [TestMethod]
    public async Task Run_ThatThrowsWhatItDoesNotExpect_EndsAsFailed_AndTheNextCallMakesItsRun()
    {
        await using var h = await CreateAsync();

        h.CrashAt(RepoHousekeepingStep.CheckedAndFinished);

        var result = await CallAsync(h, RepoRunCutOff.None);

        (result.Outcome, result.Steps, result.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Failed, null, 1));
        result.Failure.ShouldBeOfType<SimulatedCrashException>();

        h.Run.StepHook = null;
        (await CallAsync(h, RepoRunCutOff.None)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    [TestMethod]
    public async Task Run_WhoseInputCannotBeRead_EndsAsFailed_NamesTheFile_AndLeavesItsSessionAlive()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var segment = JournalSegment.GetFile(h.Directory.Directory, 1);
        string aside = segment.PathExport + ".aside";

        // The segment that the cut closed is gone when it is read.
        h.At(RepoHousekeepingStep.WaitingListed, () => File.Move(segment.PathExport, aside));

        var result = await CallAsync(h, h.Due);

        (result.Outcome, result.UnreadableInputFile, result.ConsecutiveFailures, h.Owner.IsLockHeld, h.WhereIs(deleted))
            .ShouldBe((FileRepoRunOutcome.Failed, "journal/0000000001.log", 1, true, "files"));
        result.Failure.ShouldBeOfType<FileNotFoundException>();

        File.Move(aside, segment.PathExport);

        var next = await CallAsync(h, h.Due);

        (next.Outcome, next.FilesRemoved, next.UnreadableInputFile, next.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Completed, 1, null, 0));
    }

    [TestMethod]
    public async Task Run_WhoseInputCannotBeRead_BecauseTheVolumeHasGone_EndsAsOwnershipLost_AndNamesNoFile()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var segment = JournalSegment.GetFile(h.Directory.Directory, 1);
        string aside = segment.PathExport + ".aside";

        // The segment that the cut closed is gone when it is read, and so is the lock: a health check has found the volume gone.
        h.At(RepoHousekeepingStep.WaitingListed, () =>
        {
            File.Move(segment.PathExport, aside);
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        });

        var result = await CallAsync(h, h.Due);

        (result.Outcome, result.UnreadableInputFile, result.ConsecutiveFailures, h.Owner.IsLockHeld, h.WhereIs(deleted))
            .ShouldBe((FileRepoRunOutcome.OwnershipLost, null, 1, false, "files"));

        File.Move(aside, segment.PathExport);
        h.Run.StepHook = null;

        var next = await CallAsync(h, h.Due);

        (next.Outcome, next.FilesRemoved, next.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
    }

    // Overlap

    [TestMethod]
    public async Task Call_WhileARunHasTheTurn_WaitsForIt_AndThenMakesItsOwn()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var gate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);

        var first = h.Run.RunAsync(RepoRunCutOff.None);
        gate.WaitUntilReached();

        var second = h.Run.RunAsync(h.Due);

        await Task.Delay(50);
        second.IsCompleted.ShouldBeFalse();

        gate.Open();

        var (firstResult, secondResult) = (await first.WaitAsync(Timeout), await second.WaitAsync(Timeout));

        (firstResult.Outcome, secondResult.Outcome).ShouldBe((FileRepoRunOutcome.Completed, FileRepoRunOutcome.Completed));
        reports.Results.ShouldBe([firstResult, secondResult], ignoreOrder: true);
        h.Run.LastRun.ShouldBeSameAs(secondResult);
    }

    [TestMethod]
    public async Task Calls_ThatComeWhileARunHasTheTurn_JoinAWaitingCallWithTheSameCutOff_AndTakeTurnsInTheOrderTheyWereCalled()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var steps = h.RecordSteps();
        var gate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);

        var first = h.Run.RunAsync(RepoRunCutOff.None);
        gate.WaitUntilReached();

        // The run that has the turn is never joined: a call with its cut-off waits for a run of its own.
        var second = h.Run.RunAsync(h.Due);
        var third = h.Run.RunAsync(h.Due);
        var fourth = h.Run.RunAsync(RepoRunCutOff.None);

        gate.Open();

        var results = await Task.WhenAll(first, second, third, fourth).WaitAsync(Timeout);

        results[2].ShouldBeSameAs(results[1]);
        reports.Results.ShouldBe([results[0], results[1], results[3]], ignoreOrder: true);
        results.ShouldAllBe(result => result.Outcome == FileRepoRunOutcome.Completed);
        steps.Count(step => step == RepoHousekeepingStep.CheckedAndFinished).ShouldBe(3);
        (results[1].CutOff, results[3].CutOff).ShouldBe((h.Due, RepoRunCutOff.None));
    }

    [TestMethod]
    public async Task Call_ThatIsMadeWhileARunEnteredWithoutATurnIsInsideItsSteps_WaitsForThatRun()
    {
        await using var h = await CreateAsync();
        var gate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);

        // The steps alone, as their tests make them, take no turn.
        var steps = Task.Run(async () => await h.RunAsync(RepoRunCutOff.None));
        gate.WaitUntilReached();

        var call = h.Run.RunAsync(RepoRunCutOff.None);

        await Task.Delay(50);
        call.IsCompleted.ShouldBeFalse();

        gate.Open();

        (await steps.WaitAsync(Timeout)).Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
        (await call.WaitAsync(Timeout)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    [TestMethod]
    public async Task ScheduledRun_StartsNothingWhileARunHasTheTurn_AndACallWaitsForAScheduledRunThatHasIt()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var gate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);

        var call = h.Run.RunAsync(RepoRunCutOff.None);
        gate.WaitUntilReached();

        (await h.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldBeNull();

        gate.Open();
        var called = await call.WaitAsync(Timeout);

        // A scheduled run that has the turn.
        var secondGate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);
        var scheduled = Task.Run(async () => await h.Run.TryRunScheduledAsync());

        secondGate.WaitUntilReached();

        var waiting = h.Run.RunAsync(RepoRunCutOff.None);

        await Task.Delay(50);
        waiting.IsCompleted.ShouldBeFalse();

        secondGate.Open();

        var scheduledResult = (await scheduled.WaitAsync(Timeout)).ShouldNotBeNull();
        var waitingResult = await waiting.WaitAsync(Timeout);

        (scheduledResult.Trigger, scheduledResult.Outcome, waitingResult.Outcome)
            .ShouldBe((FileRepoRunTrigger.Scheduled, FileRepoRunOutcome.Completed, FileRepoRunOutcome.Completed));
        reports.Results.ShouldBe([called, scheduledResult, waitingResult], ignoreOrder: true);
    }

    [TestMethod]
    public async Task ScheduledRun_OnAnInstanceThatDoesNotHoldTheLock_EndsAsNotOwner_TakesNothing_AndIsKeptAsTheLastRun()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        var result = (await h.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldNotBeNull();

        (result.Outcome, result.Trigger, result.ConsecutiveFailures, h.Owner.IsLockHeld)
            .ShouldBe((FileRepoRunOutcome.NotOwner, FileRepoRunTrigger.Scheduled, 0, false));
        (result.Steps.ShouldNotBeNull().HasEntered, result.Duration).ShouldBe((false, TimeSpan.Zero));
        result.UnconsumedJournalLength.ShouldNotBeNull();
        h.Run.LastRun.ShouldBeSameAs(result);
        reports.Results.ShouldBe([result]);

        // An instance that has never had a session has no journal to measure.
        await using var other = h.Owners.NewOwner();
        var never = (await new RepoHousekeeping(other, h.Time).TryRunScheduledAsync().WaitAsync(Timeout)).ShouldNotBeNull();

        (never.Outcome, never.UnconsumedJournalLength, never.RepositoryId).ShouldBe((FileRepoRunOutcome.NotOwner, null, Guid.Empty));
    }

    [TestMethod]
    public async Task Run_ThatDoesNotEnterItsSteps_OnAnInstanceWithAResolver_DidNotReachTheResolution_AndWithoutOne_HasNoResolver()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: new TestFileResolver());

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        var result = (await h.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldNotBeNull();

        // Not None, which says that the run resolved something.
        (result.Outcome, result.Steps.ShouldNotBeNull().HasEntered, result.ResolutionSkipped)
            .ShouldBe((FileRepoRunOutcome.NotOwner, false, ResolutionSkipReason.NotReached));

        await using var without = await CreateAsync();

        RepoOwnerTestHarness.FailHealthCheck(without.Owner);

        var none = (await without.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldNotBeNull();

        (none.Outcome, none.ResolutionSkipped).ShouldBe((FileRepoRunOutcome.NotOwner, ResolutionSkipReason.NoResolver));
    }

    [TestMethod]
    public async Task ScheduledRun_OnADisposedInstance_HasNoResult_AndLeavesTheLastRunAsItWas()
    {
        var h = await CreateAsync();
        var reports = new Reports(h.Owner);

        var last = await CallAsync(h, RepoRunCutOff.None);

        await h.Owner.DisposeAsync();

        (await h.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldBeNull();

        h.Run.LastRun.ShouldBeSameAs(last);
        reports.Results.ShouldBe([last]);
    }

    // Cancellation

    [TestMethod]
    public async Task Run_WhoseOnlyCallerLeavesBetweenTwoSteps_EndsAsCanceled_WithAResult_TheEvent_AndTheLastRun()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var deleted = h.CreateFile();
        using var cancellation = new CancellationTokenSource();
        Task<FileRepoRunResult>? call = null;

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        long closed = LineLength(h, 1);

        // The caller leaves after the run's cut. The run goes on to its next step once the caller's wait has ended, and sees there that no
        // caller is left.
        h.At(RepoHousekeepingStep.Cut, () =>
        {
            cancellation.Cancel();
            SpinWait.SpinUntil(() => call is { IsCompleted: true }, Timeout).ShouldBeTrue();
        });

        call = h.Run.RunAsync(h.Due, cancellation.Token);

        await Should.ThrowAsync<OperationCanceledException>(call.WaitAsync(Timeout));
        await reports.WaitForAsync(1);

        var result = reports.Results.ShouldHaveSingleItem();

        (result.Outcome, result.Failure, result.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Canceled, null, 1));
        result.Steps.ShouldNotBeNull().HasCut.ShouldBeTrue();
        h.Run.LastRun.ShouldBeSameAs(result);

        // The run consumed nothing: the segment that its cut closed is still input.
        (result.UnconsumedJournalLength, h.WhereIs(deleted), h.Owner.IsLockHeld).ShouldBe((closed, "files", true));

        // An operation after the cut appends to the new segment, which no run has consumed either.
        await h.CommittedAsync(adds: 1);
        h.Journal.GetRunWork([]).UnconsumedLength.ShouldBe(closed + LineLength(h, 2));

        var next = await CallAsync(h, h.Due);

        (next.Outcome, next.FilesRemoved, next.ConsecutiveFailures, next.UnconsumedJournalLength).ShouldBe((FileRepoRunOutcome.Completed, 1, 0, 0));
    }

    [TestMethod]
    public async Task Call_ThatLeavesBeforeItsRunsTurn_DropsTheRun_WhichHasNoResult()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var steps = h.RecordSteps();
        var gate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);
        using var cancellation = new CancellationTokenSource();

        var first = h.Run.RunAsync(RepoRunCutOff.None);
        gate.WaitUntilReached();

        var leaving = h.Run.RunAsync(h.Due, cancellation.Token);

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(leaving.WaitAsync(Timeout));

        gate.Open();

        var result = await first.WaitAsync(Timeout);

        // Wait for any turn that would follow: a call made now takes the turn after it.
        (await CallAsync(h, RepoRunCutOff.None)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        reports.Results.Count.ShouldBe(2);
        reports.Results[0].ShouldBeSameAs(result);
        steps.Count(step => step == RepoHousekeepingStep.CheckedAndFinished).ShouldBe(2);
    }

    [TestMethod]
    public async Task JoinedCalls_OfWhichOneLeavesWhileTheirRunIsInsideItsSteps_TheRunGoesOnForTheOther()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var deleted = h.CreateFile();
        using var cancellation = new CancellationTokenSource();
        var (firstGate, secondGate) = (new RepoOwnerTestHarness.Gate(), new RepoOwnerTestHarness.Gate());
        int entered = 0;

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished)
                (Interlocked.Increment(ref entered) is 1 ? firstGate : secondGate).Enter();
        };

        // A run that has the turn, and two calls with the same cut-off that wait for theirs, which join.
        var first = h.Run.RunAsync(RepoRunCutOff.None);
        firstGate.WaitUntilReached();

        var leaving = h.Run.RunAsync(h.Due, cancellation.Token);
        var staying = h.Run.RunAsync(h.Due);

        firstGate.Open();
        (await first.WaitAsync(Timeout)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        // One of them leaves while their run is inside its steps. The other's run is not cancelled.
        secondGate.WaitUntilReached();

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(leaving.WaitAsync(Timeout));

        secondGate.Open();

        var result = await staying.WaitAsync(Timeout);

        (result.Outcome, result.FilesRemoved, h.WhereIs(deleted)).ShouldBe((FileRepoRunOutcome.Completed, 1, "gone"));
        reports.Results.Count.ShouldBe(2);
    }

    [TestMethod]
    public async Task JoinedCalls_ThatAllLeaveWhileTheirRunIsInsideItsSteps_CancelTheRun()
    {
        await using var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var deleted = h.CreateFile();
        var gate = new RepoOwnerTestHarness.Gate();
        using var firstLeaves = new CancellationTokenSource();
        using var secondLeaves = new CancellationTokenSource();
        Task<FileRepoRunResult>[] calls = [];
        int entered = 0;
        int cuts = 0;

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        // The first run is held at its first step. In the run of the joined calls the last caller leaves after the cut, and the run goes on
        // only once that caller's wait has ended.
        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished && Interlocked.Increment(ref entered) is 1)
                gate.Enter();

            if (step is RepoHousekeepingStep.Cut && Interlocked.Increment(ref cuts) is 2)
            {
                secondLeaves.Cancel();
                SpinWait.SpinUntil(() => calls is [_, _, { IsCompleted: true }], Timeout).ShouldBeTrue();
            }
        };

        var first = h.Run.RunAsync(RepoRunCutOff.None);
        gate.WaitUntilReached();

        calls = [first, h.Run.RunAsync(h.Due, firstLeaves.Token), h.Run.RunAsync(h.Due, secondLeaves.Token)];

        // One leaves before the turn comes: the run is not dropped for it.
        await firstLeaves.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(calls[1].WaitAsync(Timeout));

        gate.Open();

        await Should.ThrowAsync<OperationCanceledException>(calls[2].WaitAsync(Timeout));
        await reports.WaitForAsync(2);

        var canceled = reports.Results.Single(result => result.Outcome is not FileRepoRunOutcome.Completed);

        (canceled.Outcome, canceled.Steps!.HasCut, h.WhereIs(deleted)).ShouldBe((FileRepoRunOutcome.Canceled, true, "files"));
        h.Run.LastRun.ShouldBeSameAs(canceled);
    }

    // Dispose

    [TestMethod]
    public async Task Dispose_WhileARunIsInsideItsSteps_GivesItsCallersTheDisposedResult_AndACallThatWaitsForItsTurnTheException()
    {
        var h = await CreateAsync();
        var reports = new Reports(h.Owner);
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        var gate = h.HoldAt(RepoHousekeepingStep.InputRead);
        var first = h.Run.RunAsync(h.Due);

        gate.WaitUntilReached();

        var waiting = h.Run.RunAsync(RepoRunCutOff.None);
        var dispose = h.Owner.DisposeAsync().AsTask();

        gate.Open();

        var result = await first.WaitAsync(Timeout);
        await dispose.WaitAsync(Timeout);

        (result.Outcome, result.ConsecutiveFailures, h.WhereIs(deleted)).ShouldBe((FileRepoRunOutcome.Disposed, 0, "files"));
        await Should.ThrowAsync<ObjectDisposedException>(waiting.WaitAsync(Timeout));

        // A call after the dispose throws at once.
        await Should.ThrowAsync<ObjectDisposedException>(h.Run.RunAsync(RepoRunCutOff.None));

        h.Run.LastRun.ShouldBeSameAs(result);
        reports.Results.ShouldBe([result]);
    }

    // The event

    [TestMethod]
    public async Task Event_IsRaisedOnceTheRunHasGivenUpItsExclusion_AndACallFromItsHandlerIsAnOrdinaryOne()
    {
        await using var h = await CreateAsync();
        var seen = new List<(FileRepoRunResult Result, RepoRunEntry Entry, bool IsLastRun)>();
        FileRepoRunResult? nested = null;
        int handled = 0;

        h.Owner.Events.HousekeepingRunCompleted = result =>
        {
            var entry = h.Owner.TryEnterRun(out var run);
            run?.Dispose();

            lock (seen)
                seen.Add((result, entry, ReferenceEquals(h.Run.LastRun, result)));

            // A call from the handler makes a run of its own, and does not wait for this handler.
            if (Interlocked.Increment(ref handled) is 1)
                nested = h.Run.RunAsync(h.Due).WaitAsync(Timeout).GetAwaiter().GetResult();
        };

        var result = await CallAsync(h, RepoRunCutOff.None);

        // The nested run was made and reported from inside the handler, before the caller of the first was given its result.
        nested.ShouldNotBeNull().Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        seen.ShouldBe([(result, RepoRunEntry.Entered, true), (nested, RepoRunEntry.Entered, true)]);
        h.Run.LastRun.ShouldBeSameAs(nested);
    }

    [TestMethod]
    public async Task Event_WhoseHandlerDisposesTheInstance_DoesNotWaitForItself_AndTheCallerGetsTheResult()
    {
        await using var h = await CreateAsync();

        h.Owner.Events.HousekeepingRunCompleted = _ => h.Owner.DisposeAsync().AsTask().Wait(Timeout).ShouldBeTrue();

        var result = await CallAsync(h, RepoRunCutOff.None);

        (result.Outcome, h.Owner.IsDisposed).ShouldBe((FileRepoRunOutcome.Completed, true));
    }

    // What the instance counts

    [TestMethod]
    public async Task Result_CountsTheRunsTheOldestStuckGroupHasBeenStuck_AcrossRunsAndSessions_AndAfreshAfterARestart()
    {
        await using var h = await CreateAsync();
        var (older, newer) = (h.CreateFile(), h.CreateFile());
        var held = HoldGroups(h.Owner, older, newer);

        await h.CommittedAsync(adds: 0, older);
        h.Time.Advance(2 * Second);

        var first = await CallAsync(h, h.Due);

        (first.StuckFileCount, first.OldestStuckRuns).ShouldBe((1, 1));

        await h.CommittedAsync(adds: 0, newer);
        h.Time.Advance(2 * Second);

        var second = await CallAsync(h, h.Due);

        (second.StuckFileCount, second.OldestStuckRuns).ShouldBe((2, 2));

        // The older group can be moved now. The newer one has been stuck for two runs.
        held.Remove(older);

        var third = await CallAsync(h, RepoRunCutOff.None);

        (third.FilesRemoved, third.StuckFileCount, third.OldestStuckRuns, h.WhereIs(older)).ShouldBe((1, 1, 2, "gone"));

        // A run that stops inside its deletions changes nothing.
        h.Owner.Groups.MovingHook = _ => throw new SimulatedCrashException();
        var crashed = await CallAsync(h, RepoRunCutOff.None);
        HoldGroups(h.Owner, newer);

        (crashed.Outcome, crashed.StuckFileCount, crashed.OldestStuckRuns).ShouldBe((FileRepoRunOutcome.Failed, 1, 2));
        crashed.Failure.ShouldBeOfType<SimulatedCrashException>();

        // A new session of the same instance goes on counting.
        await h.LoseAndRetakeLockAsync();

        var fourth = await CallAsync(h, RepoRunCutOff.None);

        (fourth.StuckFileCount, fourth.OldestStuckRuns).ShouldBe((1, 3));

        // A new process starts again.
        await using var next = await h.RestartAsync(owner => HoldGroups(owner, newer));

        next.Run.LastRun.ShouldBeNull();

        var fifth = await CallAsync(next, RepoRunCutOff.None);

        (fifth.StuckFileCount, fifth.OldestStuckRuns).ShouldBe((1, 1));

        next.Owner.Groups.MovingHook = null;

        var sixth = await CallAsync(next, RepoRunCutOff.None);

        (sixth.FilesRemoved, sixth.StuckFileCount, sixth.OldestStuckRuns, next.WhereIs(newer)).ShouldBe((1, 0, 0, "gone"));
    }

    [TestMethod]
    public async Task Result_ForgetsTheStuckGroupsThatAnotherInstanceFinishedBetweenTwoSessions()
    {
        await using var h = await CreateAsync();
        var file = h.CreateFile();

        HoldGroups(h.Owner, file);

        await h.CommittedAsync(adds: 0, file);
        h.Time.Advance(2 * Second);

        var first = await CallAsync(h, h.Due);

        (first.StuckFileCount, first.OldestStuckRuns, h.WhereIs(file)).ShouldBe((1, 1, "files, marked"));

        // The instance loses the lock, and another instance finishes the group and consumes its line.
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        await using (var other = h.Owners.NewOwner())
        {
            await other.OpenAsync(create: false);

            var done = await new RepoHousekeeping(other, h.Time).RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

            (done.Outcome, done.FilesRemoved, done.StuckFileCount, h.WhereIs(file)).ShouldBe((FileRepoRunOutcome.Completed, 1, 0, "gone"));
        }

        // Its next session finds a carry with no work. No run goes through a deletion, and none has to for the count to be right.
        var second = await CallAsync(h, RepoRunCutOff.None);

        (second.Outcome, second.StuckFileCount, second.OldestStuckRuns).ShouldBe((FileRepoRunOutcome.Completed, 0, 0));
        second.Steps.ShouldNotBeNull().HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Result_CountsTheLateCommitsThatFailedSinceTheResultBeforeIt()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.AttemptingAsync(adds: 0, deleted);

        // The transaction becomes lost in its own session, and the confirmation of its late commit fails, which ends the session.
        h.Time.Advance(TimeSpan.FromMinutes(31));
        h.Journal.EndOverAgeStaged().ShouldBe(1);
        RepoOwnerTestHarness.FailNextJournalFlush(h.Owner);

        (await h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);

        // A late commit is tried once, and a second call is told what it came to: it is counted once.
        (await h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);

        var first = await CallAsync(h, RepoRunCutOff.None);

        (first.Outcome, first.LateCommitsFailed).ShouldBe((FileRepoRunOutcome.Completed, 1));
        (await CallAsync(h, RepoRunCutOff.None)).LateCommitsFailed.ShouldBe(0);
    }

    [TestMethod]
    public async Task Result_CountsTheFailuresOfTheClassifierSinceTheResultBeforeIt()
    {
        await using var h = await CreateAsync();
        var failure = new InvalidOperationException("The classifier is broken.");
        var factory = new RepoTransactionFactory(h.Owner, new RepoTransactionOptions { IsDefiniteDatabaseCommitFailure = _ => throw failure });
        var run = new RepoHousekeeping(h.Owner, h.Time, transactions: factory);

        var nothingYet = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (nothingYet.ClassifierFailureCount, nothingYet.LastClassifierFailure).ShouldBe((0, null));

        await using (var transaction = factory.Begin())
        {
            await RepoTransactionTestHarness.AddAsync(transaction);

            var databaseFailure = new RepoTransactionTestHarness.DatabaseFailure(definite: true);
            await Should.ThrowAsync<RepoTransactionTestHarness.DatabaseFailure>(async () => await transaction.CommitAsync(_ => Task.FromException(databaseFailure)));
        }

        var first = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (first.ClassifierFailureCount, first.LastClassifierFailure).ShouldBe((1, failure));

        var second = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (second.ClassifierFailureCount, second.LastClassifierFailure).ShouldBe((0, null));
    }

    [TestMethod]
    public async Task Result_GivesTheDayFoldersOfDeletionsThatTheRunDidNotRelease()
    {
        await using var h = await CreateAsync();
        var files = h.CreateFiles(2);

        h.WriteWaiting(h.UtcNow.AddDays(-2), 7, files[0]);
        h.WriteWaiting(h.UtcNow.AddDays(-1), 8, files[1]);
        h.NoteWaitingDays();

        // Without a cut-off no deletion is due.
        var held = await CallAsync(h, RepoRunCutOff.None);

        (held.FilesRemoved, held.DeletionDaysWaiting, held.OldestDeletionDayWaiting).ShouldBe((0, 2, DateOnly.FromDateTime(h.Today.AddDays(-2))));

        var released = await CallAsync(h, h.Due);

        (released.FilesRemoved, released.DeletionDaysWaiting, released.OldestDeletionDayWaiting).ShouldBe((2, 0, null));
    }

    // When a transaction began

    [TestMethod]
    public async Task Transaction_CarriesWhenItBeganIntoTheStatusOfItsFiles_AndOneEnteredFromTheJournalWhenItWasEntered()
    {
        await using var h = await CreateAsync();

        h.Time.Advance(TimeSpan.FromMinutes(5));
        long openBegan = h.Time.GetTimestamp();
        var open = await h.OpenAsync(adds: 1);

        h.Time.Advance(TimeSpan.FromMinutes(1));
        long lostBegan = h.Time.GetTimestamp();
        var lost = await h.LostAsync(adds: 1);

        h.Time.Advance(TimeSpan.FromMinutes(1));

        (open.Transaction.BeganTimestamp, h.Set()[open.File].BeganTimestamp).ShouldBe((openBegan, openBegan));
        (lost.Transaction.BeganTimestamp, h.Set()[lost.File].BeganTimestamp).ShouldBe((lostBegan, lostBegan));

        // A new process does not know when the transaction began, and goes by when its session start entered it.
        h.Time.Advance(TimeSpan.FromHours(1));
        long entered = h.Time.GetTimestamp();

        await using var next = await h.RestartAsync();

        next.Set()[lost.File].ShouldSatisfyAllConditions(
            status => status.Phase.ShouldBe(JournalFilePhase.Lost),
            status => status.BeganTimestamp.ShouldBe(entered));
    }

    private static Task<FileRepoRunResult> CallAsync(RepoHousekeepingTestHarness h, RepoRunCutOff cutOff) => h.Run.RunAsync(cutOff).WaitAsync(Timeout);

    // The length of the lines of a segment on disk, past its header.
    private static long LineLength(RepoHousekeepingTestHarness h, long segment)
    {
        return new FileInfo(JournalSegment.GetFile(h.Directory.Directory, segment).PathExport).Length - JournalSegment.Header.Length;
    }

    // Makes the move of each group in the returned set fail, as it does when a reader holds a file of the group open. The test changes the set
    // only between runs.
    private static HashSet<Guid> HoldGroups(RepoOwner owner, params Guid[] files)
    {
        var held = new HashSet<Guid>(files);

        owner.Groups.MovingHook = moving =>
        {
            if (held.Contains(moving))
                throw new IOException("A reader holds a file of the group open.");
        };

        return held;
    }

    // The results that a run hands to the event, in order.
    private sealed class Reports
    {
        private readonly List<FileRepoRunResult> _results = [];

        public Reports(RepoOwner owner) => owner.Events.HousekeepingRunCompleted = Add;

        public List<FileRepoRunResult> Results
        {
            get {
                lock (_results)
                    return [.. _results];
            }
        }

        public Task WaitForAsync(int count) => RepoOwnerTestHarness.WaitUntilAsync(() => Results.Count >= count);

        private void Add(FileRepoRunResult result)
        {
            lock (_results)
                _results.Add(result);
        }
    }
}
