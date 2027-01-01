using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.PolicyCallTestSupport;

namespace FulcrumFS;

// The removal of a target from the backup policy, and the change of its content, which removes it and adds it again (the plan's 9.1): the order of the writes, an
// interruption at each step, the chain that is given up, and what the gate lets be destroyed before and after. The runs are real, and the work on the targets is
// scripted.
[PrefixTestClass]
public sealed class RepoOwnerTargetRemovalTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Removal_IsMadeByTheWriteOfThePolicy_AndThenTheFilesGo_AndTheChainIsClosed()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite", "third");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();
        var files = new List<(RepoOwnerStep Step, string Files, bool IsKnown)>();

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyFileReady or RepoOwnerStep.PolicyFileWritten or RepoOwnerStep.TargetsRemoved or RepoOwnerStep.TargetFilesRemoved)
                files.Add((step, string.Join(' ', TargetFiles(h.Repo.Layout)), h.Owner.BackupPolicy!.Targets.Count is 3));
        };

        var result = await RemoveAsync(h, "local", "third");

        (result.Changed, result.Attached, result.TargetsAdded.Count).ShouldBe((true, false, 0));
        result.TargetsRemoved.ShouldBe(["offsite"]);
        result.ChainsLeftOpen.ShouldBeEmpty();
        h.Work.Closings.ShouldBe([("offsite", chain)]);
        files.ShouldBe(
        [
            (RepoOwnerStep.PolicyFileReady, "local offsite third", true),
            (RepoOwnerStep.PolicyFileWritten, "local offsite third", true),
            (RepoOwnerStep.TargetsRemoved, "local offsite third", false),
            (RepoOwnerStep.TargetFilesRemoved, "local third", false),
        ]);
        PolicyOnDisk(h.Repo.Layout).ShouldBe(NewPolicy("local", "third"));
        h.Owner.RunDue.HasFlag(RepoRunDue.LeftByOperation).ShouldBeTrue();

        // The others go on in their chains.
        await run.CommittedAsync(adds: 1);
        (await CallAsync(run)).SealedRun.ShouldBe(2);
        await h.SettleAsync(2, "local", "third");
        h.Work.RunsOf("offsite").ShouldBe([1]);
        await Should.ThrowAsync<InvalidOperationException>(() => h.WaitAsync(targetId: "offsite"));
    }

    // Before the write the target is still one of the policy, with its files, and goes on. After it, whatever is left of it goes before a target of that ID can start
    // a chain, which is then a new one.
    [TestMethod]
    [DataRow(nameof(RepoOwnerStep.PolicyDirectoriesReady), false)]
    [DataRow(nameof(RepoOwnerStep.PolicyFileReady), false)]
    [DataRow(nameof(RepoOwnerStep.PolicyFileMoved), true)]
    [DataRow(nameof(RepoOwnerStep.PolicyFileWritten), true)]
    [DataRow(nameof(RepoOwnerStep.TargetsRemoved), true)]
    [DataRow(nameof(RepoOwnerStep.TargetFilesRemoved), true)]
    public async Task Removal_InterruptedAtAStep_IsMadeOrNot_AndTheTargetThatIsAddedAgainHasANewChain(string interruptedAt, bool isRemoved)
    {
        foreach (bool isRestarted in new[] { false, true })
        {
            await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
            h.Work.KeepEverything();
            var run = await StartChainsAsync(h);
            var chain = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();
            var step = Enum.Parse<RepoOwnerStep>(interruptedAt);
            InterruptAt(h.Owner, step);
            await Should.ThrowAsync<InterruptedException>(() => RemoveAsync(h, "local"));
            h.Owner.StepHook = null;

            if (isRestarted)
            {
                await h.Owner.DisposeAsync();
                await h.OpenOwnerAsync();
                run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
            }

            await h.Owner.EnsureLockAsync(Token);
            PolicyOnDisk(h.Repo.Layout).ShouldBe(isRemoved ? NewPolicy("local") : NewPolicy("local", "offsite"));
            h.Owner.BackupPolicy.ShouldBe(PolicyOnDisk(h.Repo.Layout));

            // The runs between are what the target that is added again must not go on over.
            for (int i = 0; i < 2; i++)
            {
                await run.CommittedAsync(adds: 1);
                await CallAsync(run);
            }

            await h.SettleAsync(3, "local");

            if (!isRemoved)
            {
                await h.SettleAsync(3, "offsite");
                CursorChain(h.Repo.Layout, "offsite").ShouldBe(chain);
                h.Work.Closings.ShouldBeEmpty();
                continue;
            }

            // Where the files still named the chain when the process ended, or it did not end, the runs have closed it.
            if (!isRestarted || step is not RepoOwnerStep.TargetFilesRemoved)
                await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Contains(("offsite", chain)));

            (await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, Token)).TargetsAdded.ShouldBe(["offsite"]);
            h.StatusOf("offsite").AppliedThroughRun.ShouldBeNull();
            (await CallAsync(run)).SealedRun.ShouldBe(4);
            await h.SettleAsync(4, "offsite");
            CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull().ShouldNotBe(chain);
            h.Work.PassesOf("offsite")[^1].BeganWithoutCursor.ShouldBeTrue();
        }
    }

    [TestMethod]
    [DataRow(nameof(RepoOwnerStep.PolicyFileReady), false)]
    [DataRow(nameof(RepoOwnerStep.TargetsRemoved), true)]
    public async Task Removal_WhoseOwnershipIsLost_ChangesNothingAfterThat_AndTheNextSessionGoesOn(string lostAt, bool isRemoved)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        h.Work.KeepEverything();
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();
        LoseAfter(h.Owner, Enum.Parse<RepoOwnerStep>(lostAt));

        if (isRemoved)
            (await RemoveAsync(h, "local")).TargetsRemoved.ShouldBe(["offsite"]);
        else
            (await Should.ThrowAsync<IOException>(() => RemoveAsync(h, "local"))).Message.ShouldContain("session ended");

        h.Owner.IsLockHeld.ShouldBeFalse();
        TargetFiles(h.Repo.Layout).ShouldBe(["local", "offsite"]);
        CursorChain(h.Repo.Layout, "offsite").ShouldBe(chain);

        await h.Owner.EnsureLockAsync(Token);
        TargetFiles(h.Repo.Layout).ShouldBe(isRemoved ? ["local"] : ["local", "offsite"]);
        await CallAsync(run);
        h.Owner.BackupTargets.GetStatuses().Count.ShouldBe(isRemoved ? 1 : 2);
    }

    // The target needs not answer: the call has succeeded, names the chain, and each later run tries again, which the chain brings.
    [TestMethod]
    [DataRow("away")]
    [DataRow("unknown")]
    [DataRow("hangs")]
    public async Task ChainThatCannotBeClosed_IsLeftOpen_AndClosedByALaterRun(string what)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local", "offsite");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();

        switch (what)
        {
            case "away":
                h.Work.Closing = (_, _) => throw new IOException("The target is away.");
                break;
            case "unknown":
                h.Provider.IsUnknown = id => id is "offsite";
                break;
            default:
                h.Work.Closing = (_, token) => Task.Delay(System.Threading.Timeout.Infinite, token);
                break;
        }

        var left = (await RemoveAsync(h, "local").WaitAsync(Timeout, Token)).ChainsLeftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("offsite", chain));
        left.Failure.ShouldNotBeNull();
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);
        h.Targets.GetChainsToClose().ShouldHaveSingleItem().ChainId.ShouldBe(chain);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
        (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((true, true));

        h.Work.Closing = (_, _) => Task.CompletedTask;
        h.Provider.IsUnknown = null;
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 0);
        h.Work.Closings[^1].ShouldBe(("offsite", chain));
        h.Work.RunsOf("offsite").ShouldBe([1]);
    }

    // A pass that was cancelled can still be creating the chain, so the chain is closed once the pass has returned: a closing that came before it would find nothing
    // there, or somebody working on it. The pass writes no cursor.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ChainOfATargetWhosePassHasNotReturned_IsClosedOnceItHas(bool returnsInTime)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(returnsInTime ? Timeout : TimeSpan.FromSeconds(1), "local", "offsite");
        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hasReturned = false;

        h.Work.Script("offsite", async pass =>
        {
            await pass.WriteBaseAsync(new BackupBaseFile(Guid.NewGuid(), pass.Target.Content, pass.Through));
            written.TrySetResult();
            await released.Task;
            Volatile.Write(ref hasReturned, true);
            await ScriptedBackupTargetWork.ApplyAsync(pass, pass.Through);
        });

        h.Work.Closing = (_, _) => Volatile.Read(ref hasReturned) ? Task.CompletedTask : throw new InvalidOperationException("The pass has not returned.");
        await CallAsync(run);
        await written.Task.WaitAsync(Timeout, Token);
        var chain = BaseChain(h.Repo.Layout, "offsite").ShouldNotBeNull();
        var call = RemoveAsync(h, "local");

        if (returnsInTime)
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 1);
            await Task.Delay(50, Token);
            (call.IsCompleted, h.Work.Closings.Count).ShouldBe((false, 0));
            released.SetResult();
            (await call.WaitAsync(Timeout, Token)).ChainsLeftOpen.ShouldBeEmpty();
        }
        else
        {
            (await call.WaitAsync(Timeout, Token)).ChainsLeftOpen.ShouldHaveSingleItem().Failure.ShouldBeOfType<TimeoutException>();
            h.Work.Closings.ShouldBeEmpty();
            released.SetResult();
            await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Work.IsRunning("offsite"));
            await CallAsync(run);
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 0);
        }

        h.Work.Closings.ShouldBe([("offsite", chain)]);
        TargetFiles(h.Repo.Layout).ShouldNotContain("offsite");
    }

    // --- The gate ---

    // A target that is removed holds the gate until the policy says that it is, whatever becomes of the call. After that nothing waits for it any more, and a run is not
    // needed for that.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeletedGroup_ThatOnlyTheRemovedTargetLacks_IsKeptUntilTheRemoval_AndGoesAfterIt(bool fails)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = await StartChainsAsync(h);
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        var file = h.Repo.CreateExistingFile();
        await run.CommittedAsync(deletes: file);
        (await CallAsync(run)).SealedRun.ShouldBe(2);
        await h.SettleAsync(2, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("offsite").Failure is not null);
        run.WhereIs(file).ShouldBe("retained");

        if (fails)
        {
            InterruptAt(h.Owner, RepoOwnerStep.PolicyFileReady);
            await Should.ThrowAsync<InterruptedException>(() => RemoveAsync(h, "local"));
            h.Owner.StepHook = null;
            await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
            await CallAsync(run);
            await Task.Delay(50, Token);
            run.WhereIs(file).ShouldBe("retained");
            SealedChangeSets.FileNames(h.Repo.Layout).ShouldBe(["0000000002.changes"]);
        }

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.PolicyFileReady or RepoOwnerStep.PolicyFileWritten)
                run.WhereIs(file).ShouldBe("retained");
        };

        await RemoveAsync(h, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => run.WhereIs(file) is "gone" && SealedChangeSets.FileNames(h.Repo.Layout).Count is 0);
    }

    // The target that stays is behind: what it lacks is not destroyed on account of the removal of the one that has it.
    [TestMethod]
    public async Task DeletedGroup_ThatATargetThatStaysLacks_IsKept()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = await StartChainsAsync(h);
        h.Work.Script("local", _ => throw new IOException("The target is away."));
        var file = h.Repo.CreateExistingFile();
        await run.CommittedAsync(deletes: file);
        await CallAsync(run);
        await h.SettleAsync(2, "offsite");
        await RemoveAsync(h, "local");
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").State is BackupTargetState.Failed && !h.Targets.IsReclaiming);
        run.WhereIs(file).ShouldBe("retained");

        h.Work.Script("local", null);
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => run.WhereIs(file) is "gone");
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(2);
    }

    // --- The content of a target ---

    // The ID stays the same, and the chain cannot: the old one is closed, and the gate holds until the base of the new one is complete, also after an interruption
    // that leaves the cursor of the old one.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangeOfContent_GivesTheTargetANewChain_AndHoldsTheGateUntilItHasItsBase(bool isInterrupted)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();
        var policy = NewPolicy("local") with { Targets = [new("local"), new("offsite") { Content = BackupTargetContent.DeletedFilesOnly }] };

        if (isInterrupted)
        {
            InterruptAt(h.Owner, RepoOwnerStep.TargetsRemoved);
            await Should.ThrowAsync<InterruptedException>(() => SetAsync());
            await h.Owner.DisposeAsync();
            CursorChain(h.Repo.Layout, "offsite").ShouldBe(chain);
            await h.OpenOwnerAsync();
            run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        }
        else
        {
            var result = await SetAsync();
            result.TargetsAdded.ShouldBe(["offsite"]);
            result.TargetsRemoved.ShouldBe(["offsite"]);
        }

        h.Owner.BackupPolicy.ShouldBe(policy);
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);
        h.StatusOf("offsite").AppliedThroughRun.ShouldBeNull();
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();

        h.Work.HighestRun = (_, _) => throw new IOException("The target is away.");
        var file = h.Repo.CreateExistingFile();
        await run.CommittedAsync(deletes: file);
        await CallAsync(run);
        await h.SettleAsync(2, "local");
        run.WhereIs(file).ShouldBe("retained");
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Count is 1);
        h.Work.Closings.ShouldBe([("offsite", chain)]);

        h.Work.HighestRun = (_, _) => Task.FromResult(0L);
        await CallAsync(run);
        await h.SettleAsync(3, "offsite");
        CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull().ShouldNotBe(chain);
        await RepoOwnerTestHarness.WaitUntilAsync(() => run.WhereIs(file) is "gone");

        Task<BackupPolicyChangeResult> SetAsync() => h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.RemoveTargets, Token);
    }

    // The new target must not find a cursor of the old one that nobody can read: it would be stopped by it.
    [TestMethod]
    public async Task ChangeOfContent_RemovesACursorThatCannotBeRead()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = await StartChainsAsync(h);
        File.WriteAllText(h.Repo.Layout.Backup.GetCursorFile("offsite").PathExport, "nothing");
        var policy = NewPolicy("local") with { Targets = [new("local"), new("offsite") { Content = BackupTargetContent.DeletedFilesOnly }] };

        (await h.Owner.SetBackupPolicyAsync(policy, BackupPolicyChanges.RemoveTargets, Token)).TargetsRemoved.ShouldBe(["offsite"]);
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);
        await CallAsync(run);
        await h.SettleAsync(2, "offsite");
    }

    // Nothing is asked of the target, so an instance without backup services can remove one as well, and closes nothing.
    // A cursor of a target that the policy does not name is a leftover, whatever is in it. A temporary file beside it need not have been written to its end.
    [TestMethod]
    public async Task LeftoverThatCannotBeRead_IsSaidToBeAChainThatIsNotKnown()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var file = h.Repo.Layout.Backup.GetCursorFile("offsite");
        File.WriteAllText(file.PathExport, "nothing");
        File.WriteAllText(BackupDirectory.GetTemporaryFile(h.Repo.Layout.Backup.GetCursorFile("third")).PathExport, "version=");

        var result = await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "third"), BackupPolicyChanges.None, Token);
        TargetFiles(h.Repo.Layout).ShouldNotContain("third");
        var left = result.ChainsLeftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("offsite", null));
        left.Failure.ShouldNotBeNull().Message.ShouldContain(file.PathDisplay);
    }

    [TestMethod]
    public async Task Removal_ByAnInstanceWithoutServices_LeavesTheChainOpen()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        await StartChainsAsync(h);
        await h.Owner.DisposeAsync();
        await using var owner = h.Repo.NewOwner();

        var result = await owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.RemoveTargets, Token);
        var left = result.ChainsLeftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.Failure, owner.BackupTargets.IsRunDue).ShouldBe(("offsite", null, false));
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);
    }

    // The change is made once the policy is written, so a file that something holds open does not fail the call. It is a leftover, which goes before the ID can be used
    // again.
    [TestMethod]
    public async Task FileOfARemovedTarget_ThatCannotBeDeleted_DoesNotFailTheCall_AndIsNotGoneOnWith()
    {
        RepoOwnerTestHarness.RequireWindows("An open file keeps itself from being deleted");
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local", "offsite");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();

        using (File.Open(h.Repo.Layout.Backup.GetCursorFile("offsite").PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await RemoveAsync(h, "local");
            result.TargetsRemoved.ShouldBe(["offsite"]);
            result.ChainsLeftOpen.ShouldBeEmpty();
            h.Work.Closings.ShouldBe([("offsite", chain)]);
            TargetFiles(h.Repo.Layout).ShouldBe(["local", "offsite"]);

            // While it is there no target can have the ID.
            await Should.ThrowAsync<IOException>(() => h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, Token));
            h.Owner.BackupPolicy.ShouldBe(NewPolicy("local"));
        }

        await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, Token);
        await CallAsync(run);
        await h.SettleAsync(2, "offsite");
        CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull().ShouldNotBe(chain);
    }

    private static async Task<RepoHousekeepingTestHarness> StartChainsAsync(BackupTargetWorkTestHarness h)
    {
        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        (await CallAsync(run)).SealedRun.ShouldBe(1);
        await h.SettleAsync(1, [.. h.Owner.BackupPolicy!.Targets.Select(t => t.Id)]);

        return run;
    }

    private Task<BackupPolicyChangeResult> RemoveAsync(BackupTargetWorkTestHarness h, params string[] left)
    {
        return h.Owner.SetBackupPolicyAsync(NewPolicy(left), BackupPolicyChanges.RemoveTargets, Token);
    }

    private static async Task<FileRepoRunResult> CallAsync(RepoHousekeepingTestHarness h)
    {
        var result = await h.Run.RunAsync().WaitAsync(Timeout);
        result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"{result.NotSealed} {result.Failure}");

        return result;
    }
}
