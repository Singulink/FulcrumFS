namespace FulcrumFS;

// The suggested span and the check of a live repository on chains that the trim of the library has trimmed.
[PrefixTestClass]
public sealed class RestoreTrimReviewTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false, 301, 2)]
    [DataRow(true, 401, 1)]
    public async Task TrimmedChain_IsRefusedForWhatIsGone_AndServesTheRest(bool isFileSystem, int firstSeed, int seeds)
    {
        for (int seed = firstSeed; seed < firstSeed + seeds; seed++)
        {
            await using var world = new RestoreProcedureWorld(seed, isFileSystem, Token);
            await world.StartAsync();
            await world.WorkAsync(steps: 15);
            await world.RunAsync();
            var old = world.Now;

            // Further on than the month that the policy keeps.
            world.Jump(TimeSpan.FromDays(40));
            await world.WorkAsync(steps: 12);
            await world.RunAsync();
            var middle = world.Now;
            await world.WorkAsync(steps: 5);
            await world.RunAsync();

            var trimmed = await world.TrimAsync();
            TestContext.WriteLine($"seed {seed}: {trimmed.TrimmedManifests} manifests");
            trimmed.TrimmedManifests.ShouldBeGreaterThan(0);

            (await world.SuggestAsync(old)).Span.Refusal.ShouldBe(RestoreSpanRefusal.Trimmed, $"seed {seed}");
            await world.RestoreCopyAsync(middle);
            await world.RestoreCopyAsync(world.Now);

            // Idle for longer than the retention: every run has expired.
            world.Jump(TimeSpan.FromDays(40));
            await world.RunAsync();
            trimmed = await world.TrimAsync();
            TestContext.WriteLine($"seed {seed}, idle: {trimmed.TrimmedManifests} manifests");
            (await world.SuggestAsync(middle)).Span.Refusal.ShouldBe(RestoreSpanRefusal.Trimmed, $"seed {seed}");
            await world.RestoreCopyAsync(world.Now);

            await world.WorkAsync(steps: 4);
            await world.RestoreAsync(world.Now, isLost: false);
        }
    }
}
