using FulcrumFS.Backup;

namespace FulcrumFS;

// A base beside a repository that goes on working (the plan's 10.3), with real transactions and real housekeeping runs. What has to hold is one property, which
// the world checks at every call to the target (BackupBaseWorld.CheckEveryRestoreThatTheChainAllows): whenever the chain says that it can be restored from, every
// file that the database can reference at that point is in it, and is restored.
[PrefixTestClass]
public sealed class BackupBaseHistoryTests
{
    public required TestContext TestContext { get; set; }

    // Things happen to the repository at the calls of the base: before a group, between its stages, between the batches, and around its last writes. The base is
    // interrupted here and there, and another process goes on with it.
    [TestMethod]
    [DataRow(1, 12, BackupTargetContent.AllFiles)]
    [DataRow(1001, 12, BackupTargetContent.AllFiles)]
    [DataRow(2001, 12, BackupTargetContent.AllFiles)]
    [DataRow(1, 12, BackupTargetContent.DeletedFilesOnly)]
    [DataRow(1001, 12, BackupTargetContent.DeletedFilesOnly)]
    [DataRow(2001, 12, BackupTargetContent.DeletedFilesOnly)]
    public async Task RandomHistoryBesideABase_IsInTheChainOverEverySpanThatItAllows(int firstSeed, int count, BackupTargetContent content)
    {
        long spans = 0;
        long files = 0;
        int operations = 0;
        int during = 0;
        int runs = 0;
        int failedRuns = 0;
        int ends = 0;

        for (int seed = firstSeed; seed < firstSeed + count; seed++)
        {
            var random = new Random(seed);
            await using var world = await BackupBaseWorld.CreateAsync(seed, maxBatchGroups: 1 + (seed % 4), content);

            try
            {
                // A history before the base, with a target that does not answer: what is staged, lost and deleted by then was reported by runs that this chain
                // never sees.
                world.Target.Calling = _ => throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");

                for (int i = 0; i < 5; i++)
                    await world.AddCommittedFileAsync();

                for (int i = random.Next(25); i > 0; i--)
                    await world.DoSomethingAsync();

                int toDo = random.Next(5, 40);
                bool isBusy = false;

                world.Target.Calling = async call =>
                {
                    world.CheckEveryRestoreThatTheChainAllows();

                    // Neither the question of a run, which waits for it, nor what the operations below call themselves.
                    if (isBusy || call.Operation is FakeBackupOperation.ListChains or FakeBackupOperation.OpenReader || world.Address is null || toDo is 0)
                        return;

                    isBusy = true;

                    for (int i = random.Next(4); i > 0 && toDo > 0; i--)
                    {
                        toDo--;
                        during++;
                        await world.DoSomethingAsync();
                        world.CheckEveryRestoreThatTheChainAllows();
                    }

                    if (!world.HasCursor)
                        world.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();

                    isBusy = false;

                    if (call.Operation is not FakeBackupOperation.OpenWriter && random.Next(25) is 0)
                    {
                        ends++;
                        world.Log.Add("the writer crashes");
                        world.Target.CrashWriter(call.Chain);
                    }
                };

                for (int pass = 0; pass < 8; pass++)
                {
                    await world.RunAsync();
                    await world.WaitForThePassAsync();
                    world.CheckEveryRestoreThatTheChainAllows();

                    if (random.Next(4) is 0)
                        await world.OpenOwnerAsync();
                    else
                        await world.DoSomethingAsync();
                }

                world.Target.Calling = _ =>
                {
                    world.CheckEveryRestoreThatTheChainAllows();
                    return Task.CompletedTask;
                };

                await world.SettleAsync();
                world.CheckEveryRestoreThatTheChainAllows();
                await world.CheckTheEndAsync();
            }
            catch (Exception ex)
            {
                throw new ShouldAssertException($"seed {seed}: {ex}");
            }

            spans += world.SpansChecked;
            files += world.FilesChecked;
            operations += world.Operations;
            runs += world.Runs;
            failedRuns += world.FailedRuns;
        }

        // The base of a chain of deleted files only makes few calls.
        during.ShouldBeGreaterThan(content is BackupTargetContent.AllFiles ? count * 10 : count * 4);
        failedRuns.ShouldBeGreaterThan(count / 2);

        TestContext.WriteLine(
            $"{count} histories: {operations} operations, {during} of them inside a pass, {runs} runs of which {failedRuns} failed part way, {ends} writers that " +
            $"crashed; {spans} spans and {files} files in them checked.");
    }

