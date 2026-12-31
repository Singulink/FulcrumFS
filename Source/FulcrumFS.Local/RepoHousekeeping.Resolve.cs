using System.Buffers;

namespace FulcrumFS;

/// <content>
/// The second step of a run, resolve (the plan's 7.1 step 2 and 5.6); the map of unresolved files, with its three jobs: which lost files wait; the
/// tidying of lost files whose files have gone, which the deletion step flags and the consume step deletes; and, under a backup policy, which files
/// the run reports as indeterminate; and the count of the lost files that a run notes for the warning about indeterminate files.
/// </content>
internal sealed partial class RepoHousekeeping
{
    /// <summary>
    /// The most files that a run puts to the resolver in one call, whatever the resolver says it accepts (see
    /// <see cref="IIndeterminateFileResolver.MaxBlockSize"/>): a block is held in memory, with its answers.
    /// </summary>
    internal const int MaxResolverBlockSize = 10_000;

    // The listing that counts the lost files and keeps none of their names.
    private static readonly HashSet<JournalTransactionId> _noTransactions = [];

    // The lost files as the run last listed them, the map of unresolved files that it built from them, and the copy of the set of files that
    // unfinished transactions are adding, which the second step resolves against.
    private readonly List<JournalLostFileName> _lostAll = [];
    private readonly RepoUnresolvedFiles _map = new();
    private readonly Dictionary<Guid, JournalFileStatus> _adding = [];
    private readonly List<string> _groupNames = [];

    // The lost files that are flagged for the consume step to look at: a deletion of a file that they list was carried out, or they are those
    // that the first map of the session found (see FlagEveryLostFileOnce). The flags are kept for the session and not for the run, so that a run
    // which stops between its carry and the end of its consume step loses none: no later run would carry that deletion out again.
    private readonly HashSet<JournalLostFileName> _lostFlagged = [];
    private readonly List<JournalLostFileName> _lostFlaggedNow = [];
    private bool _hasFlaggedEveryLostFile;

    // The lost files that the resolver failed on in this session, which a later run puts to it after the others, so that one lost file that it
    // fails on every time does not keep it from being asked about the rest; and those that were resolved and could not be deleted, of which a
    // later run only tries the deletion again, so that the resolver is not asked about them on every run. Both are kept for the session, as the
    // flags are: a new session resolves such a lost file once more, which is harmless (the plan's 7.6).
    private readonly HashSet<JournalLostFileName> _lostResolverFailed = [];
    private readonly HashSet<JournalLostFileName> _lostResolvedNotDeleted = [];

    // The files of the block that is being filled: a lost file can list a file twice (the plan's 5.3), and puts it to the resolver once in a
    // block.
    private readonly HashSet<Guid> _blockFiles = [];

    // What the time in the name of a lost file is cut down to.
    private static readonly TimeSpan NameTimeResolution = TimeSpan.FromSeconds(1);

    // Whether the run listed the lost files for the map that it builds before its deletions.
    private bool _hasListedLostForMap;

    // The lost files that the run has counted as unreadable or as damaged, so that one that the run reads at more than one step is counted once.
    private readonly HashSet<JournalLostFileName> _lostCountedAsUnreadable = [];
    private readonly HashSet<JournalLostFileName> _lostCountedAsDamaged = [];

    // The last count of the lost files that the run made, the time of it, and the number of changes that the run had made in their directory by
    // then (see LostFileChanges).
    private JournalLostFileCount _lostCount;
    private DateTime _lostCountedAt;
    private bool _hasLostCount;
    private int _lostChangesAtCount;

    // The resolution under way: the temporary file of its answers, the lines that wait to be written to it, the block of files that is put to
    // the resolver with its answers, and what it has come to so far. And, for the step, whether the resolver was asked anything, the size of a
    // block, and the oldest begin of a transaction that a lost file waits on.
    private JournalRecordFileWriter? _answers;
    private JournalLine[]? _answerLines;
    private int _answerLineCount;
    private FileId[]? _block;
    private IndeterminateResolution[]? _blockAnswers;
    private int _blockCount;
    private int _blockSize;
    private ResolutionCounts _counts;
    private bool _hasAskedResolver;
    private long _oldestBlockingBegan = long.MaxValue;

    // What became of a lost file that the second step went to resolve.
    private enum Resolution
    {
        // The end of its resolution was made: the waiting file of its answers is in place, if it had any line, and its deletion was tried.
        Resolved,

        // It had gone.
        Gone,

        // It is left as it is for the next run: it could not be read, the group of a file that it lists could not be looked at, or a late
        // commit was noted for its transaction by the time of the move.
        Left,

        // The resolver failed. The run asks it nothing more.
        ResolverFailed,

        // The session has ended, at a check of ownership or otherwise.
        SessionEnded,
    }

    // What a look at the files that a flagged lost file lists says.
    private enum FlaggedLook
    {
        // The lost file is not there.
        LostFileGone,

        // None of its files is in the files directory without the whole-file delete marker: the lost file is deleted.
        FilesGone,

        // A file of it is still there, or the lost file is damaged, which is never tidied: a line that cannot be read may list a file that is
        // there. It is flagged again when a deletion of one of its files is carried out.
        FilesLeft,

        // The lost file, or the files directory, could not be read. It stays flagged for the next run.
        Unknown,
    }

    // What step 1 of a resolution finds in the files directory for a file that a lost file lists.
    private enum FileLook
    {
        // The group is there with its main file and without the whole-file delete marker: the resolver is asked.
        Ask,

        // The group has the whole-file delete marker, or has no main file: Delete, without a question.
        Deleted,

        // There is no group, and the files directory can be read: the file is dropped.
        Dropped,

        // The group, or the files directory, could not be looked at.
        Unreachable,
    }

