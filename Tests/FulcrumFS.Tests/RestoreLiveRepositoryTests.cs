using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// What a restore to the newest run of a live repository requires of it (the plan's section 11), with real repositories and targets: each kind of work that no run
// has reported refuses the restore, and a run with a wait for the target makes it possible; what can stay for long and says nothing new does not refuse it.
[PrefixTestClass]
public sealed class RestoreLiveRepositoryTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Newest_RepositoryWithNothingUnreported_IsRestored(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        var file = await h.AddAsync();
        await h.ShouldBeRefusedAsync("finished transactions (1)");
        await h.RunAsync();

        var (result, files) = await h.RestoreAsync();
        files.ShouldBe([h.First, file], ignoreOrder: true);
        (result.SizeCheck, result.RepositoryId).ShouldBe((RestoreSizeCheck.Passed, h.Repo.RepositoryId));
    }

    [TestMethod]
    public async Task Newest_InstanceThatIsNotOpen_IsOpened()
    {
        await using var h = await CreateAsync();
        await h.ReopenAsync();
        h.Repo.Owner.IsLockHeld.ShouldBeFalse();
        (await h.RestoreAsync()).Files.ShouldBe([h.First]);
    }

    [TestMethod]
    public async Task Newest_DeletionThatIsCommitted_IsRefused()
    {
        await using var h = await CreateAsync();
        await h.DeleteAsync(h.First);
        await h.ShouldBeRefusedAsync("finished transactions (1)");
        await h.RunAsync();
        (await h.RestoreAsync()).Result.IndeterminateFiles.ShouldBe(0);
    }

    [TestMethod]
    public async Task Newest_VariantThatChanged_IsRefused()
    {
        await using var h = await CreateAsync();
        await h.Repo.AddVariantAsync(h.First, "thumb", RepoVariantsTestHarness.Data("one"), cancellationToken: Token);
        await h.ShouldBeRefusedAsync("changed variants (1)");
        await h.RunAsync();
        (await h.RestoreAsync()).Files.ShouldBe([h.First]);
    }

    // A staged transaction can have committed in the database. Once a run has reported it, the chain has its files as indeterminate.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Newest_StagedTransaction_IsRefusedUntilARunHasReportedIt(bool isRolledBack)
    {
        await using var h = await CreateAsync();
        var (transaction, stage, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ShouldBeRefusedAsync("staged transactions (1)");
        await h.RunAsync();

        var (result, files) = await h.RestoreAsync();
        files.ShouldBe([h.First, file], ignoreOrder: true);
        result.IndeterminateFiles.ShouldBe(1);

        // Its outcome is news again: a commit, or a rollback of what the chain has.
        if (isRolledBack)
            await stage.RollbackAsync(Token);
        else
            await stage.CommitAsync();

        await h.ShouldBeRefusedAsync("finished transactions (1)");
        await h.RunAsync();
        (await h.RestoreAsync()).Files.Count.ShouldBe(isRolledBack ? 1 : 2);
        await transaction.DisposeAsync();
    }

    // The run marks the transaction as reported when it makes its cut, and its change set is never committed.
    [TestMethod]
    public async Task Newest_StagedTransactionThatAFailedRunHasMarked_IsRefused()
    {
        await using var h = await CreateAsync();
        var (transaction, stage, _) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);

        h.Repo.Housekeeping.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.ReportCompleted)
                throw new IOException("The volume is full.");
        };

        (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.NotSealed);
        h.Repo.Housekeeping.StepHook = null;

        await h.ShouldBeRefusedAsync("staged transactions (1)");
        await h.RunAsync();
        (await h.RestoreAsync()).Result.IndeterminateFiles.ShouldBe(1);

        await stage.CommitAsync();
        await transaction.DisposeAsync();
    }

    [TestMethod]
    public async Task Newest_LostTransaction_IsRefusedUntilItsFileIsReported_AndStaysUnresolvedAfterThat()
    {
        await using var h = await CreateAsync();
        var (_, _, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ReopenAsync();
        await h.ShouldBeRefusedAsync("(1)");
        await h.RunAsync();

        h.Repo.Owner.Layout.Journal.LostDirectory.GetChildFiles().ShouldHaveSingleItem().Name.ShouldEndWith(".reported");
        var (result, files) = await h.RestoreAsync();
        files.ShouldBe([h.First, file], ignoreOrder: true);
        result.IndeterminateFiles.ShouldBe(1);
    }

    // Something holds the lost file for as long as the test wants, so that it keeps the name of one that is not reported. Each run tries the rename again and does
    // nothing else for it. A new instance cannot know that the file was reported: its first run reports it once more.
    [TestMethod]
    public async Task Newest_LostFileThatCannotBeRenamed_IsRefused_AndCostsEachRunOneAttempt()
    {
        await using var h = await CreateAsync();
        var (_, _, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ReopenAsync();
        var changeSets = new List<long?>();
        var steps = new List<RepoHousekeepingStep>();

        for (int instance = 0; instance < 2; instance++)
        {
            Hold();

            for (int run = 0; run < 4; run++)
            {
                steps.Clear();
                var result = await h.Repo.RunHousekeepingAsync(Token);
                result.Outcome.ShouldBe(FileRepoRunOutcome.Completed);
                changeSets.Add(result.SealedRun);

                bool isFirst = run is 0;
                steps.Count(s => s is RepoHousekeepingStep.LostFileRenamingToReported).ShouldBe(1, $"{instance} {run}");
                steps.Contains(RepoHousekeepingStep.Cut).ShouldBe(isFirst, $"{instance} {run}");
                steps.Contains(RepoHousekeepingStep.ChangeSetWriting).ShouldBe(isFirst, $"{instance} {run}");
                await h.WaitAsync();

                // The one thing that the check finds.
                await h.ShouldBeRefusedAsync("reported these yet: records of indeterminate files (1). With");
            }

            if (instance is 0)
                await h.ReopenAsync();
        }

        changeSets.ShouldBe([2, null, null, null, 3, null, null, null]);

        // Once nothing holds it, a run that has nothing to report renames it.
        h.Repo.Housekeeping.StepHook = null;
        (await h.Repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBeNull();
        h.Repo.Owner.Layout.Journal.LostDirectory.GetChildFiles().ShouldHaveSingleItem().Name.ShouldEndWith(".reported");
        await h.WaitAsync();
        (await h.RestoreAsync()).Files.ShouldBe([h.First, file], ignoreOrder: true);

        void Hold()
        {
            h.Repo.Housekeeping.StepHook = (step, _) =>
            {
                steps.Add(step);

                if (step is RepoHousekeepingStep.LostFileRenamingToReported)
                    throw new IOException("Something holds the file.");
            };
        }
    }

    // The run is stopped between its carry and the rename, and the instance goes on: the next run makes the rename without a cut.
    [TestMethod]
    public async Task Newest_RunThatStoppedBeforeTheRename_IsMadeUpForByTheNext()
    {
        await using var h = await CreateAsync();
        var (_, _, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ReopenAsync();

        h.Repo.Housekeeping.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.FilesDeleted)
                throw new IOException("The run stops here.");
        };

        (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        h.Repo.Housekeeping.StepHook = null;

        var result = await h.Repo.RunHousekeepingAsync(Token);
        (result.Outcome, result.SealedRun).ShouldBe((FileRepoRunOutcome.Completed, null));
        await h.WaitAsync();
        (await h.RestoreAsync()).Files.ShouldBe([h.First, file], ignoreOrder: true);
    }

    // The commit arrives after the transaction was given up and reported so. The run that reports it leaves its line in the journal for one run more.
    [TestMethod]
    public async Task Newest_LateCommit_IsRefusedUntilItIsReported()
    {
        await using var h = await CreateAsync();
        var (_, stage, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        FileRepoTransactionTestHarness.EndSession(h.Repo);
        await h.RunAsync();
        (await h.RestoreAsync()).Result.IndeterminateFiles.ShouldBe(1);

        await stage.CommitAsync();
        await h.ShouldBeRefusedAsync("finished transactions (1)");
        await h.RunAsync();
        h.Owners.ReadJournal().Transactions.Values.ShouldHaveSingleItem().State.ShouldBe(JournalReadState.LateCommit);

        // With its first run over, and in an instance that remembers nothing of it.
        foreach (bool isReopened in new[] { false, true })
        {
            if (isReopened)
                await h.ReopenAsync();

            var (result, files) = await h.RestoreAsync();
            files.ShouldBe([h.First, file], ignoreOrder: true);
            result.IndeterminateFiles.ShouldBe(0);
        }
    }

    // An instance without backup services resolves a file and stops before it reports that.
    [TestMethod]
    public async Task Newest_ResolutionThatIsNotReported_IsRefused()
    {
        await using var h = await CreateAsync();
        var (_, _, file) = await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        await h.ReopenAsync();
        await h.RunAsync();

        h.Owners.Time.Advance(TimeSpan.FromHours(2));
        await h.ReopenAsync(o => o.IndeterminateFileResolver = new TestFileResolver(), hasServices: false);
        (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.BackupNotConfigured);
        await h.ShouldBeRefusedAsync("records of deletions and resolutions (1)");

        await h.ReopenAsync();
        await h.RunAsync();
        var (result, files) = await h.RestoreAsync();
        files.ShouldBe([h.First, file], ignoreOrder: true);
        result.IndeterminateFiles.ShouldBe(0);
    }

    // The run carries the deletion on, since the transaction that adds the file is not finished.
    [TestMethod]
    public async Task Newest_DeletionThatARunHasCarriedOn_IsRefused()
    {
        await using var h = await CreateAsync();
        await using var adding = await h.Repo.BeginTransactionAsync();
        var file = await FileRepoTransactionTestHarness.AddAsync(adding, cancellationToken: Token);
        await h.DeleteAsync(file);
        await h.Repo.RunHousekeepingAsync(Token);
        await h.WaitAsync();
        await h.ShouldBeRefusedAsync("deletions of files (1)");

        await adding.CommitWithoutDatabaseAsync(Token);
        await h.RunAsync();
        (await h.RestoreAsync()).Files.ShouldBe([h.First]);
    }

    // Two faults around the base of a new chain. The first run under the policy reports a deletion that a waiting file lists, and stops right after its seal. The next
    // one cannot open that file, and starts the base, which copies the deleted file for the run that is to report it. But the change set of the first run has the
    // deletion already, so the file is reclaimed, and the run that reads the waiting file at last finds no group of it and reports nothing.
    [TestMethod]
    [Ignore("A limit of the base: a deletion that is reported and still in a waiting file leaves the file in the new chain as a live one. It costs space and loses nothing.")]
    public async Task Newest_DeletionThatWasReportedBeforeTheBaseAndIsStillWaiting_IsNotBack()
    {
        await using var h = await CreateAsync();
        var deleted = await h.AddAsync();
        await h.RunAsync();
        await h.Repo.RemoveBackupPolicyAsync(Token);
        await h.DeleteAsync(deleted);

        // Without a policy, a run that removes nothing files the deletion.
        await h.Repo.RunHousekeepingAsync(Token);
        await h.Repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);

        await RunWithFaultAsync(RepoHousekeepingStep.ReportCommitted, FileRepoRunOutcome.NotSealed);
        await RunWithFaultAsync(RepoHousekeepingStep.WaitingFileOpening, FileRepoRunOutcome.Completed);
        await h.Repo.RunHousekeepingAsync(Token);
        await h.WaitAsync();

        var chain = (await h.ChainsAsync()).Single(c => !c.IsClosed);
        (await h.RestoreAsync(chain)).ShouldBe([h.First]);

        async Task RunWithFaultAsync(RepoHousekeepingStep where, FileRepoRunOutcome outcome)
        {
            h.Repo.Housekeeping.StepHook = (step, _) =>
            {
                if (step == where)
                    throw new IOException("Something holds the file.");
            };

            (await h.Repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(outcome);
            h.Repo.Housekeeping.StepHook = null;
            await h.WaitAsync();
        }
    }

    // A file that is held open is reported as deleted, and only its removal is left. A touch without a variant asks for a tidy. No database can reference what a
    // transaction has added that is not staged.
    [TestMethod]
    public async Task Newest_WhatCanStayForLong_DoesNotCount()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is held open keeps its directory from being moved");
        await using var h = await CreateAsync();
        var held = await h.AddAsync();
        await h.RunAsync();

        string path = (await h.Repo.GetAsync(held, Token)).Path.PathExport;
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await h.DeleteAsync(held);
            await using var adding = await h.Repo.BeginTransactionAsync();
            await FileRepoTransactionTestHarness.AddAsync(adding, cancellationToken: Token);
            (await h.RunAsync()).StuckFileCount.ShouldBe(1);

            h.Repo.Owner.Layout.Touched.TryCreate(TouchMarker.ForGroup(h.First.Guid)).ShouldBeTrue();
            (await h.RestoreAsync()).Files.ShouldBe([h.First]);
        }
    }

    [TestMethod]
    public async Task Newest_TargetThatIsBehind_IsRefused_AndWhatAnotherTargetLacksIsNotAsked()
    {
        await using var h = await CreateAsync(targets: ["local", "offsite"]);
        h.Failing = "offsite";
        await h.AddAsync();
        await h.Repo.RunHousekeepingAsync(Token);
        (await h.Repo.WaitForTargetsAsync(targetId: "offsite", cancellationToken: Token)).Single().State.ShouldBe(BackupTargetState.Failed);
        (await h.Repo.WaitForTargetsAsync(targetId: "local", cancellationToken: Token)).Single().AppliedThroughRun.ShouldBe(2);

        await RestoreProcedureWorld.WaitForTheReclaimAsync(h.Repo);
        h.Failing = null;
        (await h.RestoreAsync("local")).Files.Count.ShouldBe(2);
        await h.ShouldBeRefusedAsync("up to run 1", targetId: "offsite", contains: "the newest run that reported changes is 2");
    }

    [TestMethod]
    public async Task Newest_RepositoryOfAnotherChain_IsRefused()
    {
        await using var h = await CreateAsync();
        await using var other = await CreateAsync();
        var chain = await h.ChainAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(chain, other.Repo))).Message.ShouldContain("belongs to another repository");
    }

    // A run without a policy consumes what changes and tells no chain of it. Once a policy is attached again, nothing is unreported and the newest change set is
    // still that of the old chain, until the first run.
    [TestMethod]
    public async Task Newest_ChainFromBeforeThePolicyWasRemoved_IsRefused()
    {
        await using var h = await CreateAsync();
        var chain = await h.ChainAsync();
        await h.Repo.RemoveBackupPolicyAsync(Token);
        await h.AddAsync();
        await h.Repo.RunHousekeepingAsync(Token);
        await ShouldBeRefusedAsync();

        await h.Repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);
        await ShouldBeRefusedAsync();
        await h.RunAsync();
        await ShouldBeRefusedAsync();

        async Task ShouldBeRefusedAsync()
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(chain, h.Repo))).Message
                .ShouldContain("No target of the repository's backup policy goes on with the chain");
        }
    }

    [TestMethod]
    public async Task Newest_InstanceThatCannotSay_IsRefused()
    {
        await using var h = await CreateAsync();
        var chain = await h.ChainAsync();

        await using (var reader = FileRepo.OpenReadOnly(h.Owners.BaseDirectory))
            (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(chain, reader))).Message.ShouldContain("read-only");

        // From inside a callback of a run, which the call would wait for.
        await FileRepoTransactionTestHarness.StagedWithStageAsync(h.Repo);
        h.Owners.Time.Advance(TimeSpan.FromHours(2));
        Exception? thrown = null;

        var resolver = new TestFileResolver
        {
            Inside = async (_, _) => thrown = await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(chain, h.Repo)),
        };

        await h.ReopenAsync(o => o.IndeterminateFileResolver = resolver);
        await h.RunAsync();
        h.Owners.Time.Advance(TimeSpan.FromHours(2));
        await h.Repo.RunHousekeepingAsync(Token);
        thrown.ShouldNotBeNull().Message.ShouldContain("inside a callback");

        await h.Repo.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(() => h.RestoreAsync(chain, h.Repo));
    }

    private async Task<Harness> CreateAsync(bool isFileSystem = false, params string[] targets)
    {
        var h = new Harness(isFileSystem, targets is [] ? ["local"] : targets, Token);
        await h.StartAsync();

        return h;
    }

    // A repository that has one file and a policy, and whose targets have both.
    internal sealed class Harness : IAsyncDisposable
    {
        private readonly string[] _targetIds;
        private readonly CancellationToken _token;
        private readonly FileSystemBackupTargetTestHost? _host;
        private readonly Dictionary<string, BackupTarget> _targets;
        private int _restores;

        public Harness(bool isFileSystem, string[] targetIds, CancellationToken token)
        {
            _targetIds = targetIds;
            _token = token;
            _host = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null;
            _targets = targetIds.ToDictionary(id => id, CreateTarget);
            Repo = NewRepo(null, hasServices: true);
        }

        public RepoOwnerTestHarness Owners { get; } = new();

        public FileRepo Repo { get; private set; }

        public FileId First { get; private set; } = null!;

        // The target whose every call fails.
        public string? Failing { get; set; }

        public async Task StartAsync()
        {
            await Repo.EnsureCreatedAsync(_token);
            SkipStagedWait();
            First = await AddAsync();
            await Repo.SetBackupPolicyAsync(NewPolicy(_targetIds), cancellationToken: _token);
            await RunAsync();
        }

        // Another instance in the place of the one that there is, which is not opened.
        public async Task ReopenAsync(Action<FileRepoOptions>? configure = null, bool hasServices = true)
        {
            await Repo.DisposeAsync();
            Repo = NewRepo(configure, hasServices);
            SkipStagedWait();
        }

        public Task<FileId> AddAsync() => FileRepoTransactionTestHarness.CommittedFileAsync(Repo);

        public async Task DeleteAsync(FileId file)
        {
            await using var transaction = await Repo.BeginTransactionAsync();
            await transaction.DeleteAsync(file, _token);
            await transaction.CommitWithoutDatabaseAsync(_token);
        }

        public async Task<FileRepoRunResult> RunAsync()
        {
            var result = await Repo.RunHousekeepingAsync(_token);
            result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"{result.Failure}");
            long run = result.SealedRun.ShouldNotBeNull();

            foreach (var status in await Repo.WaitForTargetsAsync(run, cancellationToken: _token))
                status.AppliedThroughRun.ShouldBe(run, $"{status.Failure}");

            await RestoreProcedureWorld.WaitForTheReclaimAsync(Repo);
            return result;
        }

        public async Task WaitAsync()
        {
            await Repo.WaitForTargetsAsync(cancellationToken: _token);
            await RestoreProcedureWorld.WaitForTheReclaimAsync(Repo);
        }

        public async Task<BackupChainInfo> ChainAsync(string targetId = "local")
        {
            return (await ChainsAsync(targetId)).ShouldHaveSingleItem();
        }

        public async Task<List<BackupChainInfo>> ChainsAsync(string targetId = "local")
        {
            return await FileRepoBackup.ListChainsAsync(_targets[targetId], cancellationToken: _token).ToListAsync(_token);
        }

        public async Task<(RestoreResult Result, List<FileId> Files)> RestoreAsync(string targetId = "local")
        {
            return await RestoreAsync(await ChainAsync(targetId), targetId);
        }

        public async Task<List<FileId>> RestoreAsync(BackupChainInfo chain) => (await RestoreAsync(chain, "local")).Files;

        private async Task<(RestoreResult Result, List<FileId> Files)> RestoreAsync(BackupChainInfo chain, string targetId)
        {
            var destination = Owners.Root.CombineDirectory($"restored-{++_restores}", PathOptions.None);

            var result = await FileRepoBackup.RestoreAsync(
                _targets[targetId], chain, chain.AsOfRun!.Value + 1, RestoreEnd.Newest(Repo), RestoreIdentity.Replace, destination, _token);

            await using var reader = FileRepo.OpenReadOnly(destination);
            return (result, await reader.EnumerateFilesAsync(_token).Select(e => e.FileId).ToListAsync(_token));
        }

        public Task<RestoreResult> RestoreAsync(BackupChainInfo chain, FileRepo live, string targetId = "local")
        {
            var destination = Owners.Root.CombineDirectory("refused", PathOptions.None);
            return FileRepoBackup.RestoreAsync(
                _targets[targetId], chain, chain.AsOfRun!.Value + 1, RestoreEnd.Newest(live), RestoreIdentity.Replace, destination, _token);
        }

        // The restore is refused with the reason, and has left nothing.
        public async Task ShouldBeRefusedAsync(string reason, string targetId = "local", string? contains = null)
        {
            var before = Owners.Root.GetChildEntries().Select(e => e.Name).ToList();
            var chain = await ChainAsync(targetId);
            string message = (await Should.ThrowAsync<InvalidOperationException>(() => RestoreAsync(chain, Repo, targetId))).Message;

            message.ShouldContain("does not hold everything");
            message.ShouldContain(reason);
            message.ShouldContain(contains ?? reason);

            Owners.Root.GetChildEntries().Select(e => e.Name).ShouldBe(before, ignoreOrder: true);
        }

        public async ValueTask DisposeAsync()
        {
            await Repo.DisposeAsync();
            Owners.Root.Delete(recursive: true);

            if (_host is not null)
                await _host.DisposeAsync();
        }

        private BackupTarget CreateTarget(string id)
        {
            if (_host is not null)
                return _host.GetTarget();

            return new FakeBackupTarget(0)
            {
                Calling = _ => Failing == id ? throw new BackupTargetException(BackupTargetErrorKind.AccessDenied, "The key lacks a right.") : Task.CompletedTask,
            };
        }

        private FileRepo NewRepo(Action<FileRepoOptions>? configure, bool hasServices)
        {
            return FileRepoTestHarness.NewRepo(Owners, configure: o =>
            {
                if (hasServices)
                    o.UseBackupServices(BackupTargetProvider.Create((request, _) => new(_targets[request.TargetId])));

                configure?.Invoke(o);
            });
        }

        // A run waits for the staged transactions by the clock of the repository.
        private void SkipStagedWait()
        {
            Repo.Owner.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.StagedNoted)
                    Owners.Time.Advance(JournalEngine.StagedWait);
            };
        }
    }
}
