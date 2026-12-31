namespace FulcrumFS;

/// <content>
/// The seal of a run under a backup policy (the plan's 7.1 step 5 and 9.2): what a run makes sure of for it before its cut, the commit of the report as a
/// change set, the number that it gets, and what the run hands over to the work on the targets.
/// </content>
/// <remarks>
/// <para>
/// <b>The writes of a seal,</b> in their order:</para>
/// <list type="number">
/// <item>The change set is written to <c>backup/changes/{run}.{random}.tmp</c>, with every line of the report, and flushed.</item>
/// <item>Ownership is confirmed. The file is renamed to <c>{run}.changes</c>, by a move that replaces nothing, and the directory is flushed. From here on the
/// change set is committed, and nothing takes it back.</item>
/// <item>Ownership is confirmed again, and <c>backup/seq</c> is replaced: written to its temporary file, flushed, renamed, and the directory flushed. While
/// something holds the file, this is tried again for the access wait.</item>
/// </list>
/// <para>
/// <b>What would stop every seal is found before the cut</b> (see <c>PrepareSealAsync</c>): a last number that cannot be read, or that nothing comes after, and
/// a group that the run before could not list. A run that found it only after its cut would leave one more segment that nothing consumes, and so would every run
/// after it.</para>
/// <para>
/// <b>A seal that fails before the change set is committed</b> ends the run as <see cref="RepoRunStepsOutcome.NotSealed"/>, or as a loss of ownership if a
/// check says so, with nothing consumed. The next run reports the same. If the change set is there all the same, because the flush of its directory failed, that
/// is once more and under a new number, which is harmless: the number and the ID of the last change set are read from the repository again, where that one is
/// found.</para>
/// <para>
/// <b>A <c>backup/seq</c> that cannot be replaced does not undo the seal.</b> The change set is committed, and the first seal of a session goes by the change
/// sets that are there as well as by that file. So the run goes on and consumes what it reported, and each later run of the session tries to write the file
/// again. Were the run to stop there, every run would commit the whole report once more for as long as something holds the file.</para>
/// <para>
/// <b>The times of a change set</b> are recorded as validated if the look at the clock says so that the seal makes when it begins to write it (see
/// <c>GetRunTimes</c>). A reference time source is not waited for, and one that cannot be reached fails nothing: the times are recorded as not validated then.
/// Every run under a policy also looks when it starts, only to have the source asked ahead of its seal (see <see cref="RepoOwner.LookAtTime"/>).</para>
/// <para>
/// <b>A run that has nothing to report seals nothing</b> and goes on with its consume step, unless it starts the base of a target: a base begins at a change
/// set, even at one that has no line.</para>
/// </remarks>
internal sealed partial class RepoHousekeeping
{
    private const string WrittenByNewerVersion = "A newer version of FulcrumFS wrote the file. Keep it, and open the repository with that version.";

    private static readonly TimeSpan SealRetryDelay = TimeSpan.FromMilliseconds(20);

    // What the targets that have no chain answered before the run entered its steps, and those of them whose base this run starts.
    private IReadOnlyList<BackupTargetHighestRun> _highestRuns = [];
    private readonly List<string> _basesStarted = [];

    // The last change set that the repository sealed, or null if it has none, and the content of backup/seq, which names an earlier one while the file could
    // not be replaced. Both are of the session that the run is in and are read when a run of it needs them for the first time, and again after a seal of which
    // it is not known whether its change set is there.
    //
    // Whatever deletes a change set, as the reclaim does, must leave it while backup/seq names a lower number on disk, for which it asks
    // RepoBackupTargets.IsSequenceFileUpTo: only the cursors would name its number then.
    private bool _isLastSealedKnown;
    private ChangeSetReference? _lastSealed;
    private BackupSequenceFile? _sequenceFile;

    // Whether the temporary change sets that interrupted seals left have been deleted: once in a session, and again after a seal that failed.
    private bool _areTemporaryChangeSetsDeleted;

    // The file whose group kept the last run of the session that reported from sealing, because it could not be listed.
    private Guid? _groupNotListed;

    // The temporary file of the change set, until it is moved into place.
    private IAbsoluteFilePath? _changeSetFile;

    // Under a policy, the files whose group the deletion step left stuck and whose deletion no run had reported, and those of them whose D line the change set
    // of this run has.
    private readonly HashSet<Guid> _stuckUnreported = [];
    private readonly List<Guid> _stuckReported = [];

