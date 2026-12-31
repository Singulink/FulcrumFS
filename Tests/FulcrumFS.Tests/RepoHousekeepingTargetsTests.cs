using FulcrumFS.Backup;

namespace FulcrumFS;

// A housekeeping run and the work on the backup targets, whose work is scripted: what a run asks the targets before its steps, whose base it starts, the number
// that it seals under, and what it starts as the last thing that it does (the plan's 7.1, steps 0 and 8, and 9.2). The workers by themselves are in
// RepoBackupTargetsTests.
[PrefixTestClass]
public sealed class RepoHousekeepingTargetsTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Run_ThatSeals_WakesTheWorkers_AndIsOverBeforeTheyAre_AndTheWaitReturnsOnceTheTargetsHaveTheRun()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        h.Work.KeepEverything();
        var run = Over(h);
        var changeSets = new SealedChangeSets(h.Repo.Layout);

        // The first run starts the base of each, whether or not it has something to report.
        var result = await CallAsync(run);

        (result.Outcome, result.SealedRun, result.NotSealed).ShouldBe((FileRepoRunOutcome.Completed, 1, NotSealedReason.None));
        await h.WaitAsync(1);

        var held = h.Work.HoldNext("offsite");
        var committed = await run.CommittedAsync(adds: 1);
        result = await CallAsync(run);

        // The run has returned while the work on a target goes on.
        result.SealedRun.ShouldBe(2);
        result.Targets.Select(target => target.TargetId).ShouldBe(["local", "offsite"]);
        (await held.EnteredAsync()).Through.ShouldBe(changeSets.LastHeader.Reference);

        var wait = h.WaitAsync(result.SealedRun);
        (await h.WaitAsync(result.SealedRun, "local")).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        await Task.Delay(50, TestContext.CancellationToken);
        wait.IsCompleted.ShouldBeFalse();

        held.Release();
        (await wait).ShouldAllBe(target => target.AppliedThroughRun == 2);

        // What the targets were brought to is what is on disk.
        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
        h.CursorOnDisk("local")!.AsOf.ShouldBe(changeSets.LastHeader.Reference);
        h.CursorOnDisk("offsite")!.AsOf.ShouldBe(changeSets.LastHeader.Reference);
        h.Work.RunsOf("local").ShouldBe([1, 2]);
    }

    [TestMethod]
    public async Task Run_WithNothingToReport_StartsWorkOnlyWhereSomethingIsDue_AndSealsNothingForIt()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h);

        await CallAsync(run);
        await h.WaitAsync(1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsWorkDue);

        // The target has everything: nothing is started.
        (await CallAsync(run)).SealedRun.ShouldBeNull();
        await Task.Delay(50, TestContext.CancellationToken);
        h.Work.RunsOf("local").ShouldBe([1]);

        // Work that failed is started again by the next run, whatever it finds.
        h.Work.Script("local", _ => throw new IOException("The target is full."));
        await run.CommittedAsync(adds: 1);
        (await CallAsync(run)).SealedRun.ShouldBe(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").Failure is not null);

        h.Work.Script("local", null);
        (await CallAsync(run)).SealedRun.ShouldBeNull();
        await h.WaitAsync(2);
        h.Work.RunsOf("local").ShouldBe([1, 2, 2]);
    }

    [TestMethod]
    public async Task Run_WithNothingToReport_InANewSession_StartsWorkUpToTheLastChangeSetOnDisk()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Work.KeepEverything();
        var run = Over(h);

        await CallAsync(run);
        await h.WaitAsync(1);

        h.Work.Script("local", _ => throw new IOException("The target is full."));
        await run.CommittedAsync(adds: 1);
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").Failure is not null);

        await h.Owner.DisposeAsync();
        h.Work.Script("local", null);
        await h.OpenOwnerAsync();
        run = Over(h);

        (await CallAsync(run)).SealedRun.ShouldBeNull();
        await h.WaitAsync(2);
        h.CursorOnDisk("local")!.AsOf.ShouldBe(new SealedChangeSets(h.Repo.Layout).LastHeader.Reference);
    }

    [TestMethod]
    public async Task Run_ThatDoesNotSeal_StartsNoWork()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h);

        run.At(RepoHousekeepingStep.ChangeSetWriting, () => throw new IOException("The volume is full."));
        var result = await CallAsync(run);

        (result.Outcome, result.NotSealed, result.SealedRun).ShouldBe((FileRepoRunOutcome.NotSealed, NotSealedReason.ChangeSetNotCommitted, null));
        (result.Failure?.Message, result.ConsecutiveFailures).ShouldBe(("The volume is full.", 0));
        await Task.Delay(50, TestContext.CancellationToken);
        h.Work.Passes.ShouldBeEmpty();

        (await CallAsync(run)).SealedRun.ShouldBe(1);
        await h.WaitAsync(1);
    }

    // The number of a run that starts a base

    [TestMethod]
    public async Task Base_StartsAboveEveryNumberThatItsTargetHolds_AndAboveTheRepositorysOwn()
    {
        // The repository was restored from a copy that is older than what its targets hold.
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        h.Work.KeepEverything();
        var run = Over(h);
        var changeSets = new SealedChangeSets(h.Repo.Layout);

        BackupKeyFile.Write(
            h.Repo.Layout.Backup.SequenceFile, new BackupSequenceFile(BackupTargetWorkTestHarness.ChangeSet(3)).GetContent());

        h.Work.HighestRun = (targetId, _) => Task.FromResult(targetId is "local" ? 41L : 17L);
        (await CallAsync(run)).SealedRun.ShouldBe(42);
        await h.WaitAsync(42);

        // The one before it is still the one that this repository sealed.
        changeSets.LastHeader.Previous.ShouldBe(BackupTargetWorkTestHarness.ChangeSet(3));
        changeSets.Last.ShouldBeEmpty();
        h.Work.PassesOf("local")[0].Through.ShouldBe(changeSets.LastHeader.Reference);

        // And the repository goes on from there without asking anything.
        h.Work.HighestRun = (_, _) => throw new InvalidOperationException("No target without a chain is left to ask.");
        await run.CommittedAsync(adds: 1);
        (await CallAsync(run)).SealedRun.ShouldBe(43);
    }

    [TestMethod]
    public async Task Base_IsStarted_WhereTheDirectoryOfTheTargetsFilesHasGone()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Repo.Layout.Backup.TargetsDirectory.Delete(recursive: true);

        (await CallAsync(Over(h))).SealedRun.ShouldBe(1);
        await h.WaitAsync(1);
        h.CursorOnDisk("local").ShouldNotBeNull();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TargetThatDoesNotAnswer_GetsNoBase_AndTheRunGoesOnWithoutIt_UntilARunIsAnswered(bool hangs)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(hangs ? TimeSpan.FromSeconds(2) : Timeout, "local", "offsite");
        var run = Over(h);

        h.Work.HighestRun = async (targetId, token) =>
        {
            if (targetId is "local")
                return 5;

            if (hangs)
                await Task.Delay(System.Threading.Timeout.Infinite, token);

            throw new IOException("The target is away.");
        };

        await run.CommittedAsync(adds: 1);
        var result = await CallAsync(run);

        (result.Outcome, result.SealedRun).ShouldBe((FileRepoRunOutcome.Completed, 6));
        result.Targets.Single(target => target.TargetId is "offsite").Failure.ShouldNotBeNull();
        await h.Owner.WaitForTargetsAsync(6, "local", TestContext.CancellationToken).WaitAsync(Timeout, TestContext.CancellationToken);
        h.Work.PassesOf("offsite").ShouldBeEmpty();

        // A run that is answered seals for the base alone, above what this target holds. The target is not asked again before the question that was given up has
        // returned, which can take a moment.
        h.Work.HighestRun = (_, _) => Task.FromResult(20L);
        long? sealedRun = null;

        for (int runs = 0; runs < 20 && sealedRun is null; runs++)
        {
            if (runs > 0)
                await Task.Delay(50, TestContext.CancellationToken);

            sealedRun = (await CallAsync(run)).SealedRun;
        }

        sealedRun.ShouldBe(21);
        await h.SettleAsync(21, "local", "offsite");
        h.Work.PassesOf("offsite")[0].Through.Run.ShouldBe(21);
    }

    [TestMethod]
    public async Task TargetThatHoldsTheHighestNumberThereIs_GetsNoBase_AndStopsNoSeal()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = Over(h);

        h.Work.HighestRun = (targetId, _) => Task.FromResult(targetId is "local" ? 5L : BackupText.MaxRun);

        (await CallAsync(run)).SealedRun.ShouldBe(6);
        await h.SettleAsync(6, "local");
        h.Work.PassesOf("offsite").ShouldBeEmpty();
    }

    // Calls from inside

    [TestMethod]
    public async Task HousekeepingCall_FromInsideTheQuestionToATarget_IsRefused_AndTheRunGoesOn()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = Over(h);
        var refusals = new List<Exception>();

        // From the target, and from the provider that is asked for it.
        h.Work.HighestRun = async (targetId, _) =>
        {
            if (targetId is "local")
                await CallInsideAsync();

            return 7;
        };

        h.Provider.Inside = async (targetId, _) =>
        {
            if (targetId is "offsite" && h.Targets.IsInsideTargetQuestion)
                await CallInsideAsync();
        };

        (await CallAsync(run)).SealedRun.ShouldBe(8);
        await h.WaitAsync(8);

        refusals.Count.ShouldBe(2);
        refusals.ShouldAllBe(ex => ex is InvalidOperationException && ex.Message.Contains("before its steps", StringComparison.Ordinal));

        async Task CallInsideAsync()
        {
            var refusal = await Should.ThrowAsync<InvalidOperationException>(run.Run.RunAsync().WaitAsync(Timeout));

            lock (refusals)
                refusals.Add(refusal);
        }
    }

    [TestMethod]
    public async Task HousekeepingCall_FromInsideThePassOfATarget_IsMade()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h);
        FileRepoRunResult? inside = null;

        h.Work.Script("local", async pass =>
        {
            inside ??= await run.Run.RunAsync();
            await ScriptedBackupTargetWork.SucceedAsync(pass);
        });

        await CallAsync(run);
        await h.WaitAsync(1);

        inside.ShouldNotBeNull().Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    // The base of a target works out its first restorable run from the newest number that was sealed, whatever became of the run that sealed it: also of a change
    // set that is in its place and whose directory could not be flushed, since the next seal goes above that one too.
    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetMoved))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetCommitted))]
    public async Task Targets_KnowOfAChangeSet_AsSoonAsItIsInItsPlace(string failsAt)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var run = Over(h);
        await run.CommittedAsync(adds: 1);

        run.At(Enum.Parse<RepoHousekeepingStep>(failsAt), () => throw new IOException("The directory cannot be flushed."));
        (await run.RunAsync(RepoRunCutOff.None)).NotSealed.ShouldBe(NotSealedReason.ChangeSetNotCommitted);
        run.Run.StepHook = null;

        (h.Targets.NewestSealedRun, h.Targets.IsWorkDue).ShouldBe((2, true));
        h.Work.RunsOf("local").ShouldBe([1]);

        (await run.RunToCompletionAsync(RepoRunCutOff.None)).Sealed!.Value.Run.ShouldBe(3);
        h.Targets.NewestSealedRun.ShouldBe(3);
        new SealedChangeSets(h.Repo.Layout).ShouldMakeOneRow();
    }

    // Nothing but memory had the number of a change set that a power loss took with it, so it is free again, and the row of the change sets has no hole.
    [TestMethod]
    public async Task ChangeSet_ThatWasNotFlushedIntoItsDirectory_AndIsGoneAfterAPowerLoss_IsKnownToNothing()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Work.KeepEverything();
        var run = Over(h);
        await run.Run.RunAsync();
        await h.WaitAsync(1);
        await run.CommittedAsync(adds: 1);

        run.At(RepoHousekeepingStep.ChangeSetMoved, () => throw new IOException("The directory cannot be flushed."));
        (await run.RunAsync(RepoRunCutOff.None)).NotSealed.ShouldBe(NotSealedReason.ChangeSetNotCommitted);
        h.Targets.NewestSealedRun.ShouldBe(2);

        await h.Owner.DisposeAsync();
        h.Repo.Layout.Backup.GetChangeSetFile(2).Delete();
        await h.OpenOwnerAsync();
        h.Targets.NewestSealedRun.ShouldBe(1);

        (await Over(h).Run.RunAsync()).SealedRun.ShouldBe(2);
        new SealedChangeSets(h.Repo.Layout).ShouldMakeOneRow();
        (await h.WaitAsync(2)).Single().State.ShouldBe(BackupTargetState.UpToDate);
    }

    private static RepoHousekeepingTestHarness Over(BackupTargetWorkTestHarness h) => RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);

    private static async Task<FileRepoRunResult> CallAsync(RepoHousekeepingTestHarness h) => await h.Run.RunAsync().WaitAsync(Timeout);
}
