using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// What the second review of the reclaim found, each with the test that showed it, and what it made sure of.
[PrefixTestClass]
public sealed class ReclaimSecondReviewTests
{
    private static readonly TimeSpan _interval = TimeSpan.FromMinutes(15);

    public required TestContext TestContext { get; set; }

    // The chain of one target is looked at, and then the pass of the other is waited for. Meanwhile the first chain is set back, and a pass begins for it, which
    // has not come to look at it. Nothing is destroyed by the look from before.
    [TestMethod]
    public async Task ChainThatChangesBeforeAPassThatHasNotCompleted_IsLookedAtOnceMore()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var offsite = h.Work.HoldNext("offsite");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        var offsitePass = await offsite.EnteredAsync();
        await h.Backup.SettleAsync(2, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);

        // The next reclaim has something to destroy, looks at the chain that nothing works on, and waits for the pass.
        int looks = h.Work.Checks.Count;
        await ScriptedBackupTargetWork.ApplyAsync(offsitePass, h.Backup.CursorOnDisk("local")!.AsOf);
        h.Targets.StartWork(h.Backup.CursorOnDisk("local")!.AsOf, []);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Checks.Count > looks && !h.Targets.IsCheckingChain);
        h.Work.Checks[looks..].ShouldBe(["local"]);

        h.SetChainMismatch("local");
        var local = h.Work.HoldNext("local");
        await h.DeleteFilesAsync();
        await h.RunAsync();
        await local.EnteredAsync();

        // Long enough for the reclaim to go on, if it does not wait for the pass of the first target.
        offsite.Release();
        await Task.Delay(1000, TestContext.CancellationToken);
        string where = h.WhereIs(files[0]);
        local.Fail(new BackupTargetStoppedException("The chain is as of an earlier change set."));
        await h.SettleAsync();
        where.ShouldBe("retained");
    }

    // The same where it is a slow answer that is waited for, the second time as well.
    [TestMethod]
    public async Task ChainThatChangesWhileTheSecondLookAtAnotherIsWaitedFor_IsLookedAtOnceMore()
    {
        var accessWait = TimeSpan.FromSeconds(20);
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(accessWait, "local", "offsite");
        var first = new ReclaimTestHarness.HeldCheck();
        var second = new ReclaimTestHarness.HeldCheck();
        int looks = 0;
        bool isSetBack = false;

        h.Work.ChainCheck = (id, _, _) =>
        {
            if (id is "offsite")
                return (Interlocked.Increment(ref looks) is 1 ? first : second).EnterAsync();

            return Volatile.Read(ref isSetBack) ? throw new BackupTargetStoppedException("The chain is as of an earlier change set.") : Task.CompletedTask;
        };

        int before = h.Work.Checks.Count(id => id is "local");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await first.EnteredAsync();
        h.Backup.Repo.Time.Advance(accessWait);
        first.Release();
        await second.EnteredAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Checks.Count(id => id is "local") == before + 2);

        // A day later.
        await Task.Delay(100, TestContext.CancellationToken);
        Volatile.Write(ref isSetBack, true);
        h.Backup.Repo.Time.Advance(TimeSpan.FromDays(1));
        second.Release();
        await h.SettleAsync();
        h.ShouldBeRetained(files);
    }

    // A run works out when the next one is due right after it has started the reclaim, which it does by itself where no target has anything to do. The reclaim
    // is under way then, and when it has failed nobody works it out again.
    [TestMethod]
    [DataRow("in use")]
    [DataRow("held")]
    public async Task ReclaimThatFailsAfterItsRunHasEnded_IsTriedAgainAnIntervalLater(string what)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();
        repo.AttachPolicyOnDisk(NewPolicy("local"));
        var work = new ScriptedBackupTargetWork();

        await using var owner = repo.NewOwner(
            schedule: HousekeepingSchedule.Every(_interval), backupServices: new RecordingProvider().ToServices(), backupTargetWork: work);

        await owner.OpenAsync(create: false);
        var run = RepoHousekeepingTestHarness.Over(repo, owner);
        var targets = owner.BackupTargets;
        await RunAsync();
        await RunAsync();
        targets.IsRunDue.ShouldBeFalse();

        if (what is "in use")
            work.KeepEverything();
        else
            owner.Groups.MovingRetainedHook = _ => throw new IOException("Something holds a file of the group open.");

        var file = RepoHousekeepingTestHarness.NewFileId();
        ReclaimTestHarness.CreateGroup(repo.Layout.GetGroupDirectory(file), file);
        await run.CommittedAsync(deletes: file);
        await RunAsync();
        targets.IsRunDue.ShouldBeTrue();

        // The reclaim is held until its run has worked out the next one, as it is by a target that takes longer to answer than a run to end.
        using var goOn = new ManualResetEventSlim();

        targets.ReclaimHook = (step, _) =>
        {
            if (step is BackupReclaimStep.Listed)
                goOn.Wait(RepoOwnerTestHarness.Timeout);
        };

        var result = await run.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        goOn.Set();
        await SettleAsync();
        targets.ReclaimHook = null;
        run.WhereIs(file).ShouldBe("retained");
        targets.IsRunDue.ShouldBeTrue();

        // The scheduler spreads the times by a part of the interval.
        (result.NextRunDue.ShouldNotBeNull() - repo.Time.UtcNow).ShouldBeLessThan(_interval * 2);

        async Task RunAsync()
        {
            await run.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
            await SettleAsync();
        }

        Task SettleAsync() => RepoOwnerTestHarness.WaitUntilAsync(() => IsIdle() && !targets.IsReclaiming && !targets.IsCheckingChain && IsIdle());

        bool IsIdle() => targets.GetStatuses().All(s => s.State is not (BackupTargetState.ApplyRunning or BackupTargetState.BaseRunning));
    }

    // What the code of the host throws is not taken for damage in the repository, whatever its type: no run is made for that, and the target has nothing to do.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TargetWhoseAnswerCannotBeUnderstood_IsAskedAgainByTheNextRun(bool isProvider)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;

        if (isProvider)
            h.Backup.Provider.Inside = (_, _) => throw new InvalidDataException("The answer of the vault cannot be read.");
        else
            h.Work.ChainCheck = (_, _, _) => throw new NotSupportedException("The answer of the target cannot be read.");

        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);
        h.Targets.IsRunDue.ShouldBeTrue();
        h.Backup.Provider.Inside = null;
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // Another history that shares everything up to the cursor has begun with a change set of its own, and chain.info does not say so yet. An apply stops there,
    // and the look of a reclaim passes it. What goes is what the chain has: the other history knows of nothing that it could take from a file deleted before.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ForeignManifestOrPlanBetweenThePassAndTheReclaim_CostsNothingThatTheChainLacks(bool isManifest)
    {
        await using var h = await CreateAsync();
        h.IsReclaimed = true;
        var file = h.AddToBase(3, "$main.txt=old", "small.jpg=small");
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=old", "small.jpg=small");
        h.Seal(ChangeSetLine.Deleted(file));
        await h.OpenOwnerAsync();
        var gate = new RepoOwnerTestHarness.Gate();

        h.Owner.BackupTargets.ReclaimHook = (step, _) =>
        {
            if (step is BackupReclaimStep.Listed)
                gate.Enter();
        };

        await h.ShouldSucceedAsync();
        gate.WaitUntilReached();
        var header = new ManifestHeader(h.Address.ChainId, new ChangeSetReference(3, Guid.NewGuid()), 3, Reference(2), Times(3));
        string key = isManifest ? BackupChainLayout.GetManifestKey(3) : BackupChainLayout.GetPlanKey(3);
        h.Fake.SetObject(h.Address, key, RestoreTestHarness.Write(header, [], isPlan: !isManifest));
        gate.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.BackupTargets.IsReclaiming);

        h.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeFalse();
        GroupsOf(await h.ReadChainAsync())[file].Files.Keys.ShouldBe(["$main.txt", "small.jpg"], ignoreOrder: true);
        h.Owner.BackupTargets.ReclaimHook = null;
        h.Seal();
        await h.ShouldStopAsync();
    }

    // A decision of the owner and not a defect of the reclaim: the file is whole, and no backup can take it, which is reported. The target counts as having the
    // change set, so the only copy goes with the first reclaim after the deletion. A change of that has to change this test.
    [TestMethod]
    public async Task DeletedFileThatNoBackupCanTake_IsDestroyedAllTheSame()
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere .NET cannot give a file such a name");

        await using var h = await CreateAsync();
        h.IsReclaimed = true;
        var file = BackupTestSupport.MakeFile(1, 1);
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Retained, $"$main.a{(char)0xD83D}=content");
        h.Seal(ChangeSetLine.Deleted(file));
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.BackupTargets.IsReclaiming);
        h.Status.FilesLeftOut.ShouldBe(1);
        GroupsOf(await h.ReadChainAsync()).ShouldBeEmpty();
        h.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeFalse();
    }
}
