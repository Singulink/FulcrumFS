using System.Buffers;

namespace FulcrumFS.Journal;

/// <content>
/// Rollback, and becoming lost by a rollback or a dispose.
/// </content>
internal sealed partial class JournalEngine
{
    // How a rollback goes on once it has made its first hold of the journal lock.
    private enum RollbackRoute
    {
        // It is over, and the result says how.
        Done,

        // U is appended for a transaction that was never staged: its groups are removed at once.
        Remove,

        // U is appended for a transaction whose S was appended: its groups are removed once the U has had its confirmed flush.
        ConfirmAndRemove,
    }

    /// <summary>
    /// Ends a transaction without committing it, which is what both a rollback and a dispose of the public transaction do. Nothing at a call site
    /// has to tell the cases apart, and nothing is thrown for a failure or for a cancellation: the result says what the rollback came to.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="callerKnowsNotCommitted"><see langword="true"/> only for the rollback of the stage object of the public API, which rolls a
    /// staged transaction back on the caller's word that the database did not commit.</param>
    /// <param name="cancellationToken">A token that cancels the waits for the locks of the files whose groups are removed. The transaction is
    /// finished for its caller all the same, and the result carries the cancellation with the outcome that says how far the rollback got.
    /// </param>
    /// <remarks>
    /// <para>
    /// What is done depends on how far the transaction had come:</para>
    /// <list type="bullet">
    /// <item><b>Not staged:</b> rolled back, since no database commit can have referenced its files. <c>U</c> is appended and not flushed, the
    /// groups are removed, and <c>E</c> is appended.</item>
    /// <item><b>Staged, and every database commit attempt since the staging is known not to have committed</b> (or the caller says so): the
    /// rollback is accepted, and from that hold on no commit is honoured for the transaction, whatever the rollback comes to. <c>U</c> is
    /// appended, and <b>no group is removed before that line has had its confirmed flush,</b> which does not observe the token: a cancelled
    /// confirmation would confirm nothing, and the transaction could then only be left to become lost. If a run has reported the transaction to a
    /// backup, <c>B</c> is appended with the time instead, not flushed, and its files leave the set in that hold: its groups are not removed
    /// here, and a run takes each of its adds as a deletion recorded at that time.</item>
    /// <item><b>Staged, anything else:</b> lost. An <c>L</c> line is appended, not flushed, in the hold in which the transaction becomes lost in
    /// memory. Its files stay in the set, marked lost, until a run has written its lost file. It keeps its right to a late commit.</item>
    /// <item><b>Committed, or already ended:</b> nothing is done, and the result says which.</item>
    /// <item><b>Its session has ended:</b> nothing is done and nothing is written, and <b>no take of the lock is made.</b> The journal decides at
    /// the next session start: a transaction that was not staged is rolled back, and a staged one is lost.</item>
    /// </list>
    /// <para>
    /// <b>A rollback that is asked for on the grounds that the database commit did not happen is accepted whatever it comes to</b> (see
    /// <see cref="JournalTransaction.RollbackAccepted"/>): every attempt since the staging is known not to have committed, or the caller says
    /// so. That holds also when the session had ended, or the staging had become lost, before the rollback: it then does nothing else, and no
    /// commit is honoured for the transaction after it. A rollback that finds that a database commit may have happened accepts nothing, and the
    /// transaction keeps its right to a late commit.</para>
    /// <para>
    /// <b>ACTS BY PATH: the groups of the files that the transaction added are removed,</b> each by the host under the file's lock, which is
    /// what orders the removal against an add of the same transaction that is still in flight. The rollback takes its files from the set, and
    /// reads nothing from disk.</para>
    /// <list type="bullet">
    /// <item>For a transaction that was never staged, <b>no ownership check covers the removal, and none is needed.</b> Nothing references its
    /// files, and another instance that has taken the lock read its lines with no <c>S</c> among them and rolls the same transaction back.</item>
    /// <item>For a transaction whose <c>S</c> was appended, <b>the confirmed flush of its <c>U</c> covers it.</b> Another instance may have
    /// found the transaction staged and hold it as lost, whose files a resolution keeps. The <c>U</c> was on disk, and the instance was the owner
    /// by a check that began after it was: so any instance that took the lock since had not begun to read, reads the <c>U</c>, and finishes the
    /// same rollback. A <c>U</c> is appended only for a transaction that is known not to have committed, so finishing it is safe whoever does
    /// it. If the <c>U</c> is not confirmed, nothing is removed: the session has ended, and the next session finishes the rollback if it reads
    /// the <c>U</c> and holds the transaction as lost if it does not.</item>
    /// </list>
    /// <para>
    /// Before each group the rollback looks at whether its session has ended, and removes nothing more if it has: an instance that has found
    /// that it is no longer the owner changes nothing more. A group that cannot be moved gets the whole-file delete marker from the host. The
    /// transaction then stays in memory as an unfinished rollback, with its <c>U</c> and no <c>E</c> and the files that are left in the set, and
    /// a run tries again (see <see cref="FinishRollbacksAsync"/>).</para>
    /// <para>
    /// When this returns, the transaction is finished for its caller, whatever the outcome.</para>
    /// </remarks>
    public ValueTask<JournalRollbackResult> RollbackAsync(
        JournalTransaction transaction, bool callerKnowsNotCommitted = false, CancellationToken cancellationToken = default)
    {
        var route = TryBeginRollback(transaction, callerKnowsNotCommitted, out var ticket, out var result);

        if (route is RollbackRoute.Done)
            return new(result);

        return RollBackGroupsAsync(transaction, route is RollbackRoute.ConfirmAndRemove, ticket, cancellationToken);
    }

