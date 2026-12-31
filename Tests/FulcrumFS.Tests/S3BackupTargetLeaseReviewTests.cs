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
        Service.CarryOutAfter = r => IsLeasePut(r) ? Later(8) : null;

        await RunUntilRenewalAsync(writer);
        Host.Time.Advance(8 * _second);
        await WaitForRestAsync(writer);

        // Renewed at 20 with an answer at 28, so it is lost at 60 and not at 68. No request after that one is answered.
        Service.CarryOutAfter = r => IsLeasePut(r) ? new TaskCompletionSource().Task : null;
        await StepAsync(writer, 31);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await StepAsync(writer, 1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => writer.LeaseLost.IsCancellationRequested);
    }

    // Given up at 30, carried out by the service at 31, repeated at 32: the tag is not the one that the holder knows, and the content is its own.
    [TestMethod]
    public async Task Renewal_CarriedOutAfterItWasGivenUp_BeforeTheNextRequest_KeepsTheLease()
    {
        await using var writer = await CreateChainAsync();
        int before = LeasePuts;
        Service.CarryOutAfter = r => IsLeasePut(r) && LeasePuts == before + 1 ? Later(11) : null;

        await RunUntilRenewalAsync(writer);
        byte[] old = GetContent(S3ChainObjects.LeaseKey)!;
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await WaitForRestAsync(writer);
        Host.Time.Advance(_second);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !GetContent(S3ChainObjects.LeaseKey)!.SequenceEqual(old));
        Host.Time.Advance(_second);
        await WaitForRestAsync(writer);

        // The one that was given up, the one whose condition failed, and the one after the reading.
        LeasePuts.ShouldBe(before + 3);
        await ShouldBeHeldAndKeptAsync(writer);
    }

    // Given up at 30, repeated and answered at 32, and only then carried out: its condition does not hold any more.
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

        Host.Time.Advance(3 * _second);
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

    // Each write of the lease takes that long until its answer comes, and the service carries it out then.
    [TestMethod]
    [DataRow(9)]
    public async Task Lease_OnAServiceThatIsSlowAllTheTime_IsKept_WithinTheTimeOfARenewal(int seconds)
    {
        await using var writer = await CreateChainAsync();
        Service.CarryOutAfter = r => IsLeasePut(r) ? Later(seconds) : null;
        await StepAsync(writer, 180);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    // The price of the 10 seconds that a renewal has, which leave the time for a second one after a request that is never answered: a service that takes longer
    // for every write of the lease has none of them count. The first is given up at 30 and the second, which begins at 32, at 40, where the lease ends.
    [TestMethod]
    [DataRow(11)]
    [DataRow(15)]
    [DataRow(19)]
    public async Task Lease_OnAServiceThatIsSlowAllTheTime_IsLostAtTheEndOfItsTime_BeyondTheTimeOfARenewal(int seconds)
    {
        await using var writer = await CreateChainAsync();
        int before = LeasePuts;
        Service.CarryOutAfter = r => IsLeasePut(r) ? Later(seconds) : null;

        await StepAsync(writer, 39);
        LeasePuts.ShouldBe(before + 2);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await StepAsync(writer, 1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => writer.LeaseLost.IsCancellationRequested);
        LeasePuts.ShouldBe(before + 2);

        // Nobody else can have it yet.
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
        (S3Lease.Period, S3Lease.RenewalInterval, S3Lease.Validity).ShouldBe((60 * _second, 20 * _second, 40 * _second));
        (S3Lease.Period - S3Lease.Validity).ShouldBeGreaterThanOrEqualTo(20 * _second);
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
