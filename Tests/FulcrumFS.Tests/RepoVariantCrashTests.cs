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

    // A variant added again after its retirement, while an alias of its old generation keeps that generation's data file (the plan's 8.3): until its
    // move, the group reads as retired, and from it, as the next generation, and the alias reads the old content throughout.
    [TestMethod]
    [DataRow(nameof(RepoVariantStep.AddPipelinesCompleted), false, false)]
    [DataRow(nameof(RepoVariantStep.AddFileLocked), false, false)]
    [DataRow(nameof(RepoVariantStep.AddTouched), true, false)]
    [DataRow(nameof(RepoVariantStep.AddMovedIn), true, true)]
    public async Task AddOfARetiredVariant_StoppedAtAStep_ReadsAsRetiredOrAsItsNextGeneration_AndTheNextRunKeepsWhatAnAliasNames(
        string stepName, bool isTouched, bool isAdded)
    {
        var step = Enum.Parse<RepoVariantStep>(stepName);

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("first", ("small", Alias())));
        await h.RetireAsync(file, "big");
        await h.RunAsync();

        string[] before = ["$main.txt", "big.del", "big.txt", "small.big.txt.alias"];
        string[] after = ["$main.txt", "big.del", "big.txt", "big@1.txt", "small.big.txt.alias", "tiny.big@1.txt.alias"];

        h.CrashAt(step);
        await Should.ThrowAsync<SimulatedCrashException>(() => h.AddAsync(file, "big", DataWith("second", ("tiny", Alias()))));

        await h.RestartAsync();

        h.Touches().ShouldBe(isTouched ? [TouchName(file, "big"), TouchName(file, "tiny")] : []);
        h.Entries(file).ShouldBe(isAdded ? after : before);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "tiny"))
            .ShouldBe(isAdded ? ("second", "first", "second") : (null, "first", null));

        // The old generation stays while the alias names it, and the marker above it stays with it.
        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesRemoved, touched.LeftoversRemoved, touched.LeftoversLeft).ShouldBe((isTouched ? 2 : 0, 0, 0));
        h.Entries(file).ShouldBe(isAdded ? after : before);

        // The add can be made again: a get-or-add finds what the stopped add made, or makes it.
        (await h.GetOrAddAsync(file, "big", DataWith("second", ("tiny", Alias())))).Select(i => i.Path.Name).ShouldBe(["big@1.txt", "big@1.txt"]);
        h.Entries(file).ShouldBe(after);

        // Once the alias goes, the old generation goes with it.
        await h.RetireAsync(file, "small");

        h.Entries(file).ShouldBe(["$main.txt", "big@1.txt", "tiny.big@1.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "tiny")).ShouldBe(("second", "second"));
    }

    // The retirement of a later generation while an alias keeps an earlier one: its delete marker is written at the later generation, and the next run
    // removes that generation's data file and then the marker, since the marker of the earlier one hides what the alias keeps.
    [TestMethod]
    [DataRow(nameof(RepoVariantStep.RetirementFileLocked), false, false)]
    [DataRow(nameof(RepoVariantStep.RetirementTouched), true, false)]
    [DataRow(nameof(RepoVariantStep.RetirementMarked), true, true)]
    public async Task RetirementOfALaterGeneration_StoppedAtAStep_ReadsAsBeforeOrAsRetired_AndTheAliasOfTheEarlierOneReadsOn(
        string stepName, bool isTouched, bool isRetired)
    {
        var step = Enum.Parse<RepoVariantStep>(stepName);

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("first", ("small", Alias())));
        await h.RetireAsync(file, "big");
        await h.AddAsync(file, "big", Data("second"));
        await h.RunAsync();

        string[] before = ["$main.txt", "big.del", "big.txt", "big@1.txt", "small.big.txt.alias"];

        h.CrashAt(step);
        await Should.ThrowAsync<SimulatedCrashException>(() => h.RetireAsync(file, "big"));

        await h.RestartAsync();

        h.Touches().ShouldBe(isTouched ? [TouchName(file, "big")] : []);
        h.Entries(file).ShouldBe(isRetired ? ["$main.txt", "big.del", "big.txt", "big@1.del", "big@1.txt", "small.big.txt.alias"] : before);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small")).ShouldBe((isRetired ? null : "second", "first"));

        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesRemoved, touched.LeftoversRemoved, touched.LeftoversLeft).ShouldBe((isTouched ? 1 : 0, isRetired ? 2 : 0, 0));
        h.Entries(file).ShouldBe(isRetired ? ["$main.txt", "big.del", "big.txt", "small.big.txt.alias"] : before);

        // The retirement can be made again, and once the alias goes, nothing of either generation is left.
        (await h.RetireAsync(file, "big")).ShouldBe(isRetired ? [] : ["big"]);
        h.Entries(file).ShouldBe(["$main.txt", "big.del", "big.txt", "small.big.txt.alias"]);

        await h.RetireAsync(file, "small");
        h.Entries(file).ShouldBe(["$main.txt"]);

        // With nothing of it left, the ID starts again at generation 0.
        await h.AddAsync(file, "big", Data("third"));
        h.Entries(file).ShouldBe(["$main.txt", "big.txt"]);
    }

    // A replacement of a tree whose alias outside the tree names the old data file. Each move commits its own variant, so a stop between two moves
    // leaves one variant new and the other old, each whole, and the next run tidies only what nothing reads.
    [TestMethod]
    [DataRow(nameof(RepoVariantStep.AddPipelinesCompleted), 1, false, 0)]
    [DataRow(nameof(RepoVariantStep.AddFileLocked), 1, false, 0)]
    [DataRow(nameof(RepoVariantStep.AddTouched), 1, true, 0)]
    [DataRow(nameof(RepoVariantStep.AddEntryMovedIn), 1, true, 1)]
    [DataRow(nameof(RepoVariantStep.AddEntryMovedIn), 2, true, 2)]
    [DataRow(nameof(RepoVariantStep.AddMovedIn), 1, true, 2)]
    public async Task Replacement_StoppedAtAStep_LeavesEachVariantOldOrNewAndWhole_AndTheNextRunTidiesWhatNothingReads(
        string stepName, int occurrence, bool isTouched, int moved)
    {
        var step = Enum.Parse<RepoVariantStep>(stepName);

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("first", ("small", Alias())));
        await h.AddAsync(file, "copy", Alias(), source: "big");
        await h.RunAsync();

        string[] before = ["$main.txt", "big.txt", "copy.big.txt.alias", "small.big.txt.alias"];
        string[][] after = [
            before,
            ["$main.txt", "big.txt", "big@1.txt", "copy.big.txt.alias", "small.big.txt.alias"],
            ["$main.txt", "big.txt", "big@1.txt", "copy.big.txt.alias", "small.big.txt.alias", "small@1.big@1.txt.alias"],
        ];

        h.CrashAt(step, occurrence);
        await Should.ThrowAsync<SimulatedCrashException>(() => h.ReplaceAsync(file, "big", DataWith("second", ("small", Alias()))));

        await h.RestartAsync();

        // Big is new from its move on, and small from its own; the alias outside the tree reads the old content throughout.
        h.Touches().ShouldBe(isTouched ? [TouchName(file, "big"), TouchName(file, "small")] : []);
        h.Entries(file).ShouldBe(after[moved]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "copy"))
            .ShouldBe((moved >= 1 ? "second" : "first", moved >= 2 ? "second" : "first", "first"));

        // The old alias of small goes once small is new. The old data file of big stays while an alias that is not leftover names it.
        var touched = (await h.RunAsync()).TouchedGroups;

        (touched.TouchesRemoved, touched.LeftoversRemoved, touched.LeftoversLeft).ShouldBe((isTouched ? 2 : 0, moved >= 2 ? 1 : 0, 0));
        h.Touches().ShouldBeEmpty();
        h.Entries(file).ShouldBe(moved >= 2 ? ["$main.txt", "big.txt", "big@1.txt", "copy.big.txt.alias", "small@1.big@1.txt.alias"] : after[moved]);

        // The replacement can be made again, which replaces the whole tree.
        await h.ReplaceAsync(file, "big", DataWith("third", ("small", Alias())));

        string big = moved >= 1 ? "big@2" : "big@1";
        string small = moved >= 2 ? "small@2" : "small@1";

        h.Entries(file).ShouldBe(["$main.txt", "big.txt", $"{big}.txt", "copy.big.txt.alias", $"{small}.{big}.txt.alias"]);
        (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "copy")).ShouldBe(("third", "third", "first"));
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
