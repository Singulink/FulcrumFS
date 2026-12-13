using static FulcrumFS.FileRepoTransactionTestHarness;

namespace FulcrumFS;

// The public transaction types of the version 3 FileRepo as implementations of the interfaces: the counterpart of the version 2
// FileRepoInterfaceImplementationTransactionTests. The explicit members return the same objects as the members of the classes, the sizes of the files
// an add returns are known without the file system, and the completion-failed event subscribed through the interface receives a real failure.
[PrefixTestClass]
public sealed class FileRepoTransactionInterfaceTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Length_OfTheFilesAnAddReturns_IsKnownWithoutTheFileSystem()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        byte[] content = [1, 2, 3, 4, 5, 6, 7, 8];

        // A real variant with an alias of its own ('small'), and an alias of the main file ('same'). Each alias reports the data file it resolves to.
        var pipeline = FileProcessingPipeline.Empty
            .WithVariant("thumb", VariantPipelines.RealData([1, 2, 3]).WithVariant("small", VariantPipelines.Alias()))
            .WithVariant("same", VariantPipelines.Alias());

        RepoFileGroupInfo added;

        await using (var transaction = await repo.BeginTransactionAsync())
        {
            added = await transaction.AddAsync(new MemoryStream(content), ".bin", leaveOpen: false, pipeline, TestContext.CancellationToken);
            await transaction.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }

        var main = added.MainFile;
        var (thumb, small, same) = (added.VariantFiles[0], added.VariantFiles[1], added.VariantFiles[2]);

        added.VariantFiles.Select(v => v.VariantId).ShouldBe(["thumb", "small", "same"]);
        small.Path.ShouldBe(thumb.Path);
        same.Path.ShouldBe(main.Path);

        main.Path.Delete();
        thumb.Path.Delete();

        // The add took the sizes from the files it stored, so the instances answer although the file system no longer has the files.
        Should.Throw<Exception>(() => main.Path.Length).ShouldBeAssignableTo<IOException>();
        Should.Throw<Exception>(() => thumb.Path.Length).ShouldBeAssignableTo<IOException>();

        (main.Length, thumb.Length, small.Length, same.Length).ShouldBe((content.Length, 3, 3, content.Length));
    }

    [TestMethod]
    public async Task ExplicitMembers_ReturnTheSameObjects_AsTheMembersOfTheClasses()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repoView = repo;
        var source = owners.Root.CombineFile("source.txt", PathOptions.None);

        File.WriteAllText(source.PathExport, "content");

        await using (var transaction = await repoView.BeginTransactionAsync())
        {
            var typed = transaction.ShouldBeOfType<FileRepoTransaction>();
            (transaction.Repository, typed.Repository).ShouldBe((repo, repo));

            // Both adds return the group of the class.
            var fromStream = await transaction.AddAsync(new MemoryStream([1]), ".bin", leaveOpen: false, FileProcessingPipeline.Empty, TestContext.CancellationToken);
            fromStream.ShouldBeOfType<RepoFileGroupInfo>().MainFile.Path.State.ShouldBe(EntryState.Exists);

            await using (var file = new FileStream(source.PathExport, FileMode.Open, FileAccess.Read))
            {
                var fromFile = await transaction.AddAsync(file, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);
                fromFile.ShouldBeOfType<RepoFileGroupInfo>().MainFile.Extension.ShouldBe(".txt");
            }

            // The stage of the interface is the stage of the class, the same one for the same staging.
            var stage = await transaction.StageAsync(TestContext.CancellationToken);
            stage.ShouldBeOfType<FileRepoStage>().ShouldBeSameAs(await typed.StageAsync(TestContext.CancellationToken));

            await stage.CommitAsync();
        }
    }

    [TestMethod]
    public async Task TransactionCompletionFailed_SubscribedThroughTheInterface_ReceivesARealFailure_AndRemovingItThroughTheInterfaceTakesEffect()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        IFileRepo repoView = repo;
        var raised = new List<(IFileRepo Sender, RepoTransactionCompletionFailureInfo Info)>();

        void Handler(IFileRepo sender, RepoTransactionCompletionFailureInfo info) => raised.Add((sender, info));

        repoView.TransactionCompletionFailed += Handler;
        await CommitWhoseCompletionFailsAsync();

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        info.Exception.ShouldNotBeNull();

        repoView.TransactionCompletionFailed -= Handler;
        await CommitWhoseCompletionFailsAsync();

        raised.Count.ShouldBe(1);

        // The session ends while the database commit runs, and the late commit's take fails for the whole access wait.
        async Task CommitWhoseCompletionFailsAsync()
        {
            await using var transaction = await repoView.BeginTransactionAsync();
            await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);

            IDisposable? away = null;

            await transaction.CommitAsync(_ =>
            {
                EndSession(repo);
                away = FailTakes(repo);
                return Task.CompletedTask;
            });

            away!.Dispose();
        }
    }
}