    // Under a policy, the deletions of the Q lines whose group is in the retained directory.
    private readonly List<ReportedDeletion> _reportedRetained = [];

    private TimeSpan SealFileWait => _options.SealFileWait ?? _owner.AccessWait;

    // Whether a run under a policy has something to report that is not in the journal: a touch that names a variant, or a target whose base it starts.
    //
    // A touch of a file that the report would leave out is no reason to cut: it stays, and a transaction that is open for long would make every run cut. The
    // transaction appends a line when it goes on, for which the next run cuts.
    private bool HasSomethingElseToReport()
    {
        return _basesStarted.Count > 0 || _touches.Exists(touch => touch.VariantId is not null && !IsBeingAddedUnreported(touch.FileGuid));
    }

    private bool IsBeingAddedUnreported(Guid fileGuid)
    {
        return _journal.TryGetFileStatus(fileGuid, out var status) && !status.IsReported && status.Phase is not JournalFilePhase.Lost;
    }

    // 3, before the cut, under a policy: makes sure of what the seal needs and what would otherwise stop it only after the cut. Returns how the run ends if it
    // stops here, and null if it goes on. A run whose session has sealed does no I/O here.
    //
    // ACTS BY PATH: temporary change sets are deleted, by the check that precedes the third step or the one that follows a wait.
    private async ValueTask<RepoRunStepsOutcome?> PrepareSealAsync()
    {
        // Which groups a report asks for is only known once the input has been read. The one that failed is remembered, so that no run after the first cuts
        // for as long as it cannot be listed.
        if (_groupNotListed is { } fileGuid)
        {
            try
            {
                FindReportedGroup(fileGuid);
                _groupNotListed = null;
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                // A volume that went away fails the look as well.
                return ConfirmOwnership()
                    ? StopAsNotSealed(NotSealedReason.GroupUnreadable, CreateGroupNotListedException(fileGuid, ex))
                    : StopForLostOwnership(ex);
            }
        }

        return await LookForLastSealedAsync(deletesTemporaryFiles: true).ConfigureAwait(false);
    }

    // Has the session know the last change set (see GetLastSealed). Something can hold one of the files for a moment, or a pass can be replacing one, so a look
    // that fails is made again for as long as the wait allows. Returns how the run ends if the last change set cannot be found out or nothing can come after it,
    // and null if it is known.
    private async ValueTask<RepoRunStepsOutcome?> LookForLastSealedAsync(bool deletesTemporaryFiles)
    {
        var retry = RetryTimer.Start(SealFileWait, SealRetryDelay);

        while (true)
        {
            try
            {
                if (deletesTemporaryFiles && !_areTemporaryChangeSetsDeleted)
                {
                    DeleteTemporaryChangeSets(_owner.Layout.Backup);
                    _areTemporaryChangeSetsDeleted = true;
                }

                if (GetLastSealed()?.Run is not BackupText.MaxRun)
                    return null;

                // Read again by the next run, since the file that names it can be taken away. Known, it would be written to backup/seq, and stay.
                ForgetLastSealed();

                return StopAsNotSealed(NotSealedReason.NumbersExhausted, new InvalidOperationException(
                    $"No change set can be sealed any more, because the last one has the highest number there is, {BackupText.MaxRun}. Runs do not come to it " +
                    $"by themselves: look for a file in '{_owner.Layout.Backup.Directory.PathDisplay}' that names it and that the repository did not write."));
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                return StopAsNotSealed(NotSealedReason.LastChangeSetUnreadable, ex);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                bool triesAgain = await retry.TryWaitAsync(_cancellationToken).ConfigureAwait(false);

                if (!ConfirmOwnership())
                    return StopForLostOwnership(ex);

                if (!triesAgain)
                {
                    return StopAsNotSealed(NotSealedReason.LastChangeSetUnreadable, new IOException(
                        $"No change set is sealed, because the last one could not be made sure of: {ex.Message} The next run tries again. If it goes " +
                        $"on, look for what keeps the files in '{_owner.Layout.Backup.Directory.PathDisplay}' from being read or flushed, such as a backup program, a " +
                        "virus scanner or missing permissions.",
                        ex));
                }
            }
        }
    }

    private RepoRunStepsOutcome StopAsNotSealed(NotSealedReason reason, Exception error)
    {
        (_result.NotSealed, _result.Error) = (reason, error);
        return RepoRunStepsOutcome.NotSealed;
    }

    private RepoRunStepsOutcome StopForLostOwnership(Exception error)
    {
        _result.Error = error;
        return GetEndedOutcome(_session, _result);
    }

