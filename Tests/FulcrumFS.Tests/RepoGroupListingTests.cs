namespace FulcrumFS;

[PrefixTestClass]
public sealed class RepoGroupListingTests
{
    [TestMethod]
    [DataRow("$main.jpg", nameof(RepoGroupEntryKind.Main), null)]
    [DataRow("$main", nameof(RepoGroupEntryKind.Main), null)]
    [DataRow("thumb.jpg", nameof(RepoGroupEntryKind.Data), "thumb")]
    [DataRow("$main.del", nameof(RepoGroupEntryKind.Main), null)]
    [DataRow("$main.alias", nameof(RepoGroupEntryKind.Main), null)]
    [DataRow("$main.rebase", nameof(RepoGroupEntryKind.Main), null)]
    [DataRow("$main.JPG", nameof(RepoGroupEntryKind.Other), null)]
    [DataRow("thumb", nameof(RepoGroupEntryKind.Data), "thumb")]
    [DataRow("thumb.$main.jpg.alias", nameof(RepoGroupEntryKind.Alias), "thumb")]
    [DataRow("thumb.big..alias", nameof(RepoGroupEntryKind.Alias), "thumb")]
    [DataRow("thumb.x.alias", nameof(RepoGroupEntryKind.MalformedAlias), "thumb")]
    [DataRow("THUMB.$main.jpg.alias", nameof(RepoGroupEntryKind.MalformedAlias), null)]
    [DataRow("thumb.del", nameof(RepoGroupEntryKind.DeleteMarker), "thumb")]
    [DataRow("a.b.del", nameof(RepoGroupEntryKind.Other), null)]
    [DataRow("a.b.rebase", nameof(RepoGroupEntryKind.RebaseMarker), null)]
    [DataRow("a.rebase", nameof(RepoGroupEntryKind.Other), null)]
    [DataRow("thumb.JPG", nameof(RepoGroupEntryKind.Other), null)]
    [DataRow("thumb.big.jpg", nameof(RepoGroupEntryKind.Other), null)]
    [DataRow("Thumb.jpg", nameof(RepoGroupEntryKind.Other), null)]
    public void Parse_ClassifiesAnEntryByItsName(string name, string kind, string? variantId)
    {
        var entry = RepoGroupEntry.Parse(name);

        (entry.Kind, entry.VariantId, entry.Name).ShouldBe((Enum.Parse<RepoGroupEntryKind>(kind), variantId, name));
    }

