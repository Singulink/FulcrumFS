namespace FulcrumFS;

/// <summary>
/// The stage of a transaction of a format version 3 repository: what <see cref="RepoTransaction.StageAsync"/> hands out for a database commit that
/// the caller makes itself, as a framework that owns the database commit and offers only hooks around it does. The hooks end the staging through
/// it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The staging has three ways to end through the stage:</b> <see cref="CommitAsync"/> says that the database commit happened;
/// <see cref="ReportFailure"/> says that it failed with an exception, and leaves the stage open, exactly as a database commit delegate that threw
/// leaves its transaction staged; and <see cref="RollbackAsync"/> says that the database did not commit, and rolls the transaction back.</para>
/// <para>
/// <b>A stage belongs to one staging.</b> A stage whose staging was committed throws for every call but a report, so a stage that is kept from
/// an earlier batch cannot commit or roll back a later one. A staging that ended in any other way leaves its stage with this:</para>
/// <list type="bullet">
/// <item><see cref="CommitAsync"/> on a staging that ended as lost is written as a late commit and returns, whoever ended it: the end of its
/// session, a housekeeping run, or a rollback or a dispose of the transaction while a database commit may have happened. Not if a rollback of
/// the staging was asked for on the grounds that its database commit did not happen, which commits nothing and throws.</item>
/// <item><see cref="RollbackAsync"/> on a staging that has ended throws nothing and rolls nothing back. Its word that the database did not
/// commit is kept, so no commit is honoured for the staging after it.</item>
/// <item><see cref="ReportFailure"/> on a staging that has ended does nothing.</item>
/// </list>
/// <para>
/// <b>Call <see cref="RepoTransaction.StageAsync"/> before every attempt at the database commit, and report each failed attempt once.</b> The
/// library cannot see the attempts a framework makes. It notes one each time the stage is asked for, and a failure reported as definite holds
/// only until the next one. A report does not say which attempt it is for: it ends the attempt that was noted last. Do not report the failures
/// of a retrying strategy that retries without passing the hooks: a failure that it reports as definite after an attempt that landed rolls
/// back files that a committed row references.</para>
/// <para>
/// <b>Every database commit made for one staging, retries included, must be final within the longest database commit</b>, counted from the
/// last call to <see cref="RepoTransaction.StageAsync"/>. <see cref="ReportFailure"/> does not restart that time. A staging that is left for
/// longer is ended as lost by a run.</para>
/// <para>
/// While the stage is open, the commit calls of the transaction itself throw. A rollback and a dispose of the transaction end the staging as
/// they end any staged transaction: rolled back if the library knows that no attempt can have committed, and lost otherwise. A stage that is
/// given no report counts as an attempt whose outcome is unknown. The stage is not disposable: dropping it does nothing.</para>
/// <para>
/// Internal: <see cref="FileRepoStage"/> is the public stage, built on this one.</para>
/// </remarks>
internal sealed class RepoTransactionStage
{
    private readonly RepoTransaction _transaction;
    private volatile bool _isCommitted;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionStage"/> class for the current staging of a transaction.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="journal">The journal transaction of the batch that is staged, or <see langword="null"/> for a batch with nothing added and
    /// nothing deleted, which never reaches the journal.</param>
    internal RepoTransactionStage(RepoTransaction transaction, JournalTransaction? journal)
    {
        _transaction = transaction;
        Journal = journal;
        Public = new FileRepoStage(this);
    }

    /// <summary>
    /// Gets the transaction that the stage belongs to.
    /// </summary>
    public RepoTransaction Transaction => _transaction;

    /// <summary>
    /// Gets the public stage over this one. It is made with this one, which the transaction makes once for each staging under its lock, so the
    /// public transaction hands out the same stage for the same staging.
    /// </summary>
    public FileRepoStage Public { get; }

