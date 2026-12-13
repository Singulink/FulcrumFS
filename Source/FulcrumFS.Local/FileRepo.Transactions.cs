namespace FulcrumFS;

/// <content>
/// Beginning a transaction. The transaction is <see cref="FileRepoTransaction"/>, over <see cref="RepoTransaction"/>.
/// </content>
public sealed partial class FileRepo
{
    /// <inheritdoc cref="IFileRepo.BeginTransactionAsync"/>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The instance is read-only (see <see cref="OpenReadOnly"/>).</exception>
    public ValueTask<FileRepoTransaction> BeginTransactionAsync()
    {
        // Reported through the task, as every asynchronous operation reports it (see ThrowIfDisposed): this method is not async, since it does no
        // I/O and has nothing to await.
        if (RefuseIfReadOnly() is { } refusal)
            return ValueTask.FromException<FileRepoTransaction>(refusal);

        if (Owner.IsDisposed)
            return ValueTask.FromException<FileRepoTransaction>(new ObjectDisposedException(RepoOwner.DisposedObjectName));

        // The transaction enters the repository at its first add, deletion or staging, and each of its calls opens the repository and raises
        // what is queued by itself (see RepoTransaction). So this neither opens the repository nor raises anything.
        return new(new FileRepoTransaction(this, Transactions.Begin()));
    }

    /// <inheritdoc/>
    async ValueTask<IFileRepoTransaction> IFileRepo.BeginTransactionAsync() => await BeginTransactionAsync().ConfigureAwait(false);
}
