namespace FulcrumFS;

/// <summary>
/// Represents the stage of a <see cref="FileRepoTransaction"/>, returned by <see cref="FileRepoTransaction.StageAsync(CancellationToken)"/> for a
/// database commit that the caller makes itself. The hooks around that database commit end the staging through it.
/// </summary>
/// <remarks>
/// See <see cref="IFileRepoStage"/>.
/// </remarks>
// SEAM (slice A4.6): every member below is built over RepoTransactionStage, which the constructor takes then.
public sealed class FileRepoStage : IFileRepoStage
{
    internal FileRepoStage()
    {
    }

    /// <inheritdoc/>
    public Task CommitAsync() => throw new NotImplementedException();

    /// <inheritdoc/>
    public void ReportFailure(Exception exception) => throw new NotImplementedException();

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
}
