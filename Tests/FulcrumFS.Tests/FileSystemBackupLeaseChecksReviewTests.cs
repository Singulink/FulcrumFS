using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FulcrumFS.Backup;
using Microsoft.Win32.SafeHandles;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// What is left after a writer has lost its lease in the middle of a call, for the readers and the next writer. A test that fails shows a defect as it stands.
[PrefixTestClass]
public sealed class FileSystemBackupLeaseChecksReviewTests
{
    public required TestContext TestContext { get; set; }

    // The end of a removal looks at the lease before each entry of temp/ that it deletes: they go by names of which one, "replacing", is also a name
    // of the next chain. Here another program has a leftover file open with an oplock, as an indexer does, which holds its deletion up, and the lease goes then.
    // The leftover is moved away meanwhile only so that the next writer, which clears temp/ as well, does not wait for it too.
    [TestMethod]
    public async Task Removal_WhoseLeaseIsLostWhileItClearsTemp_LeavesTheNextChainAsItIs()
    {
        RepoOwnerTestHarness.RequireWindows("There are oplocks");

        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        var leftover = chain.GetFile("temp/0000000000000000");
        await File.WriteAllTextAsync(leftover.PathExport, "text");

        Task removal;
        FileSystemBackupWriter next;

        using (var held = new HeldFile(leftover))
        {
            removal = writer.DeleteChainAsync(default).AsTask();
            held.WaitForSomebody();
            removal.IsCompleted.ShouldBeFalse();
            chain.GetFile("chain.info").Exists.ShouldBeFalse();

            writer.Lease.Dispose();
            held.MoveTo(chain.Host.Directory.CombineFile("away"));
            next = await chain.CreateAsync();
        }

        await using (next)
        {
            await removal.WaitAsync(TimeSpan.FromSeconds(30));
            TestContext.WriteLine(string.Join(' ', chain.Entries));

            string problem = string.Empty;

            try
            {
                await PutAsync(next, (chain.NewVariantKey(), "text"));
            }
            catch (BackupTargetException ex)
            {
                problem = ex.Message;
            }

            chain.GetFile("temp/replacing").Exists.ShouldBeTrue($"The next writer's file was deleted. Its put: '{problem}'");
            problem.ShouldBeEmpty();
        }
    }

    // The key of chain.info stays announced, and no writer can open a chain without it unless it is known to be missing.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task ChainInfo_WhoseReplacementLostTheLease_KeepsNobodyOut(int lostAt)
    {
        await using var chain = new FileSystemBackupTestChain();
        var observer = new ChangeObserver(chain);
        await using var writer = await chain.CreateAsync();
        string tag = (await writer.TryGetInfoAsync("chain.info", default))!.Tag!;
        observer.At(lostAt, () => LoseLease(chain, writer));

        // The changes: the file under temp/, its move, and the flush of the directory.
        await ShouldFailAsync(
            BackupTargetErrorKind.LeaseLost,
            async () => await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.MustMatch(tag), default));

        ReadReplacements(chain).IsReplacing("chain.info").ShouldBe(lostAt > 1);

        await using (var reader = await chain.OpenReaderAsync())
        {
            (await reader.TryGetInfoAsync("chain.info", default)).ShouldNotBeNull();
            (await reader.TryGetInfoAsync(chain.NewVariantKey(), default)).ShouldBeNull();
            (await ListAsync(reader)).ShouldBe(["chain.info"]);
        }

        // It goes with its chain, is missing to whoever looks then, and a new chain can take its place.
        await using (var next = await chain.OpenWriterAsync())
        {
            ReadReplacements(chain).IsUnderWay.ShouldBeFalse();
            await next.DeleteChainAsync(default);
        }

        await using (var reader = await chain.OpenReaderAsync())
            (await reader.TryGetInfoAsync("chain.info", default)).ShouldBeNull();

