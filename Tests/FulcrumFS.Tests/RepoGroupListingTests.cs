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
    public void Parse_AnAliasNamesTheDataFileOfItsSource()
    {
        RepoGroupEntry.Parse("thumb.$main.jpg.alias").ShouldBe(new(RepoGroupEntryKind.Alias, "thumb.$main.jpg.alias", "thumb", null, ".jpg", "$main.jpg"));
        RepoGroupEntry.Parse("small.big.png.alias").ShouldBe(new(RepoGroupEntryKind.Alias, "small.big.png.alias", "small", "big", ".png", "big.png"));
        RepoGroupEntry.Parse("small.big..alias").AliasTarget.ShouldBe("big");
    }

    [TestMethod]
    public async Task GetSlot_FollowsTheRuleOfThePhase()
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