    // The deletion of a file that the walk passes: the move of its group into the retained directory at one call of the base, and the seal that reports it at the
    // same call or at a later one, up to after the base. The two are apart because the run that moved the group failed before its seal.
    [TestMethod]
    public async Task DeletionThatIsMovedAndSealedAnywhereInABase_IsNeverMissingFromARestoreThatTheChainAllows()
    {
        await using var world = await BackupBaseWorld.CreateAsync(1, maxBatchGroups: 1);

        for (int i = 0; i < 3; i++)
            await world.AddCommittedFileAsync(withVariants: false);

        int cases = 0;
        int sealedAfterTheBase = 0;

        // The move at every call of the base, until the base is over before it. The seal at the same call, 1, 2, 4 and so on later, and after the base.
        for (int moved = 1; await RunCaseAsync(moved, moved) is not Seal.NotReached; moved++)
        {
            for (int later = 1; await RunCaseAsync(moved, moved + later) is not Seal.AfterTheBase; later *= 2)
            {
            }

            sealedAfterTheBase++;
        }

        // Every call of the base, from the opening of the writer to the last write of chain.info.
        sealedAfterTheBase.ShouldBeGreaterThanOrEqualTo(12);
        cases.ShouldBeGreaterThan(sealedAfterTheBase * 3);
        TestContext.WriteLine(
            $"{cases} cases, {sealedAfterTheBase} of them sealed after the base; {world.SpansChecked} spans and {world.FilesChecked} files in them checked.");

        async Task<Seal> RunCaseAsync(int moved, int sealedAt)
        {
            // The one in the middle of the walk.
            var file = world.ReferencedFiles[1];
            await world.ReplaceTargetAsync((moved * 1000) + sealedAt);
            int call = 0;
            bool isMoved = false;
            bool isSealed = false;

            world.Target.Calling = async c =>
            {
                world.CheckEveryRestoreThatTheChainAllows();

                if (world.Address is null || world.HasCursor || c.Operation is FakeBackupOperation.ListChains or FakeBackupOperation.OpenReader)
                    return;

                call++;

                if (call == moved)
                {
                    await world.DeleteFileAsync(file);
                    await world.RunAsync(RepoHousekeepingStep.DeletionsCarriedOut);
                    world.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeTrue();
                    world.Layout.GetGroupDirectory(file).Exists.ShouldBeFalse();
                    isMoved = true;
                }

                if (call == sealedAt)
                {
                    (await world.RunAsync()).SealedRun.ShouldNotBeNull();
                    isSealed = true;
                }

                world.CheckEveryRestoreThatTheChainAllows();
            };

            // Seals for the base of the new chain.
            (await world.RunAsync()).SealedRun.ShouldNotBeNull();
            await world.WaitForThePassAsync();
            world.CheckEveryRestoreThatTheChainAllows();
            world.HasCursor.ShouldBeTrue($"{world.Status.Failure}");

            if (!isMoved)
                return Seal.NotReached;

            if (!isSealed)
                (await world.RunAsync()).SealedRun.ShouldNotBeNull();

            await world.WaitUntilUpToDateAsync();
            world.CheckEveryRestoreThatTheChainAllows();
            await world.CheckTheEndAsync();
            await world.AddCommittedFileAsync(withVariants: false);
            cases++;

            return isSealed ? Seal.DuringTheBase : Seal.AfterTheBase;
        }
    }

    private enum Seal
    {
        NotReached,
        DuringTheBase,
        AfterTheBase,
    }

    // A run stands between its move of the group and its seal when the walk has passed the place where the group was. The base waits for it before it says that
    // the chain can be restored from, whatever becomes of the run then.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RunThatStandsBetweenItsMoveAndItsSeal_IsWaitedForAtTheEndOfTheWalk(bool failsBeforeItsSeal)
    {
        await using var world = await BackupBaseWorld.CreateAsync(1, maxBatchGroups: 1);

        for (int i = 0; i < 3; i++)
            await world.AddCommittedFileAsync(withVariants: false);

        var file = world.ReferencedFiles[2];
        RepoOwnerTestHarness.Gate? gate = null;
        Task<FileRepoRunResult>? run = null;
        var commits = new List<string>();

        world.Target.Calling = async call =>
        {
            world.CheckEveryRestoreThatTheChainAllows();

            if (gate is null && call.Operation is FakeBackupOperation.Put)
            {
                // At the first group of the walk.
                gate = world.Housekeeping.HoldAt(RepoHousekeepingStep.DeletionsCarriedOut);
                await world.DeleteFileAsync(file);
                run = Task.Run(() => world.RunAsync(failsBeforeItsSeal ? RepoHousekeepingStep.ReportCompleted : null));
                gate.WaitUntilReached();
                world.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeTrue();
            }
            else if (gate is not null && call.Operation is FakeBackupOperation.Commit)
            {
                run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
                commits.Add(call.Key!);
            }
        };

        (await world.RunAsync()).SealedRun.ShouldBe(1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => gate is not null);

        // Time for a base that does not wait to come to its end.
        await Task.Delay(300, TestContext.CancellationToken);
        world.HasCursor.ShouldBeFalse();
        gate!.Open();
        (await run.ShouldNotBeNull()).SealedRun.ShouldBe(failsBeforeItsSeal ? null : 2);
        await world.WaitForThePassAsync();

        commits.ShouldContain(BackupChainLayout.GetManifestKey(1));
        world.HasCursor.ShouldBeTrue();
        world.CheckEveryRestoreThatTheChainAllows();
        world.SpansChecked.ShouldBeGreaterThan(0);
        await world.SettleAsync();
        world.CheckEveryRestoreThatTheChainAllows();
        await world.CheckTheEndAsync();
    }