    // Where the group of a file is, for the report. A failure is remembered for the runs that follow, and names the file.
    private RepoReportGroup FindGroupToReport(Guid fileGuid)
    {
        try
        {
            return FindReportedGroup(fileGuid);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            _groupNotListed = fileGuid;
            throw CreateGroupNotListedException(fileGuid, ex);
        }
    }

    private IOException CreateGroupNotListedException(Guid fileGuid, Exception ex)
    {
        return new IOException(
            $"No change set is sealed until the group of file ID '{fileGuid}' can be listed. Its directory is " +
            $"'{_owner.Layout.GetGroupDirectory(fileGuid).PathDisplay}', or '{_owner.Layout.GetRetainedGroupDirectory(fileGuid).PathDisplay}' once the file is " +
            $"deleted: {ex.Message}",
            ex);
    }

    // 5. Completes the report, now that everything has been read and the map of unresolved files is whole, and seals it. Returns how the run ends if it stops
    //    here, and null if it goes on.
    //
    // The lost files that it reported are renamed by the consume step, and are noted for that only here, once the lines are committed. They are all those
    // whose lines the report was given, also where a file of one was left out: that file is reported with the transaction that is adding it.
    private async ValueTask<RepoRunStepsOutcome?> CommitReportAsync()
    {
        try
        {
            var report = _report!;

            report.Complete(_map, FindGroupToReport);
            StepHook?.Invoke(RepoHousekeepingStep.ReportCompleted, null);

            bool hasLine = report.TryRead(out var line);

            if ((hasLine || _basesStarted.Count > 0) && !await SealAsync(report, hasLine, line).ConfigureAwait(false))
                return GetEndedOutcome(_session, _result);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex) || ex is InvalidDataException or NotSupportedException)
        {
            _result.Error = ex;

            // A name that is taken means that another instance has sealed that number, and a volume that went away fails every write.
            if (!ConfirmOwnership())
                return GetEndedOutcome(_session, _result);

            _result.NotSealed = _groupNotListed is null ? NotSealedReason.ChangeSetNotCommitted : NotSealedReason.GroupUnreadable;
            return RepoRunStepsOutcome.NotSealed;
        }

