namespace FulcrumFS;

// The procedure of the plan's 11.1 from end to end, with real repositories and targets (see RestoreProcedureWorld): an application with a random history is restored
// as a copy to points all over it while it goes on, then put back to one of them, goes on working, and is put back again when its repository is gone.
//
// For a longer pass, raise the number of seeds.
[PrefixTestClass]
public sealed class RestoreProcedureTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false, 1, 2)]
    [DataRow(true, 101, 1)]
    public async Task Procedure_AtPointsOfRandomHistories_GivesWhatTheDatabaseReferences(bool isFileSystem, int firstSeed, int seeds)
    {
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);

        for (int seed = firstSeed; seed < firstSeed + seeds; seed++)
        {
            try
            {
                await MakeAsync(seed, isFileSystem, counts);
            }
            catch (Exception ex)
            {
                throw new ShouldAssertException($"seed {seed}: {ex.Message}", ex);
            }
        }

        TestContext.WriteLine(string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}")));

        foreach (string what in new[] { "indeterminate", "left out", "refused", "run", "stage", "variant", "empty span" })
            counts.GetValueOrDefault(what).ShouldBeGreaterThan(0, what);
    }

    // The chain has lost the record of a run, or has it with damage. Nothing that the database references is missing for it at any point, before the run, inside the
    // gap or after it. What the run deleted can be back.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Procedure_ChainWithAGap_GivesEverythingThatTheDatabaseReferences(bool isDamaged)
    {
        await using var world = new RestoreProcedureWorld(seed: 201, isFileSystem: true, Token);
        await world.StartAsync();

        for (int i = 0; i < 3; i++)
        {
            await world.WorkAsync(steps: 5);
            await world.RunAsync();
        }

        int lost = world.FindRunWithDeletion();
        long run = world.Runs[lost].Run;
        await world.LoseRecordAsync(run, isDamaged);

        foreach (int i in new[] { lost - 1, lost + 1 })
            await world.RestoreCopyAsync(world.Runs[i].Time, run);

        // Inside the gap: after the run before it, and before the run itself.
        var (before, after) = (world.Runs[lost - 1].Time, world.Runs[lost].Time);
        var (_, span) = await world.SuggestAsync(before + ((after - before) / 2));
        span.FirstRun.ShouldBe(isDamaged ? run : world.Runs[lost + 1].Run);
        await world.RestoreCopyAsync(before + ((after - before) / 2), run);

        TestContext.WriteLine($"{world.Orphans} files that nothing references, {string.Join(" ", world.Log)}");
        world.Orphans.ShouldBeGreaterThan(0);
    }

    private async Task MakeAsync(int seed, bool isFileSystem, SortedDictionary<string, long> counts)
    {
        await using var world = new RestoreProcedureWorld(seed, isFileSystem, Token);
        var beforeBackups = world.Now;
        await world.StartAsync();
        await world.WorkAsync(steps: 25);

        // A point from before the first backup is refused, and no first run can be taken from the answer.
        var (_, refused) = await world.SuggestAsync(beforeBackups);
        refused.Refusal.ShouldBe(RestoreSpanRefusal.BeforeFirstRestorableRun);
        Should.Throw<InvalidOperationException>(() => refused.FirstRun);
        counts["refused"] = counts.GetValueOrDefault("refused") + 1;

        // Right after the base, in between, and now. The application goes on, so a copy ends at the run that has just been made.
        await world.RunAsync();
        DateTime[] points = [world.Runs[0].Time, world.PointAfterBase(0.25), world.PointAfterBase(0.5), world.PointAfterBase(0.75), world.Now];

        foreach (var point in points)
            Count(await world.RestoreCopyAsync(point));

        await world.WorkAsync(steps: 3);
        Count(await world.RestoreAsync(points[seed % points.Length], isLost: false));

        // The restored repository takes new work, which its new chain gets, and everything can be put back once more. This time the repository is gone.
        await world.WorkAsync(steps: 10);
        await world.RunAsync();
        await world.RunAsync();
        Count(await world.RestoreAsync(world.Runs[^1].Time, isLost: true));

        await world.WorkAsync(steps: 5);
        await world.RunAsync();

        foreach (string what in world.Log.Select(l => l.Split('+')[0]))
            counts[what] = counts.GetValueOrDefault(what) + 1;

        void Count(RestoreResult result)
        {
            counts["restores"] = counts.GetValueOrDefault("restores") + 1;
            counts["files"] = counts.GetValueOrDefault("files") + result.RestoredFiles;
            counts["indeterminate"] = counts.GetValueOrDefault("indeterminate") + result.IndeterminateFiles;
            counts["left out"] = counts.GetValueOrDefault("left out") + result.LeftOutFiles;

            if (result.FirstRun > result.LastRun)
                counts["empty span"] = counts.GetValueOrDefault("empty span") + 1;
        }
    }
}
