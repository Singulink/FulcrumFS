namespace FulcrumFS.Journal;

/// <summary>
/// The state of a transaction as the owner holds it in memory, which is the state that the lines appended for it give. Each state says one thing
/// about two questions: whether the transaction is over for the caller that drives it, and what has become of the files it added.
/// </summary>
/// <remarks>
/// <para>
/// The first two states are those of a live transaction. In every other state the transaction is finished for its caller (see
/// <see cref="JournalTransaction.IsFinished"/>): every call for it is refused, except the commit of a transaction that was ended as lost.</para>
/// <para>
/// The registry (see <see cref="JournalRegistry"/>) holds a transaction while it is open, staged or being rolled back, and while it is lost and
/// has no lost file yet. In the last four states but that one the registry has forgotten the transaction: what is left of it is in the journal.
/// </para>
/// </remarks>
internal enum JournalTransactionState
{
    /// <summary>
    /// Live and not staged. No database references the files it lists.
    /// </summary>
    Open,

    /// <summary>
    /// Live and staged: its <c>S</c> line is appended, whether or not it is confirmed yet. Once it is confirmed the application's database commit
    /// may run, so a database may reference its files.
    /// </summary>
    Staged,

    /// <summary>
    /// Finished: being rolled back. Its <c>U</c> line is appended, nothing references the files it added, and their groups are being removed by
    /// the rollback that is under way, or wait for a run: to try again because one of them could not be removed, or to remove them for the first
    /// time because the run itself rolls the transaction back. The files whose groups are still there stay in the set of files until they are gone.
    /// </summary>
    RollingBack,

    /// <summary>
    /// Finished: committed. Its <c>C</c> line is appended, in its own session or as a late commit. Nothing is left in memory.
    /// </summary>
    Committed,

    /// <summary>
    /// Finished: rolled back, and nothing is left in memory. Nothing references the files it added. Their groups are gone and its <c>E</c> line
    /// is appended; or a run had reported it, its <c>B</c> line is appended, and its groups leave through a run; or it had no line in the journal
    /// and nothing to undo.
    /// </summary>
    RolledBack,

    /// <summary>
    /// Finished: ended while staged without being committed or rolled back, so nobody knows whether its database commit happened. Its files are
    /// kept and are indeterminate until a run resolves them. It stays in memory, with its files in the set, until a run has written its lost
    /// file. One right is left: a database commit that was in flight and returns successfully still commits it, as a late commit. That right is
    /// not left to a transaction of which a rollback had been accepted on the grounds that it did not commit (see
    /// <see cref="JournalTransaction.RollbackAccepted"/>).
    /// </summary>
    Lost,

    /// <summary>
    /// Finished: ended by a session start while it was not staged. It had ended with the session before; the start made sure of it in memory.
    /// Nothing references the files it added, and the session start that read its lines rolls it back.
    /// </summary>
    Abandoned,
}

/// <summary>
/// The in-memory side of one transaction of the journal: its state, what the owner has to remember about it, and the deletions that have not been
/// written yet.
/// </summary>
/// <remarks>
/// <para>
/// One instance stands for one transaction, from the moment it begins until it is finished. A transaction object of the public API that is used
/// again after a commit begins a new one for its next batch. A session start and a run also create one for a transaction that they found in the
/// journal and that the session has something left to do for: a rollback to finish, or a lost transaction that has no lost file yet.</para>
/// <para>
/// It holds no list of the files the transaction added: those are in the owner's one set (see <see cref="JournalRegistry"/>), which a rollback
/// takes them from.</para>
/// <para>
/// Threading. <see cref="State"/>, the mark, the note of a run that waits for the transaction, the note of an attempt and of how it ended, the
/// acceptance of a rollback, the note of a call that is under way with the time that the last one ended, and the count of the deletions that the
/// registry counts change only under the journal lock, in <see cref="JournalEngine"/>: the report of how an attempt ended can come from a failure
/// hook on any thread. Everything else belongs to the caller that drives the transaction, which serializes its calls: the public transaction does
/// that with its own lock. Ending a transaction never waits for that lock, so a session start is not held up by a pipeline or by a database commit
/// that hangs. A run that rolls an idle transaction back is the one other thing that changes what belongs to the caller, and it does so only while no
/// call is under way.</para>
/// </remarks>
internal sealed class JournalTransaction
{
    private volatile JournalTransactionState _state;
    private List<JournalLine>? _deletions;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalTransaction"/> class in the specified state and in the session that it belongs to.
    /// </summary>
    /// <param name="transactionId">The ID that the lines of the transaction carry.</param>
    /// <param name="session">The session of the journal that the transaction belongs to.</param>
    /// <param name="state">The state the transaction is entered in.</param>
    /// <param name="beganTimestamp">The monotonic time at which the transaction began (see <see cref="BeganTimestamp"/>).</param>
    internal JournalTransaction(JournalTransactionId transactionId, JournalSession session, JournalTransactionState state, long beganTimestamp)
    {
        TransactionId = transactionId;
        Session = session;
        _state = state;
        BeganTimestamp = beganTimestamp;
        IdleSince = beganTimestamp;
    }

