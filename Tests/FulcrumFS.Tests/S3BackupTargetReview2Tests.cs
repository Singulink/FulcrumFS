using System.Net;
using System.Net.Sockets;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The findings of the check of the fixes for S3BackupTargetReviewTests. Each test states what the contract or the plan requires. Most of them failed before their
// findings were dealt with, and the comments say how the target was then.
[PrefixTestClass]
public sealed class S3BackupTargetReview2Tests : S3BackupTargetTestHarness
{
    // --- Kinds that promise that nothing was changed ---

    // The first request was carried out and got no answer, and the kind of the failure is that of the next one, which was refused.
    [TestMethod]
    [DataRow("put", 403, "AccessDenied")]
    [DataRow("put", 400, "InvalidRequest")]
    [DataRow("put", 507, "")]
    [DataRow("put", 501, "NotImplemented")]
    [DataRow("put", 400, "BadDigest")]
    [DataRow("commit", 403, "AccessDenied")]
    [DataRow("upload", 403, "AccessDenied")]
    [DataRow("deletion", 403, "AccessDenied")]
    public async Task AWriteWithALostAnswer_WhoseRepeatIsRefused_LeavesTheOutcomeOpen(string call, int status, string code)
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        string key = NewKey();
        await using var writer = await CreateChainAsync();

        var operation = call switch
        {
            "upload" => FakeS3Operation.CompleteUpload,
            "deletion" => FakeS3Operation.Delete,
            _ => FakeS3Operation.Put,
        };

        int requests = 0;

