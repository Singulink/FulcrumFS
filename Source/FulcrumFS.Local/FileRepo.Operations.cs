namespace FulcrumFS;

/// <content>
/// What every operation of the application does at its start and at its end (the plan's 5.5 and 15.1): the disposed check, the implicit open, and
/// the raising of what the owner has queued and of the operation's own events. The operations in the other partial files use these, and only these,
/// for that.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Throws an <see cref="ObjectDisposedException"/> that names this type if the instance has been disposed. Every public operation calls it first,
    /// unless what it hands its work to makes the same check.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A dispose that comes after the check is met further on: the owner's own calls throw an <see cref="ObjectDisposedException"/> as well, which
    /// names this type too.</para>
    /// <para>
    /// <b>One rule for where the exception comes out:</b> an asynchronous operation reports a disposed instance through the task it returns, and never
    /// by throwing from the call itself, so a caller that awaits later, or hands the task to something else, sees it where every other failure of the
    /// operation comes out. An operation that is not an <see langword="async"/> method therefore calls this inside the asynchronous part of its work,
    /// and an enumeration reports it at its first move.</para>
    /// </remarks>
    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_owner?.IsDisposed ?? _readOnly!.IsDisposed, this);

    /// <summary>
    /// The implicit open: makes sure that the instance holds the repository's lock and has a session, as every operation that needs the lock does
    /// before anything else. On an instance that has not been opened, or whose session has ended, it takes the lock, waiting for up to the access wait.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the caller's wait. It never stops a take.</param>
    /// <remarks>
    /// <para>
    /// While the lock is held this is a few volatile reads and allocates nothing. It raises nothing: what the take found is queued, and the operation
    /// raises it at its end through <see cref="EndOperation"/>, whatever it came to.</para>
    /// <para>
    /// The internal types that make an operation's work open by themselves: the calls of a transaction (<see cref="RepoTransaction"/>) and the variant
    /// operations (<see cref="RepoVariants"/>) make sure of the lock, and raise what is queued, on their own. An operation that hands its work to one of
    /// them calls neither this nor <see cref="EndOperation"/>. It must never be called from inside a run's steps (see
    /// <see cref="RepoOwner.EnsureLockAsync"/>).</para>
    /// <para>
    /// <b>A read-only instance</b> takes no lock: it opens the repository once, by reading its info file without waiting (see
    /// <see cref="RepoReadOnlyAccess.EnsureOpen"/>), and an open that failed is made again by the next operation.</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="TimeoutException">The lock could not be had within the access wait. Its inner exception says why, where an attempt failed.
    /// </exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own, or that a read-only instance does not read.
    /// </exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    internal ValueTask EnsureOpenAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_readOnly is null)
            return Owner.EnsureLockAsync(cancellationToken);

        _readOnly.EnsureOpen(cancellationToken);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The end of an operation, whatever it came to, once its own work is done and its locks are given up (the plan's 15.1 rules 1, 3 and 4): raises what
    /// the owner has queued, and then the corruption that the operation found itself in groups, which is the operation's own event.
    /// </summary>
    /// <param name="found">The damage that the operation found itself, each once, or <see langword="null"/> for an operation that reads no group.</param>
    /// <param name="isFailing">Whether the operation is about to throw an exception of its own.</param>
    /// <remarks>
    /// <para>
    /// What the handlers of the queued events throw never comes out of this: it is listed in the next run's result. What the handlers of the
    /// operation's own events throw comes out of it once every subscriber has been called, one exception as itself and several as an
    /// <see cref="AggregateException"/>, unless <paramref name="isFailing"/> is set: then the operation's own exception is the one that comes out, and
    /// theirs are listed in the next run's result. Inside a callback of a run nothing is raised: it is queued for the run (see
    /// <see cref="RepoEvents.RaiseOwnCorruption"/>).</para>
    /// <para>
    /// A read-only instance has nothing queued, and no run to list an exception in: what the handlers of its own events throw comes out of an operation
    /// that succeeded, and is dropped for one that fails.</para>
    /// <para>
    /// An operation calls it once, in a <see langword="catch"/> with <paramref name="isFailing"/> set and after its work otherwise, as a fetch does:
    /// </para>
    /// <code>
    /// ThrowIfDisposed();
    /// var found = new List&lt;RepoGroupDamage&gt;();
    /// IRepoFile file;
    ///
    /// try
    /// {
    ///     await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
    ///     file = ReadTheGroup(fileId, found);
    /// }
    /// catch
    /// {
    ///     EndOperation(found, isFailing: true);
    ///     throw;
    /// }
    ///
    /// EndOperation(found);
    /// return file;
    /// </code>
    /// </remarks>
    internal void EndOperation(IReadOnlyList<RepoGroupDamage>? found = null, bool isFailing = false)
    {
        if (_owner is null)
        {
            if (found is not null)
                RaiseOwnCorruptionReadOnly(found, isFailing);

            return;
        }

        _owner.Events.RaiseQueued();

        if (found is not null)
            _owner.Events.RaiseOwnCorruption(found, isFailing);
    }
}
