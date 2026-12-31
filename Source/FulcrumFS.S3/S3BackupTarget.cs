using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;

namespace FulcrumFS;

/// <summary>
/// Keeps the backup chains of repositories in a bucket of an S3-style object storage service, such as AWS S3, Cloudflare R2 or SeaweedFS.
/// </summary>
/// <remarks>
/// <para>
/// <b>The service must have conditional writes that are atomic,</b> with <c>If-None-Match</c> and <c>If-Match</c>, for a whole object and for the completion of
/// a multipart upload, and its listings must show whatever was put before they began. The first is tested when a backup chain is started, and a service that
/// ignores the conditions is refused with <see cref="BackupTargetErrorKind.Unsupported"/>. The test finds conditional writes that are missing. It does not show
/// that those of a service that has them are atomic.</para>
/// <para>
/// <b>An object must be durable once its put was answered,</b> which the target relies on and cannot test: the repository destroys a deleted file once its
/// backup is there. AWS S3 and Cloudflare R2 document that it is. SeaweedFS writes to its disks later unless it is told to do so at once, with the option
/// <c>-fsync</c> of its command <c>fs.configure</c> for the path of the bucket.</para>
/// <para>
/// <b>The bucket has to be there,</b> and the credentials need the rights to list it and its uploads, to read, put and delete its objects, and to abort uploads.
/// Without the right to list the bucket AWS S3 answers that access is denied where an object is missing. Uploads that are interrupted by the end of the process
/// leave parts behind until the next writer takes the chain over, so a lifecycle rule of the bucket should remove those that nobody comes back to.</para>
/// </remarks>
public sealed class S3BackupTarget : BackupTarget
{
    private readonly S3BackupStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="S3BackupTarget"/> class. Nothing is sent to the service.
    /// </summary>
    /// <param name="bucketName">The name of the bucket.</param>
    /// <param name="keyPrefix">What the keys of all objects of the target begin with, such as <c>backups/fulcrumfs</c>, or <see langword="null"/> for the root
    /// of the bucket. A <c>/</c> is added after it. Targets with different prefixes can share a bucket.</param>
    /// <param name="credentials">The credentials, or <see langword="null"/> to have the client find them as it does by default: in the environment, the shared
    /// credentials file or the role of the machine.</param>
    /// <param name="configure">Sets up the client: <see cref="ClientConfig.RegionEndpoint"/> for AWS S3, and <see cref="ClientConfig.ServiceURL"/> for any
    /// other service, usually with <see cref="AmazonS3Config.ForcePathStyle"/>. The retries, the timeout of a request and the options for checksums are the
    /// target's own, and are set after the call. The target also has an <see cref="ClientConfig.HttpClientFactory"/> of its own, which closes connections
    /// abortively, so that a request that was given up is not delivered later. If you set another one, its connections should do the same, with
    /// <see cref="System.Net.Sockets.Socket.LingerState"/> set to a time of zero.</param>
    /// <exception cref="ArgumentException"><paramref name="bucketName"/> is empty, or <paramref name="keyPrefix"/> begins with a <c>/</c> or has a segment that
    /// is empty, <c>.</c> or <c>..</c>.</exception>
    /// <exception cref="AmazonClientException">The client cannot be created with the configuration, such as one that has neither a region nor a URL.
    /// </exception>
    public S3BackupTarget(string bucketName, string? keyPrefix, AWSCredentials? credentials, Action<AmazonS3Config> configure)
        : this(bucketName, keyPrefix, credentials, configure, S3BackupSettings.Default)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="S3BackupTarget"/> class with settings of its own, for the tests.
    /// </summary>
    internal S3BackupTarget(
        string bucketName, string? keyPrefix, AWSCredentials? credentials, Action<AmazonS3Config> configure, S3BackupSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);

        BucketName = bucketName;
        KeyPrefix = NormalizeKeyPrefix(keyPrefix);

        var config = new AmazonS3Config();
        configure(config);

        // The target repeats requests by itself (see S3BackupStore), and gives each the time that its content needs.
        config.MaxErrorRetry = 0;
        config.MaxStaleConnectionRetries = 0;
        config.Timeout = Timeout.InfiniteTimeSpan;
        config.HttpClientFactory ??= new S3HttpClientFactory();

        // The target gives the checksums that it wants. Those that the client adds by default can break services that are only compatible.
        config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
        config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;

