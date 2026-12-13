using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// A variant operation that stops at each of its steps, as a crash stops it, and what the next process and its next run make of what is left: the touch
// is written before any change in the group, so that whatever a stop leaves, the run tidies.
[PrefixTestClass]
public sealed class RepoVariantCrashTests
{
    [TestMethod]
    [DataRow(nameof(RepoVariantStep.AddPipelinesCompleted), false, false)]
    [DataRow(nameof(RepoVariantStep.AddFileLocked), false, false)]
    [DataRow(nameof(RepoVariantStep.AddTouched), true, false)]
    [DataRow(nameof(RepoVariantStep.AddMovedIn), true, true)]
    public async Task Add_StoppedAtAStep_LeavesItsTouchBeforeAnyChange_AndTheNextRunTidies(string stepName, bool isTouched, bool isAdded)
    {
        var step = Enum.Parse<RepoVariantStep>(stepName);

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.CrashAt(step);
        await Should.ThrowAsync<SimulatedCrashException>(() => h.AddAsync(file, "big", DataWith("big", ("small", Alias()))));

        await h.RestartAsync();

        h.Touches().ShouldBe(isTouched ? [TouchName(file, "big"), TouchName(file, "small")] : []);
        h.Entries(file).ShouldBe(isAdded ? ["$main.txt", "big.txt", "small.big.txt.alias"] : ["$main.txt"]);
        h.ReadVariant(file, "small").ShouldBe(isAdded ? "big" : null);

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.GroupsTidied, touched.TouchesRemoved, touched.LeftoversLeft).ShouldBe(isTouched ? (1, 2, 0) : (0, 0, 0));
        h.Touches().ShouldBeEmpty();

        // The add can be made again: a get-or-add finds what the stopped add made, or makes it.
        (await h.GetOrAddAsync(file, "big", DataWith("big", ("small", Alias())))).Select(i => i.Path.Name).ShouldBe(["big.txt", "big.txt"]);
        h.Entries(file).ShouldBe(["$main.txt", "big.txt", "small.big.txt.alias"]);
    }

    [TestMethod]
    [DataRow(nameof(RepoVariantStep.RetirementFileLocked), false, false)]
    [DataRow(nameof(RepoVariantStep.RetirementTouched), true, false)]
    [DataRow(nameof(RepoVariantStep.RetirementMarked), true, true)]
    public async Task Retirement_StoppedAtAStep_LeavesItsTouchBeforeAnyChange_AndTheNextRunTidies(string stepName, bool isTouched, bool isRetired)
    {
        var step = Enum.Parse<RepoVariantStep>(stepName);

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.RunAsync();

        h.CrashAt(step);
        await Should.ThrowAsync<SimulatedCrashException>(() => h.RetireAsync(file, "thumb"));

        await h.RestartAsync();

        // From its delete marker on, the variant does not exist, whatever is left of it.
        h.Touches().ShouldBe(isTouched ? [TouchName(file, "thumb")] : []);
        h.Entries(file).ShouldBe(isRetired ? ["$main.txt", "thumb.del", "thumb.txt"] : ["$main.txt", "thumb.txt"]);
        h.ReadVariant(file, "thumb").ShouldBe(isRetired ? null : "thumb");

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesRemoved, touched.LeftoversRemoved).ShouldBe(isTouched ? (1, isRetired ? 2 : 0) : (0, 0));
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(isRetired ? ["$main.txt"] : ["$main.txt", "thumb.txt"]);

        // The retirement can be made again.
        (await h.RetireAsync(file, "thumb")).ShouldBe(isRetired ? [] : ["thumb"]);
        h.Entries(file).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    public async Task Add_StoppedAfterItsMoveIntoASlotWithALeftover_IsTidiedByTheNextRun()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        // A format version 2 retirement left a rebase marker, which nothing reads any more.
        h.WriteEntry(file, "big.small.rebase");

        h.CrashAt(RepoVariantStep.AddMovedIn);
        await Should.ThrowAsync<SimulatedCrashException>(() => h.AddAsync(file, "thumb"));

        await h.RestartAsync();

        h.Entries(file).ShouldBe(["$main.txt", "big.small.rebase", "thumb.txt"]);

        (await h.RunAsync()).TouchedGroups.LeftoversRemoved.ShouldBe(1);
        h.Entries(file).ShouldBe(["$main.txt", "thumb.txt"]);
    }
}
