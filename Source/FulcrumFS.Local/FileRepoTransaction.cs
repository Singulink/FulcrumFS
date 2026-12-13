namespace FulcrumFS;

/// <summary>
/// Represents a transaction of a <see cref="FileRepo"/>: adds and deletions of main files that take effect together when the transaction is committed
/// around the application's database commit.
/// </summary>
/// <remarks>
/// <para>
/// See <see cref="IFileRepoTransaction"/> for the commit model. The members that return local types, such as <see cref="RepoFileGroupInfo"/> with its
/// paths, implement the interface members explicitly.</para>
/// <para>
/// <b>Each call opens the repository</b> if it needs the repository's lock and the instance does not hold it, as every operation does: an add, a
/// deletion, a staging and a commit wait for the lock for up to <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>. An add and a deletion that
/// cannot have it throw a <see cref="TimeoutException"/>, or what the attempt failed with where trying again does not mend it, such as a
/// <see cref="NotSupportedException"/> for a repository of a format that this library cannot own; a staging and a commit throw a
/// <see cref="RepoTransactionStagingException"/> around it. A call whose session ended while it waited throws a
/// <see cref="RepoTransactionFinishedException"/> instead. A rollback and a dispose never wait for the lock.</para>
/// <para>
/// <b>Once the repository is disposed,</b> every transaction of it has ended with its session: an add, a deletion, a staging and a commit throw a
/// <see cref="RepoTransactionFinishedException"/> whose reason is <see cref="RepoTransactionEndReason.SessionEnded"/>, or
/// <see cref="RepoTransactionEndReason.Lost"/> for a transaction that was staged, and a rollback or a dispose does nothing. A rollback that is made
/// while the dispose of the repository is still under way can still roll the transaction back.</para>
/// <para>
/// <b>A rollback raises no corruption event:</b> the rollback of a local repository reads no file group, so it finds no corruption, and the remark
/// of <see cref="IFileRepoTransaction.RollbackAsync"/> about a handler's exception never applies to it.</para>
/// </remarks>
public sealed class FileRepoTransaction : IFileRepoTransaction
{
    private readonly RepoTransaction _transaction;

    internal FileRepoTransaction(FileRepo repository, RepoTransaction transaction)
    {
        Repository = repository;
        _transaction = transaction;
    }

    /// <inheritdoc cref="IFileRepoTransaction.Repository"/>
    public FileRepo Repository { get; }

    /// <inheritdoc/>
    IFileRepo IFileRepoTransaction.Repository => Repository;

    /// <summary>
    /// Gets the transaction that this one is built over, for the tests.
    /// </summary>
    internal RepoTransaction Transaction => _transaction;

    /// <inheritdoc cref="IFileRepoTransaction.AddAsync(FileStream, bool, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<RepoFileGroupInfo> AddAsync(
        FileStream stream,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return _transaction.AddAsync(stream, leaveOpen, pipeline, cancellationToken);
    }

    /// <inheritdoc cref="IFileRepoTransaction.AddAsync(Stream, string, bool, IFileProcessingPipelineSelector, CancellationToken)"/>
    public TaskWithProgress<RepoFileGroupInfo> AddAsync(
        Stream stream,
        string extension,
        bool leaveOpen,
        IFileProcessingPipelineSelector pipeline,
        CancellationToken cancellationToken = default)
    {
        return _transaction.AddAsync(stream, extension, leaveOpen, pipeline, cancellationToken);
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
    public Task DeleteAsync(FileId fileId, CancellationToken cancellationToken = default)
    {
        return _transaction.DeleteAsync(fileId, cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public Task<bool> TryDeleteAsync(FileId fileId, CancellationToken cancellationToken = default)
    {
        return _transaction.TryDeleteAsync(fileId, cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public Task CommitAsync(Func<CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default)
    {
        return IgnoreResultAsync(_transaction.CommitAsync(databaseCommit, cancellationToken));
    }

    /// <inheritdoc/>
    public Task CommitAsync<TState>(TState state, Func<TState, CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default)
    {
        return IgnoreResultAsync(_transaction.CommitAsync(state, databaseCommit, cancellationToken));
    }

    /// <inheritdoc/>
    public Task CommitWithoutDatabaseAsync(CancellationToken cancellationToken = default)
    {
        return IgnoreResultAsync(_transaction.CommitWithoutDatabaseAsync(cancellationToken));
    }

    /// <inheritdoc cref="IFileRepoTransaction.StageAsync(CancellationToken)"/>
    public async Task<FileRepoStage> StageAsync(CancellationToken cancellationToken = default)
    {
        return (await _transaction.StageAsync(cancellationToken).ConfigureAwait(false)).Public;
    }

    /// <inheritdoc/>
    async Task<IFileRepoStage> IFileRepoTransaction.StageAsync(CancellationToken cancellationToken) =>
        await StageAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        return IgnoreResultAsync(_transaction.RollbackAsync(cancellationToken));
    }

    /// <summary>
    /// Disposes the transaction, which ends it as <see cref="RollbackAsync(CancellationToken)"/> does, and never throws.
    /// </summary>
    public ValueTask DisposeAsync() => _transaction.DisposeAsync();

    // What a commit or a rollback came to is the internal layer's, and not part of the public contract. The call is made before this is: an
    // argument that the internal call refuses at once is thrown by the public call, and not through its task.
    internal static async Task IgnoreResultAsync<T>(ValueTask<T> task) => await task.ConfigureAwait(false);
}
