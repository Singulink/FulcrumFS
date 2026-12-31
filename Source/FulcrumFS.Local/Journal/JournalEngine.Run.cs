namespace FulcrumFS.Journal;

/// <content>
/// What a housekeeping run asks of the journal: the hold of its cut, with the marks that a backup policy adds, the ending of staged transactions
/// that are over age, the rollback of open ones that are idle, the finishing of rollbacks, and the forgetting of lost transactions whose lost
/// files are written. The run itself is not here.
/// </content>
internal sealed partial class JournalEngine
{
    // When the step of a run that is finishing rollbacks last confirmed that the instance owns the repository. Used by that step only, of which
    // there is one at a time.
    private long _runOwnershipConfirmedAt;

    // What the journal holds for a run to consume, as the owner knows it in memory from the session start or from the last run, so that a run
    // with nothing to consume costs no I/O for the journal. Read and changed under the journal lock.
    //
    // Whether the carry that counts holds a line that a run can act on: a deletion that was released and is not finished, a late commit, or
    // the lines of a transaction that is finished or lost. The lines of a transaction that is unfinished in memory are not among them: when it
    // finishes, it appends a line to the active segment.
    private bool _carryHoldsWork;

    // Whether the carry holds a released deletion of a file that is still readable, which only a run with a cut-off acts on.
    private bool _carryHoldsUnreleasedWork;

    // Whether a cut has closed a segment that no carry has been written from yet: a run that made its cut and did not get to put its carry in
    // place. The next run reads the same input again.
    private bool _hasClosedInput;

    // The length of the lines of the segments that a cut has closed and no carry has been written from yet, past their headers.
    private long _closedInputLength;

    // The number of late commits that failed since a run last took the count. Changed with interlocked operations.
    private int _lateCommitsFailed;

    // The day folders of the waiting files that hold, or may hold, a waiting file, in order, as the session start or the last run found them.
    private readonly List<JournalWaitingDay> _waitingDays = [];

    /// <summary>
    /// Makes the hold of the cut of a run without a backup policy, which marks nothing (see <see cref="TryCut(JournalSegment,
    /// HashSet{JournalTransactionId}, JournalStagedNote?, CancellationToken)"/>).
    /// </summary>
    public bool TryCut(JournalSegment next, HashSet<JournalTransactionId> unfinished, CancellationToken cancellationToken = default)
    {
        return TryCut(next, unfinished, null, cancellationToken);
    }

