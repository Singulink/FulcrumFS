namespace FulcrumFS.Journal;

/// <content>
/// The changes that the later steps of a run make in the directory of the lost files, as operations of the journal (the plan's 5.4 and 16.2 item
/// 6): the move that ends a resolution together with the deletion of its lost file, after the test for a late commit; the deletion of a lost
/// file whose files have gone; the rename of a lost file dated ahead of the clock; and the rename of one that a run reported. Each is one hold
/// of the journal lock with what belongs to it in memory, so that the rules of the lock are written once: nothing is created or flushed in the
/// hold. The caller creates the day folder of a waiting file and flushes the file before the hold, and flushes the folder that the file was
/// moved into after it.
/// </content>
/// <remarks>
/// Each acts by path, and the ownership check that covers it is the caller's: the run's check before its step, or the one it makes before each
/// lost file in a long step. An operation of a session that has ended changes nothing.
/// </remarks>
internal sealed partial class JournalEngine
{
    /// <summary>
    /// Gets the longest time from the last moment the library let a database commit start until the outcome of that commit is final (see
    /// <see cref="JournalEngineOptions.LongestDatabaseCommit"/>). A lost transaction is not put to the database before it has been lost for that long.
    /// </summary>
    public TimeSpan LongestDatabaseCommit => _options.LongestDatabaseCommit;

    /// <summary>
    /// Ends a resolution, in one hold of the journal lock: checks that no late commit is noted for the transaction, moves the waiting file that holds
    /// the answers into place with a move that does not overwrite, and deletes the lost file (the plan's 5.6, step 4 of a resolution).
    /// </summary>
    /// <param name="lostFile">The lost file that was resolved.</param>
    /// <param name="answers">The temporary file that holds the lines of the answers, flushed, or <see langword="null"/> if the resolution has no line
    /// to write, as when every answer was Keep and no backup policy is attached: the lost file is then simply deleted, after the same test.</param>
    /// <param name="waitingFile">The name of the waiting file, <c>{time}.{tx}.del</c> with the time of the resolution. Its day folder exists: the
    /// caller has created it outside the hold. Not used without answers.</param>
    /// <param name="forgetLostTimestamp">Whether the monotonic reading of when this session made the transaction lost is forgotten with the lost
    /// file: the caller says so when no other lost file of the transaction is left.</param>
    /// <returns>What the end came to. Nothing has changed unless it is <see cref="JournalLostFileChange.Made"/>.</returns>
    /// <remarks>
    /// <para>
    /// <b>The test and the move are one hold,</b> as a late commit's line and its note are one hold (see <see cref="IsLateCommitNoted"/>), so a commit
    /// that lands while the resolver is asked is never followed by the answers: the commit stands, and the caller deletes its temporary file.</para>
    /// <para>
    /// <b>With the move, the day folder of the waiting file is noted</b> among those that hold a waiting file, with the time of this one as the
    /// earliest that is known of it unless nothing is known of the folder already, so that the run which resolved finds the file when it decides
    /// whether it cuts.</para>
    /// <para>
    /// A crash between the move and the deletion makes the next run resolve the same lost file again and write the same lines again, which is
    /// harmless: the first line of a file is carried out, and the second finds no group.</para>
    /// </remarks>
    /// <exception cref="IOException">The move failed in a way that none of its statuses stands for. Nothing has changed in memory.</exception>
    public JournalResolutionEnd EndResolution(
        JournalLostFileName lostFile, IAbsoluteFilePath? answers, JournalWaitingFileName waitingFile, bool forgetLostTimestamp)
    {
        if (_session is not { } session)
            return new(JournalLostFileChange.SessionEnded);

        var id = lostFile.Transaction;
        var lostPath = lostFile.GetFile(_directory.LostDirectory);
        var destination = answers is null ? null : waitingFile.GetFile(_directory.GetWaitingDayFolder(waitingFile.Time));

        using var journal = session.EnterLock();

        if (journal.IsEnded)
            return new(JournalLostFileChange.SessionEnded);

        if (_lateCommits.Contains(id))
            return new(JournalLostFileChange.LateCommitNoted);

        if (answers is not null)
        {
            var move = answers.TryMoveToExclusive(destination!);

            if (move.Status is FileMoveStatus.DestinationExists)
                return new(JournalLostFileChange.NameTaken);

            if (move.Status is not FileMoveStatus.Moved)
                return new(JournalLostFileChange.Failed, Move: move);

            NoteWaitingDayLocked(waitingFile.Time);
            StepHook?.Invoke(JournalStep.ResolutionMoved, id);
        }

        bool isDeleted = TryDeleteLocked(lostPath);

        if (forgetLostTimestamp)
            _lostSince.Remove(id);

        return new(JournalLostFileChange.Made, isDeleted);
    }

    /// <summary>
    /// Deletes a lost file whose files have all gone, in one hold of the journal lock (the plan's 5.6, the map of unresolved files).
    /// </summary>
    /// <param name="lostFile">The lost file.</param>
    /// <param name="forgetLostTimestamp">Whether the monotonic reading of when this session made the transaction lost is forgotten with it: the
    /// caller says so when no other lost file of the transaction is left.</param>
    /// <returns><see cref="JournalLostFileChange.Made"/> if the file is gone, which includes a file that had gone and one whose deletion only waits
    /// for something else to close its handle; <see cref="JournalLostFileChange.Failed"/> if it is still there, for the next run.</returns>
    /// <remarks>
    /// No test for a late commit is made: the deletion cannot cross one, since a late commit appends to the journal and does not touch the lost
    /// file, and the files that the lost file lists have gone in any case. A lost file is never rewritten to drop single lines.
    /// </remarks>
    public JournalLostFileChange DeleteLostFile(JournalLostFileName lostFile, bool forgetLostTimestamp)
    {
        if (_session is not { } session)
            return JournalLostFileChange.SessionEnded;

        var path = lostFile.GetFile(_directory.LostDirectory);
        using var journal = session.EnterLock();

        if (journal.IsEnded)
            return JournalLostFileChange.SessionEnded;

        if (!TryDeleteLocked(path))
            return JournalLostFileChange.Failed;

        if (forgetLostTimestamp)
            _lostSince.Remove(lostFile.Transaction);

        return JournalLostFileChange.Made;
    }

