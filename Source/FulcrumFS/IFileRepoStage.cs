namespace FulcrumFS;

/// <summary>
/// Represents the stage of an <see cref="IFileRepoTransaction"/>, returned by <see cref="IFileRepoTransaction.StageAsync(CancellationToken)"/> for a
/// database commit that the caller makes itself. The hooks around that database commit end the staging through it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The staging ends through the stage in one of three ways:</b> <see cref="CommitAsync"/> says that the database commit happened;
/// <see cref="ReportFailure(Exception)"/> says that it failed with an exception, and leaves the stage open, so that a retry can still commit it; and
/// <see cref="RollbackAsync(CancellationToken)"/> says that the database did not commit, and rolls the transaction back.</para>
/// <para>
/// <b>Call <see cref="IFileRepoTransaction.StageAsync(CancellationToken)"/> before every attempt at the database commit, and report each failed attempt
/// once.</b> The repository cannot see the attempts a framework makes: it notes one each time the stage is asked for. Do not report the failures of a
/// retrying strategy that retries without passing the hooks: a failure reported as certain after an attempt that landed rolls back files that a committed
/// row references.</para>
/// <para>
/// A stage belongs to one staging, and a stage kept from an earlier batch cannot commit or roll back a later one. While the stage is open, the commit
/// calls of the transaction itself throw. A rollback or a dispose of the transaction ends the staging as it ends any staged transaction. The stage is not
/// disposable: dropping it does nothing, and it counts as an attempt whose outcome is unknown.</para>
/// </remarks>
public interface IFileRepoStage
{
    /// <summary>
    /// Commits the staging: the database commit has happened.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Once called, the commit does not throw a failure of its own and observes no cancellation. A commit that cannot be completed leaves the
    /// transaction's files to be resolved against the database, which holds the commit, and is reported through
    /// <see cref="IFileRepo.TransactionCompletionFailed"/>. An exception that a handler of that event throws comes out of this call and undoes nothing.
    /// A commit of a staging whose session has ended tries once to reach the repository, and can wait for that for as long as an operation does.
    /// </para>
    /// <para>
    /// A staging that ended while its database commit may have happened is still committed by this call. A staging that was rolled back on the grounds
    /// that its database commit did not happen is not: the call then throws and commits nothing.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The staging was rolled back on the grounds that the database commit did not happen. Nothing was
    /// committed.</exception>
    /// <exception cref="InvalidOperationException">The staging has been committed through this stage already, or the database commit of a later batch
    /// of the transaction is running.</exception>
    Task CommitAsync();

    /// <summary>
    /// Reports that an attempt at the database commit failed with the specified exception. The stage stays open, so a retry can still commit it.
    /// </summary>
    /// <param name="exception">The exception that the database commit failed with.</param>
    /// <remarks>
    /// <para>
    /// What the report says is remembered for a rollback or a dispose of the transaction: an exception that is known to mean that the database did not
    /// commit leaves the staging certainly not committed, and any other makes its outcome unknown. A report ends the attempt that was noted last, so report
    /// each failed attempt once, before the next call to <see cref="IFileRepoTransaction.StageAsync(CancellationToken)"/>.</para>
    /// <para>
    /// It never throws for the state of the staging, since a failure hook must not throw over the database's own exception, and on a staging that has
    /// ended it does nothing. It waits for nothing and raises no event.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    void ReportFailure(Exception exception);

    /// <summary>
    /// Rolls the staging back: the caller knows that the database did not commit, as a hook that reports a rollback of the database does.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call while it waits for another call on the transaction to finish. Nothing
    /// is done then.</param>
    /// <remarks>
    /// <para>
    /// <b>This is the only call that rolls a staged transaction back on the caller's word alone.</b> A framework that retried before it reported a
    /// rollback may have committed: a retrying execution strategy inside the database commit can turn a commit that landed into a failure that looks like
    /// a rollback. Where one is in use, report the failure instead (<see cref="ReportFailure(Exception)"/>).</para>
    /// <para>
    /// The transaction is finished afterwards, and no commit is honoured for the staging. A staging that had ended before the call is not rolled back by
    /// it, and the call does not throw: the caller's word is kept all the same, and a later <see cref="CommitAsync"/> on the stage is refused.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The staging has been committed through this stage, or the database commit of a later batch of the
    /// transaction is running. Nothing was done.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled while the call waited for another call on the transaction.</exception>
    Task RollbackAsync(CancellationToken cancellationToken = default);
}