    /// <summary>
    /// Makes the hold of a run's cut: makes a newly created segment the active one, notes which transactions are unfinished in memory at that
    /// moment, and marks those that the run reports as staged, in one hold of the journal lock.
    /// </summary>
    /// <param name="next">The new segment, which the run has created and flushed outside the journal lock, under the number above the highest of
    /// its listing. The session owns it once the cut is made.</param>
    /// <param name="unfinished">The set that the IDs of the transactions that are unfinished in memory are added to: those that are not staged,
    /// staged, or being rolled back. A lost transaction is not one of them, although the session still holds it and its files are still in the
    /// set: its <c>L</c> line decides what a run does with it.</param>
    /// <param name="note">The run's note of the staged transactions, for which it has waited, or <see langword="null"/> for a run without a backup
    /// policy. Each noted transaction that is still staged is marked as reported, and the note then holds which they are, the time of the cut and the watch
    /// of the files that are added from then on.</param>
    /// <param name="cancellationToken">The run's token. A run that has been cancelled makes no cut.</param>
    /// <returns><see langword="true"/> if the cut was made; <see langword="false"/> if the run has been cancelled, the journal has no session, the
    /// session has ended or the note is of another session, in which case nothing has changed, nothing was noted or marked, and the segment is still
    /// the run's to close.</returns>
    /// <remarks>
    /// <para>
    /// A run carries the lines of each transaction that is noted here into its carry as they are, and decides every other transaction of its
    /// input from its lines. The switch and the note are one hold, because every change of a transaction's state is one hold with its line: a
    /// line that is appended before this hold is in the segment that the cut closes and its transaction is in memory as that line left it, and a
    /// line that is appended after it is in the new segment. So no transaction is ever found in neither.</para>
    /// <para>
    /// <b>The marks are set in the same hold,</b> and a rollback reads the mark in the hold in which it appends its <c>B</c> or its <c>U</c>. So a noted
    /// transaction either finished before the cut, and the run reports it by the line that says so, or is marked by it, and its rollback goes through
    /// a run. A transaction that was staged after the note is not marked: it is unreported, and its rollback removes its groups directly.</para>
    /// <para>
    /// <b>The watch of the adds starts in the same hold.</b> A file enters the set in the hold in which its <c>A</c> is appended, so every file that a
    /// transaction adds has its line in the input of the run or is in the watch, and none is in both.</para>
    /// <para>
    /// <b>The flush of the closed segment belongs to the writer:</b> the next shared flush makes it first and then closes the handle, whoever
    /// asks for it (<see cref="JournalSession.FlushAsync()"/>). A run that is cancelled after its cut leaves nothing undone.</para>
    /// <para>
    /// The run creates the segment, which is what acts by path here, after the ownership check that precedes the step; this hold creates
    /// nothing.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The noted transactions have not been waited for, or a cut was already made with the note.</exception>
    public bool TryCut(
        JournalSegment next, HashSet<JournalTransactionId> unfinished, JournalStagedNote? note, CancellationToken cancellationToken = default)
    {
        if (note is { IsWaitOver: false } or { IsCut: true })
            throw new InvalidOperationException("A cut takes a note once, after the wait for the transactions in it.");

        if (_session is not { } session || (note is not null && !ReferenceEquals(note.Session, session)))
            return false;

        // Made outside the hold, which only starts it.
        var addWatch = note is null ? null : new JournalAddWatch(_lock);

        using var journal = session.EnterLock();
        long closedLength = GetLineLength(journal.ActiveSegment);

        if (cancellationToken.IsCancellationRequested || !journal.TrySwitchSegment(next))
            return false;

        StepHook?.Invoke(JournalStep.SegmentSwitched, default);

        foreach (var transaction in _registry.Transactions)
        {
            if (transaction.State is JournalTransactionState.Open or JournalTransactionState.Staged or JournalTransactionState.RollingBack)
                unfinished.Add(transaction.TransactionId);
        }

        // Until a carry that was written from it is in place, the segment that the cut closed is input that no run has consumed.
        _hasClosedInput = true;
        _closedInputLength += closedLength;

        // Read in the hold and after the switch: every line of the input was appended before it.
        if (note is not null)
        {
            _addWatches.Add(new WeakReference<JournalAddWatch>(addWatch!));
            note.MarkLocked(_time.GetTimestamp(), addWatch!);
        }

        return true;
    }

    /// <summary>
    /// Gets what the journal holds for a run to consume, as it is known in memory: nothing is read from disk.
    /// </summary>
    /// <param name="waitingDays">The list that the day folders of the waiting files are added to, in order, as the session start or the last
    /// run that consumed found them.</param>
    /// <remarks>
    /// A run decides from this whether it cuts, after its first two steps, which can append lines. With nothing to consume it makes no cut and
    /// costs no I/O for the journal.
    /// </remarks>
    public JournalRunWork GetRunWork(List<JournalWaitingDay> waitingDays)
    {
        if (_session is not { } session)
            return default;

        using var journal = session.EnterLock();

        waitingDays.AddRange(_waitingDays);
        long activeLength = GetLineLength(journal.ActiveSegment);

        return new JournalRunWork(
            SegmentHoldsLine: activeLength > 0,
            HasClosedInput: _hasClosedInput,
            CarryHoldsWork: _carryHoldsWork,
            CarryHoldsUnreleasedWork: _carryHoldsUnreleasedWork,
            UnconsumedLength: _closedInputLength + activeLength);
    }

