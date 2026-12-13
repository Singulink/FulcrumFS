using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The cases of the version 2 VariantAliasTests that still apply, for format version 3 through the public class: an alias is written for a variant
// whose pipeline leaves its source unchanged and asks for one, names the data file its source resolves to and never another alias, and is fetched as
// that data file. The aliases of a transactional add are not here: they belong to the transactions. The race of a retirement of a source with an add
// of an alias of it ends differently, since nothing is promoted (decision 30): an alias that the add stored before the retirement goes on resolving
// to the retired data file, which stays while an alias names it. Its two orders are made by hand: a retirement gets to the lock of the source first
// in practice, so a race from a barrier does not reach the other order.
[PrefixTestClass]
public sealed class FileRepoVariantAliasTests
{
    private static readonly IAbsoluteFilePath _sampleFile = DirectoryPath.GetAppBase().CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task AddVariant_WhosePipelineLeavesTheSourceUnchanged_WritesAnAliasOfTheMainFile_AndReturnsTheMainFile()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        var added = await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);
        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);

        added.ShouldHaveSingleItem().ShouldSatisfyAllConditions(a => a.VariantId.ShouldBe("thumb"), a => a.Path.ShouldBe(main.Path));
        (await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken)).Path.ShouldBe(main.Path);
        Entries(repo, fileId).ShouldBe(["$main.jpg", $"thumb.{FileRepoPaths.MainFileName}.jpg{FileRepoPaths.AliasMarkerExtension}"]);
    }

    [TestMethod]
    public async Task GetOrAddVariant_OfAnAliasThatExists_ReturnsIt_WithoutRunningItsPipelineAgain()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);
        var processor = new NoChangeCountingProcessor();
        var pipeline = processor.ToPipeline(aliasWhenVariantSourceUnchanged: true);

        (await repo.GetOrAddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken)).ShouldHaveSingleItem().VariantId.ShouldBe("thumb");
        processor.InvocationCount.ShouldBe(1);

        var second = await repo.GetOrAddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken);

        processor.InvocationCount.ShouldBe(1);
        second.ShouldHaveSingleItem().Path.ShouldBe((await repo.GetAsync(fileId, TestContext.CancellationToken)).Path);
    }

    [TestMethod]
    public async Task AnAliasOfAnAlias_NamesTheDataFileItsSourceResolvesTo()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        // 'a' has data of its own, 'b' is an alias of 'a', and 'c' an alias of 'b'.
        var pipeline = VariantPipelines.RealData().WithVariant("b", VariantPipelines.Alias().WithVariant("c", VariantPipelines.Alias()));

        var added = await repo.AddVariantAsync(fileId, "a", pipeline, TestContext.CancellationToken);
        var a = await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken);

        added.Select(v => (v.VariantId, v.Path)).ShouldBe([("a", a.Path), ("b", a.Path), ("c", a.Path)]);
        (await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken)).Path.ShouldBe(a.Path);
        (await repo.GetVariantAsync(fileId, "c", TestContext.CancellationToken)).Path.ShouldBe(a.Path);
        Entries(repo, fileId).ShouldBe(["$main.jpg", "a.jpg", "b.a.jpg.alias", "c.a.jpg.alias"]);
    }

    [TestMethod]
    public async Task GetGroup_ListsTheAliasesAlongsideTheVariantsWithDataOfTheirOwn_ByTheDataFileTheyResolveTo()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData().WithVariant("b", VariantPipelines.Alias()), TestContext.CancellationToken);

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);

        group.MainFile.VariantId.ShouldBeNull();
        group.VariantFiles.Select(v => (v.VariantId, v.Path.Name)).ShouldBe([("a", "a.jpg"), ("b", "a.jpg")]);
        group.DanglingAliases.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AddVariant_OfAnAliasThatExists_Throws_AndTryAddVariant_ReturnsNull()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);

        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.Alias(), TestContext.CancellationToken));
        (await repo.TryAddVariantAsync(fileId, "thumb", VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldBeNull();
    }

    [TestMethod]
    public async Task AddVariant_FromASourceThatExists_StoresDataOfItsOwn_OrAnAliasOfTheSource()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        // The source that exists is not a collision.
        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData([7, 8, 9]), TestContext.CancellationToken);

        var b = (await repo.AddVariantAsync(fileId, "b", "a", VariantPipelines.RealData([4, 5, 6]), TestContext.CancellationToken)).ShouldHaveSingleItem();
        var c = (await repo.AddVariantAsync(fileId, "c", "a", VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldHaveSingleItem();
        var d = (await repo.TryAddVariantAsync(fileId, "d", "a", VariantPipelines.Alias(), TestContext.CancellationToken)).ShouldNotBeNull()
            .ShouldHaveSingleItem();

        (b.VariantId, b.Path.Name).ShouldBe(("b", "b.jpg"));
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([4, 5, 6]);

        foreach (var alias in new[] { c, d })
        {
            alias.Path.Name.ShouldBe("a.jpg");
            (await ReadAllAsync(await repo.GetVariantAsync(fileId, alias.VariantId!, TestContext.CancellationToken), TestContext.CancellationToken))
                .ShouldBe([7, 8, 9]);
        }

        Entries(repo, fileId).ShouldBe(["$main.jpg", "a.jpg", "b.jpg", "c.a.jpg.alias", "d.a.jpg.alias"]);
    }

    [TestMethod]
    public async Task AddVariant_FromASourceThatIsNotThere_IsNotFound()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        await Should.ThrowAsync<RepoFileNotFoundException>(async () =>
            await repo.AddVariantAsync(fileId, "b", "missing", VariantPipelines.Alias(), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task AddVariant_OfAVariantThatExists_FromASourceThatExists_Throws()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        // The variant that the add creates collides, although its source is fine.
        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData([7, 8, 9]), TestContext.CancellationToken);
        await repo.AddVariantAsync(fileId, "b", "a", VariantPipelines.Alias(), TestContext.CancellationToken);

        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await repo.AddVariantAsync(fileId, "b", "a", VariantPipelines.Alias(), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task AnAliasWhoseDataFileIsRemovedByHand_IsADanglingAlias_ToTheFetchOfTheVariantAndOfTheGroup()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = await AddSampleFileAsync(repo);

        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData().WithVariant("b", VariantPipelines.Alias()), TestContext.CancellationToken);

        // The data file of 'a' is removed behind the repository's back, with no delete marker.
        (await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken)).Path.Delete();

        var ex = await Should.ThrowAsync<DanglingAliasException>(async () => await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken));
        (ex.FileId, ex.VariantId, ex.SourceVariantId, ex.SourceExtension).ShouldBe((fileId, "b", "a", ".jpg"));

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        group.VariantFiles.ShouldBeEmpty();

        var dangling = group.DanglingAliases.ShouldHaveSingleItem();
        (dangling.VariantId, dangling.SourceVariantId, dangling.SourceExtension).ShouldBe(("b", "a", ".jpg"));
    }

    [TestMethod]
    public async Task AGetOrAddOfAnAliasOfASource_ThatARetirementOfTheSourceFinds_IsNotAdded()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);

        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData([7, 8, 9]), TestContext.CancellationToken);
        (await repo.DeleteVariantsAsync(fileId, ["a"], TestContext.CancellationToken)).ShouldBe(["a"]);

        (await Should.ThrowAsync<RepoFileNotFoundException>(async () =>
            await repo.GetOrAddVariantAsync(fileId, "c", "a", VariantPipelines.Alias(), TestContext.CancellationToken)))
            .ShouldBeOfType<RepoFileNotFoundException>();

        Entries(repo, fileId).ShouldBe(["$main.txt"]);
    }

    [TestMethod]
    public async Task ARetirementOfASource_WhileAGetOrAddOfAnAliasOfItHoldsItsLock_WaitsForTheAdd_AndTheAliasResolvesToTheRetiredData()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = CreateFile(repo);
        var steps = new List<RepoVariantStep>();
        var gate = new RepoOwnerTestHarness.Gate();

        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData([7, 8, 9]), TestContext.CancellationToken);

        // The add is held once its pipelines have run, under the locks of 'c' and of its source 'a'. The version 2 test raced the two from a barrier;
        // in version 3 a retirement gets to the lock of 'a' first in practice, so the order in which the add holds it is made here.
        repo.Variants.StepHook = (step, _) =>
        {
            lock (steps)
                steps.Add(step);

            if (step is RepoVariantStep.AddPipelinesCompleted)
                gate.Enter();
        };

        var adding = Task.Run(async () => await repo.GetOrAddVariantAsync(fileId, "c", "a", VariantPipelines.Alias(), TestContext.CancellationToken),
            TestContext.CancellationToken);

        gate.WaitUntilReached();

        var retiring = Task.Run(async () => await repo.DeleteVariantsAsync(fileId, ["a"], TestContext.CancellationToken), TestContext.CancellationToken);

        // A retirement that did not wait for the lock of 'a' would be done by now, or well on its way.
        await Task.Delay(200, TestContext.CancellationToken);
        gate.Open();

        (await adding).ShouldHaveSingleItem().Path.Name.ShouldBe("a.txt");
        (await retiring).ShouldBe(["a"]);

        steps.IndexOf(RepoVariantStep.AddMovedIn).ShouldBeLessThan(steps.IndexOf(RepoVariantStep.RetirementFileLocked));
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "a", TestContext.CancellationToken));

        var c = await repo.GetVariantAsync(fileId, "c", TestContext.CancellationToken);
        c.Path.Name.ShouldBe("a.txt");
        (await ReadAllAsync(c, TestContext.CancellationToken)).ShouldBe([7, 8, 9]);
    }

    private async Task<FileId> AddSampleFileAsync(FileRepo repo)
    {
        byte[] content = await File.ReadAllBytesAsync(_sampleFile.PathExport, TestContext.CancellationToken);
        return (await AddFileAsync(repo, content, ".jpg", cancellationToken: TestContext.CancellationToken)).FileId;
    }
}