    /// <summary>
    /// Renames a lost file, in one hold of the journal lock, with a move that does not overwrite. A run gives a lost file that is dated ahead of the
    /// clock the current time, so that a clock that was once wrong cannot hold it for ever (the plan's 5.6).
    /// </summary>
    /// <param name="lostFile">The lost file as it is named now.</param>
    /// <param name="newName">The name it gets: of the same transaction, under either extension.</param>
    /// <returns><see cref="JournalLostFileChange.Made"/> if it has the new name; <see cref="JournalLostFileChange.NameTaken"/> if that name is
    /// taken, for the caller to try the next second; <see cref="JournalLostFileChange.Failed"/> if it could not be renamed, and is left as it is.
    /// </returns>
    /// <remarks>
    /// Nothing in memory belongs to it: what memory holds of a lost transaction is held by its ID, and the wait of a transaction that this session made
    /// lost goes by the monotonic clock, not by the name.
    /// </remarks>
    /// <exception cref="IOException">The move failed in a way that none of its statuses stands for.</exception>
    public JournalLostFileChange RenameLostFile(JournalLostFileName lostFile, JournalLostFileName newName)
    {
        if (_session is not { } session)
            return JournalLostFileChange.SessionEnded;

        var source = lostFile.GetFile(_directory.LostDirectory);
        var destination = newName.GetFile(_directory.LostDirectory);

        using var journal = session.EnterLock();

        if (journal.IsEnded)
            return JournalLostFileChange.SessionEnded;

        return source.TryMoveToExclusive(destination).Status switch
        {
            FileMoveStatus.Moved => JournalLostFileChange.Made,
            FileMoveStatus.DestinationExists => JournalLostFileChange.NameTaken,
            _ => JournalLostFileChange.Failed,
        };
    }

    /// <summary>
    /// Renames a lost file from <c>.lost</c> to <c>.reported</c>, in one hold of the journal lock, with a move that does not overwrite: a run under a
    /// backup policy does so for each lost file that its change set reported, so that no later run reports it again (the plan's 5.6 and 7.1).
    /// </summary>
    /// <param name="lostFile">The lost file as it is named now, under the extension <c>.lost</c>.</param>
    /// <returns><see cref="JournalLostFileChange.Made"/> if it has the new name; <see cref="JournalLostFileChange.NameTaken"/> or
    /// <see cref="JournalLostFileChange.Failed"/> if it does not, in which case it is left as it is and the next run reports it again.</returns>
    /// <remarks>
    /// <para>
    /// <b>Only after the change set has been committed.</b> A lost file under the new name counts as reported, so one that was renamed and not reported
    /// would never reach the backup.</para>
    /// <para>
    /// <b>The rename is not flushed.</b> One that does not survive, or that an interrupted run did not get to, only makes a later run report the file
    /// again, which is harmless (the plan's 7.2). Either name is the same lost file to everything that lists or reads them.</para>
    /// <para>
    /// Nothing in memory changes with it, as for <see cref="RenameLostFile"/>: the time at which this session made the transaction lost and the note of a
    /// late commit are held by the ID, and the time in the name stays. What a run remembers by the whole name is the run's to change.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">The lost file has the extension <c>.reported</c> already.</exception>
    /// <exception cref="IOException">The move failed in a way that none of its statuses stands for.</exception>
    public JournalLostFileChange RenameLostFileToReported(JournalLostFileName lostFile)
    {
        if (lostFile.IsReported)
            throw new ArgumentException("The lost file has been reported already.", nameof(lostFile));

        return RenameLostFile(lostFile, lostFile.AsReported());
    }

    // A file that is gone already, or whose deletion only waits for something else to close its handle, needs nothing more. A deletion creates and
    // flushes nothing, so it is made in the hold.
    private static bool TryDeleteLocked(IAbsoluteFilePath file)
    {
        try
        {
            return file.TryDelete().Status is FileDeleteStatus.Deleted or FileDeleteStatus.NotFound or FileDeleteStatus.DeletePending;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Notes that the day folder of a time holds a waiting file of that time. A folder that the journal holds with nothing known of its times stays
    // so; one that it holds with the earliest time known gets this one if it is earlier; and one that it does not hold, which held nothing that
    // could be due when it was last looked at, is entered in order with this time.
    private void NoteWaitingDayLocked(DateTime time)
    {
        _lock.EnsureHeld();

        var date = time.Date;
        int index = 0;

        for (; index < _waitingDays.Count; index++)
        {
            var day = _waitingDays[index];

            if (day.Date == date)
            {
                if (day.NotDueBefore != default && time < day.NotDueBefore)
                    _waitingDays[index] = day with { NotDueBefore = time };

                return;
            }

            if (day.Date > date)
                break;
        }

        _waitingDays.Insert(index, new JournalWaitingDay(date, time));
    }
}
