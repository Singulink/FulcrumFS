using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Amazon.Runtime;

namespace FulcrumFS.Backup;

/// <summary>
/// Makes the HTTP client of a backup target as the S3 client makes its own, except that its connections are closed abortively (the plan's 10.11 and section 19,
/// item 35).
/// </summary>
/// <remarks>
/// A request that is given up has its connection closed. With an orderly close the system goes on delivering what was written to it, for minutes if the network
/// is away, so a put could arrive long after its writer has stopped to count with it. An abortive close throws away what has not arrived. It says nothing of a
/// request that has arrived as a whole, which the service can still carry out.
/// </remarks>
internal sealed class S3HttpClientFactory : HttpClientFactory
{
    // The variable that the client goes by for the clients that it makes itself.
    private const string CertificatesVariableName = "AWS_CA_BUNDLE";

    /// <inheritdoc/>
    public override HttpClient CreateHttpClient(IClientConfig clientConfig)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (context, cancellationToken) => ConnectAsync(context.DnsEndPoint, cancellationToken),
            AllowAutoRedirect = clientConfig.AllowAutoRedirect,
            AutomaticDecompression = DecompressionMethods.None,
        };

        if (clientConfig.ConnectTimeout is { } connectTimeout)
            handler.ConnectTimeout = connectTimeout;

        if (clientConfig.MaxConnectionsPerServer is { } maxConnections)
            handler.MaxConnectionsPerServer = maxConnections;

        if (clientConfig.GetWebProxy() is { } proxy)
        {
            handler.Proxy = proxy;

            if (clientConfig.ProxyCredentials is { } proxyCredentials)
                proxy.Credentials = proxyCredentials;
        }

        if (GetCertificatesPath() is { } certificatesPath)
            handler.SslOptions.CertificateChainPolicy = CreateChainPolicy(certificatesPath);

        return new HttpClient(handler) { Timeout = clientConfig.Timeout ?? Timeout.InfiniteTimeSpan };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The targets of a process share their connections, since a provider can hand out another target object each time. With a proxy each has its own, as with the
    /// client's own factory.
    /// </remarks>
    public override string? GetConfigUniqueString(IClientConfig clientConfig)
    {
        if (clientConfig.GetWebProxy() is not null || clientConfig.ProxyCredentials is not null)
            return null;

        return string.Join(
            '\n', nameof(FulcrumFS), clientConfig.AllowAutoRedirect, clientConfig.HttpClientCacheSize, clientConfig.Timeout, clientConfig.ConnectTimeout,
            clientConfig.MaxConnectionsPerServer, GetCertificatesPath());
    }

    /// <summary>
    /// Opens a connection that is closed abortively when its stream is disposed.
    /// </summary>
    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint endPoint, CancellationToken cancellationToken)
    {
        // The second makes the close an abortive one, also that by the system when the process ends.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, LingerState = new LingerOption(enable: true, seconds: 0) };

        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
            return new AbortiveStream(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string? GetCertificatesPath()
    {
        return Environment.GetEnvironmentVariable(CertificatesVariableName) is { } path && !string.IsNullOrWhiteSpace(path) ? path : null;
    }

    // Only the certificates of the file are trusted.
    private static X509ChainPolicy CreateChainPolicy(string certificatesPath)
    {
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };

        try
        {
            policy.CustomTrustStore.ImportFromPemFile(certificatesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new AmazonClientException($"The certificates in '{certificatesPath}', which {CertificatesVariableName} names, cannot be read.", ex);
        }

        return policy;
    }

    // The stream itself would shut its socket down before it closes it, which begins an orderly close.
    private sealed class AbortiveStream(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Socket.Dispose();

            base.Dispose(disposing);
        }
    }
}
