#if FULCRUMFS_BASELINE

namespace FulcrumFS.Benchmarks.Adapters;

/// <summary>
/// The operations of FulcrumFS 2.3.
/// </summary>
internal sealed class RepoV2 : IBenchmarkRepo
{
    private readonly FileRepo _repo;
    private Exception? _commitFailure;

    public RepoV2(FileRepo repo)
    {
        _repo = repo;

        _repo.TransactionCompletionFailed += failure => {
            Interlocked.CompareExchange(ref _commitFailure, failure.Exception, null);
            return Task.CompletedTask;
        };
    }

    public int ScheduledRuns => 0;

    public Exception? CommitFailure => Volatile.Read(ref _commitFailure);

    public Task CreateAsync()
    {
        _repo.EnsureCreated();
        return Task.CompletedTask;
    }

    public Task OpenAsync()
    {
        _repo.EnsureInitialized();
        return Task.CompletedTask;
    }

    public async Task<FileId> AddAsync(Stream content, FileProcessingPipeline pipeline)
    {
        await using var transaction = await _repo.BeginTransactionAsync();
        var group = await transaction.AddAsync(content, ".bin", leaveOpen: false, pipeline);
        await transaction.CommitAsync();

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

        await transaction.CommitAsync();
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
        await transaction.CommitAsync();
    }

    public async Task DeleteManyAsync(ReadOnlyMemory<FileId> fileIds)
    {
        await using var transaction = await _repo.BeginTransactionAsync();

        for (int i = 0; i < fileIds.Length; i++)
            await transaction.DeleteAsync(fileIds.Span[i]);

        await transaction.CommitAsync();
    }

    public async Task DeleteManyStagedAsync(ReadOnlyMemory<FileId> fileIds)
    {
        await using var transaction = await _repo.BeginStagedTransactionAsync();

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

    public Task ReplaceVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline) =>
        throw new NotSupportedException("FulcrumFS 2.3 cannot replace a variant.");

    public async Task<int> RetireVariantsAsync(FileId fileId, string[] variantIds) => (await _repo.DeleteVariantsAsync(fileId, variantIds)).Count;

    // No scenario has a file that a transaction left unfinished and that an application would keep, so the callback always answers the same.
    public Task CleanAsync() => _repo.CleanAsync(TimeSpan.Zero, static _ => IndeterminateResolution.Delete);

    public IAsyncEnumerable<RepoFileEntry> EnumerateAsync() => _repo.EnumerateFilesAsync();

    public ValueTask DisposeAsync()
    {
        _repo.Dispose();
        return ValueTask.CompletedTask;
    }
}

#endif
