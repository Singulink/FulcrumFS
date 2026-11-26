namespace FulcrumFS.Journal;

/// <summary>
/// The result of <see cref="JournalEngine.CommitAsync"/>.
/// </summary>
/// <param name="Outcome">What the commit came to.</param>
/// <param name="Error">The failure of the late commit, for <see cref="JournalCommitOutcome.LateCommitFailed"/>.</param>
internal readonly record struct JournalCommitResult(JournalCommitOutcome Outcome, Exception? Error = null)
{
    /// <summary>
    /// Gets a value indicating whether the commit stands as far as the caller is concerned, whatever became of its line.
    /// </summary>
    public bool IsCommitted => Outcome is not JournalCommitOutcome.TransactionEnded;

    /// <summary>
    /// Gets a value indicating whether the commit stands and its completion failed: the late commit failed. The caller then raises the event that
    /// reports a transaction whose completion failed.
    /// </summary>
    public bool CompletionFailed => Outcome is JournalCommitOutcome.LateCommitFailed;
}

/// <summary>
/// What a commit came to. Each outcome says one thing: whether the commit stands, whether its line is in the journal, and whether the caller has a
/// failure of completion to report.
/// </summary>
internal enum JournalCommitOutcome
{
    /// <summary>
    /// The commit stands and nothing is left to do: its line is appended in the transaction's own session, and has had its confirmed flush if the
    /// transaction holds a deletion. The transaction is <see cref="JournalTransactionState.Committed"/>.
    /// </summary>
    Committed,

    /// <summary>
    /// The commit stands, and its line was written as a late commit: for a transaction that had become lost, or whose session had ended, or whose
    /// line could not be written or confirmed in its own session. Nothing failed as far as the caller is concerned, and no event is raised.
    /// </summary>
    CommittedLate,

    /// <summary>
    /// The commit stands for its caller, and its line could not be written: the late commit, which is tried once, failed at the take of the lock,
    /// at its append or at its confirmation. The transaction stays lost, its files are indeterminate until a run resolves them against the
    /// database, which holds the commit, and nothing more is tried. <see cref="JournalCommitResult.Error"/> holds the failure. The caller raises
    /// the event that reports a transaction whose completion failed, and does not treat the commit as failed.
    /// </summary>
    LateCommitFailed,

    /// <summary>
    /// The commit is refused and nothing was done, because the transaction was ended in a way that leaves no database commit to honour: a session
    /// start found it not staged, it was rolled back, or a rollback of it was accepted, whatever that rollback came to. The state of the
    /// transaction says where it stands. A transaction that is lost gets this only if a rollback of it had been accepted on the grounds that it
    /// did not commit (see <see cref="JournalTransaction.RollbackAccepted"/>); the commit of any other lost transaction is honoured.
    /// </summary>
    TransactionEnded,
}
