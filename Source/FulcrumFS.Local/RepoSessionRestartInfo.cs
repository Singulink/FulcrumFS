namespace FulcrumFS;

// SEAM (the version 3 FileRepo class): the summary names the repository's SessionRestarted event in prose. It refers to the event by cref once that
// exists.

/// <summary>
/// Describes a new session that a repository instance started after its session before had ended, which the repository's <c>SessionRestarted</c>
/// event reports.
/// </summary>
/// <remarks>
/// <para>
/// The session of an instance ends when a write to the repository's journal or its flush fails, when a housekeeping run finds damage in the journal,
/// or when the instance finds that it no longer holds the repository's lock, as when its volume was away or another instance took the lock. The
/// instance starts a new session at the application's next operation on the repository, whether or not another instance owned the repository in
/// between.</para>
/// <para>
/// Every transaction that the instance had in memory ended with the session before. The event is not raised for the first session of an
/// instance.</para>
/// </remarks>
public sealed class RepoSessionRestartInfo
{
    internal RepoSessionRestartInfo(long transactionsAbandoned, long transactionsEndedAsLost)
    {
        TransactionsAbandoned = transactionsAbandoned;
        TransactionsEndedAsLost = transactionsEndedAsLost;
    }

    /// <summary>
    /// Gets the number of the instance's transactions that had not been staged when the session before ended, and that ended with it; zero if there
    /// was none. No database commit was started for them, and the repository rolls back what they added. Each throws a
    /// <see cref="RepoTransactionFinishedException"/> whose reason is <see cref="RepoTransactionEndReason.SessionEnded"/> at its next call, and its
    /// unit of work can be run again on a new transaction.
    /// </summary>
    public long TransactionsAbandoned { get; }

    /// <summary>
    /// Gets the number of the instance's transactions that were staged when the session before ended, and that ended with it as lost; zero if there
    /// was none. Whether their database commit happened is not known, so their files are indeterminate until they are resolved. A database commit
    /// of one of them that was under way and returns is still recorded, as a late commit.
    /// </summary>
    public long TransactionsEndedAsLost { get; }

    internal static RepoSessionRestartInfo FromSessionStart(RepoSessionStart start) => new(start.Journal.Abandoned, start.Journal.Lost);
}
