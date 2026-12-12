using System.Buffers;
using System.Runtime.InteropServices;

namespace FulcrumFS.Journal;

/// <content>
/// Staging, and the check that precedes each database commit attempt of a staged transaction.
/// </content>
internal sealed partial class JournalEngine
{
    /// <summary>
    /// Stages a transaction: appends the deletions it still holds in memory and its <c>S</c> line in one write, and waits for the confirmed flush
    /// of that write. Only when this returns <see cref="JournalStageOutcome.Staged"/> may the application's database commit run, once the check
    /// that precedes each attempt has passed (see <see cref="TryBeginAttempt"/>). A staging that is followed at once by a database commit
    /// attempt is made with <see cref="StageAndBeginAttemptAsync"/>, which begins that attempt itself.
    /// </summary>
    /// <param name="transaction">The transaction, which must not be staged.</param>
    /// <param name="cancellationToken">A token that cancels the staging before anything is appended. The transaction is then still open with
    /// everything it held. Once <c>S</c> is appended the token is no longer observed, so a caller is never told "cancelled" about a transaction
    /// that is staged.</param>
    /// <remarks>
    /// <para>
    /// <b>The invariant this keeps: a file is referenced only after its transaction is staged.</b> The database commit runs only once the
    /// <c>S</c> line is on disk and the instance was the owner by a check that began after it was. If another instance had taken the lock before
    /// that check, the check would have read its session ID and failed, and no database commit would run. Since it passed, that instance had not
    /// begun to read the journal: it reads the <c>S</c> and holds the transaction as lost, never as one to roll back.</para>
    /// <para>
    /// In one hold of the journal lock the staging checks that the session has not ended, makes its one append, and makes the transaction staged
    /// in memory: memory holds the state that the appended lines give, whether or not the line is confirmed yet. A transaction that added nothing
    /// and deleted nothing has no line in the journal and writes none: it is staged in memory alone.</para>
    /// <para>
    /// What the staging comes to, by where it failed:</para>
    /// <list type="bullet">
    /// <item>Before the append, because the session had ended: <see cref="JournalStageOutcome.SessionEnded"/>. Nothing was written, and the
    /// transaction has ended with its session.</item>
    /// <item>Before the append, because the token was cancelled: an <see cref="OperationCanceledException"/>. Nothing was written and the
    /// transaction is still open.</item>
    /// <item>At the append or at the confirmed flush: <see cref="JournalStageOutcome.SessionEnded"/>. The session has ended, whichever of the two
    /// it was, and the transaction with it. <b>The library rolls nothing back and stages nothing again:</b> the next session start decides from the
    /// journal. It holds the transaction as lost if it reads the <c>S</c>, also when the database commit never ran, because it cannot know that;
    /// and rolls it back if it does not.</item>
    /// </list>
    /// <para>
    /// <b>Each result means one thing.</b> The staging answers what the transaction is when its confirmed flush has returned. If a run has
    /// ended the transaction as lost meanwhile, because the flush outlasted the longest database commit, the staging says
    /// <see cref="JournalStageOutcome.BecameLost"/> and not that the transaction is staged: the database commit must not run, and a commit
    /// for it is refused.</para>
    /// <para>
    /// The deletions that the staging wrote stay in memory, for the removal at commit that works from them.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction is already staged.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before anything was appended. The transaction is still open.</exception>
    public ValueTask<JournalStageResult> StageAsync(JournalTransaction transaction, CancellationToken cancellationToken = default)
    {
        return StageCoreAsync(transaction, beginsAttempt: false, cancellationToken);
    }