    // What a rollback reports for a transaction that it finds finished: the outcome that says what became of its files.
    private static JournalRollbackOutcome GetEndedOutcome(JournalTransactionState state) => state switch
    {
        JournalTransactionState.Committed => JournalRollbackOutcome.AlreadyCommitted,
        JournalTransactionState.Lost => JournalRollbackOutcome.BecameLost,
        _ => JournalRollbackOutcome.AlreadyRolledBack,
    };

    // The first hold of a rollback, on the transaction's own session: the rollback is accepted, the mark is read, and U, B or L is appended in
    // it, with the change in memory that belongs to the line. So a run cannot mark a transaction whose groups are already being removed
    // directly, and no database commit attempt starts between the decision that a transaction is lost and its L.
    private RollbackRoute TryBeginRollback(
        JournalTransaction transaction, bool callerKnowsNotCommitted, out JournalSession.AppendTicket ticket, out JournalRollbackResult result)
    {
        var id = transaction.TransactionId;
        Span<byte> line = stackalloc byte[JournalSegmentFormat.TimedStateLineLength];

        ticket = default;
        result = default;

        using var journal = transaction.Session.EnterLock();

        var state = transaction.State;
        bool isStaged = state is JournalTransactionState.Staged;
        bool isKnownNotCommitted = callerKnowsNotCommitted || transaction.IsKnownNotCommitted;

        // The rollback of a staging that is known not to have committed is accepted here, before anything else is looked at, so that no commit
        // is honoured for the transaction after it, whatever it comes to: also when the session has ended, which leaves the rest to the next
        // session start, and also when the staging has become lost meanwhile, by the end of its session or by a run, in which case the rollback
        // does nothing else. No attempt can be in flight for it, so a commit that still comes is a caller that contradicts itself, and honoured
        // it could carry out the deletions of a transaction whose database commit did not happen. A staging that is lost and never returned as
        // staged had no database commit, and none is honoured for it anyway.
        if (isKnownNotCommitted && (isStaged || (state is JournalTransactionState.Lost && transaction.IsStagingConfirmed)))
            transaction.RollbackAccepted = true;

        if (state > JournalTransactionState.Staged)
        {
            result = new(GetEndedOutcome(state));
            return RollbackRoute.Done;
        }

        // An operation of an ended session changes nothing in memory and writes nothing. No take is made on its account: all that a new
        // session would do for this transaction is end it.
        if (journal.IsEnded)
        {
            result = new(JournalRollbackOutcome.SessionEnded);
            return RollbackRoute.Done;
        }

        if (isStaged && !isKnownNotCommitted)
        {
            // A database commit may have happened, and one may still be in flight: lost, never rolled back.
            result = new(TryMakeLostLocked(transaction.Session, transaction) ? JournalRollbackOutcome.BecameLost : JournalRollbackOutcome.SessionEnded);
            return RollbackRoute.Done;
        }

        if (!transaction.HasLines)
        {
            // Nothing of it is in the journal, and it added nothing: there is nothing to undo and nothing to write.
            EndLocked(transaction, JournalTransactionState.RolledBack);

            result = new(JournalRollbackOutcome.RolledBack);
            return RollbackRoute.Done;
        }

        if (isStaged && transaction.IsReported)
        {
            // A run has reported it, so its groups may have copies in the chains and are not removed directly. Not flushed: if the line does
            // not survive, the transaction is found staged and becomes lost, and the outcome is the same by a later route.
            int length = JournalSegmentFormat.Write(line, JournalSegmentLine.RolledBackAfterReport(id, _time.GetUtcNow().UtcDateTime));

            if (journal.TryAppend(line[..length], out _))
            {
                EndLocked(transaction, JournalTransactionState.RolledBack);
                result = new(JournalRollbackOutcome.SentThroughRun);
            }
            else
            {
                result = new(JournalRollbackOutcome.SessionEnded, transaction.Session.EndError);
            }

            return RollbackRoute.Done;
        }

        int undoLength = JournalSegmentFormat.Write(line, JournalSegmentLine.RollingBack(id));

        if (!journal.TryAppend(line[..undoLength], out ticket))
        {
            // The append failed and has ended the session in this hold. Nothing has changed in memory, and nothing is removed.
            result = new(JournalRollbackOutcome.SessionEnded, transaction.Session.EndError);
            return RollbackRoute.Done;
        }

        SetRollingBackLocked(transaction, isBusy: true);
        return isStaged ? RollbackRoute.ConfirmAndRemove : RollbackRoute.Remove;
    }

