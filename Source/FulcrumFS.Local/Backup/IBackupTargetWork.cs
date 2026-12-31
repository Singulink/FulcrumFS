namespace FulcrumFS.Backup;

/// <summary>
/// The work for one target: what the worker of a target does on it (the plan's 7.1, step 8). The workers (see <see cref="RepoBackupTargets"/>) decide when it is
/// made, ask the provider for the target, and see to it that there is never more than one pass for one target; this makes it.
/// </summary>
/// <remarks>
/// <para>
/// One object serves every target of the instance, and passes for different targets run at the same time. It keeps nothing about a target between two
/// calls that a later one relies on: the state is on the target and in the cursor and the base file.</para>
/// <para>
/// <b>The code of the host</b> (the target, and what the target calls) runs inside these calls. They are made with no lock held and outside every run, and
/// nothing waits for one that was cancelled, except the next pass for the same target. An implementation observes the token wherever a target can keep it
/// waiting.</para>
/// </remarks>
internal interface IBackupTargetWork
{
    /// <summary>
    /// Makes one pass: checks the chain, writes the values of the policy to it where they differ, trims it if a trim is due, and applies the change sets after
    /// the cursor up to <see cref="BackupTargetPass.Through"/> and no further. For a target without a cursor it makes the base of a new chain, or goes on
    /// with the one that is under way, and then applies up to the same run.
    /// </summary>
    /// <param name="target">The target, as the provider gave it for this pass.</param>
    /// <param name="pass">The pass: what is to be done, and the only way to what a pass changes in the repository, which is the gate.</param>
    /// <param name="cancellationToken">The token of the pass (see <see cref="BackupTargetPass.CancellationToken"/>).</param>
    /// <returns>A task that completes once the cursor is at the last change set of the pass and the writer of the chain has been given up.</returns>
    /// <exception cref="BackupTargetStoppedException">The chain failed the check, and nothing was written to it or trimmed from it; or it turned out to have
    /// the plan or the manifest of another change set when that of an apply was committed.</exception>
    /// <exception cref="OperationCanceledException">The pass was cancelled.</exception>
    /// <exception cref="Exception">Anything else is a failure, which a later pass tries again.</exception>
    Task MakePassAsync(BackupTarget target, BackupTargetPass pass, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the highest run number that a target holds for the repository: that of the newest committed manifest of all its chains there, closed ones
    /// included (the plan's 9.2). It takes no writer of a chain.
    /// </summary>
    /// <returns>The number, or zero if the target holds no backup of the repository.</returns>
    Task<long> GetHighestRunAsync(BackupTarget target, BackupTargetRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Closes a chain that gets no more backups (the plan's 9.1). A chain that is closed already, or is not there, is no failure.
    /// </summary>
    Task CloseChainAsync(BackupTarget target, BackupTargetRequest request, Guid chainId, CancellationToken cancellationToken);
}