        Service.Fault = r => r.Operation != operation || r.Key == LeaseObjectKey
            ? null
            : ++requests is 1 ? new(FakeS3FaultKind.LostAfter) : FakeS3Fault.Answer(status, code);

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () =>
        {
            if (call is "commit")
                await writer.CommitAsync(planKey, Content(1), BackupCondition.MustNotExist, Token);
            else if (call is "deletion")
                await writer.DeleteAsync([key], Token);
            else
                await writer.PutAsync(key, Content(RandomContent(call is "upload" ? Host.PartLength + 1 : 1)), Token);
        });
    }

    // The commit was carried out, its repeat finds the condition broken, and the look at whose object that is is denied.
    [TestMethod]
    public async Task ACommitWithALostAnswer_WhoseReadingBackIsRefused_LeavesTheOutcomeOpen()
    {
        string planKey = BackupChainLayout.GetPlanKey(1);
        string objectKey = Host.GetObjectKey(Chain, planKey);
        await using var writer = await CreateChainAsync();
        int puts = 0;

        Service.Fault = r => r.Key != objectKey
            ? null
            : r.Operation is FakeS3Operation.Head
                ? FakeS3Fault.Answer(403, string.Empty)
                : r.Operation is FakeS3Operation.Put && ++puts is 1 ? new(FakeS3FaultKind.LostAfter) : null;

        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(planKey, Content(1), BackupCondition.MustNotExist, Token));
        GetContent(planKey).ShouldBe([1]);
    }

    // A thousand objects are gone, and the call says that it was denied. A call about several objects can be done in part whatever its kind is, so the kind is right,
    // and the message has to say what was done.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ADeletionThatFailsAfterItsFirstRequest_SaysWhatWasDeleted(bool isWholeChain)
    {
        await using var writer = await CreateChainAsync();
        string[] keys = [.. Enumerable.Range(0, isWholeChain ? Host.PageLength + 1 : 1001).Select(_ => NewKey())];

        foreach (string key in keys)
            Service.SetObject(Host.GetObjectKey(Chain, key), [1]);

        int deletions = 0;
        Service.Fault = r => r.Operation is FakeS3Operation.Delete && ++deletions > 1 ? FakeS3Fault.Answer(403, "AccessDenied") : null;

        var exception = await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () =>
        {
            if (isWholeChain)
                await writer.DeleteChainAsync(Token);
            else
                await writer.DeleteAsync(keys, Token);
        });

        exception.Message.ShouldContain(isWholeChain ? $"{Host.PageLength - 1} object(s) of the chain had been deleted before" : "1000 of the 1001 objects had been deleted before");
    }

    // Whatever is at the address answers 404 to everything, as a load balancer with no route does. A listing cannot find that an object is missing, but the
    // answer to it counts as that, so the chain is said to be lost.
    [TestMethod]
    public async Task AnAddressThatHasNoService_IsNoChainThatWasLost()
    {
        await (await CreateChainAsync()).DisposeAsync();
        Service.Fault = _ => FakeS3Fault.Answer(404, string.Empty);
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await OpenAsync());
    }

    // --- What is sent by itself ---

    // The handler of the runtime sends a request again by itself, up to three times, if the connection ends before anything of the answer has come while
    // it still waits for the service to ask for the content (Expect: 100-continue). A request with content cannot have been carried out then. One for an empty
    // object, such as a delete marker, has arrived as a whole with its headers. Nobody knows of these requests: the lease is not checked before them, and they do
    // not count as unanswered, so nothing waits for them. So the request for an empty object is sent without that header.
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task APut_IsSentByNobodyButTheTarget(int length)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int received = 0;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var service = Task.Run(async () =>
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(ended.Token);
                byte[] buffer = new byte[64 * 1024];
                var text = new StringBuilder();

                while (!text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await connection.GetStream().ReadAsync(buffer, ended.Token);

                    if (read is 0)
                        break;

                    text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                if (!text.ToString().StartsWith("PUT ", StringComparison.Ordinal))
                    continue;

                // The whole request is here if it has no content, and the service can carry it out. The first one gets no answer: its connection just ends.
                if (Interlocked.Increment(ref received) > 1)
                    await connection.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nETag: \"1\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ended.Token);
            }
        }, ended.Token);

        var config = new AmazonS3Config
        {
            ServiceURL = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}",
            ForcePathStyle = true,
            MaxErrorRetry = 0,
            MaxStaleConnectionRetries = 0,
            HttpClientFactory = new S3HttpClientFactory(),
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        };

        using var client = new AmazonS3Client(new BasicAWSCredentials("key", "secret"), config);
        var user = new CountingUser();
        var store = new S3BackupStore(client, "raw", "bucket", Host.Settings);
        await store.PutAsync(new S3Write(user, "marker"), Content(new byte[length]), Token);

        await ended.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => service);

        // With content nothing can have been carried out, so there it does no harm.
        if (length is 0)
            (received, user.Checks, user.Unanswered).ShouldBe((2, 2, 1), "Requests that came, those that the target has sent, and those that it knows to be unanswered.");
    }

    // --- The lease ---

    // A writer ends while the service completes its upload, which can take minutes, and nobody ends the upload. The next writer has the chain, and has
    // retired the variant or put another file under the same name, when the completion takes effect.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompletionOfAWriterThatHasEnded_DoesNotTakeEffectOnceAnotherHasTheChain(bool hasNewContent)
    {
        string key = NewKey();
        var writer = await CreateChainAsync();
        Service.Fault = r => r.Operation is FakeS3Operation.CompleteUpload ? new(FakeS3FaultKind.Late) : null;
        var put = writer.PutAsync(key, Content(RandomContent(Host.PartLength + 1)), Token).AsTask();

        while (GetRequests(FakeS3Operation.CompleteUpload, key).Length is 0)
            await Task.Delay(1, Token);

        // The process ends, so the upload is not aborted either.
        Service.Fault = r => r.Operation is FakeS3Operation.AbortUpload ? new(FakeS3FaultKind.LostBefore) : null;
        await Host.InterruptAsync(Chain, writer);
        await Should.ThrowAsync<Exception>(() => put);
        Service.Fault = null;
        await Host.WaitForAbandonedLeaseAsync(Token);

        await using var next = await OpenAsync();

        if (hasNewContent)
            await next.PutAsync(key, Content(2), Token);

        await next.FlushAsync(Token);
        Service.CarryOutLateRequests();
        GetContent(key).ShouldBe(hasNewContent ? [2] : null);
    }

    // A request of the lease gets five seconds, but the completions by which a new chain tests the service get ten minutes, with nothing renewing the lease.
    [TestMethod]
    public async Task Open_WhoseTestOfACompletionHangs_DoesNotWaitForMinutes()
    {
        FailFirst(FakeS3Operation.CompleteUpload, new(FakeS3FaultKind.Hangs));
        await using var writer = await OpenAsync(BackupChainOpenMode.CreateIfMissing).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Token);
    }

    // The service knows no conditional deletions, and says of every object that is missing that it is. The probe takes that for a condition that was looked
    // at, so the deletion of the lease is repeated and removes the lease of the next writer.
    [TestMethod]
    public async Task RemovalOfTheLease_OnAServiceThatNamesMissingObjects_IsNotRepeatedBlindly()
    {
        Service.IgnoresConditionsOfDeletions = true;
        Service.DeleteError = key => Service.GetContent(key) is null ? "NoSuchKey" : null;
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

        // The next writer takes the lease once it is gone.
        if (deletions is 1)
            Service.SetObject(LeaseObjectKey, anothers);

        await writer.DisposeAsync();
        GetContent(S3ChainObjects.LeaseKey).ShouldBe(anothers);
    }

    // --- A real service ---

    // What the service says of a key that is too long for it, in one name and as a whole. Inconclusive without a service.
    [TestMethod]
    [DataRow(1, 300)]
    [DataRow(6, 200)]
    [DataRow(1, 5000)]
    public async Task RealService_AKeyThatIsTooLong_IsUnsupported(int nameCount, int nameLength)
    {
        var service = await S3TestService.GetAsync();
        var config = new AmazonS3Config { MaxErrorRetry = 0 };
        service.Configure(config);
        using var client = new AmazonS3Client(service.Credentials, config);
        var store = new S3BackupStore(client, "real", service.BucketName, Host.Settings);
        string objectKey = "review/" + string.Join('/', Enumerable.Repeat(new string('a', nameLength), nameCount));

        try
        {
            await store.PutAsync(new S3Write(S3ChainUser.Anyone, objectKey), Content(1), Token);
            await store.DeleteAsync(S3ChainUser.Anyone, [objectKey], Token);
            TestContext.WriteLine("The service takes it.");
        }
        catch (BackupTargetException ex)
        {
            TestContext.WriteLine($"{ex.Kind}: {((AmazonServiceException)ex.InnerException!).StatusCode} {((AmazonServiceException)ex.InnerException).ErrorCode}");
            ex.Kind.ShouldBe(BackupTargetErrorKind.Unsupported);
        }
    }
}
