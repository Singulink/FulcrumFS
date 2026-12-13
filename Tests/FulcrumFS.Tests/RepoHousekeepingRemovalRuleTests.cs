using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The removal rule and the cut-off it gives a run (the plan's 7.4): each member with a deletion just inside and just outside what it releases, the
// callback of the rule for an external backup and when it is asked, the cut-off that only the manual rule takes, and what a call and a dispose made
// from inside the callback do (the plan's 7.7 and 7.8).
[PrefixTestClass]
public sealed class RepoHousekeepingRemovalRuleTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // The rule

    [TestMethod]
    public void Rule_RefusesANegativeDelayOrMinimumAge_AndIsWrittenAsThePublicOptionIs()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => DeletedFileRemoval.After(TimeSpan.FromTicks(-1)));
        Should.Throw<ArgumentOutOfRangeException>(() => DeletedFileRemoval.OnceBackedUp(_ => default, TimeSpan.FromTicks(-1)));
        Should.Throw<ArgumentNullException>(() => DeletedFileRemoval.OnceBackedUp(null!));

        (DeletedFileRemoval.After(TimeSpan.FromDays(7)).ToString(), DeletedFileRemoval.AtCommit.ToString(), DeletedFileRemoval.Manual.ToString())
            .ShouldBe(("After(7.00:00:00)", "AtCommit", "Manual"));
        (DeletedFileRemoval.OnceBackedUp(_ => default).ToString(), DeletedFileRemoval.OnceBackedUp(_ => default, Hour).ToString())
            .ShouldBe(("OnceBackedUp", "OnceBackedUp(minimumAge: 01:00:00)"));

        DeletedFileRemoval.Manual.TakesCutOff.ShouldBeTrue();
        DeletedFileRemoval.AtCommit.TakesCutOff.ShouldBeFalse();
    }

    // After a delay

    [TestMethod]
    public async Task After_ReleasesADeletionOnceItIsAsOldAsTheDelay_CountedFromTheEndOfTheSecondItWasRecordedIn()
    {
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.After(Hour));
        var (filed, released) = (h.CreateFile(), h.CreateFile());

        // Recorded in the middle of a second, so taken as recorded at the end of it.
        var second = h.UtcNow;
        h.Time.Advance(TimeSpan.FromMilliseconds(500));
        await h.CommittedAsync(adds: 0, filed);

        // Just outside: the deletion is older than the delay by more than half a second, and not by the whole second it was recorded in.
        h.Time.UtcNow = second + Hour + Second - TimeSpan.FromTicks(1);

        var outside = await CallAsync(h);

        outside.CutOff.ShouldBe(RepoRunCutOff.At(h.UtcNow - Hour));
        (outside.Steps!.DeletionsFiled, outside.FilesRemoved, h.WhereIs(filed)).ShouldBe((1, 0, "files"));

        // Just inside: the waiting file it was filed in is due.
        h.Time.Advance(TimeSpan.FromTicks(1));

        var inside = await CallAsync(h);

        (inside.Steps!.WaitingFilesRead, inside.FilesRemoved, h.WhereIs(filed)).ShouldBe((1, 1, "gone"));

        // A deletion that is read from the journal just inside is released by the run that reads it, and filed nowhere.
        var later = h.UtcNow.AddMinutes(5);
        h.Time.UtcNow = later;
        await h.CommittedAsync(adds: 0, released);
        h.Time.UtcNow = later + Hour + Second;

        var direct = await CallAsync(h);

        (direct.Steps!.DeletionsFiled, direct.FilesRemoved, h.WhereIs(released)).ShouldBe((0, 1, "gone"));
    }

    [TestMethod]
    public async Task After_WithADelayLongerThanTheClockReachesBack_ReleasesNothing_AndFailsNothing()
    {
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.After(TimeSpan.MaxValue));
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(Day);

        var result = await CallAsync(h);

        (result.Outcome, result.RemovalCutoffFailure, result.FilesRemoved, result.Steps!.DeletionsFiled, h.WhereIs(deleted))
            .ShouldBe((FileRepoRunOutcome.Completed, null, 0, 1, "files"));
        result.CutOff.Instant.ShouldBe(DateTime.MinValue);
    }

    // At commit

    [TestMethod]
    public async Task AtCommit_MakesEveryDeletionDue_WithNoComparisonOfTimes_AndTheRunFilesNothing()
    {
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (waiting, committed) = (h.CreateFile(), h.CreateFile());

        // A waiting file of an earlier rule, and a deletion committed just now. Then the clock is stepped back a day.
        h.WriteWaiting(h.UtcNow, 7, waiting);
        h.NoteWaitingDays();
        await h.CommittedAsync(adds: 0, committed);

        h.Time.Advance(-Day);

        var result = await CallAsync(h);

        (result.CutOff, result.FilesRemoved, result.Steps!.DeletionsFiled, result.Steps.WaitingFilesWritten)
            .ShouldBe((RepoRunCutOff.Everything, 2, 0, 0));
        (h.WhereIs(waiting), h.WhereIs(committed)).ShouldBe(("gone", "gone"));

        // "Everything" is shown as the start of the run, which is no bound: both deletions were recorded a day after it.
        result.RemovalCutoff.ShouldBe(result.StartedAt);
        h.WaitingFiles().ShouldBeEmpty();
    }

    // Manual

    [TestMethod]
    public async Task Manual_RemovesOnlyByTheCutOffACallGives_AndACallWithoutOneOrWithNoneRemovesNothing()
    {
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.Manual);
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(Day);

        var without = await CallAsync(h);
        var none = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (without.CutOff, without.FilesRemoved, without.Steps!.DeletionsFiled).ShouldBe((RepoRunCutOff.None, 0, 1));
        (none.CutOff, none.FilesRemoved, h.WhereIs(deleted)).ShouldBe((RepoRunCutOff.None, 0, "files"));

        // A scheduled run removes nothing either: only a call gives a cut-off.
        var scheduled = (await h.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldNotBeNull();

        (scheduled.CutOff, scheduled.FilesRemoved).ShouldBe((RepoRunCutOff.None, 0));

        // An instant later than now is taken as now.
        var result = await h.Run.RunAsync(RepoRunCutOff.At(h.UtcNow.AddDays(30))).WaitAsync(Timeout);

        (result.CutOff, result.FilesRemoved, h.WhereIs(deleted)).ShouldBe((RepoRunCutOff.At(h.UtcNow), 1, "gone"));
    }

    [TestMethod]
    public async Task Manual_ACallWithoutACutOffJoinsAWaitingCallWithNone()
    {
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.Manual);
        var gate = h.HoldAt(RepoHousekeepingStep.CheckedAndFinished);

        var first = h.Run.RunAsync(h.Due);
        gate.WaitUntilReached();

        var none = h.Run.RunAsync(RepoRunCutOff.None);
        var without = h.Run.RunAsync();

        gate.Open();

        var results = await Task.WhenAll(first, none, without).WaitAsync(Timeout);

        results[2].ShouldBeSameAs(results[1]);
        results[1].ShouldNotBeSameAs(results[0]);
    }

    // A cut-off given to a run

    [TestMethod]
    [DataRow("After")]
    [DataRow("OnceBackedUp")]
    [DataRow("AtCommit")]
    public async Task Call_ThatNamesACutOff_WhereTheRuleIsNotManual_ThrowsAndNamesTheSetting_AndMakesNoRun(string rule)
    {
        await using var h = await CreateAsync(removalRule: GetRule(rule));

        foreach (var cutOff in new[] { h.Due, RepoRunCutOff.None, RepoRunCutOff.Everything })
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(h.Run.RunAsync(cutOff));

            error.Message.ShouldContain("DeletedFileRemoval");
            error.Message.ShouldContain(h.Run.RemovalRule.ToString());
        }

        // The steps alone refuse it as well, so no run ever removes by two rules.
        await Should.ThrowAsync<InvalidOperationException>(h.Run.RunStepsAsync(h.Due).AsTask());

        h.Run.LastRun.ShouldBeNull();

        // Without a cut-off the call goes by the rule.
        (await CallAsync(h)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    [TestMethod]
    public async Task Call_ThatNamesACutOff_WhereTheRuleIsNotManual_ThrowsUnderABackupPolicyToo()
    {
        await using var h = await CreateUnderPolicyAsync(DeletedFileRemoval.After(Hour));

        await Should.ThrowAsync<InvalidOperationException>(h.Run.RunAsync(RepoRunCutOff.None));

        // Under the manual rule the same call is made, and the run stops for the policy.
        await using var manual = await CreateUnderPolicyAsync(DeletedFileRemoval.Manual);

        (await manual.Run.RunAsync(manual.Due).WaitAsync(Timeout)).Outcome.ShouldBe(FileRepoRunOutcome.BackupNotConfigured);
    }

    [TestMethod]
    public async Task ScheduledRun_GoesByTheRuleOfTheInstance()
    {
        await using var h = await CreateAsync(removalRule: DeletedFileRemoval.After(Hour));
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(Hour + Second);

        var result = (await h.Run.TryRunScheduledAsync().WaitAsync(Timeout)).ShouldNotBeNull();

        (result.Trigger, result.CutOff, result.FilesRemoved, h.WhereIs(deleted))
            .ShouldBe((FileRepoRunTrigger.Scheduled, RepoRunCutOff.At(h.UtcNow - Hour), 1, "gone"));
    }

    // Once backed up: what the answer releases

    [TestMethod]
    public async Task OnceBackedUp_ReleasesADeletionOnceABackupThatStartedInALaterSecondHasCompleted()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();

        // The deletion is recorded in the middle of a second.
        var second = h.UtcNow;
        h.Time.Advance(TimeSpan.FromMilliseconds(500));
        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(TimeSpan.FromMinutes(1));

        // A backup that started before the deletion does not hold the deletion's protection.
        backup.LastStart = second.AddMilliseconds(300);

        var before = await CallAsync(h);

        (before.CutOff, before.FilesRemoved, before.Steps!.DeletionsFiled, h.WhereIs(deleted))
            .ShouldBe((RepoRunCutOff.At(second.AddMilliseconds(300)), 0, 1, "files"));

        // Nor does one that started after it within the same second: a file added after that backup began and deleted within the second would
        // not be in it.
        backup.LastStart = second.AddMilliseconds(700);

        var sameSecond = await CallAsync(h);

        (sameSecond.CutOff, sameSecond.FilesRemoved, h.WhereIs(deleted)).ShouldBe((RepoRunCutOff.At(second.AddMilliseconds(700)), 0, "files"));

        // One that started in the next second does.
        backup.LastStart = second + Second;

        var after = await CallAsync(h);

        (after.CutOff, after.FilesRemoved, after.RemovalCutoffFailure, h.WhereIs(deleted))
            .ShouldBe((RepoRunCutOff.At(second + Second), 1, null, "gone"));

        // Once a run, each time: the later runs had only the day folder to ask for.
        backup.Asks.ShouldBe(3);
    }

    [TestMethod]
    public async Task OnceBackedUp_WithAMinimumAge_ReleasesADeletionOnlyWhenItIsBackedUpAndOldEnough()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule(minimumAge: Hour));
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        var recorded = h.UtcNow;

        // Backed up, and too young.
        h.Time.Advance(TimeSpan.FromMinutes(10));
        backup.LastStart = recorded.AddMinutes(5);

        var tooYoung = await CallAsync(h);

        (tooYoung.CutOff, tooYoung.FilesRemoved, h.WhereIs(deleted)).ShouldBe((RepoRunCutOff.At(h.UtcNow - Hour), 0, "files"));

        // Old enough, and not backed up.
        h.Time.Advance(2 * Hour);
        backup.LastStart = recorded.AddMinutes(-1);

        var notBackedUp = await CallAsync(h);

        (notBackedUp.CutOff, notBackedUp.FilesRemoved, h.WhereIs(deleted)).ShouldBe((RepoRunCutOff.At(recorded.AddMinutes(-1)), 0, "files"));

        // Both.
        backup.LastStart = recorded.AddMinutes(5);

        var both = await CallAsync(h);

        (both.CutOff, both.FilesRemoved, h.WhereIs(deleted)).ShouldBe((RepoRunCutOff.At(recorded.AddMinutes(5)), 1, "gone"));
    }

    // Once backed up: an answer that removes nothing

    [TestMethod]
    public async Task OnceBackedUp_ThatAnswersNull_GivesNoCutOff_AndTheRunMakesItsOtherSteps()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(Day);

        var result = await CallAsync(h);

        (result.Outcome, result.CutOff, result.RemovalCutoffFailure, result.Steps!.HasAskedLastBackupStart)
            .ShouldBe((FileRepoRunOutcome.Completed, RepoRunCutOff.None, null, true));
        (result.Steps.HasCut, result.Steps.DeletionsFiled, result.FilesRemoved, result.UnconsumedJournalLength, h.WhereIs(deleted))
            .ShouldBe((true, 1, 0, 0, "files"));
    }

    [TestMethod]
    public async Task OnceBackedUp_ThatThrows_ReleasesNothing_ReportsTheFailure_AndTheRunMakesItsOtherSteps()
    {
        var backup = new Backup { Failure = new TimeoutException("The backup server does not answer.") };
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(Day);
        backup.LastStart = h.Time.GetUtcNow();

        var result = await CallAsync(h);

        (result.Outcome, result.CutOff, result.ConsecutiveFailures).ShouldBe((FileRepoRunOutcome.Completed, RepoRunCutOff.None, 0));
        result.RemovalCutoffFailure.ShouldBeSameAs(backup.Failure);
        (result.Steps!.HasCut, result.Steps.DeletionsFiled, result.FilesRemoved, result.UnconsumedJournalLength, h.WhereIs(deleted))
            .ShouldBe((true, 1, 0, 0, "files"));

        // The next run asks again.
        backup.Failure = null;

        var next = await CallAsync(h);

        (next.RemovalCutoffFailure, next.FilesRemoved, h.WhereIs(deleted)).ShouldBe((null, 1, "gone"));
    }

    [TestMethod]
    public async Task OnceBackedUp_ThatAnswersATimeLaterThanNow_ReleasesNothing_AndReportsTheFailure()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(Day);
        backup.LastStart = h.Time.GetUtcNow().AddTicks(1);

        var result = await CallAsync(h);

        (result.Outcome, result.CutOff, result.FilesRemoved, h.WhereIs(deleted))
            .ShouldBe((FileRepoRunOutcome.Completed, RepoRunCutOff.None, 0, "files"));
        result.RemovalCutoffFailure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("later than the time of the run");

        // An answer of the moment the run is made is not later than it.
        backup.LastStart = h.Time.GetUtcNow();

        (await CallAsync(h)).ShouldSatisfyAllConditions(
            next => next.RemovalCutoffFailure.ShouldBeNull(),
            next => next.FilesRemoved.ShouldBe(1));
    }

    // Once backed up: when the callback is asked

    [TestMethod]
    public async Task OnceBackedUp_IsNotAskedWhenNothingNeedsACutOff_AndOnceARunWhenSomethingDoes()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule(), options: new RepoHousekeepingOptions { FileLockWait = TimeSpan.Zero });
        var (stuck, other) = (h.CreateFile(), h.CreateFile());

        // A journal that holds nothing.
        var nothing = await CallAsync(h);

        (backup.Asks, nothing.Steps!.HasAskedLastBackupStart, nothing.Steps.HasCut).ShouldBe((0, false, false));

        // A deletion in the active segment, and a day folder as well: asked once.
        await h.CommittedAsync(adds: 0, other);
        h.WriteWaiting(h.UtcNow.AddDays(-1), 7, h.CreateFile());
        h.NoteWaitingDays();
        h.Time.Advance(2 * Second);

        await h.CommittedAsync(adds: 0, stuck);
        h.Time.Advance(2 * Second);
        backup.LastStart = h.Time.GetUtcNow();

        FileRepoRunResult released;

        // Something holds the lock of one of the files, so that its deletion is released and not finished: a P line that any run acts on.
        using (await h.Owner.FileLocks.LockAsync(stuck))
            released = await CallAsync(h);

        (backup.Asks, released.FilesRemoved, released.Steps!.BusyFiles).ShouldBe((1, 2, 1));
        h.ReleasedDeletions().ShouldBe([stuck]);

        // The run could not look at that group, so the next run may find its file still readable, which only a run with a cut-off carries
        // out: it asks. This time the group cannot be moved, and is stuck.
        h.Owner.Groups.MovingHook = moving =>
        {
            if (moving == stuck)
                throw new IOException("A reader holds a file of the group open.");
        };

        var held = await CallAsync(h);

        (backup.Asks, held.Steps!.StuckGroups, h.WhereIs(stuck)).ShouldBe((2, 1, "files, marked"));

        // A group that is stuck needs no cut-off: every run tries its move again, and none asks.
        var again = await CallAsync(h);

        (backup.Asks, again.Steps!.HasCut, again.Steps.StuckGroups, again.CutOff).ShouldBe((2, true, 1, RepoRunCutOff.None));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnceBackedUp_IsAskedForTheDeletionsThatASessionStartCarried_WhichTheRunMeetsForTheFirstTime(bool newProcess)
    {
        var backup = new Backup();
        var first = await CreateAsync(removalRule: backup.Rule());
        var deleted = first.CreateFile();

        await first.CommittedAsync(adds: 0, deleted);
        first.Time.Advance(2 * Second);
        backup.LastStart = first.Time.GetUtcNow();

        // No run has read the deletion when the session ends. The next session start carries it, and leaves the segment empty.
        if (!newProcess)
            await first.LoseAndRetakeLockAsync();

        await using var h = newProcess ? await first.RestartAsync() : first;

        var result = await CallAsync(h);

        // The backup holds the file, so the first run removes it: it is not filed to wait for the next backup.
        (backup.Asks, result.FilesRemoved, result.Steps!.DeletionsFiled, h.WhereIs(deleted)).ShouldBe((1, 1, 0, "gone"));

        // Nothing is left that a cut-off could release.
        (await CallAsync(h)).Steps!.HasAskedLastBackupStart.ShouldBeFalse();
        backup.Asks.ShouldBe(1);
    }

    [TestMethod]
    public async Task OnceBackedUp_WhoseAnswerIsCompletedOnAThreadOfTheApplication_DoesNotGoOnWithTheRunInsideThatCompletion()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int completingThread = 0;
        bool wentOnInside = false;

        // What waits for this task goes on inside the call that completes it, unless it sees to it that it does not.
        var answer = new TaskCompletionSource();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);
        backup.LastStart = h.Time.GetUtcNow();

        backup.Inside = _ =>
        {
            asked.SetResult();
            return answer.Task;
        };

        h.Run.StepHook = (_, _) =>
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref completingThread))
                wentOnInside = true;
        };

        var call = h.Run.RunAsync();
        await asked.Task.WaitAsync(Timeout);

        // A thread of the application's own completes the answer, as a host does that completes it inside a lock of its own.
        var completing = new Thread(() =>
        {
            Volatile.Write(ref completingThread, Environment.CurrentManagedThreadId);
            answer.SetResult();
            Volatile.Write(ref completingThread, 0);
        });

        completing.Start();
        completing.Join();

        var result = await call.WaitAsync(Timeout);

        (result.Outcome, result.FilesRemoved, wentOnInside).ShouldBe((FileRepoRunOutcome.Completed, 1, false));
    }

    [TestMethod]
    public async Task OnceBackedUp_IsAskedForADeletionThatWaitedForAnAddWhichHasFinished()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule(), options: new RepoHousekeepingOptions { FileLockWait = TimeSpan.Zero });
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);
        backup.LastStart = h.Time.GetUtcNow();

        // The deletion is released and not finished.
        using (await h.Owner.FileLocks.LockAsync(deleted))
            await CallAsync(h);

        // The journal holds nothing but that line, and the callback is asked for it. With no backup to name, the run has no cut-off: it finds
        // the file still readable and carries its deletion again, as only a run with a cut-off takes it away.
        backup.LastStart = null;

        var withoutCutOff = await CallAsync(h);

        (backup.Asks, withoutCutOff.Steps!.NotReleased, h.WhereIs(deleted)).ShouldBe((2, 1, "files"));

        // The callback is asked again by the next run, and its answer takes the file away.
        backup.LastStart = h.Time.GetUtcNow();

        var withCutOff = await CallAsync(h);

        (backup.Asks, withCutOff.FilesRemoved, h.WhereIs(deleted)).ShouldBe((3, 1, "gone"));
        h.ReleasedDeletions().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task OnceBackedUp_IsAskedForTheInputOfARunThatStoppedAfterItsCut()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        // A run that is interrupted once it has read its input, before anything is filed or consumed.
        h.CrashAt(RepoHousekeepingStep.InputRead);

        (await CallAsync(h)).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        (backup.Asks, h.Journal.GetRunWork([]).SegmentHoldsLine, h.WaitingDays().Count).ShouldBe((1, false, 0));

        // The segment that its cut closed is input that no run has consumed, and may hold a deletion met for the first time.
        h.Run.StepHook = null;
        backup.LastStart = h.Time.GetUtcNow();

        var next = await CallAsync(h);

        (backup.Asks, next.FilesRemoved, h.WhereIs(deleted)).ShouldBe((2, 1, "gone"));
    }

    [TestMethod]
    public async Task OnceBackedUp_IsNeverAskedUnderABackupPolicy()
    {
        var backup = new Backup { LastStart = RepoOwnerTestHarness.StartTime };
        await using var h = await CreateUnderPolicyAsync(backup.Rule());

        await h.CommittedAsync(adds: 1);

        var result = await CallAsync(h);

        (result.Outcome, result.CutOff, backup.Asks).ShouldBe((FileRepoRunOutcome.BackupNotConfigured, RepoRunCutOff.None, 0));
    }

    [TestMethod]
    public async Task OnceBackedUp_IsAwaitedWithTheRunsToken_WhoseCancellationEndsTheRunAndIsNoFailureOfTheCallback()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        using var cancellation = new CancellationTokenSource();

        await h.CommittedAsync(adds: 1);

        // The only caller leaves while the callback waits.
        backup.Inside = async token =>
        {
            await cancellation.CancelAsync();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };

        await Should.ThrowAsync<OperationCanceledException>(h.Run.RunAsync(cancellation.Token).WaitAsync(Timeout));
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Run.LastRun is not null);

        var result = h.Run.LastRun!;

        (result.Outcome, result.RemovalCutoffFailure, result.Steps!.HasAskedLastBackupStart, backup.Token.IsCancellationRequested)
            .ShouldBe((FileRepoRunOutcome.Canceled, null, true, true));
    }

    // Once backed up: calls and a dispose from inside the callback

    [TestMethod]
    public async Task Call_FromInsideTheCallback_Throws_WhereverTheCallbackMakesIt_AndTheRunGoesOn()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();
        var errors = new List<Exception>();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);
        backup.LastStart = h.Time.GetUtcNow();

        backup.Inside = async token =>
        {
            h.Owner.IsInsideRunCallback.ShouldBeTrue();

            errors.Add(await Should.ThrowAsync<InvalidOperationException>(h.Run.RunAsync(token)));

            // From work that the callback awaits on another thread, which its flow of execution reaches.
            errors.Add(await Should.ThrowAsync<InvalidOperationException>(Task.Run(() => h.Run.RunAsync(token), token)));
        };

        var result = await CallAsync(h);

        errors.Count.ShouldBe(2);
        errors.ShouldAllBe(error => error.Message.Contains("wait for itself"));
        (result.Outcome, result.RemovalCutoffFailure, result.FilesRemoved, h.WhereIs(deleted)).ShouldBe((FileRepoRunOutcome.Completed, null, 1, "gone"));
        h.Owner.IsInsideRunCallback.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Events_ThatAnOperationInsideTheCallbackWouldRaise_AreNotRaisedThere_AndTheRunRaisesThemOnceItIsOver()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var name = new Journal.JournalLostFileName(Journal.JournalTransactionId.Create(), h.Time.GetUtcNow().UtcDateTime);
        int raised = 0;
        int raisedInside = -1;
        bool? insideInHandler = null;

        await h.CommittedAsync(adds: 1);

        h.Owner.Events.CorruptionDetected = _ =>
        {
            insideInHandler = h.Owner.IsInsideRunCallback;
            Interlocked.Increment(ref raised);
        };

        backup.Inside = _ =>
        {
            // What an operation of the application does at its end, such as a commit of another transaction that the callback makes.
            h.Owner.ReportDamagedLostFile(name);
            h.Owner.Events.RaiseQueued();
            raisedInside = Volatile.Read(ref raised);

            return Task.CompletedTask;
        };

        var result = await CallAsync(h);

        // No handler runs inside a run: what was queued waited for the run's own raising.
        (result.Outcome, backup.Asks, raisedInside, raised, insideInHandler).ShouldBe((FileRepoRunOutcome.Completed, 1, 0, 1, false));
    }

    [TestMethod]
    public async Task OwnCorruption_OfAnOperationInsideTheCallback_IsQueued_AndTheRunRaisesIt_WithWhatItsHandlerThrowsInItsResult()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var damage = new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, FileId.CreateSequential(), "thumb", "thumb.x.alias");
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<(RepoCorruptionKind Kind, FileId? FileId, string? VariantId, string Message, bool Inside)>();
        int queuedInside = -1;

        await h.CommittedAsync(adds: 1);

        h.Owner.Events.CorruptionDetected = info =>
        {
            raised.Add((info.Kind, info.FileId, info.VariantId, info.Message, h.Owner.IsInsideRunCallback));
            throw thrown;
        };

        backup.Inside = _ =>
        {
            // What a variant operation that the callback makes does at its end: its own event would be raised, and its handler's exception thrown.
            h.Owner.Events.RaiseOwnCorruption([damage], isCallFailing: false);
            queuedInside = h.Owner.NoticeCount;

            return Task.CompletedTask;
        };

        var result = await CallAsync(h);

        (result.Outcome, queuedInside, h.Owner.NoticeCount).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        raised.ShouldBe([(RepoCorruptionKind.MalformedAlias, damage.FileId, "thumb", damage.Message, false)]);
        result.EventHandlerExceptions.ShouldBe([thrown]);
    }

    [TestMethod]
    public async Task Call_FromAHandlerOfTheEvent_AndFromWorkTheCallbackStartedThatGoesOnAfterIt_IsAnOrdinaryOne()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var release = new TaskCompletionSource();
        Task<FileRepoRunResult>? afterwards = null;
        FileRepoRunResult? fromHandler = null;
        bool? insideInHandler = null;
        int handled = 0;

        await h.CommittedAsync(adds: 1);

        backup.Inside = _ =>
        {
            afterwards ??= Task.Run(async () =>
            {
                await release.Task;
                return await h.Run.RunAsync();
            });

            return Task.CompletedTask;
        };

        h.Owner.Events.HousekeepingRunCompleted = result =>
        {
            if (Interlocked.Increment(ref handled) is not 1)
                return;

            insideInHandler = h.Owner.IsInsideRunCallback;

            // A call from the handler makes a run of its own.
            fromHandler = h.Run.RunAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
        };

        var first = await CallAsync(h);

        (first.Outcome, insideInHandler, fromHandler?.Outcome).ShouldBe((FileRepoRunOutcome.Completed, false, FileRepoRunOutcome.Completed));

        release.SetResult();

        (await afterwards.ShouldNotBeNull().WaitAsync(Timeout)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    [TestMethod]
    public async Task Dispose_FromInsideTheCallback_ReturnsAtOnce_AndTheLockIsGivenUpWhenTheRunHasReturned()
    {
        var backup = new Backup();
        await using var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();
        bool? completedAtOnce = null;
        bool? heldAfterDispose = null;

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);
        backup.LastStart = h.Time.GetUtcNow();

        backup.Inside = async token =>
        {
            var dispose = h.Owner.DisposeAsync();

            completedAtOnce = dispose.IsCompleted;
            await dispose;

            // The run is waiting for this callback: it has not returned, and the lock is still held.
            heldAfterDispose = h.Owner.IsLockHeld;

            // The dispose cancelled the run, which the callback observes.
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };

        var result = await CallAsync(h);

        (completedAtOnce, heldAfterDispose, h.Owner.IsDisposed).ShouldBe((true, true, true));
        (result.Outcome, result.RemovalCutoffFailure, h.WhereIs(deleted)).ShouldBe((FileRepoRunOutcome.Disposed, null, "files"));

        // Once the run has returned the lock is given up, and another instance takes it.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.IsLockHeld);

        await using var other = h.Owners.NewOwner();
        await other.OpenAsync(create: false);

        other.IsLockHeld.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Dispose_FromOutside_AfterOneFromInsideTheCallback_ReturnsOnlyOnceTheLockIsGivenUp()
    {
        var backup = new Backup();
        var h = await CreateAsync(removalRule: backup.Rule());
        var deleted = h.CreateFile();
        var disposedInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);

        // The callback disposes the instance and goes on, with a second dispose from inside, which returns at once as well. It answers in the
        // end, without an exception.
        backup.Inside = async _ =>
        {
            await h.Owner.DisposeAsync();
            await h.Owner.DisposeAsync();

            disposedInside.SetResult();
            await goOn.Task;
        };

        var call = h.Run.RunAsync();
        await disposedInside.Task.WaitAsync(Timeout);

        // A dispose from outside, as the end of an "await using" makes it: it waits for the lock to be given up, which waits for the run.
        var outside = h.Owner.DisposeAsync().AsTask();

        await Task.Delay(50);
        (outside.IsCompleted, h.Owner.IsLockHeld).ShouldBe((false, true));

        goOn.SetResult();
        await outside.WaitAsync(Timeout);

        h.Owner.IsLockHeld.ShouldBeFalse();

        // The run sees the dispose once the callback has answered, whatever the answer leaves it to do.
        var result = await call.WaitAsync(Timeout);

        (result.Outcome, h.WhereIs(deleted)).ShouldBe((FileRepoRunOutcome.Disposed, "files"));
    }

    private static DeletedFileRemoval GetRule(string name) => name switch
    {
        "After" => DeletedFileRemoval.After(Hour),
        "OnceBackedUp" => DeletedFileRemoval.OnceBackedUp(_ => default),
        "AtCommit" => DeletedFileRemoval.AtCommit,
        _ => DeletedFileRemoval.Manual,
    };

    private static Task<FileRepoRunResult> CallAsync(RepoHousekeepingTestHarness h) => h.Run.RunAsync().WaitAsync(Timeout);

    // A repository with a backup policy attached, as far as an owner knows one: the info file says so.
    private static async Task<RepoHousekeepingTestHarness> CreateUnderPolicyAsync(DeletedFileRemoval removalRule)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        owners.Layout.ReadInfoFile().WithBackupPolicyAttached(true).Write(owners.BaseDirectory);

        var owner = owners.NewOwner(removalRule: removalRule);
        await owner.OpenAsync(create: false);

        return Over(owners, owner);
    }

    // An external backup as the callback of the removal rule sees it: the start of the last backup that completed, or a failure, and what the
    // callback does before it answers.
    private sealed class Backup
    {
        private int _asks;

        public DateTimeOffset? LastStart { get; set; }

        public Exception? Failure { get; set; }

        public Func<CancellationToken, Task>? Inside { get; set; }

        public int Asks => Volatile.Read(ref _asks);

        // The token that the callback was last asked with.
        public CancellationToken Token { get; private set; }

        public DeletedFileRemoval Rule(TimeSpan minimumAge = default) => DeletedFileRemoval.OnceBackedUp(GetLastStartAsync, minimumAge);

        private async ValueTask<DateTimeOffset?> GetLastStartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asks);
            Token = cancellationToken;

            if (Inside is { } inside)
                await inside(cancellationToken);

            if (Failure is { } failure)
                throw failure;

            return LastStart;
        }
    }
}
