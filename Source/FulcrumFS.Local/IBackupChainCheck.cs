namespace FulcrumFS;

/// <summary>
/// The look at the chain of a target before anything is destroyed that the chain is believed to hold (the plan's 9.3, steps 1 and 2; see
/// <see cref="RepoBackupTargets"/>).
/// </summary>
internal interface IBackupChainCheck
{
    /// <summary>
    /// Compares a chain with what the repository knows of it. It changes nothing.
    /// </summary>
    /// <param name="target">The target, as the provider gave it for this call.</param>
    /// <param name="request">What the target was asked for.</param>
    /// <param name="expected">What the chain has to be.</param>
    /// <param name="cancellationToken">A token that cancels the check.</param>
    /// <returns>A task that completes once the chain was found to match and its writer has been given up.</returns>
    /// <exception cref="BackupTargetStoppedException">The chain does not match. Nothing may be destroyed on the strength of its cursor.</exception>
    /// <exception cref="BackupTargetException">The chain could not be looked at. With <see cref="BackupTargetErrorKind.LeaseHeld"/> somebody works on it, who is
    /// not waited for.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    Task CheckAsync(BackupTarget target, BackupTargetRequest request, BackupChainPosition expected, CancellationToken cancellationToken);
}
