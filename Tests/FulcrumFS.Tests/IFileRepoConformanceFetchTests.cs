using System.Security.Cryptography;

namespace FulcrumFS;

/// <summary>
/// The fetches of a file, a group and a variant, the streams they open, the sizes of fetched files and the corruption event.
/// See <see cref="IFileRepoConformanceTestBase"/> for what the tests use.
/// </summary>
[PrefixTestClass]
public sealed class IFileRepoConformanceFetchTests : IFileRepoConformanceTestBase
{
    [TestMethod]
    public async Task Add_ThenReadBackThroughOpenReadAsyncAndOpenAsync()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            byte[] sample = File.ReadAllBytes(SampleFile.PathExport);
            IRepoFileGroup fromStream;
            IRepoFileGroup fromFileStream;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                txn.Repository.ShouldBeSameAs(repo);

                await using (var source = new MemoryStream(sample))
                    fromStream = await txn.AddAsync(source, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);

                // The FileStream overload takes the extension from the file name.
                await using (var source = File.OpenRead(SampleFile.PathExport))
                    fromFileStream = await txn.AddAsync(source, leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            fromStream.FileId.ShouldNotBe(fromFileStream.FileId);

            foreach (var added in new[] { fromStream, fromFileStream })
            {
                added.MainFile.FileId.ShouldBe(added.FileId);
                added.MainFile.VariantId.ShouldBeNull();
                added.MainFile.Extension.ShouldBe(".jpg");
                (await ReadAllAsync(added.MainFile)).ShouldBe(sample);
                added.VariantFiles.ShouldBeEmpty();
                added.DanglingAliases.ShouldBeEmpty();

                var file = await repo.GetAsync(added.FileId);
                file.FileId.ShouldBe(added.FileId);
                file.VariantId.ShouldBeNull();
                file.Extension.ShouldBe(".jpg");

                // The length of the opened stream is the size of the file.
                await using (var stream = await file.OpenReadAsync(FileAccessPattern.Sequential, TestContext.CancellationToken))
                {
                    stream.CanRead.ShouldBeTrue();
                    stream.CanWrite.ShouldBeFalse();
                    stream.Length.ShouldBe(sample.Length);
                    (await ReadAllAsync(stream)).ShouldBe(sample);
                }

                await using (var stream = await repo.OpenAsync(added.FileId, FileAccessPattern.Sequential))
                {
                    stream.CanWrite.ShouldBeFalse();
                    stream.Length.ShouldBe(sample.Length);
                    (await ReadAllAsync(stream)).ShouldBe(sample);
                }
            }

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(FileId.CreateSecure()));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.OpenAsync(FileId.CreateSecure(), FileAccessPattern.Sequential));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    [DataRow(FileAccessPattern.Sequential)]
    [DataRow(FileAccessPattern.Random)]
    public async Task Open_WithEitherAccessPattern_ReturnsASeekableStream(FileAccessPattern accessPattern)
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            // Larger than a stream's read buffer, so that the seeks land outside what the previous read buffered.
            byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
            byte[] variantContent = RandomNumberGenerator.GetBytes(10_000);
            FileId fileId;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                await using (var source = new MemoryStream(mainContent))
                    fileId = (await txn.AddAsync(source, ".bin", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken)).FileId;

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(variantContent), TestContext.CancellationToken);

            var main = await repo.GetAsync(fileId);
            var variant = await repo.GetVariantAsync(fileId, "thumb");

            await using (var stream = await main.OpenReadAsync(accessPattern, TestContext.CancellationToken))
                await ShouldBeSeekableAsync(stream, mainContent);

            await using (var stream = await repo.OpenAsync(fileId, accessPattern))
                await ShouldBeSeekableAsync(stream, mainContent);

            await using (var stream = await variant.OpenReadAsync(accessPattern, TestContext.CancellationToken))
                await ShouldBeSeekableAsync(stream, variantContent);

            await using (var stream = await repo.OpenVariantAsync(fileId, "thumb", accessPattern))
                await ShouldBeSeekableAsync(stream, variantContent);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task GetLength_IsTheSizeOfTheContent_ForTheMainFileAndItsVariants()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
            byte[] variantContent = RandomNumberGenerator.GetBytes(10_000);
            IRepoFileGroup added;

            await using (var txn = await repo.BeginTransactionAsync())
            {
                await using (var source = new MemoryStream(mainContent))
                    added = await txn.AddAsync(source, ".bin", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);

                await txn.CommitAsync(TestContext.CancellationToken);
            }

            var fileId = added.FileId;
            var addedThumb = await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(variantContent), TestContext.CancellationToken);

            // 'small' is an alias of 'thumb', so its size is the size of the content it shares.
            var addedSmall = await repo.AddVariantAsync(fileId, "small", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);

            // Every way the interface hands out a file reports its size: the results of the adds, the fetches and the members of the group.
            (await added.MainFile.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);
            (await addedThumb.ShouldHaveSingleItem().GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);
            (await addedSmall.ShouldHaveSingleItem().GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);

            var main = await repo.GetAsync(fileId);
            var thumb = await repo.GetVariantAsync(fileId, "thumb");
            (await main.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);
            (await thumb.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);
            (await (await repo.GetVariantAsync(fileId, "small")).GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);

            var group = await repo.GetGroupAsync(fileId);
            (await group.MainFile.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);
            group.VariantFiles.Count.ShouldBe(2);

            foreach (var variant in group.VariantFiles)
                (await variant.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);

            // Asking again gives the same answer, and it agrees with the length of a stream opened over the file.
            (await main.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);

            await using (var stream = await thumb.OpenReadAsync(FileAccessPattern.Random, TestContext.CancellationToken))
                stream.Length.ShouldBe(await thumb.GetLengthAsync(TestContext.CancellationToken));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task GetLength_OfAFetchedFile_IsNotReadByTheFetch()
    {
        var repoDir = NewRepoDir();
        var repo = CreateRepo(repoDir, DeleteMode.DeferredUntilClean);

        try
        {
            var fileId = await AddSampleFileAsync(repo);
            await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);

            var main = await repo.GetAsync(fileId);
            var thumb = await repo.GetVariantAsync(fileId, "thumb");
            var group = await repo.GetGroupAsync(fileId);
            IRepoFile[] fetched = [main, thumb, group.MainFile, group.VariantFiles.ShouldHaveSingleItem()];

            RemoveFromStorage(repoDir, fileId);

            // The interface lets an implementation know the size of a fetched file (from the metadata a remote fetch returned, for example), so the local type
            // is asked instead: none of its fetches read a size, so with the files gone none of them can produce one.
            foreach (var file in fetched)
                Should.Throw<Exception>(() => ((RepoFileInfo)file).Length).ShouldBeAssignableTo<IOException>();
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task GetGroup_ListsTheMainFileAndItsVariant()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            var fileId = await AddSampleFileAsync(repo);

            // The progress of the variant's pipeline arrives through the interface's task before its result.
            var addTask = repo.AddVariantAsync(fileId, "Thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);
            var progress = new List<ProgressValue>();

            await foreach (var value in addTask.WithCancellation(TestContext.CancellationToken))
                progress.Add(value);

            var added = await addTask;

            progress.ShouldBe([new("thumb", nameof(RewriteProcessor), 0.0), new("thumb", nameof(RewriteProcessor), 1.0)]);
            var addedVariant = added.ShouldHaveSingleItem();
            addedVariant.FileId.ShouldBe(fileId);
            addedVariant.VariantId.ShouldBe("thumb");

            var group = await repo.GetGroupAsync(fileId);
            group.FileId.ShouldBe(fileId);
            group.MainFile.FileId.ShouldBe(fileId);
            group.MainFile.VariantId.ShouldBeNull();
            group.MainFile.Extension.ShouldBe(".jpg");
            group.DanglingAliases.ShouldBeEmpty();

            var listed = group.VariantFiles.ShouldHaveSingleItem();
            listed.FileId.ShouldBe(fileId);
            listed.VariantId.ShouldBe("thumb");
            listed.Extension.ShouldBe(".jpg");
            (await ReadAllAsync(listed)).ShouldBe([1, 2, 3]);

            var fetched = await repo.GetVariantAsync(fileId, "thumb");
            fetched.FileId.ShouldBe(fileId);
            fetched.VariantId.ShouldBe("thumb");
            (await ReadAllAsync(fetched)).ShouldBe([1, 2, 3]);

            // Variant IDs are case-insensitive.
            await using (var stream = await repo.OpenVariantAsync(fileId, "THUMB", FileAccessPattern.Sequential))
                (await ReadAllAsync(stream)).ShouldBe([1, 2, 3]);

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "missing"));
            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.OpenVariantAsync(fileId, "missing", FileAccessPattern.Sequential));
        }
        finally
        {
            DisposeRepo(repo);
        }
    }

    [TestMethod]
    public async Task CorruptionDetected_IsRaisedThroughTheInterface()
    {
        var repoDir = NewRepoDir();
        var repo = CreateRepo(repoDir, DeleteMode.DeferredUntilClean);
        var detected = new List<RepoCorruptionInfo>();

        repo.CorruptionDetected += info =>
        {
            lock (detected)
                detected.Add(info);

            return Task.CompletedTask;
        };

        try
        {
            var fileId = await AddSampleFileAsync(repo);

            // 'b' is an alias of 'a'; losing the data file of 'a' from storage leaves 'b' dangling.
            var pipeline = VariantPipelines.RealData().WithVariant("b", VariantPipelines.Alias());
            await repo.AddVariantAsync(fileId, "a", pipeline, TestContext.CancellationToken);

            repoDir.CombineDirectory(FileRepoPaths.FilesDirectoryName, PathOptions.None).Combine(fileId.RelativeDirectory)
                .GetChildFiles("a.*").ShouldHaveSingleItem().Delete();

            detected.ShouldBeEmpty();

            var group = await repo.GetGroupAsync(fileId);
            group.VariantFiles.ShouldBeEmpty();
            group.DanglingAliases.ShouldHaveSingleItem().VariantId.ShouldBe("b");

            var info = detected.ShouldHaveSingleItem();
            info.Kind.ShouldBe(RepoCorruptionKind.DanglingAlias);
            info.FileId.ShouldBe(fileId);
            info.VariantId.ShouldBe("b");

            await Should.ThrowAsync<DanglingAliasException>(async () => await repo.GetVariantAsync(fileId, "b"));
            detected.Count.ShouldBe(2);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }
}
