using System.Security.Cryptography;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The version 3 counterpart of IFileRepoConformanceFetchTests: the fetches of a file, a group and a variant, the streams they open, the sizes of
// fetched files and the corruption event, used only through IReadOnlyFileRepo and IFileRepo and the interfaces they return, to show that they are
// enough for an application. The local FileRepo appears where a repository is made and disposed, where the files are added, which is through the
// internal transactions of the instance until the public transaction is there, where the event's test damages a group by hand, and where the test
// of sizes asks the local type, since the interface leaves that to the implementation.
[PrefixTestClass]
public sealed class RepoInterfaceConformanceFetchTests
{
    private static readonly IAbsoluteFilePath _sampleFile = DirectoryPath.GetAppBase().CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Add_ThenReadBack_ThroughTheFetchesAndOpenReadAsync()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IReadOnlyFileRepo repo = local;

        byte[] sample = await File.ReadAllBytesAsync(_sampleFile.PathExport, TestContext.CancellationToken);
        IRepoFileGroup added = await AddFileAsync(local, sample, ".jpg", cancellationToken: TestContext.CancellationToken);

        var file = await repo.GetAsync(added.FileId, TestContext.CancellationToken);
        (file.FileId, file.VariantId, file.Extension).ShouldBe((added.FileId, null, ".jpg"));

        // The length of the opened stream is the size of the file.
        await using (var stream = await file.OpenReadAsync(FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            (stream.CanRead, stream.CanWrite, stream.Length).ShouldBe((true, false, sample.Length));
            (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe(sample);
        }

        await using (var stream = await repo.OpenAsync(added.FileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            (stream.CanWrite, stream.Length).ShouldBe((false, sample.Length));
            (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe(sample);
        }

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(FileId.CreateSecure(), TestContext.CancellationToken));
        await Should.ThrowAsync<RepoFileNotFoundException>(async () =>
            await repo.OpenAsync(FileId.CreateSecure(), FileAccessPattern.Sequential, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(FileAccessPattern.Sequential)]
    [DataRow(FileAccessPattern.Random)]
    public async Task Open_WithEitherAccessPattern_ReturnsASeekableStream(FileAccessPattern accessPattern)
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;

        // Larger than a stream's read buffer, so that the seeks land outside what the previous read buffered.
        byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
        byte[] variantContent = RandomNumberGenerator.GetBytes(10_000);
        var fileId = (await AddFileAsync(local, mainContent, cancellationToken: TestContext.CancellationToken)).FileId;

        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(variantContent), TestContext.CancellationToken);

        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var variant = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);

        await using (var stream = await main.OpenReadAsync(accessPattern, TestContext.CancellationToken))
            await ShouldBeSeekableAsync(stream, mainContent);

        await using (var stream = await repo.OpenAsync(fileId, accessPattern, TestContext.CancellationToken))
            await ShouldBeSeekableAsync(stream, mainContent);

        await using (var stream = await variant.OpenReadAsync(accessPattern, TestContext.CancellationToken))
            await ShouldBeSeekableAsync(stream, variantContent);

        await using (var stream = await repo.OpenVariantAsync(fileId, "thumb", accessPattern, TestContext.CancellationToken))
            await ShouldBeSeekableAsync(stream, variantContent);
    }

    [TestMethod]
    public async Task GetLength_IsTheSizeOfTheContent_ForTheMainFileAndItsVariants()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;

        byte[] mainContent = RandomNumberGenerator.GetBytes(20_000);
        byte[] variantContent = RandomNumberGenerator.GetBytes(10_000);
        IRepoFileGroup added = await AddFileAsync(local, mainContent, cancellationToken: TestContext.CancellationToken);
        var fileId = added.FileId;

        var addedThumb = await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(variantContent), TestContext.CancellationToken);

        // 'small' is an alias of 'thumb', so its size is the size of the content it shares.
        var addedSmall = await repo.AddVariantAsync(fileId, "small", "thumb", VariantPipelines.Alias(), TestContext.CancellationToken);

