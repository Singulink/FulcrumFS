namespace FulcrumFS;

// The housekeeping calls of the public class: a run by the settings of the instance, a run with a cut-off, which only the Manual removal rule takes,
// and the result of the last run.
[PrefixTestClass]
public sealed class FileRepoHousekeepingTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task RunHousekeeping_UnderManual_RemovesNothing_WithoutACutOffOrWithANullOne_AndWithACutOffRemovesTheFilesDeletedBeforeIt()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.Manual);
        var deleted = await FileRepoTestHarness.CommitDeletionAsync(repo);

        owners.Time.Advance(2 * Second);

        var plain = await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        var none = await repo.RunHousekeepingAsync(null, TestContext.CancellationToken);

        (plain.Outcome, plain.FilesRemoved, none.Outcome, none.FilesRemoved).ShouldBe((FileRepoRunOutcome.Completed, 0, FileRepoRunOutcome.Completed, 0));
        FileRepoTestHarness.HasGroup(repo, deleted).ShouldBeTrue();

        // A cut-off before the deletion removes nothing; one after it removes the file.
        var before = await repo.RunHousekeepingAsync(RepoOwnerTestHarness.StartTime - Second, TestContext.CancellationToken);
        (before.FilesRemoved, FileRepoTestHarness.HasGroup(repo, deleted)).ShouldBe((0, true));

        var after = await repo.RunHousekeepingAsync(owners.Time.GetUtcNow(), TestContext.CancellationToken);
        (after.Outcome, after.FilesRemoved, FileRepoTestHarness.HasGroup(repo, deleted)).ShouldBe((FileRepoRunOutcome.Completed, 1, false));

        repo.LastRun.ShouldBeSameAs(after);
    }

    [TestMethod]
    [DataRow("After")]
    [DataRow("AtCommit")]
    [DataRow("OnceBackedUp")]
    public async Task RunHousekeeping_WithACutOff_IsRefusedUnderAnyOtherRemovalRule_EvenANullOne(string rule)
    {
        var owners = new RepoOwnerTestHarness();

        var removalRule = rule switch
        {
            "After" => DeletedFileRemoval.After(TimeSpan.FromDays(1)),
            "AtCommit" => DeletedFileRemoval.AtCommit,
            _ => DeletedFileRemoval.OnceBackedUp(_ => ValueTask.FromResult<DateTimeOffset?>(null)),
        };

        await using var repo = await FileRepoTestHarness.CreateAsync(owners, removalRule);

        var withInstant = await Should.ThrowAsync<InvalidOperationException>(
            () => repo.RunHousekeepingAsync(owners.Time.GetUtcNow(), TestContext.CancellationToken));

        withInstant.Message.ShouldContain("Manual");
        await Should.ThrowAsync<InvalidOperationException>(() => repo.RunHousekeepingAsync(null, TestContext.CancellationToken));

        repo.LastRun.ShouldBeNull();
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }

    [TestMethod]
    public async Task RunHousekeeping_FromInsideACallbackOfARun_Throws_AndTheRunGoesOn()
    {
        var owners = new RepoOwnerTestHarness();
        FileRepo? repo = null;
        var errors = new List<Exception>();

        var removalRule = DeletedFileRemoval.OnceBackedUp(async token =>
        {
            errors.Add(await Should.ThrowAsync<InvalidOperationException>(() => repo!.RunHousekeepingAsync(token)));
            return owners.Time.GetUtcNow();
        });

        repo = await FileRepoTestHarness.CreateAsync(owners, removalRule);

        await using (repo)
        {
            var deleted = await FileRepoTestHarness.CommitDeletionAsync(repo);
            owners.Time.Advance(2 * Second);

            var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

            errors.ShouldHaveSingleItem().Message.ShouldContain("wait for itself");
            (result.Outcome, result.FilesRemoved, FileRepoTestHarness.HasGroup(repo, deleted)).ShouldBe((FileRepoRunOutcome.Completed, 1, false));
        }
    }

    [TestMethod]
    public async Task RunHousekeeping_RollsBackTheTransactionsThatAreIdleForLongerThanTheOption_AndCountsThem()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.MaxTransactionIdleTime = TimeSpan.FromMinutes(2));

        // One that the application forgets about, and one that it goes on using.
        var forgotten = await repo.BeginTransactionAsync();
        var forgottenFile = await FileRepoTransactionTestHarness.AddAsync(forgotten, cancellationToken: TestContext.CancellationToken);
        var used = await repo.BeginTransactionAsync();

        owners.Time.Advance(TimeSpan.FromMinutes(1));
        var usedFile = await FileRepoTransactionTestHarness.AddAsync(used, cancellationToken: TestContext.CancellationToken);
        owners.Time.Advance(TimeSpan.FromMinutes(1) + Second);

        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        (result.Outcome, result.TransactionsRolledBackAsIdle, result.TransactionsEndedAsLost).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        (FileRepoTestHarness.HasGroup(repo, forgottenFile), FileRepoTestHarness.HasGroup(repo, usedFile)).ShouldBe((false, true));

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(() => forgotten.CommitWithoutDatabaseAsync(TestContext.CancellationToken));
        (ex.Reason, ex.Message.Contains(nameof(FileRepoOptions.MaxTransactionIdleTime), StringComparison.Ordinal))
            .ShouldBe((RepoTransactionEndReason.Idle, true));

        await forgotten.RollbackAsync(TestContext.CancellationToken);
        await forgotten.DisposeAsync();

        await used.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).TransactionsRolledBackAsIdle.ShouldBe(0);
        FileRepoTestHarness.HasGroup(repo, usedFile).ShouldBeTrue();
    }

    [TestMethod]
    public async Task LastRun_IsNullBeforeTheFirstRun_ThenTheResultOfTheLastOne()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);

        repo.LastRun.ShouldBeNull();

        var first = await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        repo.LastRun.ShouldBeSameAs(first);

        var second = await repo.RunHousekeepingAsync(null, TestContext.CancellationToken);
        repo.LastRun.ShouldBeSameAs(second);
        second.ShouldNotBeSameAs(first);
    }
}
