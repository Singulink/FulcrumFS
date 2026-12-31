namespace FulcrumFS;

/// <content>
/// What a run under a backup policy does for its report (the plan's 7.1 and 7.2): the test of the lost files, the note of the staged transactions and the
/// wait for them, before the cut; the feeding of the report from what the run reads; which files are left out of it; and the fifth step, in which its lines
/// are committed.
/// </content>
/// <remarks>
/// <para>
/// <b>What feeds the report,</b> each at the place where the run reads it:</para>
/// <list type="table">
/// <listheader><term>What the run reads</term><description>What it is to the report</description></listheader>
/// <item><term>A committed transaction of the input, and a lost file of a late commit</term><description>An <c>A</c> is an add, a <c>D</c> a deletion.
/// </description></item>
/// <item><term>A transaction that was rolled back after a report (<c>B</c>)</term><description>An <c>A</c> is a deletion, a <c>D</c> a file that is kept.
/// </description></item>
/// <item><term>The carry</term><description>A <c>P</c> is a deletion, a <c>Q</c> a deletion that is reported already.</description></item>
/// <item><term>A waiting file</term><description>A <c>D</c> is a deletion, a <c>K</c> a file that is kept.</description></item>
/// <item><term>A transaction that was staged at the cut, which marked it</term><description>Each file is indeterminate.</description></item>
/// <item><term>Any other transaction that was unfinished at the cut</term><description>Each file that it adds is left out.</description></item>
/// <item><term>A lost file under the extension <c>.lost</c>, one that this run writes included</term><description>Each file is indeterminate. A lost file under
/// either extension enters the map of unresolved files, but for those that list nothing (see <c>ListsNothing</c>).</description></item>
/// <item><term>A touch that names a variant</term><description>The variant changed.</description></item>
/// </list>
/// <para>
/// <b>Which files are left out</b> is decided by the cut, and once: the files that a transaction which no run has reported was adding then, from the input,
/// and those whose add began after it, from the watch that the cut started. The deletion step, the report and the seventh step go by the same answer
/// (<c>IsLeftOut</c>), whatever the transaction has done since: such a file keeps its group and its touches, and a deletion of it is carried.</para>
/// </remarks>
internal sealed partial class RepoHousekeeping
{
    // How a run ends that cannot report, or whose report was not committed. It has consumed nothing.
    //
    // SEAM (the plan's 7.1 and 7.8, slice P6): this is NotSealed, which counts as a run that made its steps as well.
    private const RepoRunStepsOutcome NotReported = RepoRunStepsOutcome.BackupNotConfigured;

    // The note of the staged transactions, and the report, of a run that reports. Null in every other run.
    private JournalStagedNote? _stagedNote;
    private RepoReport? _report;

    // The files that the report leaves out, as far as the run has met them: see IsLeftOut for the rest.
    private readonly HashSet<Guid> _leftOut = [];

    // The lost files that the second step has read, and those under the extension .lost whose lines the report has.
    private readonly HashSet<JournalLostFileName> _lostRead = [];
    private readonly List<JournalLostFileName> _lostInReport = [];

    private readonly List<RepoGroupFile> _reportedGroup = [];

    /// <summary>
    /// Gets or sets what takes the report of a run under a backup policy, in its fifth step: it reads every line, writes and commits the change set of the
    /// run, and returns whether it was committed. The note gives the times of the reading, <c>read-from</c> and <c>read-to</c>.
    /// </summary>
    /// <remarks>
    /// SEAM (the plan's 7.1 step 5 and 9.2, slice P6): nothing writes a change set yet, so this is <see langword="null"/> in all production use, and a run
    /// under a policy stops before its cut. A test sets it, in an instance that has backup services. If it answers <see langword="false"/> or throws, the
    /// run ends there and has consumed nothing.
    /// </remarks>
    internal Func<RepoReport, JournalStagedNote, bool>? ReportCommitter { get; set; }

