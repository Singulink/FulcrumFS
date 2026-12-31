namespace FulcrumFS;

/// <content>
/// What a run under a backup policy does for its report (the plan's 7.1 and 7.2): the test of the lost files, the note of the staged transactions and the
/// wait for them, before the cut; the feeding of the report from what the run reads; and which files are left out of it. <c>RepoHousekeeping.Seal.cs</c>
/// has the fifth step, in which its lines are committed.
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
    /// Gets the watch of the adds that began after the cut of the run that is inside its steps, or <see langword="null"/> if there is none.
    /// </summary>
    internal JournalAddWatch? AddsSinceCut => _stagedNote?.AddsSinceCut;

    // 3, before the cut, under a policy. Returns how the run ends if it stops here, and null if it goes on.
    //
    // The lost files are tested first, and then what the seal needs. The run cannot report while one of them cannot be read, and if it found that out only after
    // the cut, every run would close one more segment under a carry that is never put in place.
    private async ValueTask<RepoRunStepsOutcome?> PrepareReportAsync()
    {
        if (!TestLostFiles())
            return StopForLostFile();

        StepHook?.Invoke(RepoHousekeepingStep.LostFilesTested, null);

        if (await PrepareSealAsync().ConfigureAwait(false) is { } unprepared)
            return unprepared;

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
    // - Its transaction is committed by the lines of the input, L and C among them, and an interrupted run had written the lost file. The run has
    //   read the lost file as committed, with the lines of the input, and the consume step deletes it.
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

    // Where the group of a file is. It throws if it cannot tell, which ends the run with nothing sealed and nothing consumed (see FindGroupToReport).
    //
    // Read without the file's lock. The run alone moves the group of a file that it is to report, but for one in the retained directory whose deletion an earlier
    // run has reported, which comes up again if that run could not delete what it had consumed, for example. Once every target has the change set, a reclaim
    // moves the group out by one rename, and deletes it. A group that has gone before it is looked for is found in neither directory. One that goes while it is
    // listed can fail the listing, which must not keep the run from sealing: so a listing that fails is made once more, and finds that the group has gone. It
    // goes once and for all, so what fails twice cannot be listed. A deletion of which nothing is left gets no line, which is harmless: every target has it.
    private RepoReportGroup FindReportedGroup(Guid fileGuid)
    {
        RepoGroupPlace place;

        try
        {
            place = ListReportedGroup(fileGuid);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            StepHook?.Invoke(RepoHousekeepingStep.ReportedGroupNotListed, fileGuid.ToString());
            place = ListReportedGroup(fileGuid);
        }

        return place switch
        {
            RepoGroupPlace.None => RepoReportGroup.NotFound,
            RepoGroupPlace.Retained => RepoReportGroup.Retained,
            _ => _reportedGroup.Exists(static file => IsMainFile(file.Name)) ? RepoReportGroup.InFiles : RepoReportGroup.InFilesWithoutMainFile,
        };
    }

    private RepoGroupPlace ListReportedGroup(Guid fileGuid)
    {
        _reportedGroup.Clear();
        return RepoGroups.ListWhereverItIs(_owner.Layout, fileGuid, _reportedGroup);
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
