namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that a commit throws when it could not go on to its staging because the repository lock could not be had, and the transaction is
/// still usable: the database commit was not run, nothing the transaction holds was lost, and the call can be made again or the transaction rolled
/// back.
/// </summary>
/// <remarks>
/// <para>
/// It is a separate type from <see cref="RepoTransactionFinishedException"/> because the caller may call again. The inner exception says why the
/// lock could not be had: the wait ran out, the take failed in a way that trying again does not mend, or the instance was disposed. It is never
/// thrown as it is, because a database commit can throw a timeout of its own, which may mean that it committed.</para>
/// <para>
/// A staging that fails once it has begun does not throw this: an append or a flush that fails, and a flush after which the instance is not the
/// owner, end the session, and the transaction with it (<see cref="RepoTransactionEndReason.SessionEnded"/>).</para>
/// </remarks>
internal sealed class RepoTransactionStagingException : IOException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionStagingException"/> class.
    /// </summary>
    public RepoTransactionStagingException(string message, Exception? innerException) : base(message, innerException) { }
}
