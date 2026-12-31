namespace FulcrumFS.Journal;

/// <summary>
/// What a run under a backup policy noted before its cut: the transactions that were staged at one moment, that moment, which is the
/// <c>read-from</c> of its change set, and, once the cut is made, the moment of the cut, which is its <c>read-to</c>, with the transactions that the
/// cut marked as reported (the plan's 7.1 and 7.2).
/// </summary>
/// <remarks>
/// <para>
/// One object goes through the three steps, so that they cannot come apart: <see cref="JournalEngine.TryNoteStaged"/> makes it,
/// <see cref="JournalEngine.WaitForStagedAsync"/> waits for what it notes, and <see cref="JournalEngine.TryCut(JournalSegment,
/// HashSet{JournalTransactionId}, JournalStagedNote?, CancellationToken)"/> marks from it, and from nothing else. A transaction is therefore never
/// marked that was not noted, and never marked before it was waited for, unless an earlier run had marked it already.</para>
/// <para>
/// <b>How a transaction that finishes is noticed.</b> Each transaction that is waited for holds this note (see
/// <see cref="JournalTransaction.AwaitedBy"/>), and the setter of its state tells the note when it stops being staged. So every way in which a
/// transaction can finish is noticed, in the hold of the journal lock that made the change, and nothing is polled.</para>
/// <para>
/// Threading. What it holds is changed only under the journal lock, in <see cref="JournalEngine"/> and in the setter of a transaction's state. The
/// two timestamps and the marked transactions do not change once the operation that made them has returned, and are the run's to read.</para>
/// </remarks>
internal sealed class JournalStagedNote
{
    private readonly List<JournalTransaction> _staged = [];
    private readonly HashSet<JournalTransactionId> _reported = [];

    // The number of transactions that are waited for and are still staged, and what completes when there is none left. There is no source if there
    // was nothing to wait for.
    private int _awaitedCount;
    private TaskCompletionSource? _allFinished;

    internal JournalStagedNote(JournalSession session, long timestamp)
    {
        Session = session;
        NotedTimestamp = timestamp;
    }

    /// <summary>
    /// Gets the session that the note was taken in. A cut in another session does not take it.
    /// </summary>
    public JournalSession Session { get; }

    /// <summary>
    /// Gets the monotonic time of the note, read in its hold of the journal lock. Every transaction whose staging was appended before it and that
    /// had not finished is in the note, so a transaction whose database commit may have landed, and which neither this run nor an earlier one
    /// reports, was staged after it, and that commit came after it too.
    /// </summary>
    public long NotedTimestamp { get; }

    /// <summary>
    /// Gets the monotonic time of the cut, read in its hold of the journal lock: every line of the run's input was appended before it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The cut has not been made.</exception>
    public long CutTimestamp
    {
        get => IsCut ? field : throw new InvalidOperationException("The cut has not been made.");
        private set;
    }

    /// <summary>
    /// Gets a value indicating whether the cut has been made with this note.
    /// </summary>
    public bool IsCut { get; private set; }

    /// <summary>
    /// Gets the transactions that the run has to report as staged, which are those that the cut marked: each that was staged at the note and was still
    /// staged at the cut, whether or not an earlier run had marked it. Empty until the cut is made.
    /// </summary>
    /// <remarks>
    /// Of the transactions that the cut notes as unfinished, every one that is not among these is unreported, and the run leaves the files that it is
    /// adding out of its report.
    /// </remarks>
    public IReadOnlySet<JournalTransactionId> Reported => _reported;

    /// <summary>
    /// Gets the watch of the files that transactions add from the cut on, which the hold of the cut starts, or <see langword="null"/> until the cut is
    /// made. The input of the run holds no <c>A</c> line of such a file, and each of its transactions is unreported. The run stops the watch
    /// (<see cref="JournalEngine.StopWatchingAdds"/>).
    /// </summary>
    public JournalAddWatch? AddsSinceCut { get; private set; }

    /// <summary>
    /// Gets a task that completes once each transaction that is waited for has finished. It never fails and is never cancelled.
    /// </summary>
    internal Task AllFinished => _allFinished?.Task ?? Task.CompletedTask;

    /// <summary>
    /// Gets or sets a value indicating whether the wait for the noted transactions is over: each has finished, or the time for it has passed.
    /// </summary>
    internal bool IsWaitOver { get; set; }

    /// <summary>
    /// Notes a staged transaction. One that no earlier run has marked is waited for. In the hold of the note.
    /// </summary>
    internal void AddLocked(JournalTransaction transaction)
    {
        _staged.Add(transaction);

        // One that stays staged is reported again by each run, and only the first of them waits for it.
        if (transaction.IsReported)
            return;

        transaction.AwaitedBy = this;
        _awaitedCount++;

        // Its continuations never run in the hold that completes it: the completion only queues them, and enters no lock of the journal's.
        _allFinished ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Notices that a transaction that is waited for is not staged any more. In the hold that changed its state.
    /// </summary>
    internal void NoteFinishedLocked()
    {
        if (--_awaitedCount is 0)
            _allFinished!.TrySetResult();
    }

    /// <summary>
    /// Marks each noted transaction that is still staged as reported, and keeps the watch of the adds that begin after the cut. In the hold of the cut.
    /// </summary>
    internal void MarkLocked(long timestamp, JournalAddWatch addsSinceCut)
    {
        CutTimestamp = timestamp;
        AddsSinceCut = addsSinceCut;
        IsCut = true;

        foreach (var transaction in _staged)
        {
            if (transaction.State is not JournalTransactionState.Staged)
                continue;

            transaction.IsReported = true;
            transaction.AwaitedBy = null;
            _reported.Add(transaction.TransactionId);
        }

        _staged.Clear();
    }
}
