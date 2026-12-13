namespace FulcrumFS;

/// <summary>
/// Represents the stage of a <see cref="FileRepoTransaction"/>, returned by <see cref="FileRepoTransaction.StageAsync(CancellationToken)"/> for a
/// database commit that the caller makes itself. The hooks around that database commit end the staging through it.
/// </summary>
/// <remarks>
/// See <see cref="IFileRepoStage"/>.
/// </remarks>
public sealed class FileRepoStage : IFileRepoStage
{
    private readonly RepoTransactionStage _stage;

    internal FileRepoStage(RepoTransactionStage stage)
    {
        _stage = stage;
    }

    /// <summary>
    /// Gets the stage that this one is built over, for the tests.
    /// </summary>
    internal RepoTransactionStage Stage => _stage;

    /// <inheritdoc/>
    public Task CommitAsync() => FileRepoTransaction.IgnoreResultAsync(_stage.CommitAsync());

    /// <inheritdoc/>
    public void ReportFailure(Exception exception) => _stage.ReportFailure(exception);

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        return FileRepoTransaction.IgnoreResultAsync(_stage.RollbackAsync(cancellationToken));
    }
}
