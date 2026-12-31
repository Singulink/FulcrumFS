using System.Buffers;
using System.Runtime.InteropServices;

namespace FulcrumFS;

/// <content>
/// The third step of a run: the cut, the listings and the reading of the input, which writes the new carry, the lost files and the waiting
/// files to temporary files and acts on nothing.
/// </content>
internal sealed partial class RepoHousekeeping
{
    // The listing that the run took before its cut, whose input it reads and deletes, and the reader and the carry writer over it.
    private JournalListing? _listing;
    private JournalReader? _reader;
    private JournalCarryWriter? _carry;

    // The transactions that were unfinished in memory at the cut, which the hold of the cut noted, and the late commits of the input. What the run
    // does with each transaction of its input is noted in the entry that the reader has of it (see Plan), which is the one entry that a run holds
    // for each, whatever the number of its lines.
    private readonly HashSet<JournalTransactionId> _unfinished = [];
    private readonly List<JournalTransactionId> _lateCommits = [];

    // The committed transactions of the input that have an L among their lines, and those of them that have a line of a file.
    private readonly List<JournalTransactionId> _committedAfterLost = [];
    private readonly HashSet<JournalTransactionId> _committedAfterLostWithFiles = [];

    // The lost files of the transactions that the run needs them of: the lost transactions of the input, whose lost file may be written
    // already, and the late commits, whose lost files are read as committed.
    private readonly HashSet<JournalTransactionId> _interesting = [];
    private readonly List<JournalLostFileName> _lostListing = [];

    // The files that the run writes: a lost file for each lost transaction of the input, and a waiting file for each commit date among the
    // deletions that are not released. Their lines are held up to a fixed number, whichever file they belong to, and then written out, so
    // that a run holds a bounded number of lines however many files it writes at once. The file of each lost transaction is found by its ID.
    private readonly List<JournalRecordFileWriter> _files = [];
    private readonly List<LostFile> _lostFiles = [];
    private readonly Dictionary<JournalTransactionId, int> _fileByLostTransaction = [];
    private readonly List<WaitingFile> _waitingFiles = [];
    private readonly Dictionary<DateTime, int> _waitingByDate = [];
    private PendingLine[]? _pending;
    private int _pendingCount;
    private JournalLine[]? _lineScratch;

    // The deletions that are released, which the fourth step carries out once the reading has finished: held up to a fixed number, and
    // written to a temporary file beyond that.
    private Guid[]? _spool;
    private int _spoolCount;
    private JournalRecordFileWriter? _spoolFile;

    // Under a policy, the deletions that an earlier run reported and that are not finished, each with the number of that run: the Q lines of the carry. Each is
    // of a group that something held open, so there are few, and they are all held.
    private readonly List<(Guid FileGuid, long Run)> _reportedDeletions = [];

    // The day folders of the waiting files: as the journal holds them in memory while the run decides whether it cuts, and, in order, as
    // the run lists them after its cut. And the earliest time that the run named a file for in each folder that it filed into.
    private readonly List<JournalWaitingDay> _heldDays = [];
    private readonly List<DateTime> _days = [];
    private readonly List<DateTime> _aheadDays = [];
    private readonly List<JournalWaitingFileName> _dayListing = [];
    private readonly Dictionary<DateTime, IAbsoluteDirectoryPath> _dayFolders = [];
    private readonly Dictionary<DateTime, DateTime> _filedInto = [];

    // What changes in memory once the carry is in place: the lost transactions that are forgotten, and the rollbacks that are entered.
    private readonly List<JournalTransactionId> _forgetLost = [];

    // The staged transactions that the run found in its input with no line that ends them, and made lost itself: this session made them lost,
    // so the journal takes a monotonic reading for each once the carry is in place.
    private readonly List<JournalTransactionId> _madeLost = [];
    private readonly List<JournalTransactionId> _rollbacks = [];
    private readonly List<(JournalTransactionId Transaction, Guid File)> _rollbackFiles = [];

    // What the run does with the lines of a transaction of its input.
    private enum PlanKind : byte
    {
        // Nothing: the transaction has ended, or it is lost and its lost file is written already.
        Drop,

        // Its lines are copied into the new carry as they are: it was unfinished in memory at the cut.
        Carry,

        // Its lines are copied into the new carry, and it is entered in memory as a rollback: it is unfinished, not staged, and not in memory.
        Rollback,

        // It is committed: each of its deletions is released or filed as waiting.
        Committed,

        // It was rolled back after a run had reported it: each of its adds is a deletion recorded at the time of its B line.
        RolledBackAfterReport,

