using System.Security.Cryptography;

namespace FulcrumFS;

/// <summary>
/// The adds, the get-or-add and the deletion of variants, and the sizes of the variants an add stores.
/// See <see cref="IFileRepoConformanceTestBase"/> for what the tests use.
/// </summary>
[PrefixTestClass]
public sealed class IFileRepoConformanceVariantTests : IFileRepoConformanceTestBase
{
    [TestMethod]
    public async Task GetLength_OfTheVariantsAVariantAddStores_IsKnownWithoutStorage()
    {
        var repoDir = NewRepoDir();
        var repo = CreateRepo(repoDir, DeleteMode.DeferredUntilClean);

        try
        {
            byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
            byte[] aContent = RandomNumberGenerator.GetBytes(10_000);
            byte[] cContent = RandomNumberGenerator.GetBytes(5_000);
            byte[] dContent = RandomNumberGenerator.GetBytes(3_000);
            FileId fileId;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                await using (var source = new MemoryStream(mainContent))
                    fileId = (await txn.AddAsync(source, ".bin", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            // Every variant an add stored, with the size of its content. An alias has the size of the data it resolves to, whether the same add stored that
            // data ('a-copy') or it was stored before ('same' of the main file, and 'b' and 'd-copy' of 'a').
            var stored = new List<(IRepoFile File, long Size)>();

            var withCopy = VariantPipelines.RealData(aContent).WithVariant("a-copy", VariantPipelines.Alias());
            var a = await repo.AddVariantAsync(fileId, "a", withCopy, TestContext.CancellationToken);
            a.Select(v => v.VariantId).ShouldBe(["a", "a-copy"]);
            stored.Add((a[0], aContent.Length));
            stored.Add((a[1], aContent.Length));

            var same = await repo.AddVariantAsync(fileId, "same", VariantPipelines.Alias(), TestContext.CancellationToken);
            stored.Add((same.ShouldHaveSingleItem(), mainContent.Length));

            var b = await repo.AddVariantAsync(fileId, "b", "a", VariantPipelines.Alias(), TestContext.CancellationToken);
            stored.Add((b.ShouldHaveSingleItem(), aContent.Length));

            var c = await repo.TryAddVariantAsync(fileId, "c", VariantPipelines.RealData(cContent), TestContext.CancellationToken);
            stored.Add((c.ShouldNotBeNull().ShouldHaveSingleItem(), cContent.Length));

            // 'a' exists, so get-or-add returns it as it is and adds only the variants declared under it. The existing one may read its size on demand.
            var tree = VariantPipelines.RealData([9]).WithVariant("d", VariantPipelines.RealData(dContent)).WithVariant("d-copy", VariantPipelines.Alias());
            var d = await repo.GetOrAddVariantAsync(fileId, "a", tree, TestContext.CancellationToken);
            d.Select(v => v.VariantId).ShouldBe(["a", "d", "d-copy"]);
            stored.Add((d[1], dContent.Length));
            stored.Add((d[2], aContent.Length));

            RemoveFromStorage(repoDir, fileId);

            foreach (var (file, size) in stored)
                await ShouldKnowTheSizeAsync(file, size);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task GetOrAddVariant_AddsOnce_ThenReturnsTheExistingVariant()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            var fileId = await AddSampleFileAsync(repo);

            var first = await repo.GetOrAddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);
            first.ShouldHaveSingleItem().VariantId.ShouldBe("thumb");
            (await ReadAllAsync(first[0])).ShouldBe([1, 2, 3]);

            // The variant exists now, so the different pipeline passed this time does not run and the stored content is returned.
            var second = await repo.GetOrAddVariantAsync(fileId, "thumb", VariantPipelines.RealData([9, 9]), TestContext.CancellationToken);
            second.ShouldHaveSingleItem().VariantId.ShouldBe("thumb");
            (await ReadAllAsync(second[0])).ShouldBe([1, 2, 3]);

            // From a source variant: 'small' is an alias of 'thumb' and shares its content.
            var fromSource = await repo.GetOrAddVariantAsync(fileId, "small", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);
            fromSource.ShouldHaveSingleItem().VariantId.ShouldBe("small");
            (await ReadAllAsync(fromSource[0])).ShouldBe([1, 2, 3]);

            (await repo.GetGroupAsync(fileId)).VariantFiles.Select(v => v.VariantId).ShouldBe(["small", "thumb"], ignoreOrder: true);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task TryAddAddAndDeleteVariants()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            var fileId = await AddSampleFileAsync(repo);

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
            (await ReadAllAsync(c[0])).ShouldBe([3]);

            // 'c' depends on 'b' but is not listed, so it survives the retirement of 'b' with its content, and only the listed variants are retired.
            (await repo.DeleteVariantsAsync(fileId, "a", "b")).ShouldBe(["a", "b"]);

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "a"));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "b"));
            (await ReadAllAsync(await repo.GetVariantAsync(fileId, "c"))).ShouldBe([3]);
            (await repo.GetGroupAsync(fileId)).VariantFiles.ShouldHaveSingleItem().VariantId.ShouldBe("c");

            // Retiring again, or retiring a variant that never existed, does nothing.
            (await repo.DeleteVariantsAsync(fileId, "a", "never")).ShouldBeEmpty();
            (await ReadAllAsync(await repo.GetVariantAsync(fileId, "c"))).ShouldBe([3]);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }
}
