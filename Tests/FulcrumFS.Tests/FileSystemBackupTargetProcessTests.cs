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
    private static readonly string[] _markerKeys =
        [.. Enumerable.Range(0, 100).Select(i => BackupChainLayout.GetIndeterminateKey(Guid.Parse($"01936f5e-2b7c-7a41-9c3d-5e8f70a1{i:x4}")))];

    private static readonly string _otherKey = BackupChainLayout.GetGroupKey(Guid.Parse("01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c4")) + "/$main.jpg";

    [TestMethod]
    public async Task SecondProcess_HoldsTheChain_UntilItIsKilled_AndLeavesWhatItFlushed()
    {
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.None);
        var target = host.GetTarget();
        var ready = host.Directory.CombineFile(ReadyFileName);
        var temp = host.Directory.CombineDirectory($"{_chain}/temp", PathFormat.Universal);

        using var child = StartChild(host.Directory, nameof(ChildProcess_HoldsTheChainUntilItIsKilled));

        try
        {
            await WaitUntilReadyAsync(child, ready);

            foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
                await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, async () => await target.OpenWriterAsync(_chain, mode, default));

            // Whoever only reads is not kept out.
            await using (var reader = await target.OpenReaderAsync(_chain, default))
            {
                (await ListAsync(reader)).ShouldBe(["chain.info", _flushedKey]);
                (await ReadAsync(reader, _flushedKey)).ShouldBe("flushed");
            }
        }
        finally
        {
            await KillAsync(child);
        }

        // Nothing was given up or cleared, and the lease is gone all the same.
        temp.GetChildFiles().Count().ShouldBe(2);

        await using var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, default);
        temp.GetChildEntries().Select(e => e.Name).ShouldBe(["replacing"]);
        (await ListAsync(writer)).ShouldBe(["chain.info", _flushedKey]);
        await PutAsync(writer, (_otherKey, "text"));
    }

    // What a reader is told of the replacements goes through a file, so it is the same for a writer in another process, also once that is killed in the middle.
    [TestMethod]
    public async Task Reader_BesideAWriterInAnotherProcess_MissesNothingThatIsReplaced()
    {
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.None) { AccessWait = TimeSpan.FromSeconds(8) };
        var target = host.GetTarget();
        var replacing = host.Directory.CombineFile($"{_chain}/temp/replacing", PathFormat.Universal);
        using var child = StartChild(host.Directory, nameof(ChildProcess_ReplacesFilesUntilItIsKilled));

        try
        {
            await WaitUntilReadyAsync(child, host.Directory.CombineFile(ReadyFileName));
            await using var reader = await target.OpenReaderAsync(_chain, default);
            var first = FileSystemBackupReplacementsFile.Read(replacing, TimeSpan.FromSeconds(8));
            var last = first;
            var stopwatch = Stopwatch.StartNew();

            // A number of rounds and a number of replacements, however slow the machine is.
            for (int round = 0; round < 20 || last.Count < first.Count + 50; round++)
            {
                child.HasExited.ShouldBeFalse();
                stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(5), $"round {round}, {last.Count - first.Count} replacements");
                await ShouldHaveEverythingAsync(reader);
                last = FileSystemBackupReplacementsFile.Read(replacing, TimeSpan.FromSeconds(8));
            }

            last.WriterId.ShouldBe(first.WriterId);
            await KillAsync(child);
            await ShouldHaveEverythingAsync(reader);
        }
        finally
        {
            await KillAsync(child);
        }

        await using var writer = await target.OpenWriterAsync(_chain, BackupChainOpenMode.Existing, default);
        await ShouldHaveEverythingAsync(writer);

        async Task ShouldHaveEverythingAsync(BackupChainReader user)
        {
            (await ListAsync(user)).ShouldBe(["chain.info", _flushedKey, .. _markerKeys]);
            (await user.TryGetInfoAsync("chain.info", default)).ShouldNotBeNull();
            (await ReadAsync(user, _flushedKey)).ShouldMatch("^(x+)$");
            (await ListChainsAsync(target)).ShouldBe([_chain]);
        }
    }

    // Not a test of its own either.
    [TestMethod]
    public async Task ChildProcess_ReplacesFilesUntilItIsKilled()
    {
        if (Environment.GetEnvironmentVariable(TargetVariable) is not { Length: > 0 } path)
            return;

        var directory = DirectoryPath.ParseAbsolute(path, PathOptions.None);
        var writer = await new FileSystemBackupTarget(directory).OpenWriterAsync(_chain, BackupChainOpenMode.CreateIfMissing, default);

        await writer.CommitAsync("chain.info", Content("info"), BackupCondition.MustNotExist, default);
        await PutAsync(writer, [(_flushedKey, "x"), .. _markerKeys.Select(k => (k, string.Empty))]);
        directory.CombineFile(ReadyFileName).OpenStream(FileMode.CreateNew).Dispose();

        var stopwatch = Stopwatch.StartNew();

        for (int i = 0; stopwatch.Elapsed < TimeSpan.FromMinutes(8); i++)
        {
            await PutAsync(writer, (_flushedKey, new string('x', (i % 50) + 1)), (_markerKeys[i % _markerKeys.Length], string.Empty));
            await writer.CommitAsync("chain.info", Content($"info {i}"), BackupCondition.None, default);
        }

        GC.KeepAlive(writer);
    }

    // Not a test of its own: this is what the child process of the first test runs, selected by name, with the directory of the target in its environment. In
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

    private static async Task WaitUntilReadyAsync(Process child, IAbsoluteFilePath ready)
    {
        var stopwatch = Stopwatch.StartNew();

        while (!ready.Exists)
        {
            child.HasExited.ShouldBeFalse("the child process ended before it had the chain");
            stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(2), "the child process never took the chain");
            await Task.Delay(50);
        }
    }

    private static async Task KillAsync(Process child)
    {
        if (child.HasExited)
            return;

        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
    }

    private static Process StartChild(IAbsoluteDirectoryPath target, string method)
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
        start.ArgumentList.Add("Name~" + method);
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
