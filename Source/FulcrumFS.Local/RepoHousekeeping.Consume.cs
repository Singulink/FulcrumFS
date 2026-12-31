using System.Runtime.InteropServices;

namespace FulcrumFS;

/// <content>
/// The fourth and the sixth step of a run: the deletions, and the consume step with its two ownership checks.
/// </content>
internal sealed partial class RepoHousekeeping
{
    private readonly List<OpenedDay> _openedDays = [];
    private readonly HashSet<Guid> _carriedFiles = [];
    private JournalRecordLineReader? _recordReader;

    // What the consume step deletes once the carry is in place and ownership was confirmed after that: the waiting files that were carried
    // out, and the lost files that were read as those of committed transactions.
    private readonly List<JournalWaitingFileName> _waitingToDelete = [];
    private readonly List<JournalLostFileName> _lostToDelete = [];

    // The late commits whose line is not carried, because no lost file of the transaction is left, and those of which a lost file could not
    // be deleted this time.
    private readonly List<JournalTransactionId> _lateCommitsSettled = [];
    private readonly HashSet<JournalTransactionId> _lateCommitsWithFilesLeft = [];

    // What the new carry holds for the next run, which the journal is told once the carry is in place.
    private long _carriedDeletions;
    private bool _carryHoldsWork;
    private bool _carryHoldsUnreleasedWork;

    // 4. Carries out the deletions that the reading released and the lines of the waiting files that are due. Returns false if a check of
    //    ownership failed.
    //
    // The reading has finished by now, and has decided: nothing here is acted on from a reading that did not finish.
    private async ValueTask<bool> CarryOutDeletionsAsync()
    {
        var result = _result;

        // The Q lines of the old carry come first, so that a second deletion of the same file does not take the place of one.
        foreach (var (fileGuid, run) in _reportedDeletions)
        {
            if (!await CarryOutAsync(fileGuid, run).ConfigureAwait(false))
                return false;
        }

        // The deletions of the input that are released, and the P lines of the old carry. First those that were written out.
        if (_spoolFile is { } spoolFile)
        {
            var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);
            reader.Open(spoolFile.TemporaryFile);

            try
            {
                // The run wrote the file a moment ago, so only damage explains content that is no line. Read by its well-formed lines, the
                // file would silently leave out deletions that were released, and the carry would be written without them.
                if (reader.IsDamaged)
                    throw new InvalidDataException("The temporary file of the deletions that the run released holds damage, so nothing was consumed.");

                while (reader.TryRead(out var line))
                {
                    if (!await CarryOutAsync(line.FileGuid).ConfigureAwait(false))
                        return false;
                }
            }
            finally
            {
                reader.Close();
            }

            // The run's own temporary file, which nothing reads.
            spoolFile.DeleteTemporaryFile();
            _spoolFile = null;
        }

        for (int i = 0; i < _spoolCount; i++)
        {
            if (!await CarryOutAsync(_spool![i]).ConfigureAwait(false))
                return false;
        }

        _spoolCount = 0;

        // The waiting files that are due. Only the day folders that can hold one are opened, so that a long delay costs a listing of folder
        // names and not of the backlog.
        var today = _utcNow.Date;

        foreach (var day in _days)
        {
            if (!_cutOff.CanHoldDueRecord(day))
            {
                // A folder dated ahead of the clock holds what could not be moved, and waits for nothing.
                if (day <= today)
                {
                    result.DayFoldersNotOpened++;
                    result.OldestDayNotOpened ??= day;
                }

                continue;
            }

            // An entry that the repository did not write is not acted on, and is not a waiting file that is left: it is counted apart, so
            // that a folder which holds nothing else is not taken for one that holds work.
            _dayListing.Clear();
            int foreign = _directory.ListWaitingFiles(day, _dayListing);
            int left = 0;
            var opened = new OpenedDay(day) { Foreign = foreign };

            result.ForeignWaitingEntries += foreign;

            foreach (var name in _dayListing)
            {
                // A file is due as a whole, by the time in its name.
                if (!_cutOff.IsDue(name.Time))
                {
                    left++;
                    result.WaitingFilesNotDue++;

                    if (result.EarliestNotDueTime is not { } earliest || name.Time < earliest)
                        result.EarliestNotDueTime = name.Time;

                    if (opened.NotDue++ is 0 || name.Time < opened.EarliestNotDue)
                        opened.EarliestNotDue = name.Time;

                    continue;
                }

                var reading = await ReadWaitingFileAsync(name).ConfigureAwait(false);

                if (reading is FileReading.OwnershipLost)
                    return false;

                if (reading is FileReading.Left)
                    left++;
            }

            opened.Left = left;
            _openedDays.Add(opened);
        }

