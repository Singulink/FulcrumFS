using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The reclaim as an application sees it: a repository with two targets and the real work on them, from the deletion of a file to the space that it leaves. The
// base of each target is made by the test.
[PrefixTestClass]
public sealed class FileRepoReclaimTests
{
    private static readonly string[] _targetIds = ["local", "offsite"];

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task DeletedFiles_LeaveTheRepository_OnceEveryTargetHasThem_AndNotWhileOneIsBehind()
    {
        var owners = new RepoOwnerTestHarness();
        var targets = _targetIds.ToDictionary(id => id, _ => new FakeBackupTarget(0));
        var layout = owners.Layout;
        await CreateWithBasesAsync(owners, targets);

        await using var repo = NewRepo(owners, targets);
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);
        var kept = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var first = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        await RunAndWaitAsync(repo);
        await DeleteAsync(repo, first);

        // The files are gone for readers at once, and from the repository once both targets have them.
        (await RunAndWaitAsync(repo)).ShouldAllBe(s => s.State == BackupTargetState.UpToDate);
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(first, TestContext.CancellationToken));
        IsRetained(first).ShouldBeFalse();
        SealedChangeSets.FileNames(layout).ShouldBeEmpty();

        // With one target away they stay.
        targets["offsite"].Calling = _ => throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The target is away.");
        var second = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        await DeleteAsync(repo, second);
        var statuses = await RunAndWaitAsync(repo);
        statuses.Select(s => s.State).ShouldBe([BackupTargetState.UpToDate, BackupTargetState.Failed]);
        IsRetained(second).ShouldBeTrue();
        SealedChangeSets.FileNames(layout).Count.ShouldBe(1);

        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        (result.SealedRun, result.FilesReclaimed, result.FilesRemoved, result.ReclaimFailure).ShouldBe((null, 0, 0, null));
        await SettleAsync(repo);
        IsRetained(second).ShouldBeTrue();

        // It is back, and a run with nothing to report brings it on.
        targets["offsite"].Calling = null;
        (await RunAndWaitAsync(repo)).ShouldAllBe(s => s.State == BackupTargetState.UpToDate);
        IsRetained(second).ShouldBeFalse();
        SealedChangeSets.FileNames(layout).ShouldBeEmpty();
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).FilesReclaimed.ShouldBe(1);
        (await repo.GetAsync(kept, TestContext.CancellationToken)).ShouldNotBeNull();

        // Each target has kept them all.
        foreach (var target in targets.Values)
        {
            var chain = (await FileSystemBackupTestChain.ListChainsAsync(target)).ShouldHaveSingleItem();
            var keys = target.GetObjects(chain).Keys;

            foreach (var file in new[] { kept, first, second })
                keys.ShouldContain($"{BackupChainLayout.GetGroupKey(file.Guid)}/$main.txt");
        }

        bool IsRetained(FileId file) => layout.GetRetainedGroupDirectory(file.Guid).Exists;
    }

    private static FileRepo NewRepo(RepoOwnerTestHarness owners, Dictionary<string, FakeBackupTarget> targets)
    {
        var provider = BackupTargetProvider.Create((request, _) => new(targets[request.TargetId]));
        return FileRepoTestHarness.NewRepo(owners, configure: o => o.UseBackupServices(provider));
    }

    // An empty repository with a policy, and for each target a chain whose base was made at the run 1.
    private async Task CreateWithBasesAsync(RepoOwnerTestHarness owners, Dictionary<string, FakeBackupTarget> targets)
    {
        var policy = NewPolicy([.. targets.Keys]);
        Guid repositoryId;

        await using (var repo = NewRepo(owners, targets))
        {
            await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            await repo.SetBackupPolicyAsync(policy, cancellationToken: TestContext.CancellationToken);
            repositoryId = repo.RepositoryId;
        }

        var backup = owners.Layout.Backup;
        var run = BackupApplyTestHarness.Reference(1);
        BackupKeyFile.Write(backup.SequenceFile, new BackupSequenceFile(run).GetContent());

        foreach (var (id, target) in targets)
        {
            var address = new BackupChainAddress(repositoryId, Guid.NewGuid());
            await using var writer = await target.OpenWriterAsync(address, BackupChainOpenMode.CreateIfMissing, TestContext.CancellationToken);
            var info = new BackupChainInfoFile(address.ChainId, repositoryId, BackupTargetContent.AllFiles, policy) { AsOf = run, FirstRestorableRun = 2 };
            var manifest = new ManifestHeader(address.ChainId, run, 1, null, BackupApplyTestHarness.Times(1));

            await BackupApplyTestHarness.CommitAsync(writer, BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));
            await BackupApplyTestHarness.CommitAsync(writer, BackupChainLayout.GetManifestKey(1), RestoreTestHarness.Write(manifest, []));
            BackupKeyFile.Write(backup.GetCursorFile(id), new BackupCursorFile(address.ChainId, BackupTargetContent.AllFiles, run).GetContent());
        }
    }

    private async Task DeleteAsync(FileRepo repo, FileId file)
    {
        await using var transaction = await repo.BeginTransactionAsync();
        await transaction.DeleteAsync(file, TestContext.CancellationToken);
        await transaction.CommitWithoutDatabaseAsync();
    }

    private async Task<IReadOnlyList<BackupTargetStatus>> RunAndWaitAsync(FileRepo repo)
    {
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await repo.WaitForTargetsAsync(cancellationToken: TestContext.CancellationToken);
        await SettleAsync(repo);

        return repo.Owner.BackupTargets.GetStatuses();
    }

    // The wait for the targets returns once they have the run, and neither waits for the end of their passes nor for the reclaim that follows.
    private static Task SettleAsync(FileRepo repo)
    {
        var targets = repo.Owner.BackupTargets;
        return RepoOwnerTestHarness.WaitUntilAsync(() => targets.GetStatuses().All(s => s.State is not BackupTargetState.ApplyRunning) && !targets.IsReclaiming);
    }
}