    /// <summary>
    /// Stages a transaction as <see cref="StageAsync"/> does and begins its first database commit attempt in the same call: what a commit
    /// around a database commit does, and what the stage form does when it hands its stage object out. When this returns
    /// <see cref="JournalStageOutcome.Staged"/> the start of the attempt is noted and the database commit may run at once, with no further
    /// check.
    /// </summary>
    /// <param name="transaction">The transaction, which must not be staged.</param>
    /// <param name="cancellationToken">A token that cancels the staging before anything is appended (see <see cref="StageAsync"/>).</param>
    /// <remarks>
    /// <para>
    /// <b>Why the first attempt is begun here and nowhere else.</b> Every database commit attempt is preceded by an ownership check (the plan's
    /// 5.2). For the attempt that follows a staging at once, the confirmed flush of the staging is that check: the instance was the owner by a
    /// check that began after the <c>S</c> was on disk. It is that check for this one attempt only, and only because nothing comes between the
    /// two. So the attempt is noted in the hold of the journal lock in which the staging is confirmed, and the journal remembers nothing of the
    /// confirmed flush beyond that hold. <b>No caller can use it later:</b> a call that staged and returned without running its database
    /// commit, cancelled or thrown out of or for any other reason, has no cover left to hand to the next call, whose attempt goes through
    /// <see cref="TryBeginAttempt"/> and makes an ownership check of its own. Otherwise an instance that lost the lock after the staging could
    /// start a database commit, up to a health-check interval later, for a transaction that the new owner already holds as lost.</para>
    /// <para>
    /// A caller that does not go on to run the database commit after all reports the attempt as one that certainly did not commit
    /// (<see cref="ReportAttemptFailed"/>), since it never ran. A caller that fails to leaves an attempt that was noted and never reported,
    /// which is the safe side: the staging counts as one whose outcome is unknown, and a rollback of it makes the transaction lost.</para>
    /// <para>
    /// A transaction that added nothing and deleted nothing writes no line, so there is no confirmed flush for its first attempt to stand on,
    /// and that attempt makes the ownership check that every attempt makes.</para>
    /// <para>
    /// What the staging comes to is what <see cref="StageAsync"/> says, with one more case of
    /// <see cref="JournalStageOutcome.SessionEnded"/>: the staging was confirmed, and the session ended before the attempt could be noted,
    /// or at the ownership check of a transaction that wrote nothing. The database commit must not run.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction is already staged.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before anything was appended. The transaction is still open.</exception>
    public ValueTask<JournalStageResult> StageAndBeginAttemptAsync(JournalTransaction transaction, CancellationToken cancellationToken = default)
    {
        return StageCoreAsync(transaction, beginsAttempt: true, cancellationToken);
    }

    private ValueTask<JournalStageResult> StageCoreAsync(JournalTransaction transaction, bool beginsAttempt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var outcome = TryAppendStaging(transaction, out var ticket, out bool isAppended);

        if (outcome is not JournalStageOutcome.Staged)
            return new(new JournalStageResult(outcome, outcome is JournalStageOutcome.SessionEnded ? transaction.Session.EndError : null));

        if (isAppended)
            return ConfirmStagingAsync(transaction, ticket, beginsAttempt);

        // Nothing was written, so there is nothing to confirm, and no confirmed flush that an attempt could stand on.
        transaction.IsStagingConfirmed = true;

        if (!beginsAttempt)
            return new(new JournalStageResult(JournalStageOutcome.Staged));

        // The first attempt of a transaction with no line makes the ownership check that every attempt makes.
        return new(TryBeginAttempt(transaction) switch
        {
            JournalAttemptResult.Started => new JournalStageResult(JournalStageOutcome.Staged),
            JournalAttemptResult.SessionEnded => new JournalStageResult(JournalStageOutcome.SessionEnded, transaction.Session.EndError),
            _ => new JournalStageResult(transaction.State is JournalTransactionState.Lost ? JournalStageOutcome.BecameLost : JournalStageOutcome.TransactionEnded),
        });
    }