    // Makes a transaction one that is being rolled back, in the hold of the journal lock that appended its U, which the caller is in. The files stay
    // in the set, as those of such a transaction, until their groups are gone. Its deletions mean nothing any more, and are dropped.
    private void SetRollingBackLocked(JournalTransaction transaction, bool isBusy)
    {
        _registry.ReleaseDeletions(transaction);

        transaction.DropDeletions();
        transaction.IsBusy = isBusy;
        transaction.State = JournalTransactionState.RollingBack;
    }

    private async ValueTask<JournalRollbackResult> RollBackGroupsAsync(
        JournalTransaction transaction, bool confirms, JournalSession.AppendTicket ticket, CancellationToken cancellationToken)
    {
        var session = transaction.Session;

        StepHook?.Invoke(JournalStep.RollbackAppended, transaction.TransactionId);

        // No token: a cancelled confirmation would confirm nothing.
        if (confirms && await ticket.FlushAsync().ConfigureAwait(false) is not JournalFlushResult.Confirmed)
        {
            // Not confirmed, so the session has ended and NOTHING IS REMOVED: another instance may hold the transaction as lost. The rollback is
            // no longer this thread's.
            using (_lock.EnterGuard())
                transaction.IsBusy = false;

            return new(JournalRollbackOutcome.SessionEnded, session.EndError);
        }

        return await RemoveGroupsAsync(transaction, session, checksOwnership: false, default, cancellationToken).ConfigureAwait(false);
    }