    /// <summary>
    /// Gets the length of the lines that no run has consumed, in bytes, as <see cref="JournalRunWork.UnconsumedLength"/> counts it; zero before
    /// the first session start. Nothing is read from disk.
    /// </summary>
    public long UnconsumedLength
    {
        get {
            if (_session is not { } session)
                return 0;

            using var journal = session.EnterLock();
            return _closedInputLength + GetLineLength(journal.ActiveSegment);
        }
    }

    /// <summary>
    /// Gets the earliest monotonic time, in the readings of the journal's clock, at which a transaction that is staged now can be over age and
    /// ended as lost by a run (see <see cref="EndOverAgeStaged"/>), or <see langword="null"/> if none is staged. Nothing is read from disk.
    /// </summary>
    /// <remarks>
    /// The age is counted from the start of the transaction's last database commit attempt, or from its staging if none has started (the plan's
    /// 5.6). An attempt that starts later moves the time on, so the schedule asks again when the time comes rather than keep what it was told
    /// (the plan's 7.7, rule 2). A transaction is over age once its age is more than the longest database commit, so the time returned is the
    /// first reading that is past that by at least one tick of a <see cref="TimeSpan"/>.
    /// </remarks>
    public long? EarliestOverAgeTimestamp
    {
        get {
            if (_session is not { } session)
                return null;

            long? earliest = null;

            using (var journal = session.EnterLock())
            {
                if (journal.IsEnded)
                    return null;

                foreach (var transaction in _registry.Transactions)
                {
                    if (transaction.State is JournalTransactionState.Staged && (earliest is not { } e || transaction.AttemptTimestamp < e))
                        earliest = transaction.AttemptTimestamp;
                }
            }

            if (earliest is not { } start)
                return null;

            // Rounded up, so that the reading that is returned is over age by the journal's own measure.
            var age = _options.LongestDatabaseCommit + TimeSpan.FromTicks(1);
            long length = (long)Math.Ceiling(age.Ticks * (double)_time.TimestampFrequency / TimeSpan.TicksPerSecond);

            return start + length;
        }
    }

    /// <summary>
    /// Returns the number of late commits that failed since the last call, and starts the count again. A run takes it for its result.
    /// </summary>
    /// <remarks>
    /// A late commit is tried once, so each transaction counts once at most: its take, its append or the confirmation of its line failed, and
    /// the transaction stays lost for a resolution to settle.
    /// </remarks>
    public int TakeLateCommitsFailed() => Interlocked.Exchange(ref _lateCommitsFailed, 0);

    /// <summary>
    /// Gives back the memory that a peak made the tables of the engine take, if they hold far less now. A run calls this at its end.
    /// </summary>
    /// <remarks>
    /// The tables are those of the transactions that are not finished, the files that they added, and what is noted of the transactions that this
    /// session made lost and of late commits. They shrink as transactions finish, which gives nothing back by itself. The trim is one hold of the
    /// journal lock, for the time it takes to copy what is left in them.
    /// </remarks>
    public void TrimAfterPeak()
    {
        using (_lock.EnterGuard())
        {
            _registry.TrimAfterPeak();
            _lostSince.TrimAfterPeak();
            _lateCommits.TrimAfterPeak();
        }
    }

    /// <summary>
    /// Notes the day folders of the waiting files by their dates, of which nothing more is known: each may hold a file of any time of its
    /// date. A session start does this once it has listed them, and whatever writes a waiting file between two runs does it for the folders
    /// that are there then.
    /// </summary>
    public void SetWaitingDays(List<DateTime> days)
    {
        using (_lock.EnterGuard())
        {
            _waitingDays.Clear();

            foreach (var day in days)
                _waitingDays.Add(new JournalWaitingDay(day));

            _waitingDays.Sort(static (x, y) => x.Date.CompareTo(y.Date));
        }
    }

    /// <summary>
    /// Notes the day folders of the waiting files as a run found them, in order: those that hold, or may hold, a waiting file, each with what
    /// the run knows of the times in it.
    /// </summary>
    public void SetWaitingDays(List<JournalWaitingDay> days)
    {
        using (_lock.EnterGuard())
        {
            _waitingDays.Clear();
            _waitingDays.AddRange(days);
        }
    }

