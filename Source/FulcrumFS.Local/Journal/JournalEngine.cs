using System.Buffers;
using System.Runtime.InteropServices;

namespace FulcrumFS.Journal;

/// <summary>
/// A point in the work of a <see cref="JournalEngine"/> at which a test may observe progress, run something as a concurrent operation would, or throw
/// from <see cref="JournalEngine.StepHook"/> to leave what a crash at that point leaves. The hook is never set in production use.
/// </summary>
/// <remarks>
/// Unless a step says otherwise it is raised without the journal lock, with the ID of the transaction concerned, or the default value where the
/// step is not about one transaction.
/// </remarks>
internal enum JournalStep
{
    /// <summary>
    /// An add has entered its file in the set and appended its line, and has not asked for the confirmed flush of the line yet.
    /// </summary>
    AddAppended,

    /// <summary>
    /// A staging has appended its deletions and its <c>S</c> line, and has not asked for the confirmed flush yet. The transaction is staged in
    /// memory.
    /// </summary>
    StagingAppended,

    /// <summary>
    /// The confirmed flush of a staging has returned as confirmed, and the staging has not yet looked at what the transaction is by now, nor
    /// noted that it is confirmed. Raised without the journal lock.
    /// </summary>
    StagingFlushed,

    /// <summary>
    /// The check that precedes a database commit attempt has found the transaction still staged, and the start of the attempt has not been noted
    /// yet. Raised with the journal lock held, so the hook must not call into the journal. It is there so that a test fails if the test and the
    /// note are ever made in two holds. A staging that begins the first attempt itself raises it too, in the hold in which it is confirmed.
    /// </summary>
    AttemptChecked,

    /// <summary>
    /// The start of a database commit attempt has been noted, and the ownership check that follows the note has not been made yet.
    /// </summary>
    AttemptNoted,

    /// <summary>
    /// A commit has appended its <c>C</c> line in the transaction's own session, and has not asked for the confirmed flush that a commit with a
    /// deletion waits for.
    /// </summary>
    CommitAppended,

    /// <summary>
    /// A late commit is about to ask its host for the take of the repository lock.
    /// </summary>
    LateCommitTaking,

    /// <summary>
    /// A late commit has appended its lone <c>C</c> line, and has not asked for the confirmed flush that a commit with a deletion waits for.
    /// </summary>
    LateCommitAppended,

    /// <summary>
    /// A rollback has appended its <c>U</c> line, and has not asked for the confirmed flush that the rollback of a staged transaction waits for,
    /// nor removed a group.
    /// </summary>
    RollbackAppended,

    /// <summary>
    /// A rollback has been through the groups of its transaction, and has not appended its <c>E</c> line or settled what is left in memory yet.
    /// </summary>
    RollbackGroupsRemoved,

    /// <summary>
    /// A run has found a staged transaction to be over age and has not ended it yet. Raised with the journal lock held, so the hook must not call
    /// into the journal. It is there so that a test fails if the test and the ending are ever made in two holds.
    /// </summary>
    OverAgeTested,

    /// <summary>
    /// A run has found a transaction that is not staged to be idle for too long and has not rolled it back yet. Raised with the journal lock held, so
    /// the hook must not call into the journal. It is there so that a test fails if the test and the rollback are ever made in two holds.
    /// </summary>
    IdleTested,

    /// <summary>
    /// A session start has ended the transactions in memory and has read nothing yet.
    /// </summary>
    SessionTransactionsEnded,

    /// <summary>
    /// A session start has listed the journal directory and has read nothing of its input yet.
    /// </summary>
    SessionInputListed,

    /// <summary>
    /// A session start has read its input and written and flushed its carry to a temporary file, and has not made the ownership check that
    /// precedes the move yet. Nothing has been moved, deleted or removed.
    /// </summary>
    SessionInputRead,

    /// <summary>
    /// A session start has moved its carry into place and has not deleted its input yet.
    /// </summary>
    SessionCarryMoved,

