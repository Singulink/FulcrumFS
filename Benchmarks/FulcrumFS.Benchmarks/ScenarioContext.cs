using FulcrumFS.Benchmarks.Adapters;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// What the set-up of a scenario works with: its directory, the content of the files and the usual ways to prepare a repository.
/// </summary>
internal sealed class ScenarioContext
{
    public const int SmallFileLength = 4096;

    // How many operations a set-up has under way at once. It is not measured, so the number only has to be one that both versions handle quickly.
    private const int SetUpConcurrency = 64;
    private const int SetUpBatchLength = 10;

    private readonly BenchmarkRoot _root;
    private readonly byte[][] _smallContents = new byte[256][];

    public ScenarioContext(BenchmarkRoot root, string scenarioId, bool isQuick)
    {
        _root = root;
        IsQuick = isQuick;
        WorkDirectory = root.GetWorkDirectory($"{BenchmarkTarget.Name}-{scenarioId}");

        for (int i = 0; i < _smallContents.Length; i++)
            _smallContents[i] = CreateContent(SmallFileLength);
    }

    public bool IsQuick { get; }

    /// <summary>
    /// Gets the directory of the scenario, which is deleted when the scenario is done.
    /// </summary>
    public string WorkDirectory { get; }

    public string RepoDirectory => Path.Combine(WorkDirectory, "repo");

    /// <summary>
    /// Gets the main pipeline of every file: no processors, so that the content is stored as it is.
    /// </summary>
    public FileProcessingPipeline PassThrough { get; } = FileProcessingPipeline.Empty;

    /// <summary>
    /// Gets the pipeline of every variant, whose processor copies the source and reports a change. A pipeline that reports none would store an alias in
    /// version 3 and nothing in version 2.
    /// </summary>
    public FileProcessingPipeline Copy { get; } = new CopyProcessor().ToPipeline();

    public static byte[] CreateContent(int length)
    {
        byte[] content = GC.AllocateUninitializedArray<byte>(length);
        Random.Shared.NextBytes(content);

        return content;
    }

    /// <summary>
    /// Returns the count of a full pass or of a quick one.
    /// </summary>
    public int Pick(int full, int quick) => IsQuick ? quick : full;

    public MemoryStream OpenSmallContent(int index) => new(_smallContents[index % _smallContents.Length], writable: false);

    public ReadOnlyMemory<byte[]> GetSmallContents(int count) => _smallContents.AsMemory(0, count);

    /// <summary>
    /// Creates a repository with files in it, settles it and opens it as the instance that is measured.
    /// </summary>
    public async Task<(IBenchmarkRepo Repo, FileId[] FileIds)> CreateRepoAsync(int fileCount, FileProcessingPipeline? pipeline = null)
    {
        var fileIds = await CreateRepoAsync(RepoDirectory, fileCount, pipeline ?? PassThrough);
        return (await OpenRepoAsync(RepoDirectory), fileIds);
    }

    /// <summary>
    /// Returns the directory and the files of the repository that the scenarios which change nothing share. It is made by the first one that needs it.
    /// </summary>
    public async Task<(string RepoDirectory, FileId[] FileIds)> GetPopulatedRepoAsync()
    {
        const int IdLength = 16;

        int fileCount = Pick(100_000, 2_000);
        string directory = _root.GetWorkDirectory($"{BenchmarkTarget.Name}-populated");
        string repoDirectory = Path.Combine(directory, "repo");

        // Written once the repository is complete, so what is there without it was interrupted.
        string idsFile = Path.Combine(directory, $"ids-{fileCount}.bin");

        if (!File.Exists(idsFile))
        {
            RepoDirectories.Delete(directory);
            var created = await CreateRepoAsync(repoDirectory, fileCount, PassThrough);
            byte[] bytes = new byte[created.Length * IdLength];

            for (int i = 0; i < created.Length; i++)
                created[i].Guid.TryWriteBytes(bytes.AsSpan(i * IdLength));

            await File.WriteAllBytesAsync(idsFile, bytes);
            return (repoDirectory, created);
        }

        byte[] stored = await File.ReadAllBytesAsync(idsFile);
        var fileIds = new FileId[stored.Length / IdLength];

        for (int i = 0; i < fileIds.Length; i++)
            fileIds[i] = new FileId(new Guid(stored.AsSpan(i * IdLength, IdLength)));

        return (repoDirectory, fileIds);
    }

    public static async Task<IBenchmarkRepo> OpenRepoAsync(string directory)
    {
        var repo = BenchmarkTarget.Create(directory, isSetUp: false);
        await repo.OpenAsync();

        return repo;
    }

    /// <summary>
    /// Makes calls with the indexes from zero up to a count, many at a time, as part of a set-up.
    /// </summary>
    public static Task RunSetUpAsync(int count, Func<int, Task> run)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = SetUpConcurrency };
        return Parallel.ForAsync(0, count, options, async (i, _) => await run(i));
    }

    public static async Task<(int Files, int PendingDeletions)> CountFilesAsync(IBenchmarkRepo repo)
    {
        int files = 0;
        int pendingDeletions = 0;

        await foreach (var entry in repo.EnumerateAsync())
        {
            files++;

            if (entry.IsPendingDeletion)
                pendingDeletions++;
        }

        return (files, pendingDeletions);
    }

    public static void ThrowIfCommitFailed(IBenchmarkRepo repo)
    {
        if (repo.CommitFailure is { } failure)
            throw new InvalidOperationException("A commit could not be completed.", failure);
    }

    private async Task<FileId[]> CreateRepoAsync(string directory, int fileCount, FileProcessingPipeline pipeline)
    {
        Directory.CreateDirectory(directory);
        var fileIds = new FileId[fileCount];

        await using var repo = BenchmarkTarget.Create(directory, isSetUp: true);
        await repo.CreateAsync();

        await RunSetUpAsync((fileCount + SetUpBatchLength - 1) / SetUpBatchLength, batch => {
            int start = batch * SetUpBatchLength;
            int length = Math.Min(SetUpBatchLength, fileCount - start);

            return repo.AddManyAsync(GetSmallContents(length), fileIds.AsMemory(start, length), pipeline);
        });

        // Nothing is left for a later open or clean-up to do.
        await repo.CleanAsync();
        ThrowIfCommitFailed(repo);

        return fileIds;
    }

    private sealed class CopyProcessor : FileProcessor
    {
        public override IReadOnlyList<string> AllowedFileExtensions => [];

        protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
        {
            var source = await context.GetSourceAsFileAsync();
            var copy = context.GetNewWorkFile(context.Extension);

            copy.ParentDirectory.Create();
            await File.WriteAllBytesAsync(copy.PathExport, await File.ReadAllBytesAsync(source.PathExport));

            return FileProcessingResult.File(copy, hasChanges: true);
        }
    }
}
