using System.Security.Cryptography;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The adds, the get-or-add, the replacement and the retirement of variants, and the sizes of the variants an add stores, used only through IFileRepo
// (see RepoInterfaceConformanceFetchTests for where the local FileRepo appears).
[PrefixTestClass]
public sealed class RepoInterfaceConformanceVariantTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task GetLength_OfTheVariantsAVariantAddStores_IsKnownWithoutStorage()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;

        byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
        byte[] aContent = RandomNumberGenerator.GetBytes(10_000);
        byte[] cContent = RandomNumberGenerator.GetBytes(5_000);
        byte[] dContent = RandomNumberGenerator.GetBytes(3_000);
        var fileId = (await AddFileThroughTheInterfaceAsync(local, mainContent, cancellationToken: TestContext.CancellationToken)).FileId;

        // Every variant an add stored, with the size of its content. An alias has the size of the data it resolves to, whether the same add stored that
        // data ('a-copy') or it was stored before ('same' of the main file, and 'b' of 'a').
        var stored = new List<(IRepoFile File, long Size)>();

        var a = await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData(aContent).WithVariant("a-copy", VariantPipelines.Alias()), TestContext.CancellationToken);
        a.Select(v => v.VariantId).ShouldBe(["a", "a-copy"]);
        stored.Add((a[0], aContent.Length));
        stored.Add((a[1], aContent.Length));

        var same = await repo.AddVariantAsync(fileId, "same", VariantPipelines.Alias(), TestContext.CancellationToken);
        stored.Add((same.ShouldHaveSingleItem(), mainContent.Length));

        var b = await repo.AddVariantAsync(fileId, "b", "a", VariantPipelines.Alias(), TestContext.CancellationToken);
        stored.Add((b.ShouldHaveSingleItem(), aContent.Length));

        var c = await repo.TryAddVariantAsync(fileId, "c", VariantPipelines.RealData(cContent), TestContext.CancellationToken);
        stored.Add((c.ShouldNotBeNull().ShouldHaveSingleItem(), cContent.Length));

        // 'a' exists, so get-or-add returns it as it is and adds only the variants declared under it, which know their sizes; the one that existed may
        // read its size on demand. 'd-copy' is an alias of the data of 'a', which was stored before.
        var tree = VariantPipelines.RealData([9]).WithVariant("d", VariantPipelines.RealData(dContent)).WithVariant("d-copy", VariantPipelines.Alias());
        var d = await repo.GetOrAddVariantAsync(fileId, "a", tree, TestContext.CancellationToken);
        d.Select(v => v.VariantId).ShouldBe(["a", "d", "d-copy"]);
        stored.Add((d[1], dContent.Length));
        stored.Add((d[2], aContent.Length));

        // Removed from storage behind the repository's back, so that a size known afterwards cannot have been read from storage.
        Group(local, fileId).Delete(recursive: true);

        foreach (var (file, size) in stored)
        {
            var length = file.GetLengthAsync(TestContext.CancellationToken);

            length.IsCompletedSuccessfully.ShouldBeTrue(file.VariantId);
            (await length).ShouldBe(size);
        }
    }

    [TestMethod]
    public async Task GetOrAddVariant_AddsOnce_ThenReturnsTheExistingVariant()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;
        var fileId = (await AddFileThroughTheInterfaceAsync(local, [1], cancellationToken: TestContext.CancellationToken)).FileId;

        var first = await repo.GetOrAddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);
        first.ShouldHaveSingleItem().VariantId.ShouldBe("thumb");
        (await ReadAllAsync(first[0], TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        // The variant exists now, so the different pipeline passed this time does not run and the stored content is returned.
        var second = await repo.GetOrAddVariantAsync(fileId, "thumb", VariantPipelines.RealData([9, 9]), TestContext.CancellationToken);
        second.ShouldHaveSingleItem().VariantId.ShouldBe("thumb");
        (await ReadAllAsync(second[0], TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        // From a source variant: 'small' is an alias of 'thumb' and shares its content.
        var fromSource = await repo.GetOrAddVariantAsync(fileId, "small", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);
        fromSource.ShouldHaveSingleItem().VariantId.ShouldBe("small");
        (await ReadAllAsync(fromSource[0], TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        (await repo.GetGroupAsync(fileId, TestContext.CancellationToken)).VariantFiles.Select(v => v.VariantId).ShouldBe(["small", "thumb"]);
    }

    [TestMethod]
    public async Task ReplaceVariant_StoresTheTreeAgain_LeavesAnAliasOutsideItOnTheOldContent_AndKnowsTheSizes()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;
        var fileId = (await AddFileThroughTheInterfaceAsync(local, [1], cancellationToken: TestContext.CancellationToken)).FileId;

        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);
        await repo.AddVariantAsync(fileId, "copy", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);

        // 'thumb' exists and 'small' does not: both are stored.
        var tree = VariantPipelines.RealData([4, 5]).WithVariant("small", VariantPipelines.Alias());
        var replaced = await repo.ReplaceVariantAsync(fileId, "thumb", tree, TestContext.CancellationToken);

        replaced.Select(v => v.VariantId).ShouldBe(["thumb", "small"]);
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([4, 5]);
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "small", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([4, 5]);

        // 'copy' is outside the tree: it goes on resolving to the old content.
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "copy", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        // A source in the tree is refused.
        await Should.ThrowAsync<ArgumentException>(async () =>
            await repo.ReplaceVariantAsync(fileId, "thumb", "small", tree, TestContext.CancellationToken));

        // The variants it stored know their sizes, without storage.
        Group(local, fileId).Delete(recursive: true);

        foreach (var file in replaced)
        {
            var length = file.GetLengthAsync(TestContext.CancellationToken);

            length.IsCompletedSuccessfully.ShouldBeTrue(file.VariantId);
            (await length).ShouldBe(2);
        }
    }

    [TestMethod]
    public async Task TryAddAddAndDeleteVariants()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;
        var fileId = (await AddFileThroughTheInterfaceAsync(local, [1], cancellationToken: TestContext.CancellationToken)).FileId;

        var a = await repo.TryAddVariantAsync(fileId, "a", VariantPipelines.RealData([1]), TestContext.CancellationToken);
        a.ShouldNotBeNull().ShouldHaveSingleItem().VariantId.ShouldBe("a");

        // TryAdd returns null for an existing variant, and Add throws.
        (await repo.TryAddVariantAsync(fileId, "a", VariantPipelines.RealData([2]), TestContext.CancellationToken)).ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData([2]), TestContext.CancellationToken));

        var b = await repo.TryAddVariantAsync(fileId, "b", "a", VariantPipelines.RealData([3]), TestContext.CancellationToken);
        b.ShouldNotBeNull().ShouldHaveSingleItem().VariantId.ShouldBe("b");

        var c = await repo.AddVariantAsync(fileId, "c", "b", VariantPipelines.Alias(), TestContext.CancellationToken);
        c.ShouldHaveSingleItem().VariantId.ShouldBe("c");
        (await ReadAllAsync(c[0], TestContext.CancellationToken)).ShouldBe([3]);

        // 'c' is an alias of 'b' but is not listed, so it goes on resolving to the content of 'b', and only the listed variants are retired.
        (await repo.DeleteVariantsAsync(fileId, ["a", "b"], TestContext.CancellationToken)).ShouldBe(["a", "b"]);

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken));
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken));
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "c", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([3]);
        (await repo.GetGroupAsync(fileId, TestContext.CancellationToken)).VariantFiles.ShouldHaveSingleItem().VariantId.ShouldBe("c");

        // Retiring again, or retiring a variant that never existed, does nothing.
        (await repo.DeleteVariantsAsync(fileId, ["a", "never"], TestContext.CancellationToken)).ShouldBeEmpty();
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "c", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([3]);
    }
}
