namespace FulcrumFS;

// The upgrade of a repository of format version 2 stopped at each point, before and after each write, flush and removal it makes, as a crash or the
// loss of the volume stops it, and carried on by the next open: the end state is the one that the entries call for, which an upgrade that is not
// stopped reaches (RepoUpgradeTests), with no line lost and no group removed. Lines that a stop makes the next open write again are harmless, and are
// not told apart from the first.
//
// The repository holds one entry of each kind of the table, a deletion committed by the FileRepo of format version 2 among them, and no entry that is
// not recognized, so that the cleanup directory is removed.
[PrefixTestClass]
public sealed class RepoUpgradeInterruptionTests
{
    // Each step the first time it is met, and the second or third time for the steps that the upgrade of this repository meets more than once: the
    // waiting file after the lost file, a touch after the first, a removal after the first two, and the listing that finds nothing more.
    public static IEnumerable<object[]> Points
    {
        get {
            foreach (var step in Enum.GetValues<RepoUpgradeStep>())
                yield return [step.ToString(), 1];

            foreach (var step in new[] { RepoUpgradeStep.FileWriting, RepoUpgradeStep.FileWritten, RepoUpgradeStep.FileFlushed, RepoUpgradeStep.FileMoved })
                yield return [step.ToString(), 2];

            yield return [nameof(RepoUpgradeStep.TouchCreating), 2];
            yield return [nameof(RepoUpgradeStep.TouchCreated), 2];
            yield return [nameof(RepoUpgradeStep.EntryRead), 3];
            yield return [nameof(RepoUpgradeStep.EntryRemoving), 3];
            yield return [nameof(RepoUpgradeStep.EntryRemoved), 3];
            yield return [nameof(RepoUpgradeStep.Listing), 2];
        }
    }

    [TestMethod]
    public async Task Upgrade_NotStopped_ReachesTheStateThatTheEntriesCallFor()
    {
        var h = new RepoUpgradeTestHarness();
        await RepoUpgradeTests.WriteEveryKindAsync(h);

        var steps = new List<RepoUpgradeStep>();

        await using (var owner = h.NewOwner())
        {
            owner.UpgradeStepHook = (step, _) => steps.Add(step);
            await owner.OpenAsync(create: false);
        }

        h.ShouldBeUpgraded();

        // Every point is met by this repository's upgrade.
        foreach (object[] point in Points)
            steps.Count(s => s.ToString() == (string)point[0]).ShouldBeGreaterThanOrEqualTo((int)point[1], $"{point[0]} #{point[1]}");
    }

    [TestMethod]
    [DynamicData(nameof(Points))]
    public async Task Upgrade_StoppedAtAnyPoint_AndCarriedOnByTheNextOpen_ReachesTheStateOfAnUpgradeThatWasNotStopped(string point, int occurrence)
    {
        var where = Enum.Parse<RepoUpgradeStep>(point);
        var h = new RepoUpgradeTestHarness();
        await RepoUpgradeTests.WriteEveryKindAsync(h);

        await using (var owner = h.NewOwner())
        {
            int met = 0;

            owner.UpgradeStepHook = (step, _) =>
            {
                if (step == where && ++met == occurrence)
                    throw new SimulatedCrashException();
            };

            await Should.ThrowAsync<SimulatedCrashException>(() => owner.OpenAsync(create: false));
        }

        // From the write of the info file on, no library of format version 2 opens the repository. Before it, nothing has changed.
        bool isInfoFileWritten = where > RepoUpgradeStep.InfoFileWriting;

        if (isInfoFileWritten)
            h.ShouldRefuseVersion2();
        else
            h.ReadInfo().Versions.Format.ShouldBe(2);

        // An upgrade that is under way is carried on by an owner that is not allowed to upgrade: the repository is of format version 3 already.
        var (next, start, _) = await h.OpenAsync(allowUpgrade: !isInfoFileWritten);
        await next.DisposeAsync();

        if (where is RepoUpgradeStep.InfoFileCleared)
            start.Upgrade.ShouldBeNull();
        else
            start.Upgrade.ShouldNotBeNull().IsComplete.ShouldBeTrue();

        h.ShouldBeUpgraded();

        // A temporary file that the stop left in the journal directory is gone with the session start.
        h.Layout.Journal.Directory.GetChildFiles("*.tmp").ShouldBeEmpty();
    }
}
