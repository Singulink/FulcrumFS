using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// Points of the contract of a backup target (the plan's 10.1) for which one kind of target needs a way of its own to bring them about. The review of slice T1a
// found three that are not kept, whose tests are ignored until they are mended (take the attribute away with the fix):
//
// - FileSystemLease_ThatIsLost_StopsReadingsToo and FileSystemCommit_ThatFailsAfterItsRename_SaysThatItsOutcomeIsNotKnown: the fix round of the file-system
//   target (FulcrumFS.Local/Backup/FileSystemBackup*.cs).
// - S3Bucket_ThatIsMissing_IsNoMissingChain: the fix round of the S3-style target (FulcrumFS.S3).
[PrefixTestClass]
[DoNotParallelize] // DurableIO.Observer is process-wide.
public sealed class BackupTargetContractTests
{
    private static readonly string _planKey = BackupChainLayout.GetPlanKey(1);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // To be mended with the file-system target. A writer that only reads, as that of a restore, is to find out that another one holds the chain.
    [TestMethod]
    [Ignore("Waits for the fix round of the file-system backup target.")]
    public async Task FileSystemLease_ThatIsLost_StopsReadingsToo()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        writer.Lease.Dispose();
        await using var next = await chain.OpenWriterAsync();

        var exception = await Should.ThrowAsync<BackupTargetException>(async () => await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token));
        exception.Kind.ShouldBe(BackupTargetErrorKind.LeaseLost);
        writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
    }

    // To be mended with the file-system target. Every kind of error but Unreachable and LeaseLost is taken to say that nothing was done.
    [TestMethod]
    [Ignore("Waits for the fix round of the file-system backup target.")]
    public async Task FileSystemCommit_ThatFailsAfterItsRename_SaysThatItsOutcomeIsNotKnown()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string backups = Path.TrimEndingDirectorySeparator(chain.Directory.CombineDirectory("backups").PathExport);

        DurableIO.Observer = path =>
        {
            if (Path.TrimEndingDirectorySeparator(path) == backups)
                throw new UnauthorizedAccessException("Denied.");
        };

        BackupTargetException exception;

        try
        {
            exception = await Should.ThrowAsync<BackupTargetException>(
                async () => await writer.CommitAsync(_planKey, Content("plan"), BackupCondition.MustNotExist, Token));
        }
        finally
        {
            DurableIO.Observer = null;
        }

        await using var reader = await chain.OpenReaderAsync();
        (await reader.TryGetInfoAsync(_planKey, Token)).ShouldNotBeNull();
        exception.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
    }

    // To be mended with the S3-style target. A place that is not there is no chain that is not there: a target directory that is missing is Unreachable.
    [TestMethod]
    [Ignore("Waits for the fix round of the S3-style backup target.")]
    public async Task S3Bucket_ThatIsMissing_IsNoMissingChain()
    {
        var service = new FakeS3Service();
        await using var host = new S3BackupTargetTestHost(service);
        var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
        service.Fault = _ => FakeS3Fault.Answer(404, "NoSuchBucket");

        var exception = await Should.ThrowAsync<BackupTargetException>(
            async () => await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token));
        bool? isThere = null;

        try
        {
            isThere = await BackupChainClose.CloseAsync(host.GetTarget(), chain, TimeProvider.System, Token);
        }
        catch (BackupTargetException)
        {
        }

        (exception.Kind, isThere).ShouldBe((BackupTargetErrorKind.Unreachable, (bool?)null));
    }

    // A target that makes a request again by itself answers for all of them: what the last one is refused for says nothing of the first one, which was carried
    // out.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task S3Write_ThatIsDeniedAfterALostAnswer_SaysThatItsOutcomeIsNotKnown(bool isCommit)
    {
        var service = new FakeS3Service();
        await using var host = new S3BackupTargetTestHost(service);
        var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
        await using var writer = await host.GetTarget().OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        string key = isCommit ? _planKey : BackupChainLayout.GetIndeterminateKey(FileId.CreateSecure().Guid);
        int requests = 0;

        service.Fault = r => r.Operation is not FakeS3Operation.Put || r.Key != host.GetObjectKey(chain, key)
            ? null
            : ++requests is 1 ? new(FakeS3FaultKind.LostAfter) : FakeS3Fault.Answer(403, "AccessDenied");

        var exception = await Should.ThrowAsync<BackupTargetException>(async () =>
        {
            if (isCommit)
                await writer.CommitAsync(key, Content("text"), BackupCondition.None, Token);
            else
                await writer.PutAsync(key, Content("text"), Token);
        });

        service.Fault = null;
        requests.ShouldBe(2);
        (await writer.TryGetInfoAsync(key, Token)).ShouldNotBeNull();

        await BackupTargetTestGap.RunAsync(
            "A request that the S3-style target makes again by itself hides that the one before it had no answer. The fix round of that target mends it.",
            () =>
            {
                exception.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
                return Task.CompletedTask;
            });
    }

    // What the conformance tests cannot bring about for a file system, where nobody else writes to the files of a chain.
    [TestMethod]
    public async Task FileSystemContent_ThatEndsEarly_IsAFailureOfTheTarget()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));

        await using var stream = new FileSystemBackupStream(chain.GetFile(key).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read), 5);
        var read = new MemoryStream();

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => stream.CopyToAsync(read, Token));
        read.ToArray().ShouldBe("text"u8.ToArray());
    }
}
