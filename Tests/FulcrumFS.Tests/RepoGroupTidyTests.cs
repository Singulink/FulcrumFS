namespace FulcrumFS;

// The tidy of a group with generations (the plan's 7.5 and 8.3): it removes the generations that a later one supersedes and the retired ones, keeps a
// data file that an alias names and the delete marker above it, and removes in an order that leaves the group reading as before when it stops between
// any two removals.
[PrefixTestClass]
public sealed class RepoGroupTidyTests
{
    private const int Removals = 16;

    // The variants of the group that WriteLeftovers writes, and what each reads as, before the tidy and after it.
    private static readonly string[] VariantIds = ["a", "b", "c", "d", "e", "f", "g", "h", "i", "s", "t", "u", "v", "w"];

    private static readonly string?[] Reads = ["new a", "main", "new c", null, null, "new f", "new g", null, null, "old e", "old f", "new u", "new v", "main"];

    // What WriteLeftovers leaves once the tidy is done.
    private static readonly string[] Tidied = [
        "$main.txt", "X.y.alias", "a@1.txt", "b@1.$main.txt.alias", "c@1.txt", "e.del", "e.txt", "f.del", "f.txt", "f@1.txt", "g@1.txt",
        "s.e.txt.alias", "t.f.txt.alias", "thumb@0.txt", "u@1.txt", "v@1.txt", "w@1.$main.txt.alias",
    ];

    [TestMethod]
    public async Task Tidy_RemovesWhatALaterGenerationSupersedes_AndWhatIsRetired_AndKeepsWhatAnAliasNames()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        WriteLeftovers(h, file);
        ReadAll(h, file).ShouldBe(Reads);

        RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).ShouldBe(new(RepoGroupTidyOutcome.Tidied, Removals, 0));

        h.Entries(file).ShouldBe(Tidied);
        ReadAll(h, file).ShouldBe(Reads);

        // Nothing is left to remove until the aliases that keep the old generations go, and then the markers above them go with them.
        RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).ShouldBe(new(RepoGroupTidyOutcome.Tidied, 0, 0));
        (await h.RetireAsync(file, "s", "t")).ShouldBe(["s", "t"]);

        h.Entries(file).ShouldBe([
            "$main.txt", "X.y.alias", "a@1.txt", "b@1.$main.txt.alias", "c@1.txt", "f@1.txt", "g@1.txt", "thumb@0.txt", "u@1.txt", "v@1.txt",
            "w@1.$main.txt.alias",
        ]);
        (h.ReadVariant(file, "f"), h.ReadVariant(file, "s"), h.ReadVariant(file, "t")).ShouldBe(("new f", null, null));
    }

    [TestMethod]
    public async Task Tidy_ReadsAsBeforeAtEachOfItsRemovals_AndStoppedAtAnyOfThem_LeavesAGroupThatReadsAsBefore_AndThatTheNextTidyFinishes()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();

        // A reader without the lock, between each two removals.
        var file = h.CreateFile();
        int removals = 0;

        WriteLeftovers(h, file);

        h.Owner.LeftoverRemovingHook = (_, _) =>
        {
            removals++;
            ReadAll(h, file).ShouldBe(Reads);
        };

        RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).Removed.ShouldBe(Removals);
        removals.ShouldBe(Removals);

        // A stop before each removal.
        for (int stop = 0; stop < Removals; stop++)
        {
            file = h.CreateFile();
            WriteLeftovers(h, file);

            int reached = 0;
            h.Owner.LeftoverRemovingHook = (_, _) =>
            {
                if (reached++ == stop)
                    throw new SimulatedCrashException();
            };

            Should.Throw<SimulatedCrashException>(() => RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()));

            h.Owner.LeftoverRemovingHook = null;
            ReadAll(h, file).ShouldBe(Reads, ignoreOrder: false, customMessage: $"stopped at removal {stop}");

            RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).Removed.ShouldBe(Removals - stop);
            h.Entries(file).ShouldBe(Tidied);
            ReadAll(h, file).ShouldBe(Reads);
        }
    }

    [TestMethod]
    public async Task Tidy_LeavesALeftoverThatCannotBeRemoved_AndTheDeleteMarkerThatCoversIt()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "d.txt", "old d");
        h.WriteEntry(file, "d.del");
        h.WriteEntry(file, "f.txt", "old f");
        h.WriteEntry(file, "f.del");
        h.WriteEntry(file, "f@1.txt", "new f");

        using (h.HoldLeftover(file, "d.txt"))
        using (h.HoldLeftover(file, "f.txt"))
        {
            RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).ShouldBe(new(RepoGroupTidyOutcome.Tidied, 0, 2));
        }

        h.Entries(file).ShouldBe(["$main.txt", "d.del", "d.txt", "f.del", "f.txt", "f@1.txt"]);
        (h.ReadVariant(file, "d"), h.ReadVariant(file, "f")).ShouldBe((null, "new f"));

        RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).ShouldBe(new(RepoGroupTidyOutcome.Tidied, 4, 0));
        h.Entries(file).ShouldBe(["$main.txt", "f@1.txt"]);
    }

    [TestMethod]
    public async Task Tidy_KeepsOneDeleteMarkerAboveAFileThatAnAliasNames_HoweverOftenTheVariantIsAddedAndRetiredAgain()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        // Generation 0 of 'big' is kept by 'small', and generation 1 by 'tiny'.
        await h.AddAsync(file, "big", VariantPipelines.RealData("first"u8.ToArray()).WithVariant("small", VariantPipelines.Alias()));
        await h.RetireAsync(file, "big");
        await h.AddAsync(file, "big", VariantPipelines.RealData("second"u8.ToArray()).WithVariant("tiny", VariantPipelines.Alias()));

        string[] kept = ["$main.txt", "big.del", "big.txt", "big@1.del", "big@1.txt", "small.big.txt.alias", "tiny.big@1.txt.alias"];

        for (int i = 0; i < 3; i++)
        {
            await h.RetireAsync(file, "big");

            h.Entries(file).ShouldBe(kept);
            (h.ReadVariant(file, "big"), h.ReadVariant(file, "small"), h.ReadVariant(file, "tiny")).ShouldBe((null, "first", "second"));

            // With nothing left above generation 1, the next one is 2 each time.
            await h.AddAsync(file, "big", VariantPipelines.RealData("third"u8.ToArray()));

            h.Entries(file).ShouldBe([.. kept[..5], "big@2.txt", .. kept[5..]]);
            h.ReadVariant(file, "big").ShouldBe("third");
        }

        // The marker of generation 0 goes with the file that it hid, and the one of generation 1 stays.
        await h.RetireAsync(file, "small");
        h.Entries(file).ShouldBe(["$main.txt", "big@1.del", "big@1.txt", "big@2.txt", "tiny.big@1.txt.alias"]);
    }

    [TestMethod]
    public async Task Tidy_CountsALeftoverWhoseNameIsStillListedAfterItsRemoval_AsLeft_AndNotAsRemoved()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        string? first = null;

        h.WriteEntry(file, "a.txt", "old a");
        h.WriteEntry(file, "a.del");
        h.WriteEntry(file, "b.txt", "old b");
        h.WriteEntry(file, "b.del");

        // The first file removed is still listed afterwards, under the same name, as on a file system that keeps the name while a reader has it open.
        h.Owner.LeftoverRemovingHook = (_, name) =>
        {
            if (first is null)
                first = name;
            else if (!h.Entries(file).Contains(first) && name.EndsWith(".txt", StringComparison.Ordinal))
                h.WriteEntry(file, first, "held");
        };

        // The other file and its marker.
        RepoGroupTidy.TidyLocked(h.Owner, file.Guid, new RepoGroupListing()).ShouldBe(new(RepoGroupTidyOutcome.Tidied, 2, 1));

        h.Entries(file).ShouldBe(["$main.txt", first![..1] + ".del", first]);
    }

    [TestMethod]
    public async Task Tidy_ListsAGroupOnce_WhenItHasNothingToRemove()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        int listings = 0;
        var listing = new RepoGroupListing { ListedHook = _ => listings++ };

        h.WriteEntry(file, "big@2.txt", "big");
        h.WriteEntry(file, "small@1.big@2.txt.alias");
        h.WriteEntry(file, "old.txt", "old");
        h.WriteEntry(file, "old.del");
        h.WriteEntry(file, "keeps.old.txt.alias");

        RepoGroupTidy.TidyLocked(h.Owner, file.Guid, listing).ShouldBe(new(RepoGroupTidyOutcome.Tidied, 0, 0));
        listings.ShouldBe(1);
    }

    // A group with each kind of leftover, Removals of them, besides what is not a leftover. In the order of the tidy's removals: the leftover aliases
    // (b, c, i, u and w, 5), the leftover data files that no alias that stays names (a, d, i twice and v, 5), the delete markers that cover nothing that
    // is left (d, g, h twice and i, 5), and the rebase marker (1).
    private static void WriteLeftovers(RepoVariantsTestHarness h, FileId file)
    {
        // A later generation supersedes an earlier data file and an earlier alias, malformed ones included.
        h.WriteEntry(file, "a.txt", "old a");
        h.WriteEntry(file, "a@1.txt", "new a");
        h.WriteEntry(file, "b.$main.txt.alias");
        h.WriteEntry(file, "b@1.$main.txt.alias");
        h.WriteEntry(file, "c.x.alias");
        h.WriteEntry(file, "c@1.txt", "new c");

        // A retired variant that nothing names goes whole, delete marker last.
        h.WriteEntry(file, "d.txt", "old d");
        h.WriteEntry(file, "d.del");

        // A retired data file that an alias names stays, and so does the marker above it, also below a later generation.
        h.WriteEntry(file, "e.txt", "old e");
        h.WriteEntry(file, "e.del");
        h.WriteEntry(file, "s.e.txt.alias");
        h.WriteEntry(file, "f.txt", "old f");
        h.WriteEntry(file, "f.del");
        h.WriteEntry(file, "f@1.txt", "new f");
        h.WriteEntry(file, "t.f.txt.alias");

        // A marker that covers nothing goes, below a later generation or below a later marker.
        h.WriteEntry(file, "g.del");
        h.WriteEntry(file, "g@1.txt", "new g");
        h.WriteEntry(file, "h.del");
        h.WriteEntry(file, "h@1.del");

        // A retired generation above leftovers of earlier ones.
        h.WriteEntry(file, "i.txt", "old i");
        h.WriteEntry(file, "i@1.$main.txt.alias");
        h.WriteEntry(file, "i@2.txt", "retired i");
        h.WriteEntry(file, "i@2.del");

        // A leftover alias keeps nothing: the data file of an earlier generation that only it names goes too.
        h.WriteEntry(file, "u.a@1.txt.alias");
        h.WriteEntry(file, "u@1.txt", "new u");
        h.WriteEntry(file, "v.txt", "old v");
        h.WriteEntry(file, "v@1.txt", "new v");
        h.WriteEntry(file, "w.v.txt.alias");
        h.WriteEntry(file, "w@1.$main.txt.alias");

        // What is not of a variant stays, and format version 2's rebase marker goes.
        h.WriteEntry(file, "X.y.alias");
        h.WriteEntry(file, "thumb@0.txt", "not a generation");
        h.WriteEntry(file, "p.q.rebase");

        h.WriteEntry(file, "$main.txt", "main");
    }

    private static string?[] ReadAll(RepoVariantsTestHarness h, FileId file) => [.. VariantIds.Select(id => h.ReadVariant(file, id))];
}
