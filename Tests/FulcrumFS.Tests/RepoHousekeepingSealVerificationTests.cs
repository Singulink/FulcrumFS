using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// More of what the seal does where something stands in its way (see RepoHousekeepingSealReviewTests): what is said of backups that stand still, a backup/seq that
// is behind, a group that could not be listed, and random histories of these.
[PrefixTestClass]
public sealed class RepoHousekeepingSealVerificationTests
{
    private static readonly RepoHousekeepingOptions _shortWait = new() { SealFileWait = TimeSpan.FromMilliseconds(60) };

    // What is said of backups that stand still

    // Without that its state would be that of a target that only waits for the next run.
    [TestMethod]
    public async Task TargetThatGetsNoBaseForItsNumber_SaysWhy_AndIsAskedAgainByEveryRun()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Work.HighestRun = (_, _) => Task.FromResult(RepoBackupTargets.MaxHighestRun + 1);

        var result = await Over(h.Repo, h.Owner).Run.RunAsync();

        var status = result.Targets.Single();
        status.Failure.ShouldNotBeNull($"outcome {result.Outcome}, state {status.State}").Message.ShouldContain("run number 5000000000");
        (result.Outcome, status.State).ShouldBe((FileRepoRunOutcome.Completed, BackupTargetState.Failed));

