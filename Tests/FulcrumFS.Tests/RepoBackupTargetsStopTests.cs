using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// What the end of a session, a session start, a dispose and a change of the policy do to the workers of the backup targets while a pass runs, blocks, fails or is
// inside the gate (the plan's 9.1 and 9.3): each of them waits for what is inside the gate and for no pass, and nothing that a cancelled pass does afterwards
// changes the repository. Every one of these waits has a bound, so a deadlock fails its test.
[PrefixTestClass]
public sealed class RepoBackupTargetsStopTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    public required TestContext TestContext { get; set; }

    // A session

    [TestMethod]
    public async Task SessionEnd_CancelsEveryPass_AndTheNextSessionWaitsForNoneOfThem()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        var blocked = h.Work.HoldNext("offsite");
        h.CompleteRun(2);
        var pass = await hanging.EnteredAsync();
        var other = await blocked.EnteredAsync();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        (pass.CancellationToken.IsCancellationRequested, other.CancellationToken.IsCancellationRequested).ShouldBe((true, true));
        Should.Throw<OperationCanceledException>(() => pass.EnterGate());

        // The pass that hangs is still there when the next session has started. What it writes then is refused.
        await EnsureLockAsync(h);
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, 1));
        h.StatusOf("local").Failure.ShouldBeNull();
        await Should.ThrowAsync<OperationCanceledException>(() => ScriptedBackupTargetWork.ApplyAsync(pass, ChangeSet(2)));
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(1);

        // Its target has to wait for it, since it holds the writer of the chain. The run that comes meanwhile is made up for once it has returned.
        h.CompleteRun(3);
        await h.SettleAsync(3, "offsite");
        h.Work.RunsOf("local").ShouldBe([1, 2]);
        hanging.Release();
        await h.SettleAsync(3, "local");
        h.Work.RunsOf("local").ShouldBe([1, 2, 3]);
        h.StatusOf("local").Failure.ShouldBeNull();
    }

    [TestMethod]
    public async Task SessionStart_WaitsForWhatIsInsideTheGate()
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        var pass = await held.EnteredAsync();
        var entry = pass.EnterGate();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        bool isWritten = false;

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdWriting)
                isWritten = true;
        };

        var start = EnsureLockAsync(h);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.IsTakeInProgress);
        await Task.Delay(100, TestContext.CancellationToken);
        (start.IsCompleted, isWritten).ShouldBe((false, false));

        // An entry can be given up twice, and is one entry.
        entry.Dispose();
        entry.Dispose();
        await start;
        isWritten.ShouldBeTrue();
        held.Release();
    }

    [TestMethod]
    public async Task SessionStart_DoesNotForgetThatATargetMayLackTheValuesOfThePolicy()
    {
        await using var h = await OpenWithChainsAsync("local");
        h.Targets.IsWorkDue.ShouldBeFalse();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await EnsureLockAsync(h);
        h.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 1));
        h.Targets.IsWorkDue.ShouldBeTrue();

        // A run that has nothing to report visits the target all the same.
        h.CompleteRun(1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsWorkDue);
        h.Work.RunsOf("local").ShouldBe([1, 1]);
    }

    [TestMethod]
    public async Task Run_WhoseSessionHasEnded_StartsNothing()
    {
        await using var h = await OpenWithChainsAsync("local");
        h.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            h.Owner.StartTargetWork(run!, ChangeSet(2), []);
        }

        await EnsureLockAsync(h);
        h.Work.RunsOf("local").ShouldBe([1]);
    }

    [TestMethod]
    public async Task PassThatWasToFollowACancelledOne_IsNotMadeInTheNextSession_BeforeARunHasCompleted()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await hanging.EnteredAsync();
        await RestartSessionAsync(h);

        // The run asks for a pass, which has to wait for the cancelled one, and the session ends before it can start.
        h.CompleteRun(3);
        await h.SettleAsync(3, "offsite");
        await RestartSessionAsync(h);
        hanging.Release();

        // The cancelled one has returned once the next can start.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Work.IsRunning("local"));
        await Task.Delay(100, TestContext.CancellationToken);
        h.Work.RunsOf("local").ShouldBe([1, 2]);

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            h.CompleteRun(4);
            return h.StateOf("local").AppliedThroughRun is 4;
        });
    }

    [TestMethod]
    public async Task CancelledPass_SaysNothingMoreOfItsChain()
    {
        await using var h = await OpenWithChainsAsync("local");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        var pass = await hanging.EnteredAsync();
        pass.ReportChain(new BackupChainReport { ChainBytes = 1 });
        h.StatusOf("local").ChainBytes.ShouldBe(1);

        await RestartSessionAsync(h);
        pass.ReportChain(new BackupChainReport { ChainBytes = 2 });
        h.StatusOf("local").ChainBytes.ShouldBeNull();
        hanging.Release();
    }

    [TestMethod]
    public async Task ProviderThatAnswersAfterThePassWasCancelled_HasItsTargetNotUsed()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Provider.Inside = async (target, _) =>
        {
            if (target is "local")
            {
                asked.TrySetResult();
                await answer.Task;
            }
        };

        h.CompleteRun(2);
        await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        await RestartSessionAsync(h);
        h.CompleteRun(3);
        answer.SetResult();

        // The next pass follows the cancelled one, which has not come to the target.
        await h.SettleAsync(3, "local");
        h.Work.RunsOf("local").ShouldBe([1, 3]);
    }

    // The change of the kind is that of another instance, whose cursor for the new kind the old pass must not take for its own.
    [TestMethod]
    public async Task CancelledPass_OfATargetWhoseContentHasChanged_SeesNothingOfTheNewOne()
    {
        await using var h = await OpenWithChainsAsync("local");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        var pass = await hanging.EnteredAsync();
        pass.Position.Cursor.ShouldNotBeNull();
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        var target = new BackupPolicyTarget("local") { Content = BackupTargetContent.DeletedFilesOnly };
        h.Repo.AttachPolicyOnDisk(new BackupPolicy(Month, target) { TimeValidation = BackupTimeValidation.SystemClock });
        var cursor = new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.DeletedFilesOnly, ChangeSet(5));
        BackupKeyFile.Write(h.Repo.Layout.Backup.GetCursorFile("local"), cursor.GetContent());

        await EnsureLockAsync(h);
        h.StateOf("local").AppliedThroughRun.ShouldBe(5);
        pass.Position.HasNoChain.ShouldBeTrue();
        hanging.Release();
    }

    // A target that waits for a call that hangs

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WaitForATargetWhoseCancelledPassHangs_ReturnsOnceThePassHasHadTheAccessWait(bool isWaitingBefore)
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await hanging.EnteredAsync();
        await RestartSessionAsync(h);

        // Until a run would have gone on with the target, nothing is missing.
        h.StatusOf("local").Failure.ShouldBeNull();
        h.CompleteRun(3);
        await h.SettleAsync(3, "offsite");
        var wait = isWaitingBefore ? h.WaitAsync() : null;

        if (wait is not null)
        {
            await Task.Delay(50, TestContext.CancellationToken);
            wait.IsCompleted.ShouldBeFalse();
        }

        h.Repo.Time.Advance(RepoOwnerTestHarness.Timeout);

        // The clock of the tests fires no timer, and what a run does has the wait look again.
        h.CompleteRun(4);
        await h.SettleAsync(4, "offsite");
        var statuses = await (wait ?? h.WaitAsync());

        // The other target may still be at work on the last run.
        statuses.Select(s => s.TargetId).ShouldBe(["local", "offsite"]);
        (statuses[0].State, statuses[0].AppliedThroughRun, statuses[1].AppliedThroughRun >= 3).ShouldBe((BackupTargetState.Behind, 1, true));
        statuses[0].Failure.ShouldBeOfType<IOException>().Message.ShouldContain("has not returned");
        statuses[1].Failure.ShouldBeNull();
        h.Work.RunsOf("local").ShouldBe([1, 2]);

        // It goes on by itself once the call has returned.
        hanging.Release();
        await h.SettleAsync(4, "local");
        (h.Work.PassesOf("local").Count, h.StatusOf("local").Failure).ShouldBe((3, null));
    }

    // By the timer of the wait, with nothing that has it look again.
    [TestMethod]
    public async Task WaitForATargetWhoseCancelledPassHangs_ReturnsByItself()
    {
        await using var h = await OpenWithChainsAsync("local");
        await h.Owner.DisposeAsync();
        await h.OpenOwnerAsync(hasManualTimers: true);
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await hanging.EnteredAsync();
        await RestartSessionAsync(h);
        h.CompleteRun(3);

        int timers = h.Repo.Time.ManualTimersSet;
        var wait = h.WaitAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Repo.Time.ManualTimersSet > timers);
        wait.IsCompleted.ShouldBeFalse();

        h.Repo.Time.Advance(RepoOwnerTestHarness.Timeout);
        (await wait).ShouldHaveSingleItem().Failure.ShouldNotBeNull();
        hanging.Release();
    }

    [TestMethod]
    [DataRow("failed before")]
    [DataRow("stopped before")]
    [DataRow("without a chain")]
    [DataRow("question")]
    public async Task TargetWhoseCancelledCallHangs_SaysSo_WithWhatItSaidBefore(string what)
    {
        await using var h = await OpenAsync("local", "offsite");
        h.CompleteRun(1, "offsite");
        await h.SettleAsync(1, "offsite");
        var answer = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedBackupTargetWork.HeldPass? hanging = null;
        Exception failure = what is "stopped before" ? new BackupTargetStoppedException("The chain is closed.") : new IOException("The target is full.");

        if (what is "question")
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            h.Work.HighestRun = (_, _) =>
            {
                asked.TrySetResult();
                return answer.Task;
            };

            var question = h.Targets.AskHighestRunsAsync(TestContext.CancellationToken);
            await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            await question.WaitAsync(_timeout, TestContext.CancellationToken);
        }
        else
        {
            if (what is not "without a chain")
            {
                h.CompleteRun(2, "local");
                await h.SettleAsync(2, "local");
                h.Work.Script("local", _ => throw failure);
                h.CompleteRun(3);
                await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").Failure == failure && !h.Work.IsRunning("local"));
                await RepoOwnerTestHarness.WaitUntilAsync(() => h.StateOf("local").State is BackupTargetState.Failed or BackupTargetState.Stopped);
            }

            hanging = h.Work.HoldNext("local", ignoresCancellation: true);
            h.CompleteRun(4, "local");
            await hanging.EnteredAsync();
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        }

        await EnsureLockAsync(h);
        h.CompleteRun(5);
        await h.SettleAsync(5, "offsite");

        // There is nothing to wait for where the target has no chain, or where the pass has had its time.
        h.Repo.Time.Advance(RepoOwnerTestHarness.Timeout);
        var status = (await h.WaitAsync(targetId: "local")).ShouldHaveSingleItem();

        switch (what)
        {
            case "failed before":
                (status.State, status.Failure!.InnerException).ShouldBe((BackupTargetState.Failed, failure));
                break;
            case "stopped before":
                (status.State, status.Failure).ShouldBe((BackupTargetState.Stopped, failure));
                break;
            default:
                (status.State, status.Failure!.InnerException).ShouldBe((BackupTargetState.Behind, null));
                status.Failure.Message.ShouldContain("has not returned");
                break;
        }

        // And no longer once the call has returned.
        h.Work.Script("local", null);
        hanging?.Release();
        answer.TrySetResult(0);
        int run = 5;

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            h.CompleteRun(++run, "local");
            return h.StatusOf("local") is { AppliedThroughRun: not null, Failure: null };
        });
    }

    // A dispose

    [TestMethod]
    [DataRow("runs")]
    [DataRow("hangs")]
    [DataRow("fails")]
    [DataRow("writes")]
    [DataRow("asks the provider")]
    public async Task Dispose_WhileAPassIsUnderWay_ReturnsWithoutIt_AndNothingIsWrittenAfterwards(string what)
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var held = h.Work.HoldNext("local", ignoresCancellation: what is "hangs" or "fails");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BackupTargetPass? pass = null;

        switch (what)
        {
            case "writes":
                // Moves the cursor back and forth between the gate and the file system for as long as it can.
                held.Release();
                h.Work.Script("local", async p =>
                {
                    while (true)
                        await p.WriteCursorAsync(p.Position.Cursor!);
                });
                break;

            case "asks the provider":
                h.Provider.Inside = async (target, _) =>
                {
                    if (target is "local")
                        await asked.Task;
                };
                break;
        }

        h.CompleteRun(2);

        if (what is not "asks the provider")
            pass = await held.EnteredAsync();

        await h.SettleAsync(2, "offsite");
        var dispose = h.Owner.DisposeAsync().AsTask();

        if (what is "fails")
            held.Fail(new IOException("The target cannot be reached."));

        await dispose.WaitAsync(_timeout, TestContext.CancellationToken);
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(1);

        // The lock is free, and another instance goes on where the first one was cancelled.
        await using (var next = await h.Repo.OpenNewOwnerAsync(create: false))
        {
            next.IsLockHeld.ShouldBeTrue();
            held.Release();
            asked.TrySetResult();

            if (pass is not null)
                Should.Throw<OperationCanceledException>(() => pass.EnterGate());
        }

        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(1);
    }

    [TestMethod]
    public async Task Dispose_WaitsForWhatIsInsideTheGate_ForNoLongerThanTheAccessWait()
    {
        await using (var h = await OpenWithChainsAsync("local"))
        {
            var (_, entry) = await EnterGateAsync(h);
            var dispose = h.Owner.DisposeAsync().AsTask();
            await Task.Delay(100, TestContext.CancellationToken);
            dispose.IsCompleted.ShouldBeFalse();

            entry.Dispose();
            await dispose.WaitAsync(_timeout, TestContext.CancellationToken);
        }

        await using (var h = await OpenWithChainsAsync(_shortWait, "local"))
        {
            var (_, entry) = await EnterGateAsync(h);
            await h.Owner.DisposeAsync().AsTask().WaitAsync(_timeout, TestContext.CancellationToken);
            entry.Dispose();
        }
    }

    [TestMethod]
    public async Task Dispose_WhileASessionStartWaitsForTheGate_EndsBoth()
    {
        await using var h = await OpenWithChainsAsync("local");
        var (_, entry) = await EnterGateAsync(h);
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        var start = h.Owner.EnsureLockAsync(TestContext.CancellationToken).AsTask();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.IsTakeInProgress);
        var dispose = h.Owner.DisposeAsync().AsTask();

        await Should.ThrowAsync<ObjectDisposedException>(() => start.WaitAsync(_timeout));
        entry.Dispose();
        await dispose.WaitAsync(_timeout, TestContext.CancellationToken);
    }

    [TestMethod]
    [DataRow("provider")]
    [DataRow("target")]
    public async Task Dispose_FromInsideACallOfTheHost_Returns(string from)
    {
        await using var h = await OpenWithChainsAsync("local");
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (from is "provider")
            h.Provider.Inside = (_, _) => DisposeAsync();
        else
            h.Work.Script("local", _ => DisposeAsync());

        h.CompleteRun(2);
        await disposed.Task.WaitAsync(_timeout, TestContext.CancellationToken);

        async Task DisposeAsync()
        {
            await h.Owner.DisposeAsync();
            disposed.TrySetResult();
        }
    }

    // A change of the policy

    [TestMethod]
    public async Task PolicyChange_LeavesThePassOfATargetThatStaysAlone_AndTheNextOneGetsTheNewValues()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        var pass = await held.EnteredAsync();
        await h.SettleAsync(2, "offsite");
        var before = h.Owner.BackupPolicy;
        h.Targets.IsWorkDue.ShouldBeTrue();

        // The call does not wait for the pass, whatever it changes.
        var policy = NewPolicy(2 * Month, "local", "offsite", "third");
        await h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.None, TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken);

        (pass.CancellationToken.IsCancellationRequested, pass.Policy).ShouldBe((false, before));
        held.Release();
        await h.SettleAsync(2, "local");

        // Both have every change set, and still lack the values.
        (h.StateOf("local"), h.Targets.IsWorkDue).ShouldBe(((BackupTargetState.UpToDate, 2), true));
        h.StateOf("third").ShouldBe((BackupTargetState.Behind, null));

        h.CompleteRun(3, "third");
        await h.SettleAsync(3, "local", "offsite", "third");
        h.Work.PassesOf("local")[^1].Policy.ShouldBe(policy);
        h.Targets.IsWorkDue.ShouldBeFalse();
    }

    [TestMethod]
    public async Task PolicyChange_FromInsideACallOfTheHost_IsMade()
    {
        await using var h = await OpenWithChainsAsync("local");
        var policy = NewPolicy("local", "offsite");

        h.Work.Script("local", async pass =>
        {
            await h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.None, CancellationToken.None);
            await ScriptedBackupTargetWork.SucceedAsync(pass);
        });

        h.CompleteRun(2);
        await h.SettleAsync(2, "local");
        h.Owner.BackupPolicy.ShouldBe(policy);
    }

    [TestMethod]
    public async Task PolicyChange_ThatTakesATargetAway_ClosesTheGateToItAlone()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var gone = h.Work.HoldNext("local", ignoresCancellation: true);
        var stays = h.Work.HoldNext("offsite");
        h.CompleteRun(2);
        var pass = await gone.EnteredAsync();
        var other = await stays.EnteredAsync();
        var entry = pass.EnterGate();

        var change = h.ChangeTargetsAsync("offsite");
        await RepoOwnerTestHarness.WaitUntilAsync(() => pass.CancellationToken.IsCancellationRequested);
        await Task.Delay(100, TestContext.CancellationToken);

        // It waits for the entry, not for the pass, and holds no commit up meanwhile.
        (change.IsCompleted, h.Owner.PolicyLock.IsHeldForWrite).ShouldBe((false, false));
        entry.Dispose();
        await change.WaitAsync(_timeout, TestContext.CancellationToken);

        Should.Throw<OperationCanceledException>(() => pass.EnterGate());
        h.Targets.GetStatuses().Select(s => s.TargetId).ShouldBe(["offsite"]);
        other.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        stays.Release();
        await h.SettleAsync(2, "offsite");
        gone.Release();
    }

    [TestMethod]
    public async Task TargetThatIsAddedAgain_WaitsForThePassOfTheOneBeforeIt()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        var pass = await held.EnteredAsync();
        await h.SettleAsync(2, "offsite");

        await h.ChangeTargetsAsync("offsite");
        h.Repo.Layout.Backup.GetCursorFile("local").Delete();
        await h.ChangeTargetsAsync("local", "offsite");
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, null));

        // It is not asked for its number either, and a run that starts its base all the same finds it busy.
        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken)).ShouldBeEmpty();
        h.CompleteRun(3, "local");
        await h.SettleAsync(3, "offsite");
        h.Work.RunsOf("local").ShouldBe([1, 2]);

        // What the old pass comes to says nothing about the new target.
        held.Release();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.PassesOf("local").Count is 2 && AskIsPossible());
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, null));
        h.CompleteRun(4, "local");
        await h.SettleAsync(4, "local");
        h.Work.PassesOf("local")[^1].StartsBase.ShouldBeTrue();
        pass.CancellationToken.IsCancellationRequested.ShouldBeTrue();

        bool AskIsPossible() => h.Targets.AskHighestRunsAsync(CancellationToken.None).WaitAsync(_timeout).GetAwaiter().GetResult().Count is 1;
    }

    [TestMethod]
    public async Task PolicyChange_ThatTakesATargetAway_CancelsTheQuestionToIt()
    {
        await using var h = await OpenAsync("local", "offsite");
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.HighestRun = (target, token) =>
        {
            if (target is "offsite")
                return Task.FromResult(7L);

            asked.TrySetResult(token);
            return never.Task;
        };

        var question = h.Targets.AskHighestRunsAsync(TestContext.CancellationToken);
        var questionToken = await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        await h.ChangeTargetsAsync("offsite").WaitAsync(_timeout, TestContext.CancellationToken);

        // The run that asks goes on without the target, long before the access wait is over.
        questionToken.IsCancellationRequested.ShouldBeTrue();
        (await question.WaitAsync(_timeout / 2, TestContext.CancellationToken)).ShouldBe([new BackupTargetHighestRun("offsite", 7)]);
        never.SetResult(1);
    }

    [TestMethod]
    public async Task PolicyChange_ThatFailsOnceTheGateIsClosed_LetsTheWorkGoOnWhereItWasCancelled()
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(2);
        await held.EnteredAsync();

        using (await h.Targets.CloseForAsync(["local"], TestContext.CancellationToken))
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").State is not BackupTargetState.ApplyRunning);
            h.CompleteRun(3);
            h.Work.RunsOf("local").ShouldBe([1, 2]);
        }

        await h.SettleAsync(3, "local");
        h.Work.RunsOf("local").ShouldBe([1, 2, 3]);
    }

    [TestMethod]
    public async Task PolicyChange_ThatCannotEmptyTheGateInTime_GivesUp()
    {
        await using var h = await OpenWithChainsAsync(_shortWait, "local");
        var (held, entry) = await EnterGateAsync(h);

        await Should.ThrowAsync<TimeoutException>(() => h.Targets.CloseForAsync(["local"], TestContext.CancellationToken).AsTask());

        entry.Dispose();
        held.Release();
        await h.SettleAsync(2, "local");
        h.Work.RunsOf("local").ShouldBe([1, 2, 2]);
    }

    // Everything at once: sessions that end, runs, waits, questions and changes of the policy, with passes that take a while, that fail and that hang.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task Everything_AtTheSameTime_ComesToAnEnd(int seed)
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var random = new Random(seed);
        var randomSync = new Lock();
        using var stop = new CancellationTokenSource();
        int run = 1;
        int changes = 0;

        foreach (string target in new[] { "local", "offsite", "third" })
        {
            h.Work.Script(target, async pass =>
            {
                switch (Next(5))
                {
                    case 0:
                        throw new IOException("The target cannot be reached.");
                    case 1:
                        throw new BackupTargetStoppedException("The chain is closed.");
                    case 2:
                        await Task.Delay(Next(10), CancellationToken.None);
                        break;
                }

                await ScriptedBackupTargetWork.SucceedAsync(pass);
            });
        }

        Task[] actors =
        [
            LoopAsync(async () =>
            {
                var bases = await h.Targets.AskHighestRunsAsync(CancellationToken.None);

                if (h.Owner.TryEnterRun(out var entered) is not RepoRunEntry.Entered)
                    return;

                using (entered)
                    h.CompleteRun(entered!, Interlocked.Increment(ref run), [.. bases.Select(b => b.TargetId)]);
            }),
            LoopAsync(() => h.Owner.WaitForTargetsAsync(null, null, CancellationToken.None)),
            LoopAsync(() => h.Owner.WaitForTargetsAsync(null, "local", CancellationToken.None)),
            LoopAsync(async () =>
            {
                await Task.Delay(Next(20), CancellationToken.None);

                // Every other session on average ends only once it has got some passes, or can get no more. How far one gets in a few milliseconds is up to the
                // machine, and a slow one would otherwise need more of them than there is time for.
                if (Next(2) is 0)
                {
                    int passes = h.Work.Passes.Count + 4;

                    await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Passes.Count >= passes || stop.IsCancellationRequested
                        || h.Targets.GetStatuses().All(s => s.State is BackupTargetState.Stopped));
                }

                h.Owner.TryEnterRun(out var entered);

                // As a housekeeping run is inside its steps when an ownership check fails.
                using (entered)
                    h.Owner.StepHook = step => ThrowOnce(h.Owner, step);

                h.Owner.RunHealthCheck();
            }),
            LoopAsync(async () =>
            {
                string[] targets = Next(2) is 0 ? ["local", "offsite"] : ["local", "offsite", "third"];

                if (h.Owner.TryEnterRun(out var entered) is not RepoRunEntry.Entered)
                    return;

                using (entered)
                {
                    await h.ChangeTargetsAsync(targets);

                    if (targets.Length is 2)
                        h.Repo.Layout.Backup.GetCursorFile("third").Delete();

                    Interlocked.Increment(ref changes);
                }
            }),
        ];

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
            Array.Exists(actors, a => a.IsCompleted) || (h.Owner.SessionCount > 10 && h.Work.Passes.Count > 30 && Volatile.Read(ref changes) > 10));
        await stop.CancelAsync();
        await Task.WhenAll(actors).WaitAsync(_timeout, TestContext.CancellationToken);

        // And what is left works: every target gets to the last run.
        h.Owner.StepHook = null;

        foreach (string target in new[] { "local", "offsite", "third" })
            h.Work.Script(target, null);

        await EnsureLockAsync(h);
        await h.ChangeTargetsAsync("local", "offsite");
        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            h.CompleteRun(Interlocked.Increment(ref run));
            return h.WaitAsync().GetAwaiter().GetResult().All(s => s.State is BackupTargetState.UpToDate);
        });

        int Next(int max)
        {
            lock (randomSync)
                return random.Next(max);
        }

        static void ThrowOnce(RepoOwner owner, RepoOwnerStep step)
        {
            if (step is RepoOwnerStep.Probing)
            {
                owner.StepHook = null;
                throw new IOException("The volume has gone.");
            }
        }

        async Task LoopAsync(Func<Task> action)
        {
            await Task.Yield();

            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await h.Owner.EnsureLockAsync(CancellationToken.None);
                    await action();
                }
                catch (IOException)
                {
                    // The session ended.
                }

                await Task.Delay(1, CancellationToken.None);
            }
        }
    }

    private static async Task EnsureLockAsync(BackupTargetWorkTestHarness h) => await h.Owner.EnsureLockAsync().AsTask().WaitAsync(_timeout);

    private static async Task RestartSessionAsync(BackupTargetWorkTestHarness h)
    {
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await EnsureLockAsync(h);
    }

    // A pass of the target "local" for the run 2 that is inside the gate.
    private static async Task<(ScriptedBackupTargetWork.HeldPass Held, BackupGateEntry Entry)> EnterGateAsync(BackupTargetWorkTestHarness h)
    {
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);

        return (held, (await held.EnteredAsync()).EnterGate());
    }
}