        return true;
    }

    // Carries out one waiting file that is due: whole, line for line. What it leaves unfinished becomes P lines of the new carry, and the file
    // is deleted in the consume step.
    private async ValueTask<FileReading> ReadWaitingFileAsync(JournalWaitingFileName name)
    {
        var result = _result;

        // A file that an earlier run carried out and could not delete has nothing left to act on: what was not finished of it is in the
        // carry, which this run has read. Only its deletion is tried again.
        if (_waitingLeftAfterActing.Count > 0 && _waitingLeftAfterActing.Contains(name))
        {
            result.WaitingFilesNotReadAgain++;
            _waitingToDelete.Add(name);

            return FileReading.Read;
        }

        var file = name.GetFile(_directory.GetWaitingDayFolder(name.Time));
        var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.WaitingFileOpening, name.ToString());
            reader.Open(file);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            if (IsGone(ex, file))
                return FileReading.Gone;

            // A file that has to be read and cannot be is left where it is, and its lines are acted on by the run that can read it. It is not
            // damage: the result counts it and names the first, and nothing is reported.
            return LeaveUnreadable(ex);
        }

        try
        {
            // Known before any line is acted on: the reader has been through the whole file.
            if (reader.IsDamaged)
            {
                if (WriteDamagedWaitingFileAsLost(reader) is { } salvageFailure)
                    return LeaveUnreadable(salvageFailure);

                _owner.ReportDamagedWaitingFile(name);
                result.DamagedWaitingFiles++;
                _waitingToDelete.Add(name);

                return FileReading.Damaged;
            }

            Exception? failure;

            while (TryReadLine(reader, out var line, out failure))
            {
                // A kept file is reported under a policy. Otherwise it means nothing to a run, and an add never does.
                if (line.Kind is JournalLineKind.Keep)
                    AddToReport(RepoReportCandidateKind.Kept, line.FileGuid);

                if (line.Kind is not JournalLineKind.Delete)
                    continue;

                result.DeletionLines++;
                AddToReport(RepoReportCandidateKind.Deleted, line.FileGuid);

                if (!await CarryOutAsync(line.FileGuid).ConfigureAwait(false))
                    return FileReading.OwnershipLost;
            }

            // What was done of it stays done, and what was carried from it stays carried: they are deletions that are not finished, whatever
            // becomes of the file. The run that can read it finds the first gone and passes over the second.
            if (failure is not null)
                return LeaveUnreadable(failure);
        }
        finally
        {
            reader.Close();
        }

        result.WaitingFilesRead++;
        _waitingToDelete.Add(name);

        return FileReading.Read;

        FileReading LeaveUnreadable(Exception ex)
        {
            result.UnreadableWaitingFiles++;
            result.NoteUnreadable(JournalDirectory.GetRelativePath(name), ex);

            return FileReading.Left;
        }
    }

    // Reads the next line of a lost file or a waiting file, and returns false at its end or if it could not be read, with the failure. Only what this gives is
    // a failure of that file. What the run does with a line writes to files of its own (the carry, the temporary files and the pieces of the report): a
    // failure of that says nothing about the file that is read, and ends the run.
    private static bool TryReadLine(JournalRecordLineReader reader, out JournalLine line, out Exception? failure)
    {
        try
        {
            failure = null;
            return reader.TryRead(out line);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            line = default;
            failure = ex;

            return false;
        }
    }

    // THE ONE PLACE that decides what becomes of a waiting file that holds damage: content that a write cut short by a crash cannot explain.
    //
    // As the plan has it (5.1): no line of it is acted on as it stands. A line that parses is not thereby a line that was written: damage that
    // turns one file ID into another gives a well-formed deletion of a file that nothing deleted. Its well-formed lines are written as a lost
    // file under a new transaction ID and the current time, so that its files are indeterminate and not unaccounted for: whatever resolves
    // lost files asks the database about each before anything is removed. The waiting file is deleted with the others, after the checks of
    // the consume step; the owner is told of it, and the result counts it. Under a policy the lost file is reported and enters the map here, which
    // was built before the fourth step came to the waiting file.
    //
    // Returns the failure if the waiting file could not be read to its end, and null otherwise.
    private Exception? WriteDamagedWaitingFileAsLost(JournalRecordLineReader reader)
    {
        var lost = new LostFile(AddFile(), new JournalLostFileName(JournalTransactionId.Create(), _utcNow));

        int index = -1;
        Exception? failure;

        while (TryReadLine(reader, out var line, out failure))
        {
            AddLine(lost.FileIndex, line);

            if (_report is null)
                continue;

            if (index < 0)
            {
                index = _map.AddLostFile(lost.Name);
                _lostInReport.Add(lost.Name);
            }

            _map.Add(line.FileGuid, index);
            AddToReport(RepoReportCandidateKind.Indeterminate, line.FileGuid);
        }

        if (failure is null)
            _lostFiles.Add(lost);

        return failure;
    }

    // The deletion step for one file (the plan's 7.3), and what becomes of a deletion that it does not finish: a P line of the new carry, or a Q line if
    // a change set has the deletion. Returns false if a check of ownership failed. The number is that of the run which reported the deletion, or zero.
    //
    // ACTS BY PATH, through the deletion step: the group is moved into the retained directory and destroyed there, or gets the whole-file
    // delete marker. The check that covers it is made here, before each group and before the file's lock is taken, unless the last
    // confirmation is younger than the recheck interval; no check is made while a file's lock is held. What makes the removal right is the
    // journal: the deletion is that of a transaction whose C line this run read, or of a line that a run which read one carried or filed.
    private async ValueTask<bool> CarryOutAsync(Guid fileGuid, long reportedRun = 0)
    {
        // A second deletion of a file that this run has already carried forward would come to the same.
        if (_carriedFiles.Count > 0 && _carriedFiles.Contains(fileGuid))
        {
            _result.DuplicateLines++;
            return true;
        }

        // A deletion takes a file away from readers only in a run that has a cut-off. A deletion of the input and a line of a waiting file
        // are acted on only in such a run, by the cut-off that made them due. A P line was released when it was first read, and is read by
        // every run: one with no cut-off carries out only what readers have lost already, which the deletion step sees.
        bool isReleased = !_cutOff.IsNone;
        bool hasBackupPolicy = _result.HasBackupPolicy;
        RepoDeletionOutcome outcome;

        // The deletion step asks for the state of a file's adding transaction as it is now. A run that reports goes by the state at its cut, here as in its
        // report: a transaction that has finished since would otherwise have its file moved out of the files directory and left out of the report.
        if (IsLeftOut(fileGuid))
        {
            outcome = RepoDeletionOutcome.WaitingForAdd;
        }
        else
        {
            do
            {
                // A deletion that had to wait for the lock has given it back without acting, and comes here again: however long the wait was, the
                // group is removed on a confirmation that is no older than any other.
                if (!ConfirmOwnershipWhenDue())
                    return false;

                outcome = await Deletions.CarryOutAsync(fileGuid, isReleased, hasBackupPolicy, _options.FileLockWait, _cancellationToken).ConfigureAwait(false);
            }
            while (outcome is RepoDeletionOutcome.Waited);
        }

        // The report goes by what was done here: a deletion that waits is not reported.
        if (outcome is RepoDeletionOutcome.WaitingForAdd)
            LeaveOutOfReport(fileGuid);

        // A touch on a group that is stuck or retained is removed (the plan's 7.3). Under a policy it goes in step 7, after the report.
        if (!hasBackupPolicy)
            RemoveTouchesAfterDeletion(fileGuid, outcome);

        FlagLostFiles(outcome, fileGuid);
        Count(outcome, fileGuid, reportedRun);
        return true;
    }

    private void Count(RepoDeletionOutcome outcome, Guid fileGuid, long reportedRun)
    {
        var result = _result;

        switch (outcome)
        {
            case RepoDeletionOutcome.Removed or RepoDeletionOutcome.RemovedFromRetained:
                result.FilesRemoved++;
                return;

            case RepoDeletionOutcome.NotFound:
                result.FilesAlreadyGone++;
                return;

            case RepoDeletionOutcome.WaitingForAdd:
                // Nothing for a run to act on until the add has finished, which appends a line.
                result.WaitingForAdd++;
                break;

            case RepoDeletionOutcome.NotReleased:
                result.NotReleased++;
                _carryHoldsUnreleasedWork = true;
                break;

            case RepoDeletionOutcome.Stuck:
                result.StuckGroups++;
                _carryHoldsWork = true;

                if (_stuckFound.Count < MaxRememberedStuckGroups)
                    _stuckFound.Add(fileGuid);

                break;

            case RepoDeletionOutcome.RetainedNotDestroyed:
                result.RetainedNotDestroyed++;
                _carryHoldsWork = true;
                break;

            case RepoDeletionOutcome.Retained:
                // Under a policy only. A deletion that this run reports is finished once its change set is committed: from then on that names the group. One
                // that was reported before keeps its line until the group has gone, but no run can do more about it.
                result.RetainedForBackup++;

                if (reportedRun is 0)
                    return;

                // Its change set may be gone, and then nothing but this line leads a reclaim to the group.
                _reportedRetained.Add(new ReportedDeletion(fileGuid, reportedRun));
                break;

            case RepoDeletionOutcome.Busy:
                // What the group is like is not known, so the next run may find its file still readable, which only a run with a cut-off
                // carries out.
                result.BusyFiles++;
                _carryHoldsWork = true;
                _carryHoldsUnreleasedWork = true;
                break;

            default:
                result.UnknownFiles++;
                _carryHoldsWork = true;
                _carryHoldsUnreleasedWork = true;
                break;
        }

        // The deletion was released and is not finished: it waits for another transaction's add, its group is stuck, or its group is in the
        // retained directory and not yet deleted.
        if (_carriedFiles.Count < MaxDistinctCarriedFiles)
            _carriedFiles.Add(fileGuid);

        // Under a policy, a deletion that this run finds stuck gets its line in the consume step, which knows whether it was reported. The other two that
        // are left, a file whose lock was not had and one of which nothing is known, are reported by this run if their group is found, and stay P lines,
        // which the next run reports again: that is harmless, and nothing is lost by it.
        if (result.HasBackupPolicy && outcome is RepoDeletionOutcome.Stuck && reportedRun is 0)
        {
            _stuckUnreported.Add(fileGuid);
            return;
        }

        // A deletion that an earlier run reported stays the Q line that it was, whatever was found here, until its group is in neither directory.
        _carry!.Write(reportedRun is 0 ? JournalSegmentLine.ReleasedDeletion(fileGuid) : JournalSegmentLine.ReportedDeletion(fileGuid, reportedRun));
        _carriedDeletions++;
    }

    // 6. Consumes: finishes the carry, moves the lost files and the waiting files that the run wrote into place, moves the carry into place
    //    between two ownership checks, and deletes the input, the waiting files that were carried out and the lost files of late commits.
    //    Returns false if a check of ownership failed.
    //
    // The order is what keeps a line from being lost. A line leaves the journal in one way only: this run leaves it out of the carry that it
    // writes, and deletes its input only after that carry is in place. The carry is flushed after the renames of the groups that the fourth
    // step made, and the file systems that the format requires keep metadata operations in order, so a power loss cannot keep the new carry
    // and lose the rename of a group.
    private bool Consume()
    {
        var result = _result;
        var listing = _listing!;
        var carry = _carry!;

        if (result.HasBackupPolicy)
            CarryStuckDeletions();

        // 6.1. The carry is finished and flushed in its temporary file, before the lost files and the waiting files are moved into place, so
        //      that on a volume that is filling the larger write fails first.
        carry.Complete();

        StepHook?.Invoke(RepoHousekeepingStep.CarryWritten, null);

        // 6.2. Every lost file and waiting file that the run wrote is flushed and moved into place.
        MoveFilesIntoPlace(carry.Number);

        StepHook?.Invoke(RepoHousekeepingStep.FilesMovedIntoPlace, null);

        // 6.3. THE FIRST CHECK, which began after the input was read. If it fails, the run ends and has consumed nothing.
        //
        // It is one rule with a session start's: a carry is moved into place only after an ownership check that began after its input was
        // read. Had the check found another instance's session ID, this run would move nothing. Since it found this instance's own, no other
        // instance had written an ID when it began, so none had listed: an instance that takes the lock afterwards lists this carry, or the
        // input that it was written from, and its own carry is numbered at or above this one. That is what numbers the carry of an instance
        // that has lost the lock at or below the new owner's, so that it is discarded.
        if (!ConfirmOwnership())
            return false;

        StepHook?.Invoke(RepoHousekeepingStep.OwnershipConfirmedBeforeCarry, null);

        // 6.4. ACTS BY PATH: the carry is moved to {n}.carry, where n is the highest number of the input, and the journal directory is flushed.
        //      The check that covers it is the one above. The move arbitrates by itself as well, since it replaces nothing: a carry of that
        //      number that is there already was written by another instance, and the run fails.
        carry.TryMoveIntoPlace().ThrowIfFailed();

        result.CarryNumber = carry.Number;
        result.CarryLines = carry.LineCount;
        result.CarriedDeletions = _carriedDeletions;

        // The carry is in place, so what the run read is consumed: the lost files that it wrote are the transactions from here on, and their
        // files leave the set; the rollbacks that it carried are entered in memory; and the journal notes what the new carry holds for the
        // next run. Memory only, in one hold of the journal lock.
        _journal.NoteCarryInPlace(
            CollectionsMarshal.AsSpan(_forgetLost),
            CollectionsMarshal.AsSpan(_madeLost),
            CollectionsMarshal.AsSpan(_rollbacks),
            CollectionsMarshal.AsSpan(_rollbackFiles),
            _carryHoldsWork,
            _carryHoldsUnreleasedWork);

        // With the folders that the run filed into, so that a run that is stopped before its end leaves the journal knowing of them.
        NoteWaitingDays(isFinal: false);

        // A late commit whose line the new carry does not hold has been acted on: no lost file of its transaction was left. The journal
        // forgets its note here, with the carry in place, so that a run which is stopped before its end leaves no note without a line.
        foreach (var id in _lateCommitsSettled)
            ForgetLateCommit(id);

        // From here on the files that were acted on have nothing left to act on, whatever stops the run before it has deleted them: their
        // lines that are not finished are in the carry.
        foreach (var name in _waitingToDelete)
        {
            if (_waitingLeftAfterActing.Count < MaxFilesLeftAfterActing)
                _waitingLeftAfterActing.Add(name);
        }

        foreach (var name in _lostToDelete)
        {
            if (_lostLeftAfterActing.Count < MaxFilesLeftAfterActing)
                _lostLeftAfterActing.Add(name);
        }

        StepHook?.Invoke(RepoHousekeepingStep.CarryMoved, null);

        // 6.5. THE SECOND CHECK, which begins after the move of the carry has returned. If it fails, the run ends and deletes nothing more.
        //
        // It is for the files that no number covers. A carry that an instance without the lock wrote is discarded by its number, and with it
        // the P lines for whatever a waiting file or a lost file left unfinished. So such a file is deleted only by an instance that was still
        // the owner after its carry was in place: the instance that took the lock had then not listed yet, and its input holds this carry.
        // That stays so however much later the file is deleted, so no further check is needed for it.
        if (!ConfirmOwnership())
            return false;

        StepHook?.Invoke(RepoHousekeepingStep.OwnershipConfirmedAfterCarry, null);

        // 6.6. ACTS BY PATH: the input is deleted, which is the old carry and the segments that were read. Each is numbered at or below the
        //      new carry, so whatever cannot be deleted is left over, and whoever lists the journal directory next deletes it. The handle of
        //      each segment was closed by the flush that followed the cut.
        result.InputFilesLeft = listing.DeleteInput(carry);

        StepHook?.Invoke(RepoHousekeepingStep.InputDeleted, null);

        if (!DeleteFilesActedOn())
            return false;

        StepHook?.Invoke(RepoHousekeepingStep.FilesDeleted, null);

        RemoveEmptyDayFolders();

        // Under a backup policy, the lost files that this run reported, and no others.
        if (!RenameReportedLostFiles())
            return false;

        // What a later run goes by when it decides whether a waiting file is due: the folders that are left, and what is known of them.
        NoteWaitingDays(isFinal: true);

        return true;
    }

    // 6.2. ACTS BY PATH: the lost files and the waiting files that the run wrote are moved into place, each by a move that does not overwrite,
    //      and the day folder of a waiting file is created if it is missing. They are moved before the first of the two checks, as the plan
    //      has it, and what covers them is the check that precedes the consume step together with what such a file is: a copy. A lost file
    //      or a waiting file that an instance without the lock puts in place lists what the new owner's input also holds, so the owner
    //      writes the same lost file, or finds this one written already, and files the same deletions again. A lost transaction can have two
    //      lost files, which a late commit and a resolution both allow for, and a deletion that is carried out twice finds no group the second
    //      time.
    private void MoveFilesIntoPlace(long carryNumber)
    {
        var result = _result;

        WriteLinesOut();

        foreach (var lost in _lostFiles)
        {
            var writer = _files[lost.FileIndex];

            // A transaction that added and deleted nothing has nothing to resolve, and no lost file.
            if (!writer.IsCreated)
                continue;

            writer.Flush();
            StepHook?.Invoke(RepoHousekeepingStep.LostFileMoving, lost.Name.ToString());

            var destination = lost.Name.GetFile(_directory.LostDirectory);
            var move = writer.TryMoveTo(destination);

            if (move.Status is FileMoveStatus.DestinationExists)
            {
                // Written already, by a run whose listing this one's did not hold.
                writer.DeleteTemporaryFile();
                result.LostFilesAlreadyWritten++;
            }
            else
            {
                move.ThrowIfFailed();
                result.LostFilesWritten++;
                NoteWhenOldEnough(lost.Name, _utcNow);
            }
        }

        foreach (var waiting in _waitingFiles)
        {
            var writer = _files[waiting.FileIndex];
            writer.Flush();

            // Named for the latest commit time in it and for the highest number of the run's input. A name is never overwritten: one that is
            // taken gets the next second.
            var name = JournalWaitingFileName.ForRun(waiting.LatestTime, carryNumber);
            StepHook?.Invoke(RepoHousekeepingStep.WaitingFileMoving, name.ToString());

            PlaceWaitingFile(name, null, writer).ThrowIfFailed();
            result.WaitingFilesWritten++;
        }

        // What is left was given up: the lost file of a damaged waiting file that could not be read to its end. It goes only here, because lines of it can be
        // held until they are written out above, which would fail without the file.
        foreach (var writer in _files)
            writer.DeleteTemporaryFile();
    }

    // Deletes the waiting files that were carried out and the lost files of late commits. Returns false if a check of ownership failed.
    //
    // ACTS BY PATH. What covers every deletion here is the second check of the consume step, which this follows: see there for why a later
    // check is not needed. The checks that are made on the way are for a long step only, so that a run that has lost the lock, or was
    // cancelled, does not go on.
    private bool DeleteFilesActedOn()
    {
        var result = _result;
        var openedDays = CollectionsMarshal.AsSpan(_openedDays);

        foreach (var name in _waitingToDelete)
        {
            if (!ConfirmOwnershipWhenDue())
                return false;

            if (TryDelete(RepoHousekeepingStep.WaitingFileDeleting, name.GetFile(_directory.GetWaitingDayFolder(name.Time)), name.ToString()))
            {
                result.WaitingFilesDeleted++;
                _waitingLeftAfterActing.Remove(name);

                continue;
            }

            // Something holds it. It is remembered, so the next run only tries the deletion again. If it is not remembered, because too many
            // are or because the process stops, it is carried out once more, which is harmless: its deletions find their groups gone.
            result.WaitingFilesNotDeleted++;

            foreach (ref var day in openedDays)
            {
                if (day.Day == name.Time.Date)
                    day.Left++;
            }
        }

        foreach (var name in _lostToDelete)
        {
            if (!ConfirmOwnershipWhenDue())
                return false;

            if (TryDelete(RepoHousekeepingStep.LostFileDeleting, name.GetFile(_directory.LostDirectory), name.ToString()))
            {
                result.LostFilesDeleted++;
                _lostLeftAfterActing.Remove(name);

                continue;
            }

            // The C of its transaction is in the carry, so the next run finds the file again, and reads it as committed again if it is
            // not remembered.
            result.LostFilesNotDeleted++;
            _lateCommitsWithFilesLeft.Add(name.Transaction);
        }

        // A late commit has been acted on once no lost file of its transaction is left: the journal forgets its note, and the reading of when
        // the transaction became lost with it.
        foreach (var name in _lostToDelete)
        {
            if (!_lateCommitsWithFilesLeft.Contains(name.Transaction))
                ForgetLateCommit(name.Transaction);
        }

        return true;
    }

    private void ForgetLateCommit(JournalTransactionId id)
    {
        _journal.ForgetLateCommit(id);
        _journal.ForgetLostTimestamp(id);
    }

    // A file that is gone already, or whose deletion only waits for something else to close its handle, needs nothing more.
    private bool TryDelete(RepoHousekeepingStep step, IAbsoluteFilePath file, string name)
    {
        try
        {
            StepHook?.Invoke(step, name);
            return file.TryDelete().Status is FileDeleteStatus.Deleted or FileDeleteStatus.NotFound or FileDeleteStatus.DeletePending;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return false;
        }
    }

    // ACTS BY PATH: a day folder of the waiting files that the run opened is removed when it is empty and dated before today. Covered by the
    // second check of the consume step, like the deletions that emptied it. An empty folder holds nothing, and only a run files into one, so
    // nothing can meet the removal.
    private void RemoveEmptyDayFolders()
    {
        var today = _time.GetUtcNow().UtcDateTime.Date;

        foreach (var day in _openedDays)
        {
            // A folder that holds an entry which the repository did not write cannot be removed, and is not tried.
            if (day.Left > 0 || day.Foreign > 0 || day.Day >= today)
                continue;

            if (TryRemoveDayFolder(day.Day))
                _days.Remove(day.Day);
        }
    }

    // Tells the journal which day folders of the waiting files hold, or may hold, a waiting file, for the run that decides from them whether
    // one is due. Of a folder that this run did not open, and before the run has got to its end, nothing is known but that it is there. A
    // folder that the run opened, in which it left no waiting file but ones that were not due, is known by the earliest of their times,
    // together with the files that the run put into it; and if it left none and put none into it, the folder holds nothing that could be
    // due, although it is removed only once it is dated before today, and not at all while it holds an entry that the repository did not
    // write. Such an entry is no waiting file: it is not what makes a folder one that holds work.
    private void NoteWaitingDays(bool isFinal)
    {
        _heldDays.Clear();

        foreach (var day in _days)
        {
            DateTime notDueBefore = default;

            if (isFinal && TryGetOpenedDay(day, out var opened) && opened.Left == opened.NotDue)
            {
                bool isFiledInto = _filedInto.TryGetValue(day, out var filed);

                if (opened.NotDue is 0 && !isFiledInto)
                    continue;

                notDueBefore = opened.NotDue is 0 || (isFiledInto && filed < opened.EarliestNotDue) ? filed : opened.EarliestNotDue;
            }

            _heldDays.Add(new JournalWaitingDay(day, notDueBefore));
        }

        _journal.SetWaitingDays(_heldDays);
    }

    private bool TryGetOpenedDay(DateTime day, out OpenedDay opened)
    {
        foreach (var candidate in _openedDays)
        {
            if (candidate.Day == day)
            {
                opened = candidate;
                return true;
            }
        }

        opened = default;
        return false;
    }

    // A day folder that the run opened: the number of waiting files in it that the run knows it has left there, and how many of them are
    // not due, with the earliest of their times; and, apart from those, the number of entries in it that the repository did not write.
    private struct OpenedDay(DateTime day)
    {
        public DateTime Day { get; } = day;

        public int Left { get; set; }

        public int Foreign { get; init; }

        public int NotDue { get; set; }

        public DateTime EarliestNotDue { get; set; }
    }
}