        var client = credentials is null ? new AmazonS3Client(config) : new AmazonS3Client(credentials, config);
        _store = new S3BackupStore(client, config.ServiceURL ?? config.RegionEndpoint?.SystemName ?? string.Empty, bucketName, settings);
    }

    /// <summary>
    /// Gets the name of the bucket.
    /// </summary>
    public string BucketName { get; }

    /// <summary>
    /// Gets what the keys of all objects of the target begin with: an empty text, or one that ends with a <c>/</c>.
    /// </summary>
    public string KeyPrefix { get; }

    /// <inheritdoc/>
    internal override bool TrimsItself => false;

    /// <inheritdoc/>
    internal override async IAsyncEnumerable<BackupChainAddress> ListChainsAsync(
        Guid? repositoryId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (repositoryId is { } onlyId)
        {
            await foreach (var chain in ListChainsOfAsync(onlyId, cancellationToken).ConfigureAwait(false))
                yield return chain;

            yield break;
        }

        await foreach (var id in ListIdsAsync(KeyPrefix, cancellationToken).ConfigureAwait(false))
        {
            await foreach (var chain in ListChainsOfAsync(id, cancellationToken).ConfigureAwait(false))
                yield return chain;
        }
    }

    /// <inheritdoc/>
    internal override ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(new S3BackupChainReader(_store, GetChainPrefix(chain)));
    }

    /// <inheritdoc/>
    internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        string prefix = GetChainPrefix(chain);

        // Before the lease is taken, which would leave an object where there is no chain.
        if (mode is BackupChainOpenMode.Existing && !await IsThereAsync(chain, cancellationToken).ConfigureAwait(false))
            throw CreateNotFoundException();

        var lease = await S3Lease.TakeAsync(_store, prefix + S3ChainObjects.LeaseKey, chain, cancellationToken).ConfigureAwait(false);

        try
        {
            if (!await IsThereAsync(chain, cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    // The chain was removed meanwhile.
                    if (mode is BackupChainOpenMode.Existing)
                        throw CreateNotFoundException();

                    await lease.TestConditionsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound or BackupTargetErrorKind.Unsupported)
                {
                    // Nothing is left where no chain is.
                    await lease.RemoveAsync(S3ChainUser.Anyone, cancellationToken).ConfigureAwait(false);
                    throw;
                }
            }

            return new S3BackupChainWriter(_store, prefix, lease);
        }
        catch
        {
            await lease.GiveUpAsync(canRequestsBeInFlight: false).ConfigureAwait(false);
            throw;
        }

        BackupTargetException CreateNotFoundException() => new(BackupTargetErrorKind.NotFound, $"There is no chain '{chain}' in the bucket '{BucketName}'.");
    }

    private static string NormalizeKeyPrefix(string? keyPrefix)
    {
        if (string.IsNullOrEmpty(keyPrefix))
            return string.Empty;

        string path = keyPrefix.EndsWith('/') ? keyPrefix[..^1] : keyPrefix;

        if (path.Split('/').Any(s => s is "" or "." or ".."))
            throw new ArgumentException($"'{keyPrefix}' has an empty segment or one that is not a name.", nameof(keyPrefix));

        return path + "/";
    }

    private string GetChainPrefix(BackupChainAddress chain) => $"{KeyPrefix}{chain}/";

    private async Task<bool> IsThereAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        string objectKey = GetChainPrefix(chain) + BackupChainLayout.ChainInfoFileKey;
        return await _store.TryGetHeadAsync(S3ChainUser.Anyone, objectKey, cancellationToken).ConfigureAwait(false) is not null;
    }

    private async IAsyncEnumerable<BackupChainAddress> ListChainsOfAsync(Guid repositoryId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var chainId in ListIdsAsync($"{KeyPrefix}{repositoryId:D}/", cancellationToken).ConfigureAwait(false))
        {
            var chain = new BackupChainAddress(repositoryId, chainId);

            if (await MayBeThereAsync(chain, cancellationToken).ConfigureAwait(false))
                yield return chain;
        }
    }

    // A chain that cannot be looked at does not end the listing of the others: whoever reads it finds out what is wrong.
    private async Task<bool> MayBeThereAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        try
        {
            return await IsThereAsync(chain, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException)
        {
            return true;
        }
    }

    // The IDs that come after a prefix, each followed by a separator.
    private async IAsyncEnumerable<Guid> ListIdsAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? continuationToken = null;

        do
        {
            var page = await _store.ListPageAsync(S3ChainUser.Anyone, prefix, "/", continuationToken, cancellationToken).ConfigureAwait(false);

            foreach (string commonPrefix in page.CommonPrefixes)
            {
                if (BackupChainLayout.TryParseDirectoryName(commonPrefix.AsSpan(prefix.Length).TrimEnd('/'), out var id))
                    yield return id;
            }

            continuationToken = page.ContinuationToken;
        }
        while (continuationToken is not null);
    }
}