    /// <summary>
    /// Makes the check that precedes each database commit attempt, and notes the start of the attempt: the transaction is still staged, its
    /// session has not ended, and the instance is still the owner. If this does not return <see cref="JournalAttemptResult.Started"/>, the
    /// database commit must not run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The invariant this keeps: the library starts no database commit for a transaction that has become lost or whose session has ended.</b>
    /// The test that the transaction is still staged and the note of the attempt are one hold of the journal lock, as is everything that makes a
    /// transaction lost. So within a process no attempt starts after its transaction became lost, which is what bounds the wait before a lost
    /// transaction is put to the database.</para>
    /// <para>
    /// <b>The ownership check.</b> A check follows the note, with nothing to flush and outside the journal lock. If it fails, the note is
    /// taken back in a second hold: no attempt was made. The session has then ended, and the transaction with it. So an instance that has
    /// lost the lock starts no attempt for a transaction that the new owner already holds as lost, except in the instant after the check,
    /// which a generous longest database commit covers. <b>Every attempt that is begun here makes that check.</b> The one attempt that
    /// makes none is the one that a staging begins itself, in the hold in which it is confirmed
    /// (<see cref="StageAndBeginAttemptAsync"/>): the confirmed flush of the staging is its check. Nothing of that flush is remembered for
    /// an attempt that comes later, in the same call or in another.</para>
    /// <para>
    /// <b>It may be called more than once for one staging.</b> With the delegate form of the public API it is called before each run of the
    /// delegate but the one that the call which staged makes, whose attempt the staging began. With the stage form the library does not see
    /// the attempts a framework makes: the staging that hands the stage object out begins the first, and this is called each time the stage
    /// is asked for again, which notes another attempt, makes its ownership check and restarts the time that the age limit is counted from.
    /// An attempt that was noted and never reported as failed did not end in a definite failure: the next note makes the staging unknown.
    /// </para>
    /// <para>
    /// The check is synchronous I/O, as an ownership check is.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction is not staged yet, or its staging has not returned: it has to be staged, with
    /// its staging confirmed, before a database commit is attempted.</exception>
    public JournalAttemptResult TryBeginAttempt(JournalTransaction transaction)
    {
        var session = transaction.Session;
        bool wasInFlight;
        bool wasUnknown;
        long previousTimestamp;

        using (var journal = session.EnterLock())
        {
            if (transaction.State is not JournalTransactionState.Staged)
            {
                if (transaction.State is JournalTransactionState.Open && !journal.IsEnded)
                    throw new InvalidOperationException("A transaction has to be staged before a database commit is attempted.");

                return transaction.State is JournalTransactionState.Open ? JournalAttemptResult.SessionEnded : JournalAttemptResult.TransactionEnded;
            }

            if (journal.IsEnded)
                return JournalAttemptResult.SessionEnded;

            // Staged in memory from the append of its S, and not confirmed yet: the staging has not returned. No attempt starts before it has.
            if (!transaction.IsStagingConfirmed)
                throw new InvalidOperationException("The staging of the transaction has not been confirmed, so no database commit may be attempted yet.");

            StepHook?.Invoke(JournalStep.AttemptChecked, transaction.TransactionId);

            wasInFlight = transaction.AttemptInFlight;
            wasUnknown = transaction.OutcomeUnknown;
            previousTimestamp = transaction.AttemptTimestamp;

            // An attempt that was started and never reported did not end in a definite failure.
            if (wasInFlight)
                transaction.OutcomeUnknown = true;

            transaction.AttemptInFlight = true;
            transaction.AttemptTimestamp = _time.GetTimestamp();
        }

        StepHook?.Invoke(JournalStep.AttemptNoted, transaction.TransactionId);

        // Outside the journal lock: a check that fails ends the session, which enters that lock.
        if (session.ConfirmOwnership())
            return JournalAttemptResult.Started;

        // The note is taken back: no attempt was made. The session has ended, so nothing else of memory is touched.
        using (_lock.EnterGuard())
        {
            transaction.AttemptInFlight = wasInFlight;
            transaction.OutcomeUnknown = wasUnknown;
            transaction.AttemptTimestamp = previousTimestamp;
        }

        return JournalAttemptResult.SessionEnded;
    }

    /// <summary>
    /// Records how a database commit attempt that <see cref="TryBeginAttempt"/> or the staging started has failed, if the transaction is still
    /// staged in a session that goes on. For a staging that has ended it does nothing.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="isDefinite"><see langword="true"/> if the failure proves that the database did not commit: the classifier said so.
    /// <see langword="false"/> for anything else: an exception the classifier does not call definite, a cancellation once the database commit had
    /// been called, no classifier, or a classifier that threw.</param>
    /// <remarks>
    /// <para>
    /// "Unknown" is never taken back. A staging starts as certainly not committed and stays so while every attempt ends in a definite failure.
    /// One attempt that ends any other way makes it unknown for the rest of the staging, whatever later attempts do: the first attempt can commit
    /// on the server while the client times out, and the retry then fails on a duplicate key precisely because the first one landed. A rollback
    /// on the strength of that last exception would remove files a committed row references.</para>
    /// <para>
    /// The report is made in a hold of the journal lock, which orders it against the check before an attempt and against a rollback: with the
    /// stage form of the public API it comes from a failure hook on any thread, without the lock of the transaction. A staging that has become
    /// lost or whose session has ended keeps what it had, so a report that comes after that cannot make it look certainly not committed.
    /// </para>
    /// </remarks>
    public void ReportAttemptFailed(JournalTransaction transaction, bool isDefinite)
    {
        using var journal = transaction.Session.EnterLock();

        if (transaction.State is not JournalTransactionState.Staged || journal.IsEnded)
            return;

        transaction.AttemptInFlight = false;

        if (!isDefinite)
            transaction.OutcomeUnknown = true;
    }

