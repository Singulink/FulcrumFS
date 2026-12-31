using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The connections of the S3-style target, on real sockets of this machine.
[PrefixTestClass]
public sealed class S3BackupTargetConnectionTests
{
    private static readonly BasicAWSCredentials _credentials = new("key", "secret");

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // After an orderly close the system goes on delivering what was sent before it, for minutes if the network is away. An abortive one throws it away, and what
    // shows it to the other end is that the connection is reset and does not come to its end.
    [TestMethod]
    public async Task AConnection_IsClosedAbortively()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var stream = await S3HttpClientFactory.ConnectAsync(new DnsEndPoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port), Token);
        using var connection = await listener.AcceptSocketAsync(Token);

        // Nothing is under way on it, since Windows resets a connection that is closed while something is.
        await stream.DisposeAsync();
        await ShouldBeResetAsync(connection);
    }

    [TestMethod]
    public async Task ARequestThatIsGivenUp_HasItsConnectionReset()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var target = new S3BackupTarget("bucket", null, _credentials, config => Configure(config, listener));
        await using var reader = await target.OpenReaderAsync(new(Guid.NewGuid(), Guid.NewGuid()), Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var reading = reader.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, cancellation.Token).AsTask();

        // The whole request has arrived, and gets no answer.
        using var connection = await listener.AcceptSocketAsync(Token);
        byte[] buffer = new byte[64 * 1024];
        int length = 0;

        while (!Encoding.ASCII.GetString(buffer, 0, length).EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int read = await connection.ReceiveAsync(buffer.AsMemory(length), Token);
            read.ShouldBeGreaterThan(0);
            length += read;
        }

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => reading);

        await ShouldBeResetAsync(connection);
    }

    // Nothing was sent, so nothing of it can arrive later.
    [TestMethod]
    public async Task AConnectionThatIsRefused_LeavesNothingInFlight()
    {
        var config = new AmazonS3Config();

        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            Configure(config, listener);
        }

        config.MaxErrorRetry = 0;
        config.HttpClientFactory = new S3HttpClientFactory();
        using var client = new AmazonS3Client(_credentials, config);

        var exception = await Should.ThrowAsync<HttpRequestException>(() => client.GetObjectMetadataAsync("bucket", "key", Token));
        S3Failure.TryMap(exception, out var failure).ShouldBeTrue();
        failure.ShouldBe(new S3Failure(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: true));
    }

    // The client of the SDK trusts the certificates of a file that is named in the environment, but does not see to it for a client that it has not made itself.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [DoNotParallelize] // The environment is that of the process.
    public async Task TheCertificatesOfTheEnvironment_AreTrusted(bool isNamed)
    {
        const string VariableName = "AWS_CA_BUNDLE";

        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        certificateRequest.CertificateExtensions.Add(names.Build());
        using var created = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = new AmazonS3Config { MaxErrorRetry = 0, HttpClientFactory = new S3HttpClientFactory() };
        Configure(config, listener);
        config.ServiceURL = config.ServiceURL.Replace("http://127.0.0.1", "https://localhost", StringComparison.Ordinal);

        string path = Path.GetTempFileName();
        string? previous = Environment.GetEnvironmentVariable(VariableName);

        try
        {
            await File.WriteAllTextAsync(path, certificate.ExportCertificatePem(), Token);
            Environment.SetEnvironmentVariable(VariableName, isNamed ? path : null);
            using var client = new AmazonS3Client(_credentials, config);
            var request = client.GetObjectMetadataAsync("bucket", "key", Token);

            using var connection = await listener.AcceptTcpClientAsync(Token);
            await using var stream = new SslStream(connection.GetStream());

            if (isNamed)
            {
                await stream.AuthenticateAsServerAsync(certificate);
                (await stream.ReadAsync(new byte[1], Token)).ShouldBe(1);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nETag: \"1\"\r\n\r\n"u8.ToArray(), Token);
                (await request).ETag.ShouldBe("\"1\"");
            }
            else
            {
                // The request was not sent, so nothing of it can arrive later.
                await Task.WhenAny(stream.AuthenticateAsServerAsync(certificate));
                S3Failure.TryMap(await Should.ThrowAsync<HttpRequestException>(() => request), out var failure).ShouldBeTrue();
                failure.ShouldBe(new S3Failure(BackupTargetErrorKind.Unreachable, CanRepeat: true, IsOver: true));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(VariableName, previous);
            File.Delete(path);
        }
    }

    private async Task ShouldBeResetAsync(Socket connection)
    {
        (await Should.ThrowAsync<SocketException>(async () => await connection.ReceiveAsync(new byte[1].AsMemory(), Token)))
            .SocketErrorCode.ShouldBe(SocketError.ConnectionReset);
    }

    // Whether something of a request can have arrived is what the kind of the failure says.
    [TestMethod]
    [DataRow(HttpRequestError.NameResolutionError, true)]
    [DataRow(HttpRequestError.ConnectionError, true)]
    [DataRow(HttpRequestError.SecureConnectionError, true)]
    [DataRow(HttpRequestError.ProxyTunnelError, true)]
    [DataRow(HttpRequestError.ResponseEnded, false)]
    [DataRow(HttpRequestError.InvalidResponse, false)]
    [DataRow(HttpRequestError.Unknown, false)]
    public void AFailureBeforeThereWasAConnection_LeavesNothingInFlight(HttpRequestError error, bool isOver)
    {
        S3Failure.TryMap(new HttpRequestException(error), out var failure).ShouldBeTrue();
        failure.ShouldBe(new S3Failure(BackupTargetErrorKind.Unreachable, CanRepeat: true, isOver));
    }

    // As the client does it for a handler of its own. Content that comes compressed is that of the object, and is not unpacked.
    [TestMethod]
    public async Task TheProxyOfTheConfiguration_IsUsed_AndContentIsLeftAsItComes()
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var config = new AmazonS3Config { MaxErrorRetry = 0, HttpClientFactory = new S3HttpClientFactory() };
        config.SetWebProxy(new WebProxy("127.0.0.1", ((IPEndPoint)proxy.LocalEndpoint).Port));
        using var client = new S3HttpClientFactory().CreateHttpClient(config);
        var request = client.GetAsync("http://s3.test/bucket/key", Token);

        // Without the proxy nobody would ever come.
        using var connection = await proxy.AcceptTcpClientAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token);
        byte[] buffer = new byte[64 * 1024];
        int length = await connection.GetStream().ReadAsync(buffer, Token);
        Encoding.ASCII.GetString(buffer, 0, length).ShouldStartWith("GET http://s3.test/bucket/key ");
        await connection.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: 3\r\n\r\nabc"u8.ToArray(), Token);

        (await (await request).Content.ReadAsByteArrayAsync(Token)).ShouldBe("abc"u8.ToArray());
    }

    private static void Configure(AmazonS3Config config, TcpListener listener)
    {
        config.ServiceURL = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        config.ForcePathStyle = true;
    }
}