        // Every way the interface hands out a file reports its size: the results of the adds, the fetches and the members of the group.
        (await added.MainFile.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);
        (await addedThumb.ShouldHaveSingleItem().GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);
        (await addedSmall.ShouldHaveSingleItem().GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);

        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var thumb = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);
        (await main.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);
        (await thumb.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);
        (await (await repo.GetVariantAsync(fileId, "small", TestContext.CancellationToken)).GetLengthAsync(TestContext.CancellationToken))
            .ShouldBe(variantContent.Length);

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        (await group.MainFile.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);
        group.VariantFiles.Count.ShouldBe(2);

        foreach (var variant in group.VariantFiles)
            (await variant.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(variantContent.Length);

        // Asking again gives the same answer, and it agrees with the length of a stream opened over the file.
        (await main.GetLengthAsync(TestContext.CancellationToken)).ShouldBe(mainContent.Length);

        await using (var stream = await thumb.OpenReadAsync(FileAccessPattern.Random, TestContext.CancellationToken))
            stream.Length.ShouldBe(await thumb.GetLengthAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task GetLength_OfAFetchedFile_IsNotReadByTheFetch()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;

        var fileId = (await AddFileAsync(local, [1, 2, 3, 4], cancellationToken: TestContext.CancellationToken)).FileId;
        await repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);

        var main = await repo.GetAsync(fileId, TestContext.CancellationToken);
        var thumb = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);
        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        IRepoFile[] fetched = [main, thumb, group.MainFile, group.VariantFiles.ShouldHaveSingleItem()];

        Group(local, fileId).Delete(recursive: true);

        // The interface lets an implementation know the size of a fetched file (from the metadata a remote fetch returned, for example), so the local
        // type is asked instead: none of its fetches read a size, so with the files gone none of them can produce one.
        foreach (var file in fetched)
            Should.Throw<Exception>(() => ((RepoFileInfo)file).Length).ShouldBeAssignableTo<IOException>();
    }

    [TestMethod]
    public async Task GetGroup_ListsTheMainFileAndItsVariant()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;

        byte[] sample = await File.ReadAllBytesAsync(_sampleFile.PathExport, TestContext.CancellationToken);
        var fileId = (await AddFileAsync(local, sample, ".jpg", cancellationToken: TestContext.CancellationToken)).FileId;

        // The progress of the variant's pipeline arrives through the interface's task before its result.
        var addTask = repo.AddVariantAsync(fileId, "Thumb", VariantPipelines.RealData([1, 2, 3]), TestContext.CancellationToken);
        var progress = new List<ProgressValue>();

        await foreach (var value in addTask.WithCancellation(TestContext.CancellationToken))
            progress.Add(value);

        var addedVariant = (await addTask).ShouldHaveSingleItem();

        progress.ShouldBe([new("thumb", nameof(RewriteProcessor), 0.0), new("thumb", nameof(RewriteProcessor), 1.0)]);
        (addedVariant.FileId, addedVariant.VariantId).ShouldBe((fileId, "thumb"));

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        (group.FileId, group.MainFile.FileId, group.MainFile.VariantId, group.MainFile.Extension).ShouldBe((fileId, fileId, null, ".jpg"));
        group.DanglingAliases.ShouldBeEmpty();

        var listed = group.VariantFiles.ShouldHaveSingleItem();
        (listed.FileId, listed.VariantId, listed.Extension).ShouldBe((fileId, "thumb", ".jpg"));
        (await ReadAllAsync(listed, TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        var fetched = await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);
        (fetched.FileId, fetched.VariantId).ShouldBe((fileId, "thumb"));
        (await ReadAllAsync(fetched, TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        // Variant IDs are case-insensitive.
        await using (var stream = await repo.OpenVariantAsync(fileId, "THUMB", FileAccessPattern.Sequential, TestContext.CancellationToken))
            (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe([1, 2, 3]);

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "missing", TestContext.CancellationToken));
        await Should.ThrowAsync<RepoFileNotFoundException>(async () =>
            await repo.OpenVariantAsync(fileId, "missing", FileAccessPattern.Sequential, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task CorruptionDetected_IsRaisedThroughTheInterface_WithTheInterfaceAsTheSender()
    {
        var owners = new RepoOwnerTestHarness();
        await using var local = await FileRepoTestHarness.CreateAsync(owners);
        IFileRepo repo = local;
        var detected = new List<(IReadOnlyFileRepo Sender, RepoCorruptionInfo Info)>();

        repo.CorruptionDetected += (sender, info) =>
        {
            lock (detected)
                detected.Add((sender, info));
        };

        var fileId = (await AddFileAsync(local, [1, 2, 3, 4], cancellationToken: TestContext.CancellationToken)).FileId;

        // 'b' is an alias of 'a'; losing the data file of 'a' from storage leaves 'b' dangling.
        await repo.AddVariantAsync(fileId, "a", VariantPipelines.RealData().WithVariant("b", VariantPipelines.Alias()), TestContext.CancellationToken);
        Group(local, fileId).GetChildFiles("a.*").ShouldHaveSingleItem().Delete();

        detected.ShouldBeEmpty();

        var group = await repo.GetGroupAsync(fileId, TestContext.CancellationToken);
        group.VariantFiles.ShouldBeEmpty();
        group.DanglingAliases.ShouldHaveSingleItem().VariantId.ShouldBe("b");

        var (sender, info) = detected.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        (info.Kind, info.FileId, info.VariantId).ShouldBe((RepoCorruptionKind.DanglingAlias, fileId, "b"));

        await Should.ThrowAsync<DanglingAliasException>(async () => await repo.GetVariantAsync(fileId, "b", TestContext.CancellationToken));
        detected.Count.ShouldBe(2);
    }

    // Checks the guarantees of a stream opened over a stored file, reading it only asynchronously, as the contract requires of callers.
    private async Task ShouldBeSeekableAsync(Stream stream, byte[] content)
    {
        (stream.CanRead, stream.CanSeek, stream.CanWrite, stream.Position, stream.Length).ShouldBe((true, true, false, 0, content.Length));

        int middle = content.Length / 2;
        stream.Seek(middle, SeekOrigin.Begin).ShouldBe(middle);
        (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe(content[middle..]);

        stream.Position = 0;
        byte[] start = new byte[middle];
        await stream.ReadExactlyAsync(start, TestContext.CancellationToken);
        start.ShouldBe(content[..middle]);

        stream.Seek(-100, SeekOrigin.End).ShouldBe(content.Length - 100);
        (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe(content[^100..]);
    }
}
