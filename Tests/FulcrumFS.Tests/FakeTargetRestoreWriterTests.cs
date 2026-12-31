using FulcrumFS.Backup;

namespace FulcrumFS;

// Restores from the fake target, whose random source decides how much each reading gives. It gives no checksums.
[PrefixTestClass]
public sealed class FakeTargetRestoreWriterTests : RestoreWriterTests
{
    [TestMethod]
    public Task Restore_ManyIndeterminateFiles_AreInSeveralLostFiles() => RestoreManyIndeterminateFilesAsync();

    // Those that only the finder of a span gives included, so that whoever shows its answer has one as well.
    [TestMethod]
    public void EveryProblemOfTheRuns_HasAMessage()
    {
        var problems = Enum.GetValues<RestoreSpanProblem>().Where(p => p is not RestoreSpanProblem.None).ToList();

        problems.ShouldContain(RestoreSpanProblem.RestorePointTooEarly);
        problems.Select(RestoreWriter.GetMessage).ShouldBeUnique();
        Should.Throw<ArgumentOutOfRangeException>(() => RestoreWriter.GetMessage(RestoreSpanProblem.None));
    }

    private protected override RestoreWriterTestHarness CreateHarness(BackupTargetContent content)
    {
        var target = new FakeBackupTarget(Random.Shared.Next());
        TestContext.WriteLine($"Seed: {target.Seed}");

        return new(new FakeBackupTargetTestHost(target, null), hasChecksums: false, content);
    }
}

// The other way in which it can be set up: it gives checksums, and the lease of a writer that crashed is held for a period.
[PrefixTestClass]
public sealed class FakeTargetStrictRestoreWriterTests : RestoreWriterTests
{
    private static readonly TimeSpan _leasePeriod = TimeSpan.FromMinutes(1);

    // A writer that crashed holds the chain for the rest of its period, which the restore waits for.
    [TestMethod]
    public async Task Restore_ChainWhoseWriterCrashed_WaitsForTheRestOfItsLease()
    {
        var time = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
        var target = NewTarget(time);
        await using var h = new RestoreWriterTestHarness(new FakeBackupTargetTestHost(target, time), hasChecksums: true);
        await h.Chain.BaseAsync(1, ["x"]);

        await target.OpenWriterAsync(h.Chain.Address, BackupChainOpenMode.Existing, Token);
        target.CrashWriter(h.Chain.Address);
        time.Advance(TimeSpan.FromSeconds(20));

        var writer = new RestoreWriter(h.Target, h.Chain.Address, 2, RestoreEnd.AtRun(1), RestoreIdentity.Replace, h.Destination) { Time = time.ManualTimers };
        var restore = Task.Run(() => writer.RunAsync(Token), Token);

        await WaitForTimerAsync(time, restore, 1);
        time.Advance(TimeSpan.FromSeconds(40));
        await Task.Delay(50, Token);
        restore.IsCompleted.ShouldBeFalse();
        h.Destination.Exists.ShouldBeFalse();

        time.Advance(BackupChainClose.LeaseMargin);
        (await restore).RestoredFiles.ShouldBe(1);
    }

    // One that is still there keeps it, so the restore tries once more and gives up.
    [TestMethod]
    public async Task Restore_ChainThatAnotherWriterKeeps_FailsAfterOnePeriod()
    {
        var time = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
        var target = NewTarget(time);
        await using var h = new RestoreWriterTestHarness(new FakeBackupTargetTestHost(target, time), hasChecksums: true);
        await h.Chain.BaseAsync(1, ["x"]);

        await using var other = await target.OpenWriterAsync(h.Chain.Address, BackupChainOpenMode.Existing, Token);

        var writer = new RestoreWriter(h.Target, h.Chain.Address, 2, RestoreEnd.AtRun(1), RestoreIdentity.Replace, h.Destination) { Time = time.ManualTimers };
        var restore = Task.Run(() => writer.RunAsync(Token), Token);

        await WaitForTimerAsync(time, restore, 1);
        time.Advance(_leasePeriod + BackupChainClose.LeaseMargin);

        (await Should.ThrowAsync<BackupTargetException>(() => restore)).Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
        time.ManualTimersSet.ShouldBe(0);
        h.Destination.Exists.ShouldBeFalse();
    }

    private protected override RestoreWriterTestHarness CreateHarness(BackupTargetContent content)
    {
        var time = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
        return new(new FakeBackupTargetTestHost(NewTarget(time), time), hasChecksums: true, content);
    }

    private static async Task WaitForTimerAsync(ManualTimeProvider time, Task restore, int count)
    {
        while (time.ManualTimersSet < count)
        {
            restore.IsCompleted.ShouldBeFalse();
            await Task.Delay(5);
        }
    }

    private FakeBackupTarget NewTarget(ManualTimeProvider time)
    {
        var target = new FakeBackupTarget(Random.Shared.Next(), time)
        {
            Visibility = FakeBackupVisibility.AtFlush,
            LeasePeriod = _leasePeriod,
            KeepsChecksums = true,
        };

        TestContext.WriteLine($"Seed: {target.Seed}");
        return target;
    }
}
