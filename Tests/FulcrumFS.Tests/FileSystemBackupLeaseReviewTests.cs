using System.Diagnostics;
using System.Runtime.InteropServices;
using FulcrumFS.Backup;
using Microsoft.Win32.SafeHandles;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// What a file-system target takes for another writer that holds a chain, where there is none. The tests that fail show a defect as it stands.
[PrefixTestClass]
[DoNotParallelize] // One of them counts how often something happens by luck.
public sealed class FileSystemBackupLeaseReviewTests
{
    private const string StressVariable = "FULCRUMFS_TEST_STRESS_SECONDS";

    public required TestContext TestContext { get; set; }

    // A virus scanner or an indexer opens a file for reading and shares everything. The lock file is opened for writing and shares nothing, which such a handle
    // stands in the way of all the same.
    [TestMethod]
    [DataRow(FileShare.ReadWrite | FileShare.Delete)]
    [DataRow(FileShare.Read)]
    public async Task Open_WhileAnotherProgramHasTheLockFileOpenForAMoment_WaitsForIt(FileShare share)
    {
        RepoOwnerTestHarness.RequireWindows("A handle that takes no lock stands in the way of another");

        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(8));
        await (await chain.CreateAsync()).DisposeAsync();

        var scanner = chain.GetFile("fulcrumfs.lock").OpenHandle(FileMode.Open, FileAccess.Read, share);
        var release = Task.Run(async () =>
        {
            await Task.Delay(300);
            scanner.Dispose();
        });

