using System.Diagnostics;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The repository lock between two processes, and what a process that is killed leaves for the next one. Two owners in one process stand in for two
// processes wherever the lock allows it; these tests are for what only a real process shows: that the operating system keeps the lock for a process and
// gives it up when the process dies, without the instance having disposed anything.
[PrefixTestClass]
public sealed class RepoOwnerProcessTests
{
    private const string DirectoryVariable = "FULCRUMFS_TEST_OWNER_DIRECTORY";
    private const string ReadyFileName = "child-ready";

    [TestMethod]
    public async Task SecondProcess_HoldsTheLock_UntilItIsKilled_AndItsTransactionsEndWithIt()
    {
        var h = new RepoOwnerTestHarness();

        await h.CreateRepositoryAsync();

        var ready = h.Root.CombineFile(ReadyFileName);
        using var child = StartChild(h.BaseDirectory);

        try
        {
            var stopwatch = Stopwatch.StartNew();

            while (!ready.Exists)
            {
                child.HasExited.ShouldBeFalse("the child process ended before it had the repository");
                stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(2), "the child process never took the repository");
                await Task.Delay(50);
            }

            // What the child says it did: its session ID, and the files of an open and of a staged transaction.
            string[] lines = await File.ReadAllLinesAsync(ready.PathExport);
            var childSessionId = Guid.Parse(lines[0]);
            var openFile = Guid.Parse(lines[1]);
            var stagedFile = Guid.Parse(lines[2]);

            // Long enough for a take to have failed at least once on a machine that is busy.
            await using (var owner = h.NewRealTimeOwner(accessWait: TimeSpan.FromSeconds(1)))
            {
                // The other process holds the lock: this one cannot open, and an operation gives up after its access wait.
                await Should.ThrowAsync<IOException>(() => owner.OpenAsync(create: false));
                (await Should.ThrowAsync<TimeoutException>(async () => await owner.EnsureLockAsync())).InnerException
                    .ShouldBeAssignableTo<IOException>();

                owner.SessionCount.ShouldBe(0);
                h.ReadSessionIdOnDisk().ShouldBe(childSessionId);
                h.ReadJournal().Transactions.Values.Select(s => s.State)
                    .ShouldBe([JournalReadState.NotStaged, JournalReadState.Staged], ignoreOrder: true);

                // That instance is disposed before the lock comes free. A take belongs to its instance and goes on when its caller has given up, so
                // one that was still waiting for a thread when the wait above ran out would take the lock the moment the other process is gone, and
                // the instance below could not have it.
            }

            // The process dies with the repository open. Nothing is disposed and nothing is deleted.
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();

            h.Layout.LockFilePath.Exists.ShouldBeTrue();
            h.ReadSessionIdOnDisk().ShouldBe(childSessionId);

            // The lock went with the process. The next owner starts a session over what was left, as every take does.
            await using var next = h.NewRealTimeOwner(accessWait: RepoOwnerTestHarness.Timeout);
            await next.EnsureLockAsync();

            next.SessionCount.ShouldBe(1);
            next.SessionId.ShouldNotBe(childSessionId);
            h.HasGroup(openFile).ShouldBeFalse();
            h.HasGroup(stagedFile).ShouldBeTrue();
            h.ReadJournal().Transactions.Values.Select(s => s.State).ShouldBe([JournalReadState.Ended, JournalReadState.Lost], ignoreOrder: true);

            var start = RepoOwnerTestHarness.DrainNotices(next).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
            (start.Journal.TransactionsRolledBack, start.Journal.TransactionsMadeLost, start.Journal.RollbacksFinished).ShouldBe((1, 1, 1));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }

    // Not a test of its own: this is what the child process of the test above runs, selected by name, with the repository's directory in its
    // environment. In an ordinary run of the tests the variable is not set and the method does nothing.
    [TestMethod]
    public async Task ChildProcess_OwnsTheRepositoryUntilItIsKilled()
    {
        if (Environment.GetEnvironmentVariable(DirectoryVariable) is not { Length: > 0 } directory)
            return;

        var baseDirectory = DirectoryPath.ParseAbsolute(directory, PathOptions.None);
        var owner = new RepoOwner(baseDirectory, TimeProvider.System, new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, MinimumFreeSpace = 0 });

        await owner.OpenAsync(create: false);

        var (_, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (_, stagedFile) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);

        // Written under another name first, so that the parent never reads half of it.
        var ready = baseDirectory.ParentDirectory!.CombineFile(ReadyFileName);
        var writing = baseDirectory.ParentDirectory!.CombineFile(ReadyFileName + ".tmp");

        await File.WriteAllLinesAsync(writing.PathExport, [owner.SessionId!.Value.ToString("D"), openFile.ToString("D"), stagedFile.ToString("D")]);
        writing.MoveTo(ready);

        // Until the parent kills the process. If the parent is gone, the process ends by itself and takes the lock with it.
        await Task.Delay(TimeSpan.FromMinutes(5));
        GC.KeepAlive(owner);
    }

    private static Process StartChild(IAbsoluteDirectoryPath baseDirectory)
    {
        string processPath = Environment.ProcessPath.ShouldNotBeNull();
        string testAssembly = typeof(RepoOwnerProcessTests).Assembly.Location;

        var start = new ProcessStartInfo(processPath)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // The tests run as their own executable, or as an assembly that the dotnet host was given.
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(testAssembly);

        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add("Name~" + nameof(ChildProcess_OwnsTheRepositoryUntilItIsKilled));
        start.ArgumentList.Add("--no-progress");
        start.Environment[DirectoryVariable] = baseDirectory.PathExport;

        var process = Process.Start(start).ShouldNotBeNull();

        // Nothing reads the output, so it must not fill its pipe.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return process;
    }
}
