using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The public side of the backup policy: the services of an instance and the providers that come with the library, the property and the call of the
// repository, and what a housekeeping run does once a policy is attached. How the change is made is in the RepoOwnerPolicyTests.
[PrefixTestClass]
public sealed class FileRepoBackupPolicyTests
{
    public required TestContext TestContext { get; set; }

    // The providers and the services

    [TestMethod]
    public async Task FixedProvider_KnowsItsTargetsInAnyCase_AndKeepsACopy()
    {
        var target = new FakeBackupTarget(0);
        var targets = new Dictionary<string, BackupTarget> { ["Local"] = target };
        var provider = BackupTargetProvider.Fixed(targets);
        targets["offsite"] = target;

        (await provider.GetTargetAsync(new BackupTargetRequest("local", Guid.NewGuid()), TestContext.CancellationToken)).ShouldBeSameAs(target);
        (await provider.GetTargetAsync(new BackupTargetRequest("offsite", Guid.NewGuid()), TestContext.CancellationToken)).ShouldBeNull();

        Should.Throw<ArgumentNullException>(() => BackupTargetProvider.Fixed(null!));
        Should.Throw<ArgumentException>(() => BackupTargetProvider.Fixed(new Dictionary<string, BackupTarget> { ["a b"] = target }));
        Should.Throw<ArgumentException>(() => BackupTargetProvider.Fixed(new Dictionary<string, BackupTarget> { ["a"] = target, ["A"] = target }));
        Should.Throw<ArgumentException>(() => BackupTargetProvider.Fixed(new Dictionary<string, BackupTarget> { ["a"] = null! }));
    }

    [TestMethod]
    public async Task DelegateProvider_PassesTheRequestAndTheTokenOn()
    {
        var target = new FakeBackupTarget(0);
        var repositoryId = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();

        var provider = BackupTargetProvider.Create((request, token) =>
        {
            (request.TargetId, request.RepositoryId, token).ShouldBe(("local", repositoryId, cancellation.Token));
            return new(target);
        });

        (await provider.GetTargetAsync(new BackupTargetRequest("local", repositoryId), cancellation.Token)).ShouldBeSameAs(target);
        Should.Throw<ArgumentNullException>(() => BackupTargetProvider.Create(null!));
    }

    [TestMethod]
    public void UseBackupServices_SetsBoth_ReplacesWhatWasSet_AndIsRefusedOnceTheOptionsAreInUse()
    {
        var options = FileRepoTestHarness.NewOptions(new RepoOwnerTestHarness());
        var provider = new RecordingProvider();
        var timeSource = new FakeTimeSource();

        options.BackupServices.ShouldBeNull();
        Should.Throw<ArgumentNullException>(() => options.UseBackupServices(null!));

        options.UseBackupServices(provider, timeSource);
        (options.BackupServices!.TargetProvider, options.BackupServices.TimeSource).ShouldBe((provider, timeSource));

        options.UseBackupServices(provider);
        (options.BackupServices.TargetProvider, options.BackupServices.TimeSource).ShouldBe((provider, null));

        options.Freeze("options");
        options.ToRepoOwnerOptions().BackupServices.ShouldBeSameAs(options.BackupServices);
        Should.Throw<InvalidOperationException>(() => options.UseBackupServices(provider)).Message.ShouldContain("in use by a FileRepo");
    }

    [TestMethod]
    public void BackupTarget_CannotBeImplementedOutsideTheLibrary()
    {
        typeof(BackupTarget).IsAbstract.ShouldBeTrue();
        typeof(BackupTarget).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .ShouldHaveSingleItem().IsFamilyAndAssembly.ShouldBeTrue();
    }

    // The property and the call

    [TestMethod]
    public async Task BackupPolicy_IsKnownOnceTheRepositoryIsOpen_AndFollowsTheCalls()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = NewRepo(owners);

        Should.Throw<InvalidOperationException>(() => repo.BackupPolicy).Message.ShouldContain("not known until the repository has been opened");
        await repo.EnsureCreatedAsync(TestContext.CancellationToken);
        repo.BackupPolicy.ShouldBeNull();

        var policy = NewPolicy("local");
        (await repo.SetBackupPolicyAsync(policy, cancellationToken: TestContext.CancellationToken)).Attached.ShouldBeTrue();
        repo.BackupPolicy.ShouldBe(policy);
        (await repo.SetBackupPolicyAsync(policy, cancellationToken: TestContext.CancellationToken)).Changed.ShouldBeFalse();

        await repo.DisposeAsync();

