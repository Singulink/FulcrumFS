using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// What the seal does where something stands in its way for longer than a moment (the plan's 7.1 and 9.2): what must not pile up meanwhile, and what is said
// about it. And random histories of real seals that feed the real work on a target.
[PrefixTestClass]
public sealed class RepoHousekeepingSealReviewTests
{
    // For what a test makes run out.
    private static readonly RepoHousekeepingOptions _shortWait = new() { SealFileWait = TimeSpan.FromMilliseconds(100) };

    // What stops every seal

    // It is found before the cut. After it, each run would close one more segment under a carry that is never put in place, which is what the plan's 7.1 has the
    // lost files tested before the cut for.
    [TestMethod]
    [DataRow("damaged sequence file")]
    [DataRow("damaged newest change set")]
    [DataRow("held cursor")]
    public async Task LastNumberThatCannotBeRead_DoesNotPileUpSegments_AndSaysWhatToDo(string problem)
    {
        await using var h = await CreateUnderPolicyAsync(_shortWait);
        var backup = h.Layout.Backup;
        backup.ChangesDirectory.Create();
        FileStream? held = null;

        if (problem is "damaged sequence file")
        {
            File.WriteAllText(backup.SequenceFile.PathExport, "garbage\n");
        }
        else if (problem is "damaged newest change set")
        {
            File.WriteAllText(backup.GetChangeSetFile(6).PathExport, "garbage\n");
        }
        else
        {
            string target = RepoOwnerTestHarness.Policy.Targets[0].Id;
            BackupTargetWorkTestHarness.WriteCursor(h.Owners, target, Guid.NewGuid(), 20);
            held = File.Open(backup.GetCursorFile(target).PathExport, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        await h.CommittedAsync(adds: 1);
        var counts = new List<int>();

        using (held)
        {
            // Nothing happens between the runs.
            for (int i = 0; i < 6; i++)
            {
                var result = await h.RunAsync(RepoRunCutOff.None);
                counts.Add(h.JournalFiles().Count);

                (result.Outcome, result.NotSealed, result.HasCut)
                    .ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.LastChangeSetUnreadable, false));

                // Which file it is, and what can be done.
                string message = result.Error.ShouldNotBeNull().Message;
                message.ShouldContain(problem is "damaged newest change set" ? "0000000006.changes" : problem is "held cursor" ? "targets" : "seq");
                message.ShouldContain(problem is "held cursor" ? "look for what keeps the files" : "Restore the file from a copy");
            }
        }

        counts.Distinct().Count().ShouldBe(1, $"files in journal/ after each run: {string.Join(", ", counts)}");
    }