    /// <summary>
    /// Gets or sets a value indicating whether the staging has been committed through this stage, in its own session or as a late commit. It is
    /// set under the lock of the transaction and never cleared.
    /// </summary>
    public bool IsCommitted
    {
        get => _isCommitted;
        internal set => _isCommitted = value;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the staging has been rolled back through this stage, on the caller's word that the database did not
    /// commit. It is set and read under the lock of the transaction and never cleared. The journal keeps that word for a batch with something in it
    /// (see <see cref="JournalTransaction.RollbackAccepted"/>); for a batch with nothing in it this is all that keeps it.
    /// </summary>
    public bool IsRolledBack { get; internal set; }

    /// <summary>
    /// Gets the journal transaction of the staging, or <see langword="null"/> for a batch with nothing added and nothing deleted. For the
    /// transaction and the tests.
    /// </summary>
    internal JournalTransaction? Journal { get; }

    /// <summary>
    /// Commits the staging: the database commit has happened.
    /// </summary>
    /// <returns>What the journal's commit came to. The commit stands whatever the outcome (see <see cref="JournalCommitOutcome"/>). For
    /// <see cref="JournalCommitOutcome.LateCommitFailed"/> the call has raised the completion-failed event.</returns>
    /// <remarks>
    /// <para>
    /// <b>Once called, the commit does not fail loudly:</b> it observes no cancellation, and makes no take of the lock in the transaction's own
    /// session, as the commit after a database commit delegate does (see
    /// <see cref="RepoTransaction.CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>). If its line cannot be written in that
    /// session, it is written as a late commit, which is tried once. The transaction is then free for its next batch, unless a call on it has
    /// finished it meanwhile.</para>
    /// <para>
    /// <b>On a staging that ended as lost</b> it is a late commit, whoever ended it. <b>Not after a rollback that was asked for on the grounds
    /// that the database commit did not happen</b>: <see cref="RollbackAsync"/>, also one that found the staging ended already, or a rollback
    /// or a dispose of the transaction while every attempt was known not to have committed, whatever that rollback came to. No attempt can have
    /// been in flight then, and honoured, the commit could carry out the deletions of a transaction whose database commit did not happen.</para>
    /// <para>
    /// <b>A batch with nothing added and nothing deleted</b> has nothing to write, and its commit returns however its staging ended, but after
    /// <see cref="RollbackAsync"/>: the journal never saw the staging, so a rollback or a dispose of the transaction knows nothing of its attempts,
    /// and only the stage's own rollback is the caller's word.</para>
    /// <para>
    /// <b>Removal at commit</b> as for the commit around a database commit, a late commit included: under
    /// <see cref="DeletedFileRemoval.AtCommit"/> and while no backup policy is attached, a commit that stands and whose line has had its confirmed
    /// flush removes the groups of the files it deleted, once the transaction's lock is released and before anything is raised.</para>
    /// <para>
    /// <b>Events</b> as for the commit around a database commit: what is queued once the transaction's lock is released, and then the
    /// completion that failed, whose handler's exception comes out of this call and undoes nothing.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The staging ended through a rollback that was asked for on the grounds that the database
    /// commit did not happen. Nothing was committed.</exception>
    /// <exception cref="InvalidOperationException">The staging has been committed through this stage already, or the database commit of a
    /// later batch of the transaction is running.</exception>
    public ValueTask<JournalCommitResult> CommitAsync() => _transaction.CommitStageAsync(this);

    /// <summary>
    /// Reports that the database commit failed with the specified exception. What the classifier says about it is remembered, and the stage stays
    /// open, so a retry can still commit it.
    /// </summary>
    /// <param name="exception">The exception that the database commit failed with.</param>
    /// <remarks>
    /// <para>
    /// A staging starts as certainly not committed, and the attempt that each call to <see cref="RepoTransaction.StageAsync"/> notes ends here:
    /// with an exception that the classifier calls definite, the staging stays certainly not committed; with any other end it is unknown for the
    /// rest of the staging, and a rollback or a dispose makes the transaction lost. A cancellation is never asked about, and nothing is definite
    /// without a classifier.</para>
    /// <para>
    /// <b>Report each failed attempt once, before the next call to <see cref="RepoTransaction.StageAsync"/>.</b> A report ends the attempt that
    /// was noted last, whichever attempt its exception came from. A second report for one attempt that arrives after the next attempt was noted
    /// ends that attempt while its database commit is still running, and a definite one then lets a rollback or a dispose roll back a staging
    /// that is about to commit.</para>
    /// <para>
    /// <b>It never throws for the state of the staging,</b> since a failure hook must not throw over the database's own exception. On a staging
    /// that has ended it does nothing. It waits for nothing: it does not wait for another call on the transaction. It raises no event either,
    /// since a handler is the application's code and a failure hook may run inside the framework's own locks: what is queued waits for the next
    /// call.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public void ReportFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _transaction.ReportStageFailure(this, exception);
    }

    /// <summary>
    /// Rolls the staging back: the caller knows that the database did not commit, as a hook that reports a rollback of the database does.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the call while it waits for another call on the transaction to finish, which is the only
    /// time a cancellation is thrown. After that it cancels the waits of the rollback for the locks of the files it removes, which then leaves
    /// the rest to a housekeeping run and says so in its result.</param>
    /// <returns>What the journal's rollback came to (see <see cref="JournalRollbackOutcome"/>).</returns>
    /// <remarks>
    /// <para>
    /// <b>This is the only call that rolls a staged transaction back on the caller's word alone.</b> A framework that retried before it reported
    /// a rollback may have committed: a retrying execution strategy inside the database commit can turn a commit that landed into a failure that
    /// looks like a rollback. Where one is in use, report the failure instead (<see cref="ReportFailure"/>).</para>
    /// <para>
    /// The transaction is finished afterwards, as after <see cref="RepoTransaction.RollbackAsync"/>, and no commit is honoured for the staging,
    /// whatever the rollback came to: also when its session ends before the rollback could act, and the next session start decides.</para>
    /// <para>
    /// <b>A staging that had ended before the call is not rolled back by it, and the call does not throw,</b> as no rollback of a finished
    /// transaction does: the result says how the staging ended. Where it ended as lost, by the end of its session, a housekeeping run, or a
    /// rollback or a dispose of the transaction, the caller's word is kept all the same, and a commit that this stage still makes is refused.
    /// The transaction stays lost, with its files kept, until it is resolved against the database.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The staging has been committed through this stage, or the database commit of a later batch of
    /// the transaction is running. Nothing was done.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled while the call waited for another call on the transaction. Nothing was
    /// done.</exception>
    public ValueTask<JournalRollbackResult> RollbackAsync(CancellationToken cancellationToken = default)
    {
        return _transaction.RollbackStageAsync(this, cancellationToken);
    }
}
