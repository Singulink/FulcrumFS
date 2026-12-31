using System.Diagnostics;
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
    private readonly FakeS3Service? _service;
    private readonly List<BackupChainAddress> _interruptedChains = [];

    public S3BackupTargetTestHost(FakeS3Service service)
        : this(FakeS3Service.BucketName, new BasicAWSCredentials("key", "secret"), service.Configure, service)
    {
    }

    public S3BackupTargetTestHost(S3TestService service) : this(service.BucketName, service.Credentials, service.Configure, null)
    {
    }

    private S3BackupTargetTestHost(string bucketName, AWSCredentials credentials, Action<AmazonS3Config> configure, FakeS3Service? fakeService)
    {
        _bucketName = bucketName;
        _credentials = credentials;
        _configure = configure;
        _service = fakeService;

        Settings = new S3BackupSettings
        {
            // The least that the services take.
            PartLength = 5 * 1024 * 1024,
            PageLength = 10,
            WriteInterval = TimeSpan.Zero,
            RetryDelay = IsRealService ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMilliseconds(1),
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

    public override TimeSpan LeasePeriod => S3Lease.Period;

    public override bool CanInterrupt => true;

    public override bool CanTakeLeaseAway => true;

    private bool IsRealService => _service is null;

    public string GetObjectKey(BackupChainAddress chain, string key) => $"{_keyPrefix}{chain}/{key}";

    // Another object each time, as a provider can do it.
    public override BackupTarget GetTarget() => new S3BackupTarget(_bucketName, _keyPrefix, _credentials, _configure, Settings);

    public override string? GetObstacle(BackupTargetTestAbility ability)
    {
        return ability switch
        {
            BackupTargetTestAbility.MoveTheClockOfTheLease => null,
            BackupTargetTestAbility.RemoveTarget when IsRealService => "SeaweedFS makes a bucket that is missing as soon as something is put to it",
            BackupTargetTestAbility.Fail when !IsRealService => "its flush sends nothing that could fail",
            _ when IsRealService => "a real service does not fail when it is told to",
            _ => null,
        };
    }

    public override async ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        await writer.ShouldBeOfType<S3BackupChainWriter>().InterruptAsync();
        _interruptedChains.Add(chain);
    }

    public override async ValueTask WaitForAbandonedLeaseAsync(CancellationToken cancellationToken)
    {
        if (IsRealService)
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

        var stopwatch = Stopwatch.StartNew();

        while (!writer.LeaseLost.IsCancellationRequested)
        {
            stopwatch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout, "the writer never found that its lease is another's");
            Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }
    }

    public override void Advance(TimeSpan time) => Time.Advance(time);

    // A flush sends nothing.
    public override bool CanFail(BackupTargetTestCall call, BackupTargetErrorKind kind)
    {
        return !IsRealService && call is not BackupTargetTestCall.Flush && GetError(kind) is not null &&
            (kind is not BackupTargetErrorKind.Mismatch || call is BackupTargetTestCall.Put or BackupTargetTestCall.Commit);
    }

    public override IDisposable Fail(BackupChainAddress chain, BackupTargetTestCall call, string key, BackupTargetErrorKind kind)
    {
        return Start(chain, call, key, GetError(kind)!);
    }

    public override IDisposable FailDeletionOfKey(BackupChainAddress chain, string key)
    {
        string objectKey = GetObjectKey(chain, key);
        _service!.DeleteError = k => k == objectKey ? "AccessDenied" : null;

        return new BackupTargetTestScope(() => _service.DeleteError = null);
    }

    // The first page of a listing is given, and the others are not.
    public override IDisposable FailLooks(BackupChainAddress chain, string key)
    {
        string objectKey = GetObjectKey(chain, key);

        _service!.Fault = r => IsToFail(r) ? FakeS3Fault.Answer(503, "SlowDown") : null;
        return new BackupTargetTestScope(() => _service.Fault = null);

        bool IsToFail(FakeS3Request request)
        {
            return request.Operation is FakeS3Operation.List
                ? request.Query.ContainsKey("continuation-token")
                : request.Operation is FakeS3Operation.Head && request.Key == objectKey;
        }
    }

    // Each chain that the service names is looked at by itself.
    public override IDisposable FailListingOfChains(BackupChainAddress chain)
    {
        string objectKey = GetObjectKey(chain, BackupChainLayout.ChainInfoFileKey);
        _service!.Fault = r => r.Operation is FakeS3Operation.Head && r.Key == objectKey ? FakeS3Fault.Answer(503, "SlowDown") : null;

        return new BackupTargetTestScope(() => _service.Fault = null);
    }

    public override IDisposable LoseAnswer(BackupChainAddress chain, BackupTargetTestCall call, string? key, BackupTargetTestOutcome outcome)
    {
        return Start(chain, call, key!, new(outcome switch
        {
            BackupTargetTestOutcome.NotCarriedOut => FakeS3FaultKind.LostBefore,
            BackupTargetTestOutcome.CarriedOut => FakeS3FaultKind.LostAfter,
            _ => FakeS3FaultKind.Late,
        }));
    }

    public override void DeliverLateRequests() => _service!.CarryOutLateRequests();

    // The clock moves, and what is late arrives, only while the call waits for the clock. So what is late arrives after a call that waits for nothing, and the
    // clock stands still during a renewal of the lease, however long that takes in real time.
    public override async Task WaitAsync(BackupChainWriter writer, Task call)
    {
        var s3Writer = writer.ShouldBeOfType<S3BackupChainWriter>();
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => call.IsCompleted || IsWaitingForTheClock());

            if (call.IsCompleted)
                break;

            stopwatch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout, "the call never ended, however far the clock ran");
            _service?.CarryOutLateRequests();
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        await call;

        // One timer is that of the next renewal, and nothing else of the target but such a call sets another while none is under way.
        bool IsWaitingForTheClock() => s3Writer.IsLeaseRenewalAtRest && Time.ManualTimersSet > 1;
    }

    public override Task HoldAnswer(BackupChainAddress chain, BackupTargetTestCall call, string key)
    {
        var fault = new FakeS3Fault(FakeS3FaultKind.HangsAfter);
        Start(chain, call, key, fault);

        return fault.CarriedOut.Task.ContinueWith(_ => _service!.Fault = null, TaskScheduler.Default);
    }

    public override async ValueTask<BackupObjectStream> OpenBreakingAsync(
        BackupChainAddress chain, BackupChainReader reader, string key, CancellationToken cancellationToken)
    {
        using (Start(chain, BackupTargetTestCall.Read, key, new(FakeS3FaultKind.Truncated)))
            return await reader.OpenReadAsync(key, 0, cancellationToken);
    }

    public override async Task<bool> InterruptRemovalAsync(
        BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        return await RemoveAsync(chain, writer, steps, () => InterruptAsync(chain, writer), cancellationToken) switch
        {
            null => false,
            ObjectDisposedException => true,
            var ex => throw new InvalidOperationException("The removal failed in another way than by the end of its writer.", ex),
        };
    }

    public override Task<Exception?> RemoveAndLoseLeaseAsync(
        BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        return RemoveAsync(chain, writer, steps, () => TakeLeaseAwayAsync(chain, writer), cancellationToken);
    }

    // Removes a chain and has something happen after a number of steps. Returns what the removal has thrown then, or null if it had come to its end before. A step
    // is a request that deletes, and the one at which it happens hangs. Once only the object of the lease is left the chain is gone, so a removal whose lease is
    // lost then may say that it is done.
    private async Task<Exception?> RemoveAsync(
        BackupChainAddress chain, BackupChainWriter writer, int steps, Func<ValueTask> happen, CancellationToken cancellationToken)
    {
        int count = 0;
        var isReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _service!.Fault = r =>
        {
            if (r.Operation is not FakeS3Operation.Delete || count++ != steps)
                return null;

            isReached.SetResult();
            return new(FakeS3FaultKind.Hangs);
        };

        var removal = writer.DeleteChainAsync(cancellationToken).AsTask();
        await Task.WhenAny(removal, isReached.Task);

        if (!isReached.Task.IsCompleted)
        {
            await removal;
            return null;
        }

        string leaseObjectKey = GetObjectKey(chain, S3ChainObjects.LeaseKey);
        bool isGone = !_service.Keys.Any(k => k != leaseObjectKey && k.StartsWith(GetObjectKey(chain, string.Empty), StringComparison.Ordinal));
        await happen();

        try
        {
            // One that goes on in spite of it comes to its end or waits for the request for ever.
            await removal.WaitAsync(RepoOwnerTestHarness.Timeout, cancellationToken);
            return isGone ? null : throw new InvalidOperationException("The removal went on although its writer could not.");
        }
        catch (Exception ex) when (ex is BackupTargetException or ObjectDisposedException)
        {
            return ex;
        }
        finally
        {
            _service.Fault = null;
        }
    }

    // A step is a request that changes something, which gets no answer when it is the one at which the writer ends.
    public override async Task<bool> InterruptAtStepAsync(BackupChainAddress chain, BackupChainWriter writer, int step, Func<Task> calls)
    {
        Task? interruption = null;

        _service!.Fault = r =>
        {
            if (interruption is null && (!IsChange(r) || step-- > 0))
                return null;

            interruption ??= InterruptAsync(chain, writer).AsTask();
            return new(FakeS3FaultKind.LostBefore);
        };

        try
        {
            await calls();
        }
        catch (ObjectDisposedException) when (interruption is not null)
        {
        }
        finally
        {
            _service.Fault = null;
        }

        if (interruption is null)
            return false;

        await interruption;
        return true;

        // The renewal of the lease apart.
        static bool IsChange(FakeS3Request request)
        {
            return request.Operation is not (FakeS3Operation.Get or FakeS3Operation.Head or FakeS3Operation.List) &&
                !request.Key.EndsWith('/' + S3ChainObjects.LeaseKey, StringComparison.Ordinal);
        }
    }

    public override void RemoveTarget() => _service!.Fault = _ => FakeS3Fault.Answer(404, "NoSuchBucket");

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

    private static FakeS3Fault? GetError(BackupTargetErrorKind kind)
    {
        return kind switch
        {
            BackupTargetErrorKind.Unreachable => FakeS3Fault.Answer(503, "SlowDown"),
            BackupTargetErrorKind.OutOfSpace => FakeS3Fault.Answer(507, "InsufficientStorage"),
            BackupTargetErrorKind.AccessDenied => FakeS3Fault.Answer(403, "AccessDenied"),
            BackupTargetErrorKind.Refused => FakeS3Fault.Answer(403, "ObjectLocked"),
            BackupTargetErrorKind.Mismatch => FakeS3Fault.Answer(400, "BadDigest"),
            BackupTargetErrorKind.Unsupported => FakeS3Fault.Answer(501, "NotImplemented"),
            _ => null,
        };
    }

    // Has every request of a call for a key end like that.
    private BackupTargetTestScope Start(BackupChainAddress chain, BackupTargetTestCall call, string key, FakeS3Fault fault)
    {
        string objectKey = GetObjectKey(chain, key);

        _service!.Fault = r => IsOfTheCall(r) ? fault : null;

        return new(() => _service.Fault = null);

        bool IsOfTheCall(FakeS3Request request)
        {
            return call switch
            {
                BackupTargetTestCall.Read => request.Operation is FakeS3Operation.Get && request.Key == objectKey,
                BackupTargetTestCall.Delete => request.Operation is FakeS3Operation.Delete && request.KeysToDelete.Contains(objectKey),
                _ => request.Operation is FakeS3Operation.Put && request.Key == objectKey,
            };
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (IsRealService)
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
