namespace FulcrumFS;

/// <summary>
/// The members of the transaction types, the sizes of the files a transactional add returns and the completion failure event.
/// See <see cref="FileRepoInterfaceImplementationTestBase"/> for what the tests check.
/// </summary>
[PrefixTestClass]
public sealed class FileRepoInterfaceImplementationTransactionTests : FileRepoInterfaceImplementationTestBase
{
    [TestMethod]
    public async Task Length_OfTheFilesATransactionalAddReturns_IsKnownWithoutTheFileSystem()
    {
        using var repo = CreateRepo();

        // A real variant with an alias of its own ('small'), and an alias of the main file ('same'). Each alias reports the data file it resolves to.
        var pipeline = FileProcessingPipeline.Empty
            .WithVariant("thumb", VariantPipelines.RealData([1, 2, 3]).WithVariant("small", VariantPipelines.Alias()))
            .WithVariant("same", VariantPipelines.Alias());

        RepoFileGroupInfo added;

        await using (var source = File.OpenRead(SampleFile.PathExport))
        {
            await using var txn = await repo.BeginTransactionAsync();
            added = await txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline, TestContext.CancellationToken);
            await txn.CommitAsync(TestContext.CancellationToken);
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

        main.Length.ShouldBe(SampleFile.Length);
        thumb.Length.ShouldBe(3);
        small.Length.ShouldBe(3);
        same.Length.ShouldBe(SampleFile.Length);
    }

    [TestMethod]
    public async Task Transactions_ExplicitMembers_ReturnTheSameObjects()
    {
        using var repo = CreateRepo();
        ILegacyFileRepo repoView = repo;
        var fileId = await AddSampleFileAsync(repo);

        await using (var txn = await repo.BeginTransactionAsync())
        {
            ILegacyFileRepoTransaction txnView = txn;
            txnView.Repository.ShouldBeSameAs(txn.Repository);

            await using var source = File.OpenRead(SampleFile.PathExport);
            var added = await txnView.AddAsync(source, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);
            added.ShouldBeOfType<RepoFileGroupInfo>().MainFile.Path.State.ShouldBe(EntryState.Exists);
        }

        await using (var txn = await repo.BeginStagedTransactionAsync())
        {
            ILegacyFileRepoStagedTransaction txnView = txn;
            txnView.Repository.ShouldBeSameAs(txn.Repository);

            await txnView.DeleteAsync(fileId, TestContext.CancellationToken);
            ILegacyFileRepoStage stage = (await txnView.StageAsync(TestContext.CancellationToken)).ShouldBeOfType<LegacyFileRepoStage>();
            await stage.CommitAsync(TestContext.CancellationToken);
        }

        await using (var txn = await repoView.BeginTransactionAsync())
            txn.ShouldBeOfType<LegacyFileRepoTransaction>().Repository.ShouldBeSameAs(repo);

        await using (var txn = await repoView.BeginStagedTransactionAsync())
            txn.ShouldBeOfType<LegacyFileRepoStagedTransaction>().Repository.ShouldBeSameAs(repo);
    }

    [TestMethod]
    public async Task TransactionCompletionFailed_SubscribedThroughTheInterface_ReceivesWhatTheRepositoryRaises()
    {
        using var repo = CreateRepo();
        ILegacyFileRepo repoView = repo;
        var failures = new List<LegacyRepoTransactionCompletionFailureInfo>();

        RepoTransactionCompletionFailedHandler handler = failure =>
        {
            lock (failures)
                failures.Add(failure);

            return Task.CompletedTask;
        };

        repoView.TransactionCompletionFailed += handler;

        // Commit and rollback report their failures through this method; IFileRepoConformanceTransactionTests provokes a real one. Raising it directly
        // here also shows that removing the handler through the interface takes effect.
        var exception = new IOException("Commit failed.");
        await repo.OnTxnCompletionErrorAsync(RepoTransactionCompletionOperation.Commit, exception);

        var reported = failures.ShouldHaveSingleItem();
        reported.Operation.ShouldBe(RepoTransactionCompletionOperation.Commit);
        reported.Exception.ShouldBeSameAs(exception);

        repoView.TransactionCompletionFailed -= handler;
        await repo.OnTxnCompletionErrorAsync(RepoTransactionCompletionOperation.Rollback, exception);
        failures.ShouldHaveSingleItem();
    }
}
