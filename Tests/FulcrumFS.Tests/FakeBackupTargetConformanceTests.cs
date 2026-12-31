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

// With calls that run side by side where a test makes several at once, and a lease that has to be watched for a period before it is taken from a writer that
// ended, as that of an S3-style service.
[PrefixTestClass]
public sealed class FakeBackupTargetYieldingConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var target = new FakeBackupTarget(Random.Shared.Next(), time)
        {
            YieldsCalls = true,
            LeasePeriod = TimeSpan.FromMinutes(1),
            WatchesLease = true,
        };

        TestContext.WriteLine($"Seed: {target.Seed}");

        return new(new FakeBackupTargetTestHost(target, time));
    }
}

// As a client of the remote backup service sees it, which trims by itself and does not let main files and manifests be replaced or deleted.
[PrefixTestClass]
public sealed class FakeBackupTargetWriteOnceConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync()
    {
        var target = new FakeBackupTarget(Random.Shared.Next()) { IsWriteOnce = true, IsTrimmingItself = true };
        TestContext.WriteLine($"Seed: {target.Seed}");

        return new(new FakeBackupTargetTestHost(target, null));
    }
}

internal sealed class FakeBackupTargetTestHost(FakeBackupTarget target, ManualTimeProvider? clock) : BackupTargetTestHost
{
    private readonly List<BackupChainAddress> _interruptedChains = [];

    public override int PageLength => target.PageLength;

    public override bool RemovesChains => !target.IsWriteOnce;

    public override bool IsWriteOnce => target.IsWriteOnce;

    public override bool TrimsItself => target.IsTrimmingItself;

    public override TimeSpan LeasePeriod => target.LeasePeriod;

    public override bool CanInterrupt => true;

    public override bool CanTakeLeaseAway => true;

    public override BackupTarget GetTarget() => target;

    public override string? GetObstacle(BackupTargetTestAbility ability)
    {
        return ability switch
        {
            BackupTargetTestAbility.MoveTheClockOfTheLease when LeasePeriod == TimeSpan.Zero => "it is set up with leases that end with their holders",
            BackupTargetTestAbility.InterruptRemoval or BackupTargetTestAbility.RemoveAndLoseLease when !RemovesChains => "it is set up to remove its chains by itself",
            _ => null,
        };
    }

    public override ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        target.CrashWriter(chain);
        _interruptedChains.Add(chain);