    /// <summary>
    /// Makes the changes in memory that belong to a run's carry being in place, in one hold of the journal lock: the lost transactions whose
    /// lost files the run wrote are forgotten and their files leave the set (see <see cref="ForgetLost"/>), the transactions that the run found
    /// unfinished and not in memory, and not staged, are entered as rollbacks with their files in the set, and what the new carry holds for the
    /// next run is noted.
    /// </summary>
    /// <param name="lost">The IDs of the transactions whose lost files are written, and of those that the run read as committed although the
    /// session holds them as lost.</param>
    /// <param name="madeLost">The IDs of the staged transactions that the run made lost itself, having found them in lines that no instance in
    /// memory wrote. The monotonic time of this call is taken as the time at which this session made each lost (see
    /// <see cref="TryGetLostTimestamp"/>), which is no earlier than the run decided it, so that a system clock that jumps forward cannot shorten
    /// the wait before its files are resolved: the instance that staged it may have a database commit in flight.</param>
    /// <param name="rollbacks">The IDs of the transactions that the run carried with a <c>U</c> line because they were unfinished, not staged
    /// and not in memory.</param>
    /// <param name="rollbackFiles">The files that the lines of those transactions list as added.</param>
    /// <param name="carryHoldsWork">Whether the new carry holds a line that a run can act on.</param>
    /// <param name="carryHoldsUnreleasedWork">Whether the new carry holds a released deletion that only a run with a cut-off acts on.</param>
    /// <returns>The number of lost transactions that were forgotten, and of rollbacks that were entered.</returns>
    /// <remarks>
    /// <para>
    /// It is called only once the carry is in place, so that memory never says more than the journal: a run that stops before that has changed
    /// nothing here, and the next run reads the same input and decides the same.</para>
    /// <para>
    /// <b>A rollback that is entered here acts by path later,</b> when the first step of the next run removes its groups
    /// (<see cref="FinishRollbacksAsync"/>), with the ownership checks of that step. The transaction was never staged by any line that this
    /// instance read, so no database references its files. Its lines can only be those of an instance that had lost the repository lock, none
    /// of which was confirmed.</para>
    /// </remarks>
    public (int Forgotten, int Entered) NoteCarryInPlace(
        ReadOnlySpan<JournalTransactionId> lost,
        ReadOnlySpan<JournalTransactionId> madeLost,
        ReadOnlySpan<JournalTransactionId> rollbacks,
        ReadOnlySpan<(JournalTransactionId Transaction, Guid File)> rollbackFiles,
        bool carryHoldsWork,
        bool carryHoldsUnreleasedWork)
    {
        if (_session is not { } session)
            return default;

        using var journal = session.EnterLock();

        // An operation of an ended session changes nothing in memory. The next session start reads the carry and decides.
        if (journal.IsEnded)
            return default;

        int forgotten = ForgetLostLocked(lost);
        int entered = 0;

        if (madeLost.Length > 0)
        {
            long now = _time.GetTimestamp();

            foreach (var id in madeLost)
                _lostSince.TryAdd(id, now);
        }

        foreach (var id in rollbacks)
        {
            if (_registry.Contains(id))
                continue;

            _registry.Add(new JournalTransaction(id, session, JournalTransactionState.RollingBack, _time.GetTimestamp()) { IsFromDisk = true, HasLines = true });
            entered++;
        }

        // A file that two lines list is in the set once: for the transaction that listed it first.
        foreach (var (id, fileGuid) in rollbackFiles)
        {
            if (_registry.TryGet(id, out var transaction) && transaction.State is JournalTransactionState.RollingBack)
                _registry.TryAddFile(transaction, fileGuid);
        }

        _carryHoldsWork = carryHoldsWork;
        _carryHoldsUnreleasedWork = carryHoldsUnreleasedWork;
        _hasClosedInput = false;
        _closedInputLength = 0;

        return (forgotten, entered);
    }

