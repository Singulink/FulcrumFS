using System.Net;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The lease of the S3-style target, its commits, and what becomes of requests that were not answered (the plan's 10.11). The clock of the lease is moved by
// the tests.
[PrefixTestClass]
public sealed class S3BackupTargetLeaseTests : S3BackupTargetTestHarness
{
    // --- The test of a new chain ---

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Open_OnAServiceThatIgnoresConditions_IsUnsupported_AndLeavesNothing(bool ignoresIfNoneMatch, bool ignoresIfMatch)
    {
        Service.IgnoresIfNoneMatch = ignoresIfNoneMatch;
        Service.IgnoresIfMatch = ignoresIfMatch;

        for (int i = 0; i < 2; i++)
            await ShouldFailAsync(BackupTargetErrorKind.Unsupported, async () => await OpenAsync(BackupChainOpenMode.CreateIfMissing));

        Service.Keys.ShouldBeEmpty();
        Service.Requests.ShouldNotContain(r => r.Key.EndsWith(BackupChainLayout.ChainInfoFileKey, StringComparison.Ordinal) && r.Operation == FakeS3Operation.Put);
    }

    [TestMethod]
    public async Task Open_OnAServiceThatRefusesConditions_IsUnsupported_AndLeavesNothing()
    {
        Service.Fault = r => r.Headers.ContainsKey("If-None-Match") || r.Headers.ContainsKey("If-Match") ? FakeS3Fault.Answer(501, "NotImplemented") : null;

        await ShouldFailAsync(BackupTargetErrorKind.Unsupported, async () => await OpenAsync(BackupChainOpenMode.CreateIfMissing));
        Service.Keys.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Open_TestsTheConditionsOfANewChainOnly()
    {
        await (await CreateChainAsync()).DisposeAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        await (await OpenAsync()).DisposeAsync();

        // The first writes of the lease are its creation, two that have to fail, and its giving up. The next writer takes it and gives it up.
        before.ShouldBe(4);
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 2);
    }

    // --- The lease ---

    [TestMethod]
    public async Task Lease_IsRenewed_WithNewContentEachTime_AndCannotBeTakenFromAHolderThatIsAlive()
    {
        await using var writer = await CreateChainAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        var seen = new HashSet<string> { Convert.ToHexString(GetContent(S3ChainObjects.LeaseKey)!) };

        // Another watches it for five minutes.
        for (int i = 0; i < 60; i++)
        {
            await RunClockAsync(writer, TimeSpan.FromSeconds(5));
            (await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync())).RetryAfter.ShouldNotBeNull()
                .ShouldBeInRange(TimeSpan.FromSeconds(1), S3Lease.Period);
            seen.Add(Convert.ToHexString(GetContent(S3ChainObjects.LeaseKey)!));
        }

        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await writer.PutAsync(NewKey(), Content(1), Token);

        // One every 20 seconds, since the clock stands still during a renewal.
        int renewals = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length - before;
        renewals.ShouldBe(15);
        seen.Count.ShouldBe(renewals + 1);
    }

    [TestMethod]
    public async Task Lease_ThatWasAbandoned_IsTakenOverOnceItWasSeenUnchangedForAPeriod()
    {
        var writer = await CreateChainAsync();
        await Host.InterruptAsync(Chain, writer);

        // However long ago that was, nobody has watched it yet.
        Host.Time.Advance(TimeSpan.FromDays(1));
        (await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync())).RetryAfter.ShouldBe(S3Lease.Period);

        // The process remembers it, whatever target object is asked, and says how much is left.
        Host.Time.Advance(S3Lease.Period - TimeSpan.FromSeconds(1));
        (await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync())).RetryAfter.ShouldBe(TimeSpan.FromSeconds(1));

        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await using var next = await OpenAsync();
        await next.PutAsync(NewKey(), Content(1), Token);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
    }

    [TestMethod]
    public async Task Lease_ThatWasAbandoned_HasOneNewHolder()
    {
        await Host.InterruptAsync(Chain, await CreateChainAsync());
        await Host.WaitForAbandonedLeaseAsync(Token);

        // All of them know that it is abandoned.
        var writers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            try
            {
                return await OpenAsync();
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld)
            {
                return null;
            }
        })));

        await writers.Where(w => w is not null).ShouldHaveSingleItem()!.DisposeAsync();
    }

    [TestMethod]
    public async Task Lease_WhoseContentCannotBeRead_IsHeldUntilItIsAbandoned()
    {
        await (await CreateChainAsync()).DisposeAsync();
        Service.SetObject(LeaseObjectKey, [0xFF, 1, 2]);

        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Host.Time.Advance(S3Lease.Period);
        await (await OpenAsync()).DisposeAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_ThatCannotBeRenewedInTime_IsLostBeforeAnybodyCanTakeIt(bool hangs)
    {
        await using var writer = await CreateChainAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        Service.Fault = r => r.Key == LeaseObjectKey && r.Operation is FakeS3Operation.Put ? new(hangs ? FakeS3FaultKind.Hangs : FakeS3FaultKind.LostBefore) : null;

        // Somebody watches it from the start.
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());

        var second = TimeSpan.FromSeconds(1);

        if (hangs)
        {
            // The clock has to run on during a renewal that hangs, once its request has been sent. There is time for two.
            await RunClockAsync(writer, S3Lease.RenewalInterval - second);
            Host.Time.Advance(second);
            await WaitForLeasePutsAsync(before + 1);
            Host.Time.Advance(S3Lease.RenewalTimeout);
            await RunClockAsync(writer, S3Lease.RenewalRetryDelay - second);
            Host.Time.Advance(second);
            await WaitForLeasePutsAsync(before + 2);
            Host.Time.Advance(S3Lease.Validity - S3Lease.RenewalInterval - S3Lease.RenewalTimeout - S3Lease.RenewalRetryDelay - second);
        }
        else
        {
            await RunClockAsync(writer, S3Lease.Validity - second);
            GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBeGreaterThan(before);
        }

        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();

        // It is lost once its time is over, with the clock standing still, and nobody can take it for some time after that.
        Host.Time.Advance(second);
        await RepoOwnerTestHarness.WaitUntilAsync(() => writer.LeaseLost.IsCancellationRequested);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());

        // Nothing more is sent.
        int requests = Service.Requests.Length;
        string key = NewKey();
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.PutAsync(key, Content(1), Token));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.DeleteAsync([key], Token));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await ListAsync(writer, string.Empty));
        await writer.DisposeAsync();
        Service.Requests.Length.ShouldBe(requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_WhoseRenewalFailsForAWhile_IsKept(bool isCarriedOut)
    {
        await using var writer = await CreateChainAsync();

        // Longer than one renewal repeats its request. If they are carried out, the lease has another tag than the holder knows.
        FailFirst(FakeS3Operation.Put, new(isCarriedOut ? FakeS3FaultKind.LostAfter : FakeS3FaultKind.LostBefore), times: 5, objectKey: LeaseObjectKey);
        await RunClockAsync(writer, TimeSpan.FromMinutes(2));

        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await writer.PutAsync(NewKey(), Content(1), Token);
    }

    // As on a connection that has gone without a word: the time that the lease still has is not spent on waiting for one answer.
    [TestMethod]
    public async Task Lease_WhoseRenewalIsNotAnswered_IsRenewedByTheNextRequest()
    {
        await using var writer = await CreateChainAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Hangs), objectKey: LeaseObjectKey);

        await RunClockAsync(writer, S3Lease.RenewalInterval - TimeSpan.FromSeconds(1));
        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitForLeasePutsAsync(before + 1);
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await RunClockAsync(writer, S3Lease.RenewalRetryDelay);
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 2);

        await RunClockAsync(writer, TimeSpan.FromMinutes(2));
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await writer.PutAsync(NewKey(), Content(1), Token);
    }

    [TestMethod]
    public async Task Lease_ThatIsLost_CancelsWhatIsUnderWay()
    {
        await using var writer = await CreateChainAsync();
        string key = NewKey();
        Service.Fault = r => r.Key == Host.GetObjectKey(Chain, key) ? new(FakeS3FaultKind.Hangs) : null;
        var put = writer.PutAsync(key, Content(1), Token).AsTask();

        await RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.Put, key).Length > 0);
        await Host.TakeLeaseAwayAsync(Chain, writer);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, () => put.WaitAsync(RepoOwnerTestHarness.Timeout));
    }

    // A machine that slept: its monotonic clock may have stood still, and the lease is long another's.
    [TestMethod]
    public async Task Lease_IsLostOnceTheSystemTimeSaysThatItIsOver()
    {
        await using var writer = await CreateChainAsync();
        int requests = Service.Requests.Length;
        Host.Time.UtcNow += S3Lease.Validity;

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.PutAsync(NewKey(), Content(1), Token));
        await RunClockAsync(writer, TimeSpan.FromSeconds(1));
        writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
        Service.Requests.Length.ShouldBe(requests);
    }

    // The process knows itself that nobody renews it any more, so its next writer has nothing to watch first.
    [TestMethod]
    public async Task Lease_ThatCannotBeGivenUp_EndsAPeriodLater()
    {
        var writer = await CreateChainAsync();
        Service.Fault = _ => new(FakeS3FaultKind.LostBefore);
        await writer.DisposeAsync();
        Service.Fault = null;

        Host.Time.Advance(S3Lease.Period - TimeSpan.FromSeconds(1));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await (await OpenAsync()).DisposeAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_WhoseTakingWasNotAnswered_IsHadAllTheSame(bool isCarriedOut)
    {
        await (await CreateChainAsync()).DisposeAsync();
        FailFirst(FakeS3Operation.Put, new(isCarriedOut ? FakeS3FaultKind.LostAfter : FakeS3FaultKind.LostBefore));

        await using var writer = await OpenAsync();
        await writer.PutAsync(NewKey(), Content(1), Token);
    }

    // --- Commits whose answer is lost ---

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Commit_WhoseAnswerIsLost_FindsItsOwnObject(bool isCarriedOut, bool inParts)
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        var fault = new FakeS3Fault(isCarriedOut ? FakeS3FaultKind.LostAfter : FakeS3FaultKind.LostBefore);
        int length = inParts ? Host.PartLength + 1 : 10;
        byte[][] contents = [RandomContent(length), RandomContent(length)];
        await using var writer = await CreateChainAsync();
        string? tag = null;

        foreach (byte[] content in contents)
        {
            FailFirst(inParts ? FakeS3Operation.CompleteUpload : FakeS3Operation.Put, fault, objectKey: Host.GetObjectKey(Chain, planKey));
            var condition = tag is null ? BackupCondition.MustNotExist : BackupCondition.MustMatch(tag);

            // The second commit waits for the first request of the one before it, which may be under way.
            var commit = writer.CommitAsync(planKey, Content(content), condition, Token).AsTask();
            await RunClockAsync(writer, commit);

            tag = await commit;
            (await writer.TryGetInfoAsync(planKey, Token)).ShouldNotBeNull().Tag.ShouldBe(tag);
            GetContent(planKey).ShouldBe(content);
        }
    }

    [TestMethod]
    public async Task Commit_WhoseAnswerIsLost_IsAConflictIfTheObjectIsAnothers()
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        string objectKey = Host.GetObjectKey(Chain, planKey);
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.LostBefore), objectKey: objectKey);
        var fault = Service.Fault!;

        // Another is there before the commit is made again, with the same content.
        Service.Fault = r =>
        {
            var result = fault(r);

            if (result is not null)
                Service.SetObject(objectKey, [1]);

            return result;
        };

        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync(planKey, Content(1), BackupCondition.MustNotExist, Token));
    }

    [TestMethod]
    public async Task Commit_ThatIsNeverAnswered_IsUnreachable_AndIsSettledByReadingBack()
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.LostAfter), times: 100, objectKey: Host.GetObjectKey(Chain, planKey));

        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(planKey, Content(1), BackupCondition.None, Token));
        (await ReadAsync(writer, planKey)).ShouldBe([1]);
    }

    // --- Requests that are carried out late (the plan's section 19, item 35) ---

    // A put whose first request was not answered succeeds with its second. What follows for the same key waits until the first has had its time.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LatePut_BeforeItsTimeIsOver_IsOverwrittenByWhatComesAfterTheFlush(bool deletes)
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Late), objectKey: Host.GetObjectKey(Chain, key));

        await writer.PutAsync(key, Content(1), Token);
        GetContent(key).ShouldBe([1]);

        // Nothing but the time that goes by ends the flush.
        long start = Host.Time.GetTimestamp();
        var flush = writer.FlushAsync(Token).AsTask();
        await RunClockAsync(writer, S3BackupChainWriter.SettlingTime - TimeSpan.FromSeconds(1));
        flush.IsCompleted.ShouldBeFalse();

        // It arrives, and changes nothing.
        Service.CarryOutLateRequests().ShouldBe([HttpStatusCode.OK]);
        await RunClockAsync(writer, TimeSpan.FromSeconds(1));
        await flush.WaitAsync(TimeSpan.FromMinutes(1), Token);
        Host.Time.GetElapsedTime(start).ShouldBe(S3BackupChainWriter.SettlingTime);

        // Without the wait the late request could have come after these.
        if (deletes)
            (await writer.DeleteAsync([key], Token)).ShouldBeEmpty();
        else
            await writer.PutAsync(key, Content(2), Token);

        await writer.FlushAsync(Token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Token);
        GetContent(key).ShouldBe(deletes ? null : [2]);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    [TestMethod]
    public async Task LateDeletion_BeforeItsTimeIsOver_DoesNotRemoveWhatComesAfterTheFlush()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(1), Token);
        await writer.FlushAsync(Token);
        FailFirst(FakeS3Operation.Delete, new(FakeS3FaultKind.Late));

        (await writer.DeleteAsync([key], Token)).ShouldBeEmpty();
        var flush = writer.FlushAsync(Token).AsTask();
        await RunClockAsync(writer, TimeSpan.FromSeconds(10));
        flush.IsCompleted.ShouldBeFalse();
        Service.CarryOutLateRequests().ShouldBe([HttpStatusCode.OK]);
        await RunClockAsync(writer, flush);

        await writer.PutAsync(key, Content(2), Token);
        GetContent(key).ShouldBe([2]);
    }

    // A request that was answered with an error is over, so nothing waits for it.
    [TestMethod]
    public async Task APutThatWasTurnedAway_HoldsNothingUp()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, FakeS3Fault.Answer(503, "SlowDown"), objectKey: Host.GetObjectKey(Chain, key));

        await writer.PutAsync(key, Content(1), Token);
        await writer.FlushAsync(Token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Token);
    }

    // The next writer does not get the chain while a request of the one before may be under way.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_IsNotGivenUp_WhileARequestMayBeInFlight(bool isCancelled)
    {
        string key = NewKey();
        var writer = await CreateChainAsync();

        if (isCancelled)
        {
            Service.Fault = r => r.Key == Host.GetObjectKey(Chain, key) ? new(FakeS3FaultKind.Hangs) : null;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var put = writer.PutAsync(key, Content(1), cancellation.Token).AsTask();

            await RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.Put, key).Length > 0);
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => put.WaitAsync(RepoOwnerTestHarness.Timeout));
        }
        else
        {
            FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Late), objectKey: Host.GetObjectKey(Chain, key));
            await writer.PutAsync(key, Content(1), Token);
        }

        await writer.DisposeAsync();
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Host.Time.Advance(S3BackupChainWriter.SettlingTime);
        await (await OpenAsync()).DisposeAsync();
    }

    // A commit or a write of the lease that comes late finds that its condition does not hold, however late it is.
    [TestMethod]
    public async Task LateCommit_ChangesNothing()
    {
        const string InfoKey = BackupChainLayout.ChainInfoFileKey;
        string planKey = BackupChainLayout.GetPlanKey(1);
        await using var writer = await CreateChainAsync();
        string tag = (await writer.TryGetInfoAsync(InfoKey, Token)).ShouldNotBeNull().Tag.ShouldNotBeNull();

        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Late), objectKey: Host.GetObjectKey(Chain, InfoKey));
        await writer.CommitAsync(InfoKey, Content(2), BackupCondition.MustMatch(tag), Token);

        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Late), objectKey: Host.GetObjectKey(Chain, planKey));
        var commit = writer.CommitAsync(planKey, Content(3), BackupCondition.MustNotExist, Token).AsTask();
        await RunClockAsync(writer, commit);

        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Late), objectKey: LeaseObjectKey);
        await RunClockAsync(writer, TimeSpan.FromSeconds(30));
        byte[] lease = GetContent(S3ChainObjects.LeaseKey)!;

        Service.CarryOutLateRequests().ShouldBe(Enumerable.Repeat(HttpStatusCode.PreconditionFailed, 3));
        GetContent(InfoKey).ShouldBe([2]);
        GetContent(planKey).ShouldBe([3]);
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(lease);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    // What the target cannot rule out: a request of an old holder that the service carries out only after another has taken its lease. An unconditional one
    // replaces what is there. A commit goes through as long as the new holder has not written the same object (see the plan's 10.11 and section 11).
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateRequestsOfAnOldHolder_AreStoppedOnlyByAConditionThatNoLongerHolds(bool newHolderHasCommitted)
    {
        const string InfoKey = BackupChainLayout.ChainInfoFileKey;
        string key = NewKey();
        var writer = await CreateChainAsync();
        string tag = (await writer.TryGetInfoAsync(InfoKey, Token)).ShouldNotBeNull().Tag.ShouldNotBeNull();

        Service.Fault = r => r.Operation is FakeS3Operation.Put && r.Key != LeaseObjectKey ? new(FakeS3FaultKind.Late) : null;
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(InfoKey, Content(2), BackupCondition.MustMatch(tag), Token));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content(2), Token));
        await Host.InterruptAsync(Chain, writer);
        Service.Fault = null;
        await Host.WaitForAbandonedLeaseAsync(Token);

        await using var next = await OpenAsync();
        await next.PutAsync(key, Content(3), Token);

        if (newHolderHasCommitted)
            await next.CommitAsync(InfoKey, Content(3), BackupCondition.MustMatch(tag), Token);

        Service.CarryOutLateRequests();
        GetContent(InfoKey).ShouldBe([newHolderHasCommitted ? (byte)3 : (byte)2]);
        GetContent(key).ShouldBe([2]);
    }

    private Task WaitForLeasePutsAsync(int count)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length >= count);
    }
}