        try
        {
            await (await chain.OpenWriterAsync()).DisposeAsync();
        }
        finally
        {
            await release;
        }
    }

    // One that asks for the attributes alone is in nobody's way.
    [TestMethod]
    public async Task Open_WhileAnotherProgramReadsTheAttributesOfTheLockFile_Succeeds()
    {
        RepoOwnerTestHarness.RequireWindows("There is such a handle");

        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();

        const uint ReadAttributes = 0x80;
        using var handle = CreateFile(chain.GetFile("fulcrumfs.lock").PathExport, ReadAttributes, 7, 0, 3, 0, 0);
        handle.IsInvalid.ShouldBeFalse();
        await (await chain.OpenWriterAsync()).DisposeAsync();
    }

    // What the other failures of the open are reported as. A holder that is there is told from them.
    [TestMethod]
    [DataRow("pending")]
    [DataRow("read-only")]
    public async Task Open_WhileTheLockFileCannotBeOpened_IsNoHolder(string problem)
    {
        RepoOwnerTestHarness.RequireWindows("A file is in such a state");

        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();
        var file = chain.GetFile("fulcrumfs.lock");

        if (problem is "read-only")
            file.IsReadOnly = true;

        using var pending = problem is "pending" ? JournalTestSupport.DeleteAndKeepPending(file) : null;

        try
        {
            var kind = (await Should.ThrowAsync<BackupTargetException>(() => chain.OpenWriterAsync())).Kind;
            kind.ShouldNotBe(BackupTargetErrorKind.LeaseHeld);
        }
        finally
        {
            if (problem is "read-only")
                file.IsReadOnly = false;
        }
    }

    // A second dispose, while the first still waits for a call that is running, comes back before the lease has been given up.
    [TestMethod]
    public async Task Dispose_ThatIsCalledTwice_ReturnsOnlyOnceTheLeaseIsGivenUp()
    {
        await using var chain = new FileSystemBackupTestChain();
        var writer = await chain.CreateAsync();
        var isOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The content does not look at the token, as a stream of a slow volume does not.
        var commit = Task.Run(async () => await writer.CommitAsync("backups/0000000001.plan", new BackupContent(1, null, async _ =>
        {
            isOpening.SetResult();
            await goOn.Task;
            return new MemoryStream([1]);
        }), BackupCondition.None, default));

        await isOpening.Task;
        var first = writer.DisposeAsync().AsTask();
        var second = writer.DisposeAsync().AsTask();
        await Task.WhenAny(second, Task.Delay(500));

        try
        {
            first.IsCompleted.ShouldBeFalse();
            second.IsCompleted.ShouldBeFalse("the second dispose has returned, and the lease is still held");
        }
        finally
        {
            goOn.SetResult();
            await Task.WhenAll(first, second);
            await Should.ThrowAsync<ObjectDisposedException>(() => commit);
        }

        await (await chain.OpenWriterAsync()).DisposeAsync();
    }

    // By luck: a lease that has just been given up is taken again at once, by the only one that ever takes it, on its own and in a process that starts others
    // meanwhile. On Unix a process that is just being started has a copy of every descriptor of the one that starts it, and with it the lock on the file.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stress_LeaseThatWasJustGivenUp_CanBeHadAtOnce(bool startsProcesses)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(StressVariable), out int seconds))
            throw new AssertInconclusiveException($"The variable {StressVariable} has no number of seconds.");

        await using var chain = new FileSystemBackupTestChain();
        var file = chain.Host.Directory.CombineFile("lock");
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        int started = 0;

        var starting = Enumerable.Range(0, startsProcesses ? 4 : 0).Select(_ => Task.Run(async () =>
        {
            while (!end.IsCancellationRequested)
            {
                using var process = Process.Start(OperatingSystem.IsWindows()
                    ? new ProcessStartInfo("cmd.exe", ["/c", "exit"]) { CreateNoWindow = true }
                    : new ProcessStartInfo("true"))!;

                await process.WaitForExitAsync();
                Interlocked.Increment(ref started);
            }
        })).ToArray();

        int taken = 0;
        int refused = 0;
        var longest = TimeSpan.Zero;

        while (!end.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            FileSystemBackupLease? lease;
            bool isRefused = false;

            while ((lease = FileSystemBackupLease.TryTake(file)) is null)
            {
                isRefused = true;
                Thread.Yield();
            }

            if (isRefused)
            {
                refused++;
                longest = stopwatch.Elapsed > longest ? stopwatch.Elapsed : longest;
            }

            lease.Dispose();
            taken++;
        }

        await Task.WhenAll(starting);

        string result = $"taken {taken}, of these refused at first {refused}, for {longest.TotalMilliseconds:0.0} ms at the longest; processes started {started}";
        TestContext.WriteLine(result);
        refused.ShouldBe(0, result);
    }

    // By luck too, and closer to what an application does: the chain is new, and some time passes between the end of one writer and the next, in which another
    // program that looks at every file that was written can open the lock file. Says which processes have it open where the lease is refused.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task Stress_LeaseOfANewChainThatWasGivenUpAWhileAgo_CanBeHad()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(StressVariable), out int seconds))
            throw new AssertInconclusiveException($"The variable {StressVariable} has no number of seconds.");

        await using var chain = new FileSystemBackupTestChain();
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        int taken = 0;
        var refusals = new List<string>();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            var random = new Random(i);

            while (!end.IsCancellationRequested)
            {
                var directory = chain.Host.Directory.CombineDirectory(Guid.NewGuid().ToString("N"));
                directory.Create();
                var file = directory.CombineFile("fulcrumfs.lock");
                FileSystemBackupLease.TryTake(file).ShouldNotBeNull().Dispose();

                for (int round = 0; round < 5; round++)
                {
                    int delay = random.Next(60);
                    await Task.Delay(delay);

                    var stopwatch = Stopwatch.StartNew();
                    var lease = FileSystemBackupLease.TryTake(file);
                    Interlocked.Increment(ref taken);

                    if (lease is null)
                    {
                        string holders = GetProcessesThatHave(file);

                        while ((lease = FileSystemBackupLease.TryTake(file)) is null)
                            await Task.Delay(1);

                        lock (refusals)
                            refusals.Add($"round {round} after {delay} ms for {stopwatch.Elapsed.TotalMilliseconds:0.0} ms by {holders}");
                    }

                    lease.Dispose();
                }
            }
        })));

        string result = $"taken {taken}, refused {refusals.Count}: {string.Join("; ", refusals.Take(40))}";
        TestContext.WriteLine(result);
        refusals.ShouldBeEmpty(result);
    }

    private static string GetProcessesThatHave(IAbsoluteFilePath file)
    {
        if (!OperatingSystem.IsWindows())
            return "?";

        using var handle = CreateFile(file.PathExport, 0x80, 7, 0, 3, 0, 0);

        if (handle.IsInvalid)
            return "nobody to be found";

        // FileProcessIdsUsingFileInformation: the count, and after it the IDs, each as wide as a pointer.
        nint[] ids = new nint[64];
        nint[] status = new nint[2];
        int error = NtQueryInformationFile(handle, status, ids, ids.Length * nint.Size, 47);

        if (error is not 0)
            return $"status {error:x8}";

        return string.Join(',', ids.Skip(1).Take((int)(ids[0] & 0xFFFFFFFF)).Select(id =>
        {
            try
            {
                using var process = Process.GetProcessById((int)id);
                return $"{process.ProcessName}{(id == Environment.ProcessId ? " (this one)" : string.Empty)}";
            }
            catch (ArgumentException)
            {
                return $"{id}";
            }
        }));
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle file, [Out] nint[] status, [Out] nint[] information, int length, int informationClass);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
}
