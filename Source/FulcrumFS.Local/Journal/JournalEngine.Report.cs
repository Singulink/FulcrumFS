namespace FulcrumFS.Journal;

/// <content>
/// What a run under a backup policy does with the staged transactions before its cut (the plan's 7.1 and 7.2): the note of them, and the wait for
/// them to finish. The mark is made by the cut itself (see <see cref="TryCut(JournalSegment, HashSet{JournalTransactionId}, JournalStagedNote?,
/// CancellationToken)"/>).
/// </content>
/// <remarks>
/// <para>
/// <b>Why the three belong together.</b> A run reports a transaction that is staged at its cut as one whose outcome is not known, and from then on the
/// chains may hold copies of its files, so its rollback has to go through a run. That holds because the mark and the switch of the segment are one
/// hold, and a rollback reads the mark in the hold in which it appends its line. A transaction that finishes before the cut has its line in the input
/// of the run and is reported by its outcome; one that finishes after it is marked, and writes <c>B</c> if it is rolled back. There is no moment
/// between the two.</para>
/// <para>
/// A run without a policy takes no note: it waits for nothing and marks nothing. Neither does a run of an instance without backup services, which makes
/// no cut (see <see cref="RepoHousekeeping"/>).</para>
/// </remarks>
internal sealed partial class JournalEngine
{
    /// <summary>
    /// The longest time that a run waits for the staged transactions that it noted, counted from the note by the monotonic clock (the plan's 7.1,
    /// decision 84).
    /// </summary>
    internal static readonly TimeSpan StagedWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Notes the transactions that are staged now, and the time, in one hold of the journal lock, which a run under a backup policy does before its
    /// cut.
    /// </summary>
    /// <returns>The note, or <see langword="null"/> if the journal has no session or the session has ended. A caller that runs with a policy ends its
    /// run on <see langword="null"/> and never passes it on to the cut, which takes it for a run without a policy.</returns>
    /// <remarks>
    /// <para>
    /// A transaction is staged from the append of its <c>S</c>, so one whose staging still waits for its confirmed flush is noted as well.</para>
    /// <para>
    /// One that is staged and wrote no line is not noted: nothing of it is in the journal, so the run has nothing to report of it, and its rollback
    /// writes nothing.</para>
    /// </remarks>
    public JournalStagedNote? TryNoteStaged()
    {
        if (_session is not { } session)
            return null;

        JournalStagedNote note;

        using (var journal = session.EnterLock())
        {
            if (journal.IsEnded)
                return null;

            // Read in the hold: a staging that is appended after it was not staged at that time.
            note = new JournalStagedNote(session, _time.GetTimestamp());

            foreach (var transaction in _registry.Transactions)
            {
                if (transaction is { State: JournalTransactionState.Staged, HasLines: true })
                    note.AddLocked(transaction);
            }
        }

        StepHook?.Invoke(JournalStep.StagedNoted, default);
        return note;
    }

    /// <summary>
    /// Adds the IDs of the transactions that a run has reported while they were staged and that have not been committed or rolled back since: those that are
    /// still staged, and those that have become lost and have no lost file yet. The base of a backup marks their files as indeterminate.
    /// </summary>
    public void GetReportedTransactions(HashSet<JournalTransactionId> transactions)
    {
        using (_lock.EnterGuard())
        {
            foreach (var transaction in _registry.Transactions)
            {
                if (transaction is { IsReported: true, State: JournalTransactionState.Staged or JournalTransactionState.Lost })
                    transactions.Add(transaction.TransactionId);
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if a transaction is adding the file that has not finished and that no run has reported. A report leaves such a file out,
    /// whatever lists it, and the touches of its variants stay until the transaction has finished.
    /// </summary>
    public bool IsBeingAddedUnreported(Guid fileGuid)
    {
        return TryGetFileStatus(fileGuid, out var status) && !status.IsReported && status.Phase is not JournalFilePhase.Lost;
    }

    /// <summary>
    /// Waits until each noted transaction that no earlier run has marked has finished, by whatever way, or until <see cref="StagedWait"/> has passed
    /// since the note.
    /// </summary>
    /// <param name="note">The note.</param>
    /// <param name="cancellationToken">The run's token, which is cancelled when the session ends, when a session start begins and when the instance is
    /// disposed. A cancelled wait leaves nothing behind: the cut does not take the note, and the next run takes its own.</param>
    /// <returns><see langword="true"/> if each has finished; <see langword="false"/> if the time has passed, in which case the cut marks those that are
    /// still staged by then.</returns>
    /// <remarks>
    /// The wait holds nothing, so stagings, commits and rollbacks go on. A healthy transaction finishes in milliseconds, and with nothing to wait for
    /// this returns at once.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    public async ValueTask<bool> WaitForStagedAsync(JournalStagedNote note, CancellationToken cancellationToken = default)
    {
        _lock.EnsureNotHeld();

        var allFinished = note.AllFinished;
        var remaining = StagedWait - _time.GetElapsedTime(note.NotedTimestamp);

        // A timeout is an outcome here and not a failure, and a cancellation is thrown below.
        if (!allFinished.IsCompleted && remaining > TimeSpan.Zero)
            await allFinished.WaitAsync(remaining, _time, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        cancellationToken.ThrowIfCancellationRequested();

        note.IsWaitOver = true;
        return allFinished.IsCompleted;
    }
}