    // As the writers of the policy and of a cursor do, the seal tries again for the access wait.
    [TestMethod]
    public async Task SequenceFileThatAReaderHoldsForAMoment_DoesNotStopTheSeal()
    {
        await using var h = await CreateUnderPolicyAsync();
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommittedAsync(adds: 1);

        Task? release = null;

        h.At(RepoHousekeepingStep.SequenceFileReady, () =>
        {
            var reader = File.Open(h.Layout.Backup.SequenceFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read);

            release = Task.Run(async () =>
            {
                await Task.Delay(100);
                await reader.DisposeAsync();
            });
        });

        var result = await h.RunAsync(RepoRunCutOff.None);
        await release!;

        result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, $"{result.Error}; change sets: {string.Join(", ", SealedChangeSets.FileNames(h))}");
        new SealedChangeSets(h).ShouldMakeOneRow();
    }

    // The change set is committed then, and is found by its name. So the seal is made, and the file is written by the first run that can. Were the run to end
    // there, each run would commit one more whole copy of the same report.
    [TestMethod]
    public async Task SequenceFileThatCannotBeReplaced_DoesNotPileUpChangeSets()
    {
        await using var h = await CreateUnderPolicyAsync(_shortWait);
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommittedAsync(adds: 1);

        using (File.Open(h.Layout.Backup.SequenceFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            for (int i = 0; i < 5; i++)
                await h.RunAsync(RepoRunCutOff.None);
        }

        SealedChangeSets.FileNames(h).Count.ShouldBeLessThanOrEqualTo(3, string.Join(", ", SealedChangeSets.FileNames(h)));

        // A run that has nothing to do but that writes it.
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();
        new SealedChangeSets(h).ShouldMakeOneRow();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SequenceFileThatCannotBeReplaced_LeavesTheSealMade_AndTheNextNumberComesAfterIt(bool restarts)
    {
        var h = await CreateUnderPolicyAsync(_shortWait);

        try
        {
            var changeSets = new SealedChangeSets(h);
            var reader = await HoldSequenceFileAsync(h);
            var committed = await h.CommittedAsync(adds: 1);

            var result = await h.RunToCompletionAsync(RepoRunCutOff.None);
            (result.Sealed?.Run, result.NotSealed, result.CarryNumber is not null).ShouldBe((2, NotSealedReason.None, true));
            changeSets.InSequenceFile.ShouldNotBeNull().Run.ShouldBe(1);
            changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);

            if (restarts)
                h = await h.RestartAsync();

            committed = await h.CommittedAsync(adds: 1);
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(3);
            changeSets.Last.ShouldBe([ChangeSetLine.Added(committed.File)]);
            changeSets.LastHeader.Previous.ShouldBe(changeSets.All[1].Header.Reference);

            await reader.DisposeAsync();
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            changeSets.ShouldMakeOneRow();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task LossOfOwnership_WhileTheSequenceFileIsWaitedFor_EndsTheRun_AndLeavesTheFile()
    {
        await using var h = await CreateUnderPolicyAsync();
        await using var reader = await HoldSequenceFileAsync(h);
        await h.CommittedAsync(adds: 1);
        int tries = 0;

        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.SequenceFileReady && ++tries is 2)
                RepoOwnerTestHarness.FailNextProbe(h.Owner);
        };

        var result = await h.RunAsync(RepoRunCutOff.None);
        (result.Outcome, result.CarryNumber, tries).ShouldBe((RepoRunStepsOutcome.OwnershipLost, null, 2));
        new SealedChangeSets(h).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(1);
    }

    [TestMethod]
    public async Task CursorThatSomethingHoldsForAMoment_DoesNotStopTheSeal()
    {
        await using var h = await CreateUnderPolicyAsync();
        string target = RepoOwnerTestHarness.Policy.Targets[0].Id;
        BackupTargetWorkTestHarness.WriteCursor(h.Owners, target, Guid.NewGuid(), 20);
        await h.CommittedAsync(adds: 1);

        Task? release = null;

        h.At(RepoHousekeepingStep.LostFilesTested, () =>
        {
            var held = File.Open(h.Layout.Backup.GetCursorFile(target).PathExport, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            release = Task.Run(async () =>
            {
                await Task.Delay(100);
                await held.DisposeAsync();
            });
        });

        (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed.ShouldNotBeNull().Run.ShouldBe(21);
        await release!;
    }

    // One group that cannot be listed stops every seal for as long as that lasts. Which groups a report asks for is known only after the cut, so the run that
    // meets it first has cut, and no run after it does.
    [TestMethod]
    public async Task GroupThatCannotBeListed_StopsTheSeal_WithAReasonOfItsOwn_AndDoesNotPileUpSegments()
    {
        await using var h = await CreateUnderPolicyAsync();
        var bad = await h.CommittedAsync(adds: 1);
        await h.CommittedAsync(adds: 1);
        var counts = new List<int>();

        using (JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(bad.File)))
        {
            for (int i = 0; i < 4; i++)
            {
                var result = await h.RunAsync(RepoRunCutOff.None);
                counts.Add(h.JournalFiles().Count);

                (result.Outcome, result.NotSealed, result.HasCut).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.GroupUnreadable, i is 0));
                result.Error.ShouldNotBeNull().Message.ShouldContain($"until the group of file ID '{bad.File}' can be listed");
            }
        }

        counts.Distinct().Count().ShouldBe(1, $"files in journal/ after each run: {string.Join(", ", counts)}");
        SealedChangeSets.FileNames(h).ShouldBeEmpty();

        // Nothing of that is left once it can be: another failure has its own reason again.
        h.At(RepoHousekeepingStep.ChangeSetWriting, () => throw new IOException("The volume is full."));
        (await h.RunAsync(RepoRunCutOff.None)).NotSealed.ShouldBe(NotSealedReason.ChangeSetNotCommitted);
        h.Run.StepHook = null;

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        new SealedChangeSets(h).Last.Count.ShouldBe(2);
    }

    [TestMethod]
    [Ignore("Open design question: the journal has no line for an add that is not reported yet, so a run cannot carry the one file forward and seal the rest.")]
    public async Task GroupThatCannotBeListed_DoesNotStopTheSealOfEverythingElse()
    {
        await using var h = await CreateUnderPolicyAsync();
        var bad = await h.CommittedAsync(adds: 1);
        await h.CommittedAsync(adds: 1);

        using (JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(bad.File)))
        {
            var result = await h.RunAsync(RepoRunCutOff.None);
            result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, $"{result.NotSealed}: {result.Error?.Message}");
        }
    }

    // The numbers

    // A name with an absurd number on a target must not use up the numbers of the repository.
    [TestMethod]
    [DataRow(BackupText.MaxRun - 1)]
    [DataRow(RepoBackupTargets.MaxHighestRun + 1)]
    public async Task TargetThatHoldsAnAbsurdNumber_GetsNoBase_AndDoesNotEndTheSealsOfTheRepository(long highest)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);
        h.Work.HighestRun = (_, _) => Task.FromResult(highest);

        var first = await run.Run.RunAsync();
        await run.CommittedAsync(adds: 1);
        var second = await run.Run.RunAsync();

        second.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"first sealed {first.SealedRun}; second: {second.Failure}");
        (first.SealedRun, second.SealedRun, h.Work.Passes.Count).ShouldBe((null, 1, 0));
    }

    [TestMethod]
    public async Task TargetThatHoldsTheHighestNumberThatLeavesRoom_GetsItsBaseAboveIt()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Work.HighestRun = (_, _) => Task.FromResult(RepoBackupTargets.MaxHighestRun);

        (await Over(h.Repo, h.Owner).Run.RunAsync()).SealedRun.ShouldBe(RepoBackupTargets.MaxHighestRun + 1);
    }

    [TestMethod]
    public async Task LastNumberThatIsTheHighestThereIs_StopsTheSeal_WithAReasonOfItsOwn_BeforeTheCut()
    {
        await using var h = await CreateUnderPolicyAsync();
        var last = new ChangeSetReference(BackupText.MaxRun, Guid.NewGuid());
        BackupKeyFile.Write(h.Layout.Backup.SequenceFile, new BackupSequenceFile(last).GetContent());
        await h.CommittedAsync(adds: 1);

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.NotSealed, result.HasCut).ShouldBe((RepoRunStepsOutcome.NotSealed, NotSealedReason.NumbersExhausted, false));
        result.Error.ShouldNotBeNull().Message.ShouldContain("highest number there is, 9999999999");
    }

    // What is left over, and what is lost

    // A run that seals nothing and starts work on a target reads the last number, which says nothing about what the sessions before left.
    [TestMethod]
    public async Task TemporaryChangeSet_IsDeletedByTheFirstSealOfASession_AlsoAfterARunThatOnlyStartedWork()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);
        await run.Run.RunAsync();
        await h.WaitAsync(1);
        await h.Owner.DisposeAsync();

        string temporary = h.Repo.Layout.Backup.GetNewTemporaryChangeSetFile(2).PathExport;
        await File.WriteAllTextAsync(temporary, "half a change set");

        await h.OpenOwnerAsync();
        run = Over(h.Repo, h.Owner);
        (await run.Run.RunAsync()).SealedRun.ShouldBeNull();
        await run.CommittedAsync(adds: 1);
        (await run.Run.RunAsync()).SealedRun.ShouldBe(2);

        File.Exists(temporary).ShouldBeFalse();
    }

    // A targets directory that is lost is made again, since no base could be started without it, and every target gets a new chain. That is reported as damage.
    [TestMethod]
    public async Task LostTargetsDirectory_StartsANewBaseOfEveryTarget_AndIsReportedAsDamage()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);
        await run.Run.RunAsync();
        await h.WaitAsync(1);
        var chain = h.CursorOnDisk("local")!.ChainId;

        await h.Owner.DisposeAsync();
        h.Repo.Layout.Backup.TargetsDirectory.Delete(recursive: true);
        await h.OpenOwnerAsync();
        run = Over(h.Repo, h.Owner);
        var raised = new List<RepoCorruptionInfo>();
        h.Owner.Events.CorruptionDetected = raised.Add;

        var result = await run.Run.RunAsync();
        (result.Outcome, result.SealedRun, result.Failure).ShouldBe((FileRepoRunOutcome.Completed, 2, null));
        await h.WaitAsync(2);

        h.CursorOnDisk("local")!.ChainId.ShouldNotBe(chain);
        h.StatusOf("local").Failure.ShouldBeNull();

        // Once, with the run that found it.
        var info = raised.ShouldHaveSingleItem();
        (info.Kind, info.JournalFilePath, info.FileId).ShouldBe((RepoCorruptionKind.MissingBackupState, "backup/targets", null));
        info.Message.ShouldContain("is not written to any more");

        await run.CommittedAsync(adds: 1);
        await run.Run.RunAsync();
        raised.Count.ShouldBe(1);
    }

    // A copy of the repository that leaves out empty directories loses nothing by it.
    [TestMethod]
    public async Task MissingTargetsDirectory_OfARepositoryThatHasNeverSealed_IsNoDamage()
    {
        await using var h = await CreateUnderPolicyAsync();
        h.Layout.Backup.TargetsDirectory.Exists.ShouldBeFalse();

        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        h.Layout.Backup.TargetsDirectory.Exists.ShouldBeTrue();
        RepoOwnerTestHarness.DrainNotices(h.Owner).ShouldBeEmpty();
    }

    // A touch that cannot be removed is reported by every run, each of which seals a change set.
    [TestMethod]
    public async Task TouchThatCannotBeRemoved_IsSealedByEveryRun()
    {
        await using var h = await CreateUnderPolicyAsync();
        h.Layout.Touched.TryCreate(TouchMarker.ForVariant(h.CreateFile(), "thumb")).ShouldBeTrue();

        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.TouchRemoving)
                throw new IOException("Something holds it.");
        };

        for (int i = 0; i < 4; i++)
            await h.RunToCompletionAsync(RepoRunCutOff.None);

        SealedChangeSets.FileNames(h).Count.ShouldBe(4);
    }

    // Everything before the commit can be cancelled, and leaves no change set, no temporary file and nothing consumed.
    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.StagedAwaited))]
    [DataRow(nameof(RepoHousekeepingStep.Cut))]
    [DataRow(nameof(RepoHousekeepingStep.DeletionsCarriedOut))]
    [DataRow(nameof(RepoHousekeepingStep.ReportCompleted))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetWriting))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetWritten))]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetFlushed))]
    public async Task Cancellation_BeforeTheCommit_LeavesNothingOfTheSeal(string at)
    {
        await using var h = await CreateUnderPolicyAsync();
        var (deleted, committed) = (h.CreateFile(), await h.CommittedAsync(adds: 2));
        await h.CommittedAsync(adds: 0, deleted);
        using var cancellation = new CancellationTokenSource();

        h.At(Enum.Parse<RepoHousekeepingStep>(at), cancellation.Cancel);
        var result = await h.RunAsync(RepoRunCutOff.None, cancellation.Token);

        (result.Outcome, result.CarryNumber, result.Sealed).ShouldBe((RepoRunStepsOutcome.Canceled, null, null));
        SealedChangeSets.FileNames(h).ShouldBeEmpty();

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        new SealedChangeSets(h).Last.ShouldBe([.. committed.Added.Select(ChangeSetLine.Added), ChangeSetLine.Deleted(deleted)], ignoreOrder: true);
    }

    // Random histories with the real work on a real chain: commits, deletions, stuck groups and touches, with runs that are stopped anywhere by a crash, a
    // failure, a loss of the lock or a cancellation, in one session or over a restart. No number is used twice, each change set names the one before it, nothing
    // is missing from the change sets, and the target has it all in the end and was never stopped.
    [TestMethod]
    [DataRow(1036, 3)]
    [DataRow(4048, 3)]
    [DataRow(5000, 12)]
    [DataRow(6000, 12)]
    public async Task RandomHistory_LosesNothing_AndNeverStopsTheTarget(int first, int count)
    {
        for (int seed = first; seed < first + count; seed++)
            await MakeHistoryAsync(seed);
    }

    // A repository with one change set, whose backup/seq something then reads without letting it be replaced.
    private static async Task<FileStream> HoldSequenceFileAsync(RepoHousekeepingTestHarness h)
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");

        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        return File.Open(h.Layout.Backup.SequenceFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    private static async Task MakeHistoryAsync(int seed)
    {
        var random = new Random(seed);
        await using var h = await BackupApplyTestHarness.CreateAsync();
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();

        var run = Over(h.Repo, h.Owner);
        var held = new HashSet<Guid>();
        Hold();

        var live = new List<Guid>();
        var added = new HashSet<Guid>();
        var deleted = new HashSet<Guid>();
        var numbers = new Dictionary<long, Guid>();
        int interrupted = 0;

        for (int i = 0; i < 40; i++)
        {
            switch (random.Next(8))
            {
                case 0 or 1:
                    var tx = await run.CommittedAsync(adds: random.Next(1, 3));
                    live.AddRange(tx.Added);
                    added.UnionWith(tx.Added);
                    break;

                case 2 when live.Count > 0:
                    var file = live[random.Next(live.Count)];

                    if (random.Next(2) is 0)
                        held.Add(file);

                    live.Remove(file);
                    deleted.Add(file);
                    await run.CommittedAsync(adds: 0, file);
                    break;

                case 3:
                    held.Clear();
                    break;

                case 4 when live.Count > 0:
                    h.Layout.Touched.TryCreate(TouchMarker.ForVariant(live[random.Next(live.Count)], "thumb"));
                    break;

                case 5 or 6:
                    await InterruptAsync();
                    break;

                case 7:
                    await run.Run.RunAsync();
                    break;
            }

            NoteNumbers();
        }

        held.Clear();

        for (int i = 0; i < 4; i++)
        {
            var result = await run.Run.RunAsync();
            result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"seed {seed}: {result.Failure}");
        }

        NoteNumbers();
        interrupted.ShouldBeGreaterThan(0);

        var changeSets = new SealedChangeSets(h.Layout);

        if (added.Count > 0)
            changeSets.ShouldMakeOneRow();

        var lines = changeSets.All.SelectMany(c => c.Lines).ToList();
        var reported = lines.Where(l => l.Kind is ChangeSetLineKind.Added or ChangeSetLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();

        added.Except(reported).ShouldBeEmpty($"seed {seed}: adds that no change set has");
        deleted.Except(lines.Where(l => l.Kind is ChangeSetLineKind.Deleted).Select(l => l.FileGuid)).ShouldBeEmpty($"seed {seed}: deletions");
        lines.Where(l => l.Kind is ChangeSetLineKind.Deleted).Select(l => l.FileGuid).Except(deleted).ShouldBeEmpty($"seed {seed}: files that are not deleted");
        deleted.ShouldAllBe(f => run.WhereIs(f) == "retained", $"seed {seed}");
        live.ShouldAllBe(f => run.WhereIs(f) == "files", $"seed {seed}");
        run.ReleasedDeletions().ShouldBeEmpty();

        // The target. A run that finds a pass under way starts none, and the pass of an owner that was disposed can hold the chain for a moment longer: a later
        // run brings the target up to date.
        BackupTargetStatus status;
        int extraRuns = 0;

        do
        {
            if (extraRuns > 0)
                await Task.Delay(50);

            await h.WaitForTheEndAsync();
            await run.Run.RunAsync();
            await h.WaitForTheEndAsync();
            status = h.Status;
        }
        while (status.State is not BackupTargetState.UpToDate && ++extraRuns < 40);

        status.State.ShouldBe(BackupTargetState.UpToDate, $"seed {seed}: {status.Failure}");
        added.Except(BackupApplyTestHarness.GroupsOf(await h.ReadChainAsync()).Keys).ShouldBeEmpty($"seed {seed}: adds that the chain lacks");

        async Task InterruptAsync()
        {
            int countdown = random.Next(1, 45);
            int kind = random.Next(4);
            using var cancellation = new CancellationTokenSource();
            bool crashed = false;

            run.Run.StepHook = (_, _) =>
            {
                if (crashed)
                    throw new SimulatedCrashException();

                if (--countdown is not 0)
                    return;

                interrupted++;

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

            if (crashed && random.Next(3) > 0)
            {
                await h.OpenOwnerAsync();
                run = Over(h.Repo, h.Owner);
                Hold();
            }

            await h.Owner.EnsureLockAsync();
        }

        void Hold() => h.Owner.Groups.MovingHook = moving =>
        {
            if (held.Contains(moving))
                throw new IOException("A reader holds a file of the group open.");
        };

        void NoteNumbers()
        {
            foreach (var changeSet in new SealedChangeSets(h.Layout).All)
            {
                var (number, id) = (changeSet.Header.Reference.Run, changeSet.Header.Reference.Id);
                numbers.TryAdd(number, id);
                numbers[number].ShouldBe(id, $"seed {seed}: the number {number} was used twice");
            }

            var status = h.Status;
            status.State.ShouldNotBe(BackupTargetState.Stopped, $"seed {seed}: {status.Failure}");
        }
    }
}
