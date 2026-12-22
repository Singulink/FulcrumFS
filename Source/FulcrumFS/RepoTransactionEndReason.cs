namespace FulcrumFS;

/// <summary>
/// Specifies why a transaction is finished and can no longer be used (see <see cref="RepoTransactionFinishedException"/>).
/// </summary>
/// <remarks>
/// A transaction can be used again after a commit that succeeded. Anything else that ends it finishes it for good, and the next unit of work needs a
/// new transaction.
/// </remarks>
public enum RepoTransactionEndReason
{
    /// <summary>
    /// The application rolled the transaction back. What it added is removed, or, if its database commit may have happened, kept as indeterminate.
    /// </summary>
    RolledBack,

    /// <summary>
    /// The transaction was disposed, which handles what it had not committed as a rollback does.
    /// </summary>
    Disposed,

    /// <summary>
    /// The repository's session ended before the transaction was staged, or while it was being staged: a write to the repository's journal failed,
    /// the instance lost the repository's lock or took it again, or the repository was disposed. No database commit was started for the transaction,
    /// and unless the repository was disposed the unit of work can be run again on a new transaction.
    /// </summary>
    /// <remarks>
    /// Nothing is rolled back by the call that reports it. The repository removes what the transaction added when it starts its next session, or
    /// keeps those files as indeterminate if the staging was written.
    /// </remarks>
    SessionEnded,

    /// <summary>
    /// The transaction ended while it was staged, and whether its database commit happened is not known: the repository's session ended, which a
    /// dispose of the repository makes it do as well, or the transaction stayed staged for longer than the longest database commit time. Its files are
    /// kept as indeterminate until they are resolved (see <see cref="IIndeterminateFileResolver"/>).
    /// </summary>
    Lost,

    /// <summary>
    /// The repository rolled the transaction back because no call was made through it for longer than the longest idle time that the repository allows
    /// (<c>MaxTransactionIdleTime</c>) and it was not staged. What it added is removed. No database commit was started for the transaction, and the unit
    /// of work can be run again on a new transaction.
    /// </summary>
    Idle,
}
