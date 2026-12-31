using FulcrumFS.Backup;

namespace FulcrumFS;

// The first full backup of a target through the public class: a policy is attached to a repository that has files, a housekeeping run starts the base, and the
// application waits for its targets.
[PrefixTestClass]
public sealed class FileRepoBackupBaseTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task PolicyThatIsAttached_GetsAChainOfEverythingThere_AndEachRunAfterIt()
    {
        var owners = new RepoOwnerTestHarness();
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C);
        await using var repo = NewRepo(owners, (_, _) => host.GetTarget());
        await repo.EnsureCreatedAsync(Token);

        var kept = await AddAsync(repo, "kept");
        var changed = await AddAsync(repo, "changed");
        var deletedBefore = await AddAsync(repo, "deleted before");
        var deletedAfter = await AddAsync(repo, "deleted after");
        await repo.AddVariantAsync(changed, "thumb", RepoVariantsTestHarness.Data("one"), cancellationToken: Token);
        await DeleteAsync(repo, deletedBefore);

        await repo.SetBackupPolicyAsync(BackupPolicyTestSupport.NewPolicy("local"), cancellationToken: Token);
        var result = await repo.RunHousekeepingAsync(Token);
        result.SealedRun.ShouldBe(1);
        await WaitAsync(repo, 1);

        // What was deleted before the base is in no chain, and only the files that are live are there.
        await ShouldRestoreAsync(repo, host.GetTarget(), kept, changed, deletedAfter);

        await DeleteAsync(repo, deletedAfter);
        var added = await AddAsync(repo, "added");
        await repo.ReplaceVariantAsync(changed, "thumb", RepoVariantsTestHarness.Data("two"), cancellationToken: Token);
        (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(2);
        await WaitAsync(repo, 2);
        await ShouldRestoreAsync(repo, host.GetTarget(), kept, changed, added);

        // The repository has kept the deleted file for the target alone.
        await WaitForTheReclaimAsync(repo);
        repo.Owner.Layout.GetRetainedGroupDirectory(deletedAfter.Guid).Exists.ShouldBeFalse();
        repo.Owner.Layout.GetRetainedGroupDirectory(deletedBefore.Guid).Exists.ShouldBeFalse();

        // The chain as a repository of its own has the files with their content, and the deleted one as well, which a restore to an earlier point can want.
        var chain = (await FileRepoBackup.ListChainsAsync(host.GetTarget(), cancellationToken: Token).ToListAsync(Token)).ShouldHaveSingleItem();
        (chain.AsOfRun, chain.FirstRestorableRun).ShouldBe((2, 2));

        await using var backup = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)host.GetTarget(), chain);

        foreach (var file in new[] { kept, changed, deletedAfter, added })
            File.Exists((await backup.GetAsync(file, Token)).Path.PathExport).ShouldBeTrue();

        File.ReadAllText((await backup.GetVariantAsync(changed, "thumb", Token)).Path.PathExport).ShouldBe("two");
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await backup.GetAsync(deletedBefore, Token));
    }

    // The base of the first target hangs in a call. The second gets its own, and the runs after it, and the first has everything once it goes on.
    [TestMethod]
    public async Task TargetThatIsAddedLater_GetsItsBase_WhileThatOfTheFirstGoesOn()
    {
        var owners = new RepoOwnerTestHarness();
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.None);
        var slow = new FakeBackupTarget(1);
        await using var repo = NewRepo(owners, (request, _) => request.TargetId is "local" ? slow : host.GetTarget());
        await repo.EnsureCreatedAsync(Token);

        var first = await AddAsync(repo, "first");
        var deleted = await AddAsync(repo, "deleted while the first base is made");
        await repo.SetBackupPolicyAsync(BackupPolicyTestSupport.NewPolicy("local"), cancellationToken: Token);

        var called = new TaskCompletionSource();
        var goesOn = new TaskCompletionSource();

        slow.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.Put && called.TrySetResult())
                await goesOn.Task;
        };

        (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(1);
        await called.Task.WaitAsync(RepoOwnerTestHarness.Timeout, Token);

        await repo.SetBackupPolicyAsync(BackupPolicyTestSupport.NewPolicy("local", "offsite"), cancellationToken: Token);
        await DeleteAsync(repo, deleted);
        (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(2);
        await WaitAsync(repo, 2, "offsite");
        await ShouldRestoreAsync(repo, host.GetTarget(), first);

        // The first target holds the gate: it has no copy of the deleted file yet.
        repo.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
        repo.Owner.BackupTargets.IsReclaiming.ShouldBeFalse();
        repo.Owner.Layout.GetRetainedGroupDirectory(deleted.Guid).Exists.ShouldBeTrue();

        goesOn.SetResult();
        await WaitAsync(repo, 2);
        await ShouldRestoreAsync(repo, slow, first);
        repo.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldNotBeNull().Run.ShouldBe(2);
        await WaitForTheReclaimAsync(repo);
        repo.Owner.Layout.GetRetainedGroupDirectory(deleted.Guid).Exists.ShouldBeFalse();
    }

    // A target that answers and on which no base can be made costs one change set, and not one for each run: what fails, fails after the base file was written.
    [TestMethod]
    [DataRow(FakeBackupOperation.OpenWriter)]
    [DataRow(FakeBackupOperation.Commit)]
    [DataRow(FakeBackupOperation.Put)]
    [DataRow(null)]
    public async Task TargetOnWhichNoBaseCanBeMade_CostsOneEmptyChangeSet_AndNotOneForEachRun(object? failing)
    {
        var owners = new RepoOwnerTestHarness();
        var target = new FakeBackupTarget(1);
        bool fails = true;

        target.Calling = call => fails && call.Operation == (FakeBackupOperation?)failing
            ? throw new BackupTargetException(BackupTargetErrorKind.AccessDenied, "The key lacks a right.")
            : Task.CompletedTask;

        await using var repo = NewRepo(owners, (_, _) => target);
        await repo.EnsureCreatedAsync(Token);
        var file = await AddAsync(repo, "file");

        // Without a call that fails it is a target for deleted files only, which this version cannot make a chain for.
        var policyTarget = new BackupPolicyTarget("local") { Content = failing is null ? BackupTargetContent.DeletedFilesOnly : BackupTargetContent.AllFiles };
        var policy = new BackupPolicy(TimeSpan.FromDays(30), policyTarget) { TimeValidation = BackupTimeValidation.SystemClock };
        await repo.SetBackupPolicyAsync(policy, cancellationToken: Token);
        var changeSets = new SealedChangeSets(owners.Layout);

        for (int run = 1; run <= 4; run++)
        {
            (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBe(run is 1 ? 1 : null);
            var status = (await repo.WaitForTargetsAsync(cancellationToken: Token)).ShouldHaveSingleItem();
            (status.State, status.AppliedThroughRun).ShouldBe((BackupTargetState.Failed, null));
            repo.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
        }

        changeSets.All.Count.ShouldBe(1);

        if (failing is null)
            return;

        // The same base goes on once the target lets it.
        fails = false;
        (await repo.RunHousekeepingAsync(Token)).SealedRun.ShouldBeNull();
        await WaitAsync(repo, 1);
        await ShouldRestoreAsync(repo, target, file);
        changeSets.InSequenceFile.ShouldNotBeNull().Run.ShouldBe(1);
        await WaitForTheReclaimAsync(repo);
        changeSets.All.ShouldBeEmpty();
    }

    private static FileRepo NewRepo(RepoOwnerTestHarness owners, Func<BackupTargetRequest, CancellationToken, BackupTarget> getTarget)
    {
        var provider = BackupTargetProvider.Create((request, token) => new(getTarget(request, token)));
        return FileRepoTestHarness.NewRepo(owners, configure: o => o.UseBackupServices(provider));
    }

    private async Task<FileId> AddAsync(FileRepo repo, string content)
    {
        await using var transaction = await repo.BeginTransactionAsync();
        var file = await FileRepoTransactionTestHarness.AddAsync(transaction, content, Token);
        await transaction.CommitWithoutDatabaseAsync();

        return file;
    }

    private static async Task DeleteAsync(FileRepo repo, FileId file)
    {
        await using var transaction = await repo.BeginTransactionAsync();
        await transaction.DeleteAsync(file);
        await transaction.CommitWithoutDatabaseAsync();
    }

    private async Task WaitAsync(FileRepo repo, long run, string? targetId = null)
    {
        foreach (var status in await repo.WaitForTargetsAsync(run, targetId, Token))
            status.AppliedThroughRun.ShouldBe(run, $"{status.TargetId}: {status.State} {status.Failure}");
    }

    // The end of the last pass starts it, which can be a moment after the target has the run.
    private static Task WaitForTheReclaimAsync(FileRepo repo)
    {
        var targets = repo.Owner.BackupTargets;

        return RepoOwnerTestHarness.WaitUntilAsync(
            () => targets.GetStatuses().All(s => s.State is BackupTargetState.UpToDate) && !targets.IsReclaiming && !targets.IsCheckingChain);
    }

    // A restore to now gives back the files and nothing else.
    private async Task ShouldRestoreAsync(FileRepo repo, BackupTarget target, params FileId[] files)
    {
        var address = await target.ListChainsAsync(repo.Owner.RepositoryId, Token).SingleAsync(Token);
        var chain = await BackupApplyTestHarness.ReadChainAsync(target, address);
        var info = BackupApplyTestHarness.ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]);
        long newest = info.AsOf.ShouldNotBeNull().Run;
        info.FirstRestorableRun.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(newest + 1);
        info.Bytes.ShouldBe(BackupApplyTestHarness.GroupsOf(chain).Values.Sum(BackupApplyTestHarness.Size));

        var directory = repo.Owner.Layout.BaseDirectory.ParentDirectory!.CombineDirectory("restore", PathOptions.None);
        var results = await BackupChainRestoreTests.EvaluateAsync(address.ChainId, directory, chain, new RestoreSpan(newest + 1, newest));

        results.ShouldAllBe(r => r.IsInChain && r.Outcome != RestoreOutcome.Indeterminate);
        results.Where(r => r.Outcome is RestoreOutcome.Live).Select(r => r.FileGuid).ShouldBe(files.Select(f => f.Guid), ignoreOrder: true);
    }
}