        // It is lost: its adds and deletions are written to its lost file.
        Lost,

        // A C and no other line: the lost files of the transaction are read as a committed transaction.
        LateCommit,
    }

    // 3. Cuts the journal and reads what the cut closed. Returns how the run ends if it stops here, and null if it goes on.
    private async ValueTask<RepoRunStepsOutcome?> CutAndReadAsync()
    {
        var result = _result;
        var session = _session;
        var journalDirectory = _directory.Directory;

        // 3.1. The one listing of the journal directory that a run makes, before its cut: the segment that the cut closes is in it, and the
        //      one that the cut creates is not.
        var listing = _listing = JournalListing.Read(journalDirectory);

        // The active segment is always in the input of a listing: it is numbered above the carry that counts. A listing without it is of a
        // journal directory that something else has changed, and nothing is decided from it.
        if (!IsInInput(listing, GetActiveSegmentNumber(session)))
            throw new IOException("The active segment of the journal is not in the journal directory, so the run has no input to read.");

        // ACTS BY PATH: the temporary files that the listing found, and what it found left over, are deleted. The check that covers both is
        // the one that precedes this step. A temporary file that was there when the run listed is not the run's own, which writes its first
        // one after this: it is what an interrupted write of a carry, a lost file or a waiting file left. What is numbered at or below the
        // carry that counts is read by nobody, whoever owns the repository.
        result.TemporaryFilesRemoved = listing.TemporaryFiles.Count - listing.DeleteTemporaryFiles();
        listing.DeleteLeftovers();

        StepHook?.Invoke(RepoHousekeepingStep.JournalListed, null);

        // ACTS BY PATH: the next segment is created, outside the journal lock, and flushed with the journal directory. The check that covers
        // it is the one that precedes this step. The create arbitrates by itself as well: it fails if the name exists, which fails the run,
        // and the next run lists again. A segment that is created and never made the active one holds its header and is input like any other.
        var next = JournalSegment.Create(journalDirectory, listing.NextSegmentNumber);
        bool isCut = false;

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.SegmentCreated, null);

