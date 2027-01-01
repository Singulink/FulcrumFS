using System.Runtime.CompilerServices;
using FulcrumFS.Backup;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The schedule (the plan's 7.7): the setting, the record of the last completed run, what makes a run due and when, the scheduler of the process with
// its places, and the report of overdue housekeeping. Every test is on a clock that it moves: a scheduler of its own fires only when the test
// advances the clock, and nothing waits in real time but for what another thread does.
[PrefixTestClass]
public sealed class RepoHousekeepingScheduleTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Settling = HousekeepingSchedule.SettlingTime;
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);
    private static readonly DateTimeOffset Start = RepoOwnerTestHarness.StartTime;

    // The setting

    [TestMethod]
    public void Setting_TakesAnIntervalFromOneMinuteToSevenDays_OrManual()
    {
        HousekeepingSchedule.Every(TimeSpan.FromMinutes(1)).Interval.ShouldBe(TimeSpan.FromMinutes(1));
        HousekeepingSchedule.Every(TimeSpan.FromDays(7)).Interval.ShouldBe(TimeSpan.FromDays(7));
        Should.Throw<ArgumentOutOfRangeException>(() => HousekeepingSchedule.Every(TimeSpan.FromMinutes(1) - Tick));
        Should.Throw<ArgumentOutOfRangeException>(() => HousekeepingSchedule.Every(TimeSpan.FromDays(7) + Tick));

        (HousekeepingSchedule.Manual.IsManual, HousekeepingSchedule.Manual.Interval).ShouldBe((true, null));
        HousekeepingSchedule.Every(Interval).IsManual.ShouldBeFalse();
        (HousekeepingSchedule.Every(Interval).ToString(), HousekeepingSchedule.Manual.ToString()).ShouldBe(("Every(00:15:00)", "Manual"));
        HousekeepingSchedule.DefaultInterval.ShouldBe(TimeSpan.FromMinutes(15));
    }

    // The record of the last completed run

    [TestMethod]
    public async Task LastRun_IsWrittenByEveryRunThatMadeItsSteps_WithOrWithoutAPolicy_AndByNoOther()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var path = h.Layout.LastRunFilePath;

        path.Exists.ShouldBeFalse();
        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
        RepoLastRunFile.Read(path, h.Time.UtcNow).ShouldBe(Start);

        // A run under a policy stops after its first step, and records its time all the same.
        h.Time.Advance(Second);
        h.Owner.SetLoadedPolicy(new BackupPolicyFile(RepoOwnerTestHarness.Policy));

        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.BackupNotConfigured);
        RepoLastRunFile.Read(path, h.Time.UtcNow).ShouldBe(Start + Second);
        h.Owner.SetLoadedPolicy(null);

        // A run that failed, that was cancelled, that lost ownership or that did not start records nothing.
        h.Time.Advance(Second);
        h.At(RepoHousekeepingStep.CheckedAndFinished, () => throw new IOException("The volume went away for a moment."));
        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.Failed);
        h.Run.StepHook = null;

        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            (await h.RunAsync(RepoRunCutOff.None, cancelled.Token)).Outcome.ShouldBe(RepoRunStepsOutcome.Canceled);
        }

        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.OwnershipLost);
        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.NotOwner);

        RepoLastRunFile.Read(path, h.Time.UtcNow).ShouldBe(Start + Second);
    }

    [TestMethod]
    public async Task LastRun_IsNotWrittenByARunWhoseSessionEndedAfterItsSteps_AndThatRunStaysCompleted()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        await h.CommittedAsync(adds: 1);

        // Something else ends the session once the run has consumed its input: the steps were made under their own checks.
        h.At(RepoHousekeepingStep.Consumed, () => RepoOwnerTestHarness.FailHealthCheck(h.Owner));

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.HasCut).ShouldBe((RepoRunStepsOutcome.Completed, true));
        RepoLastRunFile.Read(h.Layout.LastRunFilePath, h.Time.UtcNow).ShouldBeNull();
    }

    [TestMethod]
    public async Task LastRun_FileThatIsReadOnly_IsMadeWritable_AndTakesTheTimeOfTheRun()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        string path = h.Layout.LastRunFilePath.PathExport;

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        RepoLastRunFile.Read(h.Layout.LastRunFilePath, h.Time.UtcNow).ShouldBe(Start);

        // As a restore or a copy can leave it.
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);

        try
        {
            h.Time.Advance(Second);
            await h.RunToCompletionAsync(RepoRunCutOff.None);

            RepoLastRunFile.Read(h.Layout.LastRunFilePath, h.Time.UtcNow).ShouldBe(Start + Second);
        }
        finally
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
    }

    [TestMethod]
    public async Task LastRun_ThatCannotBeWritten_FailsNothing_AndCountsAsNoneAtTheNextOpen()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();

        // Something that is not a file stands where the record goes: it can be neither written nor read.
        h.Layout.LastRunFilePath.PathExport.ShouldNotBeNullOrEmpty();
        Directory.CreateDirectory(h.Layout.LastRunFilePath.PathExport);

        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
        RepoLastRunFile.Read(h.Layout.LastRunFilePath, h.Time.UtcNow).ShouldBeNull();

        var restarted = await h.RestartAsync();
        await using var _ = restarted;

        restarted.Owner.LastSessionStart.ShouldNotBeNull().LastCompletedRun.ShouldBeNull();
    }

    [TestMethod]
    [DataRow("exactly now", true)]
    [DataRow("later than now", false)]
    [DataRow("cut short", false)]
    [DataRow("one byte too long", false)]
    [DataRow("not a time", false)]
    [DataRow("not UTC", false)]
    [DataRow("no line feed", false)]
    [DataRow("empty", false)]
    [DataRow("missing", false)]
    public async Task LastRun_IsReadAtASessionStart_AndAnythingButATimeNoLaterThanNow_CountsAsNone(string content, bool isRead)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();

        string time = Start.UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        string? text = content switch
        {
            "exactly now" => time + "\n",
            "later than now" => (Start + Tick).UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\n",
            "cut short" => time[..20],
            "one byte too long" => time + "\n\n",
            "not a time" => "2026-13-45T99:99:99.0000000Z\n",
            "not UTC" => time[..^1] + "+\n",
            "no line feed" => time + " ",
            "empty" => string.Empty,
            _ => null,
        };

        if (text is not null)
            File.WriteAllText(repo.Layout.LastRunFilePath.PathExport, text);

        await using var f = await Fixture.OpenAsync(repo: repo, create: false);

        f.Owner.LastSessionStart.ShouldNotBeNull().LastCompletedRun.ShouldBe(isRead ? Start : null);

        // A run recorded just now is one interval behind the next. None recorded costs one early run, after the settling time.
        if (isRead)
            ShouldBeSpread(f.Run.NextRunDue, Start, Interval);
        else
            f.Run.NextRunDue.ShouldBe(Start + Settling);
    }

    // When the first run is due

    [TestMethod]
    public async Task Open_WithNoTimeRecorded_MakesTheFirstRunDueAfterTheSettlingTime_WhichRecordsItsTime()
    {
        await using var f = await Fixture.OpenAsync();

        f.Run.NextRunDue.ShouldBe(Start + Settling);

        await f.AdvanceAsync(Settling - Tick);
        f.Results.ShouldBeEmpty();

        await f.AdvanceAsync(Tick);
        var run = f.Results.ShouldHaveSingleItem();

        (run.Trigger, run.Outcome, run.Overran, run.ConsecutiveFailures).ShouldBe((FileRepoRunTrigger.Scheduled, FileRepoRunOutcome.Completed, false, 0));
        RepoLastRunFile.Read(f.Repo.Layout.LastRunFilePath, f.Time.UtcNow).ShouldBe(Start + Settling);

        // It found nothing to consume and nothing to try again: nothing is due until something changes, and nothing fires.
        (run.NextRunDue, f.Run.NextRunDue, f.Scheduler.DueCount).ShouldBe((null, null, 0));

        await f.AdvanceAsync(TimeSpan.FromDays(8));
        f.Results.Count.ShouldBe(1);
    }

    [TestMethod]
    [DataRow(5, true)]
    [DataRow(17, false)]
    [DataRow(60 * 24 * 30, false)]
    public async Task Open_AfterARecordedRun_MakesTheFirstRunDueOneIntervalAfterIt_OrAfterTheSettlingTimeIfThatHasPassed(int minutesAgo, bool isWithinInterval)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        var lastRun = Start - TimeSpan.FromMinutes(minutesAgo);
        RepoLastRunFile.Write(repo.Layout.LastRunFilePath, lastRun).ShouldBeTrue();

        await using var f = await Fixture.OpenAsync(repo: repo, create: false);

        // One interval after the last run, lengthened by up to a tenth; one that has passed (17 minutes is past 15 and its tenth) is the settling time.
        if (isWithinInterval)
            ShouldBeSpread(f.Run.NextRunDue, lastRun, Interval);
        else
            f.Run.NextRunDue.ShouldBe(Start + Settling);
    }

    [TestMethod]
    public async Task Open_WhoseSessionStartLeftUnfinishedWork_MakesTheFirstRunDueAfterTheSettlingTime_WhateverTheLastRun()
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        RepoLastRunFile.Write(repo.Layout.LastRunFilePath, Start - Second).ShouldBeTrue();

        // A working directory that the session start does not get to the end of, because it has no time for deleting.
        repo.Layout.TempDirectory.CombineDirectory("left by a crash", PathOptions.None).Create();
        var owner = repo.NewOwner(sessionStartCleanupWait: TimeSpan.Zero, schedule: HousekeepingSchedule.Every(Interval));
        var scheduler = new RepoHousekeepingScheduler(repo.Time, repo.Time.ManualTimers);
        var run = new RepoHousekeeping(owner, repo.Time, scheduler: scheduler);

        await using (owner)
        {
            await owner.OpenAsync(create: false);

            owner.LastSessionStart.ShouldNotBeNull().LeftUnfinishedWork.ShouldBeTrue();
            run.NextRunDue.ShouldBe(Start + Settling);
        }
    }

    [TestMethod]
    [DataRow("deletion", true)]
    [DataRow("committed journal", true)]
    [DataRow("staged journal", true)]
    [DataRow("indeterminate file", true)]
    [DataRow("variant hint", true)]
    [DataRow("unrecognized entry", false)]
    [DataRow("nothing", false)]
    public async Task Open_ThatUpgradesTheRepository_MakesTheFirstRunDueAfterTheSettlingTime_IfTheUpgradeConvertedSomething(string entry, bool isPrompt)
    {
        var h = new RepoUpgradeTestHarness();

        _ = entry switch
        {
            "deletion" => h.WriteDeleteMarker(out _),
            "committed journal" => h.WriteCommittedJournal(),
            "staged journal" => h.WriteStagedJournal(),
            "indeterminate file" => h.WriteIndeterminateMarker(out _),
            "variant hint" => h.WriteVariantHint(),
            "unrecognized entry" => h.WriteUnrecognized("notes.txt"),
            _ => null,
        };

        var time = h.Owners.Time;
        var start = time.GetUtcNow();
        var owner = h.Owners.NewOwner(allowUpgrade: true, schedule: HousekeepingSchedule.Every(Interval));
        var run = new RepoHousekeeping(owner, time, scheduler: new RepoHousekeepingScheduler(time, time.ManualTimers));

        await using (owner)
        {
            await owner.OpenAsync(create: false);

            // The upgrade records its own time as that of the last run, which the first run is otherwise one interval behind.
            var sessionStart = owner.LastSessionStart.ShouldNotBeNull();
            (sessionStart.Upgrades.Count, sessionStart.LastCompletedRun, sessionStart.LeftUnfinishedWork).ShouldBe((1, start, isPrompt));

            if (isPrompt)
                run.NextRunDue.ShouldBe(start + Settling);
            else
                ShouldBeSpread(run.NextRunDue, start, Interval);
        }
    }

    [TestMethod]
    public async Task Housekeeping_MadeOverAnOwnerThatIsOpenAlready_IsScheduledAsItsSessionStartMadeIt()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(schedule: HousekeepingSchedule.Every(Interval));

        h.Run.NextRunDue.ShouldBe(Start + Settling);
    }

    // What makes a run due

    [TestMethod]
    public async Task Commit_AfterARunThatLeftNothing_MakesARunDueOneIntervalLater_WhichALaterCommitDoesNotMove()
    {
        await using var f = await Fixture.OpenAsync();
        await f.AdvanceAsync(Settling);
        f.Run.NextRunDue.ShouldBeNull();

        await f.AdvanceAsync(TimeSpan.FromMinutes(2));
        var committedAt = f.Time.UtcNow;
        await f.CommitAsync();

        var due = f.Run.NextRunDue.ShouldNotBeNull();
        ShouldBeSpread(due, committedAt, Interval);

        await f.AdvanceAsync(TimeSpan.FromMinutes(5));
        await f.CommitAsync();
        f.Run.NextRunDue.ShouldBe(due);

        // The run that comes then consumes both, and leaves nothing due.
        await f.AdvanceAsync(due - f.Time.UtcNow - Tick);
        f.Results.Count.ShouldBe(1);

        await f.AdvanceAsync(Tick);
        f.Results.Count.ShouldBe(2);
        var run = f.Results[^1];

        (run.Outcome, run.Steps!.Committed, run.NextRunDue).ShouldBe((FileRepoRunOutcome.Completed, 2, null));
    }

    [TestMethod]
    public async Task Run_ThatLeavesSomethingToConsume_MakesTheNextDueOneIntervalAfterItEnded()
    {
        await using var f = await Fixture.OpenAsync();

        // A commit lands after the run's cut: the run leaves its lines in the active segment.
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.Cut)
                f.CommitAsync().AsTask().GetAwaiter().GetResult();
        };

        await f.CommitAsync();
        await f.AdvanceAsync(Settling);

        var run = f.Results.ShouldHaveSingleItem();
        ShouldBeSpread(run.NextRunDue, f.Time.UtcNow, Interval);
        f.Run.NextRunDue.ShouldBe(run.NextRunDue);
    }

    [TestMethod]
    public async Task Runs_ThatDoNotComplete_DoubleTheirBackoff_UpToAnHour_AndOneThatCompletesResetsIt()
    {
        await using var f = await Fixture.OpenAsync(interval: TimeSpan.FromMinutes(1));
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished)
                throw new IOException("The volume went away for a moment.");
        };

        int[] backoffMinutes = [1, 2, 4, 8, 16, 32, 60, 60];

        for (int i = 0; i < backoffMinutes.Length; i++)
        {
            await f.AdvanceToNextRunAsync();
            var run = f.Results[^1];
            var backoff = TimeSpan.FromMinutes(backoffMinutes[i]);

            (run.Outcome, run.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Failed, i + 1));
            ShouldBeSpread(run.NextRunDue, f.Time.UtcNow, backoff);
        }

        // A run that completes starts the backoff again: the next run that fails is one interval behind.
        f.Run.StepHook = null;
        await f.AdvanceToNextRunAsync();
        (f.Results[^1].Outcome, f.Results[^1].NextRunDue).ShouldBe((FileRepoRunOutcome.Completed, null));

        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished)
                throw new SimulatedCrashException();
        };

        await f.CommitAsync();
        await f.AdvanceToNextRunAsync();

        // What the steps did not expect is a failure as well, and nothing of it reaches the scheduler.
        var failed = f.Results[^1];
        (failed.Outcome, failed.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Failed, 1));
        ShouldBeSpread(failed.NextRunDue, f.Time.UtcNow, TimeSpan.FromMinutes(1));
    }

    [TestMethod]
    public async Task Run_ThatEveryCallerCancelled_MakesTheNextDueOneIntervalLater_AndDoesNotDoubleTheBackoff()
    {
        await using var f = await Fixture.OpenAsync();
        bool fails = true;

        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished && fails)
                throw new IOException("The volume went away for a moment.");
        };

        await f.AdvanceToNextRunAsync();
        f.Results[^1].Outcome.ShouldBe(FileRepoRunOutcome.Failed);

        // A called run whose only caller leaves between two steps.
        fails = false;
        var gate = new RepoOwnerTestHarness.Gate();
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished)
                gate.Enter();
        };

        using var leaving = new CancellationTokenSource();
        var call = f.Run.RunAsync(leaving.Token);

        gate.WaitUntilReached();
        await leaving.CancelAsync();
        gate.Open();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
        await RepoOwnerTestHarness.WaitUntilAsync(() => f.Results.Count is 2);

        var canceled = f.Results[^1];
        canceled.Outcome.ShouldBe(FileRepoRunOutcome.Canceled);
        ShouldBeSpread(canceled.NextRunDue, f.Time.UtcNow, Interval);

        // The next run that fails is the second in a row for the backoff: two intervals, where a cancelled run that counted would make it four.
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.CheckedAndFinished)
                throw new IOException("The volume went away again.");
        };

        await f.AdvanceToNextRunAsync();
        ShouldBeSpread(f.Results[^1].NextRunDue, f.Time.UtcNow, Interval * 2);
    }

    [TestMethod]
    public async Task Backoff_ThatIsInForce_IsNotCutShort_ByARemovalAtCommitThatLeftSomething_ByLinesPastTheSize_OrByACancelledRun()
    {
        await using var f = await Fixture.OpenAsync(removalRule: DeletedFileRemoval.AtCommit);
        var gate = new RepoOwnerTestHarness.Gate();
        bool holds = false;

        f.Run.StepHook = (step, _) =>
        {
            if (step is not RepoHousekeepingStep.CheckedAndFinished)
                return;

            if (holds)
                gate.Enter();
            else
                throw new IOException("The volume went away for a moment.");
        };

        // Three runs in a row fail: the next is four intervals away.
        for (int i = 0; i < 3; i++)
            await f.AdvanceToNextRunAsync();

        var backedOffUntil = f.Results[^1].NextRunDue.ShouldNotBeNull();

        (f.Results[^1].Outcome, f.Results[^1].ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Failed, 3));
        backedOffUntil.ShouldBeGreaterThanOrEqualTo(f.Time.UtcNow + (Interval * 4));

        // A commit under AtCommit that left something would bring a run at once.
        await f.AdvanceAsync(Settling + Second);
        await f.DeleteAsync(holdLock: true);
        f.Run.NextRunDue.ShouldBe(backedOffUntil);

        // Lines past the size would bring one after the settling time. Runs that fail consume nothing, so they are what lets the lines grow.
        var transaction = f.Owner.Journal.Begin();

        while (f.Owner.Journal.UnconsumedLength <= HousekeepingSchedule.OverdueJournalLength)
            f.Owner.Journal.Delete(transaction, Guid.NewGuid()).ShouldBe(JournalDeleteResult.Recorded);

        f.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
        f.Run.NextRunDue.ShouldBe(backedOffUntil);

        // A called run whose only caller leaves is followed one interval later, which is sooner than the backoff.
        holds = true;

        using var leaving = new CancellationTokenSource();
        var call = f.Run.RunAsync(leaving.Token);

        gate.WaitUntilReached();
        await leaving.CancelAsync();
        gate.Open();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
        await RepoOwnerTestHarness.WaitUntilAsync(() => f.Results.Count is 4);

        (f.Results[^1].Outcome, f.Results[^1].NextRunDue, f.Run.NextRunDue).ShouldBe((FileRepoRunOutcome.Canceled, backedOffUntil, backedOffUntil));
    }

    [TestMethod]
    public async Task StagedTransaction_ThatHangs_IsEndedAsLostByARunOnceItIsOverAge_AndAnAttemptThatStartsLaterMovesTheCheck()
    {
        await using var f = await Fixture.OpenAsync(interval: TimeSpan.FromDays(7));
        await f.AdvanceAsync(Settling);

        var limit = new JournalEngineOptions().LongestDatabaseCommit;

        // A database commit that failed in a way that may have committed: the transaction stays staged, from the start of that attempt.
        var (transaction, _) = await f.Transactions.StagedTransactionAsync();

        // Another attempt starts later, and fails the same way: the age now counts from it.
        await f.AdvanceAsync(limit / 2);
        await Should.ThrowAsync<Exception>(async () => await transaction.CommitAsync(_ => Task.FromException(new RepoTransactionTestHarness.DatabaseFailure())));

        // The check that the first staging set comes, looks in memory, and moves on to the later attempt. No run is made.
        await f.AdvanceAsync((limit / 2) + Tick);
        f.Results.Count.ShouldBe(1);

        await f.AdvanceAsync((limit / 2) - Tick);
        f.Results.Count.ShouldBe(1);

        await f.AdvanceAsync(Tick);
        f.Results.Count.ShouldBe(2);
        var run = f.Results[^1];

        (run.Outcome, run.Steps!.EndedOverAge).ShouldBe((FileRepoRunOutcome.Completed, 1));
        transaction.Journal.ShouldNotBeNull().State.ShouldBe(JournalTransactionState.Lost);
    }

    [TestMethod]
    public async Task StagedTransaction_ThatCommits_LeavesACheckThatFindsNothing_AndMakesNoRun()
    {
        await using var f = await Fixture.OpenAsync(interval: TimeSpan.FromDays(7));
        await f.AdvanceAsync(Settling);

        var limit = new JournalEngineOptions().LongestDatabaseCommit;
        await f.CommitAsync();

        await f.AdvanceAsync(limit + Second);

        f.Results.Count.ShouldBe(1);
        f.Run.NextRunDue.ShouldNotBeNull().ShouldBeGreaterThan(f.Time.UtcNow + TimeSpan.FromDays(6));
    }

    [TestMethod]
    [DataRow("OnceBackedUp")]
    [DataRow("Manual")]
    public async Task Deletion_ThatWaitsForTheRule_MakesTheNextRunDueOneIntervalLater_OrNotUnderTheManualRule(string rule)
    {
        var removalRule = rule is "Manual"
            ? DeletedFileRemoval.Manual
            : DeletedFileRemoval.OnceBackedUp(_ => ValueTask.FromResult<DateTimeOffset?>(null));

        await using var f = await Fixture.OpenAsync(removalRule: removalRule);
        await f.DeleteAsync();
        await f.AdvanceAsync(Settling);

        var run = f.Results.ShouldHaveSingleItem();
        run.Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        if (rule is "Manual")
            run.NextRunDue.ShouldBeNull();
        else
            ShouldBeSpread(run.NextRunDue, f.Time.UtcNow, Interval);
    }

    [TestMethod]
    public async Task Deletion_ThatWaitsUnderAfter_MakesARunDueWhenItBecomesDue_NotSoonerThanOneInterval_AndThatRunRemovesIt()
    {
        var delay = TimeSpan.FromHours(6);
        await using var f = await Fixture.OpenAsync(removalRule: DeletedFileRemoval.After(delay));

        var deletedAt = f.Time.UtcNow;
        var deleted = await f.DeleteAsync();
        await f.AdvanceAsync(Settling);

        // Filed for later, and not one interval after: the deletion is not due for hours.
        var filing = f.Results.ShouldHaveSingleItem();
        filing.NextRunDue.ShouldNotBeNull().ShouldBeGreaterThan(f.Time.UtcNow + (Interval * 2));
        filing.NextRunDue.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(deletedAt + delay + (Interval * 1.1));
        f.Transactions.HasGroup(deleted).ShouldBeTrue();

        for (int runs = 0; f.Transactions.HasGroup(deleted); runs++)
        {
            runs.ShouldBeLessThan(3, "the deletion was never removed");
            await f.AdvanceToNextRunAsync();
        }

        // The run that is made when the deletion becomes due removes it: one second after the delay, as the cut-off counts a deletion's time.
        f.Time.UtcNow.ShouldBe(deletedAt + delay + Second);
    }

    [TestMethod]
    public async Task Deletion_ThatWaitsUnderAfterWithTheLongestDelayThereIs_MakesNoRunDue_AndTheRunCompletes()
    {
        await using var f = await Fixture.OpenAsync(removalRule: DeletedFileRemoval.After(TimeSpan.MaxValue));

        var deleted = await f.DeleteAsync();
        await f.AdvanceAsync(Settling);

        // The run that filed the deletion reported, and found nothing to come back for: the deletion never becomes due.
        var filing = f.Results.ShouldHaveSingleItem();
        (filing.NextRunDue, f.Run.NextRunDue).ShouldBe((null, null));
        f.Transactions.HasGroup(deleted).ShouldBeTrue();

        // The schedule goes on: the next deletion is filed by a run of its own.
        await f.DeleteAsync();
        await f.AdvanceAsync(Interval * 2);

        f.Results.Count.ShouldBe(2);
        f.Run.NextRunDue.ShouldBeNull();
    }

    // Lost transactions, with a resolver and without

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LostTransaction_NotYetOldEnough_MakesARunDueWhenItBecomesOldEnough_WhileAResolverIsSet_AndNoRunWithoutOne(bool hasResolver)
    {
        var resolver = hasResolver ? new TestFileResolver() : null;
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: resolver, schedule: HousekeepingSchedule.Every(Interval));

        var lostAt = h.Time.UtcNow;

        // A wait that is counted from the name of a lost file is one second longer, for the fraction of a second that the name leaves out.
        var oldEnoughAt = lostAt + h.Journal.LongestDatabaseCommit + Second;
        h.WriteLost(JournalTransactionId.Create(), lostAt.UtcDateTime, false, JournalLine.Add(h.CreateFile()));

        // The run that follows the open finds the lost file, which the resolver cannot be asked about yet.
        await AdvanceAsync(h, Settling);
        var first = h.Run.LastRun.ShouldNotBeNull();

        first.Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        resolver?.Calls.ShouldBeEmpty();

        if (!hasResolver)
        {
            // Nothing will answer, so nothing is due for it.
            (first.NextRunDue, h.Run.NextRunDue).ShouldBe((null, null));
            return;
        }

        (first.ResolutionSkipped, first.Steps!.NextLostFileDueIn).ShouldBe((ResolutionSkipReason.NothingDue, oldEnoughAt - h.Time.UtcNow));
        first.NextRunDue.ShouldNotBeNull().ShouldBeInRange(oldEnoughAt, oldEnoughAt + Second);

        // Not a moment sooner: the run that is made then resolves it.
        await AdvanceAsync(h, oldEnoughAt - h.Time.UtcNow - Second);
        h.Run.LastRun.ShouldBeSameAs(first);

        await AdvanceAsync(h, Second + Second);
        var second = h.Run.LastRun.ShouldNotBeNull();

        second.ShouldNotBeSameAs(first);
        (second.Steps!.LostFilesResolved, resolver!.Calls.Count, h.LostFiles().Count).ShouldBe((1, 1, 0));
    }

    [TestMethod]
    public async Task LostFile_ThatTheResolverFailedOn_MakesTheNextRunDueOneIntervalLater_WithNoBackoff()
    {
        var resolver = new TestFileResolver { SizeFailure = new InvalidOperationException("The database is not there.") };
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: resolver, schedule: HousekeepingSchedule.Every(Interval));

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - TimeSpan.FromDays(1), false, JournalLine.Add(h.CreateFile()));

        await AdvanceAsync(h, Settling);
        var first = h.Run.LastRun.ShouldNotBeNull();

        (first.Outcome, first.ResolutionSkipped, first.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Completed, ResolutionSkipReason.ResolverFailed, 0));
        ShouldBeSpread(first.NextRunDue, h.Time.UtcNow, Interval);

        // The run completed, so a second failure of the resolver doubles nothing.
        await AdvanceAsync(h, first.NextRunDue!.Value - h.Time.UtcNow);
        var second = h.Run.LastRun.ShouldNotBeNull();

        second.ShouldNotBeSameAs(first);
        ShouldBeSpread(second.NextRunDue, h.Time.UtcNow, Interval);

        // Once it answers, the lost file is resolved and nothing more is due for it.
        resolver.SizeFailure = null;
        await AdvanceAsync(h, second.NextRunDue!.Value - h.Time.UtcNow);

        (h.Run.LastRun!.Steps!.LostFilesResolved, h.LostFiles().Count).ShouldBe((1, 0));
    }

    [TestMethod]
    public async Task LostFile_ThatWaitsOnAnOpenAdd_MakesTheNextRunDueOneIntervalLater_WhileAResolverIsSet()
    {
        var resolver = new TestFileResolver();
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: resolver, schedule: HousekeepingSchedule.Every(Interval));

        // A lost file that lists a file which a transaction that is still open is adding.
        var open = await h.OpenAsync(adds: 1);
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - TimeSpan.FromDays(1), false, JournalLine.Add(open.Added[0]));

        await AdvanceAsync(h, Settling);
        var run = h.Run.LastRun.ShouldNotBeNull();

        (run.Outcome, run.ResolutionSkipped, run.Steps!.LostFilesWaiting, resolver.Calls.Count)
            .ShouldBe((FileRepoRunOutcome.Completed, ResolutionSkipReason.Waiting, 1, 0));
        ShouldBeSpread(run.NextRunDue, h.Time.UtcNow, Interval);
    }

    [TestMethod]
    public async Task TouchedGroup_ThatARunCouldNotLookAt_MakesTheNextRunDueOneIntervalLater_AndNoRunOnceItsTouchIsGone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(schedule: HousekeepingSchedule.Every(Interval));
        var file = h.CreateFile();

        h.Layout.Touched.TryCreate(TouchMarker.ForGroup(file)).ShouldBeTrue();
        h.At(RepoHousekeepingStep.TouchedGroupTidying, () => throw new IOException("The group cannot be listed."));

        await AdvanceAsync(h, Settling);
        var first = h.Run.LastRun.ShouldNotBeNull();

        (first.Outcome, first.Steps!.TouchedGroups.GroupsNotReached, first.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        ShouldBeSpread(first.NextRunDue, h.Time.UtcNow, Interval);

        // The next run looks at the group, removes the touch, and has nothing left that a run is due for.
        await AdvanceAsync(h, first.NextRunDue!.Value - h.Time.UtcNow);
        var second = h.Run.LastRun.ShouldNotBeNull();

        second.ShouldNotBeSameAs(first);
        second.Steps!.TouchedGroups.TouchesRemoved.ShouldBe(1);
        second.NextRunDue.ShouldBeNull();
    }

    // The settling time, and removal at commit

    [TestMethod]
    public async Task Commit_UnderAtCommit_ThatLeftSomething_MakesARunDueAtOnce_ButNotSoonerThanTheSettlingTimeAfterTheLastRun()
    {
        await using var f = await Fixture.OpenAsync(removalRule: DeletedFileRemoval.AtCommit);
        await f.AdvanceAsync(Settling);
        var lastRunEnded = f.Time.UtcNow;

        // A held file's lock: the commit removes what it can and leaves that one.
        await f.AdvanceAsync(10 * Second);
        var held = await f.DeleteAsync(holdLock: true);

        f.Run.NextRunDue.ShouldBe(lastRunEnded + Settling);
        await f.AdvanceAsync(lastRunEnded + Settling - f.Time.UtcNow - Tick);
        f.Results.Count.ShouldBe(1);

        await f.AdvanceAsync(Tick);
        f.Results.Count.ShouldBe(2);
        f.Transactions.HasGroup(held).ShouldBeFalse();

        // A commit that removed everything it deleted makes no run due sooner than its lines do.
        await f.AdvanceAsync(TimeSpan.FromMinutes(5));
        var removed = await f.DeleteAsync();

        f.Transactions.HasGroup(removed).ShouldBeFalse();
        f.Run.NextRunDue.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(f.Time.UtcNow + Interval);

        // Long after the last run, one that left something brings a run at once.
        var left = await f.DeleteAsync(holdLock: true);
        f.Run.NextRunDue.ShouldBe(f.Time.UtcNow);

        await f.AdvanceAsync(TimeSpan.Zero);
        f.Results.Count.ShouldBe(3);
        f.Transactions.HasGroup(left).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_ThatWroteDeletionsOutEarly_HasLeftSomething()
    {
        var journal = new JournalEngineOptions { DeletionSpillThreshold = 2 };
        await using var f = await Fixture.OpenAsync(removalRule: DeletedFileRemoval.AtCommit, journal: journal);
        await f.AdvanceAsync(Settling);
        await f.AdvanceAsync(TimeSpan.FromMinutes(5));

        // Four deletions: the third passes the threshold of two, and the first three are written out to the journal, which the commit does not
        // remove; the fourth is held in memory, and the commit removes it.
        var transaction = f.Transactions.Begin();
        var files = new FileId[4];

        for (int i = 0; i < files.Length; i++)
        {
            files[i] = new FileId(f.Repo.CreateExistingFile());
            await transaction.DeleteAsync(files[i]);
        }

        transaction.Journal.ShouldNotBeNull().WroteDeletionsOut.ShouldBeTrue();
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        files.Select(f.Transactions.HasGroup).ShouldBe([true, true, true, false]);
        f.Run.NextRunDue.ShouldBe(f.Time.UtcNow);
    }

    // Rule 3: what is due stays due across a take

    [TestMethod]
    public async Task Run_ThatFallsDueWhileTheLockIsNotHeld_EndsAsNotOwner_IsNotAFailure_AndIsMadeAfterTheSettlingTimeOnceTheLockIsTaken()
    {
        await using var f = await Fixture.OpenAsync();
        await f.AdvanceAsync(Settling);
        await f.CommitAsync();

        RepoOwnerTestHarness.FailHealthCheck(f.Owner);
        await f.AdvanceToNextRunAsync();

        var notOwner = f.Results[^1];
        (notOwner.Outcome, notOwner.ConsecutiveFailures, notOwner.NextRunDue, f.Owner.IsLockHeld).ShouldBe((FileRepoRunOutcome.NotOwner, 0, null, false));

        // It keeps its due time and makes no run: a scheduled run never takes the lock. The look at the staged transactions that the commit set
        // comes, and finds the session ended.
        f.Run.NextRunDue.ShouldBeNull();
        await f.AdvanceAsync(TimeSpan.FromDays(1));
        (f.Results.Count, f.Owner.IsLockHeld, f.Scheduler.DueCount).ShouldBe((2, false, 0));

        // An operation of the application takes the lock again: the run is made after the settling time.
        await f.Owner.EnsureLockAsync();
        f.Run.NextRunDue.ShouldBe(f.Time.UtcNow + Settling);

        await f.AdvanceAsync(Settling);
        (f.Results[^1].Outcome, f.Results[^1].Steps!.Committed).ShouldBe((FileRepoRunOutcome.Completed, 1));
    }

    [TestMethod]
    public async Task RunThatIsDueSooner_StaysDueAcrossATake_ButNoSoonerThanTheSettlingTimeAfterIt()
    {
        await using var f = await Fixture.OpenAsync(removalRule: DeletedFileRemoval.AtCommit);
        await f.AdvanceAsync(Settling);
        var lastRunEnded = f.Time.UtcNow;

        await f.AdvanceAsync(10 * Second);
        await f.DeleteAsync(holdLock: true);
        f.Run.NextRunDue.ShouldBe(lastRunEnded + Settling);

        // The take after a lost lock comes before the run: one interval after the recorded run would be later, and the settling time after the
        // take is what stands.
        await f.AdvanceAsync(10 * Second);
        RepoOwnerTestHarness.FailHealthCheck(f.Owner);
        await f.Owner.EnsureLockAsync();

        f.Run.NextRunDue.ShouldBe(f.Time.UtcNow + Settling);
        f.Owner.LastSessionStart!.LastCompletedRun.ShouldBe(lastRunEnded);
    }

    // The instance's life

    [TestMethod]
    public async Task CalledRun_UnderWayWhenARunFallsDue_StartsNothing_AndSetsTheNextDueTime()
    {
        await using var f = await Fixture.OpenAsync();
        await f.CommitAsync();

        // A called run is inside its steps, past its cut, when the run that the session start made due falls due; a commit lands meanwhile.
        var gate = new RepoOwnerTestHarness.Gate();
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.Cut)
                gate.Enter();
        };

        var call = f.Run.RunAsync();
        gate.WaitUntilReached();

        f.Time.Advance(Settling * 2);
        (f.Scheduler.RunningCount, f.Scheduler.ActiveRunCount).ShouldBe((0, 0));

        await f.CommitAsync();
        gate.Open();

        var result = await call;

        (result.Trigger, result.Outcome).ShouldBe((FileRepoRunTrigger.Called, FileRepoRunOutcome.Completed));
        ShouldBeSpread(result.NextRunDue, f.Time.UtcNow, Interval);
        f.Run.NextRunDue.ShouldBe(result.NextRunDue);
        f.Results.ShouldBe([result]);
    }

    [TestMethod]
    public async Task Instance_ThatIsNeverOpened_GetsNoRun()
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        await using var f = await Fixture.OpenAsync(repo: repo, open: false);

        await f.AdvanceAsync(TimeSpan.FromDays(8));

        (f.Results.Count, f.Run.NextRunDue, f.Scheduler.DueCount, f.Owner.IsLockHeld).ShouldBe((0, null, 0, false));
    }

    [TestMethod]
    public async Task Instance_ThatIsDisposed_GetsNoRun_AndIsDropped()
    {
        var f = await Fixture.OpenAsync();
        f.Scheduler.DueCount.ShouldBe(1);

        await f.Owner.DisposeAsync();
        await f.AdvanceAsync(Settling);

        (f.Results.Count, f.Run.LastRun, f.Scheduler.DueCount, f.Scheduler.RunningCount).ShouldBe((0, null, 0, 0));
    }

    [TestMethod]
    public void Instance_ThatIsCollected_IsDroppedWhenItsRunFallsDue()
    {
        var repo = new RepoOwnerTestHarness();
        var scheduler = new RepoHousekeepingScheduler(repo.Time, repo.Time.ManualTimers);
        var instance = MakeInstanceWithARunDue(repo, scheduler);

        scheduler.DueCount.ShouldBe(1);

        for (int i = 0; i < 10 && IsAlive(instance); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        IsAlive(instance).ShouldBeFalse("the scheduler held the instance");

        repo.Time.Advance(Interval * 2);
        (scheduler.DueCount, scheduler.WaitingCount, scheduler.RunningCount, scheduler.ActiveRunCount).ShouldBe((0, 0, 0, 0));
    }

    // The scheduler of the process

    [TestMethod]
    public async Task Scheduler_RunsAtMostFourAtOnce_AFifthWaitsForAPlace_AndARunThatOverrunsGivesItsPlaceUpAndSaysSo()
    {
        var repo = new RepoOwnerTestHarness();
        var scheduler = new RepoHousekeepingScheduler(repo.Time, repo.Time.ManualTimers);
        var fixtures = new List<Fixture>();
        var gates = new List<RepoOwnerTestHarness.Gate>();
        int[] reached = new int[5];

        try
        {
            for (int i = 0; i < 5; i++)
            {
                var baseDirectory = repo.Root.CombineDirectory("repo" + i, PathOptions.None);
                baseDirectory.Create();

                var f = await Fixture.OpenAsync(repo: repo, baseDirectory: baseDirectory, scheduler: scheduler);
                var gate = new RepoOwnerTestHarness.Gate();
                int index = i;

                f.Run.StepHook = (step, _) =>
                {
                    if (step is RepoHousekeepingStep.CheckedAndFinished)
                    {
                        Volatile.Write(ref reached[index], 1);
                        gate.Enter();
                    }
                };

                fixtures.Add(f);
                gates.Add(gate);
            }

            // All five fall due together: four take a place, and the fifth waits.
            repo.Time.Advance(Settling);
            (scheduler.RunningCount, scheduler.WaitingCount, scheduler.ActiveRunCount).ShouldBe((4, 1, 4));

            await RepoOwnerTestHarness.WaitUntilAsync(() => reached.Count(r => Volatile.Read(ref r) is 1) is 4);
            int waiting = Array.FindIndex(reached, r => r is 0);

            // One run ends: the fifth takes its place.
            int first = waiting is 0 ? 1 : 0;
            gates[first].Open();

            await RepoOwnerTestHarness.WaitUntilAsync(() => fixtures[first].Results.Count is 1);
            fixtures[first].Results[0].Overran.ShouldBeFalse();
            gates[waiting].WaitUntilReached();
            (scheduler.RunningCount, scheduler.WaitingCount).ShouldBe((4, 0));

            // The other four have run for as long as their interval: each gives its place up, and goes on.
            repo.Time.Advance(Interval);
            scheduler.RunningCount.ShouldBe(0);

            foreach (var gate in gates)
                gate.Open();

            await RepoOwnerTestHarness.WaitUntilAsync(() => scheduler.ActiveRunCount is 0 && fixtures.All(f => f.Results.Count is 1));

            for (int i = 0; i < fixtures.Count; i++)
                (fixtures[i].Results[0].Outcome, fixtures[i].Results[0].Overran).ShouldBe((FileRepoRunOutcome.Completed, i != first));
        }
        finally
        {
            foreach (var gate in gates)
                gate.Open();

            foreach (var f in fixtures)
                await f.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Scheduler_RaisesTheEventOfARunOnceItHasGivenUpItsPlace()
    {
        await using var f = await Fixture.OpenAsync();
        int? running = null;

        f.Owner.Events.HousekeepingRunCompleted += _ => running = f.Scheduler.RunningCount;
        await f.AdvanceAsync(Settling);

        running.ShouldBe(0);
    }

    // Overdue housekeeping

    [TestMethod]
    [DataRow(null, false)]
    [DataRow(7 * 24 * 60, false)]
    [DataRow((7 * 24 * 60) + 1, true)]
    public async Task SessionStart_RaisesHousekeepingOverdue_WhenTheLastCompletedRunIsOverAWeekOld(int? minutesAgo, bool isOverdue)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();

        var lastRun = minutesAgo is { } minutes ? Start - TimeSpan.FromMinutes(minutes) : (DateTimeOffset?)null;

        if (lastRun is { } time)
            RepoLastRunFile.Write(repo.Layout.LastRunFilePath, time).ShouldBeTrue();

        // Under either schedule: the report needs no run.
        await using var owner = repo.NewOwner();
        var reports = new List<RepoHousekeepingOverdueInfo>();
        owner.Events.HousekeepingOverdue += reports.Add;

        await owner.OpenAsync(create: false);
        owner.Events.RaiseQueued();

        if (isOverdue)
        {
            reports.Select(r => (r.Reason, r.LastCompletedRun, r.UnconsumedJournalLength))
                .ShouldBe([(RepoHousekeepingOverdueReason.LastRunTooOld, lastRun, null)]);
        }
        else
        {
            reports.ShouldBeEmpty();
        }
    }

    [TestMethod]
    public async Task ManualSchedule_MakesNoRun_AndReportsOverdueOnceWhenTheLinesNoRunHasConsumedPassTheSize_UntilARunBringsThemUnder()
    {
        // Each deletion past the first of an open transaction is written out with it at once, so the lines grow two at a time.
        var repo = new RepoOwnerTestHarness();
        await using var owner = repo.NewOwner(journal: new JournalEngineOptions { DeletionSpillThreshold = 1 });
        var housekeeping = new RepoHousekeeping(owner, repo.Time);
        var reports = new List<RepoHousekeepingOverdueInfo>();
        owner.Events.HousekeepingOverdue += reports.Add;

        await owner.OpenAsync(create: true);
        housekeeping.NextRunDue.ShouldBeNull();

        var transaction = owner.Journal.Begin();
        long limit = HousekeepingSchedule.OverdueJournalLength;
        long pair = 2 * JournalSegmentFormat.FileLineLength;

        // Up to the size, nothing.
        GrowTo(limit).ShouldBeGreaterThan(limit - pair);
        owner.NoteRunDue(RepoRunDue.LeftByOperation);
        owner.Events.RaiseQueued();
        reports.ShouldBeEmpty();

        // One pair of lines past it, once, and no run.
        long length = GrowTo(limit + pair);
        length.ShouldBeGreaterThan(limit);
        owner.NoteRunDue(RepoRunDue.LeftByOperation);
        owner.NoteRunDue(RepoRunDue.LeftByOperation);
        owner.Events.RaiseQueued();

        reports.Select(r => (r.Reason, r.LastCompletedRun, r.UnconsumedJournalLength)).ShouldBe([(RepoHousekeepingOverdueReason.JournalTooLong, null, length)]);
        repo.Time.Advance(TimeSpan.FromDays(8));
        (housekeeping.LastRun, housekeeping.NextRunDue).ShouldBe((null, null));

        // A run brings it under, and the next time it passes the size is reported again.
        (await owner.Journal.RollbackAsync(transaction, callerKnowsNotCommitted: true)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (await housekeeping.RunAsync()).UnconsumedJournalLength.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(limit);

        transaction = owner.Journal.Begin();
        length = GrowTo(limit + pair);
        length.ShouldBeGreaterThan(limit);
        owner.NoteRunDue(RepoRunDue.LeftByOperation);
        owner.Events.RaiseQueued();

        reports.Count.ShouldBe(2);
        reports[1].UnconsumedJournalLength.ShouldBe(length);

        // Grows the lines that no run has consumed, two at a time, to the most they can be without passing the specified length.
        long GrowTo(long most)
        {
            while (owner.Journal.UnconsumedLength + pair <= most)
            {
                owner.Journal.Delete(transaction, Guid.NewGuid()).ShouldBe(JournalDeleteResult.Recorded);
                owner.Journal.Delete(transaction, Guid.NewGuid()).ShouldBe(JournalDeleteResult.Recorded);
            }

            return owner.Journal.UnconsumedLength;
        }
    }

    [TestMethod]
    public async Task Lines_ThatNoRunHasConsumed_PastTheSize_MakeARunDueAfterTheSettlingTime_UnderASchedule()
    {
        await using var f = await Fixture.OpenAsync(interval: TimeSpan.FromDays(7));
        await f.AdvanceAsync(Settling);
        await f.AdvanceAsync(TimeSpan.FromMinutes(5));

        var transaction = f.Owner.Journal.Begin();

        while (f.Owner.Journal.UnconsumedLength <= HousekeepingSchedule.OverdueJournalLength)
            f.Owner.Journal.Delete(transaction, Guid.NewGuid()).ShouldBe(JournalDeleteResult.Recorded);

        f.Owner.NoteRunDue(RepoRunDue.LeftByOperation);

        f.Run.NextRunDue.ShouldBe(f.Time.UtcNow + Settling);
        f.Owner.Events.RaiseQueued();
        f.Overdue.ShouldBeEmpty();
    }

    // Under a backup policy

    [TestMethod]
    public async Task Run_UnderAPolicy_ThatLeavesNothing_IsFollowedByOneADayLater_HoweverLongTheInterval()
    {
        await using var f = await Fixture.OpenUnderPolicyAsync(interval: TimeSpan.FromDays(7));

        await f.CommitAsync();
        await f.AdvanceAsync(Settling);

        var run = f.Results.ShouldHaveSingleItem();
        (run.Outcome, run.SealedRun, run.NextRunDue).ShouldBe((FileRepoRunOutcome.Completed, 1, f.Time.UtcNow + TimeSpan.FromDays(1)));
        await f.WaitUntilTargetHasEverythingAsync();

        await f.AdvanceToNextRunAsync();
        (f.Results[^1].SealedRun, f.Results[^1].NextRunDue).ShouldBe((null, f.Time.UtcNow + TimeSpan.FromDays(1)));
    }

    // A journal that is past the size makes a run due after the settling time. A run that could not consume the lines would make the next due at once, over and
    // over, so the size waits for the interval after it.
    [TestMethod]
    [DataRow(true, 15)]
    [DataRow(false, 15)]
    [DataRow(true, 3 * 24 * 60)]
    [DataRow(false, 3 * 24 * 60)]
    public async Task Run_ThatConsumesNothingUnderAPolicy_IsFollowedByOneAnIntervalLater_OrADay_HoweverManyLinesNoRunHasConsumed(bool hasServices, int minutes)
    {
        var interval = TimeSpan.FromMinutes(minutes);
        await using var f = await Fixture.OpenUnderPolicyAsync(interval, hasServices);
        var transaction = f.Owner.Journal.Begin();

        // What is noted while the run is inside its steps is held as well.
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.TempCleared)
                PassTheSize();

            if (step is RepoHousekeepingStep.ReportCompleted)
                throw new IOException("The volume is full.");
        };

        await f.CommitAsync();
        await f.AdvanceAsync(Settling);

        var run = f.Results.ShouldHaveSingleItem();
        run.Outcome.ShouldBe(hasServices ? FileRepoRunOutcome.NotSealed : FileRepoRunOutcome.BackupNotConfigured);
        run.ConsecutiveFailures.ShouldBe(0);
        ShouldBeNext(run);

        await f.AdvanceAsync(TimeSpan.FromMinutes(5));
        PassTheSize();
        f.Run.NextRunDue.ShouldBe(run.NextRunDue);

        f.Run.StepHook = null;
        await f.AdvanceToNextRunAsync();

        if (!hasServices)
        {
            ShouldBeNext(f.Results[^1]);
            return;
        }

        // Once a run has completed, the size counts again.
        f.Results[^1].Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await f.AdvanceAsync(TimeSpan.FromMinutes(5));
        PassTheSize();
        f.Run.NextRunDue.ShouldBe(f.Time.UtcNow + Settling);

        // The trim brings a run once a day, whatever the interval.
        void ShouldBeNext(FileRepoRunResult result)
        {
            if (interval < TimeSpan.FromDays(1))
                ShouldBeSpread(result.NextRunDue, f.Time.UtcNow, interval);
            else
                result.NextRunDue.ShouldBe(f.Time.UtcNow + TimeSpan.FromDays(1));
        }

        void PassTheSize()
        {
            while (f.Owner.Journal.UnconsumedLength <= HousekeepingSchedule.OverdueJournalLength)
                f.Owner.Journal.Delete(transaction, Guid.NewGuid()).ShouldBe(JournalDeleteResult.Recorded);

            f.Owner.NoteRunDue(RepoRunDue.LeftByOperation);
        }
    }

    [TestMethod]
    public async Task Run_WhileATargetLacksSomething_IsFollowedByOneAnIntervalLater_AndByOneADayLaterOnceItHasEverything()
    {
        var work = new ScriptedBackupTargetWork();
        await using var f = await Fixture.OpenUnderPolicyAsync(work: work);

        // A target that does not answer has no chain, and is asked again by the next run.
        work.HighestRun = (_, _) => throw new IOException("The target is away.");
        await f.AdvanceAsync(Settling);
        ShouldBeSpread(f.Results.ShouldHaveSingleItem().NextRunDue, f.Time.UtcNow, Interval);

        // One that answers, and on which the work fails.
        work.HighestRun = (_, _) => Task.FromResult(0L);
        work.Script("local", _ => throw new IOException("The target is full."));
        await f.AdvanceToNextRunAsync();
        f.Results[^1].SealedRun.ShouldBe(1);
        ShouldBeSpread(f.Results[^1].NextRunDue, f.Time.UtcNow, Interval);
        await RepoOwnerTestHarness.WaitUntilAsync(() => f.Owner.BackupTargets.GetStatuses()[0].Failure is { Message: "The target is full." });

        work.Script("local", null);
        await f.AdvanceToNextRunAsync();
        ShouldBeSpread(f.Results[^1].NextRunDue, f.Time.UtcNow, Interval);
        await f.WaitUntilTargetHasEverythingAsync();

        await f.AdvanceToNextRunAsync();
        f.Results[^1].NextRunDue.ShouldBe(f.Time.UtcNow + TimeSpan.FromDays(1));
    }

    // Without a policy there is no daily run, and nothing else that is due. A chain that the detach could not close brings one until it is closed, and so does a detach
    // that is not finished.
    [TestMethod]
    public async Task Detach_ThatIsInterrupted_OrLeavesAChainOpen_BringsARun_UntilNothingIsLeftOfIt()
    {
        var work = new ScriptedBackupTargetWork();
        await using var f = await Fixture.OpenUnderPolicyAsync(work: work);
        await f.AdvanceAsync(Settling);
        await f.WaitUntilTargetHasEverythingAsync();

        work.Closing = (_, _) => throw new IOException("The target is away.");
        PolicyCallTestSupport.InterruptAt(f.Owner, RepoOwnerStep.DetachInputDeleted);
        await Should.ThrowAsync<PolicyCallTestSupport.InterruptedException>(() => f.Owner.RemoveBackupPolicyAsync(CancellationToken.None));
        f.Owner.IsDetaching.ShouldBeTrue();
        f.Run.NextRunDue.ShouldNotBeNull().ShouldBeLessThan(f.Time.UtcNow + (2 * Interval));

        // One that fails is followed by another, as every run that fails.
        PolicyCallTestSupport.InterruptAt(f.Owner, RepoOwnerStep.DetachSequenceFileReady);
        await f.AdvanceToNextRunAsync();
        (f.Results[^1].Outcome, f.Owner.IsDetaching).ShouldBe((FileRepoRunOutcome.Failed, true));
        ShouldBeSpread(f.Results[^1].NextRunDue, f.Time.UtcNow, Interval);

        await f.AdvanceToNextRunAsync();
        (f.Results[^1].Outcome, f.Results[^1].HasBackupPolicy, f.Owner.IsDetaching).ShouldBe((FileRepoRunOutcome.Completed, false, false));
        await RepoOwnerTestHarness.WaitUntilAsync(() => f.Owner.BackupTargets.GetChainsToClose() is [{ Failure: not null }]);
        ShouldBeSpread(f.Results[^1].NextRunDue, f.Time.UtcNow, Interval);

        work.Closing = (_, _) => Task.CompletedTask;
        await f.AdvanceToNextRunAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => f.Owner.BackupTargets.GetChainsToClose().Count is 0);

        // The run had only begun to close it.
        await f.AdvanceToNextRunAsync();
        f.Results[^1].NextRunDue.ShouldBeNull();
    }

    // Nothing but a change on the target ends that, so it brings no run by itself.
    [TestMethod]
    public async Task Run_WhoseTargetIsRefusedForItsNumber_IsFollowedByOneADayLater()
    {
        var work = new ScriptedBackupTargetWork { HighestRun = (_, _) => Task.FromResult(RepoBackupTargets.MaxHighestRun + 1) };
        await using var f = await Fixture.OpenUnderPolicyAsync(work: work);
        await f.AdvanceAsync(Settling);

        var run = f.Results.ShouldHaveSingleItem();
        (run.Outcome, run.NextRunDue).ShouldBe((FileRepoRunOutcome.Completed, f.Time.UtcNow + TimeSpan.FromDays(1)));
        run.Targets.Single().Failure.ShouldNotBeNull();
    }

    [TestMethod]
    public async Task WaitingFile_UnderAPolicy_MakesTheNextRunDueOneIntervalLater_AlsoUnderTheManualRule()
    {
        await using var f = await Fixture.OpenUnderPolicyAsync();
        var time = f.Time.UtcNow.UtcDateTime;
        var folder = f.Repo.Layout.Journal.GetWaitingDayFolder(time);

        // The first run starts the base of the target, which is a reason of its own for a run an interval later.
        await f.AdvanceAsync(Settling);
        await f.WaitUntilTargetHasEverythingAsync();

        // Written once the run has consumed what it read, so that the run leaves it.
        f.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.TouchedGroupsTidied)
            {
                folder.Create();
                File.WriteAllBytes(
                    JournalWaitingFileName.ForRun(time, 7).GetFile(folder).PathExport,
                    RepoHousekeepingTestHarness.RecordContent(JournalLine.Delete(f.Repo.CreateExistingFile())));

                f.Owner.Journal.SetWaitingDays([time.Date]);
            }
        };

        await f.AdvanceToNextRunAsync();
        f.Results[^1].SealedRun.ShouldBeNull();
        ShouldBeSpread(f.Results[^1].NextRunDue, f.Time.UtcNow, Interval);
    }

    [TestMethod]
    public void Scheduler_CreatesItsTimerWithNoExecutionContext_AndLeavesTheFlowOfItsCreatorAsItWas()
    {
        var timers = new ContextWatchingClock();

        _ = new RepoHousekeepingScheduler(timers);

        (timers.WasFlowSuppressedAtCreation, ExecutionContext.IsFlowSuppressed()).ShouldBe((true, false));
    }

    [TestMethod]
    public async Task Housekeeping_OnAClockOtherThanTheSystems_NeedsASchedulerOnThatClock_UnderAScheduleThatMakesRuns()
    {
        var repo = new RepoOwnerTestHarness();
        await using var owner = repo.NewOwner(schedule: HousekeepingSchedule.Every(Interval));

        Should.Throw<ArgumentException>(() => new RepoHousekeeping(owner, repo.Time)).ParamName.ShouldBe("scheduler");
    }

    // A clock that notes whether the flow of the execution context was suppressed when a timer was created on it.
    private sealed class ContextWatchingClock : TimeProvider
    {
        public bool WasFlowSuppressedAtCreation { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            WasFlowSuppressedAtCreation = ExecutionContext.IsFlowSuppressed();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    // Moves the clock of a housekeeping harness on, and waits for the runs that this started to return.
    private static async Task AdvanceAsync(RepoHousekeepingTestHarness h, TimeSpan delta)
    {
        h.Time.Advance(delta);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Scheduler!.ActiveRunCount is 0);
    }

    // Checks that a due time is the specified time after the specified moment, lengthened by up to a tenth as the spread lengthens it.
    private static void ShouldBeSpread(DateTimeOffset? due, DateTimeOffset from, TimeSpan time) =>
        due.ShouldNotBeNull().ShouldBeInRange(from + time, from + (time * 1.1));

    // Looks at a weak reference in a frame of its own: what it gets would otherwise be a hidden local of the caller, which a debug build keeps alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<RepoHousekeeping> reference) => reference.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<RepoHousekeeping> MakeInstanceWithARunDue(RepoOwnerTestHarness repo, RepoHousekeepingScheduler scheduler)
    {
        // Never opened, so that nothing of the owner holds it; an operation's note gives it a due time all the same.
        var owner = repo.NewOwner(schedule: HousekeepingSchedule.Every(Interval));
        var instance = new RepoHousekeeping(owner, repo.Time, scheduler: scheduler);

        owner.NoteRunDue(RepoRunDue.LeftByOperation);
        return new WeakReference<RepoHousekeeping>(instance);
    }

    // An owner with a schedule that makes runs, made before it is opened as the repository makes it, with its housekeeping on a scheduler whose timer
    // fires only when the test moves the clock, the transactions over it, and what its events report.
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Lock _sync = new();
        private readonly List<FileRepoRunResult> _results = [];
        private readonly List<RepoHousekeepingOverdueInfo> _overdue = [];

        private Fixture(RepoOwnerTestHarness repo, RepoOwner owner, RepoHousekeepingScheduler scheduler)
        {
            Repo = repo;
            Owner = owner;
            Scheduler = scheduler;
            Run = new RepoHousekeeping(owner, repo.Time, scheduler: scheduler);
            Transactions = RepoTransactionTestHarness.For(repo, owner);

            owner.Events.HousekeepingRunCompleted += result =>
            {
                lock (_sync)
                    _results.Add(result);
            };

            owner.Events.HousekeepingOverdue += overdue =>
            {
                lock (_sync)
                    _overdue.Add(overdue);
            };
        }

        public RepoOwnerTestHarness Repo { get; }

        public RepoOwner Owner { get; }

        public RepoHousekeepingScheduler Scheduler { get; }

        public RepoHousekeeping Run { get; }

        public RepoTransactionTestHarness Transactions { get; }

        public ManualTimeProvider Time => Repo.Time;

        public List<FileRepoRunResult> Results
        {
            get {
                lock (_sync)
                    return [.. _results];
            }
        }

        public List<RepoHousekeepingOverdueInfo> Overdue
        {
            get {
                lock (_sync)
                    return [.. _overdue];
            }
        }

        public static async Task<Fixture> OpenAsync(
            TimeSpan? interval = null,
            DeletedFileRemoval? removalRule = null,
            RepoOwnerTestHarness? repo = null,
            IAbsoluteDirectoryPath? baseDirectory = null,
            RepoHousekeepingScheduler? scheduler = null,
            JournalEngineOptions? journal = null,
            bool open = true,
            bool create = true,
            FileRepoBackupServices? backupServices = null,
            IBackupTargetWork? work = null)
        {
            repo ??= new RepoOwnerTestHarness();

            var owner = repo.NewOwner(
                baseDirectory: baseDirectory, journal: journal, removalRule: removalRule, schedule: HousekeepingSchedule.Every(interval ?? Interval),
                backupServices: backupServices, backupTargetWork: work);

            var fixture = new Fixture(repo, owner, scheduler ?? new RepoHousekeepingScheduler(repo.Time, repo.Time.ManualTimers));

            if (open)
                await owner.OpenAsync(create);

            return fixture;
        }

        // The same over a repository with a backup policy for the target "local". The work on the target is scripted, and succeeds unless the test gives other
        // work.
        public static async Task<Fixture> OpenUnderPolicyAsync(TimeSpan? interval = null, bool hasServices = true, IBackupTargetWork? work = null)
        {
            var repo = new RepoOwnerTestHarness();
            await repo.CreateRepositoryAsync();
            repo.AttachPolicyOnDisk(BackupPolicyTestSupport.NewPolicy("local"));

            var services = hasServices ? new BackupPolicyTestSupport.RecordingProvider().ToServices() : null;
            return await OpenAsync(interval, repo: repo, create: false, backupServices: services, work: work ?? new ScriptedBackupTargetWork());
        }

        // Waits for the pass that a run started, after which the target is no reason for another run.
        public Task WaitUntilTargetHasEverythingAsync() => RepoOwnerTestHarness.WaitUntilAsync(() => !Owner.BackupTargets.IsRunDue);

        // Moves the clock on, and waits for the runs that this started to return, their events included.
        public async Task AdvanceAsync(TimeSpan delta)
        {
            Time.Advance(delta);
            await RepoOwnerTestHarness.WaitUntilAsync(() => Scheduler.ActiveRunCount is 0);
        }

        // Moves the clock on to the time the next run is due, and waits for that run.
        public async Task AdvanceToNextRunAsync()
        {
            int before = Results.Count;
            var due = Run.NextRunDue ?? Results[^1].NextRunDue ?? throw new ShouldAssertException("No run is due.");

            await AdvanceAsync(due > Time.UtcNow ? due - Time.UtcNow : TimeSpan.Zero);
            Results.Count.ShouldBe(before + 1);
        }

        // A transaction that adds a file and commits.
        public async ValueTask CommitAsync()
        {
            var (transaction, _) = await Transactions.OpenTransactionAsync();
            (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        }

        // A transaction that deletes an existing file and commits, with the file's lock held while it commits if the test asks.
        public async Task<FileId> DeleteAsync(bool holdLock = false)
        {
            var file = new FileId(Repo.CreateExistingFile());
            var transaction = Transactions.Begin();
            await transaction.DeleteAsync(file);

            if (holdLock)
            {
                using (await Owner.FileLocks.LockAsync(file.Guid))
                    (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
            }
            else
            {
                (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
            }

            return file;
        }

        public ValueTask DisposeAsync() => Owner.DisposeAsync();
    }
}
