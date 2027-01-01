using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// The waits for the backup targets (the plan's 7.8), and the other calls that reach a target beside the passes: the question for its highest number (9.2) and the
// closing of chains that get no more backups (9.1).
[PrefixTestClass]
public sealed class RepoBackupTargetsWaitTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    public required TestContext TestContext { get; set; }

    // What a wait returns at once

    [TestMethod]
    public async Task Wait_WhereNothingCanBringATargetToTheRun_ReturnsAtOnce()
    {
        await using (var none = await OpenAsync())
            (await none.WaitAsync()).ShouldBeEmpty();

        await using var h = await OpenAsync("local", "offsite");

        // No run has completed, and then the target has no chain.
        (await h.WaitAsync()).Select(s => (s.TargetId, s.State)).ShouldBe([("local", BackupTargetState.Behind), ("offsite", BackupTargetState.Behind)]);
        (await h.WaitAsync(1)).Select(s => s.AppliedThroughRun).ShouldBe([null, null]);
        h.CompleteRun(1, "local");
        await h.SettleAsync(1, "local");
        (await h.WaitAsync(targetId: "offsite")).ShouldHaveSingleItem().State.ShouldBe(BackupTargetState.Behind);
        (await h.WaitAsync(targetId: "local")).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(1);

        // A run that has not been made, or whose steps have not completed.
        h.Targets.NoteSealed(ChangeSet(2));
        (await h.WaitAsync(2, "local")).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(1);
        (await h.WaitAsync(100, "local")).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(1);
        h.Work.RunsOf("local").ShouldBe([1]);

        // A session in which no run has completed starts nothing for a wait.
        h.Work.Script("local", _ => throw new IOException("The target cannot be reached."));
        h.CompleteRun(2);
        await h.WaitForStateAsync("local", BackupTargetState.Failed);
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        // The wait takes the lock, as every operation does. The failure is still the last that is known of the target.
        (await h.WaitAsync(2, "local")).ShouldHaveSingleItem().State.ShouldBe(BackupTargetState.Failed);
        (h.Owner.IsLockHeld, h.Work.PassesOf("local").Count).ShouldBe((true, 2));
    }

    [TestMethod]
    public async Task Wait_ForATargetThatThePolicyDoesNotName_Throws()
    {
        await using var h = await OpenAsync("local");
        (await Should.ThrowAsync<InvalidOperationException>(() => h.WaitAsync(targetId: "offsite"))).Message.ShouldContain("'offsite'");
    }

    // What a wait waits for

    [TestMethod]
    public async Task Wait_ReturnsOnceThePassThatItFindsHasEnded()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(2);
        await held.EnteredAsync();

        // The wait for the one target that is through does not wait for the other.
        (await h.WaitAsync(2, "offsite")).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        (await h.WaitAsync(1, "local")).ShouldHaveSingleItem().State.ShouldBe(BackupTargetState.ApplyRunning);

        var all = h.WaitAsync();
        var one = h.WaitAsync(2, "local");
        await Task.Delay(50, TestContext.CancellationToken);
        (all.IsCompleted, one.IsCompleted).ShouldBe((false, false));

        held.Release();
        (await all).Select(s => s.AppliedThroughRun).ShouldBe([2, 2]);
        (await one).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        h.Work.RunsOf("local").ShouldBe([1, 2]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Wait_ReportsTheFailureOfThePass_AndStartsNoOther(bool isStopped)
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(2);
        await held.EnteredAsync();

        var wait = h.WaitAsync();
        Exception failure = isStopped ? new BackupTargetStoppedException("The chain is closed.") : new IOException("The target cannot be reached.");
        held.Fail(failure);

        var status = (await wait).ShouldHaveSingleItem();
        (status.State, status.AppliedThroughRun, status.Failure)
            .ShouldBe((isStopped ? BackupTargetState.Stopped : BackupTargetState.Failed, 1, failure));
        h.Work.RunsOf("local").ShouldBe([1, 2]);
    }

    [TestMethod]
    public async Task TwoWaits_ForATargetThatIsBehind_StartOnePassTogether()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        h.Work.Script("local", _ => throw new IOException("The target cannot be reached."));
        h.CompleteRun(2);
        await h.WaitForStateAsync("local", BackupTargetState.Failed);

        h.Work.Script("local", null);
        var held = h.Work.HoldNext("local");
        var first = h.WaitAsync();
        var second = h.WaitAsync(2, "local");
        await held.EnteredAsync();
        h.StatusOf("local").Failure.ShouldNotBeNull();
        held.Release();

        (await first).Select(s => s.AppliedThroughRun).ShouldBe([2, 2]);
        (await second).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        h.Work.RunsOf("local").ShouldBe([1, 2, 2]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Wait_ForARunThatThePassUnderWayDoesNotReach_StartsTheOneThatDoes(bool isFailing)
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(2);
        await held.EnteredAsync();
        h.CompleteRun(3);
        var wait = h.WaitAsync(3, "local");

        if (isFailing)
            held.Fail(new IOException("The target cannot be reached."));
        else
            held.Release();

        (await wait).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(3);
        await h.SettleAsync(3, "local");
        h.StatusOf("local").Failure.ShouldBeNull();
        h.Work.RunsOf("local").ShouldBe([1, 2, 3]);
    }

    [TestMethod]
    public async Task Wait_DuringTheBase_ReturnsWithTheRunsThatCompletedMeanwhile()
    {
        await using var h = await OpenAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(1, "local");
        await held.EnteredAsync();
        h.CompleteRun(2);

        var wait = h.WaitAsync();
        held.Release();
        (await wait).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        h.Work.RunsOf("local").ShouldBe([1, 2]);
    }

    [TestMethod]
    public async Task Wait_ReturnsOnceTheTargetHasTheRun_ThoughThePassGoesOn()
    {
        await using var h = await OpenWithChainsAsync("local");
        var more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.Script("local", async pass =>
        {
            await ScriptedBackupTargetWork.SucceedAsync(pass);
            await more.Task;
        });

        h.CompleteRun(2);
        var status = (await h.WaitAsync()).ShouldHaveSingleItem();
        (status.State, status.AppliedThroughRun).ShouldBe((BackupTargetState.ApplyRunning, 2));

        more.SetResult();
        await h.SettleAsync(2, "local");
    }

    // What ends a wait

    [TestMethod]
    public async Task Wait_ThatIsCancelled_LeavesThePassAlone()
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(2);
        var pass = await held.EnteredAsync();
        using var cancellation = new CancellationTokenSource();

        var wait = h.WaitAsync(cancellationToken: cancellation.Token);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => wait);

        pass.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        held.Release();
        await h.SettleAsync(2, "local");
    }

    [TestMethod]
    [DataRow("session end")]
    [DataRow("dispose")]
    public async Task Wait_WhoseSessionEnds_Throws_WhileThePassHangs(string what)
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await held.EnteredAsync();
        var all = h.WaitAsync();
        var one = h.WaitAsync(2, "local");

        if (what is "dispose")
        {
            await h.Owner.DisposeAsync().AsTask().WaitAsync(_timeout, TestContext.CancellationToken);
            await Should.ThrowAsync<ObjectDisposedException>(() => all);
            await Should.ThrowAsync<ObjectDisposedException>(() => one);
            await Should.ThrowAsync<ObjectDisposedException>(() => h.WaitAsync());
        }
        else
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            await Should.ThrowAsync<IOException>(() => all);
            await Should.ThrowAsync<IOException>(() => one);
        }

        held.Release();
    }

    [TestMethod]
    public async Task Wait_WhoseTargetIsTakenAway_Throws_AndOneForAllGoesOnWithoutIt()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var gone = h.Work.HoldNext("local", ignoresCancellation: true);
        var stays = h.Work.HoldNext("offsite");
        h.CompleteRun(2);
        await gone.EnteredAsync();
        await stays.EnteredAsync();
        var all = h.WaitAsync();
        var one = h.WaitAsync(2, "local");

        await h.ChangeTargetsAsync("offsite").WaitAsync(_timeout, TestContext.CancellationToken);
        await Should.ThrowAsync<InvalidOperationException>(() => one);
        all.IsCompleted.ShouldBeFalse();

        stays.Release();
        (await all).ShouldHaveSingleItem().TargetId.ShouldBe("offsite");
        gone.Release();
    }

    // Where a wait is made from

    [TestMethod]
    [DataRow("provider")]
    [DataRow("target")]
    public async Task Wait_FromInsideACallOfTheHost_IsRefused(string from)
    {
        await using var h = await OpenWithChainsAsync("local");
        var refused = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? started = null;

        if (from is "provider")
        {
            h.Provider.Inside = (_, _) => TryAsync();
        }
        else
        {
            h.Work.Script("local", async pass =>
            {
                await TryAsync();
                await ScriptedBackupTargetWork.SucceedAsync(pass);
            });
        }

        h.CompleteRun(2);
        (await refused.Task.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeOfType<InvalidOperationException>();

        // What the call has started and what goes on after it is no longer inside it.
        await started!.WaitAsync(_timeout, TestContext.CancellationToken);
        await h.SettleAsync(2, "local");

        async Task TryAsync()
        {
            started ??= WaitLaterAsync();
            var error = await Should.ThrowAsync<InvalidOperationException>(() => h.WaitAsync());
            refused.TrySetResult(error);
        }

        async Task WaitLaterAsync()
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsInsideTargetCall);
            await h.WaitAsync();
        }
    }

    // A base waits for the run, and the run waits for its callback. It is refused with nothing to wait for as well, so that it does not work until there is a base.
    [TestMethod]
    public async Task Wait_FromInsideACallbackOfARun_IsRefused()
    {
        await using var h = await OpenWithChainsAsync("local");
        h.CompleteRun(2);
        h.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        {
            var failure = await run!.CallOutAsync(
                async (_, token) => await Should.ThrowAsync<InvalidOperationException>(() => h.WaitAsync(cancellationToken: token)), 0, TestContext.CancellationToken);
            failure.Message.ShouldContain("callback of a housekeeping run");

            // Beside the callback it is made.
            (await h.WaitAsync()).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        }
    }

    // The question for the highest number

    [TestMethod]
    public async Task Question_IsAskedOfEveryTargetWithoutAChain_AtTheSameTime()
    {
        await using var h = await OpenAsync("local", "offsite", "third");
        h.CompleteRun(1, "local");
        await h.SettleAsync(1, "local");
        int asked = 0;
        var bothAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isInside = true;

        h.Work.HighestRun = async (target, token) =>
        {
            isInside &= h.Targets.IsInsideTargetQuestion && h.Targets.IsInsideTargetCall;

            if (Interlocked.Increment(ref asked) is 2)
                bothAsked.SetResult();

            await bothAsked.Task.WaitAsync(token);
            return target is "third" ? 42 : 0;
        };

        var answers = await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken);
        answers.ShouldBe([new BackupTargetHighestRun("offsite", 0), new BackupTargetHighestRun("third", 42)]);
        (asked, isInside, h.Targets.IsInsideTargetQuestion).ShouldBe((2, true, false));

        // It starts nothing by itself.
        h.Work.PassesOf("third").ShouldBeEmpty();
        h.StateOf("third").ShouldBe((BackupTargetState.Behind, null));
    }

    [TestMethod]
    public async Task Question_ThatFails_OrWhoseTargetIsNotProvided_LeavesTheTargetOut()
    {
        await using var h = await OpenAsync("local", "offsite", "unknown");
        h.Work.HighestRun = (target, _) => target is "local" ? throw new IOException("The target cannot be reached.") : Task.FromResult(0L);

        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken)).ShouldHaveSingleItem().TargetId.ShouldBe("offsite");
        h.Targets.GetStatuses().Select(s => (s.TargetId, s.State)).ShouldBe(
            [("local", BackupTargetState.Failed), ("offsite", BackupTargetState.Behind), ("unknown", BackupTargetState.NotProvided)]);
        h.StatusOf("local").Failure!.Message.ShouldBe("The target cannot be reached.");

        h.Work.HighestRun = (_, _) => Task.FromResult(7L);
        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken)).Select(a => a.TargetId).ShouldBe(["local", "offsite"]);
        h.StatusOf("local").Failure.ShouldBeNull();
    }

    [TestMethod]
    public async Task Question_ToATargetThatHangs_IsGivenUpAfterTheAccessWait_AndNotAskedAgainBeforeItHasReturned()
    {
        await using var h = await OpenAsync(_shortWait, "local");
        var answer = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        int expected = 1;

        h.Work.HighestRun = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return answer.Task;
        };

        // The short wait is for the target that hangs, and not for the thread pool to get to the question.
        h.Owner.StepHook = step => WaitForCall(step, () => Volatile.Read(ref asked) >= expected);

        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeEmpty();
        (h.StatusOf("local").State, h.StatusOf("local").Failure).ShouldBe(
            (BackupTargetState.Failed, h.StatusOf("local").Failure.ShouldBeOfType<TimeoutException>()));

        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeEmpty();
        asked.ShouldBe(1);

        // An answer that comes too late is not used.
        expected = 2;
        h.Work.HighestRun = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(5L);
        };

        answer.SetResult(3);
        IReadOnlyList<BackupTargetHighestRun> answers = [];
        await RepoOwnerTestHarness.WaitUntilAsync(
            () => (answers = h.Targets.AskHighestRunsAsync(CancellationToken.None).WaitAsync(_timeout).GetAwaiter().GetResult()).Count > 0);
        answers.ShouldBe([new BackupTargetHighestRun("local", 5)]);
    }

    [TestMethod]
    [DataRow("token")]
    [DataRow("session end")]
    [DataRow("dispose")]
    public async Task Question_IsCutShort(string what)
    {
        await using var h = await OpenAsync("local");
        using var cancellation = new CancellationTokenSource();
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.HighestRun = (_, token) =>
        {
            asked.TrySetResult(token);
            return never.Task;
        };

        var question = h.Targets.AskHighestRunsAsync(cancellation.Token);
        var questionToken = await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);

        switch (what)
        {
            case "token":
                await cancellation.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => question.WaitAsync(_timeout));
                h.StatusOf("local").Failure.ShouldBeNull();
                break;

            case "session end":
                RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                (await question.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeEmpty();
                break;

            default:
                await h.Owner.DisposeAsync().AsTask().WaitAsync(_timeout, TestContext.CancellationToken);
                (await question.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeEmpty();
                break;
        }

        questionToken.IsCancellationRequested.ShouldBeTrue();
        never.SetResult(1);
    }

    // The closing of chains

    [TestMethod]
    public async Task LeftoversThatASessionStartRemoves_AreClosedByTheNextRun_AndWhatCannotBeByEachLaterOneUntilItIs()
    {
        await using var h = await OpenWithChainsAsync("local");
        await h.Owner.DisposeAsync();
        var (chain, begun) = (Guid.NewGuid(), Guid.NewGuid());

        // Both files of a target can name one chain. A file that names none is removed all the same.
        WriteCursor(h.Repo, "offsite", chain, 1);
        WriteBase(h.Repo, "offsite", chain, 1);
        WriteBase(h.Repo, "third", begun, 1);
        File.WriteAllText(h.Repo.Layout.Backup.GetCursorFile("third").PathExport, "version=1\n");

        await h.OpenOwnerAsync();
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);
        (h.Work.Closings.Count, h.Targets.IsWorkDue).ShouldBe((0, true));

        h.Work.Closing = (target, _) => target is "third" ? throw new IOException("The target cannot be reached.") : Task.CompletedTask;
        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count is 2 && ChainsToClose(h).Count is 1);
        h.Work.Closings.Order().ShouldBe([("offsite", chain), ("third", begun)]);

        // One that failed is tried again by the next run, and by the one after that. The target is then one that the provider does not know.
        await h.SettleAsync(2, "local");
        (ChainsToClose(h).ShouldHaveSingleItem(), h.Targets.IsWorkDue).ShouldBe((("third", begun), true));

        await CompleteRunsUntilAsync(h, 3, () => h.Work.Closings.Count >= 4);
        ChainsToClose(h).ShouldBe([("third", begun)]);

        h.Work.Closing = (_, _) => Task.CompletedTask;
        await CompleteRunsUntilAsync(h, 100, () => ChainsToClose(h).Count is 0);

        // And then no more. A run starts nothing for a target that is still busy with the one before.
        int closings = h.Work.Closings.Count;
        await h.SettleAsync(1, "local");
        h.Work.Closings.Count(c => c == ("offsite", chain)).ShouldBe(1);
        h.CompleteRun(200);
        await h.SettleAsync(200, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsWorkDue);
        h.Work.Closings.Count.ShouldBe(closings);
    }

    [TestMethod]
    public async Task ChainWhoseTargetIsNotProvided_IsKeptUntilItIs()
    {
        await using var h = await OpenAsync("local");
        await h.Owner.DisposeAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "unknown", chain, 1);
        await h.OpenOwnerAsync();

        int requests = h.Provider.Requests.Count;
        await CompleteRunsUntilAsync(h, 2, () => h.Provider.Requests.Count >= requests + 2);
        (h.Work.Closings.Count, ChainsToClose(h).ShouldHaveSingleItem()).ShouldBe((0, ("unknown", chain)));
    }

    [TestMethod]
    public async Task ChainWhoseClosingHangs_IsNotTriedAgainBeforeThatHasReturned()
    {
        await using var h = await OpenAsync(_shortWait, "local");
        await h.Owner.DisposeAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);
        await h.OpenOwnerAsync();
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.Closing = (_, token) =>
        {
            token.Register(() => cancelled.TrySetResult());
            return hang.Task;
        };

        // Given up after the access wait, and not returned.
        await CompleteRunsUntilAsync(h, 2, () => cancelled.Task.IsCompleted);

        for (int run = 5000; run <= 5002; run++)
            h.CompleteRun(run);

        await Task.Delay(100, TestContext.CancellationToken);
        (h.Work.Closings.Count, ChainsToClose(h).Count).ShouldBe((1, 1));

        // One that closes the chain in the end has closed it.
        hang.SetResult();
        await RepoOwnerTestHarness.WaitUntilAsync(() => ChainsToClose(h).Count is 0);
        h.Work.Closings.Count.ShouldBe(1);
    }

    // The target has no chain of its own, so nothing but the closing makes a check.
    [TestMethod]
    public async Task ClosingOfAChain_FollowsAnOwnershipCheck_AndIsLeftToALaterSessionIfThatFails()
    {
        await using var h = await OpenAsync("local");
        await h.Owner.DisposeAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);
        await h.OpenOwnerAsync();

        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.IsLockHeld);
        (h.Work.Closings.Count, ChainsToClose(h).ShouldHaveSingleItem()).ShouldBe((0, ("offsite", chain)));

        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        h.CompleteRun(3);
        await RepoOwnerTestHarness.WaitUntilAsync(() => ChainsToClose(h).Count is 0);
        h.Work.Closings.ShouldBe([("offsite", chain)]);
    }

    [TestMethod]
    public async Task StatusOfATarget_NamesTheChainsOnItThatAreToBeClosed()
    {
        await using var h = await OpenAsync("local", "offsite");
        var (chain, gone) = (Guid.NewGuid(), Guid.NewGuid());
        h.Targets.CloseAtNextRun([new("local", chain), new("third", gone), new("local", chain)]);

        ChainsToClose(h).ShouldBe([("local", chain), ("third", gone)]);
        h.StatusOf("local").ChainsToClose.ShouldHaveSingleItem().ChainId.ShouldBe(chain);
        h.StatusOf("offsite").ChainsToClose.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task LeftoversThatATakeRemovesThatFailsAfterwards_AreClosedAllTheSame()
    {
        await using var h = await OpenWithChainsAsync("local");
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.JournalSessionStarted)
                throw new IOException("The volume has gone.");
        };

        await Should.ThrowAsync<IOException>(() => h.Owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken));
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);

        h.Owner.StepHook = null;
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count is 1);
        h.Work.Closings.ShouldBe([("offsite", chain)]);
    }

    [TestMethod]
    public async Task ClosingThatTheEndOfTheSessionCutsShort_IsMadeAgainAfterTheNextSessionsFirstRun()
    {
        await using var h = await OpenWithChainsAsync("local");
        await h.Owner.DisposeAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);
        await h.OpenOwnerAsync();

        h.Work.Closing = (_, token) => Task.Delay(Timeout.Infinite, token);
        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count is 1);

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        h.Work.Closing = (_, _) => Task.CompletedTask;

        int run = 2;
        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            h.CompleteRun(++run);
            return h.Work.Closings.Count is 2;
        });

        h.Work.Closings.ShouldBe([("offsite", chain), ("offsite", chain)]);
    }

    [TestMethod]
    [DataRow("closed")]
    [DataRow("fails")]
    [DataRow("hangs")]
    public async Task PolicyChange_ClosesTheChainsOfTheLeftoversThatItRemoves_AndNamesThoseThatItCannotClose(string what)
    {
        await using var h = await OpenAsync(what is "hangs" ? _shortWait : null, "local");
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);

        h.Work.Closing = (_, _) =>
        {
            // The change is made by then, and nothing is held.
            (h.Owner.BackupPolicy, h.Owner.PolicyLock.IsHeldForWrite).ShouldBe((NewPolicy("local", "offsite"), false));
            h.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);
            run!.Dispose();

            return what switch
            {
                "fails" => throw new IOException("The target cannot be reached."),
                "hangs" => new TaskCompletionSource().Task,
                _ => Task.CompletedTask,
            };
        };

        // The short wait is for the closing that hangs, and not for the thread pool to get to it.
        h.Owner.StepHook = step => WaitForCall(step, () => h.Work.Closings.Count is 1);

        var result = await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken)
            .WaitAsync(_timeout, TestContext.CancellationToken);

        result.Changed.ShouldBeTrue();
        h.Work.Closings.ShouldBe([("offsite", chain)]);
        result.ChainsLeftOpen.Select(c => (c.TargetId, c.ChainId)).ShouldBe(what is "closed" ? [] : [("offsite", chain)]);
        ChainsToClose(h).Count.ShouldBe(what is "closed" ? 0 : 1);
    }

    // The call gives the closing up and has the host told so: were that lost, the attempt would never return, and no run could make another.
    [TestMethod]
    public async Task ChainThatAPolicyChangeCouldNotCloseInTime_IsClosedByTheNextRun()
    {
        await using var h = await OpenAsync(_shortWait, "local");
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);
        h.Work.Closing = (_, token) => Task.Delay(Timeout.Infinite, token);

        var result = await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken)
            .WaitAsync(_timeout, TestContext.CancellationToken);
        var left = result.ChainsLeftOpen.ShouldHaveSingleItem();
        left.ChainId.ShouldBe(chain);
        left.Failure.ShouldBeOfType<TimeoutException>();

        h.Work.Closing = (_, _) => Task.CompletedTask;
        await CompleteRunsUntilAsync(h, 2, () => ChainsToClose(h).Count is 0);
        h.Work.Closings.Distinct().ShouldBe([("offsite", chain)]);
    }

    // The provider sees the cancellation and returns, and what it has registered goes on.
    [TestMethod]
    public async Task PolicyChangeThatADisposeEnds_DoesNotWaitForWhatTheProviderDoesAtTheCancellation()
    {
        await using var h = await OpenAsync("local");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();

        h.Provider.Inside = async (_, token) =>
        {
            token.Register(() =>
            {
                blocked.SetResult();
                unblock.Wait(_timeout);
            });

            asked.SetResult();
            await blocked.Task;
            token.ThrowIfCancellationRequested();
        };

        var change = h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken);
        await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);

        try
        {
            await h.Owner.DisposeAsync().AsTask().WaitAsync(_timeout / 3, TestContext.CancellationToken);
            await Should.ThrowAsync<ObjectDisposedException>(() => change.WaitAsync(_timeout / 3));
        }
        finally
        {
            unblock.Set();
        }
    }

    [TestMethod]
    public async Task PolicyChange_ThatFailsOnceItHasRemovedLeftovers_LeavesTheirChainsToTheNextRun()
    {
        await using var h = await OpenWithChainsAsync("local");
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyDirectoriesReady)
                throw new InvalidOperationException("The call was interrupted.");
        };

        await Should.ThrowAsync<InvalidOperationException>(
            () => h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken));

        h.Owner.StepHook = null;
        (TargetFiles(h.Repo.Layout).Count, h.Work.Closings.Count).ShouldBe((1, 0));

        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count is 1);
        h.Work.Closings.ShouldBe([("offsite", chain)]);
    }

    [TestMethod]
    public async Task Attach_NamesTheChainsOfTheLeftoversThatItRemoves_AndClosesNone()
    {
        await using var h = await OpenAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "local", chain, 1);

        var result = await h.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, TestContext.CancellationToken);
        result.ChainsLeftOpen.Select(c => (c.TargetId, c.ChainId)).ShouldBe([("local", chain)]);
        (h.Work.Closings.Count, TargetFiles(h.Repo.Layout).Count, ChainsToClose(h).Count).ShouldBe((0, 0, 0));
    }

    // The attach is on disk and in force, though the call that made it failed: the one that is made again changes nothing.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Attach_ThatFailsOnceItIsInForce_LeavesTheChainsToTheNextCall_WhateverThatDoes(bool changes)
    {
        await using var h = await OpenAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "local", chain, 1);

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyInfoFileWritten)
                throw new InvalidOperationException("The call was interrupted.");
        };

        await Should.ThrowAsync<InvalidOperationException>(
            () => h.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, TestContext.CancellationToken));
        h.Owner.StepHook = null;

        var policy = changes ? NewPolicy(2 * Month, "local") : NewPolicy("local");
        var result = await h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.None, TestContext.CancellationToken);
        (result.Changed, result.Attached).ShouldBe((changes, false));
        result.ChainsLeftOpen.Select(c => (c.TargetId, c.ChainId)).ShouldBe([("local", chain)]);

        // Once is enough.
        (await h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.None, TestContext.CancellationToken)).ChainsLeftOpen.ShouldBeEmpty();
        h.Work.Closings.ShouldBeEmpty();
    }

    private static List<(string TargetId, Guid ChainId)> ChainsToClose(BackupTargetWorkTestHarness h)
    {
        return [.. h.Targets.GetChainsToClose().Select(c => (c.TargetId, c.ChainId.ShouldNotBeNull()))];
    }

    // Completes one run after another until what they bring about has come about.
    private static async Task CompleteRunsUntilAsync(BackupTargetWorkTestHarness h, int first, Func<bool> condition)
    {
        int run = first;

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            if (condition())
                return true;

            h.CompleteRun(run++);
            return false;
        });
    }

    // Holds the wait for the backup targets up until the call that the test is about has been made.
    private static void WaitForCall(RepoOwnerStep step, Func<bool> isMade)
    {
        if (step is RepoOwnerStep.BackupTargetsCalled)
            SpinWait.SpinUntil(isMade, _timeout).ShouldBeTrue();
    }
}