        // The call opens the repository, as every operation does. An instance without services has the policy all the same.
        await using var next = FileRepoTestHarness.NewRepo(owners);
        (await next.SetBackupPolicyAsync(policy, cancellationToken: TestContext.CancellationToken)).Changed.ShouldBeFalse();
        next.BackupPolicy.ShouldBe(policy);
    }

    [TestMethod]
    public async Task WaitForTargets_ReportsEveryTargetOfThePolicy_OrTheOneNamedInAnyCase()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = NewRepo(owners);
        await repo.EnsureCreatedAsync(TestContext.CancellationToken);
        (await repo.WaitForTargetsAsync(cancellationToken: TestContext.CancellationToken)).ShouldBeEmpty();
        repo.BackupChainsToClose.ShouldBeEmpty();
        await repo.SetBackupPolicyAsync(NewPolicy("offsite", "local"), cancellationToken: TestContext.CancellationToken);

        var statuses = await repo.WaitForTargetsAsync(1, cancellationToken: TestContext.CancellationToken);
        statuses.Select(s => (s.TargetId, s.State, s.AppliedThroughRun)).ShouldBe(
            [("local", BackupTargetState.Behind, null), ("offsite", BackupTargetState.Behind, null)]);

        var status = (await repo.WaitForTargetsAsync(targetId: "OffSite", cancellationToken: TestContext.CancellationToken)).ShouldHaveSingleItem();
        (status.TargetId, status.LastAppliedAt, status.ChainBytes, status.LastTrimmedAt, status.TrimmedThroughRun, status.TrimSkipped, status.Failure)
            .ShouldBe(("offsite", null, null, null, null, false, null));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => repo.WaitForTargetsAsync(0));
        await Should.ThrowAsync<ArgumentException>(() => repo.WaitForTargetsAsync(targetId: "a b"));
        await Should.ThrowAsync<InvalidOperationException>(() => repo.WaitForTargetsAsync(targetId: "third"));

        await repo.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(() => repo.WaitForTargetsAsync());

        // An instance without services opens the repository for the call, and says why nothing gets to the targets.
        await using var next = FileRepoTestHarness.NewRepo(owners);
        (await next.WaitForTargetsAsync(cancellationToken: TestContext.CancellationToken)).ShouldAllBe(s => s.State == BackupTargetState.NotProvided);
    }

    [TestMethod]
    public async Task SetBackupPolicy_WithArgumentsThatAreNotValid_OrOnceDisposed_Fails()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = NewRepo(owners);
        await repo.EnsureCreatedAsync(TestContext.CancellationToken);

        await Should.ThrowAsync<ArgumentNullException>(() => repo.SetBackupPolicyAsync(null!, cancellationToken: TestContext.CancellationToken));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            repo.SetBackupPolicyAsync(NewPolicy("local"), (BackupPolicyChanges)4, TestContext.CancellationToken));
        await Should.ThrowAsync<OperationCanceledException>(repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: new(canceled: true)));

        await repo.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: TestContext.CancellationToken));
        BackupEntries(owners.Layout).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task SetBackupPolicy_FromInsideACallbackOfARun_Throws()
    {
        var owners = new RepoOwnerTestHarness();
        FileRepo? repo = null;
        Exception? thrown = null;

        var rule = DeletedFileRemoval.OnceBackedUp(async token =>
        {
            thrown = await Should.ThrowAsync<InvalidOperationException>(repo!.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: token));
            return null;
        });

        await using (repo = NewRepo(owners, rule))
        {
            await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            await FileRepoTestHarness.CommitDeletionAsync(repo);

            (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
            thrown.ShouldNotBeNull().Message.ShouldContain("from inside a callback of a housekeeping run");
            repo.BackupPolicy.ShouldBeNull();
        }
    }

    [TestMethod]
    public async Task ReadOnlyInstance_RefusesThePolicy_AndReadsARepositoryThatHasOne()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();
        owners.AttachPolicyOnDisk();
        var fileId = new FileId(owners.CreateExistingFile());

        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        Should.Throw<InvalidOperationException>(() => reader.BackupPolicy).Message.ShouldContain("'BackupPolicy' is not allowed");
        Should.Throw<InvalidOperationException>(() => reader.BackupChainsToClose).Message.ShouldContain("'BackupChainsToClose' is not allowed");
        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
    }

    // The run after an attach

    [TestMethod]
    public async Task Run_UnderAPolicy_ReportsWhatTransactionsAddedAndDeleted_AndKeepsTheDeletedFilesInTheRepository()
    {
        var owners = new RepoOwnerTestHarness();
        var provider = new RecordingProvider();
        await using var repo = NewRepo(owners, DeletedFileRemoval.After(TimeSpan.FromDays(300)), provider);
        var changeSets = new SealedChangeSets(owners.Layout);

        await repo.EnsureCreatedAsync(TestContext.CancellationToken);
        await repo.SetBackupPolicyAsync(NewPolicy("local", "offsite"), cancellationToken: TestContext.CancellationToken);

        // The targets do not answer, so no run starts the base of one, and each seals only what it has to report.
        provider.Inside = (_, _) => throw new IOException("The target is away.");

        var kept = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var removed = await FileRepoTransactionTestHarness.CommittedFileAsync(repo);
        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        (result.Outcome, result.HasBackupPolicy, result.SealedRun, result.NotSealed).ShouldBe((FileRepoRunOutcome.Completed, true, 1, NotSealedReason.None));
        result.Targets.Select(target => target.TargetId).ShouldBe(["local", "offsite"]);
        changeSets.Last.ShouldBe([ChangeSetLine.Added(kept.Guid), ChangeSetLine.Added(removed.Guid)], ignoreOrder: true);

        // One transaction that adds and deletes, and one that is given up.
        FileId added;

        await using (var transaction = await repo.BeginTransactionAsync())
        {
            added = await FileRepoTransactionTestHarness.AddAsync(transaction);
            await transaction.DeleteAsync(removed);
            await transaction.CommitWithoutDatabaseAsync();
        }

        await using (var transaction = await repo.BeginTransactionAsync())
            await FileRepoTransactionTestHarness.AddAsync(transaction);

        result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        (result.Outcome, result.SealedRun, result.FilesRemoved).ShouldBe((FileRepoRunOutcome.Completed, 2, 0));
        changeSets.Last.ShouldBe([ChangeSetLine.Added(added.Guid), ChangeSetLine.Deleted(removed.Guid)], ignoreOrder: true);
        changeSets.ShouldMakeOneRow();

        // The deleted file cannot be read any more, whatever the removal rule says, and is still there for the targets.
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(removed, TestContext.CancellationToken));
        owners.Layout.GetRetainedGroupDirectory(removed.Guid).Exists.ShouldBeTrue();
        (await repo.GetAsync(kept, TestContext.CancellationToken)).ShouldNotBeNull();

        // With nothing more to report a run seals nothing.
        result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        (result.Outcome, result.SealedRun).ShouldBe((FileRepoRunOutcome.Completed, null));
        BackupEntries(owners.Layout).ShouldBe(["changes/", "changes/0000000001.changes", "changes/0000000002.changes", "policy", "seq", "targets/"]);
    }

    // The first run starts the base of a target that answers, and seals a change set for it although it has nothing to report. After that no run does. The change
    // set goes once the target has it.
    [TestMethod]
    public async Task Run_UnderAPolicy_WhoseTargetAnswers_SealsForItsBase_WithNothingToReport_AndOnlyOnce()
    {
        var owners = new RepoOwnerTestHarness();
        var isRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;

        var provider = new RecordingProvider();
        await using var repo = NewRepo(owners, provider: provider);
        var changeSets = new SealedChangeSets(owners.Layout);

        await repo.EnsureCreatedAsync(TestContext.CancellationToken);
        await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: TestContext.CancellationToken);

        // The first request from here on is for the question of the run. The base waits until the test has read the change set.
        provider.Inside = (_, token) => Interlocked.Increment(ref requests) is 1 ? Task.CompletedTask : isRead.Task.WaitAsync(token);

        for (int run = 1; run <= 2; run++)
        {
            var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);
            (result.Outcome, result.SealedRun).ShouldBe((FileRepoRunOutcome.Completed, run is 1 ? 1 : null));

            if (run is 1)
            {
                changeSets.All.ShouldHaveSingleItem().Lines.ShouldBeEmpty();
                changeSets.ShouldMakeOneRow();
                isRead.SetResult();
            }

            // The wait returns once the target has the run, which is a moment before the work on it ends.
            (await repo.WaitForTargetsAsync(cancellationToken: TestContext.CancellationToken)).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(1);
            await RepoOwnerTestHarness.WaitUntilAsync(
                () => repo.Owner.BackupTargets.GetStatuses().Single().State is BackupTargetState.UpToDate && !repo.Owner.BackupTargets.IsReclaiming);

            changeSets.All.ShouldBeEmpty();
            changeSets.InSequenceFile.ShouldNotBeNull().Run.ShouldBe(1);
        }

        BackupEntries(owners.Layout).ShouldContain("targets/local");
        BackupEntries(owners.Layout).ShouldNotContain("targets/local.base");
    }

    [TestMethod]
    public async Task Run_AfterAnAttach_WithoutServices_StopsAfterItsFirstSteps_AndKeepsWhatWaits()
    {
        var owners = new RepoOwnerTestHarness();
        FileId deleted;

        await using (var repo = NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero)))
        {
            await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            deleted = await FileRepoTestHarness.CommitDeletionAsync(repo);
            await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: TestContext.CancellationToken);
        }

        await using var next = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero));
        owners.Time.Advance(TimeSpan.FromHours(1));

        var result = await next.RunHousekeepingAsync(TestContext.CancellationToken);
        (result.Outcome, result.FilesRemoved).ShouldBe((FileRepoRunOutcome.BackupNotConfigured, 0));

        // The removal rule does not apply under a policy, and this instance cannot report the deletion: the file stays.
        FileRepoTestHarness.HasGroup(next, deleted).ShouldBeTrue();
        BackupEntries(owners.Layout).ShouldBe(["changes/", "policy", "targets/"]);
    }

    private static FileRepo NewRepo(RepoOwnerTestHarness owners, DeletedFileRemoval? removalRule = null, RecordingProvider? provider = null)
    {
        return FileRepoTestHarness.NewRepo(owners, removalRule, o => o.UseBackupServices(provider ?? new RecordingProvider()));
    }
}
