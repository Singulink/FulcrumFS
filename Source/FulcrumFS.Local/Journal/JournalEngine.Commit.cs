namespace FulcrumFS.Journal;

/// <content>
/// Commit, and the late commit.
/// </content>
internal sealed partial class JournalEngine
{
    // How a commit goes on once it has made its first hold of the journal lock.
    private enum CommitRoute
    {
        // It is over, and the result says how.
        Done,

        // The C line is appended in the transaction's own session, and the commit holds a deletion: it waits for the confirmed flush.
        Confirm,

        // The lone C line of a late commit is appended, and the commit holds a deletion: it waits for the confirmed flush.
        ConfirmLate,

        // The C line could not be written in the transaction's own session: the one late commit is made, with the take.
        Late,
    }

    /// <summary>
    /// Commits a staged transaction once the application's database commit has returned: appends <c>C</c> with the time of the system clock, and
    /// waits for the confirmed flush of that line if the transaction holds a deletion. The adds and deletions of a transaction of any size commit
    /// together, in that one step.
    /// </summary>
    /// <param name="transaction">The transaction: staged, or lost while its database commit was in flight, or one whose session has ended.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>A commit never fails loudly</b> and observes no cancellation, because the database commit has happened. It comes to one of these:</para>
    /// <list type="bullet">
    /// <item><see cref="JournalCommitOutcome.Committed"/>: the <c>C</c> is appended in the transaction's own session, in one hold of the journal
    /// lock in which the transaction's files leave the set, and is confirmed if the transaction holds a deletion. A commit that only adds waits
    /// for nothing: its line is not flushed and no ownership check is made, because a second owner in that window, or a power loss, costs one lost
    /// transaction and no file. The transaction is then found staged and becomes lost, which is safe, since the database holds the commit.</item>
    /// <item><see cref="JournalCommitOutcome.CommittedLate"/>: the line was written as a late commit, below.</item>
    /// <item><see cref="JournalCommitOutcome.LateCommitFailed"/>: the late commit failed. The transaction stays lost and nothing more is tried.
    /// </item>
    /// <item><see cref="JournalCommitOutcome.TransactionEnded"/>: the commit is refused, below.</item>
    /// </list>
    /// <para>
    /// <b>A commit is the same with or without a backup policy.</b> It leaves its lines for a run, which is the only thing that consumes them.
    /// </para>
    /// <para>
    /// <b>The late commit</b> is the one further try of every commit whose <c>C</c> cannot be written in its own session, with or without a
    /// deletion: the session had ended, the append failed, or the line of a commit with a deletion was not confirmed. It is also what a commit
    /// is for a transaction that became lost while its database commit was in flight. It makes the take of the repository lock through the host
    /// if the lock is not held, whose bound is the usual access wait for the whole take, the session start included; a transaction that became
    /// lost in its own session, which goes on, needs none. It appends a lone <c>C</c> to the session that the journal then has, with a confirmed
    /// flush if the commit holds a deletion. In the hold of that append the transaction's files leave the set, if the session holds the
    /// transaction as lost, and the ID is noted until a run has acted on the line (see <see cref="IsLateCommitNoted"/>). <b>It is tried once.</b>
    /// If the take, the append or that confirmation fails, nothing more is tried: the transaction is lost, by the journal as the next session
    /// start reads it, and is settled by a resolution against the database, which holds the commit.</para>
    /// <para>
    /// <b>Nothing is left to be written later.</b> Nothing is kept in memory for that, and no run writes a line on behalf of a commit.</para>
    /// <para>
    /// <b>The commit of a transaction that is not committed for its caller is refused.</b> That is one that was abandoned or rolled back, and
    /// one for which a rollback was accepted while it was staged on the grounds that its database commit did not happen (see
    /// <see cref="JournalTransaction.RollbackAccepted"/>), whatever that rollback came to and also when the transaction then became lost: no
    /// attempt can be in flight for it. A transaction that became lost without such a rollback keeps its right to a late commit.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction is not staged yet, or its staging did not return as staged: it has to be
    /// staged, with its staging confirmed, before it is committed.</exception>
    public ValueTask<JournalCommitResult> CommitAsync(JournalTransaction transaction)
    {
        // The transaction's own field. A commit is made once: a call that comes after it is told what it came to, and nothing is tried again,
        // which is what keeps a late commit to its one try.
        if (transaction.CommitResult is { } made)
            return new(made);

        return TryAppendCommit(transaction, out var ticket, out var result) switch
        {
            CommitRoute.Done => new(Completed(transaction, result)),
            CommitRoute.Confirm => ConfirmCommitAsync(transaction, ticket),
            CommitRoute.ConfirmLate => ConfirmLateCommitAsync(transaction, transaction.Session, ticket),
            _ => LateCommitAsync(transaction),
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> if a late commit has been appended for the transaction and no run has acted on it yet. A resolution skips
    /// a lost transaction whose ID is noted: the commit stands.
    /// </summary>
    /// <remarks>
    /// The note is made in the hold that appends the line, and is kept until a run has acted on the line, across sessions: a session start
    /// notes again every late commit that its input holds, so the note is what the journal says.
    /// </remarks>
    public bool IsLateCommitNoted(JournalTransactionId id)
    {
        using (_lock.EnterGuard())
            return _lateCommits.Contains(id);
    }

    /// <summary>
    /// Forgets the note of a late commit, and returns <see langword="false"/> if none was noted for the transaction. A run calls this once it has
    /// acted on the line: the lost files of the transaction, if it had any, have been read as committed and deleted.
    /// </summary>
    public bool ForgetLateCommit(JournalTransactionId id)
    {
        using (_lock.EnterGuard())
            return _lateCommits.Remove(id);
    }

    // Every late commit that fails comes here, once: a run counts them for its result (see TakeLateCommitsFailed).
    private JournalCommitResult LateCommitFailed(Exception? error)
    {
        Interlocked.Increment(ref _lateCommitsFailed);
        return new(JournalCommitOutcome.LateCommitFailed, error ?? new IOException("The session of the journal ended before the commit could be written."));
    }

    private static JournalCommitResult Completed(JournalTransaction transaction, JournalCommitResult result)
    {
        transaction.CommitResult = result;
        return result;
    }

    // The first hold of a commit, on the transaction's own session.
    private CommitRoute TryAppendCommit(JournalTransaction transaction, out JournalSession.AppendTicket ticket, out JournalCommitResult result)
    {
        Span<byte> line = stackalloc byte[JournalSegmentFormat.TimedStateLineLength];
        JournalSegmentFormat.Write(line, JournalSegmentLine.Committed(transaction.TransactionId, _time.GetUtcNow().UtcDateTime));

        ticket = default;
        result = default;

        using var journal = transaction.Session.EnterLock();

        switch (transaction.State)
        {
            case JournalTransactionState.Open when !journal.IsEnded:
                throw new InvalidOperationException("A transaction has to be staged before it is committed.");

            case JournalTransactionState.Committed:
                result = new(JournalCommitOutcome.Committed);
                return CommitRoute.Done;

            case JournalTransactionState.Staged or JournalTransactionState.Lost when !transaction.IsStagingConfirmed:
                // Its staging never returned as staged, so no database commit was started for it, and there is none to honour.
                throw new InvalidOperationException("The staging of the transaction was not confirmed, so it has no database commit to commit.");

            case JournalTransactionState.Staged or JournalTransactionState.Lost when !transaction.RollbackAccepted:
                break;

            default:
                // Abandoned, rolled back, or a rollback of it was accepted: no database commit is honoured.
                result = new(JournalCommitOutcome.TransactionEnded);
                return CommitRoute.Done;
        }

        bool isLost = transaction.State is JournalTransactionState.Lost;

        if (!transaction.HasLines)
        {
            // Nothing of it is in the journal, so there is nothing to write and nothing that a session could decide otherwise.
            if (journal.IsEnded)
                transaction.State = JournalTransactionState.Committed;
            else
                EndLocked(transaction, JournalTransactionState.Committed);

            result = new(JournalCommitOutcome.Committed);
            return CommitRoute.Done;
        }

        // The session has ended: the line cannot be written in it.
        if (journal.IsEnded)
            return CommitRoute.Late;

        if (isLost)
        {
            // Lost in its own session, which goes on: by a run, for its age, or by a dispose. The late commit is made here, and needs no take.
            if (!TryAppendLateCommitLocked(transaction.Session, transaction, line, out ticket, out var error))
            {
                result = LateCommitFailed(error);
                return CommitRoute.Done;
            }

            result = new(JournalCommitOutcome.CommittedLate);
            return transaction.HasDeletions ? CommitRoute.ConfirmLate : CommitRoute.Done;
        }

        // An append that fails has ended the session in this hold, and nothing has changed in memory.
        if (!journal.TryAppend(line, out ticket))
            return CommitRoute.Late;

        // The transaction is finished: its files leave the set in the hold that appended the line.
        EndLocked(transaction, JournalTransactionState.Committed);

        result = new(JournalCommitOutcome.Committed);
        return transaction.HasDeletions ? CommitRoute.Confirm : CommitRoute.Done;
    }

    private async ValueTask<JournalCommitResult> ConfirmCommitAsync(JournalTransaction transaction, JournalSession.AppendTicket ticket)
    {
        StepHook?.Invoke(JournalStep.CommitAppended, transaction.TransactionId);

        if (await ticket.FlushAsync().ConfigureAwait(false) is JournalFlushResult.Confirmed)
            return Completed(transaction, new(JournalCommitOutcome.Committed));

        // Not confirmed: the session has ended. The commit is written as a late commit, which is its one further try.
        return await LateCommitAsync(transaction).ConfigureAwait(false);
    }

    // The late commit that makes the take: for a transaction whose own session has ended.
    private async ValueTask<JournalCommitResult> LateCommitAsync(JournalTransaction transaction)
    {
        StepHook?.Invoke(JournalStep.LateCommitTaking, transaction.TransactionId);

        RepoLockResult taken;
        _lock.EnsureNotHeld();

        try
        {
            // The take, if the lock is not held, within the usual access wait for the whole of it. A take starts a session of the journal, which
            // ends every transaction in memory and enters this one, by its lines, as lost. No token: the database commit has returned.
            taken = await _host.TryEnsureLockAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A commit never fails loudly: whatever the take failed with, the late commit has failed, which was its one try.
            return Completed(transaction, LateCommitFailed(ex));
        }

        if (!taken.IsHeld)
        {
            // The failure that the caller reports: what the take failed with if trying again does not mend it, and otherwise that the take was
            // not complete in time, with what the last take failed with, if one did.
            Exception error = taken.Status switch
            {
                RepoLockStatus.Disposed => new ObjectDisposedException(RepoOwner.DisposedObjectName, "The repository has been disposed."),
                RepoLockStatus.Failed when taken.Error is { } failure => failure,
                _ => new TimeoutException("The repository lock could not be taken within the usual access wait.", taken.Error),
            };

            return Completed(transaction, LateCommitFailed(error));
        }

        var session = _session;

        if (session is null)
            return Completed(transaction, LateCommitFailed(null));

        if (!TryAppendLateCommit(session, transaction, out var ticket, out var appendError))
            return Completed(transaction, LateCommitFailed(appendError));

        if (!transaction.HasDeletions)
            return Completed(transaction, new(JournalCommitOutcome.CommittedLate));

        return await ConfirmLateCommitAsync(transaction, session, ticket).ConfigureAwait(false);
    }

    private async ValueTask<JournalCommitResult> ConfirmLateCommitAsync(
        JournalTransaction transaction, JournalSession session, JournalSession.AppendTicket ticket)
    {
        StepHook?.Invoke(JournalStep.LateCommitAppended, transaction.TransactionId);

        if (await ticket.FlushAsync().ConfigureAwait(false) is JournalFlushResult.Confirmed)
            return Completed(transaction, new(JournalCommitOutcome.CommittedLate));

        // The confirmation failed, so the session that the line was appended to has ended. Nothing more is tried.
        return Completed(transaction, LateCommitFailed(session.EndError));
    }

    private bool TryAppendLateCommit(
        JournalSession session, JournalTransaction transaction, out JournalSession.AppendTicket ticket, out Exception? error)
    {
        Span<byte> line = stackalloc byte[JournalSegmentFormat.TimedStateLineLength];
        JournalSegmentFormat.Write(line, JournalSegmentLine.Committed(transaction.TransactionId, _time.GetUtcNow().UtcDateTime));

        ticket = default;

        using var journal = session.EnterLock();

        if (journal.IsEnded)
        {
            error = session.EndError;
            return false;
        }

        return TryAppendLateCommitLocked(session, transaction, line, out ticket, out error);
    }

    // Appends the lone C of a late commit, in the hold of the journal lock that the caller is in. In that hold the transaction's files leave the
    // set, if the session holds the transaction as lost, and the ID is noted until a run has acted on the line.
    //
    // The session may hold the transaction as an entry of its own: one that its session start entered from the carry, where the transaction is
    // lost by the decision of that start. The object that the caller commits is then the one of the session before, which is in memory nowhere.
    //
    // An entry that is not lost can only be one of a rollback. That does not come about: a commit is made only for a transaction whose S had
    // its confirmed flush, so every session start reads the S, and a rollback is begun for a staged transaction only once it is known not to
    // have committed, after which no commit is honoured. Should memory hold one all the same, as after a repository directory was swapped
    // under the instance, the line is not appended: a C after a U counts for nothing, and saying that the commit was written would hide that
    // its files are being removed. The late commit has failed, and its caller reports it. This is only what memory shows at no cost, and
    // nothing is read to find more: a rollback that has finished is in memory no longer.
    private bool TryAppendLateCommitLocked(
        JournalSession session,
        JournalTransaction transaction,
        ReadOnlySpan<byte> line,
        out JournalSession.AppendTicket ticket,
        out Exception? error)
    {
        var id = transaction.TransactionId;

        _lock.EnsureHeld();

        ticket = default;
        error = null;

        bool isHeld = _registry.TryGet(id, out var held);

        if (isHeld && held!.State is not JournalTransactionState.Lost)
        {
            error = new InvalidDataException($"The journal holds the transaction '{id}' as one that is being rolled back, so its commit was not written.");
            return false;
        }

        if (!session.TryAppend(line, out ticket))
        {
            error = session.EndError;
            return false;
        }

        if (isHeld)
            EndLocked(held!, JournalTransactionState.Committed);

        _lostSince.Remove(id);
        _lateCommits.Add(id);
        transaction.State = JournalTransactionState.Committed;

        return true;
    }
}
