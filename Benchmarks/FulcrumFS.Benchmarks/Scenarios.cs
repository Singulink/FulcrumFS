using FulcrumFS.Benchmarks.Adapters;

namespace FulcrumFS.Benchmarks;

/// <summary>
/// The scenarios, which are the same for every version but for what a version cannot do.
/// </summary>
internal static class Scenarios
{
    private const int BatchLength = 100;
    private const int LargeFileLength = 256 * 1024 * 1024;

    // A deletion of version 3 counts from the end of the second it was recorded in, so a clean-up right after it would leave the file.
    private static readonly TimeSpan DeletionSettlingTime = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Gets the scenarios that this build can run, in the order in which they are run.
    /// </summary>
    public static IReadOnlyList<Scenario> All { get; } = [.. Create()];

    private static IEnumerable<Scenario> Create()
    {
        const string addSmall = "Add one file of 4 KB in a transaction and commit it";
        const string delete = "Delete one file in a transaction and commit it";
        const string read = "Open one of many files and read it to its end";
        const string addVariant = "Add a variant of 4 KB to a file";

        yield return new("add-small", 1, 20, addSmall, c => AddSmallAsync(c, concurrency: 1, c.Pick(3_000, 100)));
        yield return new("add-small", 8, 20, addSmall, c => AddSmallAsync(c, concurrency: 8, c.Pick(12_000, 300)));
        yield return new("add-small", 32, 30, addSmall, c => AddSmallAsync(c, concurrency: 32, c.Pick(24_000, 600)));
        yield return new("add-small", 128, 45, addSmall, c => AddSmallAsync(c, concurrency: 128, c.Pick(40_000, 1_200)));
        yield return new("add-batch", 1, 30, "Add 100 files of 4 KB in one transaction and commit it", AddBatchAsync);
        yield return new("add-large", 1, 5, "Add one file of 256 MB in a transaction and commit it", AddLargeAsync);

        yield return new("delete", 1, 15, delete, c => DeleteAsync(c, concurrency: 1, c.Pick(3_000, 100)));
        yield return new("delete", 8, 30, delete, c => DeleteAsync(c, concurrency: 8, c.Pick(12_000, 300)));
        yield return new("delete", 32, 50, delete, c => DeleteAsync(c, concurrency: 32, c.Pick(24_000, 600)));
        yield return new("delete", 128, 90, delete, c => DeleteAsync(c, concurrency: 128, c.Pick(40_000, 1_200)));

        yield return new(
            "delete-batch", 1, 15, "Delete 100 files in one ordinary transaction and commit it",
            c => DeleteBatchAsync(c, static (repo, ids) => repo.DeleteManyAsync(ids)));

        yield return new(
            "delete-batch-staged", 1, 10, "Delete 100 files in one transaction that is staged, and commit the stage",
            c => DeleteBatchAsync(c, static (repo, ids) => repo.DeleteManyStagedAsync(ids)));

        yield return new("variant-add", 1, 15, addVariant, c => AddVariantAsync(c, concurrency: 1, c.Pick(3_000, 100)));
        yield return new("variant-add", 32, 25, addVariant, c => AddVariantAsync(c, concurrency: 32, c.Pick(12_000, 300)));
        yield return new("variant-get-or-add", 1, 10, "Get or add a variant that exists", GetOrAddVariantAsync);

        if (BenchmarkTarget.CanReplaceVariants)
            yield return new("variant-replace", 1, 20, "Replace a variant of 4 KB", ReplaceVariantAsync);

        yield return new("variant-retire", 1, 25, "Retire two of the three variants of a file", RetireVariantsAsync);

        yield return new(
            "clean-single", 1, 60, "Remove 5,000 files whose deletions were committed one in each transaction",
            c => CleanAsync(c, deletionsPerTransaction: 1));

        yield return new(
            "clean-batch", 1, 60, "Remove 5,000 files whose deletions were committed 100 in each transaction",
            c => CleanAsync(c, deletionsPerTransaction: BatchLength));

        yield return new("clean-after-adds", 1, 20, "Clean up after 5,000 transactions that each added a file, with nothing to remove", CleanAfterAddsAsync);

        yield return new("open-after-adds", 1, 25, "Open a repository after 20,000 transactions that added a file and no clean-up", OpenAfterAddsAsync);

        yield return new(
            "open-unfinished", 1, 20, "Open a repository in which a process that was killed left 1,000 transactions that had added a file",
            c => OpenUnfinishedAsync(c, isCleaned: false));

        yield return new(
            "recover-unfinished", 1, 20, "The same, and clean up until the files of those transactions are gone",
            c => OpenUnfinishedAsync(c, isCleaned: true));

        yield return new("open-populated", 1, 100, "Open a repository of 100,000 files that was cleaned up", OpenPopulatedAsync);
        yield return new("read", 1, 5, read, c => ReadAsync(c, concurrency: 1, c.Pick(20_000, 500)));
        yield return new("read", 32, 5, read, c => ReadAsync(c, concurrency: 32, c.Pick(100_000, 2_000)));
        yield return new("enumerate", 1, 50, "Enumerate a repository of 100,000 files", EnumerateAsync);
    }