    // A run that seals during the walk and never completes its steps: only the note of its seal says that its number is taken. One that ends after it has deleted
    // its input has consumed the deletion that it moved out of the walk's way, so nothing but the first restorable run keeps a restore away until its change set is
    // applied. One that ends right after the commit of its change set reports the same once more.
    [TestMethod]
    [DataRow(RepoHousekeepingStep.ChangeSetCommitted)]
    [DataRow(RepoHousekeepingStep.InputDeleted)]
    public async Task RunThatSealsDuringTheWalk_AndFailsAfterIt_IsBelowTheFirstRestorableRun(object failAt)
    {
        await using var world = await BackupBaseWorld.CreateAsync(1, maxBatchGroups: 1);

        for (int i = 0; i < 4; i++)
            await world.AddCommittedFileAsync();

        var file = world.ReferencedFiles[2];
        BackupChainInfoFile? completed = null;
        bool isDone = false;

        world.Target.Calling = async call =>
        {
            world.CheckEveryRestoreThatTheChainAllows();

            // Before the walk.
            if (!isDone && call is { Operation: FakeBackupOperation.List, Key: "files/" })
            {
                isDone = true;
                await world.DeleteFileAsync(file);
                (await world.RunAsync((RepoHousekeepingStep)failAt)).Outcome.ShouldNotBe(FileRepoRunOutcome.Completed);
            }

            if (world.Address is { } address && world.Target.GetObjects(address).TryGetValue(BackupChainLayout.ChainInfoFileKey, out byte[]? content) &&
                BackupChainInfoFile.Parse(content).File is { AsOf: not null } info)
            {
                completed ??= info;
            }
        };

        (await world.RunAsync()).SealedRun.ShouldBe(1);
        await world.WaitForThePassAsync();
        world.CheckEveryRestoreThatTheChainAllows();

        (completed.ShouldNotBeNull().AsOf!.Value.Run, completed.FirstRestorableRun).ShouldBe((1, 3));
        await world.SettleAsync();
        world.CheckEveryRestoreThatTheChainAllows();
        await world.CheckTheEndAsync();
    }

    // The same with nothing held back: the pass goes on while the test does things to the repository, so the walk stands wherever it happens to stand, inside a run
    // too.
    [TestMethod]
    [DataRow(BackupTargetContent.AllFiles)]
    [DataRow(BackupTargetContent.DeletedFilesOnly)]
    public async Task HistoryThatGoesOnBesideABase_IsInTheChainAtTheEnd(BackupTargetContent content)
    {
        for (int seed = 1; seed <= 15; seed++)
        {
            await using var world = await BackupBaseWorld.CreateAsync(seed, maxBatchGroups: 1, content);

            try
            {
                world.Target.Calling = _ => throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");

                for (int i = 0; i < 12; i++)
                    await world.AddCommittedFileAsync();

                for (int i = 0; i < 10; i++)
                    await world.DoSomethingAsync();

                world.Target.Calling = async _ => await Task.Yield();
                await world.RunAsync();

                for (int i = 0; i < 40; i++)
                    await world.DoSomethingAsync();

                await world.WaitForThePassAsync();
                await world.SettleAsync();
                world.CheckEveryRestoreThatTheChainAllows();
                await world.CheckTheEndAsync();
            }
            catch (Exception ex)
            {
                throw new ShouldAssertException($"seed {seed}: {ex}");
            }
        }
    }

    // The files of transactions in every state, at the moment of the base and by what the runs before it had reported.
    [TestMethod]
    public async Task FilesOfUnfinishedTransactions_AreLeftOutOrMarked_ByWhatARunHasReported()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();
        owners.AttachPolicyOnDisk(BackupApplyTestHarness.Policy);

