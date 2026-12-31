using System.Diagnostics;
using FulcrumFS.Backup;

namespace FulcrumFS;

// What the tests of the S3-style target share that bring about what only happens now and then with a real service (see FakeS3Service).
public abstract class S3BackupTargetTestHarness
{
    public required TestContext TestContext { get; set; }

    private protected CancellationToken Token => TestContext.CancellationToken;

    private protected FakeS3Service Service { get; } = new();

    private protected S3BackupTargetTestHost Host { get; private set; } = null!;

    private protected BackupChainAddress Chain { get; } = new(Guid.NewGuid(), Guid.NewGuid());

    private protected string LeaseObjectKey => Host.GetObjectKey(Chain, S3ChainObjects.LeaseKey);

    [TestInitialize]
    public void CreateHost() => Host = new S3BackupTargetTestHost(Service);

    [TestCleanup]
    public async Task DisposeHostAsync() => await Host.DisposeAsync();

    private protected static string NewKey() => $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/thumb.jpg";

    private protected static BackupContent Content(params byte[] content) => BackupContent.FromBytes(content);

    private protected static byte[] RandomContent(int length)
    {
        byte[] content = new byte[length];
        Random.Shared.NextBytes(content);

        return content;
    }

    private protected static async Task<BackupTargetException> ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> action)
    {
        var exception = await Should.ThrowAsync<BackupTargetException>(action);
        exception.Kind.ShouldBe(kind, exception.ToString());

        return exception;
    }

    private protected ValueTask<BackupChainWriter> OpenAsync(BackupChainOpenMode mode = BackupChainOpenMode.Existing)
    {
        return Host.GetTarget().OpenWriterAsync(Chain, mode, Token);
    }

    // A chain with its first commit made.
    private protected async Task<BackupChainWriter> CreateChainAsync()
    {
        var writer = await OpenAsync(BackupChainOpenMode.CreateIfMissing);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, Content(1), BackupCondition.MustNotExist, Token);

        return writer;
    }

    // Has the clock of the lease run until the task has ended. It stands still during each renewal of the writer's lease: how long one takes in real time
    // depends on the machine, and a clock that ran on would come to the end of a lease that is being renewed.
    private protected async Task RunClockAsync(BackupChainWriter writer, Task task)
    {
        var stopwatch = Stopwatch.StartNew();

        while (!task.IsCompleted)
        {
            stopwatch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout, "the task never ended, however far the clock ran");
            await AdvanceAsync(writer, TimeSpan.FromSeconds(1));
            await Task.Delay(1, Token);
        }

        await task;
    }

    // Has the clock of the lease run for a time, standing still during each renewal of the writer's lease. None is under way when it returns.
    private protected async Task RunClockAsync(BackupChainWriter writer, TimeSpan time)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < time; elapsed += TimeSpan.FromSeconds(1))
            await AdvanceAsync(writer, TimeSpan.FromSeconds(1));
    }

    private async Task AdvanceAsync(BackupChainWriter writer, TimeSpan time)
    {
        await WaitForRenewalAsync(writer);
        Host.Time.Advance(time);
        await WaitForRenewalAsync(writer);
    }

    // Returns once no renewal of the writer's lease is under way, and the time of the next one is set. One whose request hangs is until its time is over.
    private protected static async Task WaitForRenewalAsync(BackupChainWriter writer)
    {
        var s3Writer = writer.ShouldBeOfType<S3BackupChainWriter>();

        if (!s3Writer.IsLeaseRenewalAtRest)
            await RepoOwnerTestHarness.WaitUntilAsync(() => s3Writer.IsLeaseRenewalAtRest);
    }

    // Has the first requests of an operation fail, for one object or for any. The others go through.
    private protected void FailFirst(FakeS3Operation operation, FakeS3Fault fault, int times = 1, string? objectKey = null)
    {
        int count = 0;

        Service.Fault = r => r.Operation == operation && (objectKey is null || r.Key == objectKey) && Interlocked.Increment(ref count) <= times
            ? fault
            : null;
    }

    private protected FakeS3Request[] GetRequests(FakeS3Operation operation, string key)
    {
        string objectKey = Host.GetObjectKey(Chain, key);
        return [.. Service.Requests.Where(r => r.Operation == operation && r.Key == objectKey)];
    }

    private protected byte[]? GetContent(string key) => Service.GetContent(Host.GetObjectKey(Chain, key));

    private protected async Task<byte[]> ReadAsync(BackupChainReader reader, string key, long offset = 0)
    {
        await using var stream = await reader.OpenReadAsync(key, offset, Token);
        var content = new MemoryStream();
        await stream.Content.CopyToAsync(content, Token);

        return content.ToArray();
    }

    private protected async Task<string[]> ListAsync(BackupChainReader reader, string prefix)
    {
        var keys = new List<string>();

        await foreach (var info in reader.ListAsync(prefix, Token))
            keys.Add(info.Key);

        return [.. keys];
    }

    // For the requests that the store makes by itself, with no lease: how often it was asked whether it may send one, and how many got no answer.
    private protected sealed class CountingUser : S3ChainUser
    {
        public int Checks { get; private set; }

        public int Unanswered { get; private set; }

        public override void ThrowIfNotUsable() => Checks++;

        public override void NoteUnansweredWrite() => Unanswered++;
    }
}
