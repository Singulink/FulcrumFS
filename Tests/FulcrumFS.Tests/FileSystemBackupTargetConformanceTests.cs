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

    public override string? GetObstacle(BackupTargetTestAbility ability)
    {
        // What happens within a call can only be reached through DurableIO.Observer, which is process-wide, and these tests run beside others.
        return ability switch
        {
            BackupTargetTestAbility.MoveTheClockOfTheLease => "its lease is a lock that ends with its holder and has no period",
            BackupTargetTestAbility.Fail =>
                "a full disk and a file that cannot be written are only to be had through DurableIO.Observer (see FileSystemBackupTargetDurabilityTests)",
            BackupTargetTestAbility.FailDeletionOfKey => OperatingSystem.IsWindows() ? null : "an open file does not keep itself from being deleted here",
            BackupTargetTestAbility.LoseAnswer =>
                "a file system answers every call (see BackupTargetContractTests and FileSystemBackupTargetDurabilityTests for a failure after the effect)",
            BackupTargetTestAbility.HoldAnswer => "nothing but a cancellation before the effect stops a call (once the object can be seen the call goes on)",
            BackupTargetTestAbility.OpenBreaking => "the file of an object only gets shorter if somebody else writes to it (see BackupTargetContractTests)",
            BackupTargetTestAbility.RemoveAndLoseLease => "nothing tells the host when the removal has made a step",
            BackupTargetTestAbility.InterruptRemoval =>
                "its steps are seen in FileSystemBackupTargetDurabilityTests (DeleteChain_KeepsChainInfoUntilTheRestIsDurablyGone_AndTheMarkForLongerThanThat)",
            _ => null,
        };
    }

    public override bool CanFail(BackupTargetTestCall call, BackupTargetErrorKind kind)
    {
        return kind is BackupTargetErrorKind.AccessDenied && call is BackupTargetTestCall.Read or BackupTargetTestCall.Flush;
    }

    // The directory of the group cannot be looked into.
    public override IDisposable Fail(BackupChainAddress chain, BackupTargetTestCall call, string key, BackupTargetErrorKind kind)
    {
        return JournalTestSupport.DenyAccess(GetFile(chain, key).ParentDirectory);
    }

    public override IDisposable FailLooks(BackupChainAddress chain, string key) => JournalTestSupport.DenyAccess(GetFile(chain, key).ParentDirectory);

    public override IDisposable FailListingOfChains(BackupChainAddress chain)
    {
        return JournalTestSupport.DenyAccess(GetFile(chain, BackupChainLayout.ChainInfoFileKey).ParentDirectory);
    }

    // The file is held open by somebody who does not let it be deleted.
    public override IDisposable FailDeletionOfKey(BackupChainAddress chain, string key)
    {
        return GetFile(chain, key).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public override void RemoveTarget() => Directory.Delete(recursive: true);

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
        if (Directory.Exists)
            Directory.Delete(recursive: true);

        return default;
    }

    private IAbsoluteFilePath GetFile(BackupChainAddress chain, string key)
    {
        return Directory.CombineFile($"{chain}/{key}", PathFormat.Universal, PathOptions.None);
    }
}
