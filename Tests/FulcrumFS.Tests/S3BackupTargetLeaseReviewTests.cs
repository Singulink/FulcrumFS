using FulcrumFS.Backup;

namespace FulcrumFS;

// The lease with time that passes during a renewal, and with answers that come after the renewal was given up. S3BackupTargetLeaseTests has the rest.
[PrefixTestClass]
public sealed class S3BackupTargetLeaseReviewTests : S3BackupTargetTestHarness
{
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    // The time is counted from before the request, since nobody knows when the service carried it out.
    [TestMethod]
    public async Task Lease_IsCountedFromBeforeTheRequestThatRenewedIt()
    {
        await using var writer = await CreateChainAsync();
        Service.CarryOutAfter = r => IsLeasePut(r) ? Later(4) : null;

        await RunUntilRenewalAsync(writer);
        Host.Time.Advance(4 * _second);
        await WaitForRestAsync(writer);

        // Renewed at 20 with an answer at 24, so it is lost at 60 and not at 64. No request after that one is answered.
        Service.CarryOutAfter = r => IsLeasePut(r) ? new TaskCompletionSource().Task : null;
        await StepAsync(writer, 35);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await StepAsync(writer, 1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => writer.LeaseLost.IsCancellationRequested);
    }

    // Given up at 25, carried out by the service at 26, looked at at 27: the tag is not the one that the holder knows, and the content is its own. So that was the
    // renewal, and the next one is due 20 seconds after it began, at 40.
    [TestMethod]
    public async Task Renewal_CarriedOutAfterItWasGivenUp_BeforeTheNextRequest_KeepsTheLease()
    {
        await using var writer = await CreateChainAsync();
        int before = LeasePuts;
        Service.CarryOutAfter = r => IsLeasePut(r) && LeasePuts == before + 1 ? Later(6) : null;

        await RunUntilRenewalAsync(writer);
        byte[] old = GetContent(S3ChainObjects.LeaseKey)!;
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await WaitForRestAsync(writer);
        Host.Time.Advance(_second);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !GetContent(S3ChainObjects.LeaseKey)!.SequenceEqual(old));
        Host.Time.Advance(_second);
        await WaitForRestAsync(writer);

