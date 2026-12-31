using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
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

        // The first writes of the lease are its creation, two that have to fail, and its giving up. The next writer takes it and gives it up. Two uploads of a
        // part each have to fail as well, and leave nothing.
        before.ShouldBe(4);
        GetRequests(FakeS3Operation.CompleteUpload, S3ChainObjects.LeaseKey).Length.ShouldBe(2);
        GetRequests(FakeS3Operation.UploadPart, S3ChainObjects.LeaseKey).Length.ShouldBe(2);
        Service.UploadCount.ShouldBe(0);
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 2);
    }

    // The uploads are listed when a chain is started, where there are none, so that a missing right does not first come out after a writer was interrupted.
    [TestMethod]
    public async Task Open_OfANewChain_WithNoRightToListUploads_IsAccessDenied_AndLeavesNothing()
    {
        Service.Fault = r => r.Operation is FakeS3Operation.ListUploads ? FakeS3Fault.Answer(403, "AccessDenied") : null;

        for (int i = 0; i < 2; i++)
        {
            (await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await OpenAsync(BackupChainOpenMode.CreateIfMissing)))
                .Message.ShouldContain("s3:ListBucketMultipartUploads");
        }

        Service.Requests.ShouldNotContain(r => r.Operation == FakeS3Operation.Put);
        Service.Keys.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Open_ListsTheUploadsOfANewChainOnce()
    {
        await (await CreateChainAsync()).DisposeAsync();
        await (await OpenAsync()).DisposeAsync();
        Service.Requests.Count(r => r.Operation is FakeS3Operation.ListUploads).ShouldBe(1);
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
            // The clock has to run on during a renewal that hangs, once its request has been sent. There is time for three: from 20 to 25 seconds, from 27 to
            // 32 and from 34 to 39.
            await RunClockAsync(writer, TimeSpan.FromSeconds(19));

            for (int i = 1; i <= 3; i++)
            {
                Host.Time.Advance(second);
                await WaitForLeasePutsAsync(before + i);
                Host.Time.Advance(TimeSpan.FromSeconds(5));
                await RunClockAsync(writer, i < 3 ? second : TimeSpan.Zero);
            }

            GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 3);
        }
        else
        {
            await RunClockAsync(writer, TimeSpan.FromSeconds(39));
            GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBeGreaterThan(before);
        }

        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();

        // It is lost after 40 seconds, with the clock standing still, and nobody can take it for some time after that.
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

        // What it had sent has another minute to arrive.
        Host.Time.Advance(TimeSpan.FromSeconds(59));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Host.Time.Advance(second);
        Service.Fault = null;
        await (await OpenAsync()).DisposeAsync();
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

    // The service comes to the end of a renewal that the holder has given up, before the next one or after it. The object of the lease then has a value that the
    // holder knows nothing of, or the renewal finds that its condition does not hold.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Lease_WhoseRenewalIsCarriedOutAfterItWasGivenUp_IsKept(bool beforeTheNext)
    {
        var writer = await CreateChainAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        FakeS3Request? givenUp = null;
        HttpStatusCode lateAnswer = default;
        int renewals = 0;

        Service.Fault = r =>
        {
            if (r.Operation is not FakeS3Operation.Put || r.Key != LeaseObjectKey)
                return null;

            renewals++;

            if (renewals is 1)
            {
                givenUp = r;
                return new(FakeS3FaultKind.Hangs);
            }

            if (renewals is 2 && beforeTheNext)
                lateAnswer = Service.Put(givenUp!);

            return null;
        };

        await RunClockAsync(writer, TimeSpan.FromSeconds(19));
        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitForLeasePutsAsync(before + 1);
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await RunClockAsync(writer, S3Lease.RenewalRetryDelay);

        // If the late one was first, the next finds that its condition does not hold, sees that the lease is its own all the same, and writes it over that.
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + (beforeTheNext ? 3 : 2));
        byte[] renewed = GetContent(S3ChainObjects.LeaseKey)!;

        if (!beforeTheNext)
            lateAnswer = Service.Put(givenUp!);

        lateAnswer.ShouldBe(beforeTheNext ? HttpStatusCode.OK : HttpStatusCode.PreconditionFailed);
        renewed.ShouldNotBe(givenUp!.Body);
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(renewed);

        // The holder knows the value that is there, so nothing is out of step from then on: no renewal needs more than one write, and it can be given up.
        int after = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        await RunClockAsync(writer, TimeSpan.FromSeconds(60));
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(after + 3);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await writer.DisposeAsync();
        await (await OpenAsync()).DisposeAsync();
    }

    // It was, before the holder looks at the lease again: that counts as the renewal, from the time at which it began.
    [TestMethod]
    public async Task Lease_WhoseRenewalWasCarriedOutAndAnsweredTooLate_CountsAsRenewedByIt()
    {
        await using var writer = await CreateChainAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        FakeS3Request? renewal = null;

        Service.Fault = r =>
        {
            if (r.Operation is not FakeS3Operation.Put || r.Key != LeaseObjectKey)
                return null;

            renewal = r;
            return new(FakeS3FaultKind.Hangs);
        };

        await RunClockAsync(writer, TimeSpan.FromSeconds(19));
        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitForLeasePutsAsync(before + 1);
        Host.Time.Advance(TimeSpan.FromSeconds(5));
        Service.Put(renewal!).ShouldBe(HttpStatusCode.OK);

        // Nothing more is written until 20 seconds after it began.
        await RunClockAsync(writer, TimeSpan.FromSeconds(14));
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 1);
        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitForLeasePutsAsync(before + 2);

        // It is lost 40 seconds after that, and not after it was found.
        Host.Time.UtcNow += TimeSpan.FromSeconds(19);
        await writer.PutAsync(NewKey(), Content(1), Token);
        Host.Time.UtcNow += TimeSpan.FromSeconds(1);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.PutAsync(NewKey(), Content(1), Token));
    }

    // A load balancer that has lost the service says of everything that it is not there. That is not said of the lease.
    [TestMethod]
    public async Task Lease_WhoseServiceIsNotThereForAWhile_IsKept()
    {
        await using var writer = await CreateChainAsync();
        await RunClockAsync(writer, TimeSpan.FromSeconds(19));
        Service.Fault = _ => FakeS3Fault.Answer(404, string.Empty);
        await RunClockAsync(writer, TimeSpan.FromSeconds(5));
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        Service.Fault = null;
        await RunClockAsync(writer, TimeSpan.FromSeconds(60));
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    // Runs by the real clock, for about six seconds: each request of the lease has five.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_WhoseTakingOrConfirmationHangs_IsHadByTheNextRequest(bool isConfirmation)
    {
        await (await CreateChainAsync()).DisposeAsync();

        if (!isConfirmation)
            FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Hangs), objectKey: LeaseObjectKey);

        await using var writer = await OpenAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Token);

        if (isConfirmation)
        {
            Host.Time.UtcNow += S3Lease.ConfirmationTime;
            FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Hangs), objectKey: LeaseObjectKey);
            (await writer.DeleteAsync([NewKey()], Token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Token)).ShouldBeEmpty();
        }
    }

    // The holder counts from before a write and not from its answer, since others can have seen the lease from then on.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lease_IsHeldFromBeforeTheWriteThatTookOrRenewedIt(bool isRenewed)
    {
        await (await CreateChainAsync()).DisposeAsync();
        bool takesTime = !isRenewed;

        // The write takes ten seconds.
        Service.Fault = r =>
        {
            if (takesTime && r.Key == LeaseObjectKey && r.Operation is FakeS3Operation.Put)
            {
                takesTime = false;
                Host.Time.UtcNow += TimeSpan.FromSeconds(10);
            }

            return null;
        };

        await using var writer = await OpenAsync();
        await WaitForRenewalAsync(writer);

        if (isRenewed)
        {
            await RunClockAsync(writer, TimeSpan.FromSeconds(19));
            takesTime = true;
            await RunClockAsync(writer, TimeSpan.FromSeconds(1));
            takesTime.ShouldBeFalse();
        }

        Host.Time.UtcNow += TimeSpan.FromSeconds(29);
        await writer.PutAsync(NewKey(), Content(1), Token);
        Host.Time.UtcNow += TimeSpan.FromSeconds(1);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.PutAsync(NewKey(), Content(1), Token));
    }

    // Between two attempts of one call.
    [TestMethod]
    public async Task Lease_IsCheckedBeforeEachAttempt()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();

        Service.Fault = r =>
        {
            if (r.Key != Host.GetObjectKey(Chain, key))
                return null;

            Host.Time.UtcNow += TimeSpan.FromSeconds(40);
            return new(FakeS3FaultKind.LostBefore);
        };

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.PutAsync(key, Content(1), Token));
        GetRequests(FakeS3Operation.Put, key).Length.ShouldBe(1);
    }

    [TestMethod]
    public async Task Deletions_AreEachSentRightAfterARenewalThatWasAnswered()
    {
        await using var writer = await CreateChainAsync();
        string key = NewKey();
        await writer.PutAsync(key, Content(1), Token);
        await writer.FlushAsync(Token);

        // More than two seconds go by from each deletion to the next, so the last renewal does not count any more.
        int failures = 0;

        Service.Fault = r =>
        {
            if (r.Operation is not FakeS3Operation.Delete)
                return null;

            Host.Time.UtcNow += S3Lease.ConfirmationTime;
            return ++failures is 1 ? FakeS3Fault.Answer(503, "SlowDown") : null;
        };

        Host.Time.UtcNow += S3Lease.ConfirmationTime;

        // Two batches, of which the first is sent twice. The removal of the chain has one for what is left in it and one for chain.info.
        (await writer.DeleteAsync([.. Enumerable.Range(0, 1001).Select(_ => NewKey())], Token)).ShouldBeEmpty();
        await writer.DeleteChainAsync(Token);

        FakeS3Request[] requests = Service.Requests;
        int[] deletions = [.. Enumerable.Range(0, requests.Length).Where(i => requests[i].Operation is FakeS3Operation.Delete)];

        // The last three are those of the lease itself: two that show whether the service goes by a condition, and one with a condition.
        requests[deletions[^1]].Deletions.ShouldHaveSingleItem().Tag.ShouldNotBeNull();
        requests[deletions[^2]].Deletions.ShouldHaveSingleItem().Tag.ShouldBeNull();
        requests[deletions[^3]].Deletions.ShouldHaveSingleItem().Tag.ShouldNotBeNull();
        deletions.Length.ShouldBe(3 + 2 + 3);

        foreach (int i in deletions[..^3])
            (requests[i - 1].Operation, requests[i - 1].Key).ShouldBe((FakeS3Operation.Put, LeaseObjectKey));

        Service.Keys.ShouldBeEmpty();
    }

    // Those that follow each other within two seconds share a renewal, which would make each wait for its turn to write the lease.
    [TestMethod]
    public async Task Deletions_ThatFollowEachOtherClosely_ShareARenewal()
    {
        await using var writer = await CreateChainAsync();
        await WaitForRenewalAsync(writer);
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        Host.Time.Advance(TimeSpan.FromSeconds(2));

        for (int i = 0; i < 3; i++)
            (await writer.DeleteAsync([NewKey()], Token)).ShouldBeEmpty();

        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 1);
        Host.Time.Advance(TimeSpan.FromSeconds(1.9));
        (await writer.DeleteAsync([NewKey()], Token)).ShouldBeEmpty();
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 1);
        Host.Time.Advance(TimeSpan.FromSeconds(0.1));
        (await writer.DeleteAsync([NewKey()], Token)).ShouldBeEmpty();
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 2);

        // The next renewal is due 20 seconds after that one, and not when it was before.
        await RunClockAsync(writer, TimeSpan.FromSeconds(19));
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 2);
        await RunClockAsync(writer, TimeSpan.FromSeconds(1));
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(before + 3);
    }

    // As in a virtual machine that was paused, whose clocks have stood still, so that the holder does not know yet that another has the chain.
    [TestMethod]
    public async Task Deletions_OfAHolderThatHasLostItsLeaseWithoutKnowing_AreNotSent()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(1), Token);
        await writer.FlushAsync(Token);
        byte[] anothers = new S3LeaseContent(Guid.NewGuid(), IsGivenUp: false).GetBytes();
        Service.SetObject(LeaseObjectKey, anothers);

        // Nothing stops a put.
        await writer.PutAsync(NewKey(), Content(1), Token);
        await writer.FlushAsync(Token);
        Host.Time.UtcNow += S3Lease.ConfirmationTime;

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.DeleteAsync([key], Token));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.DeleteChainAsync(Token));
        Service.Requests.ShouldNotContain(r => r.Operation == FakeS3Operation.Delete);
        await RepoOwnerTestHarness.WaitUntilAsync(() => writer.LeaseLost.IsCancellationRequested);
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(anothers);
    }

    [TestMethod]
    public async Task Deletions_BeforeWhichTheLeaseCannotBeRenewed_AreNotSent()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        await writer.PutAsync(key, Content(1), Token);
        await writer.FlushAsync(Token);
        Host.Time.UtcNow += S3Lease.ConfirmationTime;
        Service.Fault = r => r.Key == LeaseObjectKey ? new(FakeS3FaultKind.LostBefore) : null;

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteAsync([key], Token));
        Service.Requests.ShouldNotContain(r => r.Operation == FakeS3Operation.Delete);

        // So nothing of it can arrive late either.
        await writer.FlushAsync(Token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Token);
        Service.Fault = null;
        (await writer.DeleteAsync([key], Token)).ShouldBeEmpty();
        GetContent(key).ShouldBeNull();
    }

    // --- The uploads of a writer that has ended ---

    [TestMethod]
    public async Task TakingOver_EndsTheUploadsOfTheChain_AndNoOthers()
    {
        var writer = await CreateChainAsync();
        await StartUploadsAsync(Chain, 5);
        await StartUploadsAsync(Chain with { ChainId = Guid.NewGuid() }, 1);
        await Host.InterruptAsync(Chain, writer);
        await Host.WaitForAbandonedLeaseAsync(Token);
        Service.UploadPageLength = 2;
        int before = Service.Requests.Length;

        await (await OpenAsync()).DisposeAsync();
        Service.UploadCount.ShouldBe(1);

        // They are looked for before the lease is taken, and ended after it.
        FakeS3Operation[] operations = [.. Service.Requests[before..].Select(r => r.Operation)];
        operations.Count(o => o is FakeS3Operation.ListUploads).ShouldBe(3);
        operations.Count(o => o is FakeS3Operation.AbortUpload).ShouldBe(5);
        int taken = operations.IndexOf(FakeS3Operation.Put);
        operations.LastIndexOf(FakeS3Operation.ListUploads).ShouldBeLessThan(taken);
        operations.IndexOf(FakeS3Operation.AbortUpload).ShouldBeGreaterThan(taken);

        // A chain that was given up has none of that kind.
        await StartUploadsAsync(Chain, 1);
        await (await OpenAsync()).DisposeAsync();
        Service.Requests[before..].Count(r => r.Operation is FakeS3Operation.ListUploads).ShouldBe(3);
        Service.UploadCount.ShouldBe(2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TakingOver_WithNoRightToEndUploads_IsAccessDenied_AndLeavesThemToTheNext(bool canList)
    {
        var writer = await CreateChainAsync();
        await StartUploadsAsync(Chain, 1);
        await Host.InterruptAsync(Chain, writer);
        await Host.WaitForAbandonedLeaseAsync(Token);
        var denied = canList ? FakeS3Operation.AbortUpload : FakeS3Operation.ListUploads;
        Service.Fault = r => r.Operation == denied ? FakeS3Fault.Answer(403, "AccessDenied") : null;

        (await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await OpenAsync()))
            .Message.ShouldContain(canList ? "s3:AbortMultipartUpload" : "s3:ListBucketMultipartUploads");

        // Without the first right nothing was touched. Without the second the lease was taken, and nobody has given it up.
        await ShouldFailAsync(canList ? BackupTargetErrorKind.LeaseHeld : BackupTargetErrorKind.AccessDenied, async () => await OpenAsync());
        Service.UploadCount.ShouldBe(1);

        Service.Fault = null;
        Host.Time.Advance(S3Lease.Period);
        await (await OpenAsync()).DisposeAsync();
        Service.UploadCount.ShouldBe(0);
    }

    // The writer goes on, and its own abort of the upload fails. The time for which it waits is not enough for a completion, so the next writer has to end it.
    [TestMethod]
    public async Task Dispose_WithAnUploadThatCouldNotBeEnded_LeavesItToTheNextWriter()
    {
        string key = NewKey();
        var writer = await CreateChainAsync();

        Service.Fault = r => r.Operation switch
        {
            FakeS3Operation.CompleteUpload => new(FakeS3FaultKind.Late),
            FakeS3Operation.AbortUpload => new(FakeS3FaultKind.LostBefore),
            _ => null,
        };

        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content(RandomContent(Host.PartLength + 1)), Token));
        Service.Fault = null;
        await RunClockAsync(writer, writer.FlushAsync(Token).AsTask());
        await writer.DisposeAsync();

        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
        Host.Time.Advance(S3Lease.Period);
        await using var next = await OpenAsync();
        Service.CarryOutLateRequests().ShouldAllBe(s => s == HttpStatusCode.NotFound);
        GetContent(key).ShouldBeNull();
    }

    // --- The removal of the lease ---

    // The service does not know the condition and refuses what it does not know.
    [TestMethod]
    public async Task RemovalOfTheLease_OnAServiceThatRefusesItsCondition_IsMadeWithoutIt()
    {
        await using var writer = await CreateChainAsync();
        Service.Fault = r => r.Operation is FakeS3Operation.Delete && r.Deletions.Any(d => d.Tag is not null) ? FakeS3Fault.Answer(400, "MalformedXML") : null;

        await writer.DeleteChainAsync(Token);
        Service.Keys.ShouldBeEmpty();
        Service.Requests[^1].Deletions.ShouldBe([(LeaseObjectKey, null)]);
    }

    // What was deleted before may still be under way, and chain.info says until its end that a part of the chain can be left.
    [TestMethod]
    public async Task DeleteChain_WaitsForItsUnansweredDeletions_BeforeItDeletesChainInfo()
    {
        string infoObjectKey = Host.GetObjectKey(Chain, BackupChainLayout.ChainInfoFileKey);
        await using var writer = await CreateChainAsync();
        Service.SetObject(Host.GetObjectKey(Chain, NewKey()), [1]);
        FailFirst(FakeS3Operation.Delete, new(FakeS3FaultKind.LostAfter));

        var removal = writer.DeleteChainAsync(Token).AsTask();
        await RepoOwnerTestHarness.WaitUntilAsync(() => Service.Requests.Count(r => r.Operation is FakeS3Operation.Delete) is 2);
        await RunClockAsync(writer, TimeSpan.FromSeconds(59));
        Service.Requests.ShouldNotContain(r => r.Operation == FakeS3Operation.Delete && r.KeysToDelete.Contains(infoObjectKey));
        await RunClockAsync(writer, removal);
        Service.Keys.ShouldBeEmpty();
    }

    // A renewal finds that the lease is gone, which its own deletion has done. The writer holds nothing then.
    [TestMethod]
    public async Task AWriterWhoseRemovedLeaseIsFoundGone_WritesNothingMore()
    {
        Service.IgnoresConditionsOfDeletions = true;
        await using var writer = await CreateChainAsync();
        bool isRemoving = false;

        Service.Fault = r =>
        {
            isRemoving |= r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey);

            return (isRemoving, r.Operation) switch
            {
                (true, FakeS3Operation.Delete) => new(FakeS3FaultKind.LostAfter),
                (true, FakeS3Operation.Get) => new(FakeS3FaultKind.LostBefore),
                _ => null,
            };
        };

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(Token));
        Service.Fault = null;
        await RunClockAsync(writer, TimeSpan.FromSeconds(21));

        await Should.ThrowAsync<InvalidOperationException>(async () => await writer.PutAsync(NewKey(), Content(1), Token));
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        Service.Keys.ShouldBeEmpty();
    }

    // A service that ignores the condition of a deletion gets the request once only.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemovalOfTheLease_OnAServiceThatIgnoresItsCondition_IsNotRepeatedBlindly(bool isCarriedOut)
    {
        Service.IgnoresConditionsOfDeletions = true;
        await using var writer = await CreateChainAsync();
        int deletions = 0;

        Service.Fault = r => r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey) && ++deletions is 1
            ? new(isCarriedOut ? FakeS3FaultKind.LostAfter : FakeS3FaultKind.LostBefore)
            : null;

        if (isCarriedOut)
        {
            // The object is gone, which is all that was asked for.
            await writer.DeleteChainAsync(Token);
        }
        else
        {
            // It is made again only once the first request must be over, with the lease renewed all the while.
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(Token));
            deletions.ShouldBe(1);
            var removal = writer.DeleteChainAsync(Token).AsTask();
            await RunClockAsync(writer, TimeSpan.FromSeconds(59));
            deletions.ShouldBe(1);
            await RunClockAsync(writer, removal);
        }

        deletions.ShouldBe(isCarriedOut ? 1 : 2);
        Service.Keys.ShouldBeEmpty();
    }

    // It looks at the condition and does not find the tag that it gave itself, as if it wanted it in another form.
    [TestMethod]
    public async Task RemovalOfTheLease_OnAServiceThatNeverFindsItsTag_IsMadeWithoutIt()
    {
        await using var writer = await CreateChainAsync();
        int deletions = 0;
        Service.DeleteError = key => key == LeaseObjectKey && ++deletions is 1 ? "PreconditionFailed" : null;

        await writer.DeleteChainAsync(Token);
        Service.Keys.ShouldBeEmpty();
        Service.Requests[^1].Deletions.ShouldBe([(LeaseObjectKey, null)]);
        (Service.Requests[^2].Operation, Service.Requests[^2].Key).ShouldBe((FakeS3Operation.Put, LeaseObjectKey));
    }

    // A renewal was carried out and its answer lost, so the holder has the tag of the one before.
    [TestMethod]
    public async Task RemovalOfTheLease_WhoseTagIsNotTheLastOne_FindsIt()
    {
        await using var writer = await CreateChainAsync();
        FakeS3Request? renewal = null;

        Service.Fault = r =>
        {
            if (r.Operation is FakeS3Operation.Put && r.Key == LeaseObjectKey)
            {
                renewal = r;
            }
            else if (r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey) && renewal is not null)
            {
                Service.SetObject(LeaseObjectKey, [.. renewal.Body, (byte)'\n']);
                renewal = null;
            }

            return null;
        };

        Host.Time.UtcNow += S3Lease.ConfirmationTime;
        await writer.DeleteChainAsync(Token);
        Service.Keys.ShouldBeEmpty();
        Service.Requests.Count(r => r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey)).ShouldBe(2);
        Service.Requests[^1].Deletions.ShouldHaveSingleItem().Tag.ShouldNotBeNull();
    }

    // Whether the last deletion was carried out could not be found out, and it was: another has started a chain in the same place by the time of the second call.
    [TestMethod]
    public async Task DeleteChain_MadeAgain_LeavesTheChainThatAnotherHasStartedSince()
    {
        Service.IgnoresConditionsOfDeletions = true;
        await using var writer = await CreateChainAsync();
        bool isRemoving = false;

        Service.Fault = r =>
        {
            if (r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey))
            {
                isRemoving = true;
                return new(FakeS3FaultKind.LostAfter);
            }

            return isRemoving && r.Operation is FakeS3Operation.Get ? new(FakeS3FaultKind.LostBefore) : null;
        };

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(Token));
        Service.Fault = null;
        await using var next = await CreateChainAsync();
        string[] keys = Service.Keys;

        await RunClockAsync(writer, writer.DeleteChainAsync(Token).AsTask());
        Service.Keys.ShouldBe(keys);
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        await Should.ThrowAsync<InvalidOperationException>(async () => await writer.PutAsync(NewKey(), Content(1), Token));
    }

    // The chain is gone, and its lease ran out before the removal could be made again.
    [TestMethod]
    public async Task DeleteChain_MadeAgainAfterTheLeaseWasLost_IsDoneIfOnlyTheLeaseWasLeft()
    {
        await using var writer = await CreateChainAsync();
        Service.Fault = r => r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey) ? FakeS3Fault.Answer(403, "AccessDenied") : null;
        await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await writer.DeleteChainAsync(Token));

        Host.Time.UtcNow += TimeSpan.FromSeconds(40);
        await writer.DeleteChainAsync(Token);
        Service.Keys.ShouldBe([LeaseObjectKey]);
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
        Host.Time.UtcNow += TimeSpan.FromSeconds(40);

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

    // Somebody has deleted the object that broke the condition, which may have been that of the commit.
    [TestMethod]
    public async Task Commit_WhoseAnswerIsLost_IsOpenIfNoObjectIsThere()
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        string objectKey = Host.GetObjectKey(Chain, planKey);
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.LostAfter), objectKey: objectKey);
        var fault = Service.Fault!;

        Service.Fault = r =>
        {
            if (r.Key == objectKey && r.Operation is FakeS3Operation.Head)
                Service.RemoveObject(objectKey);

            return fault(r);
        };

        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(planKey, Content(1), BackupCondition.MustNotExist, Token));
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

    // Two at once on a service that takes time for them. AWS answers the one that it overtakes with 409, and the next attempt finds the condition broken.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commits_ThatOvertakeEachOther_HaveOneWinner(bool inParts)
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        await using var writer = await CreateChainAsync();
        Service.Delay = TimeSpan.FromMilliseconds(20);
        int length = inParts ? Host.PartLength + 1 : 10;
        int arrived = 0;

        // Each waits until both have come to the request that decides.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[][] contents = [RandomContent(length), RandomContent(length)];

        Service.Arrived = r =>
        {
            if (r.Key != Host.GetObjectKey(Chain, planKey) || !r.HasCondition)
                return Task.CompletedTask;

            if (Interlocked.Increment(ref arrived) is 2)
                both.SetResult();

            return both.Task;
        };

        int conflicts = Service.ConflictCount;

        byte[]?[] results = await Task.WhenAll(contents.Select(async content =>
        {
            try
            {
                await writer.CommitAsync(planKey, Content(content), BackupCondition.MustNotExist, Token);
                return content;
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Conflict)
            {
                return null;
            }
        }));

        GetContent(planKey).ShouldBe(results.Where(r => r is not null).ShouldHaveSingleItem());
        (Service.ConflictCount - conflicts).ShouldBe(1);
        Service.UploadCount.ShouldBe(0);
    }

    // --- Requests that are carried out late (the plan's section 19, item 35) ---

    // The client of the SDK repeats a request by itself whose connection was reset, unless it is told not to, and nobody would know of the first one.
    [TestMethod]
    public async Task APutWhoseConnectionWasReset_IsKnownToBeUnanswered()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.ResetAfter), times: 100, objectKey: Host.GetObjectKey(Chain, key));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content(1), Token));
        GetRequests(FakeS3Operation.Put, key).Length.ShouldBe(4);
        await FlushShouldWaitAsync(writer);
    }

    // The service may have carried out what it says of a key that it has failed at, and may still do so.
    [TestMethod]
    [DataRow("InternalError", true)]
    [DataRow("SlowDown", false)]
    public async Task ADeletionOfWhichAKeyFailed_CountsAsInFlightIfTheOutcomeIsNotKnown(string code, bool isInFlight)
    {
        await using var writer = await CreateChainAsync();
        int failures = 0;
        Service.DeleteError = _ => ++failures is 1 ? code : null;
        (await writer.DeleteAsync([NewKey()], Token)).ShouldBeEmpty();

        if (isInFlight)
            await FlushShouldWaitAsync(writer);
        else
            await writer.FlushAsync(Token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Token);
    }

    // It may be there or get there, so what is deleted must not come before it.
    [TestMethod]
    public async Task APutThatFailedWithNoAnswer_CountsAsNotFlushed()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Late), times: 100, objectKey: Host.GetObjectKey(Chain, key));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content(1), Token));

        await Should.ThrowAsync<InvalidOperationException>(() => writer.DeleteAsync([key], Token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Token));
        await FlushShouldWaitAsync(writer);
        (await writer.DeleteAsync([key], Token)).ShouldBeEmpty();
    }

    // The put is still running when its writer is disposed.
    [TestMethod]
    public async Task Dispose_WhileAPutIsRunning_DoesNotGiveTheLeaseUp()
    {
        string key = NewKey();
        var writer = await CreateChainAsync();
        Service.Fault = r => r.Key == Host.GetObjectKey(Chain, key) ? new(FakeS3FaultKind.Hangs) : null;
        var put = writer.PutAsync(key, Content(1), Token).AsTask();
        await RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.Put, key).Length > 0);
        int writes = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;

        await writer.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(() => put);
        GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length.ShouldBe(writes);
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenAsync());
    }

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
        await RunClockAsync(writer, S3Lease.SettlingTime - TimeSpan.FromSeconds(1));
        flush.IsCompleted.ShouldBeFalse();

        // It arrives, and changes nothing.
        Service.CarryOutLateRequests().ShouldBe([HttpStatusCode.OK]);
        await RunClockAsync(writer, TimeSpan.FromSeconds(1));
        await flush.WaitAsync(TimeSpan.FromMinutes(1), Token);
        Host.Time.GetElapsedTime(start).ShouldBe(S3Lease.SettlingTime);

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
        Host.Time.Advance(S3Lease.Period);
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

    private async Task FlushShouldWaitAsync(BackupChainWriter writer)
    {
        var flush = writer.FlushAsync(Token).AsTask();
        await RunClockAsync(writer, TimeSpan.FromSeconds(59));
        flush.IsCompleted.ShouldBeFalse();
        await RunClockAsync(writer, flush);
    }

    private async Task StartUploadsAsync(BackupChainAddress chain, int count)
    {
        for (int i = 0; i < count; i++)
        {
            await Host.Client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
            {
                BucketName = FakeS3Service.BucketName,
                Key = Host.GetObjectKey(chain, NewKey()),
                ChecksumAlgorithm = ChecksumAlgorithm.CRC32C,
            }, Token);
        }
    }

    private Task WaitForLeasePutsAsync(int count)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length >= count);
    }
}