    // Removes the groups of the files that a transaction which is being rolled back still has in the set, and settles the rollback: appends E
    // and forgets the transaction if every group is gone, and otherwise leaves it in memory, with the files that are left, for a run. The caller
    // has made the transaction busy, and it is not busy when this returns.
    //
    // THIS IS WHERE A ROLLBACK ACTS BY PATH, through the host, which takes the file's lock for each group. What covers the removals is the
    // caller's to have made sure of before it comes here, and is said where it does: nothing, for a transaction that was never staged; the
    // confirmed flush of its U, for one that was staged; the check that preceded the carry, for a session start; and, for a run, the ownership
    // check that this makes before each group unless the last confirmation is less than the recheck interval old.
    //
    // A rollback of a transaction and a run wait for the lock of each file until they are cancelled. A session start gives the budget it has for
    // all of its waits: a file whose lock is not had within what is left of it stays where it is.
    private async ValueTask<JournalRollbackResult> RemoveGroupsAsync(
        JournalTransaction transaction, JournalSession session, bool checksOwnership, WaitBudget lockBudget, CancellationToken cancellationToken)
    {
        Guid[] files;
        int count;

        using (_lock.EnterGuard())
        {
            files = ArrayPool<Guid>.Shared.Rent(Math.Max(_registry.GetFileCount(transaction), 1));
            count = _registry.CopyFiles(transaction, files);
        }

        int gone = 0;
        Exception? error = null;

        try
        {
            for (int i = 0; i < count; i++)
            {
                // An instance that has found that it is no longer the owner changes nothing more. The check of a run ends the session if it
                // fails, so the look that follows it sees that too.
                if (session.IsEnded || (checksOwnership && !ConfirmRunOwnershipWhenDue(session)))
                    break;

                JournalGroupRemoval removal;
                _lock.EnsureNotHeld();

                try
                {
                    removal = await _host.RemoveGroupAsync(files[i], lockBudget.Remaining, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    // The rest is left for a run. A rollback does not throw a cancellation: it says how far it got.
                    error = ex;
                    break;
                }
                catch (Exception ex)
                {
                    error ??= ex;
                    removal = JournalGroupRemoval.Stuck;
                }

                // The files whose groups are gone are kept at the front of the array, to be taken out of the set.
                if (removal is JournalGroupRemoval.Removed or JournalGroupRemoval.NotFound)
                    files[gone++] = files[i];
            }

            StepHook?.Invoke(JournalStep.RollbackGroupsRemoved, transaction.TransactionId);
            return SettleRollback(transaction, session, files.AsSpan(0, gone), error);
        }
        catch
        {
            // Something that is neither a failure of a removal nor a cancellation, such as an exception from a test hook: the rollback is no
            // longer this thread's, and what is in the set stays for a run.
            using (_lock.EnterGuard())
                transaction.IsBusy = false;

            throw;
        }
        finally
        {
            ArrayPool<Guid>.Shared.Return(files);
        }
    }

    // The last hold of a rollback: the files whose groups are gone leave the set, and if none is left, E is appended and the transaction is
    // forgotten, in one hold.
    private JournalRollbackResult SettleRollback(JournalTransaction transaction, JournalSession session, ReadOnlySpan<Guid> gone, Exception? error)
    {
        Span<byte> line = stackalloc byte[JournalSegmentFormat.StateLineLength];
        JournalSegmentFormat.Write(line, JournalSegmentLine.Ended(transaction.TransactionId));

        using var journal = session.EnterLock();

        transaction.IsBusy = false;

        // An operation of an ended session changes nothing in the set. The next session start reads the U and finishes the rollback, which
        // finds the groups that were removed here gone.
        if (journal.IsEnded)
            return new(JournalRollbackOutcome.SessionEnded, error ?? session.EndError);

        foreach (var fileGuid in gone)
            _registry.RemoveFile(transaction, fileGuid);

        if (_registry.GetFileCount(transaction) > 0)
            return new(JournalRollbackOutcome.Unfinished, error);

        // Every group is gone. E is not flushed: if it does not survive, the next session start finishes the rollback again and finds nothing.
        if (!journal.TryAppend(line, out _))
            return new(JournalRollbackOutcome.SessionEnded, session.EndError);

        EndLocked(transaction, JournalTransactionState.RolledBack);
        return new(JournalRollbackOutcome.RolledBack);
    }
}
