namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// Why a transaction of a format version 3 repository is finished, so that every later call on it but a rollback and a dispose throws (see
/// <see cref="RepoTransactionFinishedException"/>).
/// </summary>
/// <remarks>
/// A transaction object can be used again only after a commit that succeeded. Anything else that ends it finishes it for good, and the next unit of
/// work needs a new transaction.
/// </remarks>
internal enum RepoTransactionEndReason
{
    /// <summary>
    /// The caller rolled the transaction back. What it added is removed, or, if a database commit of it may have happened, kept as indeterminate.
    /// </summary>
    RolledBack,

    /// <summary>
    /// The transaction was disposed, which does what a rollback does.
    /// </summary>
    Disposed,

    /// <summary>
    /// The session that the transaction belonged to ended before the transaction was staged, or while its staging was being made: an append to the
    /// journal or a flush of it failed, the instance found that it had lost the repository lock, or the instance took the lock again, which starts
    /// a new session. No database commit was started for the transaction. Nothing is rolled back by the call that says so: the next session start
    /// reads the journal and removes what the transaction added, unless it reads a staging of it, in which case it keeps its files as indeterminate.
    /// The unit of work can be run again on a new transaction.
    /// </summary>
    SessionEnded,

    /// <summary>
    /// The transaction ended while it was staged, and nobody knows whether its database commit happened: its session ended, or it stayed staged for
    /// longer than the longest database commit. Its files are kept as indeterminate until a housekeeping run resolves them.
    /// </summary>
    Lost,
}

/// <summary>
/// The exception that an add, a deletion, a staging and a commit throw on a transaction that is finished. It carries the reason, so that a call site
/// can tell a transaction to run again (<see cref="RepoTransactionEndReason.SessionEnded"/>) from a use after a rollback or a dispose.
/// </summary>
/// <remarks>
/// <para>
/// When a commit throws it, the database commit was not run by that call. A rollback and a dispose never throw it: on a finished transaction they do
/// nothing, so that a catch block that rolls back does not hide the exception that brought it there.</para>
/// <para>
/// <b>Internal until the change-over of the public types,</b> which makes this type and <see cref="RepoTransactionStagingException"/> public and
/// settles their names.</para>
/// </remarks>
internal sealed class RepoTransactionFinishedException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionFinishedException"/> class.
    /// </summary>
    /// <param name="reason">Why the transaction is finished.</param>
    /// <param name="innerException">The failure that ended the transaction, if this is the call that it ended in.</param>
    public RepoTransactionFinishedException(RepoTransactionEndReason reason, Exception? innerException = null) : base(GetMessage(reason), innerException)
    {
        Reason = reason;
    }

    /// <summary>
    /// Gets the reason why the transaction is finished.
    /// </summary>
    public RepoTransactionEndReason Reason { get; }

    private static string GetMessage(RepoTransactionEndReason reason) => reason switch
    {
        RepoTransactionEndReason.RolledBack => "The transaction has been rolled back and cannot be used again.",
        RepoTransactionEndReason.Disposed => "The transaction has been disposed and cannot be used again.",
        RepoTransactionEndReason.SessionEnded =>
            "The transaction ended with its session before it was staged: a write to the journal failed, or the repository lock was lost or taken " +
            "again. No database commit was started for it. Run the unit of work again on a new transaction.",
        _ =>
            "The transaction ended while it was staged, and whether its database commit happened is not known. Its files are kept as " +
            "indeterminate until a housekeeping run resolves them.",
    };
}