    /// <summary>
    /// A session start has deleted its input and what was left over, and has not created its segment yet.
    /// </summary>
    SessionInputDeleted,

    /// <summary>
    /// A session start has created its segment and has entered nothing in memory yet.
    /// </summary>
    SessionSegmentCreated,

    /// <summary>
    /// A session start has entered the rollbacks and the lost transactions of its carry in memory, and has not removed a group yet.
    /// </summary>
    SessionEntered,

    /// <summary>
    /// The end of a resolution has moved the waiting file that holds its answers into place, and has not deleted the lost file yet. Raised with the
    /// journal lock held, so the hook must not call into the journal. It is there for what a crash between the move and the deletion leaves.
    /// </summary>
    ResolutionMoved,
}

/// <summary>
/// The engine of the owner's journal: what is in memory about the transactions in progress, and the lines that each operation of a
/// transaction appends to the active segment, from the moment the transaction begins until it is committed, rolled back or lost.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it is.</b> The journal belongs to the one instance that owns the repository. It does not take the repository lock, run a pipeline,
/// create or remove a group, or call the application: what it needs from the repository it asks of an <see cref="IJournalHost"/>. It does not
/// decide what the public API throws either. Each operation says what it came to, and its caller turns that into the behaviour of a transaction.
/// A segment is written through a <see cref="JournalSession"/>, the journal is read with a <see cref="JournalReader"/>, and a carry is written with
/// a <see cref="JournalCarryWriter"/>; this type is what decides which line is written when, and what is in memory with it.</para>
/// <para>
/// <b>A transaction's state is its state lines,</b> in the order they are appended: <c>S</c>, <c>C</c>, <c>U</c>, <c>B</c>, <c>E</c> and
/// <c>L</c>. A state change is one appended line, made under the journal lock together with the change in memory that belongs to it, so memory
/// always holds the state that the appended lines give.</para>
/// <para>
/// <b>The confirmed flush is the arbiter.</b> A line counts only once the segment was flushed and the instance was confirmed to be the owner by a
/// check that began after the flush had returned. Four operations wait for it: an add, before its caller creates the group; a staging, before
/// the database commit; the rollback of a transaction whose <c>S</c> was appended, before it removes a group; and a commit that holds a deletion.
/// </para>
/// <para>
/// <b>One response to every fault: the session ends.</b> A failed append, a failed flush and a failed ownership check end the session, and a
/// transaction does not outlive its session: every operation on a transaction of an ended session fails or does nothing, and changes nothing in
/// memory, the set of files included. Nothing is tried again, written later or rolled back on account of a fault. The next session start reads
/// the journal as it would after a crash and decides: a transaction that was not staged is rolled back, a staged one is lost, a committed one
/// stands, and a rollback that was begun is finished. One thing crosses a session: a database commit that returns for a transaction that is
/// lost or whose session has ended is written as a late commit, which is tried once.</para>
/// <para>
/// <b>Acting by path.</b> Nothing here stops an instance that has lost the repository lock without knowing it except a check that is written
/// down. Each place that creates, moves or removes something by path, or that lets its caller do so, says which confirmed flush or check covers
/// it. The argument is the same each time: another instance writes and flushes its session ID before it reads anything in the journal, so if a
/// check that began after a line was flushed found this instance's own ID, the other instance had not begun to read, and it reads the line.
/// </para>
/// <para>
/// <b>Locks.</b> Every append and every change in memory is made under the journal lock (see <see cref="Lock"/>), which is a leaf: it is held
/// for an append or a short read, and never across a flush, a wait, an ownership check or a call to the host. Calls for one transaction are
/// serialized by the caller, which is the public transaction with its own lock. Calls for different transactions, a session start and what a
/// run asks for can be made at the same time. A session start and the steps of a run never overlap each other; the repository sees to that, and
/// the journal throws if they do.</para>
/// </remarks>
internal sealed partial class JournalEngine
{
    private readonly JournalDirectory _directory;
    private readonly IJournalHost _host;
    private readonly TimeProvider _time;
    private readonly JournalEngineOptions _options;

