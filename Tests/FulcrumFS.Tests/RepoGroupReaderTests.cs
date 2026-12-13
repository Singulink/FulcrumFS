using static FulcrumFS.RepoVariantsTestHarness;

namespace FulcrumFS;

// The reader of the groups, which needs only the layout: what a reader gets of the main file, of a variant and of the whole group by the rule of the
// plan's 8.3, the damage that it returns as data, the states that format version 2 leaves in a group, and what it reads while an add, a retirement or
// a run changes the group under it.
[PrefixTestClass]
public sealed class RepoGroupReaderTests
{
    // The rule

    [TestMethod]
    public async Task ReadMain_OfAFileThatIsThere_IsItsMainFile_AndOfOneThatIsNot_FindsNothing()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var (file, deleted, retained, unfinished) = (h.CreateFile(), h.CreateFile(), h.CreateFile(), h.CreateFile());

        h.WriteEntry(deleted, "thumb.txt");
        h.MarkDeleted(deleted);
        h.MoveToRetained(retained);

        // An add of a file creates the group and then moves the main file in: until then the file is not there, nor are its variants.
        h.DeleteEntry(unfinished, "$main.txt");
        h.WriteEntry(unfinished, "thumb.txt");

        var read = reader.ReadMain(file);

        (read.State, read.VariantId, read.Slot.Kind, read.Damage).ShouldBe((RepoGroupState.Live, null, RepoVariantSlotKind.Data, null));
        PathOf(read).ShouldBe(EntryPath(h, file, "$main.txt"));

