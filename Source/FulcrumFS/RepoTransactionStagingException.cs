namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when a commit or a staging of a transaction cannot go on because the repository's lock could not be had. The
/// transaction is still usable.
/// </summary>
/// <remarks>
/// <para>
/// The database commit was not run and nothing the transaction holds was lost: the call can be made again, or the transaction rolled back.</para>
/// <para>
/// The inner exception says why the lock could not be had: the wait for it ran out (a <see cref="TimeoutException"/>), or taking it failed in a way
/// that trying again does not mend. A commit and a staging never throw those exceptions without this one around them, because a database commit can
/// throw a timeout of its own that may mean it committed: catch this type to tell the two apart. An add and a deletion throw them as they are.</para>
/// <para>
/// A repository that has been disposed is not a lock that could not be had: its transactions have ended with its session, and a staging, a commit, an
/// add and a deletion throw a <see cref="RepoTransactionFinishedException"/>.</para>
/// <para>
/// A staging that fails once it has begun writing does not throw this exception. It ends the repository's session, and the transaction with it, and
/// the call throws a <see cref="RepoTransactionFinishedException"/> whose reason is <see cref="RepoTransactionEndReason.SessionEnded"/>.</para>
/// </remarks>
public sealed class RepoTransactionStagingException : IOException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionStagingException"/> class with a specified message and the exception that says
    /// why the lock could not be had.
    /// </summary>
    public RepoTransactionStagingException(string message, Exception? innerException) : base(message, innerException) { }
}