    /// <summary>
    /// Gets the ID that the lines of the transaction carry in the journal.
    /// </summary>
    public JournalTransactionId TransactionId { get; }

    /// <summary>
    /// Gets the session of the journal that the transaction belongs to: the one it was begun in, or, for a transaction that a session start or a
    /// run entered from the journal, the session of that start or run.
    /// </summary>
    /// <remarks>
    /// A transaction does not outlive its session. Once the session has ended, every operation on the transaction fails or does nothing, and nothing
    /// that such an operation does changes the set of files. What <see cref="State"/> says is then the state that the lines appended in that session
    /// gave: the next session start reads the journal and decides, and ends in memory whatever is still there.
    /// </remarks>
    public JournalSession Session { get; }

    /// <summary>
    /// Gets the monotonic time, as the journal's time provider counts it, at which the transaction began: the call that began it, or for a
    /// transaction that a session start or a run entered from the journal, the moment it was entered. The set of files carries it in the status
    /// of each file the transaction adds, so that a run can tell how long a lost file has waited on an open transaction.
    /// </summary>
    /// <remarks>
    /// A transaction that is entered from the journal was begun by an earlier session, of this instance or of another, whose clock this one
    /// cannot read; its age is counted from its entry, which never makes it older than it is.
    /// </remarks>
    public long BeganTimestamp { get; }

