using System.Diagnostics;
using FulcrumFS.Backup;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// The lease between two processes, and what a process that is killed leaves in a chain. The interruption of the conformance tests stops a writer from within;
// this is what only a real process shows: that the operating system keeps the lock file for a process, and gives it up when the process dies.
[PrefixTestClass]
public sealed class FileSystemBackupTargetProcessTests
{
    private const string TargetVariable = "FULCRUMFS_TEST_BACKUP_TARGET";
    private const string ReadyFileName = "child-ready";

    private static readonly BackupChainAddress _chain =
        new(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), Guid.Parse("c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8"));

    private static readonly string _flushedKey = BackupChainLayout.GetGroupKey(Guid.Parse("01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3")) + "/$main.jpg";
    private static readonly string _otherKey = BackupChainLayout.GetGroupKey(Guid.Parse("01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c4")) + "/$main.jpg";

    [TestMethod]
    public async Task SecondProcess_HoldsTheChain_UntilItIsKilled_AndLeavesWhatItFlushed()
    {
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.None);
        var target = host.GetTarget();
        var ready = host.Directory.CombineFile(ReadyFileName);
        var temp = host.Directory.CombineDirectory($"{_chain}/temp", PathFormat.Universal);

        using var child = StartChild(host.Directory);

        try
        {
            var stopwatch = Stopwatch.StartNew();

            while (!ready.Exists)
            {
                child.HasExited.ShouldBeFalse("the child process ended before it had the chain");
                stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(2), "the child process never took the chain");
                await Task.Delay(50);
            }

            foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
                await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await target.OpenWriterAsync(_chain, mode, default));

            // Whoever only reads is not kept out.
            await using (var reader = await target.OpenReaderAsync(_chain, default))
            {
                (await ListAsync(reader)).ShouldBe(["chain.info", _flushedKey]);
                (await ReadAsync(reader, _flushedKey)).ShouldBe("flushed");
            }

            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }

        // Nothing was given up or cleared, and the lease is gone all the same.
        temp.GetChildFiles().Count().ShouldBe(1);

        await using var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, default);
        temp.IsEmpty.ShouldBeTrue();
        (await ListAsync(writer)).ShouldBe(["chain.info", _flushedKey]);
        await PutAsync(writer, (_otherKey, "text"));
    }

    // Not a test of its own: this is what the child process of the test above runs, selected by name, with the directory of the target in its environment. In
    // an ordinary run of the tests the variable is not set and the method does nothing.
    [TestMethod]
    public async Task ChildProcess_HoldsTheChainUntilItIsKilled()
    {
        if (Environment.GetEnvironmentVariable(TargetVariable) is not { Length: > 0 } path)
            return;

        var directory = DirectoryPath.ParseAbsolute(path, PathOptions.None);
        var writer = await new FileSystemBackupTarget(directory).OpenWriterAsync(_chain, BackupChainOpenMode.CreateIfMissing, default);

        await writer.CommitAsync("chain.info", Content("info"), BackupCondition.MustNotExist, default);
        await PutAsync(writer, (_flushedKey, "flushed"));
        await writer.PutAsync(_otherKey, Content("not flushed"), default);

        directory.CombineFile(ReadyFileName).OpenStream(FileMode.CreateNew).Dispose();

        // Until the parent kills the process. If the parent is gone, the process ends by itself and takes the lease with it.
        await Task.Delay(TimeSpan.FromMinutes(5));
        GC.KeepAlive(writer);
    }

    private static Process StartChild(IAbsoluteDirectoryPath target)
    {
        string processPath = Environment.ProcessPath.ShouldNotBeNull();

        var start = new ProcessStartInfo(processPath)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // The tests run as their own executable, or as an assembly that the dotnet host was given.
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(FileSystemBackupTargetProcessTests).Assembly.Location);

        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add("Name~" + nameof(ChildProcess_HoldsTheChainUntilItIsKilled));
        start.ArgumentList.Add("--no-progress");
        start.Environment[TargetVariable] = target.PathExport;

        var process = Process.Start(start).ShouldNotBeNull();

        // Nothing reads the output, so it must not fill its pipe.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return process;
    }
}
