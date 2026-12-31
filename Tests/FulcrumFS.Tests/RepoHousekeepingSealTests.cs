using FulcrumFS.Backup;
using FulcrumFS.Journal;
using FulcrumFS.Utilities;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The seal of a run under a backup policy (the plan's 7.1 step 5, 7.3, 7.6 and 9.2): the change set as it is written, the decision to seal, the number that it
// gets, what becomes of the deletions that it reported, and what an interruption or a failure of each of its writes leaves. What the report says is in
// RepoHousekeepingReportTests, and what the seal brings about on the targets in RepoHousekeepingTargetsTests.
[PrefixTestClass]
public sealed class RepoHousekeepingSealTests
{
    // Where the highest number of a repository stands, for the first seal of a session.
    public enum Source
    {
        SequenceFile,
        ChangeSet,
        Cursor,
        BaseFile,
    }

    // The change set

    [TestMethod]
    public async Task ChangeSet_HoldsTheReport_WithItsNumberTheOneBeforeItAndTheTimesOfTheRun_AndIsNamedInTheSequenceFile()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var start = h.UtcNow;
        var deleted = h.CreateFiles(3);
        var committed = await h.CommittedAsync(adds: 3, deleted);

        changeSets.InSequenceFile.ShouldBeNull();

        h.At(RepoHousekeepingStep.StagedAwaited, () => h.Time.Advance(5 * Second));
        h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => h.Time.Advance(7 * Second));
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        var (header, lines) = changeSets.All.ShouldHaveSingleItem();

        (header.Reference, header.Previous).ShouldBe((result.Sealed.ShouldNotBeNull(), null));
        header.Reference.Run.ShouldBe(1);
        (header.Times.ReadFrom, header.Times.ReadTo, header.Times.SealedAt).ShouldBe((start, start + (5 * Second), start + (12 * Second)));
        header.Times.ValidatedBy.ShouldBe(BackupTimeValidation.SystemClock);
        changeSets.InSequenceFile.ShouldBe(header.Reference);

        // Every line, in the order of a change set.
        ChangeSetLine[] expected = [.. committed.Added.Select(ChangeSetLine.Added), .. deleted.Select(ChangeSetLine.Deleted)];
        lines.ShouldBe(expected.Order());

        // As text, for what the reader does not say.
        string text = File.ReadAllText(h.Layout.Backup.GetChangeSetFile(1).PathExport);
        text.ShouldContain("\nprevious none\n");
        text.ShouldContain("\ntime-validated yes system-clock\n");

        // The next one names it.
        await h.CommittedAsync(adds: 1);
        var next = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (next.Sealed.ShouldNotBeNull().Run, changeSets.LastHeader.Previous).ShouldBe((2, header.Reference));
        changeSets.ShouldMakeOneRow();
        SealedChangeSets.FileNames(h).ShouldBe(["0000000001.changes", "0000000002.changes"]);
    }

    [TestMethod]
    [DataRow(-3)]
    [DataRow(3)]
    public async Task ChangeSet_HasItsTimesInOrder_WhenTheClockIsSteppedDuringTheRun(int hours)
    {
        await using var h = await CreateUnderPolicyAsync();
        await h.CommittedAsync(adds: 1);

        h.At(RepoHousekeepingStep.Cut, () =>
        {
            h.Time.Advance(4 * Second);
            h.Time.UtcNow += TimeSpan.FromHours(hours);
        });

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        // They come from the reading at the seal, and are as far apart as the monotonic clock says.
        var times = new SealedChangeSets(h).LastHeader.Times;
        (times.ReadFrom, times.ReadTo, times.SealedAt).ShouldBe((h.UtcNow - (4 * Second), h.UtcNow - (4 * Second), h.UtcNow));
    }

    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public async Task Seal_FlushesTheChangeSetBeforeItsMove_AndItsDirectoryBeforeTheSequenceFile_AndAllBeforeTheCarry()
    {
        await using var h = await CreateUnderPolicyAsync();
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        await h.CommittedAsync(adds: 1);
        var changeSets = new SealedChangeSets(h);
        var flushes = new List<string>();
        string root = h.Owners.BaseDirectory.PathExport;

        DurableIO.Observer = path =>
        {
            if (!path.StartsWith(root, StringComparison.Ordinal))
                return;

            // What is flushed, and how far the seal is then.
            string name = Path.GetRelativePath(root, path).Replace('\\', '/').TrimEnd('/');

            // Without the random digits of a temporary change set.
            if (name.StartsWith("backup/changes/", StringComparison.Ordinal))
                name = name[..name.IndexOf('.', StringComparison.Ordinal)] + Path.GetExtension(name);

            flushes.Add($"{name}: {changeSets.All.Count} sealed, {changeSets.InSequenceFile?.Run} named");
        };

        try
        {
            h.At(RepoHousekeepingStep.ReportCompleted, flushes.Clear);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }
        finally
        {
            DurableIO.Observer = null;
        }

        flushes[..4].ShouldBe(
            [
                "backup/changes/0000000002.tmp: 1 sealed, 1 named",
                "backup/changes: 2 sealed, 1 named",
                "backup/seq.tmp: 2 sealed, 1 named",
                "backup: 2 sealed, 2 named",
            ]);

        flushes[4..].ShouldNotBeEmpty();
        flushes[4..].ShouldAllBe(flush => flush.StartsWith("journal", StringComparison.Ordinal));
    }

    // Whether a run cuts, and whether it seals

    [TestMethod]
    public async Task Run_WithNothingToReport_AndNothingToConsume_MakesNoCut_AndSealsNothing_ButTidiesTheTouches()
    {
        await using var h = await CreateUnderPolicyAsync();
        h.Layout.Touched.TryCreate(TouchMarker.ForGroup(h.CreateFile())).ShouldBeTrue();

        var journal = h.JournalFiles();
        var steps = h.RecordSteps();
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.HasCut, result.Sealed, result.NotSealed).ShouldBe((false, null, NotSealedReason.None));
        steps.ShouldContain(RepoHousekeepingStep.NothingToConsume);
        steps.Count(step => step is RepoHousekeepingStep.TouchesListed).ShouldBe(1);
        Touches(h).ShouldBeEmpty();

        // Nothing was written for it, in the journal or in the backup directory.
        h.JournalFiles().ShouldBe(journal);
        BackupPolicyTestSupport.BackupEntries(h.Layout).ShouldBe(["policy"]);
    }

    [TestMethod]
    public async Task Run_WithATouchThatNamesAVariant_CutsForIt_AndReportsItBeforeItIsRemoved()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (file, other) = (h.CreateFile(), h.CreateFile());

        h.Layout.Touched.TryCreate(TouchMarker.ForVariant(file, "thumb")).ShouldBeTrue();
        h.Layout.Touched.TryCreate(TouchMarker.ForGroup(other)).ShouldBeTrue();
        h.At(RepoHousekeepingStep.ReportCommitted, () => Touches(h).Count.ShouldBe(2));

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.HasCut, result.Sealed?.Run).ShouldBe((true, 1));
        changeSets.Last.ShouldBe([ChangeSetLine.VariantChanged(file, "thumb")]);
        Touches(h).ShouldBeEmpty();

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();
    }

    // The run lists the touches before it decides whether it cuts, and again after its cut, so that one which comes in between waits for no later run.
    [TestMethod]
    public async Task Touch_ThatComesBetweenTheDecisionAndTheCut_IsReportedByTheSameRun()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var file = h.CreateFile();
        var committed = await h.CommittedAsync(adds: 1);

        h.At(RepoHousekeepingStep.StagedAwaited, () => h.Layout.Touched.TryCreate(TouchMarker.ForVariant(file, "thumb")).ShouldBeTrue());
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File), ChangeSetLine.VariantChanged(file, "thumb")], ignoreOrder: true);
        Touches(h).ShouldBeEmpty();
    }

    // Such a touch stays until the transaction has finished: were it a reason to cut, every run would cut for as long as the transaction is open.
    [TestMethod]
    public async Task Run_WithATouchOfAFileThatAnOpenTransactionIsAdding_MakesNoCutForIt()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.OpenAsync(adds: 1);
        h.Layout.Touched.TryCreate(TouchMarker.ForVariant(tx.File, "thumb")).ShouldBeTrue();

        // The lines of the transaction are carried once.
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        for (int i = 0; i < 3; i++)
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        (changeSets.All.Count, Touches(h).Count).ShouldBe((0, 1));

        (await h.Journal.StageAndBeginAttemptAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        (await h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([ChangeSetLine.Added(tx.File), ChangeSetLine.VariantChanged(tx.File, "thumb")]);
        Touches(h).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_WithATouchThatNamesAVariant_AndNoPolicy_MakesNoCut()
    {
        await using var h = await CreateAsync();
        h.Layout.Touched.TryCreate(TouchMarker.ForVariant(h.CreateFile(), "thumb")).ShouldBeTrue();

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();
        Touches(h).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_WithInputThatGivesNoLine_SealsNothing_AndConsumesIt()
    {
        await using var h = await CreateUnderPolicyAsync();
        await h.RolledBackAsync();
        var steps = h.RecordSteps();

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.HasCut, result.Sealed, result.CarryNumber is not null).ShouldBe((true, null, true));
        steps.ShouldContain(RepoHousekeepingStep.ReportCompleted);
        steps.ShouldNotContain(RepoHousekeepingStep.ChangeSetWriting);
        steps.ShouldNotContain(RepoHousekeepingStep.ReportCommitted);
        SealedChangeSets.FileNames(h).ShouldBeEmpty();
        new SealedChangeSets(h).InSequenceFile.ShouldBeNull();

        // A run with nothing to report uses no number.
        await h.CommittedAsync(adds: 1);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(1);
    }

    // The number

    [TestMethod]
    [DataRow(Source.SequenceFile)]
    [DataRow(Source.ChangeSet)]
    [DataRow(Source.Cursor)]
    [DataRow(Source.BaseFile)]
    public async Task FirstSealOfASession_IsAboveEveryNumberThatTheRepositoryNames_AndNamesTheHighestAsTheOneBeforeIt(Source highest)
    {
        await using var h = await CreateUnderPolicyAsync();
        var numbers = Enum.GetValues<Source>().ToDictionary(source => source, source => source == highest ? 40L : 10 + (long)source);
        var chain = Guid.NewGuid();

        WriteSequence(h, numbers[Source.SequenceFile]);
        BackupTargetWorkTestHarness.WriteCursor(h.Owners, RepoOwnerTestHarness.Policy.Targets[0].Id, chain, numbers[Source.Cursor]);
        BackupTargetWorkTestHarness.WriteBase(h.Owners, RepoOwnerTestHarness.Policy.Targets[0].Id, chain, numbers[Source.BaseFile]);
        WriteChangeSet(h, numbers[Source.ChangeSet] - 1);
        WriteChangeSet(h, numbers[Source.ChangeSet]);

        await h.CommittedAsync(adds: 1);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(41);

        var changeSets = new SealedChangeSets(h);
        changeSets.LastHeader.Previous.ShouldBe(BackupTargetWorkTestHarness.ChangeSet(40));
        changeSets.InSequenceFile.ShouldBe(changeSets.LastHeader.Reference);
    }

    [TestMethod]
    public async Task LaterSealsOfASession_GoByWhatTheSessionSealed_AndTheFirstOfTheNextSessionLooksAgain()
    {
        await using var h = await CreateUnderPolicyAsync();
        string target = RepoOwnerTestHarness.Policy.Targets[0].Id;

        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        BackupTargetWorkTestHarness.WriteCursor(h.Owners, target, Guid.NewGuid(), 20);
        await h.CommittedAsync(adds: 1);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(2);

        // The same instance: another one can have sealed for as long as it did not hold the lock.
        await h.LoseAndRetakeLockAsync();
        await h.CommittedAsync(adds: 1);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(21);

        BackupTargetWorkTestHarness.WriteCursor(h.Owners, target, Guid.NewGuid(), 30);
        await using var second = await h.RestartAsync();
        await second.CommittedAsync(adds: 1);
        (await second.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(31);
    }

    [TestMethod]
    public async Task SequenceFile_KeepsWhatThisVersionDoesNotKnow()
    {
        await using var h = await CreateUnderPolicyAsync();
        WriteSequence(h, 5);
        File.AppendAllText(h.Layout.Backup.SequenceFile.PathExport, "later=something\n");

        for (int run = 6; run <= 7; run++)
        {
            await h.CommittedAsync(adds: 1);
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(run);
            File.ReadAllText(h.Layout.Backup.SequenceFile.PathExport).ShouldContain("later=something\n");
        }
    }

    [TestMethod]
    [DataRow("damaged sequence file")]
    [DataRow("newer sequence file")]
    [DataRow("damaged change set")]
    public async Task LastNumber_ThatCannotBeRead_StopsTheSeal_UntilItCan(string problem)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        bool isChangeSet = problem is "damaged change set";

        WriteSequence(h, 5);
        WriteChangeSet(h, 6);

        string path = (isChangeSet ? h.Layout.Backup.GetChangeSetFile(6) : h.Layout.Backup.SequenceFile).PathExport;
        byte[] content = File.ReadAllBytes(path);
        File.WriteAllText(path, problem is "newer sequence file" ? "version=99\n" : "garbage\n");

        var deleted = h.CreateFile();
        await h.CommittedAsync(adds: 0, deleted);
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.HasCut).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.LastChangeSetUnreadable, false));

        if (problem is "newer sequence file")
            result.Error.ShouldBeOfType<NotSupportedException>().Message.ShouldContain("Keep it, and open the repository with that version");
        else
            result.Error.ShouldBeOfType<InvalidDataException>();

        // What was there is as it was, and nothing was consumed.
        SealedChangeSets.FileNames(h).ShouldBe(["0000000006.changes"]);
        result.CarryNumber.ShouldBeNull();

        File.WriteAllBytes(path, content);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(7);
        changeSets.Last.ShouldBe([ChangeSetLine.Deleted(deleted)]);
    }

    [TestMethod]
    public async Task DamagedCursor_DoesNotKeepTheRepositoryFromSealing()
    {
        await using var h = await CreateUnderPolicyAsync();
        WriteSequence(h, 5);
        h.Layout.Backup.TargetsDirectory.Create();
        File.WriteAllText(h.Layout.Backup.GetCursorFile(RepoOwnerTestHarness.Policy.Targets[0].Id).PathExport, "garbage\n");

        await h.CommittedAsync(adds: 1);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(6);
    }

    [TestMethod]
    public async Task CursorThatSomethingHolds_StopsTheSeal_SinceItMayNameTheHighestNumber()
    {
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { SealFileWait = TimeSpan.FromMilliseconds(100) });
        string target = RepoOwnerTestHarness.Policy.Targets[0].Id;
        BackupTargetWorkTestHarness.WriteCursor(h.Owners, target, Guid.NewGuid(), 20);
        await h.CommittedAsync(adds: 1);

        using (File.Open(h.Layout.Backup.GetCursorFile(target).PathExport, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await h.RunAsync(RepoRunCutOff.None);

            (result.Outcome, result.NotSealed).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.LastChangeSetUnreadable));
            result.Error.ShouldBeAssignableTo<IOException>();
        }

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(21);
    }

    // The directories

    [TestMethod]
    public async Task DirectoryOfTheBackup_ThatHasGone_IsCreatedByTheSeal()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);

        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        var first = changeSets.LastHeader.Reference;

        h.Layout.Backup.ChangesDirectory.Delete(recursive: true);
        h.Layout.Backup.TargetsDirectory.Delete(recursive: true);
        await using var second = await h.RestartAsync();
        var committed = await second.CommittedAsync(adds: 1);
        await second.RunToCompletionAsync(RepoRunCutOff.None);

        // It names the one that is gone, so a target that lacks that one sees it.
        (changeSets.LastHeader.Reference.Run, changeSets.LastHeader.Previous).ShouldBe((2, first));
        h.Layout.Backup.TargetsDirectory.Exists.ShouldBeTrue();
        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
    }

    // The run that sealed it was stopped before the flush of the directory, or the flush failed. Whatever names the change set from here on would outlast it.
    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public async Task ChangeSet_ThatIsFoundAheadOfTheSequenceFile_IsFlushedIntoItsDirectory_BeforeAnythingGoesByIt()
    {
        await using var h = await CreateUnderPolicyAsync();
        WriteSequence(h, 5);
        WriteChangeSet(h, 6);
        await h.CommittedAsync(adds: 1);
        string changes = h.Layout.Backup.ChangesDirectory.PathExport.TrimEnd('/', '\\');
        int flushes = 0;

        DurableIO.Observer = path => flushes += path.TrimEnd('/', '\\') == changes ? 1 : 0;

        try
        {
            h.At(RepoHousekeepingStep.StagedAwaited, () => flushes.ShouldBe(1));
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(7);
        }
        finally
        {
            DurableIO.Observer = null;
        }

        // And its own.
        flushes.ShouldBe(2);
    }

    // On Linux the flush is what makes a directory that was created survive a power loss, and with it the change set that is moved into it.
    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public async Task DirectoriesThatTheSealCreates_AreFlushedIntoTheirParent_BeforeTheChangeSetIsWritten()
    {
        await using var h = await CreateUnderPolicyAsync();
        string backup = h.Layout.Backup.Directory.PathExport.TrimEnd('/', '\\');
        bool? hadBoth = null;

        DurableIO.Observer = path =>
        {
            if (path.TrimEnd('/', '\\') == backup && hadBoth is null)
                hadBoth = h.Layout.Backup.ChangesDirectory.Exists && h.Layout.Backup.TargetsDirectory.Exists;
        };

        try
        {
            h.At(RepoHousekeepingStep.ChangeSetWriting, () => hadBoth.ShouldBe(true));
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }
        finally
        {
            DurableIO.Observer = null;
        }

        hadBoth.ShouldBe(true);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BackupDirectory_ThatIsOutOfReach_StopsTheSeal_AndGivesNoNumberThatIsInUse(bool isFirstSealOfTheSession)
    {
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { SealFileWait = TimeSpan.FromMilliseconds(100) });
        var changeSets = new SealedChangeSets(h);
        var away = h.Owners.Root.CombineDirectory("away", PathOptions.None);
        WriteSequence(h, 5);

        if (!isFirstSealOfTheSession)
        {
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        var committed = await h.CommittedAsync(adds: 1);
        h.Layout.Backup.Directory.MoveTo(away);

        // A session that has sealed knows the number, and finds it out when it writes the change set.
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.HasCut).ShouldBe(
            (RepoRunStepsOutcome.NotSealed, isFirstSealOfTheSession ? NotSealedReason.LastChangeSetUnreadable : NotSealedReason.ChangeSetNotCommitted,
            !isFirstSealOfTheSession));

        result.Error.ShouldBeAssignableTo<IOException>();
        h.Layout.Backup.Directory.Exists.ShouldBeFalse();

        away.MoveTo(h.Layout.Backup.Directory);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.LastHeader.Reference.Run.ShouldBe(isFirstSealOfTheSession ? 6 : 7);
        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
    }

    // The deletions that were reported

    [TestMethod]
    public async Task DeletionWhoseGroupIsStuck_IsReportedOnce_AndCarriedAsReported_UntilItsGroupIsGone()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (stuck, moved) = (h.CreateFile(), h.CreateFile());
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        var hold = h.HoldGroup(stuck);
        await h.CommittedAsync(adds: 0, stuck, moved);
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        // The deletion of the other is finished: its group is in the retained directory, and the change set names it.
        (result.StuckGroups, result.RetainedForBackup).ShouldBe((1, 1));
        changeSets.Last.ShouldBe([ChangeSetLine.Deleted(stuck), ChangeSetLine.Deleted(moved)], ignoreOrder: true);
        (h.WhereIs(stuck), h.WhereIs(moved)).ShouldBe(("files, marked", "retained"));
        h.CarryLines().ShouldBe([JournalSegmentLine.ReportedDeletion(stuck, 2)]);

        // A run with nothing else to do cuts for it, reports nothing and keeps the line as it was; so does one that seals something else.
        result = await h.RunToCompletionAsync(RepoRunCutOff.None);
        (result.HasCut, result.Sealed, result.StuckGroups).ShouldBe((true, null, 1));
        h.CarryLines().ShouldBe([JournalSegmentLine.ReportedDeletion(stuck, 2)]);

        await using var second = await h.RestartAsync();
        hold = second.HoldGroup(stuck);

        // A second deletion of the file, as an interrupted run leaves one, is reported as any other. It does not take the place of the line.
        var committed = await second.CommittedAsync(adds: 1);
        second.WriteWaiting(second.UtcNow, 7, stuck);
        second.NoteWaitingDays();
        result = await second.RunToCompletionAsync(RepoRunCutOff.None);

        result.Sealed.ShouldNotBeNull().Run.ShouldBe(3);
        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File), ChangeSetLine.Deleted(stuck)], ignoreOrder: true);
        second.CarryLines().ShouldBe([JournalSegmentLine.ReportedDeletion(stuck, 2)]);

        // Once it can be moved it waits for the reclaim, under the same line, which is nothing that a run has to act on.
        hold.Dispose();
        await second.RunToCompletionAsync(RepoRunCutOff.None);
        (second.WhereIs(stuck), changeSets.All.Count).ShouldBe(("retained", 3));
        second.CarryLines().ShouldBe([JournalSegmentLine.ReportedDeletion(stuck, 2)]);
        (await second.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        // What the reclaim is to do.
        second.Layout.GetRetainedGroupDirectory(stuck).Delete(recursive: true);
        await second.CommittedAsync(adds: 1);
        await second.RunToCompletionAsync(RepoRunCutOff.None);

        second.CarryLines().ShouldBeEmpty();
        changeSets.ShouldMakeOneRow();
    }

    [TestMethod]
    public async Task ReportedDeletion_HoldsBackEveryOtherLineOfItsFile()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 3);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        using var first = h.HoldGroup(tx.Added[0]);
        using var second = h.HoldGroup(tx.Added[1]);
        using var third = h.HoldGroup(tx.Added[2]);

        await h.CommittedAsync(adds: 0, tx.Added);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe(tx.Added.Select(ChangeSetLine.Deleted), ignoreOrder: true);

        // A resolution kept one, and a transaction that was lost lists another. Then the commit of the transaction that added them arrives.
        h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow, 7), RecordContent(JournalLine.Keep(tx.Added[0])));
        h.NoteWaitingDays();
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Delete(tx.Added[1]));

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldBeNull();

        await h.CommitLateAsync(tx);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldBeNull();

        h.CarryLines().Where(line => line.Kind is JournalSegmentLineKind.ReportedDeletion)
            .ShouldBe(tx.Added.Select(file => JournalSegmentLine.ReportedDeletion(file, 2)), ignoreOrder: true);
    }

    [TestMethod]
    public async Task DeletionOfAFileThatAnUnreportedTransactionIsAdding_IsCarriedAsNotReported_UntilTheTransactionIsReported()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.OpenAsync(adds: 1);
        await h.CommittedAsync(adds: 0, tx.File);
        var other = await h.CommittedAsync(adds: 1);

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([ChangeSetLine.Added(other.File)]);
        h.CarryLines().Where(line => line.Transaction != tx.Id).ShouldBe([JournalSegmentLine.ReleasedDeletion(tx.File)]);

        using (h.HoldGroup(tx.File))
        {
            (await h.Journal.StageAndBeginAttemptAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            (await h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        changeSets.Last.ShouldBe([ChangeSetLine.Deleted(tx.File)]);
        h.CarryLines().ShouldBe([JournalSegmentLine.ReportedDeletion(tx.File, 2)]);
    }

    [TestMethod]
    public async Task DeletionWhoseGroupIsStuck_AndGoneWhenTheReportIsMade_IsCarriedAsNotReported()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var file = h.CreateFile();
        var committed = await h.CommittedAsync(adds: 1, file);

        // Something outside the library removes it. A file without a group gets no line, and no line in the carry says that it got one.
        h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => h.Layout.GetGroupDirectory(file).Delete(recursive: true));

        using (h.HoldGroup(file))
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).StuckGroups.ShouldBe(1);

        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
        h.CarryLines().ShouldBe([JournalSegmentLine.ReleasedDeletion(file)]);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        (h.CarryLines().Count, changeSets.All.Count).ShouldBe((0, 1));
    }

    // Interruptions and failures

    // Every point of the seal at which a run can be stopped, with whether the change set is committed by then: that a run of the same number would find its name
    // taken. A crash, a failure of the file system and a loss of ownership are tried at each.
    public static IEnumerable<object[]> Points =>
    [
        [nameof(RepoHousekeepingStep.ReportCompleted), false],
        [nameof(RepoHousekeepingStep.ChangeSetWriting), false],
        [nameof(RepoHousekeepingStep.ChangeSetWritten), false],
        [nameof(RepoHousekeepingStep.ChangeSetFlushed), false],
        [nameof(RepoHousekeepingStep.ChangeSetMoved), true],
        [nameof(RepoHousekeepingStep.ChangeSetCommitted), true],
        [nameof(RepoHousekeepingStep.SequenceFileReady), true],
        [nameof(RepoHousekeepingStep.SequenceFileMoved), true],
        [nameof(RepoHousekeepingStep.ReportCommitted), true],
    ];

    [TestMethod]
    [DynamicData(nameof(Points))]
    public async Task Run_InterruptedInsideItsSeal_IsFollowedByOneThatSealsTheSame_AfterARestart(string at, bool isSealed)
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);

        h.CrashAt(Enum.Parse<RepoHousekeepingStep>(at));
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));

        // A temporary file can be left, which the next seal deletes.
        SealedChangeSets.FileNames(h).Any(name => name.EndsWith(".tmp", StringComparison.Ordinal))
            .ShouldBe(at is nameof(RepoHousekeepingStep.ChangeSetWritten) or nameof(RepoHousekeepingStep.ChangeSetFlushed));

        await using var second = await h.RestartAsync();
        await workload.ShouldBeSealedByTheNextRunAsync(second, isSealed);
    }

    [TestMethod]
    [DynamicData(nameof(Points))]
    public async Task Run_InterruptedInsideItsSeal_IsFollowedByOneThatSealsTheSame_InTheSameSession(string at, bool isSealed)
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);

        h.CrashAt(Enum.Parse<RepoHousekeepingStep>(at));
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;

        await workload.ShouldBeSealedByTheNextRunAsync(h, isSealed);
    }

    // Every point but the two at which backup/seq is written, a failure of which does not undo the seal.
    public static IEnumerable<object[]> PointsOfFailure =>
        Points.Where(point => point[0] is not (nameof(RepoHousekeepingStep.SequenceFileReady) or nameof(RepoHousekeepingStep.SequenceFileMoved)));

    [TestMethod]
    [DynamicData(nameof(PointsOfFailure))]
    public async Task FailureInsideTheSeal_EndsTheRunAsNotSealed_WithNothingConsumed_AndTheNextRunSealsTheSame(string at, bool isSealed)
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);

        h.At(Enum.Parse<RepoHousekeepingStep>(at), () => throw new IOException("The volume is full."));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.Error?.Message)
            .ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.ChangeSetNotCommitted, "The volume is full."));

        (result.MadeItsSteps, result.CarryNumber).ShouldBe((true, null));
        SealedChangeSets.FileNames(h).ShouldBe(isSealed ? ["0000000001.changes"] : []);

        await workload.ShouldBeSealedByTheNextRunAsync(h, isSealed);
    }

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.SequenceFileReady))]
    [DataRow(nameof(RepoHousekeepingStep.SequenceFileMoved))]
    public async Task FailureToWriteTheSequenceFile_IsTriedAgain_AndTheRunGoesOn(string at)
    {
        await using var h = await CreateUnderPolicyAsync();
        await h.CommittedAsync(adds: 1);
        int tries = 0;

        h.Run.StepHook = (step, _) =>
        {
            if (step == Enum.Parse<RepoHousekeepingStep>(at) && ++tries < 3)
                throw new IOException("Something holds the file.");
        };

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(1);
        tries.ShouldBe(3);
        new SealedChangeSets(h).ShouldMakeOneRow();
    }

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetFlushed), false)]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetCommitted), true)]
    [DataRow(nameof(RepoHousekeepingStep.SequenceFileReady), true)]
    [DataRow(nameof(RepoHousekeepingStep.ReportCommitted), true)]
    public async Task LossOfOwnershipInsideTheSeal_IsFoundBeforeEachMove_AndEndsTheRun(string at, bool isSealed)
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);
        var changeSets = new SealedChangeSets(h);

        var steps = new List<RepoHousekeepingStep>();

        h.Run.StepHook = (step, _) =>
        {
            steps.Add(step);

            if (step == Enum.Parse<RepoHousekeepingStep>(at))
                RepoOwnerTestHarness.FailNextProbe(h.Owner);
        };

        var result = await h.RunAsync(RepoRunCutOff.None);
        h.Run.StepHook = null;

        (result.Outcome, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.OwnershipLost, null));

        // Nothing was written after it either: the temporary file of backup/seq has the same path for every instance.
        steps[^1].ShouldBe(Enum.Parse<RepoHousekeepingStep>(at));
        changeSets.All.Count.ShouldBe(isSealed ? 1 : 0);
        (changeSets.InSequenceFile?.Run).ShouldBe(at is nameof(RepoHousekeepingStep.ReportCommitted) ? 1 : null);

        await h.Owner.EnsureLockAsync();
        await workload.ShouldBeSealedByTheNextRunAsync(h, isSealed);
    }

    [TestMethod]
    public async Task FailureInsideTheSeal_OfAnInstanceThatHasLostTheRepository_IsALossOfOwnership()
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);

        // As a volume that goes away fails a write before anything has looked at the lock.
        h.At(RepoHousekeepingStep.ChangeSetWriting, () =>
        {
            RepoOwnerTestHarness.FailNextProbe(h.Owner);
            throw new IOException("The volume has gone.");
        });

        var result = await h.RunAsync(RepoRunCutOff.None);
        (result.Outcome, result.NotSealed).ShouldBe((RepoRunStepsOutcome.OwnershipLost, NotSealedReason.None));

        await h.Owner.EnsureLockAsync();
        await workload.ShouldBeSealedByTheNextRunAsync(h, isSealed: false);
    }

    [TestMethod]
    public async Task NumberThatIsTaken_StopsTheSeal_AndIsNeverReplaced()
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);
        var changeSets = new SealedChangeSets(h);

        // Another instance has sealed that number since this run looked.
        h.At(RepoHousekeepingStep.ChangeSetFlushed, () => WriteChangeSet(h, 1));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.ChangeSetNotCommitted));
        changeSets.LastHeader.Reference.ShouldBe(BackupTargetWorkTestHarness.ChangeSet(1));
        SealedChangeSets.FileNames(h).ShouldBe(["0000000001.changes"]);

        await workload.ShouldBeSealedByTheNextRunAsync(h, isSealed: true);
    }

    [TestMethod]
    public async Task Cancellation_BetweenTheChangeSetAndTheSequenceFile_IsSeenAfterBoth()
    {
        await using var h = await CreateUnderPolicyAsync();
        var workload = await Workload.CreateAsync(h);
        using var cancellation = new CancellationTokenSource();

        h.At(RepoHousekeepingStep.ChangeSetMoved, cancellation.Cancel);
        var result = await h.RunAsync(RepoRunCutOff.None, cancellation.Token);

        (result.Outcome, result.CarryNumber).ShouldBe((RepoRunStepsOutcome.Canceled, null));
        new SealedChangeSets(h).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(1);

        await workload.ShouldBeSealedByTheNextRunAsync(h, isSealed: true);
    }

    [TestMethod]
    public async Task TemporaryChangeSets_AreDeletedByTheFirstSealOfASession_AndNoOtherFileIs()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changes = h.Layout.Backup.ChangesDirectory;
        changes.Create();

        string temporary = h.Layout.Backup.GetNewTemporaryChangeSetFile(4).PathExport;
        string other = changes.CombineFile("notes.tmp", PathOptions.None).PathExport;
        File.WriteAllText(temporary, "half a change set");
        File.WriteAllText(other, "something else");

        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        (File.Exists(temporary), File.Exists(other)).ShouldBe((false, true));

        // The same instance in another session: another one can have left some while it owned the repository.
        await h.LoseAndRetakeLockAsync();
        File.WriteAllText(temporary, "half a change set");
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        (File.Exists(temporary), File.Exists(other)).ShouldBe((false, true));
    }

    private static List<string> Touches(RepoHousekeepingTestHarness h)
    {
        var touches = new List<TouchMarker>();
        h.Layout.Touched.List(touches);

        return [.. touches.Select(t => t.ToString()).Order(StringComparer.Ordinal)];
    }

    private static void WriteSequence(RepoHousekeepingTestHarness h, long run)
    {
        BackupKeyFile.Write(h.Layout.Backup.SequenceFile, new BackupSequenceFile(BackupTargetWorkTestHarness.ChangeSet(run)).GetContent());
    }

    // A change set as an earlier session sealed it, with no line.
    private static void WriteChangeSet(RepoHousekeepingTestHarness h, long run)
    {
        h.Layout.Backup.ChangesDirectory.Create();

        using var stream = File.Create(h.Layout.Backup.GetChangeSetFile(run).PathExport);
        using var writer = new ChangeSetWriter(
            stream, new ChangeSetHeader(BackupTargetWorkTestHarness.ChangeSet(run), null, new BackupRunTimes(h.UtcNow, h.UtcNow, h.UtcNow, validatedBy: null)));

        writer.Complete();
    }

    // One of everything that a seal has to report and that a step after it consumes: an added file, a deleted file, a deleted file whose group is stuck, a lost
    // transaction, a lost file, a file that a resolution kept, and a variant that changed.
    private sealed class Workload
    {
        private List<ChangeSetLine> Lines { get; } = [];

        private Guid Stuck { get; init; }

        public static async Task<Workload> CreateAsync(RepoHousekeepingTestHarness h)
        {
            var (deleted, stuck, listed, kept) = (h.CreateFile(), h.CreateFile(), h.CreateFile(), h.CreateFile());
            var committed = await h.CommittedAsync(adds: 1, deleted, stuck);
            var lost = await h.LostAsync(adds: 1);

            h.HoldGroup(stuck);
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(listed));
            h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow, 7), RecordContent(JournalLine.Keep(kept)));
            h.NoteWaitingDays();
            h.Layout.Touched.TryCreate(TouchMarker.ForVariant(committed.File, "thumb")).ShouldBeTrue();

            return new Workload
            {
                Stuck = stuck,
                Lines =
                {
                    ChangeSetLine.Added(committed.File), ChangeSetLine.VariantChanged(committed.File, "thumb"), ChangeSetLine.Deleted(deleted),
                    ChangeSetLine.Deleted(stuck), ChangeSetLine.Indeterminate(lost.File), ChangeSetLine.Indeterminate(listed), ChangeSetLine.Resolved(kept),
                },
            };
        }

        // The next run reports every line, under the number after that of the run that was stopped if that one had sealed its change set.
        public async Task ShouldBeSealedByTheNextRunAsync(RepoHousekeepingTestHarness h, bool isSealed)
        {
            using var hold = h.HoldGroup(Stuck);
            var changeSets = new SealedChangeSets(h);
            int run = isSealed ? 2 : 1;

            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(run);

            changeSets.All.Count.ShouldBe(run);
            changeSets.Last.ShouldBe(Lines, ignoreOrder: true);
            changeSets.ShouldMakeOneRow();
            SealedChangeSets.FileNames(h).ShouldAllBe(name => name.EndsWith(".changes", StringComparison.Ordinal));

            // And has consumed all of it: the deletion that is not finished says by which run it was reported.
            h.CarryLines().ShouldBe([JournalSegmentLine.ReportedDeletion(Stuck, run)]);
            h.LostFiles().ShouldAllBe(name => name.EndsWith(".reported", StringComparison.Ordinal));
            (h.LostFiles().Count, h.WaitingFiles().Count, Touches(h).Count).ShouldBe((2, 0, 0));
        }
    }
}
