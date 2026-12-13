namespace FulcrumFS;

/// <content>
/// Disposal.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Disposes the instance: cancels a housekeeping run that is under way and waits for its steps, ends the instance's session, and gives the
    /// repository's lock up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The wait for the steps of a housekeeping run is not bounded: the lock is given up only once the run has returned, which a cancellation makes it do
    /// at its next check. An attempt to take the lock that is under way, and a removal of deleted files that a commit is making, are waited for no longer
    /// than <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>.</para>
    /// <para>
    /// The transactions of the instance end with its session: a transaction that is not staged is rolled back, and the files of a staged one are kept,
    /// when the repository is next opened. Every operation of the instance after the dispose throws an <see cref="ObjectDisposedException"/>. A call on
    /// one of its transactions is not one of those: an add, a deletion, a staging or a commit throws a <see cref="RepoTransactionFinishedException"/>
    /// whose reason is <see cref="RepoTransactionEndReason.SessionEnded"/>, or <see cref="RepoTransactionEndReason.Lost"/> for one that was staged, and
    /// a rollback or a dispose of the transaction does nothing once this dispose has returned. One that is made while this dispose is under way can
    /// still roll the transaction back.</para>
    /// <para>
    /// A dispose made from inside a callback of a housekeeping run, such as the callback of the removal rule, returns at once, since the run waits for
    /// the callback; the lock is given up once the run has returned. A second dispose waits for the first to give the lock up.</para>
    /// <para>
    /// It never throws an exception of an event handler. What the instance has to report when its work is done is raised at the end of the dispose,
    /// and the exceptions of those handlers, and those that were waiting for the next housekeeping run's result, are dropped, since no run follows.
    /// </para>
    /// <para>
    /// A read-only instance holds nothing: its dispose marks it disposed, and every operation of the instance after it throws an
    /// <see cref="ObjectDisposedException"/>, except one that it refuses for being read-only, which goes on throwing an
    /// <see cref="InvalidOperationException"/>. A stream that it opened stays open until it is disposed.</para>
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (_readOnly is not null)
        {
            _readOnly.Dispose();
            return ValueTask.CompletedTask;
        }

        return Owner.DisposeAsync();
    }

    /// <summary>
    /// Disposes the instance as <see cref="DisposeAsync"/> does, blocking the calling thread until it is done.
    /// </summary>
    /// <remarks>
    /// The dispose runs on the thread pool, so blocking a thread that has a synchronization context, such as the thread of a user interface, does not
    /// deadlock it. Prefer <see cref="DisposeAsync"/>, which waits without blocking a thread.
    /// </remarks>
    public void Dispose()
    {
        if (_readOnly is not null)
        {
            _readOnly.Dispose();
            return;
        }

        Task.Run(() => Owner.DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }
}