    /// <summary>
    /// Ends as lost every transaction that has been staged for longer than the longest database commit, counted by the monotonic clock from its
    /// staging or from the start of its last database commit attempt, which the first step of a run does.
    /// </summary>
    /// <returns>The number of transactions that were ended.</returns>
    /// <remarks>
    /// <para>
    /// A staged transaction that is never ended would never be resolved, because only lost transactions are. It is always made lost and never
    /// rolled back, also when every attempt is known not to have committed: with the stage form a retry that the library cannot see may be
    /// running, and with the delegate form an attempt may be in flight. Lost costs a wait and a question.</para>
    /// <para>
    /// For each transaction, the test that it is over age and the append of its <c>L</c> are one hold of the journal lock, as is the note of
    /// each attempt, so no attempt starts between them. The transaction is finished for its caller. If an attempt was still in flight and
    /// returns, it is written as a late commit.</para>
    /// <para>
    /// Nothing outside the journal makes a transaction lost by naming it: this, a rollback or a dispose of a staged transaction that may have
    /// committed, and a session start are the ways there are.</para>
    /// </remarks>
    public int EndOverAgeStaged()
    {
        if (_session is not { } session)
            return 0;

        List<JournalTransaction>? staged = null;

        using (var journal = session.EnterLock())
        {
            if (journal.IsEnded)
                return 0;

            foreach (var transaction in _registry.Transactions)
            {
                if (transaction.State is JournalTransactionState.Staged && IsOverAge(transaction))
                    (staged ??= []).Add(transaction);
            }
        }

        if (staged is null)
            return 0;

        int ended = 0;

        foreach (var transaction in staged)
        {
            using var journal = session.EnterLock();

            // An L that cannot be appended has ended the session, and the transaction with it: the next session start makes it lost.
            if (journal.IsEnded)
                break;

            // It has committed, been rolled back or begun another attempt since the first look.
            if (transaction.State is not JournalTransactionState.Staged || !IsOverAge(transaction))
                continue;

            StepHook?.Invoke(JournalStep.OverAgeTested, transaction.TransactionId);

            if (TryMakeLostLocked(session, transaction))
                ended++;
        }

        return ended;
    }

    /// <summary>
    /// Begins the rollback of every transaction that is not staged and has been idle for longer than the longest idle time, counted by the monotonic
    /// clock from the end of its last call, which the first step of a run does before it finishes the rollbacks that are unfinished (see
    /// <see cref="FinishRollbacksAsync"/>).
    /// </summary>
    /// <returns>The number of transactions that are being rolled back, or are rolled back already, by this.</returns>
    /// <remarks>
    /// <para>
    /// A transaction that its caller never ends would hold its files in the set, on disk and in the journal for as long as the instance goes on. It is
    /// rolled back as a rollback or a dispose of it would be, which is safe: it was never staged, so no database commit can have referenced its files.
    /// A staged one is not looked at here (see <see cref="EndOverAgeStaged"/>).</para>
    /// <para>
    /// For each transaction, the test that it is idle and the append of its <c>U</c> are one hold of the journal lock, as is the note that a call is
    /// under way (see <see cref="BeginCall"/>). So a call either came first, and the transaction is left, or finds the transaction finished. A
    /// transaction with a call under way is never idle.</para>
    /// <para>
    /// <b>Nothing is removed here.</b> A transaction that wrote no line has nothing to undo and is rolled back at once. Every other becomes an
    /// unfinished rollback that no thread is making, and the next part of the step removes its groups, with its ownership checks, or leaves the rest
    /// for the next run if it cannot.</para>
    /// </remarks>
    public int RollBackIdle()
    {
        if (_session is not { } session)
            return 0;

        List<JournalTransaction>? idle = null;

        using (var journal = session.EnterLock())
        {
            if (journal.IsEnded)
                return 0;

            foreach (var transaction in _registry.Transactions)
            {
                if (IsIdle(transaction))
                    (idle ??= []).Add(transaction);
            }
        }

        if (idle is null)
            return 0;

        int rolledBack = 0;

        foreach (var transaction in idle)
        {
            using var journal = session.EnterLock();

            // A U that cannot be appended has ended the session, and the transaction with it: the next session start rolls it back.
            if (journal.IsEnded)
                break;

            // A call has come, or has come and gone, since the first look.
            if (!IsIdle(transaction))
                continue;

            StepHook?.Invoke(JournalStep.IdleTested, transaction.TransactionId);

            if (TryRollBackIdleLocked(session, transaction))
                rolledBack++;
        }

        return rolledBack;
    }

