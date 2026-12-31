using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FulcrumFS.Backup;

namespace FulcrumFS;

// A place of its own for one test in a bucket of an S3-style service, which FakeS3Service or a real one gives. The lease goes by a clock that the host moves, so
// that no test waits for a minute, and nothing else does. The writes to one key are not paced, which has a test of its own.
internal sealed class S3BackupTargetTestHost : BackupTargetTestHost
{
    // How long to give a real service to come to the end of what a writer had sent when it was interrupted, since the time that the target allows for it is
    // measured by the clock that the host moves.
    private static readonly TimeSpan _interruptedRequestTime = TimeSpan.FromMilliseconds(500);

    private readonly string _bucketName;
    private readonly string _keyPrefix = $"tests/{Guid.NewGuid():N}/";
    private readonly AWSCredentials _credentials;
    private readonly Action<AmazonS3Config> _configure;
    private readonly bool _isRealService;
    private readonly List<BackupChainAddress> _interruptedChains = [];

    public S3BackupTargetTestHost(FakeS3Service service)
        : this(FakeS3Service.BucketName, new BasicAWSCredentials("key", "secret"), service.Configure, isRealService: false)
    {
    }

    public S3BackupTargetTestHost(S3TestService service) : this(service.BucketName, service.Credentials, service.Configure, isRealService: true)
    {
    }

    private S3BackupTargetTestHost(string bucketName, AWSCredentials credentials, Action<AmazonS3Config> configure, bool isRealService)
    {
        _bucketName = bucketName;
        _credentials = credentials;
        _configure = configure;
        _isRealService = isRealService;

        Settings = new S3BackupSettings
        {
            // The least that the services take.
            PartLength = isRealService ? 5 * 1024 * 1024 : 64 * 1024,
            PageLength = 10,
            WriteInterval = TimeSpan.Zero,
            RetryDelay = isRealService ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMilliseconds(1),
            TimeProvider = Time.ManualTimers,
        };

        var config = new AmazonS3Config();
        configure(config);
        Client = new AmazonS3Client(credentials, config);
    }

    public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));

    public S3BackupSettings Settings { get; set; }

    // A client of the test's own, for what goes past the target.
    public AmazonS3Client Client { get; }

    public override int PartLength => Settings.PartLength;

    public override int PageLength => Settings.PageLength;

    public override bool CanInterrupt => true;

    public override bool CanTakeLeaseAway => true;

    public string GetObjectKey(BackupChainAddress chain, string key) => $"{_keyPrefix}{chain}/{key}";

    // Another object each time, as a provider can do it.
    public override BackupTarget GetTarget() => new S3BackupTarget(_bucketName, _keyPrefix, _credentials, _configure, Settings);

    public override async ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        await writer.ShouldBeOfType<S3BackupChainWriter>().InterruptAsync();
        _interruptedChains.Add(chain);
    }

    public override async ValueTask WaitForAbandonedLeaseAsync(CancellationToken cancellationToken)
    {
        if (_isRealService)
            await Task.Delay(_interruptedRequestTime, cancellationToken);

        // Whoever wants the lease has to see it first, and finds it unchanged a period later.
        foreach (var chain in _interruptedChains)
        {
            try
            {
                await (await GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, cancellationToken)).DisposeAsync();
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld or BackupTargetErrorKind.NotFound)
            {
            }
        }

        _interruptedChains.Clear();
        Time.Advance(S3Lease.Period);
    }

    public override async ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        // As another writer that has taken the lease over and given it up again.
        await PutObjectAsync(GetObjectKey(chain, S3ChainObjects.LeaseKey), new S3LeaseContent(Guid.NewGuid(), IsGivenUp: true).GetBytes());

        while (!writer.LeaseLost.IsCancellationRequested)
        {
            Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }
    }

    public async Task PutObjectAsync(string objectKey, byte[] content)
    {
        await Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = objectKey,
            InputStream = new MemoryStream(content),
            UseChunkEncoding = false,
            ChecksumAlgorithm = ChecksumAlgorithm.CRC32C,
        });
    }

    // The keys of the uploads that were neither completed nor aborted.
    public async Task<string[]> ListUploadsAsync()
    {
        var response = await Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = _bucketName, Prefix = _keyPrefix });
        return [.. (response.MultipartUploads ?? []).Select(u => u.Key)];
    }

    public override async ValueTask DisposeAsync()
    {
        if (_isRealService)
        {
            while (true)
            {
                var page = await Client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucketName, Prefix = _keyPrefix });

                if (page.S3Objects is not { Count: > 0 } objects)
                    break;

                await Client.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = _bucketName, Objects = [.. objects.Select(o => new KeyVersion { Key = o.Key })] });
            }
        }

        Client.Dispose();
    }
}
