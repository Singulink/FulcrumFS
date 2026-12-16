using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The aliases of variants, through the public class: an alias is always written for a variant whose pipeline leaves its source unchanged, names the
// data file its source resolves to and never another alias, and is fetched as that data file. The aliases of a transactional add are not
// here: they belong to the transactions. In the race of a retirement of a source with an add of an alias of it nothing is promoted (decision 30): an
// alias that the add stored before the retirement goes on resolving to the retired data file, which stays while an alias names it. Its two orders
// are made by hand: a retirement gets to the lock of the source first in practice, so a race from a barrier does not reach the other order.
[PrefixTestClass]
public sealed class FileRepoVariantAliasTests
{
    private const string Add = "add";
    private const string TryAdd = "try add";
    private const string GetOrAdd = "get or add";

    private static readonly IAbsoluteFilePath _sampleFile = DirectoryPath.GetAppBase().CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(Add, false)]
    [DataRow(Add, true)]
    [DataRow(TryAdd, false)]
    [DataRow(TryAdd, true)]
    [DataRow(GetOrAdd, false)]
    [DataRow(GetOrAdd, true)]
    public async Task EveryAdd_StoresAVariantWhosePipelineMakesNoChanges_AsAnAliasOfItsSource_WithNothingSetOnThePipeline(string operation, bool withProcessor)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = (await AddFileAsync(repo, [1, 2, 3], ".bin", cancellationToken: TestContext.CancellationToken)).FileId;

        // A processor that reports no changes, or no processor at all.
        var processor = new NoChangeCountingProcessor();
        var pipeline = withProcessor ? processor.ToPipeline() : new FileProcessingPipeline();

        var added = operation switch
        {
            Add => await repo.AddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken),
            TryAdd => (await repo.TryAddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken)).ShouldNotBeNull(),
            _ => await repo.GetOrAddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken),
        };

        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var thumb = added.ShouldHaveSingleItem();

        processor.InvocationCount.ShouldBe(withProcessor ? 1 : 0);
        Entries(repo, fileId).ShouldBe(["$main.bin", "thumb.$main.bin.alias"]);

        // The result gives the variant by the data file it resolves to, with that file's extension and size.
        (thumb.VariantId, thumb.Path, thumb.Extension).ShouldBe(("thumb", main.Path, ".bin"));
        thumb.Length.ShouldBe(3);
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe([1, 2, 3]);
        repo.Owner.Temp.ReservedCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task TheVariantsOfAVariantThatIsAnAlias_RunAgainstItsUnchangedSource_AndTheirAliasesNameTheDataFileTheyResolveTo()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = (await AddFileAsync(repo, [1, 2, 3], ".bin", cancellationToken: TestContext.CancellationToken)).FileId;

        // 'a' changes nothing. Under it, 'b' makes data of its own from what 'a' resolves to, with 'c' under it that changes nothing, and 'd' changes
        // nothing either, although its pipeline is in the mode that throws for a main file: that mode has no effect on a variant.
        var pipeline = new NoChangeCountingProcessor().ToPipeline()
            .WithVariant("b", new AppendingProcessor([9]).WithVariant("c", VariantPipelines.Alias()))
            .WithVariant("d", new FileProcessingPipeline(new NoChangeCountingProcessor()) { UnchangedMainSourceMode = UnchangedMainSourceMode.Throw });

        var added = await repo.AddVariantAsync(fileId, "a", pipeline, TestContext.CancellationToken);
        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var b = await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken);

        Entries(repo, fileId).ShouldBe(["$main.bin", "a.$main.bin.alias", "b.bin", "c.b.bin.alias", "d.$main.bin.alias"]);
        added.Select(v => (v.VariantId, v.Path)).ShouldBe([("a", main.Path), ("b", b.Path), ("c", b.Path), ("d", main.Path)]);
        (await ReadAllAsync(b, TestContext.CancellationToken)).ShouldBe([1, 2, 3, 9]);
    }

    [TestMethod]
    public async Task TheResultOfAPipelineThatReportsNoChanges_IsNotUsed_NorIsItsExtension()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = (await AddFileAsync(repo, [1, 2, 3], ".bin", cancellationToken: TestContext.CancellationToken)).FileId;

        // The alias names the data file of the source, which a processor can report unchanged under another extension ('.jpeg' as '.jpg'), and the
        // variant under it runs against that file.
        var pipeline = new ExtensionChangingProcessor(".other", hasChanges: false).WithVariant("under", new AppendingProcessor([9]));
        var added = await repo.AddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken);

        Entries(repo, fileId).ShouldBe(["$main.bin", "thumb.$main.bin.alias", "under.bin"]);
        added.Select(v => (v.VariantId, v.Extension)).ShouldBe([("thumb", ".bin"), ("under", ".bin")]);
        (await ReadAllAsync(added[1], TestContext.CancellationToken)).ShouldBe([1, 2, 3, 9]);
        repo.Owner.Temp.ReservedCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task AddVariant_WhoseProcessorThrowsFileSourceUnchangedItself_FailsWithIt_AndStoresNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var fileId = (await AddFileAsync(repo, [1, 2, 3], ".bin", cancellationToken: TestContext.CancellationToken)).FileId;

        // A processor reports no changes through its result. One that throws the exception fails the add, as any failure of a processor does, and is not
        // taken to mean that the variant is an alias: a processor before it in the pipeline may have changed the source.
        var pipeline = new FileProcessingPipeline(new AppendingProcessor([9]), new UnchangedThrowingProcessor());

        await Should.ThrowAsync<FileSourceUnchangedException>(async () =>
            await repo.AddVariantAsync(fileId, "thumb", pipeline, TestContext.CancellationToken));

        Entries(repo, fileId).ShouldBe(["$main.bin"]);
        repo.Owner.Temp.ReservedCount.ShouldBe(0);
    }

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
        var pipeline = processor.ToPipeline();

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
