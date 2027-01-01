using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The calls about a backup policy as an application makes them, with real chains on real targets: a new chain, the removal of a target and that of the policy, and
// what is left on the targets. The steps of each call, and what interrupts them, are in RepoOwnerDetachTests, RepoOwnerNewChainTests and
// RepoOwnerTargetRemovalTests.
[PrefixTestClass]
public sealed class FileRepoBackupLifecycleTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Chains_AreGivenUpAndClosed_AndTheNumbersOfTheRunsGoOn(bool isFileSystem)
    {
        var owners = new RepoOwnerTestHarness();
        await using var host = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null;
        var target = host?.GetTarget() ?? new FakeBackupTarget(0);
        var provider = BackupTargetProvider.Create((request, _) => new(request.TargetId is "local" or "other" ? target : null));
        await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero), o => o.UseBackupServices(provider));
        await repo.EnsureCreatedAsync(Token);
        await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);

        var kept = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var deleted = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        await RunAsync(1, "local");
        var first = (await ChainsAsync()).ShouldHaveSingleItem();
        (first.IsClosed, first.AsOfRun).ShouldBe((false, 1));

        // A new chain, in place of one that is in order. The old one keeps the file that is deleted before the new one begins.
        await DeleteAsync(deleted);
        (await repo.StartNewBackupChainAsync("LOCAL", Token)).ShouldBeEmpty();
        (await ChainsAsync()).ShouldHaveSingleItem().IsClosed.ShouldBeTrue();
        await RunAsync(2, "local");
        var chains = await ChainsAsync();
        chains.Count.ShouldBe(2);
        var second = chains.Single(c => c.ChainId != first.ChainId);
        (second.IsClosed, second.AsOfRun).ShouldBe((false, 2));
        (await GroupsAsync(first)).ShouldBe([kept.Guid, deleted.Guid], ignoreOrder: true);
        (await GroupsAsync(second)).ShouldBe([kept.Guid]);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !owners.Layout.GetRetainedGroupDirectory(deleted.Guid).Exists);

        // One target in place of another.
        var result = await repo.SetBackupPolicyAsync(NewPolicy("other"), BackupPolicyChanges.RemoveTargets, Token);
        result.TargetsAdded.ShouldBe(["other"]);
        result.TargetsRemoved.ShouldBe(["local"]);
        result.ChainsLeftOpen.ShouldBeEmpty();
        (await ChainsAsync()).ShouldAllBe(c => c.IsClosed);
        await RunAsync(3, "other");

        // Without the policy the deleted file is the removal rule's, which removes it at the next run.
        await DeleteAsync(kept);
        (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(4);
        result = await repo.RemoveBackupPolicyAsync(Token);
        (result.Changed, result.Attached).ShouldBe((true, false));
        result.TargetsRemoved.ShouldBe(["other"]);
        result.ChainsLeftOpen.ShouldBeEmpty();
        repo.BackupChainsToClose.ShouldBeEmpty();
        repo.BackupPolicy.ShouldBeNull();
        (await ChainsAsync()).ShouldAllBe(c => c.IsClosed);
        (await repo.RemoveBackupPolicyAsync(Token)).Changed.ShouldBeFalse();

        owners.Time.Advance(TimeSpan.FromSeconds(2));
        var run = await repo.RunHousekeepingAsync(Token);
        (run.Outcome, run.HasBackupPolicy, run.SealedRun, run.Targets.Count).ShouldBe((FileRepoRunOutcome.Completed, false, null, 0));
        owners.Layout.GetRetainedGroupDirectory(kept.Guid).Exists.ShouldBeFalse();

        // And back again, with chains of its own.
        await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);
        await RunAsync(5, "local");
        (await ChainsAsync()).Where(c => !c.IsClosed).ShouldHaveSingleItem().AsOfRun.ShouldBe(5);

        async Task RunAsync(long number, string targetId)
        {
            (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(number);
            var status = (await repo.WaitForTargetsAsync(number, targetId, Token)).ShouldHaveSingleItem();
            status.AppliedThroughRun.ShouldBe(number, $"{status.Failure}");
            await RepoOwnerTestHarness.WaitUntilAsync(
                () => repo.Owner.BackupTargets.GetStatuses().Single().State is BackupTargetState.UpToDate && !repo.Owner.BackupTargets.IsReclaiming);
        }

        async Task DeleteAsync(FileId file)
        {
            await using var transaction = await repo.BeginTransactionAsync();
            await transaction.DeleteAsync(file);
            await transaction.CommitWithoutDatabaseAsync();
        }

        async Task<List<BackupChainInfo>> ChainsAsync()
        {
            var all = new List<BackupChainInfo>();

            await foreach (var chain in FileRepoBackup.ListChainsAsync(target, repo.Owner.RepositoryId, Token))
                all.Add(chain);

            return all;
        }

        async Task<IEnumerable<Guid>> GroupsAsync(BackupChainInfo chain)
        {
            return BackupApplyTestHarness.GroupsOf(await BackupApplyTestHarness.ReadChainAsync(target, chain.Address)).Keys;
        }
    }

    // A target that gets deleted files only, beside one that gets all files. Whichever is given up, its chain is closed with what it has, and the other goes on alone.
    [TestMethod]
    [DataRow("all", false)]
    [DataRow("deleted", false)]
    [DataRow("content", false)]
    [DataRow("policy", false)]
    [DataRow("all", true)]
    [DataRow("deleted", true)]
    [DataRow("content", true)]
    [DataRow("policy", true)]
    public async Task TargetsOfBothKinds_AreGivenUpAlike(string what, bool isFileSystem)
    {
        var owners = new RepoOwnerTestHarness();
        await using var allHost = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null;
        await using var deletedHost = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null;

        var targets = new Dictionary<string, BackupTarget>
        {
            ["all"] = allHost?.GetTarget() ?? new FakeBackupTarget(0),
            ["deleted"] = deletedHost?.GetTarget() ?? new FakeBackupTarget(0),
        };

        var all = new BackupPolicyTarget("all");
        var deletedOnly = new BackupPolicyTarget("deleted") { Content = BackupTargetContent.DeletedFilesOnly };
        var provider = BackupTargetProvider.Create((request, _) => new(targets[request.TargetId]));
        await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero), o => o.UseBackupServices(provider));
        await repo.EnsureCreatedAsync(Token);
        await repo.SetBackupPolicyAsync(Policy(all, deletedOnly), cancellationToken: Token);

        var kept = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var first = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var second = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        await RunAsync(1);
        await DeleteAsync(first);
        await RunAsync(2);
        owners.Layout.GetRetainedGroupDirectory(first.Guid).Exists.ShouldBeFalse();
        var allChain = (await ChainsAsync("all")).ShouldHaveSingleItem();
        var deletedChain = (await ChainsAsync("deleted")).ShouldHaveSingleItem();
        (allChain.Content, deletedChain.Content).ShouldBe((BackupTargetContent.AllFiles, BackupTargetContent.DeletedFilesOnly));

        var result = what switch
        {
            "all" => await repo.SetBackupPolicyAsync(Policy(deletedOnly), BackupPolicyChanges.RemoveTargets, Token),
            "deleted" => await repo.SetBackupPolicyAsync(Policy(all), BackupPolicyChanges.RemoveTargets, Token),
            "content" => await repo.SetBackupPolicyAsync(
                Policy(all, new BackupPolicyTarget("deleted")), BackupPolicyChanges.RemoveTargets, Token),
            _ => await repo.RemoveBackupPolicyAsync(Token),
        };

        string[] removed = what switch { "content" => ["deleted"], "policy" => ["all", "deleted"], _ => [what] };
        result.TargetsRemoved.ShouldBe(removed);
        result.ChainsLeftOpen.ShouldBeEmpty();

        await DeleteAsync(second);

        if (what is "policy")
            (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBeNull();
        else
            await RunAsync(3);

        // What was given up has what it had, and what goes on has the file that was deleted since. No target keeps anything in the repository any more.
        bool goesOnWithAll = !removed.Contains("all");
        bool goesOnWithDeleted = !removed.Contains("deleted");
        (await ChainsAsync("all")).ShouldHaveSingleItem().IsClosed.ShouldBe(!goesOnWithAll);
        (await ChainsAsync("deleted")).Single(c => c.ChainId == deletedChain.ChainId).IsClosed.ShouldBe(!goesOnWithDeleted);
        (await GroupsAsync("all", allChain)).ShouldBe([kept.Guid, first.Guid, second.Guid], ignoreOrder: true);
        (await GroupsAsync("deleted", deletedChain)).ShouldBe(goesOnWithDeleted ? [first.Guid, second.Guid] : [first.Guid], ignoreOrder: true);

        if (what is "content")
        {
            var renewed = (await ChainsAsync("deleted")).Single(c => c.ChainId != deletedChain.ChainId);
            (renewed.IsClosed, renewed.Content).ShouldBe((false, BackupTargetContent.AllFiles));
            (await GroupsAsync("deleted", renewed)).ShouldBe([kept.Guid]);
        }

        owners.Time.Advance(TimeSpan.FromSeconds(2));
        (await repo.RunHousekeepingAsync(Token)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !owners.Layout.GetRetainedGroupDirectory(second.Guid).Exists);
        owners.Layout.GetGroupDirectory(second.Guid).Exists.ShouldBeFalse();
        owners.Layout.GetGroupDirectory(kept.Guid).Exists.ShouldBeTrue();

        static BackupPolicy Policy(params BackupPolicyTarget[] targets) => NewPolicy("all") with { Targets = [.. targets] };

        async Task RunAsync(long number)
        {
            (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(number);

            foreach (var status in await repo.WaitForTargetsAsync(number, null, Token))
                status.AppliedThroughRun.ShouldBe(number, $"{status.Failure}");

            await RepoOwnerTestHarness.WaitUntilAsync(
                () => repo.Owner.BackupTargets.GetStatuses().All(s => s.State is BackupTargetState.UpToDate) && !repo.Owner.BackupTargets.IsReclaiming);
        }

        async Task DeleteAsync(FileId file)
        {
            await using var transaction = await repo.BeginTransactionAsync();
            await transaction.DeleteAsync(file);
            await transaction.CommitWithoutDatabaseAsync();
        }

        async Task<List<BackupChainInfo>> ChainsAsync(string targetId)
        {
            var chains = new List<BackupChainInfo>();

            await foreach (var chain in FileRepoBackup.ListChainsAsync(targets[targetId], repo.Owner.RepositoryId, Token))
                chains.Add(chain);

            return chains;
        }

        async Task<IEnumerable<Guid>> GroupsAsync(string targetId, BackupChainInfo chain)
        {
            return BackupApplyTestHarness.GroupsOf(await BackupApplyTestHarness.ReadChainAsync(targets[targetId], chain.Address)).Keys;
        }
    }

    // The base file names a chain that the target was never asked to create. There is nothing to close, and nothing is created for it.
    [TestMethod]
    public async Task TargetThatIsRemovedBeforeItsChainWasCreated_LeavesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        var target = new FakeBackupTarget(0);
        bool isAway = true;

        target.Calling = call => isAway && call.Operation is FakeBackupOperation.OpenWriter ? throw new IOException("The target is away.") : Task.CompletedTask;
        await using var repo = FileRepoTestHarness.NewRepo(owners, configure: o => o.UseBackupServices(BackupTargetProvider.Create((_, _) => new(target))));
        await repo.EnsureCreatedAsync(Token);
        await repo.SetBackupPolicyAsync(NewPolicy("local", "other"), cancellationToken: Token);
        await repo.RunHousekeepingAsync(Token);
        await RepoOwnerTestHarness.WaitUntilAsync(() => repo.Owner.BackupTargets.GetStatuses().All(s => s.State is BackupTargetState.Failed));
        TargetFiles(owners.Layout).ShouldBe(["local.base", "other.base"]);

        isAway = false;
        var result = await repo.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.RemoveTargets, Token);
        result.TargetsRemoved.ShouldBe(["other"]);
        result.ChainsLeftOpen.ShouldBeEmpty();
        repo.BackupChainsToClose.ShouldBeEmpty();
        int chains = 0;

        await foreach (var chain in FileRepoBackup.ListChainsAsync(target, repo.Owner.RepositoryId, Token))
            chains++;

        chains.ShouldBe(0);
    }

    [TestMethod]
    public async Task Calls_ThatCannotBeMade_Fail()
    {
        var owners = new RepoOwnerTestHarness();
        var refusals = new List<Exception>();
        FileRepo repo = null!;

        var resolver = IndeterminateFileResolver.Create((_, _) => default);
        repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.OnceBackedUp(async _ =>
        {
            refusals.Add(await Should.ThrowAsync<InvalidOperationException>(() => repo.RemoveBackupPolicyAsync()));
            refusals.Add(await Should.ThrowAsync<InvalidOperationException>(() => repo.StartNewBackupChainAsync("local")));
            return null;
        }));

        await repo.EnsureCreatedAsync(Token);
        await Should.ThrowAsync<ArgumentNullException>(() => repo.StartNewBackupChainAsync(null!, Token));
        await Should.ThrowAsync<ArgumentException>(() => repo.StartNewBackupChainAsync("no/id", Token));
        (await Should.ThrowAsync<InvalidOperationException>(() => repo.StartNewBackupChainAsync("local", Token))).Message.ShouldContain("has no backup policy");

        // The callback of the removal rule is asked about a deletion.
        await FileRepoTestHarness.CommitDeletionAsync(repo);
        await repo.RunHousekeepingAsync(Token);
        refusals.Count.ShouldBe(2);
        refusals.ShouldAllBe(ex => ex.Message.Contains("from inside a callback of a housekeeping run", StringComparison.Ordinal));

        await repo.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(() => repo.RemoveBackupPolicyAsync(Token));
        await Should.ThrowAsync<ObjectDisposedException>(() => repo.StartNewBackupChainAsync("local", Token));

        var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        await Should.ThrowAsync<InvalidOperationException>(() => reader.RemoveBackupPolicyAsync(Token));
        await Should.ThrowAsync<InvalidOperationException>(() => reader.StartNewBackupChainAsync("local", Token));
    }

    // The flag of a detach that is under way says nothing to a reader: what it reads is not changed by it.
    [TestMethod]
    public async Task ReadOnlyInstance_ReadsARepositoryWhoseDetachWasInterrupted()
    {
        var owners = new RepoOwnerTestHarness();
        FileId file;

        await using (var repo = FileRepoTestHarness.NewRepo(owners, configure: o => o.UseBackupServices(new RecordingProvider())))
        {
            await repo.EnsureCreatedAsync(Token);
            await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: Token);
            file = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
            PolicyCallTestSupport.InterruptAt(repo.Owner, RepoOwnerStep.DetachBackupRemoved);
            await Should.ThrowAsync<PolicyCallTestSupport.InterruptedException>(() => repo.RemoveBackupPolicyAsync(Token));
            repo.BackupPolicy.ShouldBeNull();
        }

        PolicyCallTestSupport.Flags(owners.Layout).ShouldBe((true, true));
        var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        (await reader.GetAsync(file, Token)).FileId.ShouldBe(file);
    }
}
