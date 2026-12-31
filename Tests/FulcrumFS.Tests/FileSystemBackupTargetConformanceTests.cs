using FulcrumFS.Backup;

namespace FulcrumFS;

// The target in a directory keeps the contract, without checksums and with them.
[PrefixTestClass]
public sealed class FileSystemBackupTargetConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync() => new(new FileSystemBackupTargetTestHost(BackupChecksum.None));
}

[PrefixTestClass]
public sealed class FileSystemBackupTargetChecksumConformanceTests : BackupTargetConformanceTests
{
    private protected override ValueTask<BackupTargetTestHost> CreateHostAsync() => new(new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C));
}

// A directory of its own for each test.
internal sealed class FileSystemBackupTargetTestHost : BackupTargetTestHost
{
    private readonly BackupChecksum _checksum;

    public FileSystemBackupTargetTestHost(BackupChecksum checksum)
    {
        _checksum = checksum;
        Directory = DirectoryPath.GetAppBase().CombineDirectory($"FileSystemBackupTargetTests/{Guid.NewGuid():N}", PathFormat.Universal);
        Directory.Create();
    }

    public IAbsoluteDirectoryPath Directory { get; }

    // A short wait for a file that a test itself holds open, with time for a replacement to find a moment in which none of several readers has the file open.
    public TimeSpan AccessWait { get; init; } = TimeSpan.FromSeconds(2);

    // The size of the buffer that content is copied with.
    public override int PartLength => 128 * 1024;

    public override bool CanInterrupt => true;

    public override bool CanTakeLeaseAway => true;

    public override BackupTarget GetTarget() => new FileSystemBackupTarget(Directory, _checksum) { AccessWait = AccessWait };

    // What this models: the writer stops between two steps of what it is doing, a rename, a deletion or a write; what it had written to temp/ stays there; what
    // it had renamed or deleted without a flush stays as it is, which is what the operating system goes on with when a process ends; and the lock file is
    // closed. What it does not: a power loss, after which a rename or a deletion that was not flushed can be undone. No test can bring that about from within;
    // the tests of the order of the flushes stand in for it (see FileSystemBackupTargetTests). The end of a real process is tested there as well.
    public override ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer) => ((FileSystemBackupWriter)writer).AbandonAsync();

    // The lock file is closed under the writer, as it is when its volume goes away and comes back. The writer notices at its next call that changes something.
    public override async ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        ((FileSystemBackupWriter)writer).Lease.Dispose();
        (await Should.ThrowAsync<BackupTargetException>(async () => await writer.FlushAsync(default))).Kind.ShouldBe(BackupTargetErrorKind.LeaseLost);
    }

    public override ValueTask DisposeAsync()
    {
        Directory.Delete(recursive: true);
        return default;
    }
}
