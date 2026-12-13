using System.Security.Cryptography;
using static FulcrumFS.FileRepoTransactionTestHarness;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// What IFileRepo promises of its transactions, through the interface, for the version 3 FileRepo: the counterpart of the version 2
// IFileRepoConformanceTransactionTests. The adds and deletions and when they take effect, the rollback and the dispose, the stage, a deletion of a
// file that another transaction is adding, a housekeeping run while a transaction is open, the resolution of what a lost transaction left, and the
// options the instance reflects. The public reads of the instance are not there yet (slices A4.7 and A4.8), so a file's presence is read from its
// group on disk.
//
// The version 2 cases that changed: a transaction that is disposed with neither a commit nor a rollback is rolled back, since one that was never
// staged has no database commit that can have happened (version 2 left its files indeterminate); only a staged transaction leaves indeterminate files,
// adds and deletions alike, which a run then resolves. A deletion of a file that another transaction is adding is never refused: it is recorded,
// and carried out once the add is over, whatever the add came to. A cancelled commit is tested by FileRepoTransactionCommitTests, and the
// completion-failed event by it and by FileRepoTransactionInterfaceTests.
[PrefixTestClass]
public sealed class FileRepoTransactionConformanceTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task GetLength_OfTheFilesAnAddReturns_IsKnownWithoutStorage()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo view = repo;
        byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
        byte[] thumbContent = RandomNumberGenerator.GetBytes(10_000);
        var source = owners.Root.CombineFile("source.bin", PathOptions.None);

        File.WriteAllBytes(source.PathExport, mainContent);

        // A declared variant with an alias of its own ('small'), and an alias of the main file ('same').
        var pipeline = FileProcessingPipeline.Empty
            .WithVariant("thumb", VariantPipelines.RealData(thumbContent).WithVariant("small", VariantPipelines.Alias()))
            .WithVariant("same", VariantPipelines.Alias());

        IRepoFileGroup added;
        IRepoFileGroup addedFromFile;

        await using (var transaction = await view.BeginTransactionAsync())
        {
            await using (var stream = new MemoryStream(mainContent))
                added = await transaction.AddAsync(stream, ".bin", leaveOpen: true, pipeline, TestContext.CancellationToken);

            await using (var stream = new FileStream(source.PathExport, FileMode.Open, FileAccess.Read))
                addedFromFile = await transaction.AddAsync(stream, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);

            await transaction.CommitAsync(_ => Task.CompletedTask, TestContext.CancellationToken);
        }

        added.VariantFiles.Select(v => v.VariantId).ShouldBe(["thumb", "small", "same"]);
        addedFromFile.VariantFiles.ShouldBeEmpty();

        repo.Owner.Layout.GetGroupDirectory(added.FileId.Guid).Delete(recursive: true);
        repo.Owner.Layout.GetGroupDirectory(addedFromFile.FileId.Guid).Delete(recursive: true);

        await ShouldKnowTheSizeAsync(added.MainFile, mainContent.Length);
        await ShouldKnowTheSizeAsync(added.VariantFiles[0], thumbContent.Length);
        await ShouldKnowTheSizeAsync(added.VariantFiles[1], thumbContent.Length);
        await ShouldKnowTheSizeAsync(added.VariantFiles[2], mainContent.Length);
        await ShouldKnowTheSizeAsync(addedFromFile.MainFile, mainContent.Length);
    }

    [TestMethod]
    public async Task DeleteAndTryDelete_TakeEffectOnCommit_AndOfAFileThatIsGone_ThrowOrReturnFalse()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit);
        IFileRepo view = repo;
        var first = await CommittedFileAsync(view);
        var second = await CommittedFileAsync(view);

        await using (var transaction = await view.BeginTransactionAsync())
        {
            await transaction.DeleteAsync(first, TestContext.CancellationToken);
            (await transaction.TryDeleteAsync(second, TestContext.CancellationToken)).ShouldBeTrue();

            // Nothing is deleted before the transaction commits.
            (FileRepoTestHarness.HasGroup(repo, first), FileRepoTestHarness.HasGroup(repo, second)).ShouldBe((true, true));

            await transaction.CommitAsync(_ => Task.CompletedTask, TestContext.CancellationToken);
        }

        (FileRepoTestHarness.HasGroup(repo, first), FileRepoTestHarness.HasGroup(repo, second)).ShouldBe((false, false));

        // A deletion again of what is gone is harmless with TryDeleteAsync, and throws with DeleteAsync.
        await using (var transaction = await view.BeginTransactionAsync())
        {
            (await transaction.TryDeleteAsync(first, TestContext.CancellationToken)).ShouldBeFalse();
            await Should.ThrowAsync<RepoFileNotFoundException>(() => transaction.DeleteAsync(second, TestContext.CancellationToken));
            await Should.ThrowAsync<RepoFileNotFoundException>(() => transaction.DeleteAsync(FileId.CreateSequential(), TestContext.CancellationToken));

            await transaction.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Delete_OfAFileTheSameTransactionAdded_DiscardsTheAddAtOnce()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo view = repo;

        await using var transaction = await view.BeginTransactionAsync();
        var file = await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);

        await transaction.DeleteAsync(file, TestContext.CancellationToken);
        FileRepoTestHarness.HasGroup(repo, file).ShouldBeFalse();

        await transaction.CommitAsync(_ => Task.CompletedTask, TestContext.CancellationToken);
        FileRepoTestHarness.HasGroup(repo, file).ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RollbackOrDispose_WithoutACommit_DiscardsTheAdds_AndKeepsTheDeletedFiles_AndNothingIsLeftForARun(bool dispose)
    {
        var owners = new RepoOwnerTestHarness();
        var resolver = new TestFileResolver { Answer = _ => IndeterminateResolution.Delete };
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
        IFileRepo view = repo;
        var existing = await CommittedFileAsync(view);
        FileId added;

        await using (var transaction = await view.BeginTransactionAsync())
        {
            added = await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);
            await transaction.DeleteAsync(existing, TestContext.CancellationToken);

            // The rollback discards the add at once; it does not wait for the dispose. A dispose with neither rolls the transaction back as well:
            // it was never staged, so no database commit can have happened.
            if (!dispose)
            {
                await transaction.RollbackAsync(TestContext.CancellationToken);
                FileRepoTestHarness.HasGroup(repo, added).ShouldBeFalse();
            }
        }

        (FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, existing)).ShouldBe((false, true));

        await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        resolver.Asked.ShouldBeEmpty();
        FileRepoTestHarness.HasGroup(repo, existing).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AStagedTransactionThatIsDisposed_LeavesItsAddsAndDeletionsIndeterminate_ForARunToResolve(bool databaseCommitted)
    {
        var owners = new RepoOwnerTestHarness();
        var resolver = new TestFileResolver();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
        IFileRepo view = repo;
        var deleted = await CommittedFileAsync(view);
        FileId added;

        // The database commit threw, and the application cannot say whether it happened.
        await using (var transaction = await view.BeginTransactionAsync())
        {
            added = await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);
            await transaction.DeleteAsync(deleted, TestContext.CancellationToken);

            await Should.ThrowAsync<DatabaseFailure>(() => transaction.CommitAsync(_ => throw new DatabaseFailure(), TestContext.CancellationToken));
        }

        // Both files are kept until the resolver says what the database holds.
        (FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, deleted)).ShouldBe((true, true));

        // A run asks about lost files once they are older than the longest database commit. The database holds the add and not the deleted file
        // if the commit happened, and the reverse if it did not.
        resolver.Answer = guid => (guid == added.Guid) == databaseCommitted ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;

        await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        resolver.Asked.ShouldBeEmpty();

        owners.Time.Advance(repo.Options.MaxDatabaseCommitTime + TimeSpan.FromSeconds(1));
        await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        resolver.Asked.Order().ShouldBe(new[] { added.Guid, deleted.Guid }.Order());
        (FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, deleted)).ShouldBe((databaseCommitted, !databaseCommitted));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stage_ThroughTheInterface_CommitsOrRollsBackTheAddsAndTheDeletions(bool commit)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit);
        IFileRepo view = repo;
        var deleted = await CommittedFileAsync(view);
        FileId added;

        await using (var transaction = await view.BeginTransactionAsync())
        {
            added = await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);
            await transaction.DeleteAsync(deleted, TestContext.CancellationToken);

            IFileRepoStage stage = await transaction.StageAsync(TestContext.CancellationToken);

            // Nothing more can be deleted once the transaction is staged.
            await Should.ThrowAsync<InvalidOperationException>(() => transaction.DeleteAsync(FileId.CreateSequential(), TestContext.CancellationToken));

            if (commit)
                await stage.CommitAsync();
            else
                await stage.RollbackAsync(TestContext.CancellationToken);
        }

        (FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, deleted)).ShouldBe((commit, !commit));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Delete_OfAFileAnotherTransactionIsAdding_TakesEffect_WhateverTheAddDoesAfterwards(bool staged, bool addCommits)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit);
        IFileRepo view = repo;

        await using var adding = await view.BeginTransactionAsync();
        var file = await AddAsync(adding, cancellationToken: TestContext.CancellationToken);

        // The add has returned, so the application may have committed a row for the file that another of its transactions now deletes. The deletion
        // is recorded, and the commit never throws for it.
        await using (var deleting = await view.BeginTransactionAsync())
        {
            await deleting.DeleteAsync(file, TestContext.CancellationToken);

            if (staged)
                await (await deleting.StageAsync(TestContext.CancellationToken)).CommitAsync();
            else
                await deleting.CommitAsync(_ => Task.CompletedTask, TestContext.CancellationToken);
        }

        // The adding transaction finishes afterwards, without an error either way.
        if (addCommits)
            await adding.CommitAsync(_ => Task.CompletedTask, TestContext.CancellationToken);
        else
            await adding.RollbackAsync(TestContext.CancellationToken);

        // The deletion stands whatever the add did: the commit could not remove a file that was being added, and a run does.
        await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        FileRepoTestHarness.HasGroup(repo, file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task HousekeepingRun_WhileATransactionIsOpen_LeavesItsFilesAlone()
    {
        var owners = new RepoOwnerTestHarness();
        var resolver = new TestFileResolver { Answer = _ => IndeterminateResolution.Delete };
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
        IFileRepo view = repo;
        var existing = await CommittedFileAsync(view);
        FileId added;

        await using (var transaction = await view.BeginTransactionAsync())
        {
            added = await AddAsync(transaction, cancellationToken: TestContext.CancellationToken);
            await transaction.DeleteAsync(existing, TestContext.CancellationToken);

            // The resolver would have every file it is asked about deleted, but it is not asked about the files of a transaction that can still
            // commit or roll back.
            await repo.RunHousekeepingAsync(TestContext.CancellationToken);

            resolver.Asked.ShouldBeEmpty();
            (FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, existing)).ShouldBe((true, true));

            await transaction.CommitAsync(_ => Task.CompletedTask, TestContext.CancellationToken);
        }

        (FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, existing)).ShouldBe((true, false));
    }

    [TestMethod]
    [DataRow(FileIdMode.Secure)]
    [DataRow(FileIdMode.Sequential)]
    public async Task FileIdMode_ReflectsTheOptions_AndTheIdsOfTheAddsFollowIt(FileIdMode fileIdMode)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.FileIdMode = fileIdMode);
        IFileRepo view = repo;

        view.FileIdMode.ShouldBe(fileIdMode);

        var fileId = await CommittedFileAsync(view);
        fileId.Guid.Version.ShouldBe(fileIdMode is FileIdMode.Sequential ? 7 : 4);
    }

    private async Task ShouldKnowTheSizeAsync(IRepoFile file, long size)
    {
        var length = file.GetLengthAsync(TestContext.CancellationToken);
        length.IsCompletedSuccessfully.ShouldBeTrue();
        (await length).ShouldBe(size);
    }
}