    // The journal lock: the one in-process lock of the owner that orders every change of a transaction's state against every reading of what is
    // in memory. Every session of the journal appends under it, and it outlives them all.
    //
    // The rules:
    // - It is a leaf. Nothing else is taken while it is held: no file lock, no variant lock, no transaction's lock.
    // - It is held for an append or a short read, never across a flush, a wait, an ownership check, a database commit or a pipeline. Nothing is
    //   created under it either.
    // - A change in memory and the line that says it are one hold.
    // - It orders things within one process only. What an instance that has lost the repository lock can still do is settled by the confirmed
    //   flush.
    private readonly LeafLock _lock = new();

    private readonly JournalRegistry _registry;

    // The monotonic time at which each transaction that this session made lost became lost: at its start, by its decision, or later, by a
    // rollback, a dispose or the age limit. A lost transaction is not put to the database before it has been lost for the longest database
    // commit, and for these that is measured from here, so a system clock that jumps cannot shorten the wait. One that was already lost when
    // the session started is measured from the time of its L line, which is the time in the name of its lost file. Read and changed under the
    // journal lock.
    private readonly Dictionary<JournalTransactionId, long> _lostSince = [];

    // The transactions for which a late commit was appended and on which no run has acted yet: those of this session, noted in the hold that
    // appended the line, and those that the session start found in its input. A resolution skips a lost transaction whose ID is here. Read and
    // changed under the journal lock.
    private readonly HashSet<JournalTransactionId> _lateCommits = [];

    // The session that the last session start made, which is the one a new transaction begins in. Null until the first start. Written under the
    // journal lock.
    private volatile JournalSession? _session;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalEngine"/> class. Nothing is read or created: the journal has no session until its
    /// first session start.
    /// </summary>
    /// <param name="directory">The journal directory of the repository, which must exist with its directories of lost files and waiting files.
    /// </param>
    /// <param name="host">The repository, for what the journal needs of it.</param>
    /// <param name="timeProvider">The source of the system time, which the lines that hold a time take, and of the monotonic time, which measures
    /// waits.</param>
    /// <param name="options">The settings.</param>
    public JournalEngine(JournalDirectory directory, IJournalHost host, TimeProvider timeProvider, JournalEngineOptions options)
    {
        options.Validate();

        _directory = directory;
        _host = host;
        _time = timeProvider;
        _options = options;
        _registry = new JournalRegistry(_lock);
    }

    /// <summary>
    /// Gets the journal lock, for the readings that the later steps of a run make under it.
    /// </summary>
    /// <remarks>
    /// It is offered for readings only. Every change that belongs under it is an operation of this type, so that the rules of the lock are
    /// written once.
    /// </remarks>
    public LeafLock Lock => _lock;

    /// <summary>
    /// Gets the journal directory.
    /// </summary>
    public JournalDirectory Directory => _directory;

    /// <summary>
    /// Gets the session that the last session start made, or <see langword="null"/> before the first. It may have ended since.
    /// </summary>
    public JournalSession? Session => _session;

    /// <summary>
    /// Gets the number of transactions in memory: those that are not staged, staged or being rolled back, and those that are lost and have no
    /// lost file yet.
    /// </summary>
    public int TransactionCount
    {
        get {
            using (_lock.EnterGuard())
                return _registry.TransactionCount;
        }
    }

    /// <summary>
    /// Gets the number of files in the set of files that unfinished transactions added.
    /// </summary>
    public int FileCount
    {
        get {
            using (_lock.EnterGuard())
                return _registry.FileCount;
        }
    }

