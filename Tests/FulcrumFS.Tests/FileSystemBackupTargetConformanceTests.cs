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

    // The files that were there when everything was durable last, by their paths, if a test wants to lose the power.
    private Dictionary<string, byte[]>? _durableFiles;

    // The file of each chain that names what is being replaced, as it last said that a replacement was under way, if it was not flushed since.
    private readonly Dictionary<string, byte[]> _announcements = [];

    // Called before each change that a writer makes.
    private Action? _changing;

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

    // Each has a group and shards of its own, and the removal of each of those is a step too.
    public override int RemovedFileCount => 3;

    public override bool CanInterrupt => true;

    public override bool CanTakeLeaseAway => true;

    public override BackupTarget GetTarget() => new FileSystemBackupTarget(Directory, _checksum) { AccessWait = AccessWait, Observer = Observe };

    public override string? GetObstacle(BackupTargetTestAbility ability)
    {
        return ability switch
        {
            BackupTargetTestAbility.MoveTheClockOfTheLease => "its lease is a lock that ends with its holder and has no period",
            BackupTargetTestAbility.Fail => "a deletion fails for one of its keys and not as a whole",
            BackupTargetTestAbility.LoseAnswer =>
                "a file system answers every call (see BackupTargetContractTests and FileSystemBackupTargetDurabilityTests for a failure after the effect)",
            BackupTargetTestAbility.HoldAnswer => "nothing but a cancellation before the effect stops a call (once the object can be seen the call goes on)",
            BackupTargetTestAbility.OpenBreaking => "the file of an object only gets shorter if somebody else writes to it (see BackupTargetContractTests)",
            _ => null,
        };
    }

    // No rule of a file system forbids what a target does.
    public override bool CanFail(BackupTargetTestCall call, BackupTargetErrorKind kind)
    {
        return call switch
        {
            BackupTargetTestCall.Read => kind is BackupTargetErrorKind.AccessDenied,
            BackupTargetTestCall.Delete => false,
            _ => kind is BackupTargetErrorKind.Unreachable or BackupTargetErrorKind.OutOfSpace or BackupTargetErrorKind.AccessDenied
                or BackupTargetErrorKind.Unsupported,
        };
    }

    public override IDisposable Fail(BackupChainAddress chain, BackupTargetTestCall call, string key, BackupTargetErrorKind kind)
    {
        // The directory of the group cannot be looked into.
        if (kind is BackupTargetErrorKind.AccessDenied && call is BackupTargetTestCall.Read or BackupTargetTestCall.Flush)
            return JournalTestSupport.DenyAccess(GetFile(chain, key).ParentDirectory);

        Exception exception = kind switch
        {
            BackupTargetErrorKind.OutOfSpace => new IOException("The disk is full.", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28),
            BackupTargetErrorKind.AccessDenied => new UnauthorizedIOAccessException("Access is denied."),
            BackupTargetErrorKind.Unsupported => new PathTooLongException("The path is too long."),
            _ => new IOException("The device is not ready."),
        };

        _changing = () => throw exception;
        return new BackupTargetTestScope(() => _changing = null);
    }

    public override IDisposable FailLooks(BackupChainAddress chain, string key) => JournalTestSupport.DenyAccess(GetFile(chain, key).ParentDirectory);

    public override IDisposable FailListingOfChains(BackupChainAddress chain)
    {
        return JournalTestSupport.DenyAccess(GetFile(chain, BackupChainLayout.ChainInfoFileKey).ParentDirectory);
    }

    // Somebody has put a directory with something in it in the place of the file, which is not deleted as a file.
    public override IDisposable FailDeletionOfKey(BackupChainAddress chain, string key)
    {
        string path = GetFile(chain, key).PathExport;
        string away = Path.Combine(Directory.PathExport, "away");
        File.Move(path, away);
        System.IO.Directory.CreateDirectory(Path.Combine(path, "directory"));

        return new BackupTargetTestScope(() =>
        {
            System.IO.Directory.Delete(path, recursive: true);
            File.Move(away, path);
        });
    }

    public override Task<bool> InterruptRemovalAsync(BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        return InterruptAtStepAsync(chain, writer, steps, async () => await writer.DeleteChainAsync(cancellationToken));
    }

    // The lock file is closed under the writer. The change that it is about to make then is made all the same, and none after it.
    public override async Task<Exception?> RemoveAndLoseLeaseAsync(
        BackupChainAddress chain, BackupChainWriter writer, int steps, CancellationToken cancellationToken)
    {
        string path = GetFile(chain, BackupChainLayout.ChainInfoFileKey).ParentDirectory.PathExport;
        int count = 0;

        _changing = () =>
        {
            if (steps-- is not 0)
                return;

            ((FileSystemBackupWriter)writer).Lease.Dispose();
            count = GetEntryCount();
        };

        try
        {
            await writer.DeleteChainAsync(cancellationToken);
            return null;
        }
        catch (BackupTargetException ex)
        {
            return GetEntryCount() >= count - 1 ? ex : throw new InvalidOperationException("The removal went on although its writer had lost its lease.");
        }
        finally
        {
            _changing = null;
        }

        int GetEntryCount() => System.IO.Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).Count();
    }

    public override async Task<bool> InterruptAtStepAsync(BackupChainAddress chain, BackupChainWriter writer, int step, Func<Task> calls)
    {
        Task? interruption = null;

        _changing = () =>
        {
            if (interruption is not null || step-- > 0)
                return;

            // It ends when the call does, which this ends.
            interruption = InterruptAsync(chain, writer).AsTask();
            throw new OperationCanceledException("The test has interrupted the writer.");
        };

        try
        {
            await calls();
        }
        catch (Exception ex) when (interruption is not null && ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            _changing = null;
        }

        if (interruption is null)
            return false;

        await interruption;
        return true;
    }

    public override bool CanLosePower => true;

    public override void KeepWhatIsDurable() => _durableFiles = [];

    // The file system keeps the order of its changes. So what is left is at least the state at the last moment at which a flush had made everything durable, and
    // this is the most that can be lost. The order does not hold for what is written into a file that is there: the one that names what is being replaced can
    // have any state since its last flush, and gets the one that stands most in the way.
    public override ValueTask LosePowerAsync()
    {
        foreach (var entry in new DirectoryInfo(Directory.PathExport).GetDirectories())
            entry.Delete(recursive: true);

        foreach (var (path, content) in _durableFiles!)
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, _announcements.GetValueOrDefault(path, content));
        }

        return default;
    }

    public override void RemoveTarget() => Directory.Delete(recursive: true);

    // What this models: the writer stops between two steps of what it is doing, a rename, a deletion or a write; what it had written to temp/ stays there; what
    // it had renamed or deleted without a flush stays as it is, which is what the operating system goes on with when a process ends; and the lock file is
    // closed. What it does not: a power loss, after which a rename or a deletion that was not flushed can be undone (see LosePowerAsync). The end of a real
    // process is tested in FileSystemBackupTargetProcessTests.
    public override ValueTask InterruptAsync(BackupChainAddress chain, BackupChainWriter writer) => ((FileSystemBackupWriter)writer).AbandonAsync();

    // The lock file is closed under the writer, as it is when its volume goes away and comes back. The writer notices at its next call, whichever it is, and
    // this is the weakest one: one that only reads (see FileSystemBackupTargetTests for each of the others).
    public override async ValueTask TakeLeaseAwayAsync(BackupChainAddress chain, BackupChainWriter writer)
    {
        ((FileSystemBackupWriter)writer).Lease.Dispose();
        (await Should.ThrowAsync<BackupTargetException>(async () => await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, default)))
            .Kind.ShouldBe(BackupTargetErrorKind.LeaseLost);
    }

    public override ValueTask DisposeAsync()
    {
        if (Directory.Exists)
            Directory.Delete(recursive: true);

        return default;
    }

    private void Observe(FileSystemBackupStep step)
    {
        if (_durableFiles is not null)
            ObserveAnnouncements(step);

        if (step is FileSystemBackupStep.Changing)
            _changing?.Invoke();

        if (step is not FileSystemBackupStep.Durable || _durableFiles is null)
            return;

        _durableFiles = System.IO.Directory.EnumerateFiles(Directory.PathExport, "*", SearchOption.AllDirectories).ToDictionary(f => f, Read);
    }

    private void ObserveAnnouncements(FileSystemBackupStep step)
    {
        foreach (string path in System.IO.Directory.EnumerateFiles(Directory.PathExport, "replacing", SearchOption.AllDirectories))
        {
            bool isUnderWay = FileSystemBackupReplacementsFile.Read(FilePath.ParseAbsolute(path, PathOptions.None), AccessWait).IsUnderWay;

            if (isUnderWay)
                _announcements[path] = Read(path);
            else if (step is FileSystemBackupStep.ReplacementsDurable)
                _announcements.Remove(path);
        }
    }

    // Nothing for one that its writer has open for itself, as the lock file: what is in it means nothing.
    private static byte[] Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] content = new byte[stream.Length];
            stream.ReadExactly(content);

            return content;
        }
        catch (IOException)
        {
            return [];
        }
    }

    private IAbsoluteFilePath GetFile(BackupChainAddress chain, string key)
    {
        return Directory.CombineFile($"{chain}/{key}", PathFormat.Universal, PathOptions.None);
    }
}