        _lostReported.AddRange(_lostInReport);
        return null;
    }

    // How a run ends that cannot report, because a lost file could not be read: the map of unresolved files would not be whole. It has consumed nothing, and no
    // waiting file has been opened yet, so the first file that could not be read is that lost file.
    private RepoRunStepsOutcome StopForLostFile()
    {
        _result.Error = _result.FirstUnreadableFileError;
        _result.NotSealed = NotSealedReason.LostFileUnreadable;

        return RepoRunStepsOutcome.NotSealed;
    }

    // Writes the report as the next change set and commits it. Returns false if a check of ownership failed.
    //
    // ACTS BY PATH: a temporary file is created in the directory of the change sets under a name that is never used twice, moved into place, and backup/seq
    // replaced. Each of the two moves has a check of its own right before it. The first arbitrates by itself as well: it fails if another instance has sealed
    // the number.
    private async ValueTask<bool> SealAsync(RepoReport report, bool hasLine, ChangeSetLine line)
    {
        var backup = _owner.Layout.Backup;

        // Known since before the cut (see PrepareSealAsync).
        var previous = _lastSealed;
        var changeSet = new ChangeSetReference(GetNextRunNumber(previous), Guid.NewGuid());
        var sequenceFile = _sequenceFile;

        // A run that gives up deletes its own, if it can.
        _areTemporaryChangeSetsDeleted = false;
        EnsureDirectories(backup, hasSealedBefore: previous is not null);

        var temporaryFile = _changeSetFile = backup.GetNewTemporaryChangeSetFile(changeSet.Run);
        StepHook?.Invoke(RepoHousekeepingStep.ChangeSetWriting, temporaryFile.Name);

        using (var stream = temporaryFile.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0))
        using (var writer = new ChangeSetWriter(stream, new ChangeSetHeader(changeSet, previous, GetRunTimes())))
        {
            for (; hasLine; hasLine = report.TryRead(out line))
            {
                writer.Write(line);

                if (line.Kind is ChangeSetLineKind.Deleted && _stuckUnreported.Remove(line.FileGuid))
                    _stuckReported.Add(line.FileGuid);
            }

            writer.Complete();
            StepHook?.Invoke(RepoHousekeepingStep.ChangeSetWritten, null);

            // Flushed before the move, so that a power loss cannot leave a change set that is not whole. It takes the renames of the groups that the
            // fourth step made with it.
            DurableIO.FlushFile(stream);
        }

        StepHook?.Invoke(RepoHousekeepingStep.ChangeSetFlushed, null);

        if (!ConfirmOwnership())
            return false;

        // Until the directory has been flushed nobody knows whether the change set is there, and one that is there under this number is not this run's.
        ForgetLastSealed();
        temporaryFile.TryMoveToExclusive(backup.GetChangeSetFile(changeSet.Run)).ThrowIfFailed();
        _changeSetFile = null;

        // Before the flush, which can fail with the change set in place: the next seal goes above it all the same, and a base that is under way must not take
        // the number for one that is still to come. The note is in memory only. A power loss that takes the change set, which the flush would have kept, takes the
        // note as well, and the next session goes by what it finds.
        _owner.BackupTargets.NoteSealed(changeSet);

        StepHook?.Invoke(RepoHousekeepingStep.ChangeSetMoved, null);
        DurableIO.FlushDirectory(backup.ChangesDirectory);

        // The seal is made, whatever becomes of backup/seq.
        (_isLastSealedKnown, _lastSealed, _sequenceFile) = (true, changeSet, sequenceFile);
        _areTemporaryChangeSetsDeleted = true;

        StepHook?.Invoke(RepoHousekeepingStep.ChangeSetCommitted, null);

        // A cancellation is not looked at between the two, so that it does not leave the file behind the change set.
        if (!await WriteSequenceFileAsync(SealFileWait).ConfigureAwait(false))
            return false;

        _result.Sealed = changeSet;

        StepHook?.Invoke(RepoHousekeepingStep.ReportCommitted, null);
        return true;
    }

    // Has backup/seq name the last change set of the session, unless it does already. A failure to replace the file is tried again for as long as the wait
    // allows, and is then left to the next run (see the remarks). Returns false if a check of ownership failed.
    //
    // ACTS BY PATH: the temporary file of backup/seq, whose path is the same for every instance, is written, and renamed over it. Each of the two has a check of
    // its own right before it, at each try.
    private async ValueTask<bool> WriteSequenceFileAsync(TimeSpan wait)
    {
        if (!_isLastSealedKnown || _lastSealed is not { } last || _sequenceFile?.Last == last)
            return true;

        var file = _owner.Layout.Backup.SequenceFile;
        var content = _sequenceFile is { } known ? known with { Last = last } : new BackupSequenceFile(last);
        var retry = RetryTimer.Start(wait, SealRetryDelay);

        do
        {
            if (!_session.ConfirmOwnership())
                return false;

            try
            {
                BackupKeyFile.WriteTemporary(file, content.GetContent());
                StepHook?.Invoke(RepoHousekeepingStep.SequenceFileReady, null);

                if (!_session.ConfirmOwnership())
                    return false;

                BackupKeyFile.MoveIntoPlace(file, () => StepHook?.Invoke(RepoHousekeepingStep.SequenceFileMoved, null));

                _sequenceFile = content;
                _owner.BackupTargets.NoteSequenceFile(last.Run);

                return true;
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
            }
        }
        while (await retry.TryWaitAsync(_cancellationToken).ConfigureAwait(false));

        return true;
    }

    // Tries once more to write a backup/seq that an earlier run of the session could not, or that an interrupted seal left behind, in a run that has sealed
    // nothing itself: a change set that every target has can be gone one day, and then only that file says which number was the last. Returns false if a check of
    // ownership failed.
    private ValueTask<bool> CatchUpSequenceFileAsync()
    {
        return _result.HasBackupPolicy && _result.Sealed is null ? WriteSequenceFileAsync(TimeSpan.Zero) : new(true);
    }

    // One more than the last number, and above every number that a target holds which answered (the plan's 9.2). Numbers can have gaps. No answer is above
    // RepoBackupTargets.MaxHighestRun.
    private long GetNextRunNumber(ChangeSetReference? last)
    {
        long highest = last?.Run ?? 0;

        foreach (var answer in _highestRuns)
            highest = Math.Max(highest, answer.HighestRun);

        return highest + 1;
    }

    // The three times come from one reading of the system clock, less what the monotonic clock has measured since the note and since the cut, so that a clock
    // that is stepped during the run cannot put them out of order. That reading is the look which says whether the clock is validated, and no other is taken: a
    // clock that is set right before or after it is not the clock that was validated. So the three are validated together or not at all.
    //
    // The look waits for nothing and never throws, and what it says at this moment is recorded. The policy is read once, so that the kind of clock and the
    // offset it may be off by are of one policy: the one that is in force now. A change of the policy waits for the run, so it is also that of the run's start.
    private BackupRunTimes GetRunTimes()
    {
        var note = _stagedNote!;
        var time = _owner.LookAtTime(_owner.BackupPolicy!);

        return new BackupRunTimes(GetTimeOf(note.NotedTimestamp), GetTimeOf(note.CutTimestamp), time.UtcNow, time.ValidatedBy);

        DateTime GetTimeOf(long timestamp) => time.UtcNow - _time.GetElapsedTime(timestamp, time.Timestamp);
    }

    // The last change set that the repository sealed, or null if it has sealed none.
    //
    // The first time in a session it is the one with the highest number among those that backup/seq, the change sets that are there, and the cursors and base
    // files of the targets name: a run that was stopped inside its seal leaves backup/seq behind the change sets, and a change set can have been applied and
    // reclaimed since. Each names a change set by its number and its ID. After that it is what the session itself has sealed.
    //
    // A pass can be replacing a cursor here only if a run of the session has completed before, and this one looks again because a seal failed since. The cursor
    // can then look missing, which hides nothing: a pass goes no further than what the session has sealed, which backup/seq or a change set names.
    //
    // What cannot be read stops the seal, since a number that is in use must not be given out: a failure as it came, and damage or a newer format with what can
    // be done about it.
    private ChangeSetReference? GetLastSealed()
    {
        if (_isLastSealedKnown)
            return _lastSealed;

        var backup = _owner.Layout.Backup;
        var sequenceFile = ReadSequenceFile(backup);
        var last = sequenceFile?.Last;

        foreach (var target in _owner.BackupPolicy!.Targets)
        {
            var position = BackupTargetPosition.Read(backup, target);

            // One that holds damage stops its target, whose status says so, and must not keep the repository from sealing for the others.
            if (position.Problem is IOException problem)
                throw problem;

            last = GetLater(GetLater(last, position.Cursor?.AsOf), position.Base?.Run);
        }

        long newestPresent = 0;

        if (backup.ChangesDirectory.Exists)
        {
            foreach (var file in backup.ChangesDirectory.GetChildFiles())
            {
                if (BackupRunFileName.TryParse(file.Name, out var name) && name.Kind is BackupRunFileKind.ChangeSet)
                    newestPresent = Math.Max(newestPresent, name.Run);
            }
        }

        if (newestPresent > (last?.Run ?? 0))
        {
            last = ReadReference(backup.GetChangeSetFile(newestPresent));

            // The run that sealed it may have been stopped before the flush of the directory, or the flush have failed. From here on the change set is named by
            // what lasts, as backup/seq, the next change set and the cursors of the targets, so it has to last as well.
            DurableIO.FlushDirectory(backup.ChangesDirectory);
        }

        // A volume that has stopped answering looks like a repository that has none of these files, and would give a number that is in use.
        if (!backup.PolicyFile.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The last change set could not be looked for: '{backup.Directory.PathDisplay}', the repository's backup directory, cannot be read.");
        }

        (_isLastSealedKnown, _lastSealed, _sequenceFile) = (true, last, sequenceFile);
        _owner.BackupTargets.NoteSequenceFile(sequenceFile?.Last.Run ?? 0);

        return last;

        static ChangeSetReference? GetLater(ChangeSetReference? a, ChangeSetReference? b) => (b?.Run ?? 0) > (a?.Run ?? 0) ? b : a;
    }

    private void ForgetLastSealed() => (_isLastSealedKnown, _lastSealed, _sequenceFile) = (false, null, null);

    private static BackupSequenceFile? ReadSequenceFile(BackupDirectory backup)
    {
        byte[] content;

        try
        {
            content = BackupKeyFile.Read(backup.SequenceFile);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        var result = BackupSequenceFile.Parse(content);

        if (result.File is { } file)
            return file;

        string path = backup.SequenceFile.PathDisplay;
        string message = $"No change set is sealed, because the number of the last one cannot be read from '{path}': {result.Problem}";

        if (result.Status is BackupFileReadStatus.NotSupported)
            throw new NotSupportedException($"{message} {WrittenByNewerVersion}");

        throw new InvalidDataException(
            $"{message} Restore the file from a copy or delete it. Without it, the next run takes the number from the change sets and from the files of the " +
            "targets in the backup directory, and writes the file again.");
    }

    // The number and the ID in the header of a change set.
    private static ChangeSetReference ReadReference(IAbsoluteFilePath file)
    {
        using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);

        try
        {
            using var reader = ChangeSetReader.Open(stream);
            return reader.Header.Reference;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            string message = $"No change set is sealed, because the last one cannot be read from '{file.PathDisplay}': {ex.Message}";

            if (ex is NotSupportedException)
                throw new NotSupportedException($"{message} {WrittenByNewerVersion}", ex);

            throw new InvalidDataException(
                $"{message} Restore the file from a copy. If there is none, delete it and give every target a new chain of backups: a target may lack changes " +
                "that only this file held.",
                ex);
        }
    }

    // An attach creates the directories of the change sets and of the targets' files. One can be missing because something outside the library removed it, as
    // a copy of the repository that leaves out empty directories does. Had it held a change set that a target lacks, the target would find by the next one that
    // its chain is not as of the one before. Without the other no base of a target could be started. It held how far each target is, which nothing else on disk
    // says. An instance that knows it goes on with its chains, and the passes write the files again; without one every target gets a new chain. Either way the
    // loss is reported as damage, unless the repository has never sealed and there was nothing to lose.
    private void EnsureDirectories(BackupDirectory backup, bool hasSealedBefore)
    {
        bool hasTargetsDirectory = backup.TargetsDirectory.Exists;

        if ((backup.ChangesDirectory.Exists && hasTargetsDirectory) || !backup.Directory.Exists)
            return;

        backup.ChangesDirectory.Create();
        backup.TargetsDirectory.Create();
        DurableIO.FlushDirectory(backup.Directory);

        if (!hasTargetsDirectory && hasSealedBefore)
            _owner.EnqueueMissingTargetsDirectory(areChainsKept: _owner.BackupTargets.KnowsAnyChain);
    }

    // ACTS BY PATH: what an interrupted seal left under a temporary name is deleted. The check that covers it is the one that precedes the step. Nothing reads
    // such a file, whoever owns the repository, so one that cannot be deleted is left for the next session.
    private static void DeleteTemporaryChangeSets(BackupDirectory backup)
    {
        if (!backup.ChangesDirectory.Exists)
            return;

        foreach (var file in backup.ChangesDirectory.GetChildFiles().ToList())
        {
            if (!BackupDirectory.IsTemporaryChangeSetName(file.Name))
                continue;

            try
            {
                file.TryDelete();
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
            }
        }
    }

    // Writes the deletions whose group is stuck and that no earlier run had reported into the carry, once the change set is committed: as a Q line with the
    // number of this run where the change set has the D line, so that no Q line ever says of a deletion that was not reported that it was. Any other is a P
    // line, which the next run reports.
    private void CarryStuckDeletions()
    {
        foreach (var fileGuid in _stuckReported)
            _carry!.Write(JournalSegmentLine.ReportedDeletion(fileGuid, _result.Sealed!.Value.Run));

        foreach (var fileGuid in _stuckUnreported)
            _carry!.Write(JournalSegmentLine.ReleasedDeletion(fileGuid));

        _carriedDeletions += _stuckReported.Count + _stuckUnreported.Count;
    }

    // 8. Hands over to the work on the targets, as the last thing that the run does inside its entry, once its steps have all been made. It waits for no target.
    //
    // A run that sealed nothing does so only if there is something to do on a target, for which it has to know the last change set. If that cannot be found out
    // the backups stand still, and the run says so although it had nothing to report. Returns how the run ends.
    private async ValueTask<RepoRunStepsOutcome> StartTargetWorkAsync()
    {
        // A run that made no cut has not read the carry, which is the one that the run before it wrote.
        if (_result.HasCut)
            _owner.BackupTargets.NoteReportedRetained([.. _reportedRetained]);

        if (_result.Sealed is null)
        {
            if (!_owner.BackupTargets.IsWorkDue)
                return RepoRunStepsOutcome.Completed;

            if (await LookForLastSealedAsync(deletesTemporaryFiles: false).ConfigureAwait(false) is { } stopped)
                return stopped;
        }

        if ((_result.Sealed ?? _lastSealed) is { } newest)
            _owner.StartTargetWork(_run, newest, _basesStarted);

        return RepoRunStepsOutcome.Completed;
    }

    private void EndSeal()
    {
        _highestRuns = [];
        _basesStarted.Clear();
        _changeSetFile = null;

        _stuckUnreported.ClearAndTrim();
        _stuckReported.ClearAndTrim();
        _reportedRetained.ClearAndTrim();
    }
}