        Describe(reader.ReadMain(deleted)).ShouldBe((RepoGroupState.PendingDeletion, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadVariant(deleted, "thumb")).ShouldBe((RepoGroupState.PendingDeletion, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadMain(retained)).ShouldBe((RepoGroupState.NotFound, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadMain(FileId.CreateSequential())).ShouldBe((RepoGroupState.NotFound, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadMain(unfinished)).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadVariant(unfinished, "thumb")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Missing, null, null));

        foreach (var notThere in new[] { deleted, retained, unfinished })
        {
            var group = reader.ReadGroup(notThere);
            (group.IsFound, group.Main.Kind, group.Variants.Count, group.Damage.Count).ShouldBe((false, RepoVariantSlotKind.Missing, 0, 0));
        }
    }

    [TestMethod]
    public async Task ReadVariant_FollowsTheRuleOfThePhase()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        h.WriteEntry(file, "data.txt", "data");
        h.WriteEntry(file, "alias.$main.txt.alias");
        h.WriteEntry(file, "small.data.txt.alias");
        h.WriteEntry(file, "retired.txt", "retired");
        h.WriteEntry(file, "retired.del");
        h.WriteEntry(file, "named.$main.txt.alias");
        h.WriteEntry(file, "named.del");

        var data = reader.ReadVariant(file, "Data");

        (data.State, data.VariantId, data.Slot, data.Damage)
            .ShouldBe((RepoGroupState.Live, "data", new(RepoVariantSlotKind.Data, "data.txt", "data.txt"), null));
        PathOf(data).ShouldBe(EntryPath(h, file, "data.txt"));

        (reader.ReadVariant(file, "alias").Slot.Kind, PathOf(reader.ReadVariant(file, "alias"))).ShouldBe(
            (RepoVariantSlotKind.Alias, EntryPath(h, file, "$main.txt")));
        (reader.ReadVariant(file, "small").Slot.Kind, PathOf(reader.ReadVariant(file, "small"))).ShouldBe(
            (RepoVariantSlotKind.Alias, EntryPath(h, file, "data.txt")));

        // Retired from the moment its delete marker is there, whatever else of it is left.
        Describe(reader.ReadVariant(file, "retired")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Retired, null, null));
        Describe(reader.ReadVariant(file, "named")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Retired, null, null));
        Describe(reader.ReadVariant(file, "missing")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Missing, null, null));
    }

    [TestMethod]
    public async Task ReadVariant_OfADamagedSlot_FindsNothing_AndReturnsTheDamage_InTheWordsOfFormatVersion2()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "broken.x.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");

        var dangling = reader.ReadVariant(file, "dangling");
        var broken = reader.ReadVariant(file, "broken");
        var twice = reader.ReadVariant(file, "twice");

        (dangling.IsFound, broken.IsFound, twice.IsFound).ShouldBe((false, false, false));
        (dangling.Slot.Kind, broken.Slot.Kind, twice.Slot.Kind)
            .ShouldBe((RepoVariantSlotKind.DanglingAlias, RepoVariantSlotKind.MalformedAlias, RepoVariantSlotKind.Duplicate));

        var danglingDamage = dangling.Damage.ShouldNotBeNull();
        danglingDamage.ShouldBe(new RepoGroupDamage(
            RepoGroupDamageKind.DanglingAlias, file, "dangling", "dangling.gone.txt.alias", SourceVariantId: "gone", SourceExtension: ".txt"));
        danglingDamage.Message.ShouldBe($"File ID '{file}' variant 'dangling' is an alias whose source (variant 'gone') was not found.");

        var brokenDamage = broken.Damage.ShouldNotBeNull();
        brokenDamage.ShouldBe(new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, file, "broken", "broken.x.alias"));
        brokenDamage.Message.ShouldBe($"File ID '{file}' alias marker 'broken.x.alias' is malformed; treating as nonexistent.");

        var twiceDamage = twice.Damage.ShouldNotBeNull();
        twiceDamage.ShouldBe(new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, "twice", "twice.$main.txt.alias", "twice.txt"));
        twiceDamage.Message.ShouldBe($"File ID '{file}' has multiple files mapping to variant 'twice': 'twice.$main.txt.alias', 'twice.txt'.");
        twiceDamage.CreateException().Message.ShouldBe(
            $"Multiple data files found for 'twice' in file group of file ID '{file}': 'twice.$main.txt.alias', 'twice.txt'. This indicates " +
            $"repository corruption.");
    }

    [TestMethod]
    public async Task ReadMain_OfTwoMainFiles_FindsNothing_AndReturnsTheDamage_WhichTheReadOfTheGroupReturnsAlone()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        h.WriteEntry(file, "$main.jpg");
        h.WriteEntry(file, "thumb.txt");
        h.WriteEntry(file, "dangling.gone.txt.alias");

        var main = reader.ReadMain(file);
        var damage = new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, null, "$main.jpg", "$main.txt");

        (main.IsFound, main.Slot.Kind, main.Damage).ShouldBe((false, RepoVariantSlotKind.Duplicate, damage));
        damage.Message.ShouldBe($"File ID '{file}' has multiple files mapping to main file: '$main.jpg', '$main.txt'.");
        damage.CreateException().Message.ShouldStartWith($"Multiple data files found for '$main' in file group of file ID '{file}'");

        var group = reader.ReadGroup(file);

        (group.IsFound, group.Main.Kind, group.Variants.Count).ShouldBe((false, RepoVariantSlotKind.Duplicate, 0));
        group.Damage.ShouldBe([damage]);

        // The file is there: a variant reads as it would.
        PathOf(reader.ReadVariant(file, "thumb")).ShouldBe(EntryPath(h, file, "thumb.txt"));
    }

    [TestMethod]
    public async Task Read_OfMoreEntriesOfASlotThanTwo_ReturnsTheTwoWhoseNamesComeFirst()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.png");
        h.WriteEntry(file, "twice.jpg");
        h.WriteEntry(file, "$main.png");
        h.WriteEntry(file, "$main.jpg");

        reader.ReadVariant(file, "twice").Damage.ShouldBe(new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, "twice", "twice.jpg", "twice.png"));
        reader.ReadMain(file).Damage.ShouldBe(new RepoGroupDamage(RepoGroupDamageKind.DuplicateEntry, file, null, "$main.jpg", "$main.png"));
    }

    [TestMethod]
    public async Task ReadGroup_ReturnsEveryVariantThatExists_InOrder_AndEveryDamage_ButNothingOfARetiredVariant()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        h.WriteEntry(file, "thumb.txt");
        h.WriteEntry(file, "b.$main.txt.alias");
        h.WriteEntry(file, "a.txt");
        h.WriteEntry(file, "small.a.txt.alias");
        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "broken.x.alias");
        h.WriteEntry(file, "THUMB.$main.txt.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");
        h.WriteEntry(file, "retired.txt");
        h.WriteEntry(file, "retired.gone.txt.alias");
        h.WriteEntry(file, "retired.del");
        h.WriteEntry(file, "Thumb.jpg");

        var group = reader.ReadGroup(file);

        (group.State, group.IsFound, group.Main.Kind).ShouldBe((RepoGroupState.Live, true, RepoVariantSlotKind.Data));
        group.MainPath.ShouldNotBeNull().PathExport.ShouldBe(EntryPath(h, file, "$main.txt"));
        group.Variants.Select(v => (v.VariantId, v.Slot.Kind, v.Path.Name)).ShouldBe([
            ("a", RepoVariantSlotKind.Data, "a.txt"),
            ("b", RepoVariantSlotKind.Alias, "$main.txt"),
            ("small", RepoVariantSlotKind.Alias, "a.txt"),
            ("thumb", RepoVariantSlotKind.Data, "thumb.txt"),
        ]);

        // A malformed alias whose name gives no variant is damage of the group, which no slot holds.
        group.Damage.ShouldBe(
            [
                new(RepoGroupDamageKind.DanglingAlias, file, "dangling", "dangling.gone.txt.alias", SourceVariantId: "gone", SourceExtension: ".txt"),
                new(RepoGroupDamageKind.MalformedAlias, file, "broken", "broken.x.alias"),
                new(RepoGroupDamageKind.MalformedAlias, file, null, "THUMB.$main.txt.alias"),
                new(RepoGroupDamageKind.DuplicateEntry, file, "twice", "twice.$main.txt.alias", "twice.txt"),
            ],
            ignoreOrder: true);
    }

    [TestMethod]
    public async Task Read_TheStatesThatFormatVersion2LeavesInAGroup_AsTheyStand()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        // A retirement whose cleanup did not run: the delete marker with its data file still there.
        h.WriteEntry(file, "old.txt", "old");
        h.WriteEntry(file, "old.del");

        // A retired source whose alias was never promoted: its data file is the alias's backing file, hidden by its delete marker.
        h.WriteEntry(file, "big.txt", "big");
        h.WriteEntry(file, "big.del");
        h.WriteEntry(file, "small.big.txt.alias");

        // A promotion that a crash cut short: the alias holds some of the bytes of the copy, and the rebase marker is left.
        h.WriteEntry(file, "copy.$main.txt.alias", "some bytes");
        h.WriteEntry(file, "copy.big.rebase");

        Describe(reader.ReadVariant(file, "old")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Retired, null, null));
        Describe(reader.ReadVariant(file, "big")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Retired, null, null));
        Describe(reader.ReadVariant(file, "small")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Alias, EntryPath(h, file, "big.txt"), null));
        Describe(reader.ReadVariant(file, "copy")).ShouldBe((RepoGroupState.Live, RepoVariantSlotKind.Alias, EntryPath(h, file, "$main.txt"), null));

        var group = reader.ReadGroup(file);

        group.Variants.Select(v => (v.VariantId, v.Path.Name)).ShouldBe([("copy", "$main.txt"), ("small", "big.txt")]);
        group.Damage.ShouldBeEmpty();
    }

    // What it reads while the group changes

    [TestMethod]
    public async Task ReadVariant_OfAnAliasWhoseDataFileAnAddMovesInAfterTheFirstListing_ReadsTheVariant_NotDamage()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();
        int listings = 0;

        // What one listing can read of an add that moves "big" in and then its alias "small": the alias after its move, and the place of the data
        // file before that file's move. The add moves the data file in before the next listing.
        h.WriteEntry(file, "small.big.txt.alias");

        reader.ListedHook = _ =>
        {
            if (++listings is 1)
                h.WriteEntry(file, "big.txt", "big");
        };

        var read = reader.ReadVariant(file, "small");

        (listings, read.Slot.Kind, read.Damage).ShouldBe((2, RepoVariantSlotKind.Alias, null));
        File.ReadAllText(PathOf(read)!).ShouldBe("big");
    }

    [TestMethod]
    public async Task Read_OfASecondMainFileThatAnAddTakesBackBetweenTwoListings_ReadsTheMainFile_NotTwoMainFiles()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();
        int listings = 0;

        // What one listing can read of the add of a file whose ID this file has already: its main file after its move into this group, which that add
        // takes back before the next listing.
        reader.ListedHook = _ =>
        {
            if (++listings is 1)
                h.DeleteEntry(file, "$main.jpg");
        };

        h.WriteEntry(file, "$main.jpg");
        var main = reader.ReadMain(file);

        (listings, main.Slot.Kind, main.Damage, PathOf(main)).ShouldBe((2, RepoVariantSlotKind.Data, null, EntryPath(h, file, "$main.txt")));

        h.WriteEntry(file, "$main.jpg");
        h.WriteEntry(file, "thumb.txt");
        listings = 0;

        var variant = reader.ReadVariant(file, "thumb");

        (listings, variant.Slot.Kind, variant.Damage).ShouldBe((2, RepoVariantSlotKind.Data, null));

        h.WriteEntry(file, "$main.jpg");
        listings = 0;

        var group = reader.ReadGroup(file);

        (listings, group.IsFound, group.Variants.Single().VariantId, group.Damage.Count).ShouldBe((2, true, "thumb", 0));
    }

    [TestMethod]
    public async Task Read_OfASlotWhoseBrokenAliasAnAddReplacesBetweenTwoListings_ReadsTheNewEntry_NotTwoEntries()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();
        int listings = 0;

        // What one listing can read of an add into a slot that holds a dangling alias: the alias before the add removes it, and the new data file
        // after the add moves it in. The removal comes before the next listing.
        h.WriteEntry(file, "thumb.gone.txt.alias");
        h.WriteEntry(file, "thumb.txt", "thumb");

        reader.ListedHook = _ =>
        {
            if (++listings is 1)
                h.DeleteEntry(file, "thumb.gone.txt.alias");
        };

        var read = reader.ReadVariant(file, "thumb");

        (listings, read.Slot.Kind, read.Damage).ShouldBe((2, RepoVariantSlotKind.Data, null));

        // The read of the whole group lists again for any slot of the group in the same way.
        h.WriteEntry(file, "thumb.gone.txt.alias");
        listings = 0;

        var group = reader.ReadGroup(file);

        (listings, group.Variants.Single().VariantId, group.Damage.Count).ShouldBe((2, "thumb", 0));
    }

    [TestMethod]
    public async Task Read_DuringARetirement_FindsTheVariantUntilItsDeleteMarkerIsWritten_AndAnAliasOfItAllAlong()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        await h.AddAsync(file, "big", DataWith("big", ("small", Alias())));
        await h.AddAsync(file, "thumb");
        await h.RunAsync();

        (bool Big, bool Thumb, bool Small) Found() =>
            (reader.ReadVariant(file, "big").IsFound, reader.ReadVariant(file, "thumb").IsFound, reader.ReadVariant(file, "small").IsFound);

        (bool, bool, bool)? touched = null;
        (bool, bool, bool)? marked = null;
        IReadOnlyList<RepoGroupDamage>? damageWhenMarked = null;

        // The reader takes no lock: it reads under the file's lock that the retirement holds.
        h.At(RepoVariantStep.RetirementTouched, () => touched = Found());
        h.At(RepoVariantStep.RetirementMarked, () =>
        {
            marked = Found();
            damageWhenMarked = reader.ReadGroup(file).Damage;
        });

        (await h.RetireAsync(file, "big", "thumb")).ShouldBe(["big", "thumb"]);

        touched.ShouldBe((true, true, true));
        marked.ShouldBe((false, false, true));
        damageWhenMarked.ShouldBeEmpty();

        // The tidy removed what it could: the data file of "big" stays for its alias, with its delete marker.
        Found().ShouldBe((false, false, true));
        reader.ReadVariant(file, "thumb").Slot.Kind.ShouldBe(RepoVariantSlotKind.Missing);
        reader.ReadVariant(file, "big").Slot.Kind.ShouldBe(RepoVariantSlotKind.Retired);
    }

    [TestMethod]
    public async Task Read_DuringARunThatRemovesTheGroup_FindsTheFileUntilTheGroupIsMovedOut()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.Housekeeping.CommittedAsync(adds: 0, file.Guid);
        h.Housekeeping.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        (bool Main, bool Thumb)? whileMoving = null;
        h.Owner.Groups.MovingHook = _ => whileMoving ??= (reader.ReadMain(file).IsFound, reader.ReadVariant(file, "thumb").IsFound);

        (await h.Housekeeping.RunToCompletionAsync(h.Housekeeping.Due)).FilesRemoved.ShouldBe(1);

        whileMoving.ShouldBe((true, true));
        Describe(reader.ReadMain(file)).ShouldBe((RepoGroupState.NotFound, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadVariant(file, "thumb")).ShouldBe((RepoGroupState.NotFound, RepoVariantSlotKind.Missing, null, null));
        reader.ReadGroup(file).IsFound.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Read_OfAGroupThatARunCouldNotMoveOut_FindsNothing_FromTheMarkerThatTheRunWrote()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var reader = new RepoGroupReader(h.Layout);
        var file = h.CreateFile();

        await h.AddAsync(file, "thumb");
        await h.Housekeeping.CommittedAsync(adds: 0, file.Guid);
        h.Housekeeping.Time.Advance(2 * RepoHousekeepingTestHarness.Second);

        h.Owner.Groups.MovingHook = _ => throw new IOException("A reader has a file of the group open.");
        await h.Housekeeping.RunToCompletionAsync(h.Housekeeping.Due);

        // Everything of the file is still in the group, which is not there to a reader.
        h.Entries(file).ShouldContain("thumb.txt");
        Describe(reader.ReadMain(file)).ShouldBe((RepoGroupState.PendingDeletion, RepoVariantSlotKind.Missing, null, null));
        Describe(reader.ReadVariant(file, "thumb")).ShouldBe((RepoGroupState.PendingDeletion, RepoVariantSlotKind.Missing, null, null));
        reader.ReadGroup(file).IsFound.ShouldBeFalse();
    }

    private static string EntryPath(RepoVariantsTestHarness h, FileId fileId, string name)
    {
        return h.Group(fileId).CombineFile(name, PathOptions.None).PathExport;
    }

    private static string? PathOf(RepoFileRead read) => read.Path?.PathExport;

    private static (RepoGroupState State, RepoVariantSlotKind Kind, string? Path, RepoGroupDamage? Damage) Describe(RepoFileRead read)
    {
        return (read.State, read.Slot.Kind, PathOf(read), read.Damage);
    }
}
