using System.Net;
using System.Net.Sockets;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The findings of the third look at the S3-style target. The comments say how the target was before they were dealt with.
[PrefixTestClass]
public sealed class S3BackupTargetReview3Tests : S3BackupTargetTestHarness
{
    // A service that refuses a put by its headers alone answers at once, does not read the content and closes the connection, as
    // every server on the HTTP library of Go does after half a second. A client that waits to be asked for the content (Expect: 100-continue) gets that answer.
    // Without it the client is still sending, finds its connection broken and never sees the answer. So wrong credentials were Unreachable, the content was sent
    // four times, and each request counted as one that may have been carried out.
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(5 * 1024 * 1024)]
    public async Task APutThatIsRefusedByItsHeaders_GetsTheAnswer(int length)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var service = RefuseAsync(listener, ended.Token);

        var config = new AmazonS3Config
        {
            ServiceURL = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}",
            ForcePathStyle = true,
            MaxErrorRetry = 0,
            MaxStaleConnectionRetries = 0,
            Timeout = Timeout.InfiniteTimeSpan,
            HttpClientFactory = new S3HttpClientFactory(),
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        };

        using var client = new AmazonS3Client(new BasicAWSCredentials("key", "secret"), config);
        var user = new CountingUser();
        var store = new S3BackupStore(client, "raw", "bucket", Host.Settings);

        var exception = await Should.ThrowAsync<BackupTargetException>(() => store.PutAsync(new S3Write(user, "object"), Content(new byte[length]), Token));
        await ended.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => service);

        (exception.Kind, user.Checks, user.Unanswered).ShouldBe((BackupTargetErrorKind.AccessDenied, 1, 0), exception.ToString());
    }

    // The same with a real service, whose own way of refusing it is what counts. Inconclusive if there is none (see S3TestService).
    [TestMethod]
    public async Task APutWithAWrongKey_IsRefusedByTheService_AfterOneRequest()
    {
        var service = await S3TestService.GetAsync();

        var config = new AmazonS3Config
        {
            MaxErrorRetry = 0,
            MaxStaleConnectionRetries = 0,
            Timeout = Timeout.InfiniteTimeSpan,
            HttpClientFactory = new S3HttpClientFactory(),
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        };

        service.Configure(config);
        string accessKey = (await service.Credentials.GetCredentialsAsync()).AccessKey;
        using var client = new AmazonS3Client(new BasicAWSCredentials(accessKey, "wrong"), config);
        var user = new CountingUser();
        var store = new S3BackupStore(client, "wrong key", service.BucketName, Host.Settings);

        var exception = await Should.ThrowAsync<BackupTargetException>(
            () => store.PutAsync(new S3Write(user, $"tests/{Guid.NewGuid():N}"), Content(RandomContent(5 * 1024 * 1024)), Token));

        TestContext.WriteLine(exception.ToString());
        (exception.Kind, user.Checks, user.Unanswered).ShouldBe((BackupTargetErrorKind.AccessDenied, 1, 0), exception.ToString());
    }

    // The look-up of chain.info is answered by something else at the address of the service, such as a load balancer while the service starts again: a 404,
    // with no content that could say what is missing. The listing that is asked for then reaches the service, and shows chain.info. Nobody looked at what it shows,
    // so the chain was said to be lost, and backups to the target would have stopped until somebody had looked at it.
    [TestMethod]
    public async Task AChainThatTheListingShows_IsNotLost()
    {
        await (await CreateChainAsync()).DisposeAsync();
        FailFirst(FakeS3Operation.Head, FakeS3Fault.Answer(404, string.Empty));

        try
        {
            await (await OpenAsync()).DisposeAsync();
        }
        catch (BackupTargetException ex)
        {
            ex.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
        }
    }

    // WaitAsync of the test host moved the clock by a second every 5 ms or so, whether or not a renewal was under way. Here each renewal needs 300 ms, as on a
    // machine that has other work, and the lease was lost in what the clock called 20 seconds. RunClockAsync stands still during a renewal.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TheClockOfTheTestHost_DoesNotOutrunARenewal(bool isThatOfTheHost)
    {
        await using var writer = await CreateChainAsync();
        string key = NewKey();
        FailFirst(FakeS3Operation.Put, new(FakeS3FaultKind.LostAfter), objectKey: Host.GetObjectKey(Chain, key));
        await writer.PutAsync(key, Content(1), Token);
        Service.Arrived = r => r.Key == LeaseObjectKey ? Task.Delay(300, Token) : Task.CompletedTask;

        var flush = writer.FlushAsync(Token).AsTask();
        await (isThatOfTheHost ? Host.WaitAsync(writer, flush) : RunClockAsync(writer, flush));
        writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
    }

    // A call that is waiting for the service does not wait for the clock. What is late would arrive too early if it moved then.
    [TestMethod]
    public async Task TheClockOfTheTestHost_StandsStill_WhileACallWaitsForTheService()
    {
        await using var writer = await CreateChainAsync();
        await WaitForRenewalAsync(writer);
        string key = NewKey();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Service.Arrived = r => r.Key == Host.GetObjectKey(Chain, key) ? answer.Task : Task.CompletedTask;
        long before = Host.Time.GetTimestamp();

        // It moves the clock before it returns, if it does.
        var wait = Host.WaitAsync(writer, writer.PutAsync(key, Content(1), Token).AsTask());
        Host.Time.GetTimestamp().ShouldBe(before);
        answer.SetResult();
        await wait;
        Host.Time.GetTimestamp().ShouldBe(before);
    }

    // Reads the headers of a request and nothing more, says that access is denied, and closes the connection half a second later.
    private static async Task RefuseAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        byte[] content = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>AccessDenied</Code><Message>Access denied.</Message></Error>"u8.ToArray();
        byte[] headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 403 Forbidden\r\nContent-Type: application/xml\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");

        while (true)
        {
            using var connection = await listener.AcceptSocketAsync(cancellationToken);
            var text = new StringBuilder();
            byte[] buffer = new byte[1024];

            while (!text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int read = await connection.ReceiveAsync(buffer, cancellationToken);

                if (read is 0)
                    break;

                text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            await connection.SendAsync((byte[])[.. headers, .. content], cancellationToken);
            connection.Shutdown(SocketShutdown.Send);
            await Task.Delay(500, cancellationToken);
        }
    }
}
