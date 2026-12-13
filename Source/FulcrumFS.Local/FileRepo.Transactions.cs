namespace FulcrumFS;

/// <content>
/// Beginning a transaction. The transaction is <see cref="FileRepoTransaction"/>, over <see cref="RepoTransaction"/>.
/// </content>
public sealed partial class FileRepo
{
    /// <inheritdoc cref="IFileRepo.BeginTransactionAsync"/>
    public ValueTask<FileRepoTransaction> BeginTransactionAsync()
    {
        // SEAM (slice A4.6): a FileRepoTransaction over _transactions.Begin(). It does no I/O, so it neither opens the repository nor raises anything.
        throw new NotImplementedException();
    }

    /// <inheritdoc/>
    async ValueTask<IFileRepoTransaction> IFileRepo.BeginTransactionAsync() => await BeginTransactionAsync().ConfigureAwait(false);
}