    [TestMethod]
    [DataRow("thumb@1.jpg", nameof(RepoGroupEntryKind.Data), "thumb", 1)]
    [DataRow("thumb@12", nameof(RepoGroupEntryKind.Data), "thumb", 12)]
    [DataRow("thumb@2147483647.jpg", nameof(RepoGroupEntryKind.Data), "thumb", int.MaxValue)]
    [DataRow("thumb@3.del", nameof(RepoGroupEntryKind.DeleteMarker), "thumb", 3)]
    [DataRow("small@2.big@3.jpg.alias", nameof(RepoGroupEntryKind.Alias), "small", 2)]
    [DataRow("small@2.$main.jpg.alias", nameof(RepoGroupEntryKind.Alias), "small", 2)]
    [DataRow("thumb@0.jpg", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("thumb@01.jpg", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("thumb@-1.jpg", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("thumb@2147483648.jpg", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("thumb@.jpg", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("thumb@0.del", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("thumb@2147483648.del", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("$main@1.jpg", nameof(RepoGroupEntryKind.Other), null, 0)]
    [DataRow("small@2.$main@1.jpg.alias", nameof(RepoGroupEntryKind.MalformedAlias), "small", 2)]
    [DataRow("small@2.big@0.jpg.alias", nameof(RepoGroupEntryKind.MalformedAlias), "small", 2)]
    [DataRow("small@0.big.jpg.alias", nameof(RepoGroupEntryKind.MalformedAlias), null, 0)]
    [DataRow("small@2147483648.big.jpg.alias", nameof(RepoGroupEntryKind.MalformedAlias), null, 0)]
    public void Parse_ReadsTheGenerationOfAName_AndAGenerationSpelledInAnotherWayIsNoneOfItsVariant(
        string name, string kind, string? variantId, int generation)
    {
        var entry = RepoGroupEntry.Parse(name);

        (entry.Kind, entry.VariantId, entry.Generation).ShouldBe((Enum.Parse<RepoGroupEntryKind>(kind), variantId, generation));
    }

    [TestMethod]
    public void Parse_AnAliasNamesTheDataFileOfItsSource()
    {
        RepoGroupEntry.Parse("thumb.$main.jpg.alias").ShouldBe(new(RepoGroupEntryKind.Alias, "thumb.$main.jpg.alias", "thumb", null, ".jpg", "$main.jpg"));
        RepoGroupEntry.Parse("small.big.png.alias").ShouldBe(new(RepoGroupEntryKind.Alias, "small.big.png.alias", "small", "big", ".png", "big.png"));
        RepoGroupEntry.Parse("small.big..alias").AliasTarget.ShouldBe("big");

        RepoGroupEntry.Parse("small@2.big@3.png.alias")
            .ShouldBe(new(RepoGroupEntryKind.Alias, "small@2.big@3.png.alias", "small", "big", ".png", "big@3.png", 2, 3));
        RepoGroupEntry.Parse("small@2.$main.jpg.alias").AliasTarget.ShouldBe("$main.jpg");
        RepoGroupEntry.Parse("small.big@7..alias").AliasTarget.ShouldBe("big@7");
    }

    [TestMethod]
    public async Task GetSlot_TheHighestGenerationOfAVariantDecides_DeleteMarkersIncluded()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        // A later generation supersedes an earlier one, whatever kind each is.
        h.WriteEntry(file, "a.txt", "old");
        h.WriteEntry(file, "a@1.txt", "new");
        h.WriteEntry(file, "b.del");
        h.WriteEntry(file, "b.txt", "old");
        h.WriteEntry(file, "b@1.$main.txt.alias");
        h.WriteEntry(file, "c@1.txt", "new");
        h.WriteEntry(file, "c@3.txt", "newer");
        h.WriteEntry(file, "c@2.del");

        // A delete marker at the highest generation retires the variant, and one below it retires nothing that is read.
        h.WriteEntry(file, "d.txt", "old");
        h.WriteEntry(file, "d@1.txt", "new");
        h.WriteEntry(file, "d@1.del");
        h.WriteEntry(file, "e@2.del");
        h.WriteEntry(file, "e.txt", "old");

        // Two entries of one generation are a duplicate at the highest generation only.
        h.WriteEntry(file, "f@1.txt");
        h.WriteEntry(file, "f@1.$main.txt.alias");
        h.WriteEntry(file, "f.txt");
        h.WriteEntry(file, "g.txt");
        h.WriteEntry(file, "g.$main.txt.alias");
        h.WriteEntry(file, "g@1.txt", "new");

        // Damage at the highest generation is what the slot holds, and damage below it is leftover.
        h.WriteEntry(file, "i.txt", "old");
        h.WriteEntry(file, "i@3.gone.txt.alias");
        h.WriteEntry(file, "j.txt", "old");
        h.WriteEntry(file, "j@2.x.alias");
        h.WriteEntry(file, "k.gone.txt.alias");
        h.WriteEntry(file, "k.x.alias");
        h.WriteEntry(file, "k@1.txt", "new");

        // An alias names an exact data file: one of an earlier generation while it is there, and a later one that is not there is dangling.
        h.WriteEntry(file, "old.a.txt.alias");
        h.WriteEntry(file, "later.a@2.txt.alias");

        var listing = new RepoGroupListing();
        listing.Read(h.Layout, file.Guid).ShouldBe(RepoGroupState.Live);

        listing.GetSlot("a").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Data, "a@1.txt", "a@1.txt", Generation: 1));
        listing.GetSlot("b").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Alias, "b@1.$main.txt.alias", "$main.txt", null, ".txt", Generation: 1));
        listing.GetSlot("c").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Data, "c@3.txt", "c@3.txt", Generation: 3));
        listing.GetSlot("d").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Retired, "d@1.txt", Generation: 1));
        listing.GetSlot("e").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Retired, Generation: 2));
        listing.GetSlot("f").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Duplicate, "f@1.$main.txt.alias", OtherName: "f@1.txt", Generation: 1));
        listing.GetSlot("g").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Data, "g@1.txt", "g@1.txt", Generation: 1));
        listing.GetSlot("i").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.DanglingAlias, "i@3.gone.txt.alias", null, "gone", ".txt", Generation: 3));
        listing.GetSlot("j").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.MalformedAlias, "j@2.x.alias", Generation: 2));
        listing.GetSlot("k").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Data, "k@1.txt", "k@1.txt", Generation: 1));
        listing.GetSlot("old").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Alias, "old.a.txt.alias", "a.txt", "a", ".txt"));
        listing.GetSlot("later").ShouldBe(
            new RepoVariantSlot(RepoVariantSlotKind.DanglingAlias, "later.a@2.txt.alias", null, "a", ".txt", SourceGeneration: 2));

        (h.ReadVariant(file, "a"), h.ReadVariant(file, "c"), h.ReadVariant(file, "d"), h.ReadVariant(file, "e")).ShouldBe(("new", "newer", null, null));
        (h.ReadVariant(file, "g"), h.ReadVariant(file, "k"), h.ReadVariant(file, "old")).ShouldBe(("new", "new", "old"));
    }

    [TestMethod]
    public async Task GetSlot_FollowsTheReadingRule()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "data.txt", "data");
        h.WriteEntry(file, "alias.$main.txt.alias");
        h.WriteEntry(file, "dangling.gone.txt.alias");
        h.WriteEntry(file, "broken.x.alias");
        h.WriteEntry(file, "retired.txt", "retired");
        h.WriteEntry(file, "retired.del");
        h.WriteEntry(file, "named.$main.txt.alias");
        h.WriteEntry(file, "named.del");

        var listing = new RepoGroupListing();
        listing.Read(h.Layout, file.Guid).ShouldBe(RepoGroupState.Live);

        listing.GetMainSlot().ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Data, "$main.txt", "$main.txt"));
        listing.GetSlot("data").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Data, "data.txt", "data.txt"));
        listing.GetSlot("alias").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Alias, "alias.$main.txt.alias", "$main.txt", null, ".txt"));
        listing.GetSlot("dangling").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.DanglingAlias, "dangling.gone.txt.alias", null, "gone", ".txt"));
        listing.GetSlot("broken").Kind.ShouldBe(RepoVariantSlotKind.MalformedAlias);
        listing.GetSlot("retired").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Retired, "retired.txt"));
        listing.GetSlot("named").Kind.ShouldBe(RepoVariantSlotKind.Retired);
        listing.GetSlot("missing").Kind.ShouldBe(RepoVariantSlotKind.Missing);
    }

    [TestMethod]
    public async Task GetSlot_TwoEntriesOfOneVariant_OrTwoMainFiles_AreADuplicate_ButADeleteMarkerMakesTheVariantRetired()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "thumb.txt");
        h.WriteEntry(file, "thumb.$main.txt.alias");
        h.WriteEntry(file, "retired.txt");
        h.WriteEntry(file, "retired.$main.txt.alias");
        h.WriteEntry(file, "retired.del");

        var listing = new RepoGroupListing();
        listing.Read(h.Layout, file.Guid);

        // The two names in ordinal order, whatever order the listing has them in.
        listing.GetSlot("thumb").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Duplicate, "thumb.$main.txt.alias", OtherName: "thumb.txt"));
        listing.GetSlot("retired").Kind.ShouldBe(RepoVariantSlotKind.Retired);

        h.WriteEntry(file, "$main.jpg");
        listing.Read(h.Layout, file.Guid);

        listing.GetMainSlot().ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Duplicate, "$main.jpg", OtherName: "$main.txt"));
    }

    [TestMethod]
    public async Task Read_AGroupThatIsNotThere_OrIsDeleted_HoldsNothing()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var deleted = h.CreateFile();
        var retained = h.CreateFile();

        h.WriteEntry(deleted, "thumb.txt");
        h.MarkDeleted(deleted);
        h.MoveToRetained(retained);

        var listing = new RepoGroupListing();

        listing.Read(h.Layout, deleted.Guid).ShouldBe(RepoGroupState.PendingDeletion);
        listing.Count.ShouldBe(0);
        listing.GetSlot("thumb").Kind.ShouldBe(RepoVariantSlotKind.Missing);

        listing.Read(h.Layout, retained.Guid).ShouldBe(RepoGroupState.NotFound);
        listing.Read(h.Layout, FileId.CreateSequential().Guid).ShouldBe(RepoGroupState.NotFound);
    }

    [TestMethod]
    public async Task ReadSteady_AnAliasWhoseDataFileIsThere_Resolves()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "big.txt", "big");
        h.WriteEntry(file, "small.big.txt.alias");

        var listing = new RepoGroupListing();

        listing.ReadSteady(h.Layout, file.Guid, ["small"]).ShouldBe(RepoGroupState.Live);
        listing.GetSlot("small").ShouldBe(new RepoVariantSlot(RepoVariantSlotKind.Alias, "small.big.txt.alias", "big.txt", "big", ".txt"));
        h.ReadVariant(file, "small").ShouldBe("big");
    }

    [TestMethod]
    public async Task ReadSteady_AnAliasWhoseDataFileOfAnotherGenerationIsThere_IsDangling_AndResolvesOnceItsOwnIsMovedIn()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        int listings = 0;

        h.WriteEntry(file, "big.txt", "old");
        h.WriteEntry(file, "small@1.big@1.txt.alias");

        var listing = new RepoGroupListing { ListedHook = _ => listings++ };

        listing.ReadSteady(h.Layout, file.Guid, ["small"]).ShouldBe(RepoGroupState.Live);
        (listings, listing.GetSlot("small").Kind).ShouldBe((2, RepoVariantSlotKind.DanglingAlias));

        listings = 0;
        listing.ListedHook = _ =>
        {
            if (++listings is 1)
                h.WriteEntry(file, "big@1.txt", "new");
        };

        listing.ReadSteady(h.Layout, file.Guid, ["small"]);
        (listings, listing.GetSlot("small")).ShouldBe(
            (2, new RepoVariantSlot(RepoVariantSlotKind.Alias, "small@1.big@1.txt.alias", "big@1.txt", "big", ".txt", Generation: 1, SourceGeneration: 1)));
        h.ReadVariant(file, "small").ShouldBe("new");
    }

    [TestMethod]
    public async Task ReadSteady_AnAliasWithoutItsDataFileInTwoListings_IsDangling()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();

        h.WriteEntry(file, "small.big.txt.alias");

        var listing = new RepoGroupListing();

        listing.ReadSteady(h.Layout, file.Guid, ["small"]).ShouldBe(RepoGroupState.Live);
        listing.GetSlot("small").Kind.ShouldBe(RepoVariantSlotKind.DanglingAlias);
        h.Variants.TryGetVariant(file, "small").ShouldBeNull();
    }

    [TestMethod]
    public async Task ReadSteady_ListsAgainUntilASlotThatLooksDamagedHoldsTheSameTwice_AndOnlyForTheVariantsItIsAsked()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        int listings = 0;

        h.WriteEntry(file, "small.big.txt.alias");
        h.WriteEntry(file, "twice.txt");
        h.WriteEntry(file, "twice.$main.txt.alias");

        var listing = new RepoGroupListing { ListedHook = _ => listings++ };

        // Neither is asked for: one listing.
        listing.ReadSteady(h.Layout, file.Guid, ["other"]).ShouldBe(RepoGroupState.Live);
        listings.ShouldBe(1);

        // Both are damage that holds: two listings, whether they are asked for by name or as every variant of the group.
        listings = 0;
        listing.ReadSteady(h.Layout, file.Guid, ["small", "twice"]);
        (listings, listing.GetSlot("small").Kind, listing.GetSlot("twice").Kind)
            .ShouldBe((2, RepoVariantSlotKind.DanglingAlias, RepoVariantSlotKind.Duplicate));

        listings = 0;
        listing.ReadSteady(h.Layout, file.Guid, null);
        listings.ShouldBe(2);

        // A slot that changes between two listings is listed again until two in a row agree.
        listings = 0;
        listing.ListedHook = _ =>
        {
            // What the second listing sees: the data file, as an add that moves it in after the alias was read leaves it.
            if (++listings is 1)
                h.WriteEntry(file, "big.txt", "big");
        };

        listing.ReadSteady(h.Layout, file.Guid, ["small"]);
        (listings, listing.GetSlot("small").Kind).ShouldBe((2, RepoVariantSlotKind.Alias));
    }
}
