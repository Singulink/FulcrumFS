using FulcrumFS.Backup;

namespace FulcrumFS;

// The fake target keeps the contract, whatever its random source decides: what is not flushed becomes visible at any moment, and a lease ends with its holder.
[PrefixTestClass]
public sealed class FakeBackupTargetConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync()
    {
        var target = new FakeBackupTarget(Random.Shared.Next());
        TestContext.WriteLine($"Seed: {target.Seed}");

        return new(new FakeBackupTargetTestHost(target, null));
    }
}

// The other way in which it can be set up: nothing is visible before a flush, the lease of a writer that ended is held for a period, each put opens its content
// twice, and the checksums are given.
[PrefixTestClass]
public sealed class FakeBackupTargetStrictConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var target = new FakeBackupTarget(Random.Shared.Next(), time)
        {
            Visibility = FakeBackupVisibility.AtFlush,
            LeasePeriod = TimeSpan.FromMinutes(1),
            RepeatsPuts = true,
            KeepsChecksums = true,
        };

        TestContext.WriteLine($"Seed: {target.Seed}");

        return new(new FakeBackupTargetTestHost(target, time));
    }
}

internal sealed class FakeBackupTargetTestHost(FakeBackupTarget target, ManualTimeProvider? time) : BackupTargetTestHost
{
    public override int PageLength => target.PageLength;

    public override bool CanInterrupt => true;

    public override bool CanTakeLeaseAway => true;

    public override BackupTarget GetTarget() => target;

    public override ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        target.CrashWriter(chain);
        return default;
    }

    public override ValueTask WaitForAbandonedLeaseAsync(CancellationToken cancellationToken)
    {
        time?.Advance(target.LeasePeriod);
        return default;
    }

    public override ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        target.TakeLeaseAway(chain);
        return default;
    }
}
