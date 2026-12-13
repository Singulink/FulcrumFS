using System.Security.Cryptography;

namespace FulcrumFS;

/// <summary>
/// The transactions, ordinary and staged: adds, deletions, commits, rollbacks, disposal without either, cancellation, the cleanup
/// pass while a transaction is open, the options they reflect, and the completion failure event.
/// See <see cref="IFileRepoConformanceTestBase"/> for what the tests use.
/// </summary>
[PrefixTestClass]
public sealed class IFileRepoConformanceTransactionTests : IFileRepoConformanceTestBase
{
    [TestMethod]
    public async Task GetLength_OfTheFilesATransactionalAddReturns_IsKnownWithoutStorage()
    {
        var repoDir = NewRepoDir();
        var repo = CreateRepo(repoDir, DeleteMode.DeferredUntilClean);

        try
        {
            byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
            byte[] thumbContent = RandomNumberGenerator.GetBytes(10_000);

            // A declared variant with an alias of its own ('small'), and an alias of the main file ('same').
            var pipeline = FileProcessingPipeline.Empty
                .WithVariant("thumb", VariantPipelines.RealData(thumbContent).WithVariant("small", VariantPipelines.Alias()))
                .WithVariant("same", VariantPipelines.Alias());

            IRepoFileGroup added;
            IRepoFileGroup addedStaged;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                await using (var source = new MemoryStream(mainContent))
                    added = await txn.AddAsync(source, ".bin", leaveOpen: true, pipeline, TestContext.CancellationToken);

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            await using (var txn = await repo.BeginStagedTransactionAsync())
            {
                await using (var source = File.OpenRead(SampleFile.PathExport))
                    addedStaged = await txn.AddAsync(source, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);

                await txn.StageAndCommitAsync(TestContext.CancellationToken);
            }

            added.VariantFiles.Select(v => v.VariantId).ShouldBe(["thumb", "small", "same"]);
            addedStaged.VariantFiles.ShouldBeEmpty();

            RemoveFromStorage(repoDir, added.FileId);
            RemoveFromStorage(repoDir, addedStaged.FileId);

            await ShouldKnowTheSizeAsync(added.MainFile, mainContent.Length);
            await ShouldKnowTheSizeAsync(added.VariantFiles[0], thumbContent.Length);
            await ShouldKnowTheSizeAsync(added.VariantFiles[1], thumbContent.Length);
            await ShouldKnowTheSizeAsync(added.VariantFiles[2], mainContent.Length);
            await ShouldKnowTheSizeAsync(addedStaged.MainFile, SampleFile.Length);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task Transaction_DeleteAndTryDelete_TakeEffectOnCommit()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate);

        try
        {
            var kept = await AddSampleFileAsync(repo);
            var deleted = await AddSampleFileAsync(repo);
            var tryDeleted = await AddSampleFileAsync(repo);
            var missing = FileId.CreateSecure();

            await using (var txn = await repo.BeginTransactionAsync())
            {
                await txn.DeleteAsync(deleted, TestContext.CancellationToken);
                (await txn.TryDeleteAsync(tryDeleted, TestContext.CancellationToken)).ShouldBeTrue();
                (await txn.TryDeleteAsync(missing, TestContext.CancellationToken)).ShouldBeFalse();
                await Should.ThrowAsync<RepoFileNotFoundException>(() => txn.DeleteAsync(missing, TestContext.CancellationToken));

                // Nothing is deleted before the transaction commits.
                (await repo.GetAsync(deleted)).FileId.ShouldBe(deleted);

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(deleted));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(tryDeleted));
            (await repo.GetAsync(kept)).FileId.ShouldBe(kept);

            // Replaying a deletion that already happened is harmless with TryDeleteAsync and throws with DeleteAsync.
            await using (var txn = await repo.BeginTransactionAsync())
            {
                (await txn.TryDeleteAsync(deleted, TestContext.CancellationToken)).ShouldBeFalse();
                await Should.ThrowAsync<RepoFileNotFoundException>(() => txn.DeleteAsync(tryDeleted, TestContext.CancellationToken));
                await txn.CommitAsync(TestContext.CancellationToken);
            }
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task Transaction_Rollback_DiscardsAddsAndKeepsDeletedFiles_AndDisposalAfterwardsDoesNothing()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate);

