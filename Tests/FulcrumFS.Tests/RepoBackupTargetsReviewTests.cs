using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// What the independent review of the workers of the backup targets found missing: each test but one failed until what it shows was fixed.
[PrefixTestClass]
public sealed class RepoBackupTargetsReviewTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    // Long enough for what is to return at once, on a loaded machine too.
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(10);

    public required TestContext TestContext { get; set; }

    // The gate

    // What the gate says does not depend on the order of the IDs.
    [TestMethod]
    [DataRow("local")]
    [DataRow("offsite")]
    [DataRow("third")]
    public async Task Gate_IsHeldByTwoCursorsThatDisagree_WhicheverTargetIsBehindThem(string behind)
    {
        await using var h = await OpenAsync("local", "offsite", "third");
        await h.Owner.DisposeAsync();

        foreach (string target in new[] { "local", "offsite", "third" })
        {
            // Each has a change set of its own at the number 4.
            var asOf = target == behind ? ChangeSet(3) : new ChangeSetReference(4, Guid.NewGuid());
            var cursor = new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, asOf);
            BackupKeyFile.Write(h.Repo.Layout.Backup.GetCursorFile(target), cursor.GetContent());
        }

        await h.OpenOwnerAsync();
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
    }

    // The end of a pass that began before the stop was noted does not take the stop back.
    [TestMethod]
    public async Task StopThatIsNotedWhileAPassEnds_StandsUntilALaterPassHasCompleted()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.Script("local", async pass =>
        {
            await ScriptedBackupTargetWork.SucceedAsync(pass);
            written.TrySetResult();
            await end.Task;
        });

        h.CompleteRun(2);
        await written.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        await h.SettleAsync(2, "offsite");

        // As the reclaim of the other target finds it, once the pass of this one has given its writer up.
        h.Targets.NoteStopped("local", new BackupTargetStoppedException("The chain is not that of the cursor."));
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();

        end.SetResult();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StateOf("local").State is not BackupTargetState.ApplyRunning);
        (h.StateOf("local").State, h.Targets.ReadGate().DestroyableThrough).ShouldBe((BackupTargetState.Stopped, null));
    }

    // A session start neither forgets the stop nor opens the gate.
    [TestMethod]
    public async Task StoppedTarget_IsStillStoppedInTheNextSessionOfTheInstance()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        h.Targets.NoteStopped("local", new BackupTargetStoppedException("The chain is closed."));
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        var status = (await h.WaitAsync(targetId: "local")).ShouldHaveSingleItem();
        (status.State, h.Targets.ReadGate().DestroyableThrough).ShouldBe((BackupTargetState.Stopped, null));
    }

    // The public member says that it is null only if there was no failure since the last work that succeeded.
    [TestMethod]
    public async Task FailureOfATarget_IsStillReportedInTheNextSessionOfTheInstance()
    {
        await using var h = await OpenWithChainsAsync("local");
        h.Work.Script("local", _ => throw new IOException("The target cannot be reached."));
        h.CompleteRun(2);
        await h.WaitForStateAsync("local", BackupTargetState.Failed);

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        (await h.WaitAsync(targetId: "local")).ShouldHaveSingleItem().Failure.ShouldNotBeNull();
    }

    // A cancelled pass does not set how far its target is from files that it read before it was cancelled.
    [TestMethod]
    [DataRow("policy")]
    [DataRow("session")]
    public async Task PassThatWasCancelledAfterItReadTheFilesOfItsTarget_SaysNothingOfTheTargetThatFollows(string what)
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing cannot be read");

        await using var h = await OpenWithChainsAsync("local", "offsite");
        await h.Owner.DisposeAsync();
        var cursorFile = h.Repo.Layout.Backup.GetCursorFile("local");

        using (new FileStream(cursorFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
            await h.OpenOwnerAsync();

        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
        using var goOn = new ManualResetEventSlim();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TargetPositionRead)
            {
                read.TrySetResult();
                goOn.Wait(_timeout);
            }
        };

        h.CompleteRun(2);
        await read.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        await h.SettleAsync(2, "offsite");

        // The cursor goes, by a removal of the target after which it is added again, or by another instance that has the repository in between.
        if (what is "policy")
        {
            await h.ChangeTargetsAsync("offsite");
            cursorFile.Delete();
            await h.ChangeTargetsAsync("local", "offsite");
        }
        else
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            cursorFile.Delete();
            await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        }

        h.StateOf("local").ShouldBe((BackupTargetState.Behind, null));
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();

        // The old pass sets what it has read as soon as it goes on. There is nothing to wait for where it does not.
        goOn.Set();
        await Task.Delay(500, TestContext.CancellationToken);
        (h.StateOf("local").AppliedThroughRun, h.Targets.ReadGate().DestroyableThrough).ShouldBe((null, null));
    }

    // A pass that has ended has no right to change the repository any more, since nothing waits for what it does.
    [TestMethod]
    public async Task PassThatHasEnded_CannotEnterTheGate()
    {
        await using var h = await OpenWithChainsAsync("local");
        var pass = h.Work.PassesOf("local").ShouldHaveSingleItem();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

        // In a session that is not even its own.
        Should.Throw<OperationCanceledException>(() => pass.EnterGate().Dispose());
    }

    // The status

    // No later run goes on with the target while the old pass hangs, and the status says so.
    [TestMethod]
    public async Task TargetThatWaitsForACancelledPassThatHangs_SaysSoInItsStatus()
    {
        await using var h = await OpenWithChainsAsync("local");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await hanging.EnteredAsync();
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

        for (int run = 3; run <= 5; run++)
            h.CompleteRun(run);

        // The wait gives the old pass the access wait to return, by the clock of the instance, which stands still here.
        using var cancellation = new CancellationTokenSource(_shortWait);
        await Should.ThrowAsync<OperationCanceledException>(() => h.WaitAsync(cancellationToken: cancellation.Token));

        var status = h.StatusOf("local");
        hanging.Release();
        (status.State is BackupTargetState.Behind && status.Failure is null).ShouldBeFalse();
    }

    // The code of the host

    // The callbacks of the token are code of the host: the call neither waits for them nor throws what they throw.
    [TestMethod]
    [DataRow("throws")]
    [DataRow("blocks")]
    public async Task PolicyChange_ReturnsInTime_WhateverACallbackOfTheTokenOfAClosingDoes(string what)
    {
        await using var h = await OpenAsync(_shortWait, "local");
        WriteCursor(h.Repo, "offsite", Guid.NewGuid(), 1);
        using var unblock = new ManualResetEventSlim();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.Closing = (_, token) =>
        {
            RegisterCallback(token, what, unblock);
            return never.Task;
        };

        try
        {
            var result = await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken)
                .WaitAsync(_soon, TestContext.CancellationToken);
            result.ChainsLeftOpen.Count.ShouldBe(1);
        }
        finally
        {
            unblock.Set();
            never.SetResult();
        }
    }

    // The callbacks of the tokens that the host is given do not run inside the dispose that cancels them. There, one that blocks would hold it up, and one that
    // throws would end it before the lock is given up, after which every other dispose would wait for ever. The closing needs a synchronization context on the
    // thread of the dispose, such as that of a user interface, to show it: without one the wait beside it goes on inline first.
    [TestMethod]
    [DataRow("closing", false, "throws")]
    [DataRow("closing", false, "blocks")]
    [DataRow("closing", true, "throws")]
    [DataRow("closing", true, "blocks")]
    [DataRow("provider", false, "throws")]
    [DataRow("provider", false, "blocks")]
    public async Task Dispose_GivesTheLockUp_WhateverACallbackOfATokenThatTheHostWasGivenDoes(string where, bool hasContext, string what)
    {
        var h = await OpenAsync("local");
        WriteCursor(h.Repo, "offsite", Guid.NewGuid(), 1);
        using var unblock = new ManualResetEventSlim();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (where is "closing")
            h.Work.Closing = (_, token) => HangAsync(token);
        else
            h.Provider.Inside = (_, token) => HangAsync(token);

        var change = h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken);
        await called.Task.WaitAsync(_timeout, TestContext.CancellationToken);

        try
        {
            // The first may throw. What counts is that the lock is free, and that no later dispose waits for ever.
            var first = DisposeAsync();
            await Task.WhenAny(first, Task.Delay(_soon, TestContext.CancellationToken));
            var second = DisposeAsync();
            await Task.WhenAny(second, Task.Delay(_soon, TestContext.CancellationToken));

            (first.Status, second.Status, h.Owner.IsLockHeld).ShouldBe((TaskStatus.RanToCompletion, TaskStatus.RanToCompletion, false));
        }
        finally
        {
            unblock.Set();
            never.TrySetResult();
            _ = change.ContinueWith(static t => t.Exception, TaskScheduler.Default);
        }

        Task HangAsync(CancellationToken token)
        {
            RegisterCallback(token, what, unblock);
            called.TrySetResult();
            return never.Task;
        }

        Task DisposeAsync() => Task.Run(
            async () =>
            {
                var before = SynchronizationContext.Current;

                if (hasContext)
                    SynchronizationContext.SetSynchronizationContext(new HostContext());

                ValueTask dispose;

                try
                {
                    dispose = h.Owner.DisposeAsync();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(before);
                }

                await dispose;
            },
            CancellationToken.None);
    }

    // A question holds nothing that a dispose or a change of the policy waits for.
    [TestMethod]
    [DataRow("dispose")]
    [DataRow("policy")]
    [DataRow("wait")]
    public async Task Question_FromInsideWhichTheInstanceIsUsed_ComesToAnEnd(string what)
    {
        await using var h = await OpenAsync("local");
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.HighestRun = async (_, _) =>
        {
            try
            {
                if (what is "dispose")
                    await h.Owner.DisposeAsync();
                else if (what is "policy")
                    await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, CancellationToken.None);
                else
                    await h.WaitAsync(cancellationToken: CancellationToken.None);

                done.TrySetResult(null);
            }
            catch (Exception ex)
            {
                done.TrySetResult(ex);
            }

            return 0;
        };

        await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken);
        var error = await done.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        (error is InvalidOperationException).ShouldBe(what is "wait");
    }

    // Chains that leftovers name

    // The chains of the leftovers that were deleted before the one that could not be are not forgotten.
    [TestMethod]
    public async Task PolicyChange_ThatCannotRemoveEveryLeftover_LeavesTheChainsOfThoseItRemovedToTheNextRun()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        await using var h = await OpenWithChainsAsync("local");
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "offsite", chain, 1);
        WriteCursor(h.Repo, "third", Guid.NewGuid(), 1);
        var policy = NewPolicy(2 * Month, "local");

        using (new FileStream(h.Repo.Layout.Backup.GetCursorFile("third").PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Should.ThrowAsync<IOException>(
                () => h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.None, TestContext.CancellationToken));
        }

        // The file of the one is gone, so nothing but the call that failed knew of its chain.
        TargetFiles(h.Repo.Layout).ShouldBe(["local", "third"]);
        h.CompleteRun(2);
        await h.SettleAsync(2, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count > 0);
        h.Work.Closings.ShouldBe([("offsite", chain)]);
    }

    // An attach that fails once the leftovers are gone leaves their chains for the one that is made again to name.
    [TestMethod]
    public async Task Attach_ThatIsMadeAgainAfterItFailed_StillNamesTheChainsOfTheLeftovers()
    {
        await using var h = await OpenAsync();
        var chain = Guid.NewGuid();
        WriteCursor(h.Repo, "local", chain, 1);

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyDirectoriesReady)
                throw new IOException("The volume has gone.");
        };

        await Should.ThrowAsync<IOException>(
            () => h.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, TestContext.CancellationToken));
        h.Owner.StepHook = null;
        TargetFiles(h.Repo.Layout).ShouldBeEmpty();

        var result = await h.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, TestContext.CancellationToken);
        result.ChainsLeftOpen.Select(c => (c.TargetId, c.ChainId)).ShouldBe([("local", chain)]);
    }

    // A leftover of another content kind that a session start could not delete is replaced by the files of the new chain, and its chain is closed.
    [TestMethod]
    public async Task LeftoverOfAnotherContentKindThatCouldNotBeDeleted_IsNotLostToTheNewBase()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        await using var h = await OpenAsync("local");
        await h.Owner.DisposeAsync();
        var chain = Guid.NewGuid();
        var cursorFile = h.Repo.Layout.Backup.GetCursorFile("local");
        BackupKeyFile.Write(cursorFile, new BackupCursorFile(chain, BackupTargetContent.DeletedFilesOnly, ChangeSet(1)).GetContent());

        using (new FileStream(cursorFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
            await h.OpenOwnerAsync();

        h.CompleteRun(2, "local");
        await h.SettleAsync(2, "local");
        h.CompleteRun(3);
        await h.SettleAsync(3, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count > 0);
        h.Work.Closings.ShouldBe([("local", chain)]);
    }

    // Not the default one, as on the thread of a user interface.
    private sealed class HostContext : SynchronizationContext;

    private static void RegisterCallback(CancellationToken token, string what, ManualResetEventSlim unblock)
    {
        token.Register(() =>
        {
            if (what is "throws")
                throw new InvalidOperationException("The connection is closed already.");

            unblock.Wait(_timeout);
        });
    }
}