    // The append of a staging: the deletions still in memory and S in one write, in one hold of the journal lock with the check that the session
    // has not ended and the transaction's change to staged in memory. The lines are made outside the lock.
    private JournalStageOutcome TryAppendStaging(JournalTransaction transaction, out JournalSession.AppendTicket ticket, out bool isAppended)
    {
        var deletions = CollectionsMarshal.AsSpan(transaction.Deletions);
        var id = transaction.TransactionId;

        // A transaction that added nothing and deleted nothing has no line in the journal, and gets none.
        bool writes = transaction.HasLines || deletions.Length > 0;
        byte[]? buffer = null;
        int length = 0;

        ticket = default;
        isAppended = false;

        try
        {
            if (writes)
            {
                buffer = ArrayPool<byte>.Shared.Rent((deletions.Length * JournalSegmentFormat.FileLineLength) + JournalSegmentFormat.StateLineLength);
                length = WriteDeletions(buffer, id, deletions);
                length += JournalSegmentFormat.Write(buffer.AsSpan(length), JournalSegmentLine.Staged(id));
            }

            using var journal = transaction.Session.EnterLock();

            if (transaction.State > JournalTransactionState.Staged)
                return JournalStageOutcome.TransactionEnded;

            if (journal.IsEnded)
                return JournalStageOutcome.SessionEnded;

            ThrowIfStaged(transaction);

            // An append that fails has ended the session in this hold, and nothing has changed in memory.
            if (writes && !journal.TryAppend(buffer.AsSpan(0, length), out ticket))
                return JournalStageOutcome.SessionEnded;

            transaction.HasLines |= writes;
            transaction.AttemptInFlight = false;
            transaction.OutcomeUnknown = false;
            transaction.AttemptTimestamp = _time.GetTimestamp();
            transaction.State = JournalTransactionState.Staged;

            isAppended = writes;
            return JournalStageOutcome.Staged;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask<JournalStageResult> ConfirmStagingAsync(
        JournalTransaction transaction, JournalSession.AppendTicket ticket, bool beginsAttempt)
    {
        StepHook?.Invoke(JournalStep.StagingAppended, transaction.TransactionId);

        // No token: once S is appended, the staging runs to its end.
        if (await ticket.FlushAsync().ConfigureAwait(false) is not JournalFlushResult.Confirmed)
        {
            // The session has ended, and the transaction with it. Nothing is rolled back and nothing is staged again.
            return new(JournalStageOutcome.SessionEnded, transaction.Session.EndError);
        }

        StepHook?.Invoke(JournalStep.StagingFlushed, transaction.TransactionId);

        // The staging answers what the transaction is when its flush has returned, in one hold with the note that it is confirmed. A run can
        // have ended the transaction as lost meanwhile, for its age, while the flush hung: the staging then says so, and is not confirmed, so
        // that no database commit is started and none is honoured for it.
        using (var journal = transaction.Session.EnterLock())
        {
            if (transaction.State is not JournalTransactionState.Staged)
            {
                return new(transaction.State is JournalTransactionState.Lost ? JournalStageOutcome.BecameLost : JournalStageOutcome.TransactionEnded);
            }

            // The check that precedes an attempt reads this, in a hold of its own.
            transaction.IsStagingConfirmed = true;

            if (beginsAttempt)
            {
                // The session can have ended since the flush was confirmed, at a fault that another operation met. No database commit is
                // started for a transaction whose session has ended.
                if (journal.IsEnded)
                    return new(JournalStageOutcome.SessionEnded, transaction.Session.EndError);

                // The first attempt, noted in the hold in which the staging is confirmed: the confirmed flush that has just returned is its
                // ownership check. Nothing is kept of that for a later attempt, so the cover cannot outlive this call (see
                // StageAndBeginAttemptAsync).
                StepHook?.Invoke(JournalStep.AttemptChecked, transaction.TransactionId);

                transaction.AttemptInFlight = true;
                transaction.AttemptTimestamp = _time.GetTimestamp();
            }
        }

        return new(JournalStageOutcome.Staged);
    }
}
