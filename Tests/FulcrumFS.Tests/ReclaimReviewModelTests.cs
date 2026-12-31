namespace FulcrumFS;

// Random histories of the real runs, workers and reclaims against the model of the independent review (see ReclaimReviewModel). The number of histories is that
// of the environment variable FULCRUMFS_REVIEW_HISTORIES, or few.
[PrefixTestClass]
[TestCategory("ReclaimReview")]
public sealed class ReclaimReviewModelTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task RandomHistories_NeverDestroyWhatATargetIsStillToGet_AndLeaveNothing()
    {
        int histories = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_REVIEW_HISTORIES"), out int count) ? count : 20;
        int first = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_REVIEW_SEED"), out int seed) ? seed : Environment.TickCount & 0xFFFFFF;
        long steps = 0, deletions = 0, destroyed = 0, mismatches = 0;
        var failures = new List<string>();

        await Parallel.ForEachAsync(Enumerable.Range(first, histories), new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (s, _) =>
        {
            await using var model = new ReclaimReviewModel(s);

            try
            {
                await model.MakeAsync(40);
            }
            catch (Exception ex)
            {
                lock (failures)
                    failures.Add($"The history {s}: {ex}{Environment.NewLine}{model.Log}");
            }

            Interlocked.Add(ref steps, model.Steps);
            Interlocked.Add(ref deletions, model.Deletions);
            Interlocked.Add(ref destroyed, model.Destroyed);
            Interlocked.Add(ref mismatches, model.Mismatches);
        });

        TestContext.WriteLine($"{histories} histories from {first}, {steps} steps, {deletions} deletions, {destroyed} destroyed, {mismatches} chains refused");
        failures.ShouldBeEmpty($"{failures.Count} failed{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(3))}");
    }
}