    private static int GetWarmUp(int concurrency, int operations) => Math.Max(concurrency, operations / 10);

    // ---------------------------------------------------------------------------------------------------------------
    // Transactions
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<Workload> AddSmallAsync(ScenarioContext context, int concurrency, int operations)
    {
        var (repo, _) = await context.CreateRepoAsync(fileCount: 0);
        int warmUp = GetWarmUp(concurrency, operations);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, i) => new ValueTask(repo.AddAsync(context.OpenSmallContent(i), context.PassThrough)),
            BytesPerOperation = ScenarioContext.SmallFileLength,
            Repo = repo,
            ExpectedFiles = warmUp + operations,
        };
    }

    private static async Task<Workload> AddBatchAsync(ScenarioContext context)
    {
        int operations = context.Pick(60, 3);
        int warmUp = context.Pick(5, 1);

        var (repo, _) = await context.CreateRepoAsync(fileCount: 0);
        var contents = context.GetSmallContents(BatchLength);
        var fileIds = new FileId[BatchLength];

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, _) => new ValueTask(repo.AddManyAsync(contents, fileIds, context.PassThrough)),
            FilesPerOperation = BatchLength,
            BytesPerOperation = BatchLength * ScenarioContext.SmallFileLength,
            Repo = repo,
            ExpectedFiles = (warmUp + operations) * BatchLength,
        };
    }

    private static async Task<Workload> AddLargeAsync(ScenarioContext context)
    {
        int operations = context.Pick(10, 1);
        int warmUp = context.Pick(1, 0);

        var (repo, _) = await context.CreateRepoAsync(fileCount: 0);
        byte[] content = ScenarioContext.CreateContent(LargeFileLength);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, _) => new ValueTask(repo.AddAsync(new MemoryStream(content, writable: false), context.PassThrough)),
            BytesPerOperation = LargeFileLength,
            Repo = repo,
            ExpectedFiles = warmUp + operations,
        };
    }

    private static async Task<Workload> DeleteAsync(ScenarioContext context, int concurrency, int operations)
    {
        int warmUp = GetWarmUp(concurrency, operations);
        var (repo, fileIds) = await context.CreateRepoAsync(warmUp + operations);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, i) => new ValueTask(repo.DeleteAsync(fileIds[i])),
            Repo = repo,
            ExpectedFiles = fileIds.Length,
            ExpectedPendingDeletions = fileIds.Length,
        };
    }

    private static async Task<Workload> DeleteBatchAsync(ScenarioContext context, Func<IBenchmarkRepo, ReadOnlyMemory<FileId>, Task> delete)
    {
        int operations = context.Pick(60, 3);
        int warmUp = context.Pick(5, 1);
        var (repo, fileIds) = await context.CreateRepoAsync((warmUp + operations) * BatchLength);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, i) => new ValueTask(delete(repo, fileIds.AsMemory(i * BatchLength, BatchLength))),
            FilesPerOperation = BatchLength,
            Repo = repo,
            ExpectedFiles = fileIds.Length,
            ExpectedPendingDeletions = fileIds.Length,
        };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Variants
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<Workload> AddVariantAsync(ScenarioContext context, int concurrency, int operations)
    {
        int warmUp = GetWarmUp(concurrency, operations);
        var (repo, fileIds) = await context.CreateRepoAsync(warmUp + operations);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, i) => new ValueTask(repo.AddVariantAsync(fileIds[i], "v1", context.Copy)),
            BytesPerOperation = ScenarioContext.SmallFileLength,
            Repo = repo,
        };
    }

    private static async Task<Workload> GetOrAddVariantAsync(ScenarioContext context)
    {
        int operations = context.Pick(20_000, 500);
        int warmUp = GetWarmUp(concurrency: 1, operations);
        var (repo, fileIds) = await context.CreateRepoAsync(context.Pick(5_000, 200), context.PassThrough.WithVariant("v1", context.Copy));

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, i) => new ValueTask(repo.GetOrAddVariantAsync(fileIds[i % fileIds.Length], "v1", context.Copy)),
            Repo = repo,
        };
    }

    private static async Task<Workload> ReplaceVariantAsync(ScenarioContext context)
    {
        int operations = context.Pick(3_000, 100);
        int warmUp = GetWarmUp(concurrency: 1, operations);
        var (repo, fileIds) = await context.CreateRepoAsync(warmUp + operations, context.PassThrough.WithVariant("v1", context.Copy));

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = (_, i) => new ValueTask(repo.ReplaceVariantAsync(fileIds[i], "v1", context.Copy)),
            BytesPerOperation = ScenarioContext.SmallFileLength,
            Repo = repo,
        };
    }

    private static async Task<Workload> RetireVariantsAsync(ScenarioContext context)
    {
        int operations = context.Pick(3_000, 100);
        int warmUp = GetWarmUp(concurrency: 1, operations);

        var pipeline = context.PassThrough.WithVariant("v1", context.Copy).WithVariant("v2", context.Copy).WithVariant("v3", context.Copy);
        var (repo, fileIds) = await context.CreateRepoAsync(warmUp + operations, pipeline);
        string[] variantIds = ["v1", "v2"];

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            RunAsync = async (_, i) => {
                if (await repo.RetireVariantsAsync(fileIds[i], variantIds) != variantIds.Length)
                    throw new InvalidOperationException("Not every variant was retired.");
            },
            Repo = repo,
        };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Clean-up
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<Workload> CleanAsync(ScenarioContext context, int deletionsPerTransaction)
    {
        int operations = context.Pick(3, 1);
        int filesPerOperation = context.Pick(5_000, 200);
        const int warmUp = 1;

        var (repo, fileIds) = await context.CreateRepoAsync((warmUp + operations) * filesPerOperation);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            BeforeAsync = async i => {
                await ScenarioContext.RunSetUpAsync(filesPerOperation / deletionsPerTransaction, transaction => {
                    int start = (i * filesPerOperation) + (transaction * deletionsPerTransaction);
                    return repo.DeleteManyAsync(fileIds.AsMemory(start, deletionsPerTransaction));
                });

                await Task.Delay(DeletionSettlingTime);
            },
            RunAsync = (_, _) => new ValueTask(repo.CleanAsync()),
            FilesPerOperation = filesPerOperation,
            Repo = repo,
            ExpectedFiles = 0,
        };
    }

    private static async Task<Workload> CleanAfterAddsAsync(ScenarioContext context)
    {
        int operations = context.Pick(3, 1);
        int filesPerOperation = context.Pick(5_000, 200);
        const int warmUp = 1;

        var (repo, _) = await context.CreateRepoAsync(fileCount: 0);

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = warmUp,
            BeforeAsync = _ => ScenarioContext.RunSetUpAsync(filesPerOperation, i => repo.AddAsync(context.OpenSmallContent(i), context.PassThrough)),
            RunAsync = (_, _) => new ValueTask(repo.CleanAsync()),
            FilesPerOperation = filesPerOperation,
            Repo = repo,
            ExpectedFiles = (warmUp + operations) * filesPerOperation,
        };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Opening
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<Workload> OpenPopulatedAsync(ScenarioContext context)
    {
        var (directory, _) = await context.GetPopulatedRepoAsync();
        return CreateOpenWorkload(context, directory);
    }

    private static async Task<Workload> OpenAfterAddsAsync(ScenarioContext context)
    {
        Directory.CreateDirectory(context.RepoDirectory);

        await using (var repo = BenchmarkTarget.Create(context.RepoDirectory, isSetUp: true))
        {
            await repo.CreateAsync();

            await ScenarioContext.RunSetUpAsync(
                context.Pick(20_000, 500), i => repo.AddAsync(context.OpenSmallContent(i), context.PassThrough));

            ScenarioContext.ThrowIfCommitFailed(repo);
        }

        return CreateOpenWorkload(context, context.RepoDirectory);
    }

    private static Workload CreateOpenWorkload(ScenarioContext context, string directory)
    {
        IBenchmarkRepo? repo = null;

        return new Workload
        {
            Operations = context.Pick(30, 3),
            WarmUpOperations = context.Pick(3, 1),
            RunAsync = async (_, _) => repo = await ScenarioContext.OpenRepoAsync(directory),
            AfterAsync = async _ => await repo!.DisposeAsync(),
        };
    }

    private static async Task<Workload> OpenUnfinishedAsync(ScenarioContext context, bool isCleaned)
    {
        int fileCount = context.Pick(1_000, 50);
        string directory = context.RepoDirectory;
        IBenchmarkRepo? repo = null;

        Directory.CreateDirectory(directory);

        await using (var created = BenchmarkTarget.Create(directory, isSetUp: true))
            await created.CreateAsync();

        return new Workload
        {
            Operations = context.Pick(8, 2),
            WarmUpOperations = 1,
            BeforeAsync = _ => UnfinishedTransactions.LeaveInNewProcessAsync(directory, fileCount),
            RunAsync = async (_, _) => {
                repo = await ScenarioContext.OpenRepoAsync(directory);

                if (isCleaned)
                    await repo.CleanAsync();
            },
            AfterAsync = async _ => {
                await using (repo!)
                {
                    if (!isCleaned)
                        await repo!.CleanAsync();

                    if (await ScenarioContext.CountFilesAsync(repo!) is not (0, 0))
                        throw new InvalidOperationException("Files of the unfinished transactions are left in the repository.");
                }
            },
        };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Reading
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<Workload> ReadAsync(ScenarioContext context, int concurrency, int operations)
    {
        var (directory, fileIds) = await context.GetPopulatedRepoAsync();
        var repo = await ScenarioContext.OpenRepoAsync(directory);

        // The same order in every pass and version, and none that the file system could profit from.
        new Random(1).Shuffle(fileIds);

        byte[][] buffers = new byte[concurrency][];

        for (int i = 0; i < buffers.Length; i++)
            buffers[i] = new byte[ScenarioContext.SmallFileLength * 2];

        return new Workload
        {
            Operations = operations,
            WarmUpOperations = GetWarmUp(concurrency, operations),
            RunAsync = async (worker, i) => {
                byte[] buffer = buffers[worker];
                await using var stream = await repo.OpenReadAsync(fileIds[i % fileIds.Length]);

                if (await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false) is not ScenarioContext.SmallFileLength)
                    throw new InvalidOperationException("The file does not have the length it was stored with.");
            },
            BytesPerOperation = ScenarioContext.SmallFileLength,
            Repo = repo,
        };
    }

    private static async Task<Workload> EnumerateAsync(ScenarioContext context)
    {
        var (directory, fileIds) = await context.GetPopulatedRepoAsync();
        var repo = await ScenarioContext.OpenRepoAsync(directory);

        return new Workload
        {
            Operations = context.Pick(5, 2),
            WarmUpOperations = 1,
            RunAsync = async (_, _) => {
                if ((await ScenarioContext.CountFilesAsync(repo)).Files != fileIds.Length)
                    throw new InvalidOperationException("The enumeration did not return every file.");
            },
            FilesPerOperation = fileIds.Length,
            Repo = repo,
        };
    }
}