    // 2. Resolves the lost files that are old enough and wait for nothing, if the instance has a resolver (the plan's 7.1 step 2 and 5.6). Returns
    //    false if the session has ended, at a check of ownership or otherwise.
    //
    // The directory of the lost files is listed, and a name that is dated ahead of the clock is renamed to the current time. If no lost file is old
    // enough the step ends there, and reads none. Otherwise the set of files that unfinished transactions are adding is copied in one hold of the
    // journal lock, and every lost file is read into the map of unresolved files, outside it. A lost file that is there and cannot be read keeps the
    // step from resolving anything: left out of the map, it could be the one that shows that a file is not safe to ask about. Then each lost file
    // that is due is resolved as a whole or not at all, unless a file that it lists can still come to be referenced.
    //
    // The outcome of a resolution is a waiting file in today's folder, named for its transaction, which the same run finds at its third step.
    private async ValueTask<bool> ResolveAsync()
    {
        var result = _result;

        if (_resolver is null)
            return true;

        if (!ConfirmOwnership())
            return false;

        var now = _time.GetUtcNow().UtcDateTime;

        _lostAll.Clear();
        NoteLostCount(_directory.ListLostFiles(_lostAll), now);

        StepHook?.Invoke(RepoHousekeepingStep.LostListed, null);

        if (!RenameLostFilesDatedAhead(now))
            return false;

        int due = 0;

        foreach (var name in _lostAll)
        {
            if (_journal.IsLateCommitNoted(name.Transaction))
                continue;

            if (IsOldEnough(name, now))
                due++;
            else
                NoteWhenOldEnough(name, now);
        }

        result.LostFilesDue = due;

        if (due is 0)
        {
            result.ResolutionSkipped = ResolutionSkipReason.NothingDue;
            return true;
        }

        // The copy of the set, which is as large as the adds of the transactions that are open now, and is taken only when a lost file is due. The
        // copy and the listing need not be one hold: a lost transaction's files stay in the set until the carry of the run that wrote its lost
        // file is in place, only a run writes or removes a lost file, and runs do not overlap.
        _adding.Clear();
        _journal.CopyFilesTo(_adding);

        if (!MapLostFiles(now))
        {
            result.ResolutionSkipped = ResolutionSkipReason.LostFileUnreadable;
            return true;
        }

        MarkLostFilesThatWaitOnOthers();
        StepHook?.Invoke(RepoHousekeepingStep.LostFilesMapped, null);

        // What is remembered of lost files that have gone since is dropped.
        if (_lostResolverFailed.Count > 0)
            _lostResolverFailed.IntersectWith(_lostAll);

        if (_lostResolvedNotDeleted.Count > 0)
            _lostResolvedNotDeleted.IntersectWith(_lostAll);

        for (int i = 0; i < _map.LostFileCount; i++)
        {
            var lostFile = _map.LostFiles[i];

            if (!lostFile.IsDue)
                continue;

            if (_lostResolvedNotDeleted.Contains(lostFile.Name))
            {
                if (!DeleteResolvedLostFile(i))
                    return false;
            }
            else if (lostFile.IsWaiting)
            {
                result.LostFilesWaiting++;
            }
        }

        // Two passes: the lost files that the resolver failed on in an earlier run of the session come after the others. The first failure of a
        // run ends its asking, so a resolver that is down costs one failed call a run.
        bool hasStopped = false;

        for (int pass = 0; pass < 2 && !hasStopped; pass++)
        {
            bool isSecondTry = pass is 1;

            if (isSecondTry && _lostResolverFailed.Count is 0)
                break;

            for (int i = 0; i < _map.LostFileCount && !hasStopped; i++)
            {
                var lostFile = _map.LostFiles[i];

                if (!lostFile.IsDue || lostFile.IsWaiting || lostFile.IsGone || _lostResolvedNotDeleted.Contains(lostFile.Name) ||
                    _lostResolverFailed.Contains(lostFile.Name) != isSecondTry)
                {
                    continue;
                }

                if (_blockSize is 0 && !await TakeBlockSizeAsync().ConfigureAwait(false))
                {
                    hasStopped = true;
                    break;
                }

                var resolution = await ResolveLostFileAsync(i).ConfigureAwait(false);

                if (resolution is Resolution.SessionEnded)
                    return false;

                if (resolution is Resolution.ResolverFailed)
                {
                    _lostResolverFailed.Add(lostFile.Name);
                    hasStopped = true;
                }
                else if (resolution is Resolution.Resolved or Resolution.Gone)
                {
                    _lostResolverFailed.Remove(lostFile.Name);
                }
            }
        }

        if (_oldestBlockingBegan is not long.MaxValue)
            result.OldestBlockingTransactionAge = _time.GetElapsedTime(_oldestBlockingBegan);

        // Why nothing was resolved, if nothing was. A run that resolved something says none (see RunStepsAsync).
        result.ResolutionSkipped = result.ResolverFailure is not null ? ResolutionSkipReason.ResolverFailed : ResolutionSkipReason.Waiting;

        // What the warning about indeterminate files says of the resolver is what the last run that asked it found.
        if (_hasAskedResolver)
            _owner.Events.NoteResolverOutcome(result.ResolverFailure);

        StepHook?.Invoke(RepoHousekeepingStep.Resolved, null);
        return true;
    }

    // Whether a lost transaction has been lost for at least the longest database commit (the plan's 5.6): one that this session made lost by the
    // monotonic clock, from the reading that the journal keeps, so that a system clock that jumps forward cannot shorten the wait; one that was
    // lost already when the session started by the system clock, from the time in the name of its lost file, which is the time of its L.
    //
    // The time in a name is cut down to the second, so a wait that is counted from a name is one second longer: a transaction that became lost at
    // the end of a second has then still been lost for the whole wait, as a deletion's time gets one second for the same reason (the plan's 7.4).
    private bool IsOldEnough(JournalLostFileName name, DateTime utcNow) => GetTimeUntilOldEnough(name, utcNow) <= TimeSpan.Zero;

    private TimeSpan GetTimeUntilOldEnough(JournalLostFileName name, DateTime utcNow)
    {
        var wait = _journal.LongestDatabaseCommit;

        if (_journal.TryGetLostTimestamp(name.Transaction, out long since))
            return wait - _time.GetElapsedTime(since);

        return wait + NameTimeResolution - (utcNow - name.Time);
    }

