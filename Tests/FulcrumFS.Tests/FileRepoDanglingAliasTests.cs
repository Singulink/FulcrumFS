using System.Globalization;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The fetch-level cases of the version 2 DanglingAliasTests, for format version 3. An alias whose data file is not in a listing is read again, and is
// dangling only once a listing has shown what the one before it showed (decision 142); what changes the slot in between is what an operation under
// way does: an add moves a data file in, or replaces a dangling alias with its own entry, and a retirement writes its delete marker. Nothing is
// promoted or re-pointed (decision 30), so the version 2 cases of a promotion and of a re-point are here as the change of the slot that version 3
// makes instead, and the case of a survivor of a retired source is one that resolves to the retired data file. Each case is read through the fetch of
// the variant and through the listing of its group, which has no exception for a single variant.
//
// The add-level cases of the version 2 class are the RepoVariantAddTests and the RepoVariantCorruptionEventTests; those of its cleaner pass have no
// counterpart, since version 3 has no cleaner; and its read-only case belongs to the read-only instances.
[PrefixTestClass]
public sealed class FileRepoDanglingAliasTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task GetVariant_OfADanglingAlias_RaisesTheCorruption_WithItsPayload()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddWithAliasesAsync(repo, "b");
        var raised = TrackCorruption(repo);

        Entry(repo, fileId, "a.txt").Delete();

        await Should.ThrowAsync<DanglingAliasException>(async () => await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken));

        var info = raised.ShouldHaveSingleItem().Info;
        (info.Kind, info.FileId, info.VariantId, info.JournalFilePath).ShouldBe((RepoCorruptionKind.DanglingAlias, fileId, "b", null));
        info.Message.ShouldBe($"File ID '{fileId}' variant 'b' is an alias whose source (variant 'a') was not found.");
    }

    [TestMethod]
    public async Task GetGroup_WithDanglingAliases_RaisesTheCorruptionOnceForEach()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddWithAliasesAsync(repo, "b", "c");
        var raised = TrackCorruption(repo);

        Entry(repo, fileId, "a.txt").Delete();

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);

        group.DanglingAliases.Select(d => d.VariantId).ShouldBe(["b", "c"]);
        group.VariantFiles.ShouldBeEmpty();
        raised.Select(r => (r.Info.Kind, r.Info.FileId, r.Info.VariantId)).ShouldBe(
            [(RepoCorruptionKind.DanglingAlias, fileId, "b"), (RepoCorruptionKind.DanglingAlias, fileId, "c")],
            ignoreOrder: true);
    }

    [TestMethod]
    public async Task VariantOperationsAndFetches_OfAHealthyGroup_RaiseNothing_AndListNoDanglingAlias()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = await AddWithAliasesAsync(repo, "b");

        await repo.GetAsync(fileId, TestContext.CancellationToken);
        await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken);
        await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken);
        await repo.GetOrAddVariantAsync(fileId, "b", VariantPipelines.Alias(), TestContext.CancellationToken);
        await repo.DeleteVariantsAsync(fileId, ["a"], TestContext.CancellationToken);

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);

        group.DanglingAliases.ShouldBeEmpty();
        group.VariantFiles.Select(v => v.VariantId).ShouldBe(["b"]);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Fetch_OfAnAliasWithoutItsDataFile_WhichIsMovedInBeforeTheNextListing_ReturnsIt_AndReportsNothing(bool viaGroup)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        // An add of 'a' with the alias 'b' that a listing sees half way: the alias is there, and its data file is moved in after the listing.
        WriteEntry(repo, fileId, "b.a.png.alias");
        var listings = OnListed(repo, listing =>
        {
            if (listing is 1)
                WriteEntry(repo, fileId, "a.png", "a");
        });

        var fetch = await FetchAsync(repo, fileId, "b", viaGroup);

        (fetch.File?.Path, fetch.Error, fetch.IsDangling).ShouldBe((Entry(repo, fileId, "a.png"), null, false));
        listings.Value.ShouldBe(2);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Fetch_OfAnAliasWithoutItsDataFile_WhichAnAddReplacesBeforeTheNextListing_ReturnsWhatTheAddStored(bool viaGroup)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        // The version 2 promotion and re-point: here an add of the variant, which removes the dangling alias and moves its own entry into the slot.
        WriteEntry(repo, fileId, "b.a.png.alias");
        var listings = OnListed(repo, listing =>
        {
            if (listing is 1)
            {
                DeleteEntry(repo, fileId, "b.a.png.alias");
                WriteEntry(repo, fileId, "b.png", "b");
            }
        });

        var fetch = await FetchAsync(repo, fileId, "b", viaGroup);

        (fetch.File?.Path, fetch.Error, fetch.IsDangling).ShouldBe((Entry(repo, fileId, "b.png"), null, false));
        (await ReadTextAsync(fetch.File!, TestContext.CancellationToken)).ShouldBe("b");
        listings.Value.ShouldBe(2);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Fetch_OfAnAliasWithoutItsDataFile_ThatIsRetiredOrRemovedBeforeTheNextListing_IsNotFound_AndNotReported(bool viaGroup, bool retired)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        // A retirement writes the delete marker while the alias is still there; the tidy that follows removes the alias, and then the marker.
        WriteEntry(repo, fileId, "b.a.png.alias");
        var listings = OnListed(repo, listing =>
        {
            if (listing is not 1)
                return;

            if (retired)
                WriteEntry(repo, fileId, "b.del");
            else
                DeleteEntry(repo, fileId, "b.a.png.alias");
        });

        var fetch = await FetchAsync(repo, fileId, "b", viaGroup);

        (fetch.File, fetch.IsDangling).ShouldBe((null, false));

        // The plain not-found of a variant that is not there, not its subtype that reports a dangling alias.
        if (!viaGroup)
            fetch.Error.ShouldNotBeNull().ShouldBeOfType<RepoFileNotFoundException>();

        listings.Value.ShouldBe(2);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Fetch_OfAnAliasWhoseSlotChangesBeforeEveryListing_FollowsEveryChange(bool viaGroup)
    {
        const int Changes = 25;

        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);
        string alias = "b.a.png.alias";

        // Every listing but the last finds the slot holding yet another alias without its data file, as another instance's damage would leave it at
        // each change; the last finds the data file of an add. A fetch that gave up after a few listings would report a dangling alias, or find
        // nothing, somewhere along the way.
        WriteEntry(repo, fileId, alias);
        var listings = OnListed(repo, listing =>
        {
            DeleteEntry(repo, fileId, alias);

            if (listing < Changes)
            {
                alias = "b.s" + listing.ToString(CultureInfo.InvariantCulture) + ".png.alias";
                WriteEntry(repo, fileId, alias);
            }
            else if (listing == Changes)
            {
                WriteEntry(repo, fileId, "b.png", "b");
            }
        });

        var fetch = await FetchAsync(repo, fileId, "b", viaGroup);

        (fetch.File?.Path, fetch.Error, fetch.IsDangling).ShouldBe((Entry(repo, fileId, "b.png"), null, false));
        listings.Value.ShouldBe(Changes + 1);
        raised.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Fetch_OfAnAliasWithoutItsDataFile_WhenNothingChanges_ReportsItOnce_AfterListingTwice(bool viaGroup)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = CreateFile(repo);

        WriteEntry(repo, fileId, "b.a.png.alias");
        var listings = OnListed(repo);

        var fetch = await FetchAsync(repo, fileId, "b", viaGroup);

        (fetch.File, fetch.IsDangling).ShouldBe((null, true));

        if (!viaGroup)
        {
            var ex = fetch.Error.ShouldBeOfType<DanglingAliasException>();
            (ex.VariantId, ex.SourceVariantId, ex.SourceExtension).ShouldBe(("b", "a", ".png"));
        }

        // No more listings than it takes to see that nothing changed.
        listings.Value.ShouldBe(2);
        raised.ShouldHaveSingleItem().Info.ShouldSatisfyAllConditions(
            info => info.Kind.ShouldBe(RepoCorruptionKind.DanglingAlias),
            info => info.FileId.ShouldBe(fileId),
            info => info.VariantId.ShouldBe("b"));
    }

    [TestMethod]
    [DataRow("b", false)]
    [DataRow("c", false)]
    [DataRow("b", true)]
    [DataRow("c", true)]
    public async Task Fetch_OfASurvivorOfARetiredSource_ResolvesToTheRetiredDataFile_AlsoWhenTheRetirementFinishesInsideTheFetch(string survivor, bool viaGroup)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = TrackCorruption(repo);
        var fileId = await AddWithAliasesAsync(repo, "b", "c");
        var data = Entry(repo, fileId, "a.txt");

        // The whole retirement of 'a' runs after the fetch's listing, before it hands out what it found: the data file stays while an alias names it.
        OnListed(repo, listing =>
        {
            if (listing is 1)
                repo.DeleteVariantsAsync(fileId, ["a"], TestContext.CancellationToken).AsTask().GetAwaiter().GetResult().ShouldBe(["a"]);
        });

        var fetch = await FetchAsync(repo, fileId, survivor, viaGroup);

        (fetch.File?.Path, fetch.Error, fetch.IsDangling).ShouldBe((data, null, false));
        (await ReadTextAsync(fetch.File!, TestContext.CancellationToken)).ShouldBe("a");

        repo.Reader.ListedHook = null;
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken));

        foreach (string variantId in new[] { "b", "c" })
            (await repo.GetVariantAsync(fileId, variantId, TestContext.CancellationToken)).Path.ShouldBe(data);

        // A run leaves the data file in place, and the delete marker with it: aliases name it.
        await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        Entries(repo, fileId).ShouldBe(["$main.txt", "a.del", "a.txt", "b.a.txt.alias", "c.a.txt.alias"]);
        raised.ShouldBeEmpty();
    }

    // A file with the variant 'a', whose content is "a", and aliases of it, all added through the public class.
    private async Task<FileId> AddWithAliasesAsync(FileRepo repo, params string[] aliases)
    {
        var fileId = CreateFile(repo);
        var pipeline = VariantPipelines.RealData("a"u8.ToArray());

        foreach (string alias in aliases)
            pipeline = pipeline.WithVariant(alias, VariantPipelines.Alias());

        await repo.AddVariantAsync(fileId, "a", pipeline, TestContext.CancellationToken);
        return fileId;
    }

    // What one fetch of a variant answered: through GetVariantAsync, or through the listing of GetGroupAsync, which tells a dangling alias apart.
    private async Task<FetchResult> FetchAsync(FileRepo repo, FileId fileId, string variantId, bool viaGroup)
    {
        if (viaGroup)
        {
            var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
            var file = group.VariantFiles.SingleOrDefault(v => v.VariantId == variantId);

            return new(file, null, group.DanglingAliases.Any(d => d.VariantId == variantId));
        }

        try
        {
            return new(await repo.GetVariantAsync(fileId, variantId, TestContext.CancellationToken), null, false);
        }
        catch (DanglingAliasException ex)
        {
            return new(null, ex, true);
        }
        catch (RepoFileNotFoundException ex)
        {
            return new(null, ex, false);
        }
    }

    private sealed record FetchResult(RepoFileInfo? File, RepoFileNotFoundException? Error, bool IsDangling);
}