        // It is no reason for a run by itself, and a run that is made asks it again.
        h.Targets.IsRunDue.ShouldBeFalse();
        h.Work.HighestRun = (_, _) => Task.FromResult(7L);
        (await Over(h.Repo, h.Owner).Run.RunAsync()).SealedRun.ShouldBe(8);
        await h.WaitForStateAsync("local", BackupTargetState.UpToDate);
        h.StatusOf("local").Failure.ShouldBeNull();
    }

    // A target lacks a change set, and the run cannot find out which is the last.
    [TestMethod]
    public async Task LastNumberThatCannotBeRead_IsInTheResult_AlsoOfARunWithNothingToReport()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);
        await run.Run.RunAsync();
        await h.WaitAsync(1);

        h.Work.Script("local", _ => throw new IOException("The target is full."));
        await run.CommittedAsync(adds: 1);
        await run.Run.RunAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").Failure is not null);
        await h.Owner.DisposeAsync();

        h.Work.Script("local", null);
        await File.WriteAllTextAsync(h.Repo.Layout.Backup.SequenceFile.PathExport, "garbage\n");
        await h.OpenOwnerAsync();
        run = Over(h.Repo, h.Owner);

        var result = await run.Run.RunAsync();
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(1);

        (result.Outcome, result.NotSealed).ShouldBe((FileRepoRunOutcome.NotSealed, NotSealedReason.LastChangeSetUnreadable));
        result.Failure.ShouldBeOfType<InvalidDataException>().Message.ShouldContain("Restore the file from a copy");

        // It goes on with the target as soon as the file is out of the way.
        h.Repo.Layout.Backup.SequenceFile.Delete();
        (await run.Run.RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await h.WaitAsync(2);
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(2);
    }

    // The ownership

    [TestMethod]
    [DataRow("cursor")]
    [DataRow("group")]
    public async Task LossOfOwnership_WhileTheRunMakesSureOfItsSeal_IsALossOfOwnership_AndNoReasonOfTheSeal(string problem)
    {
        await using var h = await CreateUnderPolicyAsync(_shortWait);
        string target = RepoOwnerTestHarness.Policy.Targets[0].Id;
        var bad = await h.CommittedAsync(adds: 1);
        BackupTargetWorkTestHarness.WriteCursor(h.Owners, target, Guid.NewGuid(), 20);

        using (problem is "group"
            ? JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(bad.File))
            : File.Open(h.Layout.Backup.GetCursorFile(target).PathExport, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (problem is "group")
                (await h.RunAsync(RepoRunCutOff.None)).NotSealed.ShouldBe(NotSealedReason.GroupUnreadable);

            h.At(RepoHousekeepingStep.LostFilesTested, () => RepoOwnerTestHarness.FailNextProbe(h.Owner));
            var result = await h.RunAsync(RepoRunCutOff.None);

            (result.Outcome, result.NotSealed, result.HasCut).ShouldBe((RepoRunStepsOutcome.OwnershipLost, NotSealedReason.None, false));
        }
    }

    // Touches

    // The transaction was reported while it was staged, and stays staged. A variant of its file that changes after that is reported by a run that has nothing else
    // to do: one that made no cut for it would remove the touch in its last step, and nothing would ever report the change.
    [TestMethod]
    public async Task Touch_OfAFileWhoseTransactionWasReported_IsReported_BeforeItIsRemoved()
    {
        await using var h = await CreateUnderPolicyAsync();
        var changeSets = new SealedChangeSets(h);

        h.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagedNoted)
                h.Time.Advance(JournalEngine.StagedWait);
        };

        var tx = await h.AttemptingAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        tx.Transaction.IsReported.ShouldBeTrue();
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        var touch = TouchMarker.ForVariant(tx.File, "thumb");
        h.Layout.Touched.TryCreate(touch).ShouldBeTrue();
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        changeSets.Last.ShouldContain(ChangeSetLine.VariantChanged(tx.File, "thumb"));
        h.Layout.Touched.TryCreate(touch).ShouldBeTrue("the touch was removed once it had been reported");
    }

    // The session holds a transaction as lost for as long as no run has consumed its lines, and for those a run cuts anyway.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Touch_OfAFileOfALostTransaction_IsReportedWithTheTransaction(bool restarts)
    {
        var h = await CreateUnderPolicyAsync();

        try
        {
            var tx = await h.LostAsync(adds: 1);
            h.Layout.Touched.TryCreate(TouchMarker.ForVariant(tx.File, "thumb")).ShouldBeTrue();

            if (restarts)
                h = await h.RestartAsync();

            await h.RunToCompletionAsync(RepoRunCutOff.None);
            new SealedChangeSets(h).Last.ShouldBe([ChangeSetLine.Indeterminate(tx.File), ChangeSetLine.VariantChanged(tx.File, "thumb")]);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // The late sequence file

    // A run that seals nothing tries once, whether it cuts or not, and one that finds the file up to date writes nothing.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateSequenceFile_IsTriedOnceByEachRunThatSealsNothing_UntilItIsWritten(bool cuts)
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { SealFileWait = TimeSpan.FromSeconds(1) });
        var targets = h.Owner.BackupTargets;
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        (targets.IsSequenceFileUpTo(1), targets.IsSequenceFileUpTo(2)).ShouldBe((true, false));

        await h.CommittedAsync(adds: 1);

        using (Block(h.Layout))
        {
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed!.Value.Run.ShouldBe(2);
            targets.IsSequenceFileUpTo(2).ShouldBeFalse();
            (await CountTriesAsync()).ShouldBe(1);
        }

        targets.IsSequenceFileUpTo(2).ShouldBeFalse();
        (await CountTriesAsync()).ShouldBe(1);
        targets.IsSequenceFileUpTo(2).ShouldBeTrue();
        new SealedChangeSets(h).ShouldMakeOneRow();
        (await CountTriesAsync()).ShouldBe(0);

        // Another session knows nothing of it until a run has looked.
        await h.LoseAndRetakeLockAsync();
        await h.RolledBackAsync();
        h.At(RepoHousekeepingStep.LostFilesTested, () => targets.IsSequenceFileUpTo(1).ShouldBeFalse());
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        targets.IsSequenceFileUpTo(2).ShouldBeTrue();

        async Task<int> CountTriesAsync()
        {
            int tries = 0;

            if (cuts)
                await h.RolledBackAsync();

            h.Run.StepHook = (step, _) => tries += step is RepoHousekeepingStep.SequenceFileReady ? 1 : 0;
            var result = await h.RunToCompletionAsync(RepoRunCutOff.None);
            h.Run.StepHook = null;

            (result.HasCut, result.Sealed).ShouldBe((cuts, null));
            return tries;
        }
    }

    // What a reclaim must not do: once the change set that backup/seq does not name yet is gone, only the cursors name its number. With the cursor damaged, the
    // number is given out again. While seq names the change set, the same history is harmless.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ChangeSetDeletedWhileTheSequenceFileIsBehindIt_LeavesItsNumberToTheCursorsAlone(bool isLate)
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");
        await using var h = await CreateUnderPolicyAsync(_shortWait);
        string target = RepoOwnerTestHarness.Policy.Targets[0].Id;
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommittedAsync(adds: 1);

        using (isLate ? Block(h.Layout) : null)
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed!.Value.Run.ShouldBe(2);

        foreach (var file in h.Layout.Backup.ChangesDirectory.GetChildFiles().ToList())
            file.Delete();

        h.Layout.Backup.TargetsDirectory.Create();
        await File.WriteAllTextAsync(h.Layout.Backup.GetCursorFile(target).PathExport, "garbage\n");

        await using var second = await h.RestartAsync();
        await second.CommittedAsync(adds: 1);
        (await second.RunToCompletionAsync(RepoRunCutOff.None)).Sealed!.Value.Run.ShouldBe(isLate ? 2 : 3);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateSequenceFile_IsCaughtUp_ByARunThatSealsNothing_AlsoAfterARestart(bool restarts)
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Work.KeepEverything();
        var run = Over(h.Repo, h.Owner, _shortWait);
        var changeSets = new SealedChangeSets(h.Repo.Layout);
        await run.Run.RunAsync();
        await h.WaitAsync(1);
        await run.CommittedAsync(adds: 1);

        using (Block(h.Repo.Layout))
        {
            (await run.Run.RunAsync()).SealedRun.ShouldBe(2);
            await h.WaitAsync(2);

            // Idle runs commit nothing for it.
            for (int i = 0; i < 3; i++)
                (await run.Run.RunAsync()).SealedRun.ShouldBeNull();
        }

        (changeSets.All.Count, changeSets.InSequenceFile!.Value.Run).ShouldBe((2, 1));

        if (restarts)
        {
            await h.Owner.DisposeAsync();
            await h.OpenOwnerAsync();
            run = Over(h.Repo, h.Owner, _shortWait);
            h.Targets.NewestSealedRun.ShouldBe(2);

            // In a new session the first run that seals nothing reads the last number only to start work, after it would have written the file.
            await run.Run.RunAsync();
        }

        (await run.Run.RunAsync()).SealedRun.ShouldBeNull();
        changeSets.ShouldMakeOneRow();
    }

    // The change set is committed by then, and the next run reports the same once more under the next number.
    [TestMethod]
    public async Task Cancellation_WhileTheSequenceFileIsWaitedFor_EndsTheWait_AndConsumesNothing()
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");
        await using var h = await CreateUnderPolicyAsync();
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        var committed = await h.CommittedAsync(adds: 1);
        using var cancellation = new CancellationTokenSource();

        using (Block(h.Layout))
        {
            int tries = 0;

            h.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.SequenceFileReady)
                {
                    tries++;
                    cancellation.Cancel();
                }
            };

            var result = await h.RunAsync(RepoRunCutOff.None, cancellation.Token);
            h.Run.StepHook = null;
            (result.Outcome, result.CarryNumber, tries).ShouldBe((RepoRunStepsOutcome.Canceled, null, 1));
        }

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed!.Value.Run.ShouldBe(3);
        var changeSets = new SealedChangeSets(h);
        changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
        changeSets.ShouldMakeOneRow();
    }

    // The group that could not be listed

    [TestMethod]
    [DataRow("readable")]
    [DataRow("deleted by hand")]
    [DataRow("readable, and another is not")]
    [DataRow("restart")]
    public async Task GroupThatCouldNotBeListed_IsLeftBehind_OnceItCanBe(string then)
    {
        var h = await CreateUnderPolicyAsync();

        try
        {
            var tx = await h.CommittedAsync(adds: 3);
            var cuts = new List<bool>();

            using (JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(tx.Added[0])))
            {
                await RunAsync(3);
                cuts.ShouldBe([true, false, false]);

                if (then is "restart")
                {
                    h = await h.RestartAsync();
                    cuts.Clear();
                    await RunAsync(3);
                    cuts.ShouldBe([true, false, false]);
                }
            }

            if (then is "deleted by hand")
                h.Layout.GetGroupDirectory(tx.Added[0]).Delete(recursive: true);

            if (then is "readable, and another is not")
            {
                using (JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(tx.Added[1])))
                {
                    cuts.Clear();
                    await RunAsync(3);
                    cuts.ShouldBe([true, false, false]);
                }
            }

            await h.RunToCompletionAsync(RepoRunCutOff.None);
            new SealedChangeSets(h).Last.ShouldBe(tx.Added.Skip(then is "deleted by hand" ? 1 : 0).Select(ChangeSetLine.Added), ignoreOrder: true);

            async Task RunAsync(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    var result = await h.RunAsync(RepoRunCutOff.None);
                    result.NotSealed.ShouldBe(NotSealedReason.GroupUnreadable);
                    cuts.Add(result.HasCut);
                }
            }
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Before the cut a run that ends as not sealed has left everything where it was.
    [TestMethod]
    [DataRow("sequence")]
    [DataRow("group")]
    public async Task Run_ThatStopsBeforeItsCut_HasMovedConsumedAndTidiedNothing(string problem)
    {
        await using var h = await CreateUnderPolicyAsync(_shortWait);
        var (deleted, touched) = (h.CreateFile(), h.CreateFile());
        var bad = await h.CommittedAsync(adds: 1);
        string sequence = h.Layout.Backup.SequenceFile.PathExport;

        using (problem is "group" ? JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(bad.File)) : null)
        {
            if (problem is "group")
                (await h.RunAsync(RepoRunCutOff.None)).NotSealed.ShouldBe(NotSealedReason.GroupUnreadable);
            else
                await File.WriteAllTextAsync(sequence, "garbage\n");

            await h.CommittedAsync(adds: 0, deleted);
            var lost = await h.LostAsync();
            h.Layout.Touched.TryCreate(TouchMarker.ForVariant(touched, "thumb")).ShouldBeTrue();
            var (journal, lostFiles) = (h.JournalFiles(), h.LostFiles());

            var result = await h.RunAsync(RepoRunCutOff.None);

            (result.Outcome, result.HasCut, h.WhereIs(deleted)).ShouldBe((RepoRunStepsOutcome.NotSealed, false, "files"));
            h.JournalFiles().ShouldBe(journal);
            h.LostFiles().ShouldBe(lostFiles);
            h.Layout.Touched.TryCreate(TouchMarker.ForVariant(touched, "thumb")).ShouldBeFalse();

            if (problem is "sequence")
                File.Delete(sequence);

            bad = bad with { Added = [bad.File, lost.File] };
        }

        await h.RunToCompletionAsync(RepoRunCutOff.None);

        new SealedChangeSets(h).Last.ShouldBe(
            [
                ChangeSetLine.Added(bad.Added[0]), ChangeSetLine.Indeterminate(bad.Added[1]), ChangeSetLine.Deleted(deleted),
                ChangeSetLine.VariantChanged(touched, "thumb"),
            ],
            ignoreOrder: true);
    }

    // A targets directory that is lost while the instance runs: the worker knows its chain and goes on with it, and the report of the damage says so.
    [TestMethod]
    public async Task TargetsDirectoryLostInsideASession_KeepsTheChain()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);
        await run.Run.RunAsync();
        await h.WaitAsync(1);
        var chain = h.CursorOnDisk("local")!.ChainId;
        var raised = new List<RepoCorruptionInfo>();
        h.Owner.Events.CorruptionDetected = raised.Add;

        h.Repo.Layout.Backup.TargetsDirectory.Delete(recursive: true);
        await run.CommittedAsync(adds: 1);
        await run.Run.RunAsync();
        await h.WaitAsync(2);

        h.CursorOnDisk("local")!.ChainId.ShouldBe(chain);
        string message = raised.ShouldHaveSingleItem().Message;
        message.ShouldContain("knows the chains of the targets and goes on with them");
        message.ShouldNotContain("not written to any more");
    }

    // Random histories in which backup/seq is held for stretches, across restarts, runs that are stopped anywhere, and a stand-in for the reclaim that deletes
    // change sets which the target has. Each change set names the one that was really sealed before it, no number is used twice, nothing is missing, and the
    // target is never stopped.
    [TestMethod]
    [DataRow(1000)]
    [DataRow(2000)]
    [DataRow(3000)]
    public async Task RandomHistory_WithASequenceFileThatIsLate_AndChangeSetsThatAreReclaimed(int first)
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");
        int count = int.TryParse(Environment.GetEnvironmentVariable("SEAL_HISTORIES"), out int given) ? given : 4;
        int late = 0;
        int reclaimedLate = 0;

        for (int seed = first; seed < first + count; seed++)
        {
            var (l, r) = await MakeHistoryAsync(seed);
            (late, reclaimedLate) = (late + l, reclaimedLate + r);
        }

        // The histories come to what they are about.
        late.ShouldBeGreaterThan(0);
        reclaimedLate.ShouldBeGreaterThan(0);
    }

    private static async Task<(int Late, int ReclaimedLate)> MakeHistoryAsync(int seed)
    {
        var random = new Random(seed);
        await using var h = await BackupApplyTestHarness.CreateAsync();
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();

        var run = Over(h.Repo, h.Owner, _shortWait);
        var changeSets = new SealedChangeSets(h.Layout);
        var sealedSets = new SortedDictionary<long, SealedChangeSets.SealedChangeSet>();
        var last = BackupApplyTestHarness.Reference(1);
        var live = new List<Guid>();
        var added = new HashSet<Guid>();
        var deleted = new HashSet<Guid>();
        FileStream? block = null;
        int late = 0;
        int reclaimedLate = 0;

        for (int i = 0; i < 45; i++)
        {
            switch (random.Next(9))
            {
                case 0 or 1:
                    var tx = await run.CommittedAsync(adds: 1);
                    live.Add(tx.File);
                    added.Add(tx.File);
                    break;

                case 2 when live.Count > 0:
                    var file = live[random.Next(live.Count)];
                    live.Remove(file);
                    deleted.Add(file);
                    await run.CommittedAsync(adds: 0, file);
                    break;

                case 3 when h.Layout.Backup.SequenceFile.Exists && block is null:
                    block = Block(h.Layout);
                    break;

                case 4 when random.Next(2) is 0:
                    block?.Dispose();
                    block = null;
                    break;

                case 5:
                    await InterruptAsync();
                    break;

                case 6:
                    await RestartAsync();
                    break;

                case 7:
                    Reclaim();
                    break;

                default:
                    await run.Run.RunAsync();
                    await h.WaitForTheEndAsync();
                    break;
            }

            Note();

            if (sealedSets.Count > 0 && changeSets.InSequenceFile?.Run < last.Run)
                late++;
        }

        block?.Dispose();

        for (int i = 0; i < 5; i++)
        {
            var result = await run.Run.RunAsync();
            result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"seed {seed}: {result.Failure}");
            await h.WaitForTheEndAsync();
            Note();
        }

        for (int i = 0; i < 40 && h.Status.State is not BackupTargetState.UpToDate; i++)
        {
            await Task.Delay(50);
            await run.Run.RunAsync();
            await h.WaitForTheEndAsync();
        }

        h.Status.State.ShouldBe(BackupTargetState.UpToDate, $"seed {seed}: {h.Status.Failure}");

        if (sealedSets.Count > 0)
        {
            h.ReadCursor().AsOf.ShouldBe(last, $"seed {seed}");
            changeSets.InSequenceFile.ShouldBe(last, $"seed {seed}");
        }

        var lines = sealedSets.Values.SelectMany(c => c.Lines).ToList();
        var gone = lines.Where(l => l.Kind is ChangeSetLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();
        gone.SetEquals(deleted).ShouldBeTrue($"seed {seed}: deletions");
        added.Except(gone).Except(lines.Where(l => l.Kind is ChangeSetLineKind.Added).Select(l => l.FileGuid)).ShouldBeEmpty($"seed {seed}: adds");
        added.Except(BackupApplyTestHarness.GroupsOf(await h.ReadChainAsync()).Keys).ShouldBeEmpty($"seed {seed}: adds that the chain lacks");
        live.ShouldAllBe(f => run.WhereIs(f) == "files", $"seed {seed}");

        return (late, reclaimedLate);

        void Note()
        {
            foreach (var changeSet in changeSets.All)
            {
                var reference = changeSet.Header.Reference;

                if (sealedSets.TryGetValue(reference.Run, out var known))
                {
                    known.Header.Reference.ShouldBe(reference, $"seed {seed}: a number was used twice");
                    continue;
                }

                reference.Run.ShouldBeGreaterThan(last.Run, $"seed {seed}: a number went back");
                changeSet.Header.Previous.ShouldBe(last, $"seed {seed}: {reference} does not name the one before it");
                sealedSets.Add(reference.Run, changeSet);
                last = reference;
            }

            h.Status.State.ShouldNotBe(BackupTargetState.Stopped, $"seed {seed}: {h.Status.Failure}");

            // What a reclaim goes by never says of the file that it names a run which it does not.
            long onDisk = changeSets.InSequenceFile?.Run ?? 0;
            h.Owner.BackupTargets.IsSequenceFileUpTo(onDisk + 1).ShouldBeFalse($"seed {seed}: backup/seq names {onDisk}");
        }

        // Deletes what the cursor covers, from the oldest on. The files are looked at right before, while no pass runs.
        void Reclaim()
        {
            if (h.Status.State is BackupTargetState.ApplyRunning)
                return;

            long through = h.ReadCursor().AsOf.Run;
            long inSequenceFile = changeSets.InSequenceFile?.Run ?? 0;

            foreach (var changeSet in changeSets.All.Where(c => c.Header.Reference.Run <= through))
            {
                h.Layout.Backup.GetChangeSetFile(changeSet.Header.Reference.Run).Delete();

                if (changeSet.Header.Reference.Run > inSequenceFile)
                    reclaimedLate++;
            }
        }

        async Task RestartAsync()
        {
            await h.OpenOwnerAsync();
            run = Over(h.Repo, h.Owner, _shortWait);
        }

        async Task InterruptAsync()
        {
            int countdown = random.Next(1, 40);
            int kind = random.Next(4);
            using var cancellation = new CancellationTokenSource();
            bool crashed = false;

            run.Run.StepHook = (_, _) =>
            {
                if (crashed)
                    throw new SimulatedCrashException();

                if (--countdown is not 0)
                    return;

                switch (kind)
                {
                    case 0:
                        crashed = true;
                        throw new SimulatedCrashException();
                    case 1:
                        throw new IOException("A write failed.");
                    case 2:
                        RepoOwnerTestHarness.FailNextProbe(h.Owner);
                        break;
                    default:
                        cancellation.Cancel();
                        break;
                }
            };

            try
            {
                await run.RunAsync(RepoRunCutOff.None, cancellation.Token);
            }
            catch (SimulatedCrashException)
            {
            }

            run.Run.StepHook = null;
            h.Owner.StepHook = null;

            if (crashed)
                await RestartAsync();

            await h.Owner.EnsureLockAsync();
        }
    }

    // Keeps backup/seq from being replaced, and lets it be read.
    private static FileStream Block(RepoLayout layout)
    {
        return File.Open(layout.Backup.SequenceFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }
}