    // For the schedule (the plan's 7.7): a lost file that the resolver cannot be asked about yet makes a run due when it becomes old enough. Noted
    // for each such lost file that the second step lists, and for each that the run writes itself, which no listing of this run holds. Without a
    // resolver nothing is noted: lost transactions then make no run due, since nothing will answer.
    private void NoteWhenOldEnough(JournalLostFileName name, DateTime utcNow)
    {
        if (_resolver is null)
            return;

        var remaining = GetTimeUntilOldEnough(name, utcNow);

        if (remaining < TimeSpan.Zero)
            remaining = TimeSpan.Zero;

        if (_result.NextLostFileDueIn is not { } soonest || remaining < soonest)
            _result.NextLostFileDueIn = remaining;
    }

    // Renames each lost file whose name is dated ahead of the clock to the current time, so that a clock that was once wrong cannot hold a lost
    // file for ever (the plan's 5.6). A name that is taken gets the next second. A lost file that cannot be renamed keeps its name for the next
    // run. Returns false if the session has ended.
    //
    // A lost file of a transaction that this session made lost is not renamed: its wait is counted by the monotonic clock, and its name holds
    // the time at which it became lost by a clock that was right then. Renaming it while the clock is wrong would write the wrong time into
    // the name, for a later session to count a shorter wait from. If its name is still ahead in a later session, that session renames it.
    //
    // ACTS BY PATH, inside the journal: a lost file is renamed. Covered by a check that is made before it unless the last confirmation is younger
    // than the recheck interval. No more is needed: a lost file that an instance without the lock renames is still the same lost file, which the
    // owner waits for no longer than it would have.
    private bool RenameLostFilesDatedAhead(DateTime utcNow)
    {
        for (int i = 0; i < _lostAll.Count; i++)
        {
            var name = _lostAll[i];

            if (name.Time <= utcNow || _journal.TryGetLostTimestamp(name.Transaction, out _))
                continue;

            if (!ConfirmOwnershipWhenDue())
                return false;

            var renamed = new JournalLostFileName(name.Transaction, utcNow, name.IsReported);
            JournalLostFileChange change;

            try
            {
                StepHook?.Invoke(RepoHousekeepingStep.LostFileRenamingFromAhead, name.ToString());
                int attempt = 0;

                while ((change = _journal.RenameLostFile(name, renamed)) is JournalLostFileChange.NameTaken && ++attempt < MaxNameAttempts)
                    renamed = new JournalLostFileName(name.Transaction, renamed.Time.AddSeconds(1), name.IsReported);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                change = JournalLostFileChange.Failed;
            }

            if (change is JournalLostFileChange.SessionEnded)
                return false;

            if (change is JournalLostFileChange.Made)
            {
                _lostAll[i] = renamed;
                FollowRenameOfLostFile(name, renamed);
                _result.LostFilesRenamedFromAhead++;
            }
        }

        return true;
    }

    // Reads every lost file of the last listing into the map of unresolved files, with the time of the second step, which marks each for whether it
    // is old enough and due, and marks a due one that lists a file which an unfinished transaction is adding as one that waits. A lost file that has
    // gone is skipped. Returns false if one is there and could not be read, or is damaged while it is not yet old enough: what such a lost file
    // lists is not known, and it could be the one that shows that a file is not safe to ask about.
    private bool MapLostFiles(DateTime utcNow)
    {
        _map.Clear();

        foreach (var name in _lostAll)
        {
            if (MapLostFile(name, name.GetFile(_directory.LostDirectory), utcNow, isOwn: false) is FileReading.Left)
                return false;
        }

        _result.LostFilesMapped = _map.LostFileCount;
        return true;
    }

    // Reads one lost file into the map. With the time of the second step, it marks the lost file for its age, for whether its own transaction has yet to be
    // consumed, on which a due lost file waits, and for the first of the two conditions of the plan's 5.6 under which one waits: a file that it lists is being
    // added by an unfinished transaction, one that is not staged, staged, or lost with no lost file yet. Files that a rollback in progress holds in the set do not make it wait: nothing can
    // reference them. A damaged lost file is used by its well-formed lines, and is reported.
    private FileReading MapLostFile(JournalLostFileName name, IAbsoluteFilePath file, DateTime? utcNow, bool isOwn)
    {
        ThrowIfCanceled();

        var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.LostFileMapping, name.ToString());
            reader.Open(file);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            if (IsGone(ex, file))
                return FileReading.Gone;

