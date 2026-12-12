namespace FulcrumFS.Journal;

/// <summary>
/// The result of <see cref="JournalEngine.RollbackAsync"/>.
/// </summary>
/// <param name="Outcome">What the rollback came to.</param>
/// <param name="Error">The first failure the rollback met, if there was one, or the cancellation that cut it short.</param>
internal readonly record struct JournalRollbackResult(JournalRollbackOutcome Outcome, Exception? Error = null)
{
    /// <summary>
    /// Gets a value indicating whether the rollback was cut short by a cancellation. The transaction is finished all the same, and
    /// <see cref="Outcome"/> says where the rollback had got to.
    /// </summary>
    public bool IsCancelled => Error is OperationCanceledException;

    /// <summary>
    /// Gets a value indicating whether the files the transaction added are kept as indeterminate.
    /// </summary>
    public bool FilesAreIndeterminate => Outcome is JournalRollbackOutcome.BecameLost;

    /// <summary>
    /// Gets a value indicating whether a run still has something to do for a transaction that is rolled back: remove groups, or carry out as
    /// deletions the adds of one that was rolled back after a report. A lost transaction waits for a run as well, to be resolved; that is not
    /// counted here.
    /// </summary>
    public bool IsLeftToRun => Outcome is JournalRollbackOutcome.Unfinished or JournalRollbackOutcome.SentThroughRun;
}

/// <summary>
/// What a rollback came to. Each outcome says one thing about the transaction, about the files it added and about what is still to be done.
/// </summary>
/// <remarks>
/// <para>
/// Whatever the outcome, the transaction is finished for its caller when the rollback returns. For <see cref="AlreadyCommitted"/> it had been finished by
/// its commit.</para>
/// <para>
/// The outcomes fall into four groups by what became of the files the transaction added. Nothing references them and they are removed, now or by a run:
/// <see cref="RolledBack"/>, <see cref="Unfinished"/>, <see cref="SentThroughRun"/> and <see cref="AlreadyRolledBack"/>. They are kept and
/// indeterminate: <see cref="BecameLost"/>. They are kept and live: <see cref="AlreadyCommitted"/>. The next session start decides from the
/// journal: <see cref="SessionEnded"/>.</para>
/// </remarks>
internal enum JournalRollbackOutcome
{
    /// <summary>
    /// The groups of the files the transaction added are removed, and the line that ends the transaction is appended. Nothing is left to do. The
    /// transaction is <see cref="JournalTransactionState.RolledBack"/>.
    /// </summary>
    RolledBack,

    /// <summary>
    /// The transaction is rolled back and a run has the rest to do: a group could not be removed, or the rollback was cancelled part of the way.
    /// The line that begins the rollback is in the journal, nothing references the files, and the first step of each run tries again. The
    /// transaction is <see cref="JournalTransactionState.RollingBack"/> with the files that are left in the set.
    /// </summary>
    Unfinished,

    /// <summary>
    /// The transaction was staged and is lost: its files are kept and are indeterminate until a run resolves them. That is what a rollback comes to
    /// when a database commit attempt may have committed, and when a run or the end of its session had ended the transaction as lost before the
    /// rollback could act. The transaction is <see cref="JournalTransactionState.Lost"/>, and a commit that still arrives for it is honoured,
    /// because a database commit may have been in flight; not if the rollback was asked for on the grounds that it did not commit (see
    /// <see cref="JournalTransaction.RollbackAccepted"/>).
    /// </summary>
    BecameLost,

    /// <summary>
    /// A run had reported the staged transaction, so the rollback appended the line that says it was rolled back after a report: a run takes each
    /// file it added as a deletion recorded at the time of that line, and keeps what it meant to delete. Nothing references the files, and their
    /// groups leave through a run. The transaction is <see cref="JournalTransactionState.RolledBack"/>.
    /// </summary>
    SentThroughRun,

    /// <summary>
    /// The transaction had been committed. Nothing was done: the commit stands. The transaction is
    /// <see cref="JournalTransactionState.Committed"/>.
    /// </summary>
    AlreadyCommitted,

    /// <summary>
    /// The transaction had already been ended without being committed or lost: an earlier rollback ended it, or a session start found it not
    /// staged. Nothing was done. Nothing references its files, and whatever is left of it in the journal is finished by a session start or a
    /// run. The transaction is <see cref="JournalTransactionState.RolledBack"/>, <see cref="JournalTransactionState.RollingBack"/> or
    /// <see cref="JournalTransactionState.Abandoned"/>.
    /// </summary>
    AlreadyRolledBack,

    /// <summary>
    /// The session of the transaction has ended, and the journal decides at the next session start. Either it had ended before the rollback, in
    /// which case nothing was done and nothing written; or a line of the rollback could not be appended, or was not confirmed where it has to
    /// be, or the session ended while the groups were being removed. A transaction that was never staged is rolled back by the next session
    /// start. One that was staged is finished as the rollback it is if that start reads the line that begins it, and is held as lost if it does
    /// not, so its files may become indeterminate. No take of the lock is made, and no commit is honoured for a transaction whose rollback had
    /// been accepted.
    /// </summary>
    SessionEnded,
}