    /// <summary>
    /// Gets the number of deletions that the transactions which are open or staged hold in memory, all together, which
    /// <see cref="JournalEngineOptions.TotalDeletionSpillThreshold"/> bounds.
    /// </summary>
    public int HeldDeletionCount
    {
        get {
            using (_lock.EnterGuard())
                return _registry.HeldDeletionCount;
        }
    }

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="JournalStep"/>. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<JournalStep, JournalTransactionId>? StepHook { get; set; }

    /// <summary>
    /// Begins a transaction in the session that the journal has: creates its ID and enters it in memory. Nothing is written until the
    /// transaction adds a file, writes deletions out or is staged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A public transaction calls this at the first add, deletion or staging of each batch, and only once the instance holds the repository lock
    /// and has a session: a session start ends every transaction that the journal has in memory.</para>
    /// <para>
    /// The session can have ended between the caller's take and this call, through a fault met on another thread. The transaction is then one
    /// of an ended session and is not entered in memory: its first operation fails as any operation of an ended session does, before anything
    /// is written and before any database commit runs.</para>
    /// <para>
    /// The transaction begins with a call under way, since it is always the first call of a batch that begins it: the caller says when that call
    /// ends, as for every later one (see <see cref="EndCall"/>).</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">No session of the journal has been started: the caller has not made sure of the repository
    /// lock.</exception>
    public JournalTransaction Begin()
    {
        var session = _session ?? throw new InvalidOperationException("No session of the journal has been started. Make sure of the repository lock first.");

        var transaction = new JournalTransaction(JournalTransactionId.Create(), session, JournalTransactionState.Open, _time.GetTimestamp()) {
            IsInCall = true,
        };

        using (var journal = session.EnterLock())
        {
            if (!journal.IsEnded)
                _registry.Add(transaction);
        }

        return transaction;
    }

    /// <summary>
    /// Notes that a call of the caller that drives a transaction is under way, which is made before the call looks at anything of the transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is what decides between a call and a run that rolls the transaction back because it is idle (see <see cref="RollBackIdle"/>): both are
    /// one hold of the journal lock. Either the note comes first, and the transaction is not idle until the call has ended, however long it takes;
    /// or the rollback does, and the call finds the transaction finished.</para>
    /// <para>
    /// The caller serializes its calls, so one is under way at most. The note means nothing for a transaction that is staged or finished.</para>
    /// </remarks>
    public void BeginCall(JournalTransaction transaction)
    {
        using (_lock.EnterGuard())
            transaction.IsInCall = true;
    }

    /// <summary>
    /// Notes that the call that was under way has ended, whatever it came to: the transaction is idle from now until its next call.
    /// </summary>
    public void EndCall(JournalTransaction transaction)
    {
        using (_lock.EnterGuard())
        {
            transaction.IdleSince = _time.GetTimestamp();
            transaction.IsInCall = false;
        }
    }

    /// <summary>
    /// Records that a transaction is adding a file, which must be done before the file's group is created: the file enters the set of files being
    /// added, its <c>A</c> line is appended, and the line has its confirmed flush.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the new file.</param>
    /// <returns><see cref="JournalAddResult.Added"/> if the caller may create the group. Any other result means that nothing may be created.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>ACTS BY PATH, THROUGH ITS CALLER: the group is created only on <see cref="JournalAddResult.Added"/>,</b> which is returned only once the
    /// line has had its confirmed flush. That keeps the invariant that a file being added is listed before it exists: the line is on disk, and
    /// the instance was the owner by a check that began after it was. If another instance had taken the lock before that check, the check would
    /// have read its session ID and failed; since it passed, that instance had not begun to read the journal, so it reads the line and rolls the
    /// transaction back. A group that the caller creates after that is listed by no unfinished transaction of the new owner and is never
    /// referenced, which costs its space and nothing else.</para>
    /// <para>
    /// The caller holds the file's lock from before this call until the add returns to its own caller, and has checked under that lock that the
    /// ID is not taken: the lock was free and there is no group. A rollback takes the same lock for each file it removes, so within one process
    /// an add and the rollback of its transaction cannot cross.</para>
    /// <para>
    /// The check that the session has not ended, the file entering the set and the append of the line are one hold of the journal lock. If the
    /// line is then not confirmed, the session has ended, and the file is left in the set: an operation of an ended session changes nothing in
    /// it, since the entry may by then be the one that a new session made for the rollback of this transaction.</para>
    /// <para>
    /// A file ID that was passed to this method must never be passed again, whatever the result: its line may be in the journal, and the rollback
    /// of the transaction would remove whatever group has that ID by then.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction is staged, or an unfinished transaction is already adding the file.</exception>
    public ValueTask<JournalAddResult> AddAsync(JournalTransaction transaction, Guid fileGuid)
    {
        var result = TryAppendAdd(transaction, fileGuid, out var ticket);
        return result is JournalAddResult.Added ? ConfirmAddAsync(transaction, ticket) : new(result);
    }