        try
        {
            var existing = await AddSampleFileAsync(repo);
            FileId rolledBack;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                rolledBack = await AddSampleFileAsync(txn);
                await txn.DeleteAsync(existing, TestContext.CancellationToken);
                await txn.RollbackAsync(TestContext.CancellationToken);

                // The rollback discards the add at once; it does not wait for the disposal.
                await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(rolledBack));
            }

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(rolledBack));
            (await repo.GetAsync(existing)).FileId.ShouldBe(existing);

            // Nothing is left for a cleanup pass to resolve.
            var entry = (await EnumerateAsync(repo)).ShouldHaveSingleItem();
            entry.FileId.ShouldBe(existing);
            entry.IsIndeterminate.ShouldBeFalse();
            entry.IsPendingDeletion.ShouldBeFalse();
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(DeleteMode.Immediate, RepoFormatVersion.Version1)]
    [DataRow(DeleteMode.Immediate, RepoFormatVersion.Version2)]
    [DataRow(DeleteMode.DeferredUntilClean, RepoFormatVersion.Version1)]
    [DataRow(DeleteMode.DeferredUntilClean, RepoFormatVersion.Version2)]
    [DataRow(DeleteMode.DeferredFilesOnly, RepoFormatVersion.Version1)]
    [DataRow(DeleteMode.DeferredFilesOnly, RepoFormatVersion.Version2)]
    public async Task Transaction_DisposedWithoutCommitOrRollback_LeavesItsFilesIndeterminate_ForACleanupPassToResolve(
        DeleteMode deleteMode, RepoFormatVersion formatVersion)
    {
        var repo = CreateRepo(NewRepoDir(), deleteMode, formatVersion: formatVersion);

        try
        {
            var kept = await AddSampleFileAsync(repo);
            var deleted = await AddSampleFileAsync(repo);
            FileId added;
            FileId discarded;

            // The transaction is disposed without a commit, as when an exception skips the commit, and without a rollback. It cannot know whether the
            // application's database committed, so it rolls nothing back.
            await using (var txn = await repo.BeginTransactionAsync())
            {
                added = await AddSampleFileAsync(txn);
                discarded = await AddSampleFileAsync(txn);
                await txn.DeleteAsync(kept, TestContext.CancellationToken);
                await txn.DeleteAsync(deleted, TestContext.CancellationToken);
            }

            FileId[] all = [kept, deleted, added, discarded];

            // Every file is readable, and reported as indeterminate.
            foreach (var fileId in all)
                (await ReadAllAsync(await repo.GetAsync(fileId))).ShouldBe(File.ReadAllBytes(SampleFile.PathExport));

            var entries = await EnumerateAsync(repo);
            entries.Select(e => e.FileId).ShouldBe(all, ignoreOrder: true);
            entries.ShouldAllBe(e => e.IsIndeterminate && !e.IsPendingDeletion);

            // A cleanup pass without a resolution callback leaves them as they are.
            await repo.CleanAsync(TimeSpan.Zero, TestContext.CancellationToken);

            entries = await EnumerateAsync(repo);
            entries.Select(e => e.FileId).ShouldBe(all, ignoreOrder: true);
            entries.ShouldAllBe(e => e.IsIndeterminate && !e.IsPendingDeletion);

            // A pass with one asks about each of them, keeps the files the callback keeps and deletes the others, whether the transaction had added the
            // file or deleted it.
            var asked = new List<FileId>();

            await repo.CleanAsync(
                TimeSpan.Zero,
                id =>
                {
                    asked.Add(id);
                    return id == kept || id == added ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
                },
                TestContext.CancellationToken);

            asked.ShouldBe(all, ignoreOrder: true);

            (await repo.GetAsync(kept)).FileId.ShouldBe(kept);
            (await ReadAllAsync(await repo.GetAsync(added))).ShouldBe(File.ReadAllBytes(SampleFile.PathExport));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(deleted));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(discarded));

            // The files that were kept are committed files like any other.
            entries = await EnumerateAsync(repo);
            entries.Select(e => e.FileId).ShouldBe([kept, added], ignoreOrder: true);
            entries.ShouldAllBe(e => !e.IsIndeterminate && !e.IsPendingDeletion);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(DeleteMode.Immediate, RepoFormatVersion.Version1, false)]
    [DataRow(DeleteMode.Immediate, RepoFormatVersion.Version1, true)]
    [DataRow(DeleteMode.Immediate, RepoFormatVersion.Version2, false)]
    [DataRow(DeleteMode.Immediate, RepoFormatVersion.Version2, true)]
    [DataRow(DeleteMode.DeferredUntilClean, RepoFormatVersion.Version1, false)]
    [DataRow(DeleteMode.DeferredUntilClean, RepoFormatVersion.Version1, true)]
    [DataRow(DeleteMode.DeferredUntilClean, RepoFormatVersion.Version2, false)]
    [DataRow(DeleteMode.DeferredUntilClean, RepoFormatVersion.Version2, true)]
    public async Task StagedTransaction_DisposedWithoutCommitOrRollback_LeavesItsAddsIndeterminate_AndItsDeletionsOnlyIfItWasStaged(
        DeleteMode deleteMode, RepoFormatVersion formatVersion, bool stage)
    {
        var repo = CreateRepo(NewRepoDir(), deleteMode, formatVersion: formatVersion);

        try
        {
            var existing = await AddSampleFileAsync(repo);
            FileId added;

            await using (var txn = await repo.BeginStagedTransactionAsync())
            {
                await using (var source = File.OpenRead(SampleFile.PathExport))
                    added = (await txn.AddAsync(source, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

                await txn.DeleteAsync(existing, TestContext.CancellationToken);

                if (stage)
                    await txn.StageAsync(TestContext.CancellationToken);
            }

            // Both files are readable. The added file is indeterminate either way. The file whose deletion was recorded is indeterminate only if the
            // transaction was staged, which is what makes the deletion durable and what comes before the application's database commit: a deletion that
            // was never staged is forgotten, and its file is as it was.
            (await ReadAllAsync(await repo.GetAsync(added))).ShouldBe(File.ReadAllBytes(SampleFile.PathExport));
            (await ReadAllAsync(await repo.GetAsync(existing))).ShouldBe(File.ReadAllBytes(SampleFile.PathExport));

            var entries = await EnumerateAsync(repo);
            entries.Select(e => e.FileId).ShouldBe([existing, added], ignoreOrder: true);
            entries.ShouldAllBe(e => !e.IsPendingDeletion);
            entries.Single(e => e.FileId == added).IsIndeterminate.ShouldBeTrue();
            entries.Single(e => e.FileId == existing).IsIndeterminate.ShouldBe(stage);

            // A cleanup pass asks about the indeterminate files, and here the application's database committed: it keeps the add and deletes the other.
            var asked = new List<FileId>();

            await repo.CleanAsync(
                TimeSpan.Zero,
                id =>
                {
                    asked.Add(id);
                    return id == added ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
                },
                TestContext.CancellationToken);

            FileId[] expectedAsked = stage ? [existing, added] : [added];
            asked.ShouldBe(expectedAsked, ignoreOrder: true);

            (await repo.GetAsync(added)).FileId.ShouldBe(added);

            if (stage)
                await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(existing));
            else
                (await repo.GetAsync(existing)).FileId.ShouldBe(existing);

            (await EnumerateAsync(repo)).ShouldAllBe(e => !e.IsIndeterminate && !e.IsPendingDeletion);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task Transaction_CommitAfterDispose_ThrowsObjectDisposed_AndCommitsNothing()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate);

        try
        {
            var existing = await AddSampleFileAsync(repo);

            var txn = await repo.BeginTransactionAsync();
            var added = await AddSampleFileAsync(txn);
            await txn.DeleteAsync(existing, TestContext.CancellationToken);
            await txn.DisposeAsync();

            // Disposal left the transaction's files indeterminate. A commit that returned normally would say that they are committed.
            await Should.ThrowAsync<ObjectDisposedException>(() => txn.CommitAsync(TestContext.CancellationToken));

            // The commit committed nothing: the added file is not committed and the deleted file is not deleted. Both are still there and indeterminate.
            (await repo.GetAsync(added)).FileId.ShouldBe(added);
            (await repo.GetAsync(existing)).FileId.ShouldBe(existing);

            var entries = await EnumerateAsync(repo);
            entries.Select(e => e.FileId).ShouldBe([existing, added], ignoreOrder: true);
            entries.ShouldAllBe(e => e.IsIndeterminate && !e.IsPendingDeletion);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task StagedTransaction_StageCommitAndClean(RepoFormatVersion formatVersion)
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean, formatVersion: formatVersion);

        try
        {
            var fileIds = new[] { await AddSampleFileAsync(repo), await AddSampleFileAsync(repo), await AddSampleFileAsync(repo) };
            FileId added;

            await using (var txn = await repo.BeginStagedTransactionAsync())
            {
                txn.Repository.ShouldBeSameAs(repo);

                await using (var source = File.OpenRead(SampleFile.PathExport))
                    added = (await txn.AddAsync(source, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

                await txn.DeleteAsync(fileIds[0], TestContext.CancellationToken);
                (await txn.TryDeleteAsync(fileIds[1], TestContext.CancellationToken)).ShouldBeTrue();
                (await txn.TryDeleteAsync(FileId.CreateSecure(), TestContext.CancellationToken)).ShouldBeFalse();

                var stage = await txn.StageAsync(TestContext.CancellationToken);

                // Nothing can be deleted by a transaction once it is staged.
                await Should.ThrowAsync<InvalidOperationException>(() => txn.DeleteAsync(fileIds[2], TestContext.CancellationToken));

                await stage.CommitAsync(TestContext.CancellationToken);
            }

            // In a deferred delete mode the deleted files stay readable until a cleanup pass removes them.
            (await repo.GetAsync(fileIds[0])).FileId.ShouldBe(fileIds[0]);

            await repo.CleanAsync(TimeSpan.Zero, TestContext.CancellationToken);

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(fileIds[0]));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(fileIds[1]));
            (await repo.GetAsync(fileIds[2])).FileId.ShouldBe(fileIds[2]);
            (await repo.GetAsync(added)).FileId.ShouldBe(added);

            // StageAndCommitAsync performs both steps in one call.
            await using (var txn = await repo.BeginStagedTransactionAsync())
            {
                await txn.DeleteAsync(fileIds[2], TestContext.CancellationToken);
                await txn.StageAndCommitAsync(TestContext.CancellationToken);
            }

            await repo.CleanAsync(TimeSpan.Zero, TestContext.CancellationToken);
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(fileIds[2]));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task StagedTransaction_RollbackAfterStaging_DiscardsAddsAndDeletions(RepoFormatVersion formatVersion)
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate, formatVersion: formatVersion);

        try
        {
            var existing = await AddSampleFileAsync(repo);
            FileId added;

            await using (var txn = await repo.BeginStagedTransactionAsync())
            {
                await using (var source = File.OpenRead(SampleFile.PathExport))
                    added = (await txn.AddAsync(source, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

                await txn.DeleteAsync(existing, TestContext.CancellationToken);
                await txn.StageAsync(TestContext.CancellationToken);
                await txn.RollbackAsync(TestContext.CancellationToken);
            }

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(added));
            (await repo.GetAsync(existing)).FileId.ShouldBe(existing);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task Commit_GivenACancelledToken_CommitsEverythingOrThrowsHavingCommittedNothing()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate);

        try
        {
            var existing = await AddSampleFileAsync(repo);
            FileId added;
            bool wasCancelled = false;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                added = await AddSampleFileAsync(txn);
                await txn.DeleteAsync(existing, TestContext.CancellationToken);

                try
                {
                    await txn.CommitAsync(new CancellationToken(canceled: true));
                }
                catch (OperationCanceledException)
                {
                    wasCancelled = true;
                }
            }

            // An implementation may honor the token or not, but only before it commits anything. A commit that was cancelled has committed nothing and left
            // the transaction open, so disposing it left all of its files indeterminate, neither committed nor rolled back; one that was not is committed
            // in full.
            if (wasCancelled)
            {
                (await repo.GetAsync(added)).FileId.ShouldBe(added);
                (await repo.GetAsync(existing)).FileId.ShouldBe(existing);

                var entries = await EnumerateAsync(repo);
                entries.Select(e => e.FileId).ShouldBe([existing, added], ignoreOrder: true);
                entries.ShouldAllBe(e => e.IsIndeterminate && !e.IsPendingDeletion);
            }
            else
            {
                (await repo.GetAsync(added)).FileId.ShouldBe(added);
                await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(existing));
            }
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task StagedTransaction_GivenACancelledToken_StagesAndCommitsOrThrowsHavingDoneNeither(RepoFormatVersion formatVersion)
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate, formatVersion: formatVersion);

        try
        {
            var existing = await AddSampleFileAsync(repo);
            var cancelled = new CancellationToken(canceled: true);
            FileId added;

            await using (var txn = await repo.BeginStagedTransactionAsync())
            {
                await using (var source = File.OpenRead(SampleFile.PathExport))
                    added = (await txn.AddAsync(source, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

                await txn.DeleteAsync(existing, TestContext.CancellationToken);

                // A call that was cancelled did nothing, so the transaction can still be staged, and the stage still committed.
                ILegacyFileRepoStage stage;

                try
                {
                    stage = await txn.StageAsync(cancelled);
                }
                catch (OperationCanceledException)
                {
                    stage = await txn.StageAsync(TestContext.CancellationToken);
                }

                try
                {
                    await stage.CommitAsync(cancelled);
                }
                catch (OperationCanceledException)
                {
                    await stage.CommitAsync(TestContext.CancellationToken);
                }
            }

            (await repo.GetAsync(added)).FileId.ShouldBe(added);
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(existing));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(false, RepoFormatVersion.Version1, DeleteMode.Immediate, false)]
    [DataRow(false, RepoFormatVersion.Version1, DeleteMode.Immediate, true)]
    [DataRow(false, RepoFormatVersion.Version2, DeleteMode.DeferredUntilClean, false)]
    [DataRow(false, RepoFormatVersion.Version2, DeleteMode.DeferredUntilClean, true)]
    [DataRow(true, RepoFormatVersion.Version1, DeleteMode.Immediate, false)]
    [DataRow(true, RepoFormatVersion.Version1, DeleteMode.Immediate, true)]
    [DataRow(true, RepoFormatVersion.Version1, DeleteMode.DeferredUntilClean, false)]
    [DataRow(true, RepoFormatVersion.Version1, DeleteMode.DeferredUntilClean, true)]
    [DataRow(true, RepoFormatVersion.Version2, DeleteMode.Immediate, false)]
    [DataRow(true, RepoFormatVersion.Version2, DeleteMode.Immediate, true)]
    [DataRow(true, RepoFormatVersion.Version2, DeleteMode.DeferredUntilClean, false)]
    [DataRow(true, RepoFormatVersion.Version2, DeleteMode.DeferredUntilClean, true)]
    public async Task Delete_OfAFileAnotherTransactionIsAdding_IsRefusedOrWins(
        bool staged, RepoFormatVersion formatVersion, DeleteMode deleteMode, bool addCommits)
    {
        var repo = CreateRepo(NewRepoDir(), deleteMode, formatVersion: formatVersion);

        try
        {
            await using var adding = await repo.BeginTransactionAsync();
            var fileId = await AddSampleFileAsync(adding);

            // The add has returned, so the application may have committed a row for the file that another of its transactions now deletes.
            bool isDeleted = staged ? await DeleteInStagedTransactionAsync(fileId) : await DeleteInTransactionAsync(fileId);

            // The adding transaction finishes afterwards, without an error either way.
            if (addCommits)
                await adding.CommitAsync(TestContext.CancellationToken);
            else
                await adding.RollbackAsync(TestContext.CancellationToken);

            await repo.CleanAsync(TimeSpan.Zero, TestContext.CancellationToken);

            // A deletion that committed stands whatever the add did afterwards, and one that was refused recorded nothing, so the file is what its add
            // made of it.
            if (isDeleted || !addCommits)
                await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(fileId));
            else
                (await repo.GetAsync(fileId)).FileId.ShouldBe(fileId);
        }
        finally
        {
            DisposeRepo(repo);
        }

        // An implementation that cannot let the deletion win refuses it with a RepoFileBusyException, which is neither the exception for a file that is
        // missing nor one that a storage fault could be taken for. It must do so before the commit, which never throws for this.
        async Task<bool> DeleteInTransactionAsync(FileId fileId)
        {
            await using var txn = await repo.BeginTransactionAsync();

            try
            {
                await txn.DeleteAsync(fileId, TestContext.CancellationToken);
            }
            catch (RepoFileBusyException)
            {
                return false;
            }

            await txn.CommitAsync(TestContext.CancellationToken);
            return true;
        }

        // A staged transaction must refuse it by the time it is staged, while the application can still roll back its database.
        async Task<bool> DeleteInStagedTransactionAsync(FileId fileId)
        {
            await using var txn = await repo.BeginStagedTransactionAsync();
            ILegacyFileRepoStage stage;

            try
            {
                await txn.DeleteAsync(fileId, TestContext.CancellationToken);
                stage = await txn.StageAsync(TestContext.CancellationToken);
            }
            catch (RepoFileBusyException)
            {
                return false;
            }

            await stage.CommitAsync(TestContext.CancellationToken);
            return true;
        }
    }

    [TestMethod]
    public async Task Clean_WhileATransactionIsOpen_LeavesItsFilesAlone()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.Immediate);

        try
        {
            var existing = await AddSampleFileAsync(repo);
            FileId added;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                added = await AddSampleFileAsync(txn);
                await txn.DeleteAsync(existing, TestContext.CancellationToken);

                // The callback would have every file it is asked about deleted, but it is not asked about the files of a transaction that can still
                // commit or roll back.
                var asked = new List<FileId>();

                await repo.CleanAsync(
                    TimeSpan.Zero,
                    id =>
                    {
                        asked.Add(id);
                        return IndeterminateResolution.Delete;
                    },
                    TestContext.CancellationToken);

                asked.ShouldBeEmpty();
                (await repo.GetAsync(added)).FileId.ShouldBe(added);
                (await repo.GetAsync(existing)).FileId.ShouldBe(existing);

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            (await repo.GetAsync(added)).FileId.ShouldBe(added);
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(existing));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(DeleteMode.Immediate, FileIdMode.Secure)]
    [DataRow(DeleteMode.DeferredUntilClean, FileIdMode.Sequential)]
    [DataRow(DeleteMode.DeferredFilesOnly, FileIdMode.Secure)]
    public async Task DeleteModeAndFileIdMode_ReflectTheOptions(DeleteMode deleteMode, FileIdMode fileIdMode)
    {
        var repo = CreateRepo(NewRepoDir(), deleteMode, fileIdMode);

        try
        {
            repo.DeleteMode.ShouldBe(deleteMode);
            repo.FileIdMode.ShouldBe(fileIdMode);

            // The IDs the repository generates follow the mode it reports.
            var fileId = await AddSampleFileAsync(repo);
            fileId.Guid.Version.ShouldBe(fileIdMode is FileIdMode.Sequential ? 7 : 4);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task TransactionCompletionFailed_IsRaisedThroughTheInterface()
    {
        var repoDir = NewRepoDir();
        var repo = CreateRepo(repoDir, DeleteMode.DeferredUntilClean);
        var failures = new List<LegacyRepoTransactionCompletionFailureInfo>();

        repo.TransactionCompletionFailed += failure =>
        {
            lock (failures)
                failures.Add(failure);

            return Task.CompletedTask;
        };

        try
        {
            var fileId = await AddSampleFileAsync(repo);
            failures.ShouldBeEmpty();

            await using var txn = await repo.BeginTransactionAsync();
            await txn.DeleteAsync(fileId, TestContext.CancellationToken);

            // A directory in place of the file's delete marker makes the commit unable to write it. The commit does not throw; it reports the failure.
            var blocker = repoDir
                .CombineDirectory(FileRepoPaths.CleanupDirectoryName, PathOptions.None)
                .CombineDirectory(fileId + FileRepoPaths.DeleteMarkerExtension, PathOptions.None);

            blocker.Create();

            try
            {
                await txn.CommitAsync(TestContext.CancellationToken);
            }
            finally
            {
                blocker.Delete();
            }

            var reported = failures.ShouldHaveSingleItem();
            reported.Operation.ShouldBe(RepoTransactionCompletionOperation.Commit);
            reported.Exception.ShouldNotBeNull();
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task TransactionCompletionFailed_AHandlerThatThrows_MakesTheCommitThrow_OnceItHasCommittedWhatItCould()
    {
        var repoDir = NewRepoDir();
        var repo = CreateRepo(repoDir, DeleteMode.DeferredUntilClean);
        var handlerException = new InvalidOperationException("Thrown by the handler.");

        repo.TransactionCompletionFailed += _ => Task.FromException(handlerException);

        try
        {
            var blocked = await AddSampleFileAsync(repo);
            FileId added;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                added = await AddSampleFileAsync(txn);
                await txn.DeleteAsync(blocked, TestContext.CancellationToken);

                // A directory in place of the file's delete marker makes the commit unable to record the deletion, as in the test above.
                var blocker = repoDir
                    .CombineDirectory(FileRepoPaths.CleanupDirectoryName, PathOptions.None)
                    .CombineDirectory(blocked + FileRepoPaths.DeleteMarkerExtension, PathOptions.None);

                blocker.Create();

                try
                {
                    var thrown = await Should.ThrowAsync<InvalidOperationException>(() => txn.CommitAsync(TestContext.CancellationToken));
                    thrown.ShouldBeSameAs(handlerException);
                }
                finally
                {
                    blocker.Delete();
                }
            }

            // The exception does not mean that the transaction was not committed. The transaction has been disposed since, and nothing was rolled back:
            // the add is committed, and the file whose deletion failed is still readable.
            (await repo.GetAsync(added)).FileId.ShouldBe(added);
            (await repo.GetAsync(blocked)).FileId.ShouldBe(blocked);

            // That file, and only that one, is left for a cleanup pass to resolve through the callback.
            var asked = new List<FileId>();

            await repo.CleanAsync(
                TimeSpan.Zero,
                id =>
                {
                    asked.Add(id);
                    return IndeterminateResolution.Delete;
                },
                TestContext.CancellationToken);

            asked.ShouldBe([blocked]);
            (await repo.GetAsync(added)).FileId.ShouldBe(added);
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(blocked));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }
}