            CountUnreadableLostFile(name, ex);
            return FileReading.Left;
        }

        int index = _map.AddLostFile(name);
        bool isDue = false;

        // Each file that a lost file lists is reported as indeterminate once, by the first run that reports, and by the map from then on.
        bool isNewToReport = _report is not null && !name.IsReported;

        if (utcNow is { } now)
        {
            ref var lostFile = ref _map.LostFiles[index];

            lostFile.IsOldEnough = IsOldEnough(name, now);
            lostFile.IsDue = isDue = lostFile.IsOldEnough && !_journal.IsLateCommitNoted(name.Transaction);

            // The session still holds the transaction as lost: a run that was stopped before its carry was in place wrote the lost file, and the lines of the
            // transaction are still in the input. Were the lost file resolved now, the third step of this run would find it gone and write it once more.
            lostFile.IsWaiting = isDue && _journal.IsInMemory(name.Transaction);
        }

        try
        {
            if (reader.IsDamaged && !isOwn)
            {
                _owner.ReportDamagedLostFile(name);
                CountDamagedLostFile(name);
            }

            // The second step, and a lost file that is not old enough yet: its well-formed lines are not all of its lines, so the files that it
            // holds back are not known. Nothing is resolved until it is old enough, when it is resolved by its well-formed lines (the plan's 5.1).
            if (utcNow is not null && !_map.LostFiles[index].IsOldEnough && (reader.IsDamaged || reader.HasTornTail))
                return FileReading.Left;

            Exception? failure;

            while (TryReadLine(reader, out var line, out failure))
            {
                _map.Add(line.FileGuid, index);

                if (isNewToReport)
                    AddToReport(RepoReportCandidateKind.Indeterminate, line.FileGuid);

                if (isDue && _adding.TryGetValue(line.FileGuid, out var status) && status.CanStillBeReferenced)
                {
                    _map.LostFiles[index].IsWaiting = true;

                    if (status.BeganTimestamp < _oldestBlockingBegan)
                        _oldestBlockingBegan = status.BeganTimestamp;
                }
            }

            if (failure is not null)
            {
                CountUnreadableLostFile(name, failure);
                return FileReading.Left;
            }
        }
        finally
        {
            reader.Close();
        }

        // What a run that reports need not test again before its cut (see TestLostFiles), and what its report has the lines of.
        if (utcNow is not null)
            _lostRead.Add(name);
        else if (isNewToReport && !isOwn)
            _lostInReport.Add(name);

        return FileReading.Read;
    }

    // Counts a lost file that the run had to read and could not, once however many of its steps read it, its own temporary file included. It is not
    // damage: the result counts it, and names the first with its failure, and nothing is reported. A caller that has no failure counts a file whose
    // failure the step that read it has noted.
    private void CountUnreadableLostFile(JournalLostFileName name, Exception? error = null)
    {
        if (error is not null)
            _result.NoteUnreadable(JournalDirectory.GetRelativePath(name), error);

        if (_lostCountedAsUnreadable.Add(name))
            _result.UnreadableLostFiles++;
    }

    // Counts a lost file that the run found damaged, once however many of its steps read it.
    private void CountDamagedLostFile(JournalLostFileName name)
    {
        if (_lostCountedAsDamaged.Add(name))
            _result.DamagedLostFiles++;
    }

    // The second of the two conditions under which a due lost file waits (the plan's 5.6): another lost file lists one of its files and is not old
    // enough yet, so that transaction's database commit can still land. A lost file waits on that for no longer than the other takes to grow old
    // enough.
    private void MarkLostFilesThatWaitOnOthers()
    {
        var lostFiles = _map.LostFiles;

        foreach (var fileGuid in _map.Files)
        {
            bool isYoungLister = false;

            foreach (int index in _map.GetListers(fileGuid))
            {
                if (!lostFiles[index].IsOldEnough)
                {
                    isYoungLister = true;
                    break;
                }
            }

            if (!isYoungLister)
                continue;

            foreach (int index in _map.GetListers(fileGuid))
            {
                if (lostFiles[index].IsDue)
                    lostFiles[index].IsWaiting = true;
            }
        }
    }

    // Reads the size of a block that the resolver accepts, once in a run, through the run's own callout: it is code of the application. A size
    // below one, and a getter that throws, are failures of the resolver. Returns false if the resolver failed.
    private async ValueTask<bool> TakeBlockSizeAsync()
    {
        int size;
        _hasAskedResolver = true;

        try
        {
            size = await _run.CallOutAsync(static (resolver, _) => new ValueTask<int>(resolver.MaxBlockSize), _resolver!, _cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsRunCanceled())
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailResolver(ex);
        }

        ThrowIfCanceled();

        if (size < 1)
        {
            return FailResolver(new InvalidOperationException(
                $"The resolver of indeterminate files says that it accepts {size} files at a time. A resolver accepts at least one file in a call."));
        }

        _blockSize = Math.Min(size, MaxResolverBlockSize);
        _block = ArrayPool<FileId>.Shared.Rent(_blockSize);
        _blockAnswers = ArrayPool<IndeterminateResolution>.Shared.Rent(_blockSize);

        return true;
    }

    // Resolves one lost file that is due and waits for nothing, as a whole or not at all, by the four steps of the plan's 5.6: the files that it
    // lists are looked at in the files directory, the rest are put to the resolver in blocks, and the answers are written to a temporary file,
    // which the end of the resolution moves into place as a waiting file together with the deletion of the lost file. Whatever stops it before the
    // end deletes the temporary file and leaves the lost file untouched.
    private async ValueTask<Resolution> ResolveLostFileAsync(int index)
    {
        var name = _map.LostFiles[index].Name;

        _counts = default;
        _answers = new JournalRecordFileWriter(_directory.Directory);

        // A run that stops on the way deletes the temporary file as it deletes the others that it wrote (see AbandonTemporaryFiles).
        var reading = await ReadAndAskAsync(name).ConfigureAwait(false);
        var resolution = reading is Resolution.Resolved ? EndResolution(index, name) : reading;

        DiscardAnswers();
        ClearBlock();

        return resolution;
    }

    // Deletes the temporary file of the answers of a resolution that did not end, if the instance is still the owner, as a run that stops
    // deletes the temporary files that it wrote. One that was moved into place has been let go already.
    //
    // ACTS BY PATH: the run's own temporary file, under a name that is never used twice, is deleted. No check is made for it beyond the look at
    // whether the lock is held: such a file is read by nobody, whoever owns the repository.
    private void DiscardAnswers()
    {
        if (_answers is { } answers && _owner.IsLockHeld && !_session.IsEnded)
            answers.DeleteTemporaryFile();

        _answers = null;
        _answerLineCount = 0;
    }

    // Steps 1 to 3 of a resolution: reads the lost file, looks at the group of each file that it lists, and puts the files that are there to the
    // resolver, block by block. The lines of the answers go to the temporary file as they come.
    private async ValueTask<Resolution> ReadAndAskAsync(JournalLostFileName name)
    {
        var result = _result;
        var file = name.GetFile(_directory.LostDirectory);
        var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.LostFileResolving, name.ToString());
            reader.Open(file);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            if (IsGone(ex, file))
                return Resolution.Gone;

            CountUnreadableLostFile(name, ex);
            result.LostFilesNotResolved++;

            return Resolution.Left;
        }

        try
        {
            while (true)
            {
                JournalLine line;

                try
                {
                    if (!reader.TryRead(out line))
                        break;
                }
                catch (Exception ex) when (IsFileSystemFailure(ex))
                {
                    CountUnreadableLostFile(name, ex);
                    result.LostFilesNotResolved++;

                    return Resolution.Left;
                }

                ThrowIfCanceled();

                switch (LookAtFile(line.FileGuid))
                {
                    case FileLook.Dropped:
                        _counts.Dropped++;
                        break;

                    case FileLook.Deleted:
                        AddAnswerLine(JournalLine.Delete(line.FileGuid));
                        _counts.Unasked++;
                        break;

                    case FileLook.Unreachable:
                        result.LostFilesNotResolved++;
                        return Resolution.Left;

                    default:
                        // A file that the block holds already is asked about once, and gets one line.
                        if (!_blockFiles.Add(line.FileGuid))
                            break;

                        _block![_blockCount++] = new FileId(line.FileGuid);

                        if (_blockCount == _blockSize && !await AskAsync().ConfigureAwait(false))
                            return Resolution.ResolverFailed;

                        break;
                }
            }

            if (_blockCount > 0 && !await AskAsync().ConfigureAwait(false))
                return Resolution.ResolverFailed;
        }
        finally
        {
            reader.Close();
        }

        return Resolution.Resolved;
    }

    // Step 1 of a resolution for one file (the plan's 5.6). A group that has the whole-file delete marker, or has no main file, counts as Delete
    // without a question; the second can only come from an add that never returned to its caller, since an add moves the main file in first. A
    // file whose group is not in the files directory, while that directory can be read, is dropped. Every line that the reader gives names the
    // GUID of a file ID: one that does not is not a well-formed line.
    private FileLook LookAtFile(Guid fileGuid)
    {
        RepoGroupState state;
        _groupNames.Clear();

        try
        {
            state = _owner.Groups.List(fileGuid, _groupNames);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return FileLook.Unreachable;
        }

        return state switch
        {
            RepoGroupState.PendingDeletion => FileLook.Deleted,

            // A volume that has stopped answering gives no group for any file.
            RepoGroupState.NotFound => _owner.Layout.FilesDirectory.Exists ? FileLook.Dropped : FileLook.Unreachable,
            _ => HasMainFile(_groupNames) ? FileLook.Ask : FileLook.Deleted,
        };
    }

    // The main file of a group is named $main with the file's extension.
    private static bool HasMainFile(List<string> names)
    {
        foreach (string name in names)
        {
            if (IsMainFile(name))
                return true;
        }

        return false;
    }

    private static bool IsMainFile(string name)
    {
        const string main = FileRepoPaths.MainFileName;
        return name.StartsWith(main, StringComparison.Ordinal) && (name.Length == main.Length || name[main.Length] is '.');
    }

    // Step 2 for one block: puts the files of the block to the resolver through the run's own callout, with every answer set to Unspecified first,
    // and writes a D line for each Delete, and under a backup policy a K line for each Keep, which a run reports. Returns false if the resolver
    // failed: it threw, or left an answer unspecified, or gave one that is no answer. A cancellation of the run that it passes on is the run's.
    private async ValueTask<bool> AskAsync()
    {
        int count = _blockCount;
        var files = _block.AsMemory(0, count);
        var answers = _blockAnswers.AsMemory(0, count);

        answers.Span.Clear();
        _hasAskedResolver = true;

        try
        {
            await _run.CallOutAsync(
                static (call, cancellationToken) => call.Resolver.ResolveAsync(call.Files, call.Answers, cancellationToken),
                (Resolver: _resolver!, Files: (ReadOnlyMemory<FileId>)files, Answers: answers),
                _cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsRunCanceled())
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailResolver(ex);
        }

        // A dispose can be made from inside the resolver, which returns at once and cancels the run: the run sees it here.
        ThrowIfCanceled();

        var answered = answers.Span;

        for (int i = 0; i < count; i++)
        {
            switch (answered[i])
            {
                case IndeterminateResolution.Keep:
                    if (_result.HasBackupPolicy)
                        AddAnswerLine(JournalLine.Keep(_block![i].Guid));

                    _counts.Kept++;
                    break;

                case IndeterminateResolution.Delete:
                    AddAnswerLine(JournalLine.Delete(_block![i].Guid));
                    _counts.Deleted++;
                    break;

                default:
                    string what = answered[i] is IndeterminateResolution.Unspecified ? "unspecified" : $"at {(int)answered[i]}, which is no answer";

                    return FailResolver(new InvalidOperationException(
                        $"The resolver of indeterminate files left the answer for the file '{_block![i]}' {what}. It answers Keep or Delete for every " +
                        "file of a block. Nothing of the lost file was resolved."));
            }
        }

        ClearBlock();
        return true;
    }

    // Step 4 of a resolution: the temporary file of the answers is flushed, and in one hold of the journal lock that first checks that no late
    // commit is noted for the transaction, it is moved into today's folder of the waiting files as {time}.{tx}.del, with the current time, and the
    // lost file is deleted. Without a line to write, as when every answer was Keep and there is no policy, the lost file is simply deleted. A name that
    // is taken gets the next second. If a late commit is noted, nothing is written and the commit stands.
    //
    // ACTS BY PATH, inside the journal: the waiting file is moved into place, its day folder created if it is missing, and the lost file deleted.
    // Covered by a check that is made here unless the last confirmation is younger than the recheck interval: the resolver can have taken long.
    // The day folder is created, and the directory of the waiting files flushed, before the hold, and the folder is flushed after it.
    private Resolution EndResolution(int index, JournalLostFileName name)
    {
        var result = _result;
        var answers = _answers!;

        WriteAnswerLinesOut();

        IAbsoluteFilePath? source = null;

        if (answers.IsCreated)
        {
            answers.Flush();
            source = answers.TemporaryFile;
        }

        if (!ConfirmOwnershipWhenDue())
            return Resolution.SessionEnded;

        StepHook?.Invoke(RepoHousekeepingStep.ResolutionMoving, name.ToString());

        var waiting = JournalWaitingFileName.ForTransaction(_time.GetUtcNow().UtcDateTime, name.Transaction);
        bool forgetLostTimestamp = !HasOtherLostFile(index);
        IAbsoluteDirectoryPath? folder = null;
        JournalResolutionEnd end;
        int attempt = 0;

        while (true)
        {
            if (source is not null)
                folder = GetOrCreateDayFolder(waiting.Time.Date);

            end = _journal.EndResolution(name, source, waiting, forgetLostTimestamp);

            if (end.Change is not JournalLostFileChange.NameTaken || ++attempt >= MaxNameAttempts)
                break;

            waiting = waiting.WithTime(waiting.Time.AddSeconds(1));
        }

        switch (end.Change)
        {
            case JournalLostFileChange.Made:
                // The temporary file is the waiting file now, or there never was one.
                _answers = null;

                if (folder is not null)
                    DurableIO.FlushDirectory(folder);

                _map.LostFiles[index].IsGone = true;

                result.LostFilesResolved++;
                result.FilesResolvedKept += _counts.Kept;
                result.FilesResolvedDeleted += _counts.Deleted;
                result.FilesDeletedUnasked += _counts.Unasked;
                result.FilesDropped += _counts.Dropped;

                if (!end.IsLostFileDeleted)
                {
                    result.ResolvedLostFilesNotDeleted++;
                    _lostResolvedNotDeleted.Add(name);
                }

                return Resolution.Resolved;

            case JournalLostFileChange.LateCommitNoted:
                result.ResolutionsCrossedByLateCommit++;
                return Resolution.Left;

            case JournalLostFileChange.SessionEnded:
                return Resolution.SessionEnded;

            case JournalLostFileChange.NameTaken:
                throw new IOException($"Every name that was tried for the waiting file of the resolution of the lost file '{name}' is taken, up to '{waiting}'.");

            default:
                end.Move.ThrowIfFailed();
                throw new IOException($"The waiting file of the resolution of the lost file '{name}' could not be moved into place ({end.Move.Status}).");
        }
    }

    // Tries again to delete a lost file that an earlier run of the session resolved and could not delete. The waiting file of its answers is in
    // place, so the resolver is not asked again. Returns false if the session has ended.
    //
    // ACTS BY PATH, inside the journal: a lost file is deleted. Covered by a check that is made here unless the last confirmation is younger than
    // the recheck interval. A lost file that was resolved is of no further use to any owner.
    private bool DeleteResolvedLostFile(int index)
    {
        var name = _map.LostFiles[index].Name;

        if (!ConfirmOwnershipWhenDue())
            return false;

        JournalLostFileChange change;

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.ResolvedLostFileDeleting, name.ToString());
            change = _journal.DeleteLostFile(name, forgetLostTimestamp: !HasOtherLostFile(index));
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            change = JournalLostFileChange.Failed;
        }

        if (change is JournalLostFileChange.SessionEnded)
            return false;

        if (change is JournalLostFileChange.Made)
        {
            _map.LostFiles[index].IsGone = true;
            _lostResolvedNotDeleted.Remove(name);
        }
        else
        {
            _result.ResolvedLostFilesNotDeleted++;
        }

        return true;
    }

    // Whether another lost file of the same transaction is in the map and not gone: the monotonic reading of when the transaction became lost is
    // kept for it.
    private bool HasOtherLostFile(int index)
    {
        var lostFiles = _map.LostFiles;
        var transaction = lostFiles[index].Name.Transaction;

        // Only a transaction that this session made lost has a reading to keep, so the look through the map is made for those alone.
        if (!_journal.TryGetLostTimestamp(transaction, out _))
            return false;

        for (int i = 0; i < lostFiles.Length; i++)
        {
            if (i != index && !lostFiles[i].IsGone && lostFiles[i].Name.Transaction == transaction)
                return true;
        }

        return false;
    }

    private bool FailResolver(Exception failure)
    {
        _result.ResolverFailure = failure;
        return false;
    }

    // A cancellation that the resolver passes on is the run's if the run has been cancelled: by its caller, or through its entry.
    private bool IsRunCanceled()
    {
        return _cancellationToken.IsCancellationRequested || _callerToken.IsCancellationRequested || _run.CancellationToken.IsCancellationRequested;
    }

    // Notes a line of the answers. The lines are held up to a fixed number and then written out to the temporary file, unflushed.
    private void AddAnswerLine(JournalLine line)
    {
        int capacity = _options.CarriedLineBufferSize;
        _answerLines ??= ArrayPool<JournalLine>.Shared.Rent(capacity);

        if (_answerLineCount == capacity)
            WriteAnswerLinesOut();

        _answerLines[_answerLineCount++] = line;
    }

    private void WriteAnswerLinesOut()
    {
        if (_answerLineCount is 0)
            return;

        _answers!.Append(_answerLines.AsSpan(0, _answerLineCount));
        _answerLineCount = 0;
    }

    // Lets the files of the block go, so that the pool's array holds none of them.
    private void ClearBlock()
    {
        if (_block is { } block)
            Array.Clear(block, 0, _blockCount);

        _blockCount = 0;
        _blockFiles.Clear();
    }

    // 3.6. Builds the map of unresolved files again, if the run has deletions to carry out or reports (the plan's 7.1 step 3.6): from the directory of the lost
    //      files, which the second step may have changed since, and from the lost files that the reading wrote, which are in their temporary files
    //      and are not in place yet. A deletion that the fourth step carries out then flags the lost files that list its file. A lost file that
    //      cannot be read is left out, and is not flagged. A run that neither reports nor has a deletion to carry out reads no lost file here.
    //
    // A run that reports needs the map whole, since it keeps each file indeterminate that a lost file lists, and needs the lines of the lost files that
    // no run has reported. It leaves out those that list nothing (see ListsNothing), and returns false if any other is there and cannot be read.
    // Without a policy this always returns true.
    private bool MapLostFilesAgain()
    {
        _map.Clear();

        bool isReporting = _report is not null;

        if (!isReporting && !HasDeletionsToCarryOut())
            return true;

        _lostAll.Clear();
        NoteLostCount(_directory.ListLostFiles(_lostAll), _utcNow);
        _hasListedLostForMap = true;

        // The lost files of late commits that the run read as committed are deleted in its consume step, and list nothing that is unresolved.
        foreach (var name in _lostAll)
        {
            if (_lostToDelete.Contains(name) || (isReporting && ListsNothing(name)))
                continue;

            if (MapLostFile(name, name.GetFile(_directory.LostDirectory), null, isOwn: false) is FileReading.Left && isReporting)
                return false;
        }

        FlagEveryLostFileOnce();

        foreach (var lost in _lostFiles)
        {
            if (!MapOwnLostFile(lost) && isReporting)
                return false;
        }

        _result.LostFilesMapped = _map.LostFileCount;
        StepHook?.Invoke(RepoHousekeepingStep.UnresolvedFilesMapped, null);

        return true;
    }

    // The first map of a session flags every lost file that it holds, once: the flag of a lost file is kept in memory, so the flags of a run
    // that was interrupted before its consume step, or of another process, are gone with it, and no later run carries those deletions out again.
    // Without this a lost file whose files have all gone could stay for ever in a repository that has no resolver. It costs one look at each
    // lost file and each file that it lists, once in a session, by a run that has deletions to carry out.
    private void FlagEveryLostFileOnce()
    {
        if (_hasFlaggedEveryLostFile)
            return;

        _hasFlaggedEveryLostFile = true;

        foreach (ref readonly var lostFile in _map.LostFiles)
        {
            if (_lostFlagged.Add(lostFile.Name))
                _result.LostFilesFlagged++;
        }
    }

    // Reads a lost file that the run is writing into the map: the lines that it has written out to the temporary file, and those that it still
    // holds. Nothing is written out for this, so the run creates nothing in the journal directory here that it would not have created anyway. Returns
    // false if what was written out could not be read.
    private bool MapOwnLostFile(LostFile lost)
    {
        var writer = _files[lost.FileIndex];
        int index = -1;

        if (writer.IsCreated)
        {
            if (MapLostFile(lost.Name, writer.TemporaryFile, null, isOwn: true) is not FileReading.Read)
                return false;

            index = _map.LostFileCount - 1;
        }

        foreach (var pending in _pending.AsSpan(0, _pendingCount))
        {
            if (pending.File != lost.FileIndex)
                continue;

            if (index < 0)
                index = _map.AddLostFile(lost.Name);

            _map.Add(pending.Line.FileGuid, index);
            AddToReport(RepoReportCandidateKind.Indeterminate, pending.Line.FileGuid);
        }

        // A transaction that wrote no line that counts has no lost file.
        if (_report is not null && index >= 0)
            _lostInReport.Add(lost.Name);

        return true;
    }

    // Whether the fourth step has a deletion to carry out: a released deletion of the input or a P line of the carry, or a day folder that can
    // hold a waiting file that is due, which the step opens.
    private bool HasDeletionsToCarryOut()
    {
        if (_spoolCount > 0 || _spoolFile is not null)
            return true;

        foreach (var day in _days)
        {
            if (_cutOff.CanHoldDueRecord(day))
                return true;
        }

        return false;
    }

    // The deletion step has carried out the deletion of a file: the lost files in the map that list it are flagged, for the consume step to delete
    // once none of their files is left (the plan's 5.6). A deletion that left the file readable, or of which nothing could be found out, flags
    // nothing. A file that went by a rollback is noticed only when its lost file is resolved.
    private void FlagLostFiles(RepoDeletionOutcome outcome, Guid fileGuid)
    {
        if (_map.FileCount is 0)
            return;

        if (outcome is RepoDeletionOutcome.Removed or RepoDeletionOutcome.RemovedFromRetained or RepoDeletionOutcome.NotFound
            or RepoDeletionOutcome.Stuck or RepoDeletionOutcome.RetainedNotDestroyed or RepoDeletionOutcome.Retained)
        {
            var lostFiles = _map.LostFiles;

            foreach (int index in _map.GetListers(fileGuid))
            {
                if (_lostFlagged.Add(lostFiles[index].Name))
                    _result.LostFilesFlagged++;
            }
        }
    }

    // 6.6, last. Deletes each flagged lost file whose files have all gone: none of the files that it lists is still in the files directory without
    // the whole-file delete marker, which is at most as many looks as the lost file has lines. A lost file is never rewritten to drop single lines.
    // Returns false if the session has ended.
    //
    // A flag is taken off once the look has an answer: the lost file is deleted or has gone, or a file of it is still there, in which case the
    // deletion of that file flags it again. One whose look or deletion failed stays flagged for the next run of the session.
    //
    // ACTS BY PATH, inside the journal: a lost file is deleted. What covers it is the second check of the consume step, which this follows, with the
    // checks on the way for a long step: a lost file whose files have gone is gone for any owner, since a file ID is never used twice.
    private bool DeleteFlaggedLostFiles()
    {
        if (_lostFlagged.Count is 0)
            return true;

        var result = _result;

        _lostFlaggedNow.Clear();
        _lostFlaggedNow.AddRange(_lostFlagged);

        foreach (var name in _lostFlaggedNow)
        {
            if (!ConfirmOwnershipWhenDue())
                return false;

            var look = LookAtFlaggedLostFile(name);

            if (look is FlaggedLook.Unknown)
                continue;

            if (look is not FlaggedLook.FilesGone)
            {
                _lostFlagged.Remove(name);
                continue;
            }

            JournalLostFileChange change;

            try
            {
                StepHook?.Invoke(RepoHousekeepingStep.FlaggedLostFileDeleting, name.ToString());

                change = _journal.DeleteLostFile(name, forgetLostTimestamp: !MayHaveOtherLostFile(name));
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                change = JournalLostFileChange.Failed;
            }

            if (change is JournalLostFileChange.SessionEnded)
                return false;

            if (change is JournalLostFileChange.Made)
            {
                _lostFlagged.Remove(name);
                result.FlaggedLostFilesDeleted++;
            }
        }

        return true;
    }

    // Whether another lost file of the same transaction may be left, for which the monotonic reading of when this session made the transaction
    // lost is kept. A run that did not list the lost files for its map does not know, and keeps the reading: it goes with the session.
    private bool MayHaveOtherLostFile(JournalLostFileName name)
    {
        if (!_journal.TryGetLostTimestamp(name.Transaction, out _))
            return false;

        if (!_hasListedLostForMap)
            return true;

        foreach (var other in _lostAll)
        {
            if (other.Transaction == name.Transaction && other != name)
                return true;
        }

        foreach (var lost in _lostFiles)
        {
            if (lost.Name.Transaction == name.Transaction && lost.Name != name)
                return true;
        }

        return false;
    }

    // Whether none of the files that a flagged lost file lists is still in the files directory without the whole-file delete marker.
    private FlaggedLook LookAtFlaggedLostFile(JournalLostFileName name)
    {
        var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);
        var file = name.GetFile(_directory.LostDirectory);

        try
        {
            reader.Open(file);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return IsGone(ex, file) ? FlaggedLook.LostFileGone : FlaggedLook.Unknown;
        }

        try
        {
            // A line that cannot be read may list a file that is still there, and the lost file is the only record of it.
            if (reader.IsDamaged)
                return FlaggedLook.FilesLeft;

            bool isNotFound = false;

            while (reader.TryRead(out var line))
            {
                switch (_owner.Groups.GetState(line.FileGuid))
                {
                    case RepoGroupState.Live:
                        return FlaggedLook.FilesLeft;

                    case RepoGroupState.NotFound:
                        // The group of a file that an unfinished transaction is adding may not be there yet (the plan's 5.3).
                        if (_journal.TryGetFileStatus(line.FileGuid, out var status) && status.CanStillBeReferenced)
                            return FlaggedLook.FilesLeft;

                        isNotFound = true;
                        break;
                }
            }

            if (reader.IsDamaged)
                return FlaggedLook.FilesLeft;

            // A volume that has stopped answering gives no group for any file.
            return !isNotFound || _owner.Layout.FilesDirectory.Exists ? FlaggedLook.FilesGone : FlaggedLook.Unknown;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return FlaggedLook.Unknown;
        }
        finally
        {
            reader.Close();
        }
    }

    // Notes a count of the lost files that a listing of their directory gave, and the time it was made at.
    private void NoteLostCount(JournalLostFileCount count, DateTime utcNow)
    {
        _lostCount = count;
        _lostCountedAt = utcNow;
        _hasLostCount = true;
        _lostChangesAtCount = LostFileChanges;
    }

    // The number of changes that the run has made in the directory of the lost files so far, as its result counts them.
    private int LostFileChanges
    {
        get {
            var result = _result;
            return result.LostFilesRenamedFromAhead + result.LostFilesResolved + result.LostFilesWritten + result.LostFilesDeleted + result.FlaggedLostFilesDeleted;
        }
    }

    // Notes the run's count of the lost files for the warning about indeterminate files, inside its steps (the plan's 5.6): the last count that it
    // made, if it has changed nothing in their directory since; and if it has, a count made now, by a run that made its steps. A run that neither
    // listed the directory nor changed what is in it notes nothing, and the instance's last count stands. It never throws.
    private void NoteLostFileCount()
    {
        var result = _result;

        if (result is null || _session is null)
            return;

        if (LostFileChanges != _lostChangesAtCount)
        {
            // The directory is listed again by any run whose session goes on, also by one that did not make all its steps: a listing reads only.
            if (_session.IsEnded)
                return;

            try
            {
                var now = _time.GetUtcNow().UtcDateTime;
                NoteLostCount(_directory.ListLostFiles(_lostAll, _noTransactions), now);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                return;
            }
        }
        else if (!_hasLostCount)
        {
            return;
        }

        result.HasCountedLostFiles = true;
        result.LostFileCount = _lostCount.Count;
        result.OldestLostFileAge = _lostCount.GetOldestAge(_lostCountedAt);

        _owner.Events.NoteLostFiles(result.LostFileCount, result.OldestLostFileAge);
    }

    // Ends what the resolution and the map hold for the run.
    private void EndResolutionWork()
    {
        _lostAll.ClearAndTrim();
        _map.ClearAndTrim();
        _adding.ClearAndTrim();
        _groupNames.ClearAndTrim();
        _blockFiles.ClearAndTrim();

        if (_answerLines is { } lines)
        {
            _answerLines = null;
            ArrayPool<JournalLine>.Shared.Return(lines);
        }

        if (_block is { } block)
        {
            _block = null;
            ArrayPool<FileId>.Shared.Return(block, clearArray: true);
        }

        if (_blockAnswers is { } answers)
        {
            _blockAnswers = null;
            ArrayPool<IndeterminateResolution>.Shared.Return(answers);
        }

        _answers = null;
        _answerLineCount = 0;
        _blockCount = 0;
        _blockSize = 0;
        _counts = default;
        _hasAskedResolver = false;
        _oldestBlockingBegan = long.MaxValue;
        _lostCount = default;
        _lostCountedAt = default;
        _hasLostCount = false;
        _lostChangesAtCount = 0;
        _lostFlaggedNow.ClearAndTrim();
        _hasListedLostForMap = false;
        _lostCountedAsUnreadable.ClearAndTrim();
        _lostCountedAsDamaged.ClearAndTrim();

        // These are kept for the session.
        _lostFlagged.TrimAfterPeak();
        _lostResolverFailed.TrimAfterPeak();
        _lostResolvedNotDeleted.TrimAfterPeak();
    }

    // What a resolution has come to so far: the answers of the resolver, and the files that it decided without a question.
    private struct ResolutionCounts
    {
        public int Kept;
        public int Deleted;
        public int Unasked;
        public int Dropped;
    }
}
