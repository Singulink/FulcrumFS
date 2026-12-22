using System.IO.Enumeration;

namespace FulcrumFS.Journal;

/// <content>
/// The journal's part of a session start.
/// </content>
internal sealed partial class JournalEngine
{
    private static readonly EnumerationOptions _listOptions = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    // Set while a session start or a step of a run that must not overlap one is under way.
    private InterlockedFlag _housekeeping;

    // What a session start enters in memory for a transaction of its input.
    private enum SessionEntry : byte
    {
        // Nothing: the transaction is finished.
        None,

        // A rollback to finish: the transaction has a readable U, or was not staged and gets one.
        Rollback,

        // A lost transaction that has no lost file yet: it has an L, or was staged and gets one.
        Lost,
    }

    /// <summary>
    /// Does the journal's part of starting a new session, which an instance does every time it takes the repository lock: steps 3 to 6 of the
    /// procedure. Everything pending in the journal is treated as abandoned, whoever left it, the instance's own earlier transactions included,
    /// which is why they are ended in memory first.
    /// </summary>
    /// <param name="hold">The hold of the repository lock that the take got, which the session is started under. Its session ID has been written
    /// and flushed: from that write on, every other instance's ownership check fails.</param>
    /// <param name="lockWaitBudget">The longest time the whole start goes on waiting for the locks of the files whose groups it removes, as a
    /// total and not for each file. Zero takes a file's lock only if it is free.</param>
    /// <param name="cancellationToken">A token that only a dispose of the instance cancels. A token that is cancelled already stops the start
    /// before it changes anything, in memory or on disk. Once the start has made its first change, only its waits for the locks of files observe
    /// the token.</param>
    /// <returns>The session, which the caller keeps with the hold, and what the start found, which the caller hands on.</returns>
    /// <remarks>
    /// <para>
    /// The caller has stopped any run, and has written and flushed a new session ID, before it calls this; it loads the policy and clears the
    /// working directory itself. Every step can be repeated: a start that fails or is interrupted leaves the instance without a session, and the
    /// next take runs it again from the beginning. In order, this:</para>
    /// <list type="number">
    /// <item><b>Ends every transaction in memory</b> (step 3), in one hold of the journal lock. They ended with the session before; this makes
    /// sure of it in memory. One that was not staged is abandoned. A staged one is lost, with one right left: a database commit that is in flight
    /// and returns is written as a late commit. A rollback that a thread is making at this moment keeps its files in the set until the carry's
    /// entries take their place. The set is emptied of everything else, and the marks and the readings of the lost transactions go with it.
    /// The notes of late commits are taken again from what the start reads, below. Ending a transaction is a flag under the journal lock and
    /// never waits for the transaction's own lock.</item>
    /// <item><b>Lists and reads</b> (step 4): the carry that counts and every segment above it, in two passes, each file to the length it has
    /// when it is first read. <b>A reading that did not finish decides nothing:</b> if a file of the input is gone, cannot be opened or cannot be
    /// read to its end, the start fails with the failure, and with it the take.</item>
    /// <item><b>Writes the session's carry</b> (step 5) to a temporary file, and flushes it. It holds everything in the input that is not
    /// finished, with the start's decisions as state lines after the lines it copied: <c>U</c> for a transaction that was not staged, and
    /// <c>L</c> with the current time for a staged one. If the input holds damage, every transaction that the readable lines leave unfinished
    /// gets an <c>L</c>, never a <c>U</c>: the damage can hide a state line of any of them. Only a transaction with a readable <c>U</c> is
    /// finished as the rollback it is. A transaction that is finished gets no line, whatever the input holds: one that is committed, rolled back
    /// after a report, lost already, or a lone late commit is copied as it is, and one that has ended is dropped.</item>
    /// <item><b>Confirms ownership, with a check that begins after the input was read.</b> If it fails, the start fails, having moved, deleted
    /// and removed nothing.</item>
    /// <item><b>Moves the carry into place,</b> under the highest number of the listing; <b>deletes the input</b> and what the listing found left
    /// over; and <b>creates the next segment,</b> which becomes the active one of the new session.</item>
    /// <item><b>Acts</b> (step 6). In one hold of the journal lock it enters the rollbacks and the lost transactions of the carry in memory, with
    /// their files in the set, keeps a monotonic reading for each transaction it made lost, notes every late commit that its input holds,
    /// and makes the session the journal's. A late commit is noted until a run has acted on it, and a run acts on it only by reading its
    /// <c>C</c>: so the note is what the journal says, whichever session appended the line. The start removes the
    /// groups of the rollbacks under the files' locks, within the wait budget, and appends <c>E</c> for each that is finished. It lists the
    /// directory of the lost files, for the warning that the caller raises, and the day folders of the waiting files, for the schedule. It
    /// removes the temporary files that the listing found.</item>
    /// </list>
    /// <para>
    /// <b>ACTS BY PATH, and one check covers all of it: the ownership check that begins after the input was read</b> and precedes the move of the
    /// carry, the deletion of the input, of what was left over and of the temporary files, the creation of the segment, and the removal of
    /// every group. It is made against the hold that the session is started under. Had it found another instance's session ID, this start would have changed nothing. Since it found this
    /// instance's own, no other instance had written an ID, so none had listed or appended while this one read: what this start read is what was
    /// there. The session acts on nothing before its carry is in place, which fixes what it read: an instance that takes the lock afterwards
    /// reads this carry, and finds in it the same rollbacks, which it finishes itself. If its reading meets files of the input that this start is
    /// deleting, it fails and is made again. Without the check, an instance that lost the lock after it wrote its ID and before it listed would
    /// write a carry numbered at the new owner's active segment, delete that segment, and remove the group of a file that the new owner then
    /// commits. The create of the segment arbitrates by itself as well: it fails if the name exists. One thing is created before the check: the
    /// temporary file of the carry, under a name that is never used twice, which changes nothing that anything reads and which the next session
    /// start or run removes if it is left.</para>
    /// <para>
    /// <b>One carry with nothing above it</b> was written by an earlier start that stopped before it created its segment. It holds that start's
    /// decisions already and is used as it is: no carry is written from it. Should it hold a transaction with no decision, which only damage
    /// can bring about, that transaction is decided as in any other input, and its line is appended to the new segment, in the hold in which
    /// the transaction enters memory. It is not flushed, as no such line is: a start that reads the carry again decides the same. <b>A journal
    /// directory with no segment and no carry,</b> as in a repository that was just created, has nothing
    /// to read: no carry is written, and the first segment takes the number 1. The ownership check is made in both cases, since a segment is
    /// created and groups can be removed.</para>
    /// <para>
    /// <b>What the start does not fail for:</b> a file's lock that is not had within the budget, and a group that cannot be removed. Such a
    /// rollback stays in memory with the files that are left in the set, a run tries again, and the result counts it. The start does fail,
    /// and with it the take, for a file of its input that cannot be read, for a carry that it cannot write or move into place, for a segment
    /// that it cannot create, and for a directory of lost files or of waiting files that it cannot list.</para>
    /// <para>
    /// The start raises nothing and calls no application code. The files of its input that hold damage are told to the host, which only
    /// queues them.</para>
    /// </remarks>
    /// <exception cref="IOException">The start failed (see the remarks). The session that it had created, if it had, has ended, and its hold is
    /// the caller's to give up. Nothing in memory is lost by running the start again.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="InvalidOperationException">A session start or a step of a run that must not overlap one is under way.</exception>
    public async ValueTask<JournalSessionStarted> StartSessionAsync(
        IJournalLockHold hold, TimeSpan lockWaitBudget, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lockWaitBudget, TimeSpan.Zero);