        LeasePuts.ShouldBe(before + 1);
        await StepAsync(writer, 12);
        LeasePuts.ShouldBe(before + 1);
        await StepAsync(writer, 1);
        LeasePuts.ShouldBe(before + 2);
        await ShouldBeHeldAndKeptAsync(writer);
    }

    // Given up at 25, repeated and answered at 27, and carried out at 35: its condition does not hold any more.
    [TestMethod]
    public async Task Renewal_CarriedOutAfterTheOneThatFollowedIt_ChangesNothing()
    {
        await using var writer = await CreateChainAsync();
        int before = LeasePuts;
        Service.CarryOutAfter = r => IsLeasePut(r) && LeasePuts == before + 1 ? Later(15) : null;

        await RunUntilRenewalAsync(writer);
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await WaitForRestAsync(writer);
        Host.Time.Advance(2 * _second);
        await WaitForRestAsync(writer);
        LeasePuts.ShouldBe(before + 2);
        byte[] lease = GetContent(S3ChainObjects.LeaseKey)!;

        Host.Time.Advance(8 * _second);
        await Task.Delay(100, Token);
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(lease);
        await ShouldBeHeldAndKeptAsync(writer);
    }

    // A renewal that was given up is under way when the writer is disposed, and is carried out before or after the lease is given up.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Renewal_ThatWasGivenUp_DoesNotTakeTheLeaseFromTheNextWriter(bool isCarriedOutFirst)
    {
        var writer = await CreateChainAsync();
        int before = LeasePuts;
        var carryOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Service.CarryOutAfter = r => IsLeasePut(r) && LeasePuts == before + 1 ? carryOut.Task : null;

        await RunUntilRenewalAsync(writer);
        byte[] old = GetContent(S3ChainObjects.LeaseKey)!;
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await WaitForRestAsync(writer);

        if (isCarriedOutFirst)
        {
            carryOut.SetResult();
            await RepoOwnerTestHarness.WaitUntilAsync(() => !GetContent(S3ChainObjects.LeaseKey)!.SequenceEqual(old));
        }

        await writer.DisposeAsync();
        await using var next = await OpenAsync();
        byte[] lease = GetContent(S3ChainObjects.LeaseKey)!;
        carryOut.TrySetResult();
        await Task.Delay(100, Token);
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(lease);
        await ShouldBeHeldAndKeptAsync(next);
    }

    // Each write of the lease takes that long until its answer comes, and the service carries it out then. The first row is within the 5 seconds that a renewal
    // has. In the others each is given up, and is found to have been carried out when the lease is looked at before the second attempt, at 27, or the third, at 34.
    [TestMethod]
    [DataRow(4)]
    [DataRow(6)]
    [DataRow(11)]
    [DataRow(13)]
    public async Task Lease_OnAServiceThatIsSlowAllTheTime_IsKept_IfARenewalIsCarriedOutBeforeTheLastAttempt(int seconds)
    {
        await using var writer = await CreateChainAsync();
        Service.CarryOutAfter = r => IsLeasePut(r) ? Later(seconds) : null;
        await StepAsync(writer, 180);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    // The price of the 5 seconds that a renewal has, which leave the time for two more after a request that is never answered: a service that takes 15 seconds or
    // longer for every write of the lease has none of them count. They are given up at 25, 32 and 39, nothing was carried out when the lease was looked at for the
    // last time, at 34, and at 40 it ends.
    [TestMethod]
    [DataRow(15)]
    [DataRow(19)]
    [DataRow(30)]
    public async Task Lease_OnAServiceThatIsSlowAllTheTime_IsLostAtTheEndOfItsTime_IfNoRenewalIsCarriedOutBeforeTheLastAttempt(int seconds)
    {
        await using var writer = await CreateChainAsync();
        int before = LeasePuts;

        // Somebody watches it from the start.
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Service.CarryOutAfter = r => IsLeasePut(r) ? Later(seconds) : null;

        await StepAsync(writer, 39);
        LeasePuts.ShouldBe(before + 3);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await StepAsync(writer, 1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => writer.LeaseLost.IsCancellationRequested);
        LeasePuts.ShouldBe(before + 3);

        // Nobody else can have it yet, and not before 100 seconds are over.
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Host.Time.Advance(59 * _second);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
    }

    // The same for a single one of them.
    [TestMethod]
    [DataRow(9)]
    [DataRow(11)]
    [DataRow(15)]
    [DataRow(19)]
    [DataRow(30)]
    public async Task Lease_OnAServiceThatIsSlowOnce_IsKept(int seconds)
    {
        await using var writer = await CreateChainAsync();
        int before = LeasePuts;
        Service.CarryOutAfter = r => IsLeasePut(r) && LeasePuts == before + 1 ? Later(seconds) : null;
        await StepAsync(writer, 180);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    // The other tests are written in terms of the constants, so this is the one that a change of them has to be made in too, on purpose. The time between the
    // end of the lease for its holder and its end for everybody else is what the requests have that are under way then.
    [TestMethod]
    public void Validity_LeavesTimeForTheRequestsThatAreUnderWay()
    {
        (S3Lease.Period, S3Lease.RenewalInterval, S3Lease.Validity).ShouldBe((100 * _second, 20 * _second, 40 * _second));
        (S3Lease.Period - S3Lease.Validity).ShouldBeGreaterThanOrEqualTo(60 * _second);
        S3Lease.SettlingTime.ShouldBe(60 * _second);
    }

    // A renewal that is never answered must leave the time for others: three of them end before the lease does.
    [TestMethod]
    public void Validity_LeavesTimeForThreeRenewals()
    {
        (S3Lease.RenewalTimeout, S3Lease.RenewalRetryDelay).ShouldBe((5 * _second, 2 * _second));
        (S3Lease.RenewalInterval + (3 * S3Lease.RenewalTimeout) + (2 * S3Lease.RenewalRetryDelay)).ShouldBe(39 * _second);
        S3Lease.Validity.ShouldBeGreaterThan(39 * _second);
    }

    private int LeasePuts => GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;

    private bool IsLeasePut(FakeS3Request request) => request.Key == LeaseObjectKey && request.Operation is FakeS3Operation.Put;

    private Task Later(int seconds) => Task.Delay(seconds * _second, Host.Time.ManualTimers);

    // Until the service holds the request of the renewal up. The time of the request is counted from then, so the clock must not move before.
    private async Task RunUntilRenewalAsync(BackupChainWriter writer)
    {
        await RunClockAsync(writer, S3Lease.RenewalInterval - _second);
        Host.Time.Advance(_second);
        await WaitUntilNothingButTheClockIsWaitedForAsync(writer);
        Service.IsHoldingUp.ShouldBeTrue();
    }

    // The clock goes on while the service holds a request up, but not while anything else is under way, which takes as long as the machine needs for it.
    private async Task StepAsync(BackupChainWriter writer, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            await WaitUntilNothingButTheClockIsWaitedForAsync(writer);
            Host.Time.Advance(_second);
        }

        await WaitUntilNothingButTheClockIsWaitedForAsync(writer);
    }

    private Task WaitUntilNothingButTheClockIsWaitedForAsync(BackupChainWriter writer)
    {
        var s3Writer = writer.ShouldBeOfType<S3BackupChainWriter>();
        return RepoOwnerTestHarness.WaitUntilAsync(() => Service.IsHoldingUp || s3Writer.IsLeaseRenewalAtRest);
    }

    private async Task ShouldBeHeldAndKeptAsync(BackupChainWriter writer)
    {
        await RunClockAsync(writer, TimeSpan.FromMinutes(2));
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await writer.PutAsync(NewKey(), Content(1), Token);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
    }

    private static Task WaitForRestAsync(BackupChainWriter writer)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => writer.ShouldBeOfType<S3BackupChainWriter>().IsLeaseRenewalAtRest);
    }
}