    /// <summary>
    /// Records that a transaction deletes a file. The deletion is held in memory and written when the transaction is staged, which is before the
    /// application's database commit and all that is required. Past the threshold of one transaction, or of all transactions together, the deletions
    /// that this transaction holds are appended as <c>D</c> lines without a flush and dropped from memory.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file. The caller has checked that the file exists.</param>
    /// <remarks>
    /// <para>
    /// The <c>D</c> lines of a transaction that is not staged mean nothing: a rollback ignores them, and a transaction that a session start finds
    /// not staged is rolled back. So they need no flush of their own, nothing has to search them, and a file that is deleted twice is simply
    /// listed twice. The confirmed flush of the staging covers them, because a confirmed line implies that every line appended before it is on
    /// disk.</para>
    /// <para>
    /// The total of all transactions (<see cref="JournalEngineOptions.TotalDeletionSpillThreshold"/>) is brought down by the transaction that takes it
    /// past the threshold, which writes out its own deletions, however few they are. The other transactions keep theirs, and go past their own
    /// threshold or not as before.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The transaction is staged.</exception>
    public JournalDeleteResult Delete(JournalTransaction transaction, Guid fileGuid)
    {
        // In one hold: the total counts the deletions of the transactions that are open or staged, and a transaction stops being either in a hold.
        using (var journal = transaction.Session.EnterLock())
        {
            if (transaction.State > JournalTransactionState.Staged)
                return JournalDeleteResult.TransactionEnded;

            if (journal.IsEnded)
                return JournalDeleteResult.SessionEnded;

            ThrowIfStaged(transaction);

            transaction.Deletions.Add(JournalLine.Delete(fileGuid));
            transaction.HasDeletions = true;
            _registry.CountDeletion(transaction);

            if (transaction.PendingDeletionCount <= _options.DeletionSpillThreshold && _registry.HeldDeletionCount <= _options.TotalDeletionSpillThreshold)
                return JournalDeleteResult.Recorded;
        }

        return WriteDeletionsOut(transaction);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the file was added by the transaction and the transaction is not staged and its session has not ended.
    /// Deleting such a file discards the add: its group is removed at once (see <see cref="DiscardAdd"/>), where deleting any other file is
    /// recorded for a run.
    /// </summary>
    public bool IsOwnUnstagedAdd(JournalTransaction transaction, Guid fileGuid)
    {
        using var journal = transaction.Session.EnterLock();

        return !journal.IsEnded && transaction.State is JournalTransactionState.Open &&
            _registry.TryGetFile(fileGuid, out var adding) && ReferenceEquals(adding, transaction);
    }

    /// <summary>
    /// Settles the file of an add that failed after its line was confirmed, or of an add that the transaction discards by deleting a file that it
    /// added itself and has not staged, once the caller has tried to remove the group.
    /// </summary>
    /// <param name="transaction">The transaction that added the file.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="removal">What the removal of the group came to. <see cref="JournalGroupRemoval.NotFound"/> if the group was never created.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>ACTS BY PATH, THROUGH ITS CALLER, WITH NO OWNERSHIP CHECK:</b> the caller removes the group at once by a rename into the working
    /// directory, under the file's lock, before it calls this. None is needed. The transaction is not staged, so no database references the file,
    /// and an instance that has taken the lock meanwhile read the transaction's lines with no <c>S</c> among them and rolls it back, which
    /// removes the same group. The caller makes sure of that with <see cref="IsOwnUnstagedAdd"/>, or because it is inside the add itself.</para>
    /// <para>
    /// The file leaves the set only when its group is gone or was never created. A file whose group could not be removed, which then has the
    /// whole-file delete marker, stays in the set until its transaction is finished, so that a rollback removes it; and the transaction holds a
    /// deletion of it, so that a commit sends the group through a run like any other deletion and never reports it as added. The line of the add
    /// stays in the journal either way.</para>
    /// </remarks>
    public JournalDiscardResult DiscardAdd(JournalTransaction transaction, Guid fileGuid, JournalGroupRemoval removal)
    {
        bool isGone = removal is JournalGroupRemoval.Removed or JournalGroupRemoval.NotFound;

        using (var journal = transaction.Session.EnterLock())
        {
            if (transaction.State is not JournalTransactionState.Open)
                return JournalDiscardResult.TransactionEnded;

            // An operation of an ended session changes nothing in the set: the entry may be the one that a new session made for the rollback of
            // this transaction, which removes the group if it is still there.
            if (journal.IsEnded)
                return JournalDiscardResult.SessionEnded;

            if (isGone)
            {
                _registry.RemoveFile(transaction, fileGuid);
                return JournalDiscardResult.Discarded;
            }
        }

        return Delete(transaction, fileGuid) switch
        {
            JournalDeleteResult.Recorded => JournalDiscardResult.DeletionRecorded,
            JournalDeleteResult.SessionEnded => JournalDiscardResult.SessionEnded,
            _ => JournalDiscardResult.TransactionEnded,
        };
    }

    /// <summary>
    /// Gets the transaction that is adding a file and its state, if an unfinished transaction added the file: one that is not staged, staged or
    /// being rolled back, or one that is lost and has no lost file yet.
    /// </summary>
    public bool TryGetFileStatus(Guid fileGuid, out JournalFileStatus status)
    {
        using (_lock.EnterGuard())
        {
            if (_registry.TryGetFile(fileGuid, out var transaction))
            {
                status = JournalRegistry.GetStatus(transaction);
                return true;
            }
        }

        status = default;
        return false;
    }

    /// <summary>
    /// Takes a copy of the set of files that unfinished transactions added, each with the state of its transaction at this moment, in one hold of
    /// the journal lock. A run resolves lost files against it.
    /// </summary>
    /// <param name="files">The dictionary the set is copied to.</param>
    public void CopyFilesTo(Dictionary<Guid, JournalFileStatus> files)
    {
        using (_lock.EnterGuard())
            _registry.CopyFilesTo(files);
    }

    /// <summary>
    /// Returns <see langword="true"/> if a transaction with the specified ID is in memory: one that is not staged, staged or being rolled back,
    /// or one that is lost and has no lost file yet.
    /// </summary>
    public bool IsInMemory(JournalTransactionId id)
    {
        using (_lock.EnterGuard())
            return _registry.Contains(id);
    }

    /// <summary>
    /// Marks a staged transaction as reported to the backup by a run, and returns <see langword="false"/> if the transaction is not in memory
    /// and staged. From this moment a rollback of the transaction appends <c>B</c> and removes no group.
    /// </summary>
    /// <remarks>
    /// Marks exist only under a backup policy, and the run that sets them does so in the hold of its cut; this is the mark alone, which the
    /// rollback after a report is built on. A rollback reads the mark in the same hold of the journal lock in which it appends its <c>B</c> or its
    /// <c>U</c>, so a transaction whose groups are already being removed directly is never marked.
    /// </remarks>
    public bool TryMarkReported(JournalTransactionId id)
    {
        using (_lock.EnterGuard())
        {
            if (!_registry.TryGet(id, out var transaction) || transaction.State is not JournalTransactionState.Staged)
                return false;

            transaction.IsReported = true;
            return true;
        }
    }

    /// <summary>
    /// Gets the monotonic time at which this session made a transaction lost, if it did. A lost transaction with no such time was already lost
    /// when the session started, and its age is taken from the time of its <c>L</c> line, which is the time in the name of its lost file.
    /// </summary>
    public bool TryGetLostTimestamp(JournalTransactionId id, out long timestamp)
    {
        using (_lock.EnterGuard())
            return _lostSince.TryGetValue(id, out timestamp);
    }

    /// <summary>
    /// Forgets the monotonic time at which this session made a transaction lost, and returns <see langword="false"/> if it held none. A run calls
    /// this once the lost file of the transaction is gone: resolved, or deleted because its files have gone or because a late commit came for it.
    /// </summary>
    public bool ForgetLostTimestamp(JournalTransactionId id)
    {
        using (_lock.EnterGuard())
            return _lostSince.Remove(id);
    }

    private static void ThrowIfStaged(JournalTransaction transaction)
    {
        if (transaction.State is JournalTransactionState.Staged)
            throw new InvalidOperationException("A staged transaction cannot be added to, deleted through or staged again.");
    }

    // Writes the lines of deletions that a transaction holds in memory, and returns the number of bytes written.
    private static int WriteDeletions(Span<byte> destination, JournalTransactionId transaction, ReadOnlySpan<JournalLine> deletions)
    {
        int position = 0;

        foreach (var deletion in deletions)
            position += JournalSegmentFormat.Write(destination[position..], JournalSegmentLine.Delete(transaction, deletion.FileGuid));

        return position;
    }

    // The append of an add, in one hold of the journal lock with the check that the session has not ended and the file entering the set.
    private JournalAddResult TryAppendAdd(JournalTransaction transaction, Guid fileGuid, out JournalSession.AppendTicket ticket)
    {
        Span<byte> line = stackalloc byte[JournalSegmentFormat.FileLineLength];
        JournalSegmentFormat.Write(line, JournalSegmentLine.Add(transaction.TransactionId, fileGuid));

        ticket = default;

        using var journal = transaction.Session.EnterLock();

        if (transaction.State > JournalTransactionState.Staged)
            return JournalAddResult.TransactionEnded;

        if (journal.IsEnded)
            return JournalAddResult.SessionEnded;

        ThrowIfStaged(transaction);

        if (!_registry.TryAddFile(transaction, fileGuid))
            throw new InvalidOperationException($"The file '{fileGuid:D}' is already being added by an unfinished transaction.");

        if (!journal.TryAppend(line, out ticket))
        {
            // The append failed and has ended the session in this hold. The file is taken out again in the same hold, so nothing has changed.
            _registry.RemoveFile(transaction, fileGuid);
            return JournalAddResult.SessionEnded;
        }

        transaction.HasLines = true;
        NoteAddLocked(fileGuid);

        return JournalAddResult.Added;
    }

    private async ValueTask<JournalAddResult> ConfirmAddAsync(JournalTransaction transaction, JournalSession.AppendTicket ticket)
    {
        StepHook?.Invoke(JournalStep.AddAppended, transaction.TransactionId);

        // A flush that is not confirmed means that the session has ended. Nothing is taken back: the line stays, and so does the file in the set.
        return await ticket.FlushAsync().ConfigureAwait(false) is JournalFlushResult.Confirmed ? JournalAddResult.Added : JournalAddResult.SessionEnded;
    }

    // Appends the deletions that a transaction holds in memory as D lines, in one append and without a flush, and drops them from memory. The
    // lines are made outside the journal lock, which is held for the append alone: only the call that is under way changes the list.
    private JournalDeleteResult WriteDeletionsOut(JournalTransaction transaction)
    {
        var deletions = CollectionsMarshal.AsSpan(transaction.Deletions);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(deletions.Length * JournalSegmentFormat.FileLineLength);

        try
        {
            int length = WriteDeletions(buffer, transaction.TransactionId, deletions);

            using (var journal = transaction.Session.EnterLock())
            {
                if (transaction.State is not JournalTransactionState.Open)
                    return JournalDeleteResult.TransactionEnded;

                if (journal.IsEnded || !journal.TryAppend(buffer.AsSpan(0, length), out _))
                    return JournalDeleteResult.SessionEnded;

                transaction.HasLines = true;
                transaction.WroteDeletionsOut = true;

                // The list goes with them, and not only what is in it: many transactions can each have written out a long one.
                _registry.ReleaseDeletions(transaction);
                transaction.DropDeletions();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return JournalDeleteResult.Recorded;
    }

    // Ends a transaction in memory: its files leave the set, its deletions leave the count, the registry forgets it, and it gets its final state,
    // in the one hold of the journal lock that the caller is in, which is the hold that appended the line that says so. An object that the registry
    // does not hold, as a transaction of an earlier session is once a session start has been through memory, only gets its state.
    //
    // A committed transaction keeps its deletions, which removal at commit works from, and so does a lost one, which can still be committed late.
    private void EndLocked(JournalTransaction transaction, JournalTransactionState finalState)
    {
        _registry.RemoveFiles(transaction);
        _registry.ReleaseDeletions(transaction);
        _registry.Remove(transaction);

        if (finalState is JournalTransactionState.RolledBack)
            transaction.DropDeletions();

        transaction.IsBusy = false;
        transaction.State = finalState;
    }

    // Makes a staged transaction lost: the L line and the change in memory are one hold, which the caller is in. The files that the transaction
    // added stay in the set, marked lost by the state of their transaction, until a run has written its lost file and that run's carry is in
    // place. The line is not flushed: if it does not survive, the next session start finds the transaction staged and makes it lost then.
    //
    // Returns false if the line could not be appended, in which case the session has ended in this hold and nothing has changed in memory: the
    // transaction is staged in an ended session, which is lost all the same, by the decision of the next session start.
    private bool TryMakeLostLocked(JournalSession session, JournalTransaction transaction)
    {
        _lock.EnsureHeld();

        if (transaction.HasLines)
        {
            Span<byte> line = stackalloc byte[JournalSegmentFormat.TimedStateLineLength];
            JournalSegmentFormat.Write(line, JournalSegmentLine.Lost(transaction.TransactionId, _time.GetUtcNow().UtcDateTime));

            if (!session.TryAppend(line, out _))
                return false;

            transaction.State = JournalTransactionState.Lost;
            _registry.ReleaseDeletions(transaction);
            _lostSince[transaction.TransactionId] = _time.GetTimestamp();
        }
        else
        {
            // Nothing of it is in the journal, so there is nothing to write a lost file from, and nothing for memory to hold.
            EndLocked(transaction, JournalTransactionState.Lost);
        }

        return true;
    }

    // How much longer a piece of work may go on waiting, where it has one limit for all of its waits together, as a session start has. The
    // default value has no limit.
    private readonly struct WaitBudget
    {
        private readonly TimeProvider? _time;
        private readonly long _start;
        private readonly TimeSpan _limit;

        public WaitBudget(TimeProvider time, TimeSpan limit)
        {
            _time = time;
            _start = time.GetTimestamp();
            _limit = limit;
        }

        // Infinite without a limit, and never less than zero, which means one attempt and no wait.
        public TimeSpan Remaining
        {
            get {
                if (_time is null)
                    return Timeout.InfiniteTimeSpan;

                var left = _limit - _time.GetElapsedTime(_start);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }
}