            // 3.2. The cut, in one hold of the journal lock: the new segment becomes the active one, and the transactions that are unfinished
            //      in memory are noted, and under a policy those of the note that are still staged are marked. A run that has been cancelled, or
            //      whose session has ended, makes none.
            ThrowIfCanceled();
            isCut = _journal.TryCut(next, _unfinished, _stagedNote, _cancellationToken);
        }
        finally
        {
            // The segment is the session's once the cut is made, and the run's to close until then.
            if (!isCut)
                next.Dispose();
        }

        if (!isCut)
        {
            ThrowIfCanceled();
            return GetEndedOutcome(session, result);
        }

        result.HasCut = true;
        StepHook?.Invoke(RepoHousekeepingStep.Cut, null);

        // 3.3. The flush of the closed segment, which belongs to the writer: the shared flush that this asks for makes it first, and closes the
        //      handle of the segment, so that the run can delete the file. It does not observe cancellation, and it confirms ownership with a
        //      check that begins after the flush has returned. A flush that is not confirmed means that the session has ended.
        if (await session.FlushAsync().ConfigureAwait(false) is not JournalFlushResult.Confirmed)
            return GetEndedOutcome(session, result);

        StepHook?.Invoke(RepoHousekeepingStep.ClosedSegmentFlushed, null);

        // 3.4. The touches, which step 7 acts on, and the directory of the waiting files, which holds one name for each day. The cut-off is the
        //      one that was worked out before the cut, and it is applied to these names before any day folder is opened.
        BeginReport();
        ListTouches();
        ReportTouches();

        _days.Clear();
        _directory.ListWaitingDays(_days);
        _days.Sort();

        if (!MoveWaitingFilesDatedAhead())
            return GetEndedOutcome(session, result);

        StepHook?.Invoke(RepoHousekeepingStep.WaitingListed, null);

        // 3.5. The input is read twice, outside the journal lock. A file of it that cannot be read ends the run here, with nothing consumed.
        var reader = _reader = new JournalReader(listing, _options.RecordBufferSize);

        reader.ReadStates();
        result.InputLength = reader.Length;

        if (reader.IsDamaged)
        {
            // Damage that a run finds ends the session: it can hide a state line of any transaction of the input, and the transactions that
            // are in memory would otherwise go on as if the journal said what memory says. The next session start reads the same input with
            // nothing in memory, and makes every transaction that the readable lines leave unfinished lost.
            foreach (var name in reader.GetDamagedFiles())
                ((IJournalHost)_owner).ReportDamagedJournalFile(name);

            result.Error = new InvalidDataException("The input of the run holds damage, so the session of the journal was ended and nothing was consumed.");
            session.End(JournalSessionEndReason.DamageFound, result.Error);

            return RepoRunStepsOutcome.Failed;
        }

        StepHook?.Invoke(RepoHousekeepingStep.StatesRead, null);

        PlanTransactions(reader);

        // ACTS BY PATH, WITH NO OWNERSHIP CHECK OF ITS OWN: the temporary file of the carry is created, which is the first thing that the run
        // creates in the journal directory after its segment, and the second pass creates the temporary files of the lost files, of the
        // waiting files and of the deletions that it writes out. None is needed beyond the check that precedes this step. Each is created
        // under a name that is never used twice and that nothing reads, so it changes nothing for anybody, whoever owns the repository: what
        // gives one a meaning is the move that puts it in place, which has its own cover. One that is left is removed by the next session
        // start or run.
        var carry = _carry = JournalCarryWriter.Create(reader, _options.RecordBufferSize);

        ReadLines(reader, carry);

        // Under a policy the run needs every lost file for its report, so it stops before it has acted on anything.
        if (!ReadLostFilesOfLateCommits(reader) && result.HasBackupPolicy)
            return StopForLostFile();

        WriteDecisions(reader, carry);

        StepHook?.Invoke(RepoHousekeepingStep.InputRead, null);
        return null;
    }

    private static long GetActiveSegmentNumber(JournalSession session)
    {
        using var journal = session.EnterLock();
        return journal.ActiveSegment.Number;
    }

    private static bool IsInInput(JournalListing listing, long segmentNumber)
    {
        var segment = JournalFileName.Segment(segmentNumber);

        foreach (var name in listing.Input)
        {
            if (name == segment)
                return true;
        }

        return false;
    }

    // Moves the waiting files of the day folders that are dated ahead of the clock to today's folder, with the current time in their names, so
    // that a clock that was once wrong cannot hold a file for ever. The deletions in them are counted from now on, as if they had been recorded
    // now, which removes nothing sooner than the rule allows. A file that cannot be moved stays where it is for the next run. Returns false if a
    // check of ownership failed.
    //
    // ACTS BY PATH: waiting files are renamed, today's folder is created for them, and a folder that the moves have emptied is removed. Each
    // is covered by a check that is made before it unless the last confirmation is younger than the recheck interval. No more is needed: a
    // waiting file that an instance without the lock moves is still a waiting file, with the same lines, in a folder that the owner opens no
    // later than it would have opened the one it was in; and an empty folder holds nothing.
    //
    // A folder that then holds no waiting file is no longer one of the day folders that the run goes by, whether or not it could be removed:
    // an entry that the repository did not write keeps a folder from being removed, and is neither acted on nor waited for, so a folder that
    // holds nothing else holds no work.
    private bool MoveWaitingFilesDatedAhead()
    {
        var today = _utcNow.Date;

        // The dates first: the first move creates today's folder, which enters the list of days below them and shifts it.
        _aheadDays.Clear();

        foreach (var day in _days)
        {
            if (day > today)
                _aheadDays.Add(day);
        }

        foreach (var day in _aheadDays)
        {
            _dayListing.Clear();
            int foreign = _directory.ListWaitingFiles(day, _dayListing);
            int left = 0;

            _result.ForeignWaitingEntries += foreign;

            var folder = _directory.GetWaitingDayFolder(day);

            foreach (var name in _dayListing)
            {
                if (!ConfirmOwnershipWhenDue())
                    return false;

                bool isMoved = false;

                try
                {
                    StepHook?.Invoke(RepoHousekeepingStep.WaitingFileMovingFromAhead, name.ToString());
                    isMoved = PlaceWaitingFile(name.WithTime(_utcNow), name.GetFile(folder), null).Status is FileMoveStatus.Moved;
                }
                catch (Exception ex) when (IsFileSystemFailure(ex))
                {
                }

                if (isMoved)
                    _result.WaitingFilesMovedFromAhead++;
                else
                    left++;
            }

            // A waiting file that could not be moved is work that is left, and its folder stays among the days.
            if (left > 0)
                continue;

            // The folder waits for nothing once it is empty, and only a run files into a day folder, so nothing can meet its removal. By
            // its date, and not by where it was in the list, which the creation of today's folder has changed.
            if (foreign is 0)
                TryRemoveDayFolder(day);

            _days.Remove(day);
        }

        return true;
    }

    // Gives a waiting file its place: in the folder of the date of the time in its name, under that name, by a move that does not overwrite. A
    // name that is taken gets the next second, which can be in the folder of the next day. The file is one that the run wrote, which is
    // flushed and whose folder is flushed after the move, or one that is there already and is moved from another folder.
    private FileMoveResult PlaceWaitingFile(JournalWaitingFileName name, IAbsoluteFilePath? source, JournalRecordFileWriter? writer)
    {
        FileMoveResult move;
        int attempt = 0;

        do
        {
            var destination = name.GetFile(GetOrCreateDayFolder(name.Time.Date));
            move = writer is not null ? writer.TryMoveTo(destination) : source!.TryMoveToExclusive(destination);

            if (move.Status is not FileMoveStatus.DestinationExists)
                break;

            name = name.WithTime(name.Time.AddSeconds(1));
        }
        while (++attempt < MaxNameAttempts);

        // A file that the run wrote is put in place in the consume step, after the day folders were opened, so the listing of its folder does
        // not hold it, and what is known of the folder has to take its time in. A file that is moved from a folder dated ahead of the clock
        // is in place before the folders are opened: the listing of its folder holds it, if the run opens that folder.
        if (move.Status is FileMoveStatus.Moved && writer is not null)
        {
            ref var earliest = ref CollectionsMarshal.GetValueRefOrAddDefault(_filedInto, name.Time.Date, out bool exists);

            if (!exists || name.Time < earliest)
                earliest = name.Time;
        }

        return move;
    }

    private IAbsoluteDirectoryPath GetOrCreateDayFolder(DateTime date)
    {
        if (_dayFolders.TryGetValue(date, out var folder))
            return folder;

        folder = _directory.CreateWaitingDayFolder(date);
        _dayFolders.Add(date, folder);

        int index = _days.BinarySearch(date);

        if (index < 0)
            _days.Insert(~index, date);

        return folder;
    }

    private bool TryRemoveDayFolder(DateTime day)
    {
        try
        {
            if (!_directory.TryRemoveWaitingDayFolder(day))
                return false;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return false;
        }

        _dayFolders.Remove(day);
        _result.DayFoldersRemoved++;

        return true;
    }

    // Decides what the run does with each transaction of its input, by the table of the plan's 7.1.
    //
    // A transaction that the hold of the cut noted as unfinished in memory (not staged, staged, or being rolled back) is copied into the new
    // carry as it is: whatever finishes it appends a line to the new segment, and the next run reads the two together. For every other, a lost
    // transaction that the session still holds included, its lines decide:
    //
    // - Ended (E): dropped.
    // - Committed (C): each deletion that the cut-off releases goes to the fourth step, and each that it does not is filed as waiting. An add
    //   is reported under a policy and means nothing otherwise. If an L is among its lines, an interrupted run can have written its lost file, which is
    //   read as that of a late commit is, and deleted in the consume step: it can hold more than the lines do (see ReadLostFilesAsCommitted). The C is
    //   copied into the carry, where the next run finds it as a late commit and removes a lost file that could not be deleted.
    // - Rolled back after a report (B): each add is a deletion recorded at the time of the B, and each deletion is kept.
    // - Lost (L): written to its lost file, named for the time of the L. A file of that name under either extension means that it is
    //   written already. Its lines are not carried: from the moment the carry is in place the lost file is the transaction, and its files
    //   leave the set then.
    // - Unfinished and not in memory, which arises only from the lines of an instance that had lost the lock, none of which was confirmed:
    //   a staged one is written as lost with the current time, unless a lost file of it is there already under any time, and one that is
    //   not staged is copied into the carry, with a U if it has none, and entered in memory as a rollback once the carry is in place, for
    //   the first step of the next run to finish.
    // - A C and no other line: a late commit. Every lost file of the transaction is read as a committed transaction and is deleted in the
    //   consume step, and the C is copied into the carry until no such file is left.
    private void PlanTransactions(JournalReader reader)
    {
        var result = _result;

        foreach (var (id, status) in reader.Transactions)
        {
            // A staged transaction that is not in memory is among them, and a committed one that was lost: a run that was interrupted may have written its lost
            // file.
            if ((status.State is JournalReadState.Lost or JournalReadState.LateCommit or JournalReadState.Staged ||
                status is { State: JournalReadState.Committed, WasLost: true }) && !_unfinished.Contains(id))
            {
                _interesting.Add(id);
            }
        }

        // The directory of the lost files is listed only if the input holds a transaction whose lost files matter. The listing counts them all.
        if (_interesting.Count > 0)
            NoteLostCount(_directory.ListLostFiles(_lostListing, _interesting), _utcNow);

        foreach (var (id, status) in reader.Transactions)
        {
            Plan plan = default;

            if (_unfinished.Contains(id))
            {
                plan.Kind = PlanKind.Carry;
                result.UnfinishedCarried++;
            }
            else
            {
                switch (status.State)
                {
                    case JournalReadState.Ended:
                        result.Ended++;
                        break;

                    case JournalReadState.Committed:
                        plan = new Plan(PlanKind.Committed, _cutOff.IsDue(status.Time)) { CarriesCommit = status.WasLost };
                        result.Committed++;

                        // The session may still hold it as lost, if the line of its commit is one that an instance without the lock
                        // appended: its files leave the set with those of the transactions whose lost files are written.
                        if (status.WasLost)
                        {
                            _forgetLost.Add(id);
                            _committedAfterLost.Add(id);
                        }

                        break;

                    case JournalReadState.RolledBackAfterReport:
                        plan = new Plan(PlanKind.RolledBackAfterReport, _cutOff.IsDue(status.Time));
                        result.RolledBackAfterReport++;
                        break;

                    case JournalReadState.Lost:
                        plan = PlanLostFile(id, status.Time, hasLostLine: true);
                        break;

                    case JournalReadState.Staged:
                        plan = PlanLostFile(id, _utcNow, hasLostLine: false);
                        _madeLost.Add(id);
                        result.AbandonedMadeLost++;
                        break;

                    case JournalReadState.LateCommit:
                        plan = new Plan(PlanKind.LateCommit, _cutOff.IsDue(status.Time));
                        _lateCommits.Add(id);
                        result.LateCommits++;
                        break;

                    default:
                        // Not staged, or with a U and no E. The second has its U already.
                        plan.Kind = PlanKind.Rollback;
                        plan.NeedsRollbackLine = status.State is JournalReadState.NotStaged;

                        _rollbacks.Add(id);
                        result.AbandonedRolledBack++;
                        break;
                }
            }

            reader.SetNote(id, plan.ToNote());
        }
    }

    // The plan for a transaction that is written as lost: its lost file, unless it is written already.
    //
    // A transaction that has an L line is written under the time of that line, and a file of that name under either extension means that it
    // is written already. A staged transaction that is not in memory has no L line: it is lost as of now, and now is another time at each
    // run. So for it a lost file of the transaction under any time and either extension means that it is written already, by a run that was
    // interrupted before its carry was in place, and the time of that file is the time at which the transaction became lost: no second file
    // is written under a second time (the plan's 7.6).
    private Plan PlanLostFile(JournalTransactionId id, DateTime time, bool hasLostLine)
    {
        var name = new JournalLostFileName(id, time);

        // Its files leave the set once the carry is in place, whoever wrote its lost file.
        _forgetLost.Add(id);

        foreach (var listed in _lostListing)
        {
            if (listed.Transaction == id && (!hasLostLine || listed.Time == name.Time))
            {
                _result.LostFilesAlreadyWritten++;
                return default;
            }
        }

        int file = AddFile();

        _lostFiles.Add(new LostFile(file, name));
        _fileByLostTransaction.Add(id, file);

        return new Plan(PlanKind.Lost, isReleased: false);
    }

    private int AddFile()
    {
        _files.Add(new JournalRecordFileWriter(_directory.Directory));
        return _files.Count - 1;
    }

    // The second pass: streams the lines of the input and files each by the plan of its transaction. Nothing is acted on here: a reading that
    // did not finish decides nothing, the lines that it gave included, so the deletions that are released wait for the fourth step.
    private void ReadLines(JournalReader reader, JournalCarryWriter carry)
    {
        var result = _result;

        while (reader.TryReadLine(out var line, out var status))
        {
            result.InputLines++;

            if (line.Transaction.IsDefault)
            {
                // A deletion that an earlier run released and did not finish. While no policy is attached, one that was reported to the backup
                // is a deletion like any other, which is what a detach leaves.
                result.DeletionLines++;

                if (result.HasBackupPolicy && line.Kind is JournalSegmentLineKind.ReportedDeletion)
                {
                    AddToReport(RepoReportCandidateKind.DeletionReported, line.FileGuid);
                    _reportedDeletions.Add((line.FileGuid, line.Run));
                }
                else
                {
                    AddToReport(RepoReportCandidateKind.Deleted, line.FileGuid);
                    SpoolDeletion(line.FileGuid);
                }

                continue;
            }

            // Every transaction of the first pass has its plan, and the reader gives no line of any other. The deletions of a transaction are in force
            // from the time in its status: that of its C line, or of its B line.
            var plan = Plan.FromNote(status.Note);

            switch (plan.Kind)
            {
                case PlanKind.Carry:
                    carry.Write(line);
                    ReportUnfinished(line);
                    break;

                case PlanKind.Rollback:
                    carry.Write(line);
                    ReportUnfinished(line);

                    if (line.Kind is JournalSegmentLineKind.Add)
                        _rollbackFiles.Add((line.Transaction, line.FileGuid));

                    break;

                case PlanKind.Committed:
                    if (line.Kind is JournalSegmentLineKind.Delete)
                        AddDeletion(status.Time, plan.IsReleased, line.FileGuid);
                    else if (line.Kind is JournalSegmentLineKind.Add)
                        AddToReport(RepoReportCandidateKind.Added, line.FileGuid);

                    if (status.WasLost && line.Kind is JournalSegmentLineKind.Delete or JournalSegmentLineKind.Add)
                        _committedAfterLostWithFiles.Add(line.Transaction);

                    break;

                case PlanKind.RolledBackAfterReport:
                    if (line.Kind is JournalSegmentLineKind.Add)
                        AddDeletion(status.Time, plan.IsReleased, line.FileGuid);
                    else if (line.Kind is JournalSegmentLineKind.Delete)
                        AddToReport(RepoReportCandidateKind.Kept, line.FileGuid);

                    break;

                case PlanKind.Lost:
                    // Reported from the lost file that these lines are written to, with the lines of the other lost files (see MapLostFilesAgain).
                    if (line.Kind is JournalSegmentLineKind.Add)
                        AddLine(_fileByLostTransaction[line.Transaction], JournalLine.Add(line.FileGuid));
                    else if (line.Kind is JournalSegmentLineKind.Delete)
                        AddLine(_fileByLostTransaction[line.Transaction], JournalLine.Delete(line.FileGuid));

                    break;

                default:
                    break;
            }
        }
    }

    // A deletion that is in force from the specified time: released, if the cut-off says so, and otherwise filed in the waiting file of its
    // date.
    private void AddDeletion(DateTime time, bool isReleased, Guid fileGuid)
    {
        _result.DeletionLines++;
        AddToReport(RepoReportCandidateKind.Deleted, fileGuid);

        if (isReleased)
        {
            SpoolDeletion(fileGuid);
            return;
        }

        var date = time.Date;

        if (!_waitingByDate.TryGetValue(date, out int index))
        {
            index = _waitingFiles.Count;

            _waitingFiles.Add(new WaitingFile(AddFile(), time));
            _waitingByDate.Add(date, index);
        }

        ref var waiting = ref CollectionsMarshal.AsSpan(_waitingFiles)[index];

        // A waiting file is due as a whole, by the latest commit time in it.
        if (time > waiting.LatestTime)
            waiting.LatestTime = time;

        AddLine(waiting.FileIndex, JournalLine.Delete(fileGuid));
        _result.DeletionsFiled++;
    }

    // Reads the lost files of the late commits of the input as committed transactions: each deletion in them is in force from the time of the
    // C line. A lost file that was read is deleted in the consume step, and the C is copied into the carry for as long as a lost file of
    // its transaction is there, so that one that could not be deleted is not mistaken for a lost transaction again. The lost files of the transactions
    // that have both an L and a C in the input are read in the same way, and their C is carried whatever is found. Returns false if one is there and
    // could not be read.
    private bool ReadLostFilesOfLateCommits(JournalReader reader)
    {
        bool isEveryOneRead = true;

        foreach (var id in _committedAfterLost)
            ReadLostFilesAsCommitted(reader, id, _committedAfterLostWithFiles.Contains(id), ref isEveryOneRead);

        foreach (var id in _lateCommits)
        {
            if (ReadLostFilesAsCommitted(reader, id, hasOwnLines: false, ref isEveryOneRead))
            {
                var plan = Plan.FromNote(reader.Transactions[id].Note);
                plan.CarriesCommit = true;
                reader.SetNote(id, plan.ToNote());
                _result.LateCommitsCarried++;
            }
            else
            {
                // No lost file of it is left, so the line has been acted on and is not carried.
                _lateCommitsSettled.Add(id);
            }
        }

        return isEveryOneRead;
    }

    // The lost files of one committed transaction. Returns whether one is there that the commit answers for.
    //
    // They are read also where the input has lines of the transaction's files. Those need not be all: an instance that had lost the lock can append an L and
    // a C after a run of the owner has consumed the rest, and a line can be damaged that was whole when the lost file was written. The lost file is then all that
    // names a file. Where it only repeats the lines, reporting a file twice and carrying a deletion out twice changes nothing.
    private bool ReadLostFilesAsCommitted(JournalReader reader, JournalTransactionId id, bool hasOwnLines, ref bool isEveryOneRead)
    {
        var status = reader.Transactions[id];
        bool isReleased = Plan.FromNote(status.Note).IsReleased;
        bool isFileLeft = false;

        foreach (var name in _lostListing)
        {
            if (name.Transaction != id)
                continue;

            // One that an earlier run of the session read and could not delete has nothing left to act on.
            if (_lostLeftAfterActing.Contains(name))
            {
                _lostToDelete.Add(name);
                isFileLeft = true;

                continue;
            }

            switch (ReadLostFileAsCommitted(name, status.Time, isReleased))
            {
                case FileReading.Read:
                    _result.LostFilesReadAsCommitted++;
                    _lostToDelete.Add(name);
                    isFileLeft = true;
                    break;

                case FileReading.Left:
                    CountUnreadableLostFile(name);
                    isFileLeft = true;
                    isEveryOneRead = false;
                    break;

                case FileReading.Damaged when hasOwnLines:
                    // The lines of the transaction say what it did. Kept, the lost file would make its files indeterminate again. If one of the lines
                    // was damaged as well, a file that only the lost file still names is never reported.
                    _owner.ReportDamagedLostFile(name, isDeleted: true);
                    CountDamagedLostFile(name);
                    _lostToDelete.Add(name);
                    isFileLeft = true;
                    break;

                case FileReading.Damaged:
                    // No line of a damaged file is acted on as it stands. It stays a lost file, which the commit does not answer for:
                    // a resolution puts each of its well-formed lines to the database, which holds the commit.
                    _owner.ReportDamagedLostFile(name);
                    CountDamagedLostFile(name);
                    break;

                default:
                    break;
            }
        }

        return isFileLeft;
    }

    private FileReading ReadLostFileAsCommitted(JournalLostFileName name, DateTime time, bool isReleased)
    {
        var file = name.GetFile(_directory.LostDirectory);
        var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.LostFileOpening, name.ToString());
            reader.Open(file);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            if (IsGone(ex, file))
                return FileReading.Gone;

            // A file that has to be read and cannot be is left where it is, and is read by the run that can read it. It is not damage: the result
            // counts it and names the first, and nothing is reported.
            _result.NoteUnreadable(JournalDirectory.GetRelativePath(name), ex);
            return FileReading.Left;
        }

        try
        {
            // Known before any line is filed: the reader has been through the whole file.
            if (reader.IsDamaged)
                return FileReading.Damaged;

            Exception? failure;

            while (TryReadLine(reader, out var line, out failure))
            {
                if (line.Kind is JournalLineKind.Delete)
                    AddDeletion(time, isReleased, line.FileGuid);
                else if (line.Kind is JournalLineKind.Add)
                    AddToReport(RepoReportCandidateKind.Added, line.FileGuid);
            }

            // The deletions that were read are those of a committed transaction, whatever becomes of the file: they stay filed. The run that
            // can read the file finds their groups gone.
            if (failure is not null)
            {
                _result.NoteUnreadable(JournalDirectory.GetRelativePath(name), failure);
                return FileReading.Left;
            }
        }
        finally
        {
            reader.Close();
        }

        return FileReading.Read;
    }

    // A file that was listed and has gone, or is on its way out: on Windows a file that was deleted while something else had it open keeps
    // its name until that handle is closed. It is not a file that cannot be read.
    private static bool IsGone(Exception ex, IAbsoluteFilePath file)
    {
        return ex is FileDeletePendingException || (ex is FileNotFoundException && file.ParentDirectory.Exists);
    }

    // The lines that the run itself decides, after the lines that it copied: a U for each transaction that it carries as a rollback and that
    // has none, and the C of each commit that is carried on account of a lost file.
    private void WriteDecisions(JournalReader reader, JournalCarryWriter carry)
    {
        foreach (var (id, status) in reader.Transactions)
        {
            var plan = Plan.FromNote(status.Note);

            if (plan.NeedsRollbackLine)
            {
                carry.Write(JournalSegmentLine.RollingBack(id));
            }
            else if (plan.CarriesCommit)
            {
                carry.Write(JournalSegmentLine.Committed(id, status.Time));

                // The next run acts on the line: it looks for the lost files of the transaction.
                _carryHoldsWork = true;
            }
        }
    }

    // Notes a line of a file that the run writes. The lines are held up to a fixed number and then written out to their files, unflushed.
    private void AddLine(int file, JournalLine line)
    {
        int capacity = _options.CarriedLineBufferSize;
        _pending ??= ArrayPool<PendingLine>.Shared.Rent(capacity);

        if (_pendingCount == capacity)
            WriteLinesOut();

        _pending[_pendingCount] = new PendingLine(file, _pendingCount, line);
        _pendingCount++;
    }

    // Writes the lines that are held to their files: sorted by file, in the order they came for each, and appended with one write for each
    // file that has any.
    private void WriteLinesOut()
    {
        if (_pendingCount is 0)
            return;

        var pending = _pending.AsSpan(0, _pendingCount);
        var scratch = _lineScratch ??= ArrayPool<JournalLine>.Shared.Rent(_options.CarriedLineBufferSize);

        pending.Sort(static (x, y) => x.File != y.File ? x.File.CompareTo(y.File) : x.Sequence.CompareTo(y.Sequence));

        int start = 0;

        while (start < pending.Length)
        {
            int file = pending[start].File;
            int count = 0;

            while (start + count < pending.Length && pending[start + count].File == file)
            {
                scratch[count] = pending[start + count].Line;
                count++;
            }

            _files[file].Append(scratch.AsSpan(0, count));
            start += count;
        }

        _pendingCount = 0;
    }

    // Notes a deletion that is released, for the fourth step. Past a fixed number the deletions that are held are written to a temporary
    // file, unflushed, so that a run after a deletion of a million files holds no more of them than that.
    private void SpoolDeletion(Guid fileGuid)
    {
        int capacity = _options.CarriedLineBufferSize;
        _spool ??= ArrayPool<Guid>.Shared.Rent(capacity);

        if (_spoolCount == capacity)
        {
            var scratch = _lineScratch ??= ArrayPool<JournalLine>.Shared.Rent(capacity);

            for (int i = 0; i < capacity; i++)
                scratch[i] = JournalLine.Delete(_spool[i]);

            _spoolFile ??= new JournalRecordFileWriter(_directory.Directory);
            _spoolFile.Append(scratch.AsSpan(0, capacity));
            _spoolCount = 0;
        }

        _spool[_spoolCount++] = fileGuid;
    }

    // What became of a lost file or a waiting file that the run went to read.
    private enum FileReading
    {
        // Its lines were acted on, and it is deleted in the consume step.
        Read,

        // It is no longer where it was listed.
        Gone,

        // It is still where it was, and it could not be read, or not to its end.
        Left,

        // It holds damage, and no line of it was acted on as it stands.
        Damaged,

        // A check of ownership failed while its lines were being acted on.
        OwnershipLost,
    }

    // What the run does with a transaction of its input, which fits in the number that the reader notes for a transaction (JournalReader.SetNote): the
    // state and the time that it goes with are in the same entry.
    private struct Plan(PlanKind kind, bool isReleased)
    {
        private const int KindMask = 0x7;
        private const int IsReleasedBit = 0x8;
        private const int NeedsRollbackLineBit = 0x10;
        private const int CarriesCommitBit = 0x20;

        public PlanKind Kind = kind;

        // Whether the cut-off releases the deletions of the transaction.
        public bool IsReleased = isReleased;

        // Whether the run writes a U after the lines that it copied.
        public bool NeedsRollbackLine;

        // Whether the run writes the C of the transaction into the carry, for the next run to find its lost files by.
        public bool CarriesCommit;

        public static Plan FromNote(byte note) => new((PlanKind)(note & KindMask), (note & IsReleasedBit) is not 0)
        {
            NeedsRollbackLine = (note & NeedsRollbackLineBit) is not 0,
            CarriesCommit = (note & CarriesCommitBit) is not 0,
        };

        public readonly byte ToNote()
        {
            int note = (int)Kind;

            if (IsReleased)
                note |= IsReleasedBit;

            if (NeedsRollbackLine)
                note |= NeedsRollbackLineBit;

            if (CarriesCommit)
                note |= CarriesCommitBit;

            return (byte)note;
        }
    }

    private readonly record struct LostFile(int FileIndex, JournalLostFileName Name);

    private struct WaitingFile(int fileIndex, DateTime latestTime)
    {
        public int FileIndex = fileIndex;

        public DateTime LatestTime = latestTime;
    }

    private readonly record struct PendingLine(int File, int Sequence, JournalLine Line);
}