    /// <summary>
    /// Finishes the rollbacks that are unfinished in memory, which the first step of a run does: those that it began itself because their transaction
    /// was idle (see <see cref="RollBackIdle"/>), and those whose groups are not all gone, because a group could not be removed, a file's lock was not
    /// had in time by a session start, or the rollback was cancelled. A rollback that another thread is making at this moment is left.
    /// </summary>
    /// <param name="cancellationToken">The run's token, which cancels the waits for the locks of files. What is left stays for the next run.
    /// </param>
    /// <returns>How many rollbacks were finished and how many are still unfinished, and whether the instance was the owner every time the step
    /// asked. If it was not, the session has ended, the step stopped there, and the run must not go on.</returns>
    /// <remarks>
    /// <para>
    /// <b>ACTS BY PATH: the groups of the files that are left in the set are removed.</b> The check that covers each removal is made here:
    /// ownership is confirmed, against the session's hold, before the first group, and again before each further group unless the last
    /// confirmation is less than <see cref="JournalEngineOptions.OwnershipRecheckInterval"/> old. A check that fails ends the session, as any
    /// failed check does, and nothing more is removed. Each of these rollbacks also had its own cover when it began: its transaction was never
    /// staged, which holds for every one that a run begins, or its <c>U</c> had its confirmed flush, or a session start read its <c>U</c> or
    /// decided it after the check that preceded its carry.</para>
    /// <para>
    /// A rollback whose groups are all gone gets its <c>E</c>, in the hold in which its files leave the set and the journal forgets it.</para>
    /// <para>
    /// It must not overlap a session start, which the repository sees to by making the steps of a run inside one entry of its owner.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A session start or another such step is under way.</exception>
    public async ValueTask<JournalRollbacksResult> FinishRollbacksAsync(CancellationToken cancellationToken = default)
    {
        EnterHousekeeping();

        try
        {
            if (_session is not { } session)
                return default;

            List<JournalTransaction>? unfinished = null;

            using (var journal = session.EnterLock())
            {
                if (journal.IsEnded)
                    return default;

                foreach (var transaction in _registry.Transactions)
                {
                    if (transaction is { State: JournalTransactionState.RollingBack, IsBusy: false })
                        (unfinished ??= []).Add(transaction);
                }
            }

            if (unfinished is null)
                return new JournalRollbacksResult(IsOwner: true, 0, 0);

            // Before the first group, whatever the age of an earlier confirmation.
            if (!ConfirmRunOwnership(session))
                return default;

            int finished = 0;
            int left = 0;

            foreach (var transaction in unfinished)
            {
                if (session.IsEnded || cancellationToken.IsCancellationRequested)
                {
                    left++;
                    continue;
                }

                using (_lock.EnterGuard())
                {
                    // Finished, or taken up by another thread, since the first look.
                    if (transaction is not { State: JournalTransactionState.RollingBack, IsBusy: false })
                        continue;

                    transaction.IsBusy = true;
                }

                var result = await RemoveGroupsAsync(transaction, session, checksOwnership: true, default, cancellationToken).ConfigureAwait(false);

                if (result.Outcome is JournalRollbackOutcome.RolledBack)
                    finished++;
                else
                    left++;
            }

            return new JournalRollbacksResult(!session.IsEnded, finished, left);
        }
        finally
        {
            ExitHousekeeping();
        }
    }

