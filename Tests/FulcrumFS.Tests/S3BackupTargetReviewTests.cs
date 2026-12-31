using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The findings of the independent review of slices O1 and O2. Each test states what the plan requires. Most of them failed before their findings were dealt with,
// and the comments say how the target was then.
[PrefixTestClass]
public sealed class S3BackupTargetReviewTests : S3BackupTargetTestHarness
{
    private const string InfoKey = BackupChainLayout.ChainInfoFileKey;

    // --- The lease ---

    // A request may take 30 seconds, and a renewal has only 20 left before the holder stops, so one that hangs is the only one that is made.
    [TestMethod]
    public async Task Renewal_OfWhichOneRequestHangs_DoesNotLoseTheLease()
    {
        await using var writer = await CreateChainAsync();
        int before = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length;
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.Hangs), objectKey: LeaseObjectKey);

        // The clock has to run on during the renewal that hangs, once its request has been sent.
        await RunClockAsync(writer, S3Lease.RenewalInterval - TimeSpan.FromSeconds(1));
        Host.Time.Advance(TimeSpan.FromSeconds(1));
        await RepoOwnerTestHarness.WaitUntilAsync(() => GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length > before);
        Host.Time.Advance(S3Lease.RenewalTimeout);
        await RunClockAsync(writer, TimeSpan.FromSeconds(45));

        int renewals = GetRequests(FakeS3Operation.Put, S3ChainObjects.LeaseKey).Length - before;
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse($"{renewals} request(s) of a renewal were made.");
    }

    // The remarks of S3BackupChainWriter say that the next writer does not get the chain while a request can be in flight, for SettlingTime. That holds
    // for a writer of the same process, which begins to watch at the disposal. One of another process has watched since the last renewal.
    [TestMethod]
    [DataRow(19)]
    [DataRow(38)]
    public async Task Dispose_WhileAPutMayBeInFlight_KeepsAnotherProcessOutForTheSettlingTime(int secondsAfterTheRenewal)
    {
        string key = NewKey();
        var writer = await CreateChainAsync();
        await writer.CommitAsync(InfoKey, Content(1), BackupCondition.None, Token);

        // The other process watches from the start. No renewal comes through, as is likely where a put gets no answer.
        await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await OpenInAnotherProcessAsync());
        Service.Fault = r => r.Operation is not FakeS3Operation.Put
            ? null
            : r.Key == LeaseObjectKey ? new(FakeS3FaultKind.LostBefore) : new(FakeS3FaultKind.Late);

        await RunClockAsync(writer, TimeSpan.FromSeconds(secondsAfterTheRenewal));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content(1), Token));
        long givenUpAt = Host.Time.GetTimestamp();
        await writer.DisposeAsync();
        Service.Fault = null;

        BackupChainWriter? next = null;
        bool hasArrived = false;

        while (next is null)
        {
            Host.Time.Advance(TimeSpan.FromSeconds(1));

            // The end of the time that the target allows for the request.
            if (!hasArrived && Host.Time.GetElapsedTime(givenUpAt) >= TimeSpan.FromSeconds(60))
            {
                Service.CarryOutLateRequests();
                hasArrived = true;
            }

            try
            {
                next = await OpenInAnotherProcessAsync();
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld)
            {
            }
        }

        await using (next)
        {
            var takenAfter = Host.Time.GetElapsedTime(givenUpAt);
            await next.PutAsync(key, Content(2), Token);
            await next.FlushAsync(Token);

            // Still inside that time.
            if (!hasArrived)
                Service.CarryOutLateRequests();

            GetContent(key).ShouldBe([2], $"The chain was taken {takenAfter.TotalSeconds} seconds after the put was given up.");
        }
    }

    // Who deletes the lease repeats the request where its answer was lost, and by then the object can be another's.
    [TestMethod]
    public async Task RemovalOfTheLease_WhoseAnswerIsLost_LeavesTheLeaseOfTheNextWriter()
    {
        var writer = await CreateChainAsync();
        byte[] anothers = new S3LeaseContent(Guid.NewGuid(), IsGivenUp: false).GetBytes();
        int deletions = 0;

        Service.Fault = r =>
        {
            if (r.Operation is not FakeS3Operation.Delete || !r.KeysToDelete.Contains(LeaseObjectKey))
                return null;

            if (++deletions is 1)
                return new(FakeS3FaultKind.LostAfter);

            Service.SetObject(LeaseObjectKey, anothers);
            return null;
        };

        await writer.DeleteChainAsync(Token);
        await writer.DisposeAsync();
        deletions.ShouldBe(2);
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(anothers);
    }

    // S3Lease.RemoveAsync says that the call can be made again if it fails. It has stopped the renewals by then, and the second call waits a minute first.
    [TestMethod]
    public async Task DeleteChain_WhoseLastStepFails_CanBeMadeAgain()
    {
        await using var writer = await CreateChainAsync();
        int deletions = 0;
        Service.Fault = r => r.Operation is FakeS3Operation.Delete && r.KeysToDelete.Contains(LeaseObjectKey) && ++deletions <= 4
            ? new(FakeS3FaultKind.LostBefore)
            : null;

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(Token));
        await RunClockAsync(writer, writer.DeleteChainAsync(Token).AsTask());
        Service.Keys.ShouldBeEmpty();
    }

    // AWS answers 404 to a renewal if the object of the lease is gone. Anybody can have the lease from then on, and the holder does not take the answer
    // for what it is but tries again until its time is over.
    [TestMethod]
    public async Task Renewal_WhoseLeaseIsGone_LosesIt()
    {
        await using var writer = await CreateChainAsync();
        Service.RemoveObject(LeaseObjectKey);

        // Past the first renewal, and long before the 40 seconds.
        await RunClockAsync(writer, TimeSpan.FromSeconds(28));
        writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
    }

    // --- The test of a new chain ---

    // The test sends two small puts, and a manifest or a plan of more than one part is committed by the completion of an upload.
    [TestMethod]
    public async Task Open_OnAServiceThatIgnoresTheConditionsOfUploads_IsUnsupported()
    {
        Service.IgnoresConditionsOfUploads = true;
        string manifestKey = BackupChainLayout.GetManifestKey(1);
        byte[] first = RandomContent(Host.PartLength + 1);

        await ShouldFailAsync(BackupTargetErrorKind.Unsupported, async () =>
        {
            await using var writer = await CreateChainAsync();
            await writer.CommitAsync(manifestKey, Content(first), BackupCondition.MustNotExist, Token);
            await writer.CommitAsync(manifestKey, Content(RandomContent(Host.PartLength + 1)), BackupCondition.MustNotExist, Token);
            GetContent(manifestKey).ShouldBe(first, "The manifest was overwritten by a commit with MustNotExist.");
        });
    }

    // --- Uploads ---

    // AWS documents that a completion can take several minutes, during which it sends white space. The target gives it 30 seconds four times, and aborts
    // the upload then. The times are those of the target divided by 150: 200 ms for 30 seconds, and 2 seconds for five minutes.
    [TestMethod]
    public async Task Completion_ThatTakesSeveralMinutes_IsWaitedFor()
    {
        Host.Settings = Host.Settings with { RequestTimeout = TimeSpan.FromMilliseconds(200) };
        string key = NewKey();
        byte[] content = RandomContent((2 * Host.PartLength) + 1);
        await using var writer = await CreateChainAsync();
        Service.Fault = r => r.Operation is FakeS3Operation.CompleteUpload ? new(FakeS3FaultKind.Slow) { Delay = TimeSpan.FromSeconds(2) } : null;

        await writer.PutAsync(key, Content(content), Token);
        GetContent(key).ShouldBe(content);
    }

    // The completion of an upload can fail with the status of a success.
    [TestMethod]
    [DataRow("InternalError", BackupTargetErrorKind.Unreachable)]
    [DataRow("SlowDown", BackupTargetErrorKind.Unreachable)]
    [DataRow("PreconditionFailed", BackupTargetErrorKind.Conflict)]
    public async Task Completion_ThatFailsWithTheStatusOfASuccess_IsAFailure(string code, BackupTargetErrorKind kind)
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        await using var writer = await CreateChainAsync();
        Service.Fault = r => r.Operation is FakeS3Operation.CompleteUpload ? FakeS3Fault.Answer(200, code) : null;

        await ShouldFailAsync(
            kind, async () => await writer.CommitAsync(planKey, Content(RandomContent(Host.PartLength + 1)), BackupCondition.MustNotExist, Token));
        GetContent(planKey).ShouldBeNull();
    }

    // Every 409 at a completion counts as "make the whole upload again", also the one by which R2 says that a bucket lock forbids the write for good.
    [TestMethod]
    public async Task Completion_ThatABucketLockForbids_IsNotMadeAgain()
    {
        string key = NewKey();
        await using var writer = await CreateChainAsync();
        Service.Fault = r => r.Operation is FakeS3Operation.CompleteUpload ? FakeS3Fault.Answer(409, "ObjectLockedByBucketPolicy") : null;

        await ShouldFailAsync(BackupTargetErrorKind.Refused, async () => await writer.PutAsync(key, Content(RandomContent(Host.PartLength + 1)), Token));
        GetRequests(FakeS3Operation.StartUpload, key).Length.ShouldBe(1);
    }

    // What goes over HTTPS is hashed as well, which the remarks of S3BackupStore say.
    [TestMethod]
    public async Task Put_OverHttps_IsSignedWithTheHashOfItsContent()
    {
        var target = new S3BackupTarget(FakeS3Service.BucketName, "https", new BasicAWSCredentials("key", "secret"), config =>
        {
            Service.Configure(config);
            config.ServiceURL = "https://s3.test";
        }, Host.Settings);

        await using var writer = await target.OpenWriterAsync(Chain, BackupChainOpenMode.CreateIfMissing, Token);
        await writer.PutAsync(NewKey(), Content(RandomContent(Host.PartLength + 1)), Token);
        Service.Requests.Where(r => r.Operation is FakeS3Operation.Put or FakeS3Operation.UploadPart).ShouldAllBe(
            r => r.Headers["x-amz-content-sha256"].Length == 64);
    }

    // --- Errors ---

    // A 503 with no code of S3 is what a proxy or a load balancer says that lost the service behind it, which can have carried the request out. It is
    // taken for "nothing was written", so the target does not look for its own object when the next attempt finds it there.
    [TestMethod]
    public async Task Commit_AnsweredWith503ByAProxyAfterItWasCarriedOut_FindsItsOwnObject()
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        string objectKey = Host.GetObjectKey(Chain, planKey);
        await using var writer = await CreateChainAsync();
        bool isFirst = true;

        // The first request is carried out, and its answer replaced.
        Service.Fault = r =>
        {
            if (r.Key != objectKey || r.Operation is not FakeS3Operation.Put || !isFirst)
                return null;

            isFirst = false;
            Service.Put(r);

            return FakeS3Fault.Answer(503, string.Empty);
        };

        await writer.CommitAsync(planKey, Content(1), BackupCondition.MustNotExist, Token);
    }

    // All of these are a configuration that never works, or a clock that is wrong, and are reported as something else.
    [TestMethod]
    [DataRow(301, "PermanentRedirect", BackupTargetErrorKind.Refused, DisplayName = "The region is wrong: 301 PermanentRedirect")]
    [DataRow(400, "TokenRefreshRequired", BackupTargetErrorKind.AccessDenied, DisplayName = "The token has to be refreshed: 400 TokenRefreshRequired")]
    [DataRow(400, "ClientDisconnect", BackupTargetErrorKind.Unreachable, DisplayName = "R2 did not get the whole request: 400 ClientDisconnect")]
    public async Task AnAnswerWithAnError_IsSaidToBeWhatItIs(int status, string code, BackupTargetErrorKind kind)
    {
        await using var reader = await Host.GetTarget().OpenReaderAsync(Chain, Token);
        Service.Fault = _ => FakeS3Fault.Answer(status, code);
        await ShouldFailAsync(kind, async () => await ListAsync(reader, string.Empty));
    }

    // Credentials that cannot be had are said to be a service that cannot be reached, and the write that was never sent counts as in flight.
    [TestMethod]
    public async Task CredentialsThatCannotBeHad_AreAccessDenied()
    {
        var target = new S3BackupTarget(FakeS3Service.BucketName, "x", new MissingCredentials(), Service.Configure, Host.Settings);
        await ShouldFailAsync(
            BackupTargetErrorKind.AccessDenied, async () => await target.OpenWriterAsync(Chain, BackupChainOpenMode.CreateIfMissing, Token));
    }

    // Nothing was sent, so nothing can arrive late, and yet a flush waits for a minute.
    [TestMethod]
    public async Task Put_ThatCouldNotConnect_HoldsNoFlushUp()
    {
        var target = new S3BackupTarget(FakeS3Service.BucketName, "x", new BasicAWSCredentials("key", "secret"), config =>
        {
            Service.Configure(config);
            config.HttpClientFactory = new RefusingFactory(Service);
        }, Host.Settings);

        await using var writer = await target.OpenWriterAsync(Chain, BackupChainOpenMode.CreateIfMissing, Token);
        RefusingFactory.Refusals = 1;
        await writer.PutAsync(NewKey(), Content(1), Token);
        await writer.FlushAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    // A listing that says it goes on, and does not say how, is taken for its last page, so a part of it is taken for all of it.
    [TestMethod]
    public async Task List_ThatIsTruncatedWithNoToken_IsNoWholeListing()
    {
        await using var writer = await CreateChainAsync();

        for (int i = 0; i < Host.PageLength + 1; i++)
            await writer.PutAsync(NewKey(), Content(1), Token);

        Service.GivesNoContinuationToken = true;
        await Should.ThrowAsync<BackupTargetException>(async () => await ListAsync(writer, "files/"));
    }

    // No secret is in what a failure says.
    [TestMethod]
    public async Task Failures_DoNotNameTheSecret()
    {
        const string Secret = "very-secret-value";
        var target = new S3BackupTarget(FakeS3Service.BucketName, "x", new SessionAWSCredentials("the-key-id", Secret, "session-token-value"), Service.Configure, Host.Settings);
        target.ToString()!.ShouldNotContain(Secret);

        foreach (var fault in (FakeS3Fault[])[FakeS3Fault.Answer(403, "SignatureDoesNotMatch"), new(FakeS3FaultKind.LostBefore)])
        {
            Service.Fault = _ => fault;
            var exception = await Should.ThrowAsync<BackupTargetException>(
                async () => await target.OpenWriterAsync(Chain, BackupChainOpenMode.CreateIfMissing, Token));
            exception.ToString().ShouldNotContain(Secret);
            exception.ToString().ShouldNotContain("session-token-value");
        }
    }

    // --- A real service ---

    // FAILS on SeaweedFS with versioning turned on where the system clock of its machine is set back now and then, as that of WSL is by 0.7 seconds twice a
    // minute. It uses the client of the SDK alone, so what the conformance suite shows there is not the target's fault. SeaweedFS makes the IDs of versions from
    // the time and takes the highest for the latest, so a version or a delete marker that is made after such a step is answered with success and does not count.
    // Inconclusive without a service.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RealService_GoesByTheLastRequest_WithNoTargetInvolved(bool isDeletion)
    {
        var service = await S3TestService.GetAsync();
        var config = new AmazonS3Config { MaxErrorRetry = 0 };
        service.Configure(config);
        using var client = new AmazonS3Client(service.Credentials, config);
        int failures = 0;
        const int Count = 50;

        await Parallel.ForAsync(0, Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Token }, async (i, ct) =>
        {
            string key = $"review/{Guid.NewGuid():N}/chain.info";
            await client.PutObjectAsync(new PutObjectRequest { BucketName = service.BucketName, Key = key, ContentBody = "first", UseChunkEncoding = false }, ct);
            await Task.Delay(500, ct);

            string? tag = null;

            if (isDeletion)
            {
                var deletion = new DeleteObjectsRequest { BucketName = service.BucketName, Objects = [new KeyVersion { Key = key }], Quiet = true };
                (await client.DeleteObjectsAsync(deletion, ct)).DeleteErrors.ShouldBeNull();
            }
            else
            {
                tag = (await client.PutObjectAsync(
                    new PutObjectRequest { BucketName = service.BucketName, Key = key, ContentBody = "second", UseChunkEncoding = false }, ct)).ETag;
            }

            string? found = null;

            try
            {
                found = (await client.GetObjectMetadataAsync(service.BucketName, key, ct)).ETag;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound)
            {
            }

            if (found != tag)
                Interlocked.Increment(ref failures);
        });

        failures.ShouldBe(0, $"of {Count} objects");
    }

    // Another process has a memory of its own of the leases that it watches. The memory goes by the name of the service, so another name is another process.
    private ValueTask<BackupChainWriter> OpenInAnotherProcessAsync()
    {
        string root = Host.GetObjectKey(Chain, string.Empty);
        string prefix = root[..^$"{Chain}/".Length];

        var target = new S3BackupTarget(FakeS3Service.BucketName, prefix, new BasicAWSCredentials("key", "secret"), config =>
        {
            Service.Configure(config);
            config.ServiceURL = "http://s3-of-another-process.test";
        }, Host.Settings);

        return target.OpenWriterAsync(Chain, BackupChainOpenMode.Existing, Token);
    }

    // Fails as the default credentials do if there are none.
    private sealed class MissingCredentials : AWSCredentials
    {
        public override ImmutableCredentials GetCredentials() => throw new AmazonClientException("Failed to resolve AWS credentials.");
    }

    private sealed class RefusingFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public static int Refusals { get; set; }

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new RefusingHandler(handler), disposeHandler: false);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        private sealed class RefusingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Put && Refusals > 0)
                {
                    Refusals--;
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made.");
                }

                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
