using System.Globalization;

namespace FulcrumFS;

/// <summary>
/// Uses a repository only through <see cref="ILegacyFileRepo"/> and the interfaces it returns, to prove that they are sufficient for an application. The local
/// <see cref="LegacyFileRepo"/> appears only where a repository is created and disposed, the tests of the two events damage the repository through the file
/// system to provoke what the events report, and the tests of sizes remove files from storage to show where a size comes from (the one about fetches asks
/// the local type, since the interface leaves that to the implementation).
/// The tests are split by area, into a class for each, which share what is here.
/// </summary>
public abstract class IFileRepoConformanceTestBase
{
    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();

    private static int _counter;

    public required TestContext TestContext { get; set; }

    protected static IAbsoluteFilePath SampleFile { get; } = _appDir.CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    protected async Task<FileId> AddSampleFileAsync(ILegacyFileRepo repo)
    {
        await using var txn = await repo.BeginTransactionAsync();
        var fileId = await AddSampleFileAsync(txn);
        await txn.CommitAsync(TestContext.CancellationToken);
        return fileId;
    }

    protected async Task<FileId> AddSampleFileAsync(ILegacyFileRepoTransaction txn)
    {
        await using var source = File.OpenRead(SampleFile.PathExport);
        var added = await txn.AddAsync(source, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);
        return added.FileId;
    }

    protected async Task<List<RepoFileEntry>> EnumerateAsync(ILegacyFileRepo repo)
    {
        var entries = new List<RepoFileEntry>();

        await foreach (var entry in repo.EnumerateFilesAsync(TestContext.CancellationToken))
            entries.Add(entry);

        return entries;
    }

    protected async Task<byte[]> ReadAllAsync(IRepoFile file)
    {
        await using var stream = await file.OpenReadAsync(FileAccessPattern.Sequential, TestContext.CancellationToken);
        return await ReadAllAsync(stream);
    }

    protected async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, TestContext.CancellationToken);
        return buffer.ToArray();
    }

    // Checks that a file an add returned knows its size: asking completes before it is awaited, and the caller has removed the file from storage first.
    protected async Task ShouldKnowTheSizeAsync(IRepoFile file, long size)
    {
        var length = file.GetLengthAsync(TestContext.CancellationToken);
        length.IsCompletedSuccessfully.ShouldBeTrue();
        (await length).ShouldBe(size);
    }

    // Removes a file group from storage behind the repository's back, so that a size known afterwards cannot have been read from storage.
    protected static void RemoveFromStorage(IAbsoluteDirectoryPath repoDir, FileId fileId) =>
        repoDir.CombineDirectory(FileRepoPaths.FilesDirectoryName, PathOptions.None).Combine(fileId.RelativeDirectory).Delete(recursive: true);

    // Checks the guarantees of a stream opened over a stored file, reading it only asynchronously, as the contract requires of callers.
    protected async Task ShouldBeSeekableAsync(Stream stream, byte[] content)
    {
        stream.CanRead.ShouldBeTrue();
        stream.CanSeek.ShouldBeTrue();
        stream.CanWrite.ShouldBeFalse();
        stream.Position.ShouldBe(0);
        stream.Length.ShouldBe(content.Length);

        int middle = content.Length / 2;
        stream.Seek(middle, SeekOrigin.Begin).ShouldBe(middle);
        (await ReadAllAsync(stream)).ShouldBe(content[middle..]);

        stream.Position = 0;
        byte[] start = new byte[middle];
        await stream.ReadExactlyAsync(start, TestContext.CancellationToken);
        start.ShouldBe(content[..middle]);

        stream.Seek(-100, SeekOrigin.End).ShouldBe(content.Length - 100);
        (await ReadAllAsync(stream)).ShouldBe(content[^100..]);
    }

    // The only places that know the implementation: creating the repository and disposing it, which applications do in their composition root. The format
    // version decides how the local implementation records the deletions of staged transactions, which must not change their behavior.

    protected static ILegacyFileRepo CreateRepo(
        IAbsoluteDirectoryPath repoDir,
        DeleteMode deleteMode,
        FileIdMode fileIdMode = FileIdMode.Secure,
        RepoFormatVersion formatVersion = RepoFormatVersion.Latest)
    {
        var repo = new LegacyFileRepo(repoDir, formatVersion, o => {
            o.DeleteMode = deleteMode;
            o.FileIdMode = fileIdMode;
            o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(60);
        });

        repo.EnsureCreated();
        return repo;
    }

    protected static void DisposeRepo(ILegacyFileRepo repo) => ((IDisposable)repo).Dispose();

    protected static IAbsoluteDirectoryPath NewRepoDir()
    {
        var dir = _appDir.CombineDirectory("RepoRoot_IFileRepoConformance_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture));

        if (dir.Exists)
            dir.Delete(true);

        dir.Create();
        return dir;
    }
}