        // Before the first change, which ends the transactions in memory whatever the token says: a start that its caller has given up, as an
        // instance that was disposed has, must change nothing.
        cancellationToken.ThrowIfCancellationRequested();

        EnterHousekeeping();

        JournalSession? session = null;
        bool isStarted = false;

        try
        {
            var result = default(JournalSessionStartResult);
            EndTransactionsInMemory(ref result);

            StepHook?.Invoke(JournalStep.SessionTransactionsEnded, default);

            var listing = JournalListing.Read(_directory.Directory);
            StepHook?.Invoke(JournalStep.SessionInputListed, default);

            var entries = new Dictionary<JournalTransactionId, SessionEntry>();
            var madeLost = new HashSet<JournalTransactionId>();
            var adds = new List<(JournalTransactionId Transaction, Guid File)>();
            var lateCommits = new List<JournalTransactionId>();
            List<JournalFileName>? damaged = null;
            List<JournalSegmentLine>? decisions = null;

            if (listing.IsEmpty)
            {
                StepHook?.Invoke(JournalStep.SessionInputRead, default);
                EnsureOwner(hold);
            }
            else
            {
                using var reader = new JournalReader(listing);
                reader.ReadStates();

                bool isDamaged = reader.IsDamaged;
                var carry = listing.IsCarryOnly ? null : JournalCarryWriter.Create(reader);

                try
                {
                    // The decisions that have no carry to go into go into the new segment.
                    if (carry is null)
                        decisions = [];

                    ReadInput(reader, carry, decisions, isDamaged, entries, madeLost, adds, lateCommits, ref result);

                    if (isDamaged)
                        damaged = reader.GetDamagedFiles();

                    result = result with { IsDamaged = isDamaged, InputLength = reader.Length };

                    carry?.Complete();
                    StepHook?.Invoke(JournalStep.SessionInputRead, default);

                    // The one check that covers everything below: it begins here, after the input was read to its end in both passes.
                    EnsureOwner(hold);

                    if (carry is not null)
                    {
                        carry.TryMoveIntoPlace().ThrowIfFailed();
                        StepHook?.Invoke(JournalStep.SessionCarryMoved, default);

                        // The input is left over by its number from here on. A file that cannot be deleted stays so, and is deleted by whoever
                        // lists the directory next.
                        listing.DeleteInput(carry);
                    }
                }
                finally
                {
                    carry?.Dispose();
                }
            }

            // After the check as well: what is numbered at or below the carry that counts is read by nobody, whoever owns the repository.
            listing.DeleteLeftovers();
            StepHook?.Invoke(JournalStep.SessionInputDeleted, default);

            // Created and flushed outside the journal lock, before the hold that makes it the active one. A name that is taken fails the start.
            session = new JournalSession(_lock, hold, JournalSegment.Create(_directory.Directory, listing.NextSegmentNumber));
            StepHook?.Invoke(JournalStep.SessionSegmentCreated, default);

            var rollbacks = EnterCarry(session, entries, madeLost, adds, lateCommits, decisions, result.CarryHoldsWork);
            StepHook?.Invoke(JournalStep.SessionEntered, default);

            // Told once the carry is in place, when what the start read is what counts. The host only queues it.
            if (damaged is not null)
            {
                foreach (var name in damaged)
                    _host.ReportDamagedJournalFile(name);
            }

            int finished = 0;
            int unfinished = 0;
            var lockBudget = new WaitBudget(_time, lockWaitBudget);

            foreach (var rollback in rollbacks)
            {
                var outcome = await RemoveGroupsAsync(rollback, session, checksOwnership: false, lockBudget, cancellationToken).ConfigureAwait(false);

                // A dispose of the instance: the rollbacks that are left stay in the carry, for the next session.
                if (outcome.IsCancelled)
                    cancellationToken.ThrowIfCancellationRequested();

                if (outcome.Outcome is JournalRollbackOutcome.RolledBack)
                    finished++;
                else
                    unfinished++;
            }

            ListLostFiles(out int lostFiles, out var oldestLostAge);
            var waitingDays = ListWaitingDays();

            // What a run goes by when it decides whether a waiting file is due, without a look at the disk.
            SetWaitingDays(waitingDays);

            // The temporary files that were there when the start listed: what an interrupted write of a carry, a lost file or a waiting file
            // left. After the check, like every other deletion here: before it, one of them could be the carry that the new owner is writing.
            int temporaryFiles = listing.TemporaryFiles.Count;
            int temporaryFilesLeft = listing.DeleteTemporaryFiles();

            // A session that ended while it was being started, by a fault of one of its own appends or by its lock being given up, is no
            // session to hand out.
            if (session.IsEnded)
                throw new IOException("The session of the journal ended while it was being started.", session.EndError);

            result = result with
            {
                RollbacksFinished = finished,
                RollbacksUnfinished = unfinished,
                TemporaryFilesRemoved = temporaryFiles - temporaryFilesLeft,
                LostFiles = lostFiles,
                OldestLostFileAge = oldestLostAge,
                WaitingDays = waitingDays,
            };

            isStarted = true;
            return new(session, result);
        }
        finally
        {
            // The session of a start that did not finish has ended: its handle is closed, and every append is refused. Giving the hold up is
            // the caller's, whose take has failed.
            if (!isStarted)
                session?.NoteLockGivenUp();

            ExitHousekeeping();
        }
    }

    private static void EnsureOwner(IJournalLockHold hold)
    {
        if (!hold.ConfirmOwnership())
            throw new IOException("The repository lock was lost while the session was being started. Nothing was moved, deleted or removed.");
    }

    // What a session start does with a transaction of its input, by the state that its state lines give it.
    //
    // A late commit and a committed transaction are finished, also when the input holds damage: an L after the C of either would read as lost,
    // and would lose a commit that was reported as done.
    private static SessionEntry GetEntry(JournalReadState state, bool isDamaged, out bool isDecided)
    {
        // The two states that the readable lines leave unfinished, and that the start therefore decides.
        isDecided = state is JournalReadState.NotStaged or JournalReadState.Staged;

        return state switch
        {
            JournalReadState.RollingBack => SessionEntry.Rollback,
            JournalReadState.Lost or JournalReadState.Staged => SessionEntry.Lost,

            // Never staged: rolled back, unless damage may hide the line that staged it or committed it.
            JournalReadState.NotStaged => isDamaged ? SessionEntry.Lost : SessionEntry.Rollback,
            _ => SessionEntry.None,
        };
    }

    // Step 3: ends every transaction in memory, in one hold of the journal lock.
    private void EndTransactionsInMemory(ref JournalSessionStartResult result)
    {
        var previous = _session;

        // The session before has ended already: the lock is given up only once it has. This makes sure of it, so that nothing is appended after
        // what this start reads.
        previous?.NoteLockGivenUp();

        int abandoned = 0;
        int lost = 0;
        List<JournalTransaction>? ended = null;

        using (_lock.EnterGuard())
        {
            foreach (var transaction in _registry.Transactions)
            {
                // A rollback that a thread is making at this moment keeps its files in the set until the entries of the carry take their place.
                if (transaction is { State: JournalTransactionState.RollingBack, IsBusy: true })
                    continue;

                (ended ??= []).Add(transaction);
            }

            if (ended is not null)
            {
                foreach (var transaction in ended)
                {
                    switch (transaction.State)
                    {
                        case JournalTransactionState.Open:
                            EndLocked(transaction, JournalTransactionState.Abandoned);
                            abandoned++;
                            break;

                        case JournalTransactionState.Staged:
                            EndLocked(transaction, JournalTransactionState.Lost);
                            lost++;
                            break;

                        case JournalTransactionState.RollingBack:
                            // An unfinished rollback that waited for a run. The carry brings it back.
                            EndLocked(transaction, JournalTransactionState.RolledBack);
                            break;

                        default:
                            // Lost, with no lost file yet. The carry brings it back.
                            EndLocked(transaction, transaction.State);
                            break;
                    }
                }
            }

            // Everything else in memory belonged to the session before. A transaction that is still lost is measured from the time of its line
            // from here on. The line of a late commit that no run has acted on is in the input, and is noted again from the reading.
            _lostSince.ClearAndTrim();
            _lateCommits.ClearAndTrim();
        }

        result = result with { Abandoned = abandoned, Lost = lost };
    }

    // Steps 4 and 5.1: the second pass over the input. Every line of a transaction that is not finished is copied into the carry, and the
    // decisions of the start follow as state lines. The files that the transactions which enter memory added are noted for the set.
    private void ReadInput(
        JournalReader reader,
        JournalCarryWriter? carry,
        List<JournalSegmentLine>? decisions,
        bool isDamaged,
        Dictionary<JournalTransactionId, SessionEntry> entries,
        HashSet<JournalTransactionId> madeLost,
        List<(JournalTransactionId Transaction, Guid File)> adds,
        List<JournalTransactionId> lateCommits,
        ref JournalSessionStartResult result)
    {
        bool holdsWork = false;

        while (reader.TryReadLine(out var line, out var status))
        {
            if (line.Transaction.IsDefault)
            {
                // A deletion that a run released or reported, which belongs to no transaction and is a run's to finish.
                carry?.Write(line);
                holdsWork = true;
                continue;
            }

            // Ended: nothing of it is left, and nothing of it is carried.
            if (status.State is JournalReadState.Ended)
                continue;

            carry?.Write(line);

            if (line.Kind is JournalSegmentLineKind.Add && GetEntry(status.State, isDamaged, out _) is not SessionEntry.None)
                adds.Add((line.Transaction, line.FileGuid));
        }

        var utcNow = _time.GetUtcNow().UtcDateTime;
        int rolledBack = 0;

        foreach (var (id, status) in reader.Transactions)
        {
            var entry = GetEntry(status.State, isDamaged, out bool isDecided);

            // A late commit that no run has acted on: a C and no other line, whose transaction is in a lost file, or a C after an L, for
            // which an interrupted run may have written one. The run that reads the line reads those lost files as committed. Until then a
            // resolution must not put the transaction to the database.
            if (status.State is JournalReadState.LateCommit || status is { State: JournalReadState.Committed, WasLost: true })
                lateCommits.Add(id);

            // Whatever is carried and is not a rollback is a run's to act on: a finished transaction that no run has acted on, a lost one
            // that has no lost file yet, and a late commit. A rollback is this start's to finish, or stays in memory for the first step of a
            // run, and says so by the E that it appends.
            if (status.State is not JournalReadState.Ended && entry is not SessionEntry.Rollback)
                holdsWork = true;

            if (entry is SessionEntry.None)
                continue;

            entries.Add(id, entry);

            if (!isDecided)
                continue;

            JournalSegmentLine decision;

            if (entry is SessionEntry.Rollback)
            {
                decision = JournalSegmentLine.RollingBack(id);
                rolledBack++;
            }
            else
            {
                decision = JournalSegmentLine.Lost(id, utcNow);
                madeLost.Add(id);
            }

            // After the lines that were copied, so that each decision follows the lines of its transaction.
            carry?.Write(decision);
            decisions?.Add(decision);
        }

        result = result with { TransactionsRolledBack = rolledBack, TransactionsMadeLost = madeLost.Count, CarryHoldsWork = holdsWork };
    }

    // Step 6, its hold: enters the rollbacks and the lost transactions of the carry in memory with their files in the set, and makes the session
    // the journal's. Returns the rollbacks, each made busy for the start, which removes their groups next.
    private List<JournalTransaction> EnterCarry(
        JournalSession session,
        Dictionary<JournalTransactionId, SessionEntry> entries,
        HashSet<JournalTransactionId> madeLost,
        List<(JournalTransactionId Transaction, Guid File)> adds,
        List<JournalTransactionId> lateCommits,
        List<JournalSegmentLine>? decisions,
        bool carryHoldsWork)
    {
        var rollbacks = new List<JournalTransaction>();
        var entering = new Dictionary<JournalTransactionId, JournalTransaction>(entries.Count);
        byte[]? decisionLines = null;

        long enteredAt = _time.GetTimestamp();

        foreach (var (id, entry) in entries)
        {
            var state = entry is SessionEntry.Rollback ? JournalTransactionState.RollingBack : JournalTransactionState.Lost;
            var transaction = new JournalTransaction(id, session, state, enteredAt) { IsFromDisk = true, HasLines = true, IsBusy = entry is SessionEntry.Rollback };

            entering.Add(id, transaction);

            if (entry is SessionEntry.Rollback)
                rollbacks.Add(transaction);
        }

        // The decisions for the transactions that a carry with nothing above it left with none, made outside the lock for one append.
        if (decisions is { Count: > 0 })
        {
            var lines = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(decisions);

            decisionLines = new byte[JournalSegmentFormat.GetLength(lines)];
            JournalSegmentFormat.Write(decisionLines, lines);
        }

        using (var journal = session.EnterLock())
        {
            // A session that has ended already, as when its hold was given up meanwhile, enters nothing: the start fails.
            if (journal.IsEnded)
                return [];

            // What is still in memory is a rollback of an earlier session that a thread was making when this start began. The carry holds that
            // rollback, by its U, and its entry takes the place of the old one here; the thread finds its session ended and changes nothing.
            _registry.Clear();

            long timestamp = _time.GetTimestamp();

            foreach (var transaction in entering.Values)
            {
                _registry.Add(transaction);

                if (madeLost.Contains(transaction.TransactionId))
                    _lostSince[transaction.TransactionId] = timestamp;
            }

            // The late commits that the input holds, noted until a run has acted on each: the note says what the journal says.
            foreach (var id in lateCommits)
                _lateCommits.Add(id);

            // A file that two lines list is in the set once: for the transaction that listed it first.
            foreach (var (id, fileGuid) in adds)
                _registry.TryAddFile(entering[id], fileGuid);

            // A state line is appended in the hold in which its transaction gets that state in memory. An append that fails ends the session,
            // and the start with it.
            if (decisionLines is not null)
                journal.TryAppend(decisionLines, out _);

            // What the journal holds for a run to consume is what this start read and carried, and nothing that a run of the session before
            // had noted. A start does not tell the lines of its carry that only a run with a cut-off acts on from the others: the committed
            // transactions that no run has read are among them, whose deletions are met for the first time. So a carry that holds work is taken
            // to hold such lines, until a run has been through it.
            _carryHoldsWork = carryHoldsWork;
            _carryHoldsUnreleasedWork = carryHoldsWork;
            _hasClosedInput = false;
            _closedInputLength = 0;
            _waitingDays.Clear();

            _session = session;
        }

        return rollbacks;
    }

    // The names in the directory of the lost files, under either extension, and the age of the oldest by the system clock and the time in its
    // name. A count of names, as a run's is: a transaction that this start made lost has no lost file until a run writes one, and is not in it.
    private void ListLostFiles(out int count, out TimeSpan oldestAge)
    {
        var names = new FileSystemEnumerable<JournalLostFileName>(
            _directory.LostDirectory.PathExport, static (ref entry) => ParseLostFile(ref entry), _listOptions)
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory && JournalLostFileName.TryParse(entry.FileName, out _),
        };

        var oldest = DateTime.MaxValue;
        count = 0;

        foreach (var name in names)
        {
            count++;

            if (name.Time < oldest)
                oldest = name.Time;
        }

        oldestAge = TimeSpan.Zero;

        if (count > 0)
        {
            oldestAge = _time.GetUtcNow().UtcDateTime - oldest;

            // A name dated ahead of the clock says nothing about an age.
            if (oldestAge < TimeSpan.Zero)
                oldestAge = TimeSpan.Zero;
        }
    }

    // The dates of the day folders of the waiting files. A name that is not exactly a date as the repository writes it is left out, as is every
    // file. No folder is opened.
    private List<DateTime> ListWaitingDays()
    {
        var folders = new FileSystemEnumerable<DateTime>(
            _directory.WaitingDirectory.PathExport, static (ref entry) => ParseWaitingDay(ref entry), _listOptions)
        {
            ShouldIncludePredicate = static (ref entry) => entry.IsDirectory && IsWaitingDay(entry.FileName),
        };

        var days = new List<DateTime>();

        foreach (var day in folders)
            days.Add(day);

        days.Sort();
        return days;
    }

    private static JournalLostFileName ParseLostFile(ref FileSystemEntry entry)
    {
        JournalLostFileName.TryParse(entry.FileName, out var name);
        return name;
    }

    private static bool IsWaitingDay(ReadOnlySpan<char> name) => name.Length is JournalTime.DateLength && JournalTime.TryParse(name, out _);

    private static DateTime ParseWaitingDay(ref FileSystemEntry entry)
    {
        JournalTime.TryParse(entry.FileName, out var day);
        return day;
    }

    private void EnterHousekeeping()
    {
        if (!_housekeeping.TrySet())
            throw new InvalidOperationException("A session start and the steps of a run must not overlap each other or themselves.");
    }

    private void ExitHousekeeping() => _housekeeping.TryClear();
}