        return default;
    }

    public override async ValueTask WaitForAbandonedLeaseAsync(CancellationToken cancellationToken)
    {
        // The period can begin only once somebody has asked for the lease.
        foreach (var chain in _interruptedChains)
        {
            try
            {
                await (await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, cancellationToken)).DisposeAsync();
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld or BackupTargetErrorKind.NotFound)
            {
            }
        }

        _interruptedChains.Clear();
        clock?.Advance(target.LeasePeriod);
    }

    public override ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        target.TakeLeaseAway(chain);
        return default;
    }

    public override void Advance(TimeSpan time) => clock!.Advance(time);

    public override bool CanFail(BackupTargetTestCall call, BackupTargetErrorKind kind)
    {
        return kind is not BackupTargetErrorKind.Mismatch || call is BackupTargetTestCall.Put or BackupTargetTestCall.Commit;
    }

    public override IDisposable Fail(BackupChainAddress chain, BackupTargetTestCall call, string key, BackupTargetErrorKind kind)
    {
        return Start(new(GetOperation(call), kind) { Key = GetKey(call, key), Times = int.MaxValue });
    }

    public override IDisposable FailDeletionOfKey(BackupChainAddress chain, string key)
    {
        return Start(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = key, Times = int.MaxValue });
    }

    public override IDisposable FailLooks(BackupChainAddress chain, string key)
    {
        string group = key[..(key.IndexOf('/') + 1)];
        int before = target.GetObjects(chain).Keys.Count(k => k.StartsWith(group, StringComparison.Ordinal) && BackupKeyOrder.Compare(k, key) < 0);
        var look = Start(new(FakeBackupOperation.GetInfo, BackupTargetErrorKind.Unreachable) { Key = key, Times = int.MaxValue });
        var listing = Start(new(FakeBackupOperation.List, BackupTargetErrorKind.Unreachable) { Key = group, After = before, Times = int.MaxValue });

        return new BackupTargetTestScope(() =>
        {
            look.Dispose();
            listing.Dispose();
        });
    }

    // Its chains come in any order, so that the one at which the listing fails is not told apart from the others.
    public override IDisposable FailListingOfChains(BackupChainAddress chain)
    {
        return Start(new(FakeBackupOperation.ListChains, BackupTargetErrorKind.Unreachable) { After = 1, Times = int.MaxValue });
    }

    public override IDisposable LoseAnswer(BackupChainAddress chain, BackupTargetTestCall call, string? key, BackupTargetTestOutcome outcome)
    {
        return Start(new(GetOperation(call), BackupTargetErrorKind.Unreachable)
        {
            Key = GetKey(call, key),
            Times = int.MaxValue,
            IsCarriedOut = outcome is BackupTargetTestOutcome.CarriedOut,
            IsLate = outcome is BackupTargetTestOutcome.Late,
        });
    }

    public override void DeliverLateRequests() => target.DeliverLateRequests();

    public override Task HoldAnswer(BackupChainAddress chain, BackupTargetTestCall call, string key)
    {
        var failure = new FakeBackupFailure(GetOperation(call), BackupTargetErrorKind.Unreachable)
        {
            Key = GetKey(call, key), IsCarriedOut = true, WaitsForCancellation = true,
        };

        target.Fail(failure);
        return failure.CarriedOut;
    }

    public override ValueTask<BackupObjectStream> OpenBreakingAsync(
        BackupChainAddress chain, BackupChainReader reader, string key, CancellationToken cancellationToken)
    {
        target.Fail(new(FakeBackupOperation.Read, BackupTargetErrorKind.Unreachable) { Key = key, After = 10 });
        return reader.OpenReadAsync(key, 0, cancellationToken);
    }

    public override async Task<bool> InterruptRemovalAsync(
        BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        return await RemoveAsync(writer, steps, () => InterruptAsync(chain, writer), cancellationToken) is not null;
    }

    public override Task<Exception?> RemoveAndLoseLeaseAsync(
        BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        return RemoveAsync(writer, steps, () => TakeLeaseAwayAsync(chain, writer), cancellationToken);
    }

    public override void RemoveTarget() => target.IsMissing = true;

    // Removes a chain and has something happen after a number of steps. Returns what the removal has thrown then, or null if it had come to its end before.
    private async Task<Exception?> RemoveAsync(BackupChainWriter writer, int steps, Func<ValueTask> happen, CancellationToken cancellationToken)
    {
        int count = 0;

        target.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.DeleteChainStep && count++ == steps)
                await happen();
        };

        try
        {
            await writer.DeleteChainAsync(cancellationToken);
            return count <= steps ? null : throw new InvalidOperationException("The removal went on although its writer could not.");
        }
        catch (Exception ex) when (ex is BackupTargetException or FakeBackupCrashException)
        {
            return ex;
        }
        finally
        {
            target.Calling = null;
        }
    }

    // Each call has two steps: before it does anything, and once it was carried out and nobody was told.
    public override async Task<bool> InterruptAtStepAsync(BackupChainAddress chain, BackupChainWriter writer, int step, Func<Task> calls)
    {
        bool isInterrupted = false;

        target.Calling = call =>
        {
            if (isInterrupted)
                return Task.CompletedTask;

            if (step > 1)
            {
                step -= 2;
                return Task.CompletedTask;
            }

            isInterrupted = true;

            if (step is 0)
                target.CrashWriter(chain);
            else
                target.Fail(new(call.Operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = true });

            return Task.CompletedTask;
        };

        try
        {
            await calls();
        }
        catch (FakeBackupCrashException) when (isInterrupted)
        {
        }
        catch (BackupTargetException) when (isInterrupted)
        {
            target.CrashWriter(chain);
        }
        finally
        {
            target.Calling = null;
        }

        if (isInterrupted)
            _interruptedChains.Add(chain);

        return isInterrupted;
    }

    private static FakeBackupOperation GetOperation(BackupTargetTestCall call)
    {
        return call switch
        {
            BackupTargetTestCall.Read => FakeBackupOperation.OpenRead,
            BackupTargetTestCall.Put => FakeBackupOperation.Put,
            BackupTargetTestCall.Flush => FakeBackupOperation.Flush,
            BackupTargetTestCall.Commit => FakeBackupOperation.Commit,
            _ => FakeBackupOperation.Delete,
        };
    }

    // The fake takes a flush and a deletion for calls about no key.
    private static string? GetKey(BackupTargetTestCall call, string? key) => call is BackupTargetTestCall.Flush or BackupTargetTestCall.Delete ? null : key;

    private BackupTargetTestScope Start(FakeBackupFailure failure)
    {
        target.Fail(failure);
        return new(() => target.Stop(failure));
    }
}
