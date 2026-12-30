namespace FulcrumFS.Benchmarks.Adapters;

/// <summary>
/// The repository operations that the scenarios use, with one implementation for each version of FulcrumFS. The scenarios are written once against it. Every
/// method that ends a transaction makes the calls that an application of that version makes, with nothing to do between them where a database would commit.
/// </summary>
internal interface IBenchmarkRepo : IAsyncDisposable
{
    /// <summary>
    /// Gets the number of housekeeping runs that the repository has made by itself, which happen beside whatever is being measured.
    /// </summary>
    int ScheduledRuns { get; }

    /// <summary>
    /// Gets what a commit failed with, or <see langword="null"/>. Neither version throws from a commit that could not be completed: it raises an event.
    /// </summary>
    Exception? CommitFailure { get; }

    Task CreateAsync();

    Task OpenAsync();

    /// <summary>
    /// Adds one file in a transaction of its own and commits it.
    /// </summary>
    Task<FileId> AddAsync(Stream content, FileProcessingPipeline pipeline);

    /// <summary>
    /// Adds files in one transaction, commits it and stores the IDs of the files.
    /// </summary>
    Task AddManyAsync(ReadOnlyMemory<byte[]> contents, Memory<FileId> fileIds, FileProcessingPipeline pipeline);

    /// <summary>
    /// Adds a file in a transaction that is neither committed, rolled back nor disposed.
    /// </summary>
    Task AddWithoutEndingAsync(Stream content, FileProcessingPipeline pipeline);

    /// <summary>
    /// Deletes one file in a transaction of its own and commits it.
    /// </summary>
    Task DeleteAsync(FileId fileId);

    /// <summary>
    /// Deletes files in one transaction and commits it.
    /// </summary>
    Task DeleteManyAsync(ReadOnlyMemory<FileId> fileIds);

    /// <summary>
    /// Deletes files in one transaction, stages it and commits the stage.
    /// </summary>
    Task DeleteManyStagedAsync(ReadOnlyMemory<FileId> fileIds);

    Task<Stream> OpenReadAsync(FileId fileId);

    Task AddVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline);

    Task GetOrAddVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline);

    /// <summary>
    /// Replaces a variant while its old content stays readable.
    /// </summary>
    /// <exception cref="NotSupportedException">The version has no such operation (see <see cref="BenchmarkTarget.CanReplaceVariants"/>).</exception>
    Task ReplaceVariantAsync(FileId fileId, string variantId, FileProcessingPipeline pipeline);

    /// <summary>
    /// Retires variants of a file and returns how many were retired.
    /// </summary>
    Task<int> RetireVariantsAsync(FileId fileId, string[] variantIds);

    /// <summary>
    /// Removes every file whose deletion has committed, and every file of a transaction that a process left unfinished.
    /// </summary>
    Task CleanAsync();

    IAsyncEnumerable<RepoFileEntry> EnumerateAsync();
}
