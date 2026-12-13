namespace FulcrumFS;

/// <summary>
/// Represents a transaction of a <see cref="FileRepo"/>: adds and deletions of main files that take effect together when the transaction is committed
/// around the application's database commit.
/// </summary>
/// <remarks>
/// See <see cref="IFileRepoTransaction"/> for the commit model. The members that return local types, such as <see cref="RepoFileGroupInfo"/> with its
/// paths, implement the interface members explicitly.
/// </remarks>
// SEAM (slice A4.6): every member below is built over RepoTransaction, which the constructor takes then.
public sealed class FileRepoTransaction : IFileRepoTransaction
{
    internal FileRepoTransaction(FileRepo repository)
    {
        Repository = repository;
    }

    /// <inheritdoc cref="IFileRepoTransaction.Repository"/>
    public FileRepo Repository { get; }

    /// <inheritdoc/>
    IFileRepo IFileRepoTransaction.Repository => Repository;

    /// <inheritdoc cref="IFileRepoTransaction.AddAsync(FileStream, bool, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<RepoFileGroupInfo> AddAsync(
        FileStream stream,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc cref="IFileRepoTransaction.AddAsync(Stream, string, bool, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<RepoFileGroupInfo> AddAsync(
        Stream stream,
        string extension,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    TaskWithProgress<IRepoFileGroup> IFileRepoTransaction.AddAsync(
        FileStream stream,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IRepoFileGroup>.Upcast(AddAsync(stream, leaveOpen, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    TaskWithProgress<IRepoFileGroup> IFileRepoTransaction.AddAsync(
        Stream stream,
        string extension,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken)
    {
        return TaskWithProgress<IRepoFileGroup>.Upcast(AddAsync(stream, extension, leaveOpen, pipeline, cancellationToken));
    }

    /// <inheritdoc/>
    public Task DeleteAsync(FileId fileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc/>
    public Task<bool> TryDeleteAsync(FileId fileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc/>
    public Task CommitAsync(Func<CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    public Task CommitAsync<TState>(TState state, Func<TState, CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    public Task CommitWithoutDatabaseAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc cref="IFileRepoTransaction.StageAsync(CancellationToken)"/>
    public Task<FileRepoStage> StageAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc/>
    async Task<IFileRepoStage> IFileRepoTransaction.StageAsync(CancellationToken cancellationToken) =>
        await StageAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <summary>
    /// Disposes the transaction, which ends it as <see cref="RollbackAsync(CancellationToken)"/> does, and never throws.
    /// </summary>
    public ValueTask DisposeAsync() => throw new NotImplementedException();
}