    // Whether something takes the report of a run. A run must not consume input whose report nobody keeps, so without this it makes no cut.
    private bool CanReport => _owner.BackupServices is not null && ReportCommitter is not null;

    // 3, before the cut, under a policy. Returns how the run ends if it stops here, and null if it goes on.
    //
    // The lost files are tested first. The run cannot report while one of them cannot be read, and if it found that out only after the cut, every run would
    // close one more segment under a carry that is never put in place.
    private async ValueTask<RepoRunStepsOutcome?> PrepareReportAsync()
    {
        if (!TestLostFiles())
            return NotReported;

        StepHook?.Invoke(RepoHousekeepingStep.LostFilesTested, null);
        ThrowIfCanceled();

        // There is no note only if the session has ended. The cut takes a null note for a run without a policy, so it never gets this one.
        if (_journal.TryNoteStaged() is not { } note)
        {
            ThrowIfCanceled();
            return GetEndedOutcome(_session, _result);
        }

        _stagedNote = note;
        await _journal.WaitForStagedAsync(note, _cancellationToken).ConfigureAwait(false);

        StepHook?.Invoke(RepoHousekeepingStep.StagedAwaited, null);

        // The wait can have taken seconds, and what follows acts by path.
        return ConfirmOwnership() ? null : GetEndedOutcome(_session, _result);
    }

    // Whether every lost file under either extension can be read that the second step has not read already. One that has gone since the listing is no lost
    // file, and damage is not a failure to read: a damaged lost file is reported by its well-formed lines. One that was acted on and could not be deleted is
    // not needed, and is not opened: what keeps it from being deleted may keep it from being read.
    private bool TestLostFiles()
    {
        _lostAll.Clear();
        NoteLostCount(_directory.ListLostFiles(_lostAll), _utcNow);

        foreach (var name in _lostAll)
        {
            if (_lostRead.Contains(name) || _lostResolvedNotDeleted.Contains(name) || _lostLeftAfterActing.Contains(name))
                continue;

            ThrowIfCanceled();

            var file = name.GetFile(_directory.LostDirectory);
            var reader = _recordReader ??= new JournalRecordLineReader(_options.RecordBufferSize);

            try
            {
                StepHook?.Invoke(RepoHousekeepingStep.LostFileTesting, name.ToString());

                // This goes through the whole file.
                reader.Open(file);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                if (IsGone(ex, file))
                    continue;

                CountUnreadableLostFile(name, ex);
                return false;
            }
            finally
            {
                reader.Close();
            }
        }

        return true;
    }

    // Whether a lost file in the directory lists nothing that is unresolved, in a run that reports:
    //
    // - Its transaction is committed by the lines of the input, L and C among them, and an interrupted run had written the lost file. The input reports the
    //   transaction by its outcome, and the next run finds the lost file by the C in the carry and removes it.
    // - It was resolved, by this run or an earlier one of the session, and could not be deleted. Its answers are in a waiting file that a run reports, and
    //   nothing resolves it a second time in this session. Were it counted, each file that was kept would be reported as indeterminate, the waiting file
    //   with the answers consumed, and nothing would ever correct that. After a restart nobody remembers that it was resolved: it is then a lost file like
    //   any other, which is reported and resolved again.
    //
    // A lost file of a late commit that the run read as committed lists nothing either (see _lostToDelete). One that is damaged does: it stays a lost file.
    private bool ListsNothing(JournalLostFileName name)
    {
        return _lostResolvedNotDeleted.Contains(name) ||
            (_reader!.Transactions.TryGetValue(name.Transaction, out var status) && status is { State: JournalReadState.Committed, WasLost: true });
    }

    // After the listing of the journal directory, which removes the temporary files that it finds: the report writes such files.
    private void BeginReport()
    {
        if (_result.HasBackupPolicy)
            _report = new RepoReport(_directory.Directory, _options.Report, _cancellationToken);
    }