    /// <summary>
    /// Gets or sets the state. It is changed only under the journal lock, and can be read anywhere: a value read outside the lock may be out of date by the
    /// time it is used, so whatever depends on it is decided under the lock.
    /// </summary>
    /// <remarks>
    /// A change that ends the staging of a transaction that a run waits for tells the run (see <see cref="AwaitedBy"/>). It is made here so that no way in
    /// which a transaction can finish is missed.
    /// </remarks>
    public JournalTransactionState State
    {
        get => _state;
        internal set {
            _state = value;

            if (AwaitedBy is { } note && value is not JournalTransactionState.Staged)
            {
                AwaitedBy = null;
                note.NoteFinishedLocked();
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the transaction is finished for the caller that drives it: it is no longer open or staged, or its session
    /// has ended. Nothing can be added to or deleted through a finished transaction, and it cannot be staged, attempted or rolled back. The one
    /// call that is still honoured is the commit of a staged transaction that became lost or whose session ended.
    /// </summary>
    /// <remarks>
    /// This is what the public transaction goes by when it decides whether a call throws. A transaction whose session has ended is finished
    /// whatever its state says: one that was not staged is rolled back by the next session start, and one that was staged is lost.
    /// </remarks>
    public bool IsFinished => _state > JournalTransactionState.Staged || Session.IsEnded;

    /// <summary>
    /// Gets or sets a value indicating whether a line of the transaction has been appended to the journal: an add, or deletions that were
    /// written out. A transaction that has none writes no state line either, since nothing in the journal could be decided by one.
    /// </summary>
    internal bool HasLines { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the staging of the transaction has returned as staged: its line has had its confirmed flush, or
    /// it had nothing to write. Until then no database commit attempt is started for the transaction, although it is staged in memory from the
    /// append of its line.
    /// </summary>
    internal bool IsStagingConfirmed { get; set; }

    /// <summary>
    /// Gets or sets what the commit of the transaction came to, once it has been made; <see langword="null"/> before. A commit is made once, a
    /// late commit included, which is tried once whatever it comes to: a commit that is asked for again is told this.
    /// </summary>
    internal JournalCommitResult? CommitResult { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the transaction has deleted a file. A commit that holds a deletion waits for the confirmed flush
    /// of its line, where one that only adds waits for nothing.
    /// </summary>
    public bool HasDeletions { get; internal set; }

    /// <summary>
    /// Gets the number of deletions that are held in memory.
    /// </summary>
    /// <remarks>
    /// The deletions that a staging wrote stay in memory until the transaction is over, since removal at commit works from them; only those that
    /// were written out early, past a threshold, are dropped, and those of a transaction that is rolled back.
    /// </remarks>
    public int PendingDeletionCount => _deletions?.Count ?? 0;

    /// <summary>
    /// Gets or sets the number of deletions that the registry counts for the transaction in the total of all transactions (see
    /// <see cref="JournalRegistry.CountDeletion"/>): those it holds in memory, for as long as it is open or staged. Read and set under the journal
    /// lock, by the registry.
    /// </summary>
    internal int CountedDeletions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether deletions of the transaction were written out early, past a threshold, and dropped from memory.
    /// Removal at commit works from memory only, so it leaves those for a run.
    /// </summary>
    public bool WroteDeletionsOut { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether a run has reported the transaction to the backup while it was staged. From the moment the mark is
    /// set, a rollback of the transaction goes through a run. Read and set under the journal lock.
    /// </summary>
    /// <remarks>
    /// It is set in the hold of the run's cut, and nowhere else (see <see cref="JournalStagedNote"/>). It stands even if the run then reports nothing, because
    /// its change set could not be committed, and it is never taken back: the rollback then goes through a run without need, which is harmless.
    /// </remarks>
    public bool IsReported { get; internal set; }

    /// <summary>
    /// Gets or sets the note of the run that waits for the transaction to finish, or <see langword="null"/> if none does. Read and set under the journal
    /// lock.
    /// </summary>
    /// <remarks>
    /// A run that gave its wait up leaves the note here until the transaction finishes or the next run takes its own, which replaces it. That is harmless:
    /// one run at a time is inside its steps, so nothing waits on the note that is replaced.
    /// </remarks>
    internal JournalStagedNote? AwaitedBy { get; set; }

    /// <summary>
    /// Gets a value indicating whether every database commit attempt since the staging is known not to have committed: no attempt was started, or each one
    /// ended in an exception that proves the database did not commit. Only then can a staged transaction be rolled back; otherwise it becomes lost.
    /// </summary>
    public bool IsKnownNotCommitted => !OutcomeUnknown && !AttemptInFlight;

    /// <summary>
    /// Gets a value indicating whether the entry stands for a transaction that a session start or a run found in the journal, and not for a
    /// transaction of a caller.
    /// </summary>
    internal bool IsFromDisk { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether a thread is removing the groups of the transaction at this moment. A run leaves such a rollback
    /// alone. Read and set under the journal lock.
    /// </summary>
    internal bool IsBusy { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a call of the caller that drives the transaction is under way. A transaction that has one is not idle,
    /// however long the call takes. Read and set under the journal lock (see <see cref="JournalEngine.BeginCall"/>).
    /// </summary>
    internal bool IsInCall { get; set; }

    /// <summary>
    /// Gets or sets the monotonic time since which the transaction is idle while no call is under way: the end of the last one, or its begin before the
    /// first. A run rolls back a transaction that is not staged and has been idle for longer than the longest idle time. Read and set under the journal
    /// lock.
    /// </summary>
    internal long IdleSince { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a run rolled the transaction back because it was idle for too long. It is set once, before the
    /// <see cref="State"/> that says that the transaction is finished, so whoever has read that state, also outside the journal lock, reads this as it
    /// is.
    /// </summary>
    internal bool IsRolledBackAsIdle { get; set; }

    /// <summary>
    /// Gets or sets the monotonic time at which the transaction was staged or, later, at which its last database commit attempt started. A transaction that
    /// stays staged for longer than the longest database commit from this moment is ended as lost. Read and set under the journal lock.
    /// </summary>
    internal long AttemptTimestamp { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a database commit attempt was started and has not been reported as failed. Read and set under the
    /// journal lock.
    /// </summary>
    internal bool AttemptInFlight { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an attempt since the staging ended in a way that does not prove the database did not commit. It is never
    /// taken back: an attempt that fails definitely after one whose outcome is unknown may have failed because the first one landed. Read and set
    /// under the journal lock.
    /// </summary>
    internal bool OutcomeUnknown { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a rollback of the staged transaction was accepted on the grounds that its database commit did not
    /// happen: every attempt was known not to have committed, or the caller of the stage object said so. It is set in the first hold of the
    /// rollback, before anything else is looked at, and is never taken back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// From then on no commit is honoured for the transaction, whatever the rollback comes to. That matters when the rollback does not get to
    /// remove anything, because its line could not be appended or was not confirmed, which ends the session, or because the session had ended
    /// before it: the next session start then holds the transaction as lost if it does not read a line of the rollback. A commit of a lost
    /// transaction is otherwise honoured, because its database commit may have been in flight. Here none can have been, so such a commit is a
    /// caller that contradicts itself, and honoured it would carry out the deletions of a transaction whose database commit did not happen.</para>
    /// <para>
    /// It is set also by a rollback on those grounds that finds the staging lost already, by the end of its session or by a run: the rollback
    /// then does nothing else. Only the stage form of the public API can commit a staging after a rollback of the transaction, and the grounds
    /// are what the caller knew, not how far the journal had got. A transaction that became lost and was given no such rollback (it was over age,
    /// it was disposed of with an outcome that is unknown, or its session ended) keeps the right. Read and set under the journal lock.</para>
    /// </remarks>
    internal bool RollbackAccepted { get; set; }

    /// <summary>
    /// Gets the deletions that are held in memory, as the lines they become.
    /// </summary>
    internal List<JournalLine> Deletions => _deletions ??= [];

    /// <summary>
    /// Drops the deletions that are held in memory, with the list that held them.
    /// </summary>
    internal void DropDeletions() => _deletions = null;
}