        await (await chain.CreateAsync()).DisposeAsync();
    }

    // The next writer deletes what the one before it has left announced, and the power goes at any step of that.
    [TestMethod]
    public async Task ChainInfo_LeftAnnouncedAndThenRemoved_KeepsNobodyOutAfterAPowerLoss()
    {
        bool isInterrupted = true;
        bool wasAnnounced = false;
        int step = 0;

        for (; isInterrupted; step++)
        {
            await using var chain = new FileSystemBackupTestChain();
            chain.Host.KeepWhatIsDurable();

            var observer = new ChangeObserver(chain);

            await using (var writer = await chain.CreateAsync())
            {
                await PutAsync(writer, (chain.NewVariantKey(), "text"));
                string tag = (await writer.TryGetInfoAsync("chain.info", default))!.Tag!;
                observer.At(2, () => LoseLease(chain, writer));
                await ShouldFailAsync(
                    BackupTargetErrorKind.LeaseLost,
                    async () => await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.MustMatch(tag), default));
            }

            ReadReplacements(chain).IsReplacing("chain.info").ShouldBeTrue();

            await using (var next = await chain.OpenWriterAsync())
                isInterrupted = await chain.Host.InterruptRemovalAsync(chain.Address, next, step, default);

            // What the writer before the next one had announced is back, for as long as that one had not made the contrary durable.
            await chain.Host.LosePowerAsync();
            wasAnnounced |= ReadReplacements(chain).IsReplacing("chain.info");
            await (await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing)).DisposeAsync();
        }

        step.ShouldBeGreaterThan(5);
        wasAnnounced.ShouldBeTrue();
    }

    // A variant that was left announced, and that the next writer deletes.
    [TestMethod]
    public async Task Key_LeftAnnounced_IsMissingOnceTheNextWriterHasDeletedIt()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        var observer = new ChangeObserver(chain);
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "before"));
        await writer.PutAsync(key, Content("after"), default);

        // The changes: the deletion of the old checksum, the try whether the key is new, and the replacement.
        observer.At(3, () => LoseLease(chain, writer));
        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.FlushAsync(default));
        ReadReplacements(chain).IsReplacing(key).ShouldBeTrue();

        await using var reader = await chain.OpenReaderAsync();
        (await ReadAsync(reader, key)).ShouldBe("after");
        (await reader.TryGetInfoAsync(key, default))!.Crc32C.ShouldBeNull();

        await using var next = await chain.OpenWriterAsync();
        (await next.DeleteAsync([key], default)).ShouldBeEmpty();
        await next.FlushAsync(default);
        (await reader.TryGetInfoAsync(key, default)).ShouldBeNull();
        (await ListAsync(reader)).ShouldBe(["chain.info"]);
    }

    // What the checks cost: one look at the lock file is to be small beside one rename.
    [TestMethod]
    public async Task Probe_CostsLittleBesideARename()
    {
        const int Count = 300;

        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();

        for (int i = 0; i < Count; i++)
            await writer.PutAsync($"{chain.GroupKey}{i}.jpg", Content("text"), default);

        long start = Stopwatch.GetTimestamp();
        await writer.FlushAsync(default);
        var flush = Stopwatch.GetElapsedTime(start);

        start = Stopwatch.GetTimestamp();

        for (int i = 0; i < Count; i++)
            writer.Lease.Probe();

        var probes = Stopwatch.GetElapsedTime(start);
        TestContext.WriteLine($"flush of {Count} puts: {flush.TotalMilliseconds:0.0} ms; {Count} probes: {probes.TotalMilliseconds:0.00} ms");
        probes.ShouldBeLessThan(flush);
    }

    private static FileSystemBackupReplacements ReadReplacements(FileSystemBackupTestChain chain)
    {
        return FileSystemBackupReplacementsFile.Read(chain.GetFile("temp/replacing"), TimeSpan.FromMilliseconds(100));
    }

    private static void LoseLease(FileSystemBackupTestChain chain, FileSystemBackupWriter writer)
    {
        if (OperatingSystem.IsWindows())
            writer.Lease.Dispose();
        else
            chain.GetFile("fulcrumfs.lock").Delete();
    }

    // Does something at one of the changes of the writers that are opened from then on, counted from the call of At.
    private sealed class ChangeObserver
    {
        private Action? _action;
        private int _left;

        public ChangeObserver(FileSystemBackupTestChain chain)
        {
            var target = (FileSystemBackupTarget)chain.Target;
            var hostObserver = target.Observer;

            target.Observer = step =>
            {
                hostObserver?.Invoke(step);

                if (step is FileSystemBackupStep.Changing && _action is not null && --_left is 0)
                    _action();
            };
        }

        public void At(int change, Action action) => (_left, _action) = (change, action);
    }

    // A file that is open under a batch oplock: whoever opens it waits until this is disposed.
    private sealed class HeldFile : IDisposable
    {
        private const uint GenericRead = 0x80000000;
        private const uint DeleteAccess = 0x00010000;
        private const uint ShareRead = 1;
        private const uint OpenExisting = 3;
        private const uint Overlapped = 0x40000000;
        private const uint RequestBatchOplock = 0x00090008;
        private const int RenameInfo = 3;
        private const int IOPending = 997;

        private readonly SafeFileHandle _handle;
        private readonly ManualResetEvent _isWanted = new(false);
        private readonly nint _overlapped;

        public HeldFile(IAbsoluteFilePath file)
        {
            _handle = CreateFile(file.PathExport, GenericRead | DeleteAccess, ShareRead, 0, OpenExisting, Overlapped, 0);
            _handle.IsInvalid.ShouldBeFalse();

            // An OVERLAPPED of 64 bits, whose event is the last field.
            _overlapped = Marshal.AllocHGlobal(32);
            Marshal.Copy(new byte[32], 0, _overlapped, 32);
            Marshal.WriteIntPtr(_overlapped, 24, _isWanted.SafeWaitHandle.DangerousGetHandle());
            DeviceIoControl(_handle, RequestBatchOplock, 0, 0, 0, 0, 0, _overlapped).ShouldBeFalse();
            Marshal.GetLastPInvokeError().ShouldBe(IOPending);
        }

        public void WaitForSomebody() => _isWanted.WaitOne(TimeSpan.FromSeconds(30)).ShouldBeTrue();

        public void MoveTo(IAbsoluteFilePath file)
        {
            byte[] name = Encoding.Unicode.GetBytes(file.PathExport);
            byte[] info = new byte[20 + name.Length + 2];
            BitConverter.TryWriteBytes(info.AsSpan(16), name.Length);
            name.CopyTo(info, 20);
            SetFileInformationByHandle(_handle, RenameInfo, info, info.Length).ShouldBeTrue($"{Marshal.GetLastPInvokeError()}");
        }

        public void Dispose()
        {
            _handle.Dispose();
            _isWanted.WaitOne(TimeSpan.FromSeconds(5));
            Marshal.FreeHGlobal(_overlapped);
            _isWanted.Dispose();
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle file, uint code, nint input, int inputLength, nint output, int outputLength, nint returned, nint overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] information, int length);
    }
}
