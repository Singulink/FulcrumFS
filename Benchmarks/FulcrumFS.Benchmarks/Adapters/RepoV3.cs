#if !FULCRUMFS_BASELINE

namespace FulcrumFS.Benchmarks.Adapters;

/// <summary>
/// The operations of FulcrumFS 3.
/// </summary>
internal sealed class RepoV3 : IBenchmarkRepo
{
    private readonly FileRepo _repo;
    private int _scheduledRuns;
    private Exception? _commitFailure;

    public RepoV3(FileRepo repo)
    {
        _repo = repo;
        _repo.TransactionCompletionFailed += (_, failure) => Interlocked.CompareExchange(ref _commitFailure, failure.Exception, null);

        _repo.HousekeepingRunCompleted += (_, result) => {
            if (result.Trigger is FileRepoRunTrigger.Scheduled)
                Interlocked.Increment(ref _scheduledRuns);
        };
    }

    public int ScheduledRuns => Volatile.Read(ref _scheduledRuns);

    public Exception? CommitFailure => Volatile.Read(ref _commitFailure);

    public Task CreateAsync() => _repo.EnsureCreatedAsync();

    public Task OpenAsync() => _repo.EnsureInitializedAsync();

    public async Task<FileId> AddAsync(Stream content, FileProcessingPipeline pipeline)
    {
        await using var transaction = await _repo.BeginTransactionAsync();
        var group = await transaction.AddAsync(content, ".bin", leaveOpen: false, pipeline);
        await transaction.CommitAsync(CommitDatabaseAsync);

        return group.FileId;
    }

    public async Task AddManyAsync(ReadOnlyMemory<byte[]> contents, Memory<FileId> fileIds, FileProcessingPipeline pipeline)
    {
        await using var transaction = await _repo.BeginTransactionAsync();

        for (int i = 0; i < contents.Length; i++)
        {
            var content = new MemoryStream(contents.Span[i], writable: false);
            var group = await transaction.AddAsync(content, ".bin", leaveOpen: false, pipeline);
            fileIds.Span[i] = group.FileId;
        }

        await transaction.CommitAsync(CommitDatabaseAsync);
    }

    public async Task AddWithoutEndingAsync(Stream content, FileProcessingPipeline pipeline)
    {
        var transaction = await _repo.BeginTransactionAsync();
        await transaction.AddAsync(content, ".bin", leaveOpen: false, pipeline);
    }

    public async Task DeleteAsync(FileId fileId)
    {
        await using var transaction = await _repo.BeginTransactionAsync();
        await transaction.DeleteAsync(fileId);
        await transaction.CommitAsync(CommitDatabaseAsync);
    }

    public async Task DeleteManyAsync(ReadOnlyMemory<FileId> fileIds)
    {
        await using var transaction = await _repo.BeginTransactionAsync();

        for (int i = 0; i < fileIds.Length; i++)
            await transaction.DeleteAsync(fileIds.Span[i]);

        await transaction.CommitAsync(CommitDatabaseAsync);
    }

    public async Task DeleteManyStagedAsync(ReadOnlyMemory<FileId> fileIds)
    {
        await using var transaction = await _repo.BeginTransactionAsync();

        for (int i = 0; i < fileIds.Length; i++)
            await transaction.DeleteAsync(fileIds.Span[i]);

        var stage = await transaction.StageAsync();
        await stage.CommitAsync();
    }

    public async Task<Stream> OpenReadAsync(FileId fileId) => await _repo.OpenAsync(fileId, FileAccessPattern.Sequential);

    public async Task AddVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline) =>
        await _repo.AddVariantAsync(fileId, variantId, pipeline);

    public async Task GetOrAddVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline) =>
        await _repo.GetOrAddVariantAsync(fileId, variantId, pipeline);

    public async Task ReplaceVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline) =>
        await _repo.ReplaceVariantAsync(fileId, variantId, pipeline);

    public async Task<int> RetireVariantsAsync(FileId fileId, string[] variantIds) => (await _repo.DeleteVariantsAsync(fileId, variantIds)).Count;

    public async Task CleanAsync()
    {
        var result = await _repo.RunHousekeepingAsync(removeDeletedBefore: DateTimeOffset.UtcNow);

        if (result.Outcome is not FileRepoRunOutcome.Completed)
            throw new InvalidOperationException($"The housekeeping run ended as {result.Outcome}.", result.Failure);
    }

    public IAsyncEnumerable<RepoFileEntry> EnumerateAsync() => _repo.EnumerateFilesAsync();

    public ValueTask DisposeAsync() => _repo.DisposeAsync();

    private static Task CommitDatabaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

#endif
