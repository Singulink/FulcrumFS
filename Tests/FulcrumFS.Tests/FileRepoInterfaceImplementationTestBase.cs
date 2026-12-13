using System.Globalization;

namespace FulcrumFS;

/// <summary>
/// Checks that the local types implement the repository interfaces and that the explicit implementations hand out the same objects as the public members they
/// stand in for. The assignments from the local types to the interfaces are the compile-time half of the check.
/// The tests are split by area, into a class for each, which share what is here.
/// </summary>
public abstract class FileRepoInterfaceImplementationTestBase
{
    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();

    private static int _counter;

    public required TestContext TestContext { get; set; }

    protected static IAbsoluteFilePath SampleFile { get; } = _appDir.CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    protected async Task<FileId> AddSampleFileAsync(LegacyFileRepo repo)
    {
        await using var source = File.OpenRead(SampleFile.PathExport);
        await using var txn = await repo.BeginTransactionAsync();
        var added = await txn.AddAsync(source, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty, TestContext.CancellationToken);
        await txn.CommitAsync(TestContext.CancellationToken);
        return added.FileId;
    }

    protected static LegacyFileRepo CreateRepo()
    {
        var repo = new LegacyFileRepo(NewRepoDir(), RepoFormatVersion.Latest, o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(60));
        repo.EnsureCreated();
        return repo;
    }

    private static IAbsoluteDirectoryPath NewRepoDir()
    {
        var dir = _appDir.CombineDirectory(
            "RepoRoot_FileRepoInterfaceImplementation_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture));

        if (dir.Exists)
            dir.Delete(true);

        dir.Create();
        return dir;
    }
}