        var target = new FakeBackupTarget(1);
        var services = new FileRepoBackupServices(BackupTargetProvider.Create((_, _) => new(target)), null);
        await using var h = RepoHousekeepingTestHarness.Over(owners, owners.NewOwner(backupServices: services));
        await h.Owner.OpenAsync(create: false);

        h.Journal.StepHook = (step, _) =>
        {
            if (step is Journal.JournalStep.StagedNoted)
                h.Time.Advance(TimeSpan.FromSeconds(6));
        };

        var committed = await h.CommittedAsync(adds: 1);
        var kept = await h.CommittedAsync(adds: 1);
        var reported = await h.StagedAsync(1, kept.File);
        var perhapsDeleted = await h.CommittedAsync(adds: 1);
        var reportedAndLost = await h.AttemptingAsync(1, perhapsDeleted.File);
        var reportedAndRolledBack = await h.StagedAsync();
        var lost = await h.LostAsync();
        var open = await h.OpenAsync();
        var stuck = await h.CommittedAsync(adds: 1);
        await h.CommittedAsync(deletes: stuck.File);
        RepoHousekeepingTestHarness.Tx? stagedLate = null;
        RepoHousekeepingTestHarness.Tx? lostLate = null;
        bool isDone = false;

        target.Calling = async call =>
        {
            // The base has begun, so the run has completed its steps and reported what was staged.
            if (isDone || call.Operation is not FakeBackupOperation.OpenWriter)
                return;

            isDone = true;
            stagedLate = await h.StagedAsync();
            lostLate = await h.LostAsync();
            await h.Journal.RollbackAsync(reportedAndLost.Transaction);
            await h.Journal.RollbackAsync(reportedAndRolledBack.Transaction, callerKnowsNotCommitted: true);
        };

        // The run of the base reports the deletion, and carries on that the group is still to be moved.
        using (h.HoldGroup(stuck.File))
            (await h.Run.RunAsync()).SealedRun.ShouldBe(1);

        h.CarryLines().ShouldContain(Journal.JournalSegmentLine.ReportedDeletion(stuck.File, 1));
        h.HasDeletedMarker(stuck.File).ShouldBeTrue();
        (await h.Owner.WaitForTargetsAsync(1, null, TestContext.CancellationToken)).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(1);
        target.Calling = null;
        var chain = Read();

        // One that a run has reported and that has become lost since is in the chain, although it has no lost file yet: the database can have referenced it at the
        // run of the base. One that was rolled back after its report is deleted by a later run, and is no longer indeterminate. One whose deletion that run has
        // reported is not there, wherever its group is.
        BackupApplyTestHarness.GroupsOf(chain).Keys.ShouldBe(
            [committed.File, kept.File, reported.File, perhapsDeleted.File, reportedAndLost.File, reportedAndRolledBack.File, lost.File], ignoreOrder: true);

        BackupApplyTestHarness.MarkersOf(chain).ShouldBe(
            [kept.File, reported.File, perhapsDeleted.File, reportedAndLost.File, lost.File], ignoreOrder: true);

        // The runs after it bring the rest, and end the markers as the transactions end.
        await h.Journal.CommitAsync(reported.Transaction);
        await h.RollBackToEndAsync(open);
        (await h.Run.RunAsync()).SealedRun.ShouldBe(2);
        await h.Owner.WaitForTargetsAsync(2, null, TestContext.CancellationToken);
        chain = Read();

        BackupApplyTestHarness.GroupsOf(chain).Keys.ShouldContain(stagedLate.ShouldNotBeNull().File);
        BackupApplyTestHarness.GroupsOf(chain).Keys.ShouldNotContain(open.File);
        BackupApplyTestHarness.MarkersOf(chain).ShouldBe(
            [perhapsDeleted.File, reportedAndLost.File, lost.File, stagedLate.File, lostLate.ShouldNotBeNull().File], ignoreOrder: true);

        BackupApplyTestHarness.ManifestOf(chain, 2).Lines.Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid)
            .ShouldBe([kept.File, reportedAndRolledBack.File], ignoreOrder: true);

        SortedDictionary<string, string> Read()
        {
            var position = BackupTargetPosition.Read(h.Layout.Backup, BackupApplyTestHarness.Policy.Targets[0]);
            var objects = target.GetObjects(new(h.Owner.RepositoryId, position.Cursor.ShouldNotBeNull().ChainId));

            return new(objects.ToDictionary(o => o.Key, o => System.Text.Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);
        }
    }
}
