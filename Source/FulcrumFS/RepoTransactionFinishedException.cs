namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when an add, a deletion, a staging or a commit is called on a transaction that is finished.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Reason"/> says why the transaction is finished. <see cref="RepoTransactionEndReason.SessionEnded"/> means that the unit of work can be
/// run again on a new transaction, unless the repository was disposed, and so does <see cref="RepoTransactionEndReason.Idle"/>; the other reasons mean
/// that the transaction was used after a rollback, a dispose or the loss of its outcome.</para>
/// <para>
/// When a commit throws this exception, that call did not run the database commit. A rollback and a dispose never throw it: on a finished
/// transaction they do nothing, so that a catch block that rolls back does not hide the exception that brought it there.</para>
/// </remarks>
public sealed class RepoTransactionFinishedException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionFinishedException"/> class.
    /// </summary>
    /// <param name="reason">Why the transaction is finished.</param>
    /// <param name="innerException">The failure that ended the transaction or its session, if it is known.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is not a member of the enumeration.</exception>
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
            "The transaction ended with its session before it was staged: a write to the journal failed, the repository lock was lost or taken " +
            "again, or the repository was disposed. No database commit was started for it. Unless the repository was disposed, run the unit of " +
            "work again on a new transaction.",
        RepoTransactionEndReason.Lost =>
            "The transaction ended while it was staged, and whether its database commit happened is not known. Its files are kept as " +
            "indeterminate until a housekeeping run resolves them.",
        RepoTransactionEndReason.Idle =>
            "The transaction was rolled back because it was idle for longer than the MaxTransactionIdleTime of the repository. No database commit was " +
            "started for it. Run the unit of work again on a new transaction.",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };
}
