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
    [DataRow(true)]
    [DataRow(false)]
    public async Task Run_AfterAnAttach_StopsAfterItsFirstSteps_WithAndWithoutServices_AndKeepsWhatWaits(bool hasServices)
    {
        var owners = new RepoOwnerTestHarness();
        FileId deleted;

        await using (var repo = NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero)))
        {
            await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            deleted = await FileRepoTestHarness.CommitDeletionAsync(repo);
            await repo.SetBackupPolicyAsync(NewPolicy("local"), cancellationToken: TestContext.CancellationToken);
        }

        await using var next = hasServices
            ? NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero))
            : FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.After(TimeSpan.Zero));

        owners.Time.Advance(TimeSpan.FromHours(1));

        var result = await next.RunHousekeepingAsync(TestContext.CancellationToken);
        (result.Outcome, result.FilesRemoved).ShouldBe((FileRepoRunOutcome.BackupNotConfigured, 0));

        // The removal rule does not apply under a policy, and nothing backs the deletion up yet: the file stays.
        FileRepoTestHarness.HasGroup(next, deleted).ShouldBeTrue();
        BackupEntries(owners.Layout).ShouldBe(["changes/", "policy", "targets/"]);
    }

    private static FileRepo NewRepo(RepoOwnerTestHarness owners, DeletedFileRemoval? removalRule = null)
    {
        return FileRepoTestHarness.NewRepo(owners, removalRule, o => o.UseBackupServices(new RecordingProvider()));
    }
}
