using FulcrumFS.Journal;

namespace FulcrumFS;

// The floor of free space: an add is refused, before it writes anything, while the volume of the repository is short of space.
[PrefixTestClass]
public sealed class RepoFreeSpaceTests
{
    private const long Floor = 1000;

    [TestMethod]
    public async Task Add_BelowTheFloor_IsRefusedWithAnErrorOfItsOwn_BeforeAnythingIsWritten_AndCanBeMadeAgain()
    {
        // The owner has not taken the lock: the floor comes before the take, and a refused add starts none.
        await using var h = await RepoTransactionTestHarness.CreateAsync(open: false, minimumFreeSpace: Floor);
        long free = Floor - 1;
        bool pipelineRan = false;

        h.Owner.FreeSpaceHook = () => free;
        h.Factory.StepHook = (step, _) => pipelineRan |= step is RepoTransactionStep.AddPipelineCompleted;

        await using var transaction = h.Begin();
        var error = await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(transaction));

        (error.AvailableFreeSpace, error.MinimumFreeSpace).ShouldBe((Floor - 1, Floor));
        error.ShouldBeAssignableTo<IOException>();

        // Nothing was written and nothing was begun: no take, no working directory, no line, and the transaction is as it was.
        (pipelineRan, h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, false, 0));
        h.TempEntries().ShouldBeEmpty();
        h.Owner.Temp.ReservedCount.ShouldBe(0);
        transaction.Journal.ShouldBeNull();

        // Space is freed. The reading before stands for its second, and then the same transaction adds.
        free = Floor;
        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(transaction));

        h.Repo.Time.Advance(RepoOwner.FreeSpaceReadingAge);
        var file = await RepoTransactionTestHarness.AddAsync(transaction);

        (pipelineRan, h.HasGroup(file)).ShouldBe((true, true));
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
    }

    [TestMethod]
    public async Task BelowTheFloor_OnlyAddsAreRefused_DeletionsCommitsAndRollbacksGoOn()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(minimumFreeSpace: Floor);
        long free = Floor;

        h.Owner.FreeSpaceHook = () => free;

        FileId existing;
        FileId added;

        await using (var first = h.Begin())
        {
            existing = await RepoTransactionTestHarness.AddAsync(first);
            (await first.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        }

        await using var rolledBack = h.Begin();
        added = await RepoTransactionTestHarness.AddAsync(rolledBack);

        // The volume fills up.
        free = 0;
        h.Repo.Time.Advance(RepoOwner.FreeSpaceReadingAge);

        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(rolledBack));

        // The add that was refused left the transaction as it was, and what frees space goes on: a rollback, a deletion and its commit.
        (await rolledBack.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        h.HasGroup(added).ShouldBeFalse();

        await using var deleting = h.Begin();
        await deleting.DeleteAsync(existing);

        (await deleting.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.RunAsync(RepoRunCutOff.Everything)).Outcome.ShouldBe(RepoRunStepsOutcome.Completed);
        h.HasGroup(existing).ShouldBeFalse();
    }

    [TestMethod]
    public async Task FloorOfZero_TurnsTheCheckOff_AndNothingIsRead()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(minimumFreeSpace: 0);
        int readings = 0;

        h.Owner.FreeSpaceHook = () =>
        {
            readings++;
            return 0;
        };

        await using var transaction = h.Begin();
        var file = await RepoTransactionTestHarness.AddAsync(transaction);

        h.Owner.EnsureFreeSpaceForAdd();
        (readings, h.HasGroup(file)).ShouldBe((0, true));
    }

    [TestMethod]
    public async Task Reading_IsAskedForAtMostOnceASecond_AndSharedBetweenAdds()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(minimumFreeSpace: Floor);
        long free = Floor;
        int readings = 0;

        h.Owner.FreeSpaceHook = () =>
        {
            readings++;
            return free;
        };

        await using var first = h.Begin();
        await using var second = h.Begin();

        await RepoTransactionTestHarness.AddAsync(first);
        await RepoTransactionTestHarness.AddAsync(second);
        await RepoTransactionTestHarness.AddAsync(first);

        readings.ShouldBe(1);

        // The volume fills up. Until the reading is a second old, adds go by it: the floor protects against steady growth, not a burst.
        free = Floor - 1;
        h.Repo.Time.Advance(RepoOwner.FreeSpaceReadingAge - TimeSpan.FromMilliseconds(1));

        await RepoTransactionTestHarness.AddAsync(second);
        readings.ShouldBe(1);

        h.Repo.Time.Advance(TimeSpan.FromMilliseconds(1));

        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(first));
        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(second));
        readings.ShouldBe(2);

        // The reading belongs to the owner and not to a transaction: one that begins now goes by it too.
        await using var third = h.Begin();
        await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(third));
        readings.ShouldBe(2);

        // Any length of time later one reading is asked for, however many adds there were none of in between.
        free = Floor;
        h.Repo.Time.Advance(TimeSpan.FromHours(3));

        await RepoTransactionTestHarness.AddAsync(third);
        await RepoTransactionTestHarness.AddAsync(third);
        readings.ShouldBe(3);
    }

    [TestMethod]
    public async Task Add_WhileAnotherAsksForTheReading_GoesByTheReadingBefore_AndDoesNotAskAgain()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner(minimumFreeSpace: Floor);
        using var asking = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        int readings = 0;

        owner.FreeSpaceHook = () =>
        {
            if (Interlocked.Increment(ref readings) is 1)
                return Floor;

            asking.Set();
            answer.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();

            return Floor - 1;
        };

        owner.EnsureFreeSpaceForAdd();
        h.Time.Advance(RepoOwner.FreeSpaceReadingAge);

        // The second reading is held up, as on a volume that answers slowly.
        var slow = Task.Run(owner.EnsureFreeSpaceForAdd);
        asking.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();

        // Adds that come meanwhile do not wait for it and do not ask themselves.
        owner.EnsureFreeSpaceForAdd();
        owner.EnsureFreeSpaceForAdd();
        Volatile.Read(ref readings).ShouldBe(2);

        answer.Set();
        (await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(() => slow)).AvailableFreeSpace.ShouldBe(Floor - 1);

        // The answer is the reading from the time it was asked for.
        Should.Throw<RepoInsufficientFreeSpaceException>(owner.EnsureFreeSpaceForAdd);
        Volatile.Read(ref readings).ShouldBe(2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reading_ThatFails_LetsTheAddGoOn_AndIsNotAskedForAgainWithinTheSecond(bool accessDenied)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(minimumFreeSpace: Floor);
        int readings = 0;
        bool fails = true;

        h.Owner.FreeSpaceHook = () =>
        {
            readings++;

            if (!fails)
                return 0;

            throw accessDenied ? new UnauthorizedAccessException("Access is denied.") : new IOException("The device is not ready.");
        };

        await using var transaction = h.Begin();
        var first = await RepoTransactionTestHarness.AddAsync(transaction);
        var second = await RepoTransactionTestHarness.AddAsync(transaction);

        (readings, h.HasGroup(first), h.HasGroup(second)).ShouldBe((1, true, true));

        // Nothing was learned, so nothing is remembered beyond the second: the next reading counts.
        fails = false;
        h.Repo.Time.Advance(RepoOwner.FreeSpaceReadingAge);

        (await Should.ThrowAsync<RepoInsufficientFreeSpaceException>(async () => await RepoTransactionTestHarness.AddAsync(transaction)))
            .AvailableFreeSpace.ShouldBe(0);

        readings.ShouldBe(2);
    }

    [TestMethod]
    public async Task Reading_ThatFailsWithAnythingElse_IsNotSwallowed()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner(minimumFreeSpace: Floor);

        owner.FreeSpaceHook = () => throw new InvalidOperationException("A defect.");

        Should.Throw<InvalidOperationException>(owner.EnsureFreeSpaceForAdd);
    }

    [TestMethod]
    public async Task Reading_WithoutTheHook_IsTheFreeSpaceOfTheVolumeOfTheRepositoryDirectory()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        // One byte is there on any volume that the tests can run on.
        await using (var owner = h.NewOwner(minimumFreeSpace: 1))
            owner.EnsureFreeSpaceForAdd();

        // No volume has this much, and the error says what the volume has.
        await using var refusing = h.NewOwner(minimumFreeSpace: long.MaxValue);
        long before = h.BaseDirectory.AvailableFreeSpace;

        var error = Should.Throw<RepoInsufficientFreeSpaceException>(refusing.EnsureFreeSpaceForAdd);

        error.MinimumFreeSpace.ShouldBe(long.MaxValue);
        error.AvailableFreeSpace.ShouldBeGreaterThan(0);

        // Other processes write to the volume while the test runs, so the two readings are compared loosely.
        Math.Abs(error.AvailableFreeSpace - before).ShouldBeLessThan(1L << 30);
    }

    [TestMethod]
    public async Task Reading_OfADirectoryThatIsGone_LetsTheAddGoOn()
    {
        var h = new RepoOwnerTestHarness();

        // The base directory does not exist: the reading fails or gives the space of the volume, and neither refuses anything here. What the
        // add fails with is what its take fails with.
        await using var owner = h.NewOwner(h.BaseDirectory.CombineDirectory("missing"), minimumFreeSpace: 1);

        owner.EnsureFreeSpaceForAdd();
    }

    [TestMethod]
    public void Floor_Is256MegabytesUnlessItIsSet_AndCannotBeNegative()
    {
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual }.MinimumFreeSpace.ShouldBe(256L * 1024 * 1024);
        RepoOwnerOptions.DefaultMinimumFreeSpace.ShouldBe(256L * 1024 * 1024);
        RepoOwner.FreeSpaceReadingAge.ShouldBe(TimeSpan.FromSeconds(1));

        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, MinimumFreeSpace = 0 }.Validate();
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, MinimumFreeSpace = -1 }.Validate());
    }
}
