namespace FulcrumFS;

// SEAM (the version 3 FileRepo class): the summary names the repository's TransactionCompletionFailed event in prose. It refers to the event by cref once that
// exists.

/// <summary>
/// Describes a commit that the repository could not record after its database commit had returned, which the repository's
/// <c>TransactionCompletionFailed</c> event reports.
/// </summary>
/// <remarks>
/// <para>
/// A commit that the repository cannot record in the session in which its transaction was staged, and the commit of a transaction that the
/// repository had already ended as one whose outcome it does not know (for example because it stayed staged for too long), is recorded as a late
/// commit, which is tried once. This info is given when the late commit failed: the repository lock could not be taken, or the commit could not be
/// written or its write could not be confirmed.</para>
/// <para>
/// The commit stands: the database holds it. The repository keeps the transaction as one whose outcome it does not know, so its files are
/// indeterminate until the repository's resolver of indeterminate files has decided about them.</para>
/// </remarks>
public sealed class RepoTransactionCompletionFailureInfo
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionCompletionFailureInfo"/> class.
    /// </summary>
    /// <param name="transactionId">The ID of the transaction.</param>
    /// <param name="exception">The failure of the last attempt to record the commit.</param>
    /// <remarks>
    /// This constructor exists for repository implementations and is not meant for application code.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public RepoTransactionCompletionFailureInfo(string transactionId, Exception exception)
    {
        TransactionId = transactionId;
        Exception = exception;
    }

    /// <summary>
    /// Gets the ID under which the repository's journal records the transaction: sixteen lowercase hexadecimal digits.
    /// </summary>
    public string TransactionId { get; }

    /// <summary>
    /// Gets the failure of the last attempt to record the commit.
    /// </summary>
    public Exception Exception { get; }
}