    /// <summary>
    /// Forgets lost transactions that the session still holds, and takes their files out of the set, which a run asks for once it has written
    /// the lost file of each and its carry is in place. From then on the lost file is the transaction.
    /// </summary>
    /// <param name="transactions">The IDs of the lost transactions whose lost files are written.</param>
    /// <returns>The number of transactions that were forgotten. One that is not in memory as lost is passed over: a late commit has taken it out
    /// already, or a session start has been through memory since.</returns>
    /// <remarks>
    /// Until this is called, the entry in the set stops a resolution from asking about a file that the lost transaction added, since the
    /// transaction has no lost file that could be waited for. The monotonic reading of when the transaction became lost is kept: the wait
    /// before its resolution is measured from it (see <see cref="TryGetLostTimestamp"/>).
    /// </remarks>
    public int ForgetLost(ReadOnlySpan<JournalTransactionId> transactions)
    {
        if (_session is not { } session)
            return 0;

        using var journal = session.EnterLock();

        // An operation of an ended session changes nothing in the set.
        return journal.IsEnded ? 0 : ForgetLostLocked(transactions);
    }

    private int ForgetLostLocked(ReadOnlySpan<JournalTransactionId> transactions)
    {
        int forgotten = 0;

        _lock.EnsureHeld();

        foreach (var id in transactions)
        {
            if (_registry.TryGet(id, out var transaction) && transaction.State is JournalTransactionState.Lost)
            {
                EndLocked(transaction, JournalTransactionState.Lost);
                forgotten++;
            }
        }

        return forgotten;
    }

    // The length of the lines that a segment holds, past its header.
    private static long GetLineLength(JournalSegment segment) => segment.Length - JournalSegment.Header.Length;

    private bool IsOverAge(JournalTransaction transaction) => _time.GetElapsedTime(transaction.AttemptTimestamp) > _options.LongestDatabaseCommit;

    private bool IsIdle(JournalTransaction transaction)
    {
        return transaction is { State: JournalTransactionState.Open, IsInCall: false } &&
            _time.GetElapsedTime(transaction.IdleSince) > _options.LongestTransactionIdle;
    }

    // Begins the rollback of a transaction that is idle, in the hold of the journal lock that the caller is in: the U line and the change in memory
    // are one hold. Not flushed, as for every rollback of a transaction that was never staged. Returns false if the line could not be appended, in
    // which case the session has ended in this hold and nothing has changed in memory.
    private bool TryRollBackIdleLocked(JournalSession session, JournalTransaction transaction)
    {
        _lock.EnsureHeld();

        if (transaction.HasLines)
        {
            Span<byte> line = stackalloc byte[JournalSegmentFormat.StateLineLength];
            JournalSegmentFormat.Write(line, JournalSegmentLine.RollingBack(transaction.TransactionId));

            if (!session.TryAppend(line, out _))
                return false;

            // Before the state, which is read outside the lock.
            transaction.IsRolledBackAsIdle = true;
            SetRollingBackLocked(transaction, isBusy: false);
        }
        else
        {
            // Nothing of it is in the journal, and it added nothing: there is nothing to undo and nothing to write.
            transaction.IsRolledBackAsIdle = true;
            EndLocked(transaction, JournalTransactionState.RolledBack);
        }

        return true;
    }

    // Confirms for the step of a run that is finishing rollbacks that the instance owns the repository, against the session's hold, and notes
    // when the check began. Never under the journal lock: a check that fails ends the session, which enters that lock.
    private bool ConfirmRunOwnership(JournalSession session)
    {
        _lock.EnsureNotHeld();
        long began = _time.GetTimestamp();

        if (!session.ConfirmOwnership())
            return false;

        _runOwnershipConfirmedAt = began;
        return true;
    }

    // Confirms ownership again if the last confirmation is as old as the recheck interval.
    private bool ConfirmRunOwnershipWhenDue(JournalSession session)
    {
        return _time.GetElapsedTime(_runOwnershipConfirmedAt) < _options.OwnershipRecheckInterval || ConfirmRunOwnership(session);
    }
}