    private void AddToReport(RepoReportCandidateKind kind, Guid fileGuid) => _report?.Add(RepoReportCandidate.ForFile(kind, fileGuid));

    // The touches that name a variant. A touch of a file whose add began after the cut is of a file that nothing in the input names: it is left out here.
    // The touch was written after the add, and the add noted before that, so the watch has the file by the time the touch is listed.
    private void ReportTouches()
    {
        if (_report is not { } report)
            return;

        foreach (var touch in _touches)
        {
            if (IsLeftOut(touch.FileGuid))
                LeaveOutOfReport(touch.FileGuid);

            if (touch.VariantId is { } variantId)
                report.Add(RepoReportCandidate.ForVariant(touch.FileGuid, variantId));
        }
    }

    // A line of a transaction that is carried as it is. One that the cut marked is reported as indeterminate. No run has reported any other: the files that it
    // is adding are left out, and its deletions say nothing yet.
    private void ReportUnfinished(in JournalSegmentLine line)
    {
        if (_report is null || line.Kind is not (JournalSegmentLineKind.Add or JournalSegmentLineKind.Delete))
            return;

        if (_stagedNote!.Reported.Contains(line.Transaction))
            AddToReport(RepoReportCandidateKind.Indeterminate, line.FileGuid);
        else if (line.Kind is JournalSegmentLineKind.Add)
            LeaveOutOfReport(line.FileGuid);
    }

    // Whether the run leaves a file out of its report, by the cut: a transaction that no run had reported was adding it then, or has added it since. Always
    // false in a run that does not report. Until the input has been read it knows of the second kind alone.
    private bool IsLeftOut(Guid fileGuid) => _leftOut.Contains(fileGuid) || _stagedNote?.AddsSinceCut?.Contains(fileGuid) is true;

    private void LeaveOutOfReport(Guid fileGuid)
    {
        if (_report is not null && _leftOut.Add(fileGuid))
            AddToReport(RepoReportCandidateKind.BeingAdded, fileGuid);
    }

    // 5. Completes the report, now that everything has been read and the map of unresolved files is whole, and hands it over. Returns false if its lines were
    //    not committed.
    //
    // The lost files that it reported are renamed by the consume step, and are noted for that only here, once the lines are committed. They are all those
    // whose lines the report was given, also where a file of one was left out: that file is reported with the transaction that is adding it.
    private bool CommitReport()
    {
        var report = _report!;

        report.Complete(_map, FindReportedGroup);
        StepHook?.Invoke(RepoHousekeepingStep.ReportCompleted, null);

        if (!ReportCommitter!(report, _stagedNote!))
            return false;

        _lostReported.AddRange(_lostInReport);
        StepHook?.Invoke(RepoHousekeepingStep.ReportCommitted, null);

        return true;
    }

    // Where the group of a file is. Read without the file's lock: the groups of the files that are asked about are moved by this run alone. It throws if it
    // cannot tell, which ends the run as a failure with nothing consumed.
    private RepoReportGroup FindReportedGroup(Guid fileGuid)
    {
        _reportedGroup.Clear();

        return RepoGroups.ListWhereverItIs(_owner.Layout, fileGuid, _reportedGroup) switch
        {
            RepoGroupPlace.None => RepoReportGroup.NotFound,
            RepoGroupPlace.Retained => RepoReportGroup.Retained,
            _ => _reportedGroup.Exists(static file => IsMainFile(file.Name)) ? RepoReportGroup.InFiles : RepoReportGroup.InFilesWithoutMainFile,
        };
    }

    private void EndReport()
    {
        _report?.Dispose();
        _report = null;

        if (_stagedNote?.AddsSinceCut is { } addsSinceCut)
            _journal.StopWatchingAdds(addsSinceCut);

        _stagedNote = null;

        _leftOut.ClearAndTrim();
        _lostRead.ClearAndTrim();
        _lostInReport.ClearAndTrim();
        _reportedGroup.ClearAndTrim();
    }
}
