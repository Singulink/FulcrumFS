using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.IndeterminateResolution;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The report of a run under a backup policy, through the run (the plan's 7.1, 7.2 and 7.6): what feeds it, the note of the staged transactions, the wait
// and the mark, the files that are left out, the lost files, and what a run of an instance without backup services does. The rules by which the candidates of
// a file come to a line are in RepoReportTests, the races around the note and the cut in JournalEngineReportTests, and the seal itself, with its number and
// its files, in RepoHousekeepingSealTests.
//
// What a run reported is read from the change set that it sealed (see SealedChangeSets).
[PrefixTestClass]
public sealed class RepoHousekeepingReportTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // What keeps the file of an unreported transaction out of the report.
    public enum Adding
    {
        // Its transaction was never staged.
        NotStaged,

        // Its transaction was staged after the run had noted the staged ones, so the cut did not mark it.
        StagedAfterTheNote,

        // Its transaction is being rolled back, and a group could not be removed.
        RollingBack,
    }

    // A run of an instance without backup services

    [TestMethod]
    public async Task Run_WithoutBackupServices_Resolves_AndStopsBeforeItsCut_AndTheRunThatReportsFindsEverything()
    {
        var (kept, removed) = (NewFileId(), NewFileId());
        var resolver = new TestFileResolver { Answer = id => id == removed ? Delete : Keep };
        await using var h = await CreateUnderPolicyAsync(resolver: resolver, hasServices: false);

        RepoOwnerTestHarness.CreateGroup(h.Layout, kept);
        RepoOwnerTestHarness.CreateGroup(h.Layout, removed);
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(kept), JournalLine.Add(removed));

        var deleted = h.CreateFile();
        var committed = await h.CommittedAsync(adds: 1, deleted);
        var staged = await h.StagedAsync();
        string touch = Touch(h, committed.File, "thumb");

        var changeSets = new SealedChangeSets(h);
        var journal = h.JournalFiles();
        var steps = h.RecordSteps();

        for (int i = 0; i < 2; i++)
        {
            var result = await h.RunAsync(RepoRunCutOff.Everything);

            (result.Outcome, result.HasBackupPolicy, result.HasCut, result.CutOff)
                .ShouldBe((RepoRunStepsOutcome.BackupNotConfigured, true, false, RepoRunCutOff.None));

            result.LostFilesResolved.ShouldBe(i is 0 ? 1 : 0);
        }

        // A Keep is written as a K line, which without a policy leaves nothing.
        h.ReadWaiting(h.WaitingFiles().ShouldHaveSingleItem()).ShouldBe([JournalLine.Keep(kept), JournalLine.Delete(removed)]);
        h.LostFiles().ShouldBeEmpty();

        // Nothing else has changed: no segment was closed, no file was taken away and no touch removed, and no transaction was marked.
        h.JournalFiles().ShouldBe(journal);
        (h.WhereIs(deleted), h.WhereIs(removed)).ShouldBe(("files", "files"));
        Touches(h).ShouldBe([touch]);
        staged.Transaction.IsReported.ShouldBeFalse();
        steps.ShouldNotContain(RepoHousekeepingStep.LostFilesTested);
        changeSets.All.ShouldBeEmpty();

        await h.RollBackToEndAsync(staged);
        await h.Owner.DisposeAsync();

        var owner = h.Owners.NewOwner(backupServices: new BackupPolicyTestSupport.RecordingProvider().ToServices());
        await owner.OpenAsync(create: false);
        await using var second = Over(h.Owners, owner);

        await second.RunToCompletionAsync(RepoRunCutOff.Everything);

        changeSets.Last.ShouldBe([T(committed.File), D(deleted), R(kept), D(removed), V(committed.File, "thumb")], ignoreOrder: true);
    }

    [TestMethod]
    public async Task Resolution_WithoutAPolicy_WritesNoLineForAKeep()
    {
        await using var h = await CreateAsync(resolver: new TestFileResolver());
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).FilesResolvedKept.ShouldBe(1);
        h.WaitingFiles().ShouldBeEmpty();
    }

    // What feeds the report

    [TestMethod]
    public async Task Report_OfTheTransactionsOfTheInput_GivesEachTheLineOfItsOutcome()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (deleted, kept, uncertain) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        var committed = await h.CommittedAsync(adds: 2, deleted);
        var rolledBackAfterReport = await h.RolledBackAfterReportAsync(adds: 1, kept);
        var lost = await h.LostAsync(adds: 1, uncertain);
        await h.RolledBackAsync();

        string touch = Touch(h, committed.File, "thumb");
        string touchOfDeleted = Touch(h, deleted, "thumb");
        h.Layout.Touched.TryCreate(TouchMarker.ForGroup(committed.Added[1])).ShouldBeTrue();

        h.At(RepoHousekeepingStep.ChangeSetFlushed, () =>
        {
            // The touches stay until the lines are committed, and so do the names of the lost files.
            Touches(h).ShouldContain(touch);
            Touches(h).ShouldContain(touchOfDeleted);
            h.Run.ReportedLostFiles.ShouldBeEmpty();
        });

        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe(
            [
                T(committed.File), V(committed.File, "thumb"), T(committed.Added[1]), D(deleted), V(deleted, "thumb"),
                D(rolledBackAfterReport.File), R(kept), I(lost.File), I(uncertain),
            ],
            ignoreOrder: true);

        // Every deletion is released, whatever the caller said, and its group waits for the backup.
        (result.CutOff, result.RetainedForBackup).ShouldBe((RepoRunCutOff.Everything, 2));
        (h.WhereIs(deleted), h.WhereIs(rolledBackAfterReport.File)).ShouldBe(("retained", "retained"));
        Touches(h).ShouldBeEmpty();
        h.LostFiles().ShouldHaveSingleItem().ShouldEndWith(".reported");
    }

    [TestMethod]
    public async Task Report_OfTheCarryAndTheWaitingFiles_GivesDeletionsAndKeptFiles_AndNothingForADeletionThatWasReported()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (released, reported, reportedAndKept, reportedAndLost) = (h.CreateFile(), h.CreateFile(), h.CreateFile(), h.CreateFile());
        var (waiting, kept, both, gone) = (h.CreateFile(), h.CreateFile(), h.CreateFile(), NewFileId());

        h.WriteCarry(
            1,
            JournalSegmentLine.ReleasedDeletion(released), JournalSegmentLine.ReportedDeletion(reported, 1),
            JournalSegmentLine.ReportedDeletion(reportedAndKept, 1), JournalSegmentLine.ReportedDeletion(reportedAndLost, 1));

        WriteWaiting(
            h, JournalLine.Delete(waiting), JournalLine.Keep(kept), JournalLine.Keep(both), JournalLine.Delete(both), JournalLine.Keep(reportedAndKept),
            JournalLine.Keep(gone), JournalLine.Delete(gone));

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Delete(reportedAndLost));
        Touch(h, reported, "thumb");
        var added = await h.CommittedAsync(adds: 1);

        // The groups of the deletions that were reported cannot be moved out, which is what such a line is for. They are not reported again.
        using (h.HoldGroup(reportedAndKept))
        using (h.HoldGroup(reportedAndLost))
            await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([D(released), V(reported, "thumb"), D(waiting), R(kept), D(both), T(added.File)], ignoreOrder: true);

        // The removal of each was tried again all the same.
        (h.WhereIs(reported), h.WhereIs(reportedAndKept), h.WhereIs(reportedAndLost)).ShouldBe(("retained", "files, marked", "files, marked"));
        h.WaitingFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Report_IsInTheOrderOfAChangeSet_WhateverIsHeldInMemory_AndLeavesNoTemporaryFile()
    {
        var options = new RepoHousekeepingOptions
        {
            CarriedLineBufferSize = 2,
            Report = new RepoReportOptions { MaxBufferedCandidates = 3, MaxOpenPieces = 2 },
        };

        await using var h = await CreateUnderPolicyAsync(options);
        var changeSets = new SealedChangeSets(h);
        var deleted = h.CreateFiles(7);
        var committed = await h.CommittedAsync(adds: 7, deleted);
        var lost = await h.LostAsync(adds: 5);

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([.. committed.Added.Select(T), .. deleted.Select(D), .. lost.Added.Select(I)], ignoreOrder: true);
        h.JournalFiles().Count.ShouldBe(2);
    }

    [TestMethod]
    public async Task Report_WhoseLookAtAGroupFails_EndsTheRun_WithNothingConsumed()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        WriteWaiting(h, JournalLine.Keep(NewFileId()));
        var committed = await h.CommittedAsync(adds: 1);

        // The kept file has no group, and with the retained directory out of reach nobody can say that it is gone.
        h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => h.Layout.RetainedDirectory.Delete(recursive: true));

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.GroupUnreadable));
        result.Error.ShouldBeAssignableTo<IOException>();
        (changeSets.All.Count, h.WaitingFiles().Count).ShouldBe((0, 1));

        h.Layout.RetainedDirectory.Create();
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe([T(committed.File)]);
    }

    [TestMethod]
    public async Task Run_UnderAPolicy_ReleasesEveryDeletion_WhateverTheRemovalRuleSays_AndAsksNoCallback()
    {
        int asks = 0;

        DeletedFileRemoval[] rules =
        [
            DeletedFileRemoval.After(TimeSpan.FromDays(300)),
            DeletedFileRemoval.OnceBackedUp(_ =>
            {
                asks++;
                return new ValueTask<DateTimeOffset?>((DateTimeOffset?)null);
            }),
        ];

        foreach (var rule in rules)
        {
            await using var h = await CreateUnderPolicyAsync(removalRule: rule);
            var changeSets = new SealedChangeSets(h);
            var deleted = h.CreateFile();
            await h.CommittedAsync(adds: 0, deleted);

            (await h.Run.RunStepsAsync()).Outcome.ShouldBe(RepoRunStepsOutcome.Completed);

            changeSets.Last.ShouldBe([D(deleted)]);
            (h.WhereIs(deleted), h.WaitingFiles().Count).ShouldBe(("retained", 0));
        }

        asks.ShouldBe(0);
    }

    // The map of unresolved files

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Report_OfAFileThatALostFileLists_IsIndeterminate_WhetherAnEarlierRunReportedTheLostFileOrNot(bool isReported)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (kept, keptAfterReport, deleted, untouched) = (h.CreateFile(), h.CreateFile(), h.CreateFile(), h.CreateFile());

        var committed = await h.CommittedAsync(adds: 1, deleted);
        await h.RolledBackAfterReportAsync(adds: 0, keptAfterReport);
        WriteWaiting(h, JournalLine.Keep(kept));

        JournalLine[] lines = [.. new[] { committed.File, kept, keptAfterReport, deleted, untouched }.Select(JournalLine.Delete)];
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported, lines);

        // The map is whole before the first line is given.
        h.At(
            RepoHousekeepingStep.ReportCompleted,
            () => h.LostFiles().ShouldHaveSingleItem().EndsWith(".reported", StringComparison.Ordinal).ShouldBe(isReported));

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        var expected = new List<ChangeSetLine> { I(committed.File), I(kept), I(keptAfterReport), D(deleted) };

        // One that nothing else names is reported once: from the lost file itself.
        if (!isReported)
            expected.Add(I(untouched));

        changeSets.Last.ShouldBe(expected, ignoreOrder: true);
        h.LostFiles().ShouldHaveSingleItem().ShouldEndWith(".reported");
    }

    [TestMethod]
    public async Task Report_OfAFileThatALostTransactionOfTheSameInputLists_IsIndeterminate_HoweverManyLinesTheRunHolds()
    {
        foreach (int buffer in (int[])[1, 1024])
        {
            await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = buffer });
            var changeSets = new SealedChangeSets(h);
            var committed = await h.CommittedAsync(adds: 2);
            var lost = await h.LostAsync(adds: 1, committed.File);

            await h.RunToCompletionAsync(RepoRunCutOff.None);
            changeSets.Last.ShouldBe([I(committed.File), T(committed.Added[1]), I(lost.File)], ignoreOrder: true);
        }
    }

    [TestMethod]
    public async Task Report_OfAnIndeterminateFileWithoutAMainFile_HasNoLine()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var lost = await h.LostAsync(adds: 2);

        foreach (var file in h.Layout.GetGroupDirectory(lost.File).GetChildFiles().ToList())
            file.Delete();

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe([I(lost.Added[1])]);
    }

    [TestMethod]
    public async Task Report_OfALateCommit_IsThatOfACommittedTransaction_AndItsLostFileListsNothing()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe([I(tx.File), I(deleted)], ignoreOrder: true);

        await h.CommitLateAsync(tx);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesDeleted.ShouldBe(1);

        changeSets.Last.ShouldBe([T(tx.File), D(deleted)], ignoreOrder: true);
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Report_OfALateCommitWhoseLostFileIsDamaged_LeavesItsFilesIndeterminate()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 1);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommitLateAsync(tx);

        string name = h.LostFiles().ShouldHaveSingleItem();
        File.AppendAllText(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, "garbage\n");
        var other = await h.CommittedAsync(adds: 1);
        WriteWaiting(h, JournalLine.Keep(tx.File));

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).DamagedLostFiles.ShouldBe(1);

        // It stays a lost file, which a resolution puts to the database. Damage is no failure to read it, so it does not stop the run.
        changeSets.Last.ShouldBe([I(tx.File), T(other.File)], ignoreOrder: true);
        h.LostFiles().ShouldBe([name]);
    }

    [TestMethod]
    public async Task Report_OfACommitWhoseLostFileAnInterruptedRunHadWritten_IsThatOfACommittedTransaction()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
        h.Run.StepHook = null;
        h.LostFiles().Count.ShouldBe(1);

        // The commit arrives while the L is still in the input, and the lost file is in place.
        await h.CommitLateAsync(tx);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([T(tx.File), D(deleted)], ignoreOrder: true);

        // The next run finds the lost file by the C in the carry, and says the same again.
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldContain(T(tx.File));
        changeSets.Last.ShouldNotContain(I(tx.File));
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Report_OfALostFileThatWasResolvedAndCouldNotBeDeleted_IsItsAnswers_AndNotIndeterminate(bool isAnEarlierRun)
    {
        RepoOwnerTestHarness.RequireWindows("A handle that does not share deletion keeps a deletion out");

        var (kept, removed) = (NewFileId(), NewFileId());
        var resolver = new TestFileResolver { Answer = id => id == removed ? Delete : Keep };
        await using var h = await CreateUnderPolicyAsync(resolver: resolver);

        RepoOwnerTestHarness.CreateGroup(h.Layout, kept);
        RepoOwnerTestHarness.CreateGroup(h.Layout, removed);
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(kept), JournalLine.Add(removed));
        string path = h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport;

        FileStream? held = null;

        try
        {
            // It cannot be read either while it is held, which stops no run: nothing of it is needed any more.
            h.At(RepoHousekeepingStep.ResolutionMoving, () => held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None));

            if (isAnEarlierRun)
            {
                (await h.RunAsync(RepoRunCutOff.None)).ResolvedLostFilesNotDeleted.ShouldBe(1);
                held.ShouldNotBeNull().Dispose();
                held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }

            var changeSets = new SealedChangeSets(h);
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).ResolvedLostFilesNotDeleted.ShouldBe(1);

            changeSets.Last.ShouldBe([R(kept), D(removed)], ignoreOrder: true);

            // No later run of the session says otherwise, and none asks the resolver again.
            var added = await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);

            changeSets.Last.ShouldNotContain(I(kept));
            changeSets.Last.ShouldContain(T(added.File));
            (h.LostFiles().ShouldHaveSingleItem(), resolver.Calls.Count).ShouldBe((name, 1));

            // After a restart nobody knows that it was resolved: it is resolved again, and its files get the same answers.
            held!.Dispose();
            await using var second = await h.RestartAsync();
            await second.RunToCompletionAsync(RepoRunCutOff.None);

            changeSets.Last.ShouldContain(R(kept));
            (second.LostFiles().Count, resolver.Calls.Count).ShouldBe((0, 2));
        }
        finally
        {
            held?.Dispose();
        }
    }

    [TestMethod]
    public async Task Report_OfADamagedWaitingFile_IsOfALostFile_WhoseFilesAreIndeterminate()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var listed = h.CreateFile();
        var committed = await h.CommittedAsync(adds: 1);

        byte[] content = [.. RecordContent(JournalLine.Delete(listed), JournalLine.Keep(committed.File)), .. "garbage\n"u8];
        h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow, 7), content);
        h.NoteWaitingDays();

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).DamagedWaitingFiles.ShouldBe(1);

        // No line of it is acted on, and the file that the input reports as added is unresolved as well: the lost file is in the map.
        changeSets.Last.ShouldBe([I(listed), I(committed.File)], ignoreOrder: true);
        h.WhereIs(listed).ShouldBe("files");
        h.LostFiles().ShouldHaveSingleItem().ShouldEndWith(".reported");
    }

    // The staged transactions

    [TestMethod]
    [DataRow("committed")]
    [DataRow("rolled back")]
    [DataRow("lost")]
    public async Task StagedTransaction_ThatFinishesDuringTheWait_IsReportedByItsOutcome_AndIsNotMarked(string ending)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var deleted = h.CreateFile();
        var tx = ending is "rolled back" ? await h.StagedAsync(adds: 1, deleted) : await h.AttemptingAsync(adds: 1, deleted);
        Task? finishing = null;

        // Begun once the run has noted it, and long enough after that for a run that does not wait to have made its cut. The clock does not move, so only the
        // end of the transaction ends the wait.
        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagedNoted)
                finishing = FinishLaterAsync();
        };

        async Task FinishLaterAsync()
        {
            await Task.Delay(200);
            await FinishAsync(h, tx, ending);
        }

        await h.RunToCompletionAsync(RepoRunCutOff.None).WaitAsync(Timeout);
        await finishing.ShouldNotBeNull();

        tx.Transaction.IsReported.ShouldBeFalse();

        ChangeSetLine[][] expected = ending switch
        {
            "committed" => [[T(tx.File), D(deleted)]],
            "lost" => [[I(tx.File), I(deleted)]],
            _ => [],
        };

        changeSets.All.Count.ShouldBe(expected.Length);

        if (expected.Length > 0)
            changeSets.Last.ShouldBe(expected[0], ignoreOrder: true);

        if (ending is "rolled back")
            await h.FinishRollbacksAsync();

        h.WhereIs(tx.File).ShouldBe(ending is "rolled back" ? "gone" : "files");
    }

    [TestMethod]
    [DataRow("committed")]
    [DataRow("rolled back")]
    [DataRow("lost")]
    public async Task StagedTransaction_ThatStaysStaged_IsMarkedAndReportedAsIndeterminate_ByEveryRun_AndThenByItsOutcome(string ending)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        EndEachWait(h);

        var deleted = h.CreateFile();
        var tx = ending is "rolled back" ? await h.StagedAsync(adds: 1, deleted) : await h.AttemptingAsync(adds: 1, deleted);
        Touch(h, tx.File, "thumb");

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        tx.Transaction.IsReported.ShouldBeTrue();
        changeSets.Last.ShouldBe([I(tx.File), V(tx.File, "thumb"), I(deleted)], ignoreOrder: true);
        Touches(h).ShouldBeEmpty();

        // Its deletion says nothing yet, so the file is still served.
        (h.WhereIs(deleted), h.Kinds(tx)).ShouldBe(("files", "ADS"));

        // Another run says the same again, without a wait.
        await h.CommittedAsync(adds: 0, h.CreateFile());
        var now = h.UtcNow;
        h.Journal.StepHook = null;
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldContain(I(tx.File));
        changeSets.Last.ShouldContain(I(deleted));
        h.UtcNow.ShouldBe(now);

        await FinishAsync(h, tx, ending, isReported: true);

        // A rollback after the report removes nothing by itself: a chain may hold the file.
        h.WhereIs(tx.File).ShouldBe("files");

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        ChangeSetLine[] expected = ending switch
        {
            "committed" => [T(tx.File), D(deleted)],
            "lost" => [I(tx.File), I(deleted)],
            _ => [D(tx.File), R(deleted)],
        };

        changeSets.Last.Where(line => line.FileGuid == tx.File || line.FileGuid == deleted).ShouldBe(expected, ignoreOrder: true);
        h.WhereIs(tx.File).ShouldBe(ending is "rolled back" ? "retained" : "files");
    }

    [TestMethod]
    public async Task Run_CancelledDuringTheWait_MakesNoCut_AndMarksNothing()
    {
        await using var h = await CreateUnderPolicyAsync();
        var tx = await h.StagedAsync();
        using var cancellation = new CancellationTokenSource();

        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagedNoted)
                cancellation.Cancel();
        };

        var result = await h.RunAsync(RepoRunCutOff.None, cancellation.Token);

        (result.Outcome, result.HasCut, tx.Transaction.IsReported).ShouldBe((RepoRunStepsOutcome.Canceled, false, false));

        // The rollback of a marked transaction would be sent through the next run, and would leave the file.
        await h.RollBackToEndAsync(tx);
        h.WhereIs(tx.File).ShouldBe("gone");
    }

    [TestMethod]
    public async Task Run_WhoseSessionEndsBeforeTheNote_Ends_AndMakesNoCut()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        await h.CommittedAsync(adds: 1);

        h.At(RepoHousekeepingStep.LostFilesTested, () => h.Owner.JournalSession!.End(JournalSessionEndReason.FlushFailed));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.HasCut, changeSets.All.Count).ShouldBe((RepoRunStepsOutcome.Failed, false, 0));
    }

    // The files that are left out

    [TestMethod]
    [DataRow(Adding.NotStaged)]
    [DataRow(Adding.StagedAfterTheNote)]
    [DataRow(Adding.RollingBack)]
    public async Task FileOfAnUnreportedTransaction_IsLeftOut_WithItsTouch_AndItsDeletionIsCarried(Adding adding)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        EndEachWait(h);

        // Two files, so that the transaction itself can be told to be unreported by one that nothing else names.
        var tx = await h.OpenAsync(adds: 2, h.CreateFile());
        await h.CommittedAsync(adds: 0, tx.File);
        string lost = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Delete(tx.File));
        string touch = Touch(h, tx.File, "thumb");
        IDisposable? hold = null;

        if (adding is Adding.StagedAfterTheNote)
        {
            h.At(RepoHousekeepingStep.StagedAwaited, () => StageAsync(h, tx).WaitAsync(Timeout).GetAwaiter().GetResult());
        }
        else if (adding is Adding.RollingBack)
        {
            hold = h.HoldGroup(tx.File);
            await RollBackAsync(h, tx, JournalRollbackOutcome.Unfinished);
        }

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.All.ShouldBeEmpty();
        tx.Transaction.IsReported.ShouldBeFalse();
        h.WhereIs(tx.File).ShouldBe(adding is Adding.RollingBack ? "files, marked" : "files");
        h.ReleasedDeletions().ShouldBe([tx.File]);
        Touches(h).ShouldBe([touch]);

        // The lost file counts as reported all the same: the file is reported with the transaction that is adding it. A file whose group is marked as deleted
        // is gone, and so is a lost file that lists nothing else.
        h.LostFiles().ShouldBe(adding is Adding.RollingBack ? [] : [lost.Replace(".lost", ".reported", StringComparison.Ordinal)]);

        hold?.Dispose();
    }

    [TestMethod]
    public async Task FileOfATransactionThatIsNotInMemory_AndWasNeverStaged_IsLeftOut_AndItsDeletionIsCarried()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (file, other) = (h.CreateFile(), h.CreateFile());
        var id = JournalTransactionId.Create();

        // The lines of an instance that had lost the lock, in a segment that it created above the owner's active one.
        h.WriteSegment(3, JournalSegmentLine.Add(id, file), JournalSegmentLine.Add(id, other));
        var committed = await h.CommittedAsync(adds: 1, file);

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).AbandonedRolledBack.ShouldBe(1);

        changeSets.Last.ShouldBe([T(committed.File)]);
        (h.WhereIs(file), h.WhereIs(other)).ShouldBe(("files", "files"));
        h.ReleasedDeletions().ShouldBe([file]);
    }

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.Cut))]
    [DataRow(nameof(RepoHousekeepingStep.InputRead))]
    [DataRow(nameof(RepoHousekeepingStep.UnresolvedFilesMapped))]
    [DataRow(nameof(RepoHousekeepingStep.DeletionsCarriedOut))]
    [DataRow(nameof(RepoHousekeepingStep.ReportCompleted))]
    public async Task Transaction_ThatFinishesAfterTheCut_IsUnreportedToTheDeletionStepTheReportAndTheTidyAlike(string at)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.OpenAsync(adds: 2);

        await h.CommittedAsync(adds: 0, tx.File);
        string touch = Touch(h, tx.File, "thumb");

        h.At(Enum.Parse<RepoHousekeepingStep>(at), () => CommitAsync(h, tx).WaitAsync(Timeout).GetAwaiter().GetResult());
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        // By the cut nobody had reported it, so its file stays where it is, whatever the journal says of the transaction now.
        changeSets.All.ShouldBeEmpty();
        h.WhereIs(tx.File).ShouldBe("files");
        h.ReleasedDeletions().ShouldBe([tx.File]);
        Touches(h).ShouldBe([touch]);

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([D(tx.File), V(tx.File, "thumb"), T(tx.Added[1])], ignoreOrder: true);
        h.WhereIs(tx.File).ShouldBe("retained");
        Touches(h).ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileWhoseAddBeganAfterTheCut_IsLeftOut_AndItsTouchStays_AlsoIfTheAddHasFinished(bool isCommitted)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var before = await h.CommittedAsync(adds: 1);
        Tx? tx = null;
        string? touch = null;

        // After the cut and before the run lists the touches, so that the run finds a touch of a file that nothing in its input names.
        h.At(RepoHousekeepingStep.Cut, () =>
        {
            tx = (isCommitted ? h.CommittedAsync(adds: 1) : h.OpenAsync(adds: 1)).WaitAsync(Timeout).GetAwaiter().GetResult();
            touch = Touch(h, tx.File, "thumb");
        });

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([T(before.File)]);
        Touches(h).ShouldBe([touch.ShouldNotBeNull()]);

        if (!isCommitted)
            await CommitAsync(h, tx!);

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([T(tx!.File), V(tx.File, "thumb")]);
        Touches(h).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task FileThatIsDeletedInTheInput_AndWhoseAddBeganAfterTheCut_IsLeftOut_AndItsDeletionIsCarried()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var file = h.CreateFile();
        await h.CommittedAsync(adds: 0, file);

        // The journal alone: whatever brings the two about, the deletion step and the report say the same of the file.
        h.At(RepoHousekeepingStep.Cut, () => h.Journal.AddAsync(h.Journal.Begin(), file).AsTask().WaitAsync(Timeout).GetAwaiter().GetResult());
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.All.ShouldBeEmpty();
        (h.WhereIs(file), h.ReleasedDeletions().ShouldHaveSingleItem()).ShouldBe(("files", file));
    }

    [TestMethod]
    public async Task WatchOfTheAddsAfterTheCut_IsStoppedWhenTheRunEnds()
    {
        await using var h = await CreateUnderPolicyAsync();
        JournalAddWatch? watch = null;
        Tx? during = null;

        h.At(RepoHousekeepingStep.ReportCommitted, () => watch = h.Run.AddsSinceCut);
        h.At(RepoHousekeepingStep.Cut, () => during = h.OpenAsync(adds: 1).WaitAsync(Timeout).GetAwaiter().GetResult());
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        var after = await h.OpenAsync(adds: 1);

        watch.ShouldNotBeNull().Contains(during!.File).ShouldBeTrue();
        watch.Contains(after.File).ShouldBeFalse();
    }

    // The lost files that are tidied away

    [TestMethod]
    public async Task LostFile_WhoseFileIsMovedToTheRetainedDirectory_IsTidiedAway()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 1);

        // The first run writes the lost file. The second flags every lost file once, as the first map of a session that finds one does.
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.LostFiles().Count.ShouldBe(1);

        await h.CommittedAsync(adds: 0, tx.File);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([D(tx.File)]);
        h.WhereIs(tx.File).ShouldBe("retained");
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task LostFile_OfADamagedWaitingFile_IsTidiedAway_WhenALaterWaitingFileOfTheRunDeletesItsFile()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var file = h.CreateFile();

        h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow, 7), [.. RecordContent(JournalLine.Keep(file)), .. "garbage\n"u8]);
        h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow + Second, 8), RecordContent(JournalLine.Delete(file)));
        h.NoteWaitingDays();

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([D(file)]);
        h.WhereIs(file).ShouldBe("retained");
        h.LostFiles().ShouldBeEmpty();
    }

    // The test of the lost files

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostFileThatCannotBeRead_StopsTheRunBeforeTheNoteAndTheCut(bool isReported)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var file = h.CreateFile();
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported, JournalLine.Add(file));

        var deleted = h.CreateFile();
        await h.CommittedAsync(adds: 0, deleted);
        var staged = await h.StagedAsync();
        var journal = h.JournalFiles();
        var steps = h.RecordSteps();

        h.At(RepoHousekeepingStep.LostFileTesting, () => throw new IOException("Something holds the file."));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.HasCut, result.UnreadableLostFiles).ShouldBe((RepoRunStepsOutcome.NotSealed, false, 1));
        result.NotSealed.ShouldBe(NotSealedReason.LostFileUnreadable);
        steps.ShouldNotContain(RepoHousekeepingStep.StagedAwaited);
        (h.WhereIs(deleted), staged.Transaction.IsReported, changeSets.All.Count).ShouldBe(("files", false, 0));
        h.JournalFiles().ShouldBe(journal);

        // The run that can read it says everything.
        await h.RollBackToEndAsync(staged);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe(isReported ? [D(deleted)] : [D(deleted), I(file)], ignoreOrder: true);
    }

    [TestMethod]
    public async Task LostFiles_AreTestedOnce_AndNeitherDamageNorAFileThatHasGoneStopsTheRun()
    {
        var resolver = new TestFileResolver();
        await using var h = await CreateUnderPolicyAsync(resolver: resolver);
        var changeSets = new SealedChangeSets(h);
        var (old, young, damaged) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(old));
        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(young));
        await h.CommittedAsync(adds: 1);

        // The second step has read each of them, for the one that is due.
        var steps = h.RecordSteps();
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        steps.ShouldContain(RepoHousekeepingStep.LostFilesTested);
        steps.ShouldNotContain(RepoHousekeepingStep.LostFileTesting);
        changeSets.Last.ShouldContain(R(old));
        changeSets.Last.ShouldContain(I(young));

        // With none due it reads none.
        string gone = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(h.CreateFile()));
        string broken = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(damaged));
        File.AppendAllText(PathOf(h, broken), "garbage\n");
        await h.CommittedAsync(adds: 1);

        h.Run.StepHook = (step, name) =>
        {
            if (step is RepoHousekeepingStep.LostFileTesting && name == gone)
                File.Delete(PathOf(h, gone));
        };

        steps = h.RecordSteps();
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).DamagedLostFiles.ShouldBe(1);

        steps.Count(step => step is RepoHousekeepingStep.LostFileTesting).ShouldBe(3);
        changeSets.Last.ShouldContain(I(damaged));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostFileThatCannotBeReadAfterTheCut_StopsTheRunBeforeItHasActedOnAnything(bool isOfALateCommit)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var tx = await h.LostAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        if (isOfALateCommit)
            await h.CommitLateAsync(tx);

        var deleted = h.CreateFile();
        await h.CommittedAsync(adds: 0, deleted);

        h.At(
            isOfALateCommit ? RepoHousekeepingStep.LostFileOpening : RepoHousekeepingStep.LostFileMapping,
            () => throw new IOException("Something holds the file."));

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.HasCut, result.UnreadableLostFiles).ShouldBe((RepoRunStepsOutcome.NotSealed, true, 1));
        (result.NotSealed, h.WhereIs(deleted), changeSets.All.Count).ShouldBe((NotSealedReason.LostFileUnreadable, "files", 1));

        // Nothing was consumed: the next run reads the same input again.
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe(isOfALateCommit ? [D(deleted), T(tx.File)] : [D(deleted)], ignoreOrder: true);
    }

    [TestMethod]
    public async Task LostFileOfTheRunItself_ThatCannotBeReadAgain_StopsTheRunBeforeItHasActedOnAnything()
    {
        // One line in memory, so that the lines of the lost transaction are in a temporary file when the map is built.
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = 1 });
        var changeSets = new SealedChangeSets(h);
        var deleted = h.CreateFile();
        await h.CommittedAsync(adds: 0, deleted);
        var tx = await h.LostAsync(adds: 3);

        h.At(RepoHousekeepingStep.LostFileMapping, () => throw new IOException("Something holds the file."));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.HasCut, h.WhereIs(deleted), changeSets.All.Count).ShouldBe((RepoRunStepsOutcome.NotSealed, true, "files", 0));
        h.LostFiles().ShouldBeEmpty();

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe([D(deleted), .. tx.Added.Select(I)], ignoreOrder: true);
    }

    // The commit of the lines

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.StagedAwaited), false)]
    [DataRow(nameof(RepoHousekeepingStep.DeletionsCarriedOut), true)]
    public async Task Run_ConfirmsOwnershipAfterTheWait_AndBeforeTheReport_AndStopsWhenItIsNotTheOwner(string lostAfter, bool hasCut)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var committed = await h.CommittedAsync(adds: 1);

        h.At(Enum.Parse<RepoHousekeepingStep>(lostAfter), () => RepoOwnerTestHarness.FailNextProbe(h.Owner));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.HasCut, changeSets.All.Count).ShouldBe((RepoRunStepsOutcome.OwnershipLost, hasCut, 0));

        h.Run.StepHook = null;
        await h.Owner.EnsureLockAsync();
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        changeSets.Last.ShouldBe([T(committed.File)]);
    }

    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.ReportCompleted))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetWriting))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetWritten))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetFlushed))]
    public async Task Report_WhoseLinesAreNotCommitted_StopsTheRun_AndTheNextRunSaysTheSameAgain(string failsAt)
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);
        var (deleted, kept, listed) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        var committed = await h.CommittedAsync(adds: 1, deleted);
        var tx = await h.LostAsync(adds: 1);
        string lost = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(listed));
        string touch = Touch(h, committed.File, "thumb");
        WriteWaiting(h, JournalLine.Keep(kept));

        h.At(Enum.Parse<RepoHousekeepingStep>(failsAt), () => throw new IOException("The volume is full."));
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.Sealed).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.ChangeSetNotCommitted, null));
        result.Error.ShouldNotBeNull().Message.ShouldBe("The volume is full.");
        (result.MadeItsSteps, result.CarryNumber, result.LostFilesWritten).ShouldBe((true, null, 0));

        // Nothing of the input is consumed, no lost file is renamed and no touch removed, and no temporary file is left.
        h.LostFiles().ShouldBe([lost]);
        Touches(h).ShouldBe([touch]);
        h.WaitingFiles().Count.ShouldBe(1);
        h.JournalFiles().ShouldAllBe(name => name.EndsWith(".log", StringComparison.Ordinal) || name.EndsWith(".carry", StringComparison.Ordinal));
        SealedChangeSets.FileNames(h).ShouldBeEmpty();
        h.Kinds(tx).ShouldBe("ASL");

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldBe([D(deleted), T(committed.File), V(committed.File, "thumb"), I(tx.File), I(listed), R(kept)], ignoreOrder: true);
        h.LostFiles().ShouldAllBe(name => name.EndsWith(".reported", StringComparison.Ordinal));
        (h.LostFiles().Count, Touches(h).Count, h.WaitingFiles().Count).ShouldBe((2, 0, 0));
    }

    [TestMethod]
    public async Task Report_ThatIsNotReadToItsEnd_LeavesNoTemporaryFile()
    {
        // One entry in memory, so that the report is on disk.
        var options = new RepoHousekeepingOptions { Report = new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 } };
        await using var h = await CreateUnderPolicyAsync(options);
        await h.CommittedAsync(adds: 5);
        int temporaryFiles = 0;

        // The first line of the report has been read by then.
        h.At(RepoHousekeepingStep.ChangeSetWriting, () =>
        {
            temporaryFiles = CountTemporaryFiles();
            throw new IOException("The volume is full.");
        });

        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.NotSealed);

        temporaryFiles.ShouldBeGreaterThan(0);
        CountTemporaryFiles().ShouldBe(0);

        int CountTemporaryFiles() =>
            h.JournalFiles().Count(name => !name.EndsWith(".log", StringComparison.Ordinal) && !name.EndsWith(".carry", StringComparison.Ordinal));
    }

    // Interruptions

    // A run is stopped at each of its steps in turn, and a run of the same owner follows, or a session start and a run. The reports that were committed say
    // the same of every file in the end as those of a run that was not stopped: whatever was not reported is still there to be read again, and what is
    // reported twice is reported alike.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Run_InterruptedAtAnyStep_LosesNothingOfItsReport(bool restarts)
    {
        var steps = new List<RepoHousekeepingStep>();
        string expected = await ReportAsync(null, restarts, steps);

        steps = [.. steps.Distinct()];

        RepoHousekeepingStep[] own =
        [
            RepoHousekeepingStep.LostFileTesting, RepoHousekeepingStep.LostFilesTested, RepoHousekeepingStep.StagedAwaited, RepoHousekeepingStep.LostFileOpening,
            RepoHousekeepingStep.LostFileMapping, RepoHousekeepingStep.WaitingFileOpening, RepoHousekeepingStep.ReportCompleted,
            RepoHousekeepingStep.ChangeSetWriting, RepoHousekeepingStep.ChangeSetWritten, RepoHousekeepingStep.ChangeSetFlushed,
            RepoHousekeepingStep.ChangeSetMoved, RepoHousekeepingStep.ChangeSetCommitted, RepoHousekeepingStep.SequenceFileReady,
            RepoHousekeepingStep.SequenceFileMoved, RepoHousekeepingStep.ReportCommitted, RepoHousekeepingStep.CarryMoved,
            RepoHousekeepingStep.LostFileRenamingToReported, RepoHousekeepingStep.TouchRemoving,
        ];

        own.ShouldBeSubsetOf(steps);

        foreach (var step in steps)
            (await ReportAsync(step, restarts, [])).ShouldBe(expected, $"interrupted at {step}");
    }

    // What the committed reports say of a workload in the end, with the run of it stopped at a step if one is given.
    private static async Task<string> ReportAsync(RepoHousekeepingStep? interruptAt, bool restarts, List<RepoHousekeepingStep> steps)
    {
        var h = await CreateUnderPolicyAsync();

        try
        {
            var changeSets = new SealedChangeSets(h);
            EndEachWait(h);

            var names = new Dictionary<Guid, string>();

            var late = await h.LostAsync(adds: 1, Name("late.del", h.CreateFile()));
            Name("late.add", late.File);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            await h.CommitLateAsync(late);

            var committed = await h.CommittedAsync(adds: 1, Name("committed.del", h.CreateFile()));
            Touch(h, Name("committed.add", committed.File), "thumb");
            Name("lost.add", (await h.LostAsync(adds: 1, Name("lost.del", h.CreateFile()))).File);
            Name("rolledBack.add", (await h.RolledBackAfterReportAsync(adds: 1, Name("rolledBack.del", h.CreateFile()))).File);
            Name("staged.add", (await h.StagedAsync()).File);

            var open = await h.OpenAsync();
            await h.CommittedAsync(adds: 0, Name("open.add", open.File));
            WriteWaiting(h, JournalLine.Delete(Name("waiting.del", h.CreateFile())), JournalLine.Keep(Name("waiting.keep", h.CreateFile())));
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(Name("listed", h.CreateFile())));

            if (interruptAt is { } step)
            {
                h.CrashAt(step);
                await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
                h.Run.StepHook = null;
            }
            else
            {
                h.Run.StepHook = (reached, _) => steps.Add(reached);
                await h.RunToCompletionAsync(RepoRunCutOff.None);
                h.Run.StepHook = null;
            }

            if (restarts)
                h = await h.RestartAsync();

            EndEachWait(h);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            await h.RunToCompletionAsync(RepoRunCutOff.None);

            h.LostFiles().ShouldAllBe(name => name.EndsWith(".reported", StringComparison.Ordinal));
            Touches(h).ShouldBeEmpty();

            // Whatever a run left behind, the change sets make one row, each naming the one before it, and the file that names the last one does.
            changeSets.ShouldMakeOneRow();
            SealedChangeSets.FileNames(h).ShouldAllBe(name => name.EndsWith(".changes", StringComparison.Ordinal));

            // The last line that says what a file is, and every variant that was reported.
            var last = new Dictionary<Guid, char>();
            var variants = new HashSet<string>();

            foreach (var line in changeSets.All.SelectMany(c => c.Lines))
            {
                if (line.VariantId is { } variantId)
                    variants.Add($"{names[line.FileGuid]} V {variantId}");
                else
                    last[line.FileGuid] = (char)line.Kind;
            }

            return string.Join(", ", last.Select(l => $"{names[l.Key]} {l.Value}").Concat(variants).Order(StringComparer.Ordinal));

            Guid Name(string name, Guid file)
            {
                names.Add(file, name);
                return file;
            }
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    private static ChangeSetLine T(Guid file) => ChangeSetLine.Added(file);

    private static ChangeSetLine I(Guid file) => ChangeSetLine.Indeterminate(file);

    private static ChangeSetLine R(Guid file) => ChangeSetLine.Resolved(file);

    private static ChangeSetLine D(Guid file) => ChangeSetLine.Deleted(file);

    private static ChangeSetLine V(Guid file, string variantId) => ChangeSetLine.VariantChanged(file, variantId);

    private static string PathOf(RepoHousekeepingTestHarness h, string lostFile)
    {
        return h.Directory.LostDirectory.CombineFile(lostFile, PathOptions.None).PathExport;
    }

    // The touch of a variant operation on a file, by its name.
    private static string Touch(RepoHousekeepingTestHarness h, Guid file, string variantId)
    {
        var touch = TouchMarker.ForVariant(file, variantId);
        h.Layout.Touched.TryCreate(touch).ShouldBeTrue();

        return touch.ToString();
    }

    private static List<string> Touches(RepoHousekeepingTestHarness h)
    {
        var touches = new List<TouchMarker>();
        h.Layout.Touched.List(touches);

        return [.. touches.Select(t => t.ToString()).Order(StringComparer.Ordinal)];
    }

    private static void WriteWaiting(RepoHousekeepingTestHarness h, params JournalLine[] lines)
    {
        h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow, 7), RecordContent(lines));
        h.NoteWaitingDays();
    }

    // Moves the clock past the wait as soon as a run has noted the staged transactions, so that one that stays staged costs no real time.
    private static void EndEachWait(RepoHousekeepingTestHarness h)
    {
        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagedNoted)
                h.Time.Advance(JournalEngine.StagedWait);
        };
    }

    private static async Task StageAsync(RepoHousekeepingTestHarness h, Tx tx)
    {
        (await h.Journal.StageAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
    }

    private static async Task CommitAsync(RepoHousekeepingTestHarness h, Tx tx)
    {
        (await h.Journal.StageAndBeginAttemptAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        (await h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
    }

    private static async Task RollBackAsync(RepoHousekeepingTestHarness h, Tx tx, JournalRollbackOutcome expected)
    {
        (await h.Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(expected);
    }

    // Finishes a staged transaction: one whose database commit is in flight as committed or lost, and one without an attempt as rolled back.
    private static async Task FinishAsync(RepoHousekeepingTestHarness h, Tx tx, string ending, bool isReported = false)
    {
        if (ending is "committed")
        {
            (await h.Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
            return;
        }

        var outcome = (await h.Journal.RollbackAsync(tx.Transaction)).Outcome;

        // A group that something outside the process holds open for a moment is left to the first step of a run (see FinishRollbacksAsync).
        if (ending is "rolled back" && !isReported)
            outcome.ShouldBeOneOf(JournalRollbackOutcome.RolledBack, JournalRollbackOutcome.Unfinished);
        else
            outcome.ShouldBe(ending is "lost" ? JournalRollbackOutcome.BecameLost : JournalRollbackOutcome.SentThroughRun);
    }
}
