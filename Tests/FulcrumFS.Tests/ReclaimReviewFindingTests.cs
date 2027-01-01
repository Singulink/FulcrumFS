using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// What the independent review of the reclaim found, each with the test that showed it, and guards that no other test covered then.
[PrefixTestClass]
public sealed class ReclaimReviewFindingTests
{
    // Long enough for a reclaim that nothing holds up, on a loaded machine too.
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(10);

    public required TestContext TestContext { get; set; }

    // The call to the target never returns. The target is gone for good and is removed, which needs nothing from it (the plan's 9.1). The one that is left has
    // everything, so everything goes, although the call is still under way.
    [TestMethod]
    public async Task TargetWhoseCheckNeverReturns_DoesNotHoldTheReclaimUp_OnceItIsRemoved()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var check = h.HoldCheck("offsite");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await check.EnteredAsync();

        await h.Backup.ChangeTargetsAsync("local");
        var later = await h.DeleteFilesAsync();
        await h.RunAsync();
        await h.Backup.SettleAsync(3, "local");
        var result = await h.RunAsync();

        try
        {
            // The change set goes after the groups.
            await WaitAsync(() => h.RetainedGroups.Count is 0 && !h.Targets.IsReclaiming);
            (h.RetainedGroups.Count, h.Targets.IsReclaiming, result.ReclaimFailure).ShouldBe((0, false, null));
            h.ShouldBeGone([.. files, .. later]);
        }
        finally
        {
            check.Release();
        }
    }

    // The cursor and the chain of a target agree, and are of another history than the repository, which has a change set of its own at that number. The gate
    // goes by the lower cursor of the other target.
    [TestMethod]
    public async Task CursorThatNamesAChangeSetThatIsNotTheRepositorys_HoldsEverything_AlsoWhereItIsNotTheLowest()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();

        // One target is behind by the last change set.
        h.Work.Script("local", _ => throw new IOException("The target is away."));
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.ChangeSets.ShouldBe([2, 3]);

        await h.RestartAsync(() =>
        {
            var file = h.Layout.Backup.GetCursorFile("offsite");
            var cursor = BackupCursorFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull();
            cursor.AsOf.Run.ShouldBe(3);
            BackupKeyFile.Write(file, (cursor with { AsOf = new ChangeSetReference(3, Guid.NewGuid()) }).GetContent());
        });

        // Both are away for the passes, which would find it out, and can be reached again for the reclaim.
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);
    }

    // A change set below the gate that is not the one which the targets have: the one after it names another before it. It names a file whose deletion only a
    // later run has reported, which a target still lacks.
    [TestMethod]
    public async Task ChangeSetThatIsNotTheOneBeforeTheNext_DestroysNothing()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        var file = (await h.DeleteFilesAsync()).Single();
        await h.RunAndSettleAsync();
        h.ChangeSets.ShouldBe([2, 3, 4]);

        var known = new SealedChangeSets(h.Layout).All[0].Header;
        var foreign = new ChangeSetHeader(new ChangeSetReference(2, Guid.NewGuid()), known.Previous, known.Times);

        using (var stream = File.Create(h.Layout.Backup.GetChangeSetFile(2).PathExport))
        using (var writer = new ChangeSetWriter(stream, foreign))
        {
            writer.Write(ChangeSetLine.Deleted(file));
            writer.Complete();
        }

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.Backup.StatusOf("offsite").AppliedThroughRun.ShouldBe(3);
        h.ShouldBeRetained(file);
    }

    // Each target works for one and a half intervals between two runs, and the two take turns, so one of them is under way whenever the other ends. Both are up
    // to date again and again, and a reclaim gets its look at each between two of its passes.
    [TestMethod]
    public async Task PassesThatTakeTurns_DoNotKeepTheReclaimFromStartingForEver()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var first = await h.DeleteFilesAsync();
        var held = h.Work.HoldNext("offsite");
        await h.RunAsync();
        await held.EnteredAsync();
        await h.Backup.SettleAsync(2, "local");
        string busy = "offsite";
        string free = "local";

        for (int i = 0; i < 6; i++)
        {
            // The run starts a pass for the target that is free. Then the one that was busy ends.
            await h.DeleteFilesAsync();
            var next = h.Work.HoldNext(free);
            await h.RunAsync();
            await next.EnteredAsync();
            held.Release();
            string ending = busy;
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Backup.StatusOf(ending).State is not BackupTargetState.ApplyRunning);
            (held, busy, free) = (next, free, busy);
        }

        // Both have had the first deletion for a long time.
        h.Targets.GetStatuses().ShouldAllBe(s => s.AppliedThroughRun >= 5);
        string where = h.WhereIs(first[0]);
        held.Release();
        await h.SettleAsync();
        where.ShouldBe("gone");
    }

    // Guards that no other test covers

    [TestMethod]
    public async Task FileWhoseLockIsNotHadInTime_KeepsItsGroupAndTheChangeSet()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(TimeSpan.FromMilliseconds(500), "local");
        var files = await h.DeleteFilesAsync(2);

        // The run that moves the groups needs the lock as well.
        h.Work.KeepEverything();
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;

        using (await h.Owner.FileLocks.LockAsync(files[0], TestContext.CancellationToken))
        {
            await h.RunAndSettleAsync();
            h.ShouldBeRetained(files[0]);
            h.ShouldBeGone(files[1]);
            h.ChangeSets.ShouldBe([2]);
        }

        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<TimeoutException>();
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    // The access wait is three times as long as what the gate has here to be empty.
    [TestMethod]
    public async Task GateIsEmptySoon_WhileAReclaimWaitsForTheLockOfAFile()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var file = (await h.DeleteFilesAsync()).Single();
        var gate = h.HoldReclaimAt(BackupReclaimStep.Checked);
        await h.RunAsync();
        gate.WaitUntilReached();

        using (await h.Owner.FileLocks.LockAsync(file, TestContext.CancellationToken))
        {
            gate.Open();
            await Task.Delay(200, TestContext.CancellationToken);
            h.Targets.IsReclaiming.ShouldBeTrue();
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            await h.Targets.WaitUntilGateIsEmptyAsync(TestContext.CancellationToken).WaitAsync(_soon, TestContext.CancellationToken);
        }

        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        await h.RunAndSettleAsync();
        h.ShouldBeGone(file);
    }

    [TestMethod]
    public async Task PassThatWaitsForACheck_StartsOnceItReturns_WithNoRunAndNoWaitInBetween()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var check = h.HoldCheck("local");
        await h.DeleteFilesAsync();
        await h.RunAsync();
        await check.EnteredAsync();
        await h.DeleteFilesAsync();
        await h.RunAsync();
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        check.Release();
        await WaitAsync(() => h.Backup.StatusOf("local").AppliedThroughRun is 3);
        h.Backup.StatusOf("local").AppliedThroughRun.ShouldBe(3);
    }

    [TestMethod]
    public async Task TargetThatHeldEverything_IsRemoved_AndTheRestGoesWithNoRunInBetween()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);

        await h.Backup.ChangeTargetsAsync("local");
        await WaitAsync(() => h.ChangeSets.Count is 0);
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    // Nothing that a run could do would let anything be destroyed, so no run is made for it.
    [TestMethod]
    public async Task GateThatATargetWithoutAChainHolds_AndDamageAtItsNumber_MakeNoWorkDue()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Targets.IsWorkDue.ShouldBeTrue();

        h.Work.HighestRun = (target, _) => throw new IOException($"The target {target} is away.");
        await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken);
        await h.RunAndSettleAsync();
        h.Targets.IsWorkDue.ShouldBeFalse();
        h.ShouldBeRetained(files);

        await h.Backup.ChangeTargetsAsync("local");
        await h.SettleAsync();
        File.WriteAllText(h.Layout.Backup.GetChangeSetFile(2).PathExport, "damaged");
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        var result = await h.RunAndSettleAsync();
        result.ReclaimFailure.ShouldBeOfType<InvalidDataException>();
        h.Targets.IsWorkDue.ShouldBeFalse();
        h.ShouldBeRetained(files);
    }

    // What the other instance has done is not reported as a loss, and neither is what a reclaim of the session before comes to.
    [TestMethod]
    public async Task ChangeSetsThatAnotherInstanceHasDestroyed_AreNotReportedAsLost()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var check = h.HoldCheck("local");
        await h.RunAsync();
        await check.EnteredAsync();
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        // The other instance is there between the two sessions of this one.
        h.Layout.Backup.GetChangeSetFile(2).Delete();
        h.RetainedGroups.ForEach(f => h.Layout.GetRetainedGroupDirectory(f).Delete(recursive: true));
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        check.Fail(new IOException("The target is away."));
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming && !h.Targets.IsCheckingChain);
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
    }

    // Whatever keeps a group from being moved, and whatever is not known of it, never makes it look gone: its change set would be deleted, and it would stay.
    [TestMethod]
    public void GroupThatCannotBeMoved_IsNotTakenForGone()
    {
        var h = new RepoOwnerTestHarness();
        h.Layout.FilesDirectory.Create();
        h.Layout.RetainedDirectory.Create();
        h.Layout.TempDirectory.Create();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);
        var groups = new RepoGroups(h.Layout, temp);
        var file = RepoHousekeepingTestHarness.NewFileId();
        ReclaimTestHarness.CreateGroup(h.Layout.GetRetainedGroupDirectory(file), file);
        using var destination = temp.Reserve(file);

        // Something has the name.
        ReclaimTestHarness.CreateGroup(destination.Path, file);
        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.NotMoved);
        destination.Path.Delete(recursive: true);

        // The volume goes away in the middle of the call.
        var away = h.Root.CombineDirectory("away", PathOptions.None);

        groups.MovingRetainedHook = _ =>
        {
            h.Layout.RetainedDirectory.MoveTo(away);
            throw new IOException("The volume has gone.");
        };

        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.NotMoved);
        away.MoveTo(h.Layout.RetainedDirectory);
        groups.MovingRetainedHook = null;
        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.Moved);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();

        while (!condition() && watch.Elapsed < _soon)
            await Task.Delay(20);
    }
}
