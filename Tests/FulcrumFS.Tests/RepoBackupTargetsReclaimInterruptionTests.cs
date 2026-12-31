using FulcrumFS.Journal;

namespace FulcrumFS;

// What a reclaim leaves that is stopped at any of its points, or whose instance loses the repository there (the plan's 9.3 and 7.3): nothing is destroyed in part
// where anything can see it, nothing is forgotten, and the next run, the next session or another process finishes it.
[PrefixTestClass]
public sealed class RepoBackupTargetsReclaimInterruptionTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow("run")]
    [DataRow("session")]
    [DataRow("process")]
    public async Task ReclaimThatIsStoppedAtAnyPoint_IsGoneOnWith_AndLeavesNothing(string by)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        int point = 0;
        bool isStopped = true;

        while (isStopped)
        {
            var pending = await MakePendingAsync(h);
            isStopped = false;
            int reached = 0;
            point++;

            // From this point on everything that the reclaim comes to throws, as nothing of it goes on after a crash.
            At(h, _ =>
            {
                if (++reached >= point)
                {
                    isStopped = true;
                    throw new SimulatedCrashException();
                }
            });

            await h.RunAndSettleAsync();

            // Each group is whole or gone, and no change set has gone before the groups that it names.
            foreach (var file in pending.All)
                (h.IsWhole(file) || h.WhereIs(file) is "gone").ShouldBeTrue($"at the point {point}");

            for (int i = 0; i < pending.ByChangeSet.Count; i++)
            {
                if (pending.ByChangeSet[i].Files.Any(h.IsWhole))
                    h.ChangeSets.ShouldContain(pending.ByChangeSet[i].Run, $"at the point {point}");
            }

            At(h, null);

            if (by is "session")
                await h.Run.LoseAndRetakeLockAsync();
            else if (by is "process")
                await h.RestartAsync();

            await h.RunAndSettleAsync();
            ShouldBeDestroyed(h, pending, $"after a stop at the point {point}");
        }

        await ShouldBeDoneAsync(h, "at the end");

        // Before and after the look at the chains, three for each of three groups, and two for each of two change sets: the last round has met no stop.
        point.ShouldBe(2 + (3 * 3) + (2 * 2) + 1);
    }

    [TestMethod]
    public async Task RunThatIsStoppedAtAnyStep_BetweenReclaims_LeavesNothingForEver()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");

        // The steps that a run under a policy comes to with this work.
        var steps = await StopAsync(h, null);
        steps.Count.ShouldBeGreaterThan(20);

        foreach (var step in steps)
            await StopAsync(h, step);

        await ShouldBeDoneAsync(h, "at the end");
        TestContext.WriteLine($"{steps.Count} steps");
    }

    // Returns the steps that the run came to, each once.
    private static async Task<List<RepoHousekeepingStep>> StopAsync(ReclaimTestHarness h, RepoHousekeepingStep? step)
    {
        var pending = await MakePendingAsync(h, changeSets: 1);

        // The run that is stopped has a deletion to report whose group is stuck, one that it can move, and one of which only the line in the carry is left.
        var stuck = (await h.DeleteFilesAsync()).Single();
        var moved = (await h.DeleteFilesAsync()).Single();
        var hold = h.Run.HoldGroup(stuck);

        if (step is { } where)
            h.Run.CrashAt(where);

        var steps = h.Run.RecordSteps();
        await h.RunAndSettleAsync();
        var reached = steps.Distinct().ToList();

        foreach (var file in pending.All.Concat([stuck, moved]))
            (h.IsWhole(file) || h.WhereIs(file) is "gone").ShouldBeTrue($"{step}");

        hold.Dispose();

        if (step is not null)
        {
            h.Run.Run.LastRun!.Outcome.ShouldBe(FileRepoRunOutcome.Failed);
            await h.RestartAsync();
        }

        await h.RunAndSettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone([.. pending.All, stuck, moved]);
        h.RetainedGroups.ShouldBeEmpty($"after a stop at {step}");
        h.ChangeSets.ShouldBeEmpty($"after a stop at {step}");

        return reached;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InstanceThatLosesTheRepositoryAtAnyPoint_DestroysNothingAfterIt(bool isAfterASecond)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        int point = 0;
        bool isLost = true;

        while (isLost)
        {
            var pending = await MakePendingAsync(h);

            // By default a confirmation stands for a second for the groups. The clock is moved on by that much instead of a check for each.
            if (!isAfterASecond)
                h.Targets.ReclaimRecheckInterval = TimeSpan.Zero;

            isLost = false;
            int reached = 0;
            point++;
            (int Groups, int ChangeSets) left = default;
            string at = string.Empty;

            At(h, what =>
            {
                if (++reached != point)
                    return;

                isLost = true;
                at = what;
                left = (h.RetainedGroups.Count, h.ChangeSets.Count);
                RepoOwnerTestHarness.FailNextProbe(h.Owner);

                if (isAfterASecond)
                    h.Backup.Repo.Time.Advance(TimeSpan.FromSeconds(1));
            });

            await h.RunAsync();
            await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming && h.Targets.GetStatuses().All(s => s.State is not BackupTargetState.ApplyRunning));

            if (isLost)
            {
                // What was allowed before the loss, by a check that had passed, is still done. Nothing else is.
                (h.RetainedGroups.Count, h.ChangeSets.Count).ShouldBe(
                    (left.Groups - (at is "moving" ? 1 : 0), left.ChangeSets - (at is "ChangeSetDeleting" ? 1 : 0)), $"at the point {point}, {at}");

                // After the last thing that it destroys nothing makes a check any more.
                if (h.Owner.IsLockHeld)
                    h.Owner.ConfirmOwnership().ShouldBeFalse();

                pending.All.ShouldAllBe(file => h.IsWhole(file) || h.WhereIs(file) == "gone");
            }

            At(h, null);
            await h.RunAndSettleAsync();
            ShouldBeDestroyed(h, pending, $"after a loss at the point {point}");
        }

        await ShouldBeDoneAsync(h, "at the end");

        point.ShouldBe(2 + (3 * 3) + (2 * 2) + 1);
    }

    [TestMethod]
    public async Task ConfirmationOfOwnership_StandsForASecondForTheGroups_AndNeverForAChangeSet()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        await MakePendingAsync(h);
        int probes = 0;
        var counts = new List<(string What, int Probes)>();

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                probes++;
        };

        At(h, what =>
        {
            counts.Add((what, probes));
            probes = 0;
        });

        await h.RunAndSettleAsync();
        h.Owner.StepHook = null;
        At(h, null);

        // The clock does not move by itself. The first check here is as old as the run that made it.
        counts.Where(c => c.What is "moving").Select(c => c.Probes).Skip(1).ShouldAllBe(count => count == 0);
        counts.Where(c => c.What is "ChangeSetDeleting").Select(c => c.Probes).ShouldBe([1, 1]);
    }

    private static void At(ReclaimTestHarness h, Action<string>? action)
    {
        h.Targets.ReclaimHook = action is null ? null : (step, _) => action(step.ToString());
        h.Owner.Groups.MovingRetainedHook = action is null ? null : _ => action("moving");
    }

    // Leaves change sets that every target has, with a deletion each, and a deletion that was reported in one that is gone and whose group could be moved only
    // now. Every one of them is to be destroyed by the next reclaim. No reclaim gets as far until the hooks of the test are set.
    private static async Task<Pending> MakePendingAsync(ReclaimTestHarness h, int changeSets = 2)
    {
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        var stuck = (await h.DeleteFilesAsync()).Single();

        using (h.Run.HoldGroup(stuck))
            await h.RunAndSettleAsync();

        h.ChangeSets.ShouldBeEmpty();
        h.Work.KeepEverything();
        var byChangeSet = new List<(long Run, Guid[] Files)>();

        for (int i = 0; i < changeSets; i++)
        {
            var files = await h.DeleteFilesAsync();
            byChangeSet.Add(((await h.RunAndSettleAsync()).SealedRun.ShouldNotBeNull(), files));
        }

        h.ChangeSets.ShouldBe(byChangeSet.Select(c => c.Run));
        h.ShouldBeRetained([stuck, .. byChangeSet.SelectMany(c => c.Files)]);
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;

        return new Pending(stuck, byChangeSet);
    }

    private static void ShouldBeDestroyed(ReclaimTestHarness h, Pending pending, string because)
    {
        foreach (var file in pending.All)
            h.WhereIs(file).ShouldBe("gone", because);

        h.RetainedGroups.ShouldBeEmpty(because);
        h.ChangeSets.ShouldBeEmpty(because);
    }

    // Runs that follow drop the line of the carry, clear the working directory and find nothing that is due.
    private static async Task ShouldBeDoneAsync(ReclaimTestHarness h, string because)
    {
        await h.Run.CommittedAsync(adds: 1);
        await h.RunAndSettleAsync();
        var result = await h.RunAndSettleAsync();
        (result.Outcome, result.ReclaimFailure).ShouldBe((FileRepoRunOutcome.Completed, null), because);
        h.ReportedDeletions.ShouldBeEmpty(because);
        h.TempEntries.ShouldBeEmpty(because);
        h.RetainedGroups.ShouldBeEmpty(because);
        h.ChangeSets.ShouldBeEmpty(because);
        h.Targets.IsWorkDue.ShouldBeFalse(because);
    }

    private sealed record Pending(Guid Stuck, List<(long Run, Guid[] Files)> ByChangeSet)
    {
        public Guid[] All => [Stuck, .. ByChangeSet.SelectMany(c => c.Files)];
    }
}
