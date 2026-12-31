using FulcrumFS.Backup;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// What a restore has flushed by the time that the info file gets its name, seen through DurableIO.Observer, and what a flush that fails does. These stand in for
// a power loss, which no test can bring about.
[PrefixTestClass]
[DoNotParallelize] // DurableIO.Observer is process-wide.
public sealed class RestoreWriterDurabilityTests
{
    [TestMethod]
    public async Task Restore_FlushesEverythingBeforeTheInfoFile()
    {
        await using var h = await CreateHarnessAsync();
        var flushes = new List<string>();
        int flushesAtTheEnd = -1;
        string[] entries = [];

        h.StepHook = (step, _) =>
        {
            if (step is RestoreStep.FilesCompleted)
            {
                flushesAtTheEnd = flushes.Count;
                entries = [.. Entries(h, h.Destination)];
            }
        };

        await ObserveAsync(h, flushes.Add, () => h.RestoreAsync(2, 2));

        // Each directory once more after the last thing was created in it, and each file but the lock file, which is empty.
        string[] before = [.. flushes[..flushesAtTheEnd]];
        string[] expected = [.. entries.Where(e => !e.EndsWith("fulcrumfs.lock", StringComparison.Ordinal))];

        expected.Count(e => e.EndsWith(".txt", StringComparison.Ordinal)).ShouldBe(5);
        expected.ShouldContain(e => e.StartsWith("repo/journal/lost/", StringComparison.Ordinal));
        expected.Except(["repo/temp", "repo/retained"]).ShouldBeSubsetOf([.. before.Select(Rename)]);
        before.ShouldContain(".");
        before.ShouldContain("repo");

        foreach (string file in expected.Where(e => e.EndsWith(".txt", StringComparison.Ordinal)))
        {
            // The group, its two shards and the files directory, each after what is in it.
            for (string path = file; path is not "repo/files"; path = Parent(path))
                Array.LastIndexOf(before, Parent(path)).ShouldBeGreaterThan(Array.LastIndexOf(before, path), path);
        }

        flushes[flushesAtTheEnd..].ShouldBe(["repo/fulcrumfs.info.tmp", "repo"]);

        // A lost file is flushed under its temporary name.
        string Rename(string path) => path.EndsWith(".tmp", StringComparison.Ordinal) && path.StartsWith("repo/journal/", StringComparison.Ordinal)
            ? expected.Single(e => e.EndsWith(".lost", StringComparison.Ordinal))
            : path;
    }

    // A directory on the way to the destination that the restore creates is durable by its parent, as the destination itself is.
    [TestMethod]
    public async Task Restore_FlushesTheParentsThatItCreates()
    {
        await using var h = await CreateHarnessAsync();
        var flushes = new List<string>();
        var destination = h.Owners.Root.CombineDirectory("a/b/repo", PathFormat.Universal);

        await ObserveAsync(
            h, flushes.Add, () => new RestoreWriter(h.Target, h.Chain.Address, 2, RestoreEnd.AtRun(2), RestoreIdentity.Replace, destination).RunAsync(default));

        flushes[..3].ShouldBe(["a/b", "a", "."]);
        flushes.ShouldContain("a/b/repo");
    }

    // Each flush in turn fails once.
    [TestMethod]
    public async Task Restore_FlushThatFails_LeavesNoRepository()
    {
        await using var h = await CreateHarnessAsync();

        for (int failing = 1; ; failing++)
        {
            int count = 0;

            void Fail(string path)
            {
                if (++count == failing)
                    throw new IOException("The flush failed.");
            }

            var restore = ObserveAsync(h, Fail, () => h.RestoreAsync(2, 2));
            await ((Task)restore).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (count < failing)
            {
                (await restore).RestoredFiles.ShouldBe(4);
                failing.ShouldBeGreaterThan(20);
                break;
            }

            (await Should.ThrowAsync<IOException>(() => restore)).Message.ShouldBe("The flush failed.");
            h.ShouldBeNoRepository();
            h.UseNewDestination();
        }
    }

    private static async Task<RestoreWriterTestHarness> CreateHarnessAsync()
    {
        var h = new RestoreWriterTestHarness(new FakeBackupTargetTestHost(new FakeBackupTarget(1) { KeepsChecksums = true }, null), hasChecksums: true);
        h.Chain.SetGroup("x", ("$main.txt", "main"), ("thumb.txt", "thumb"));

        await h.Chain.BaseAsync(1, ["x", "y", "z"]);
        await h.Chain.ApplyAsync(2, "A added");

        return h;
    }

    // Runs an action with each path under the root of the harness that is flushed meanwhile, relative to it.
    private static async Task<T> ObserveAsync<T>(RestoreWriterTestHarness h, Action<string> flushed, Func<Task<T>> action)
    {
        string root = h.Owners.Root.PathExport;

        DurableIO.Observer = path =>
        {
            string relative = Path.GetRelativePath(root, path).Replace('\\', '/').TrimEnd('/');

            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                flushed(relative);
        };

        try
        {
            return await action();
        }
        finally
        {
            DurableIO.Observer = null;
        }
    }

    private static IEnumerable<string> Entries(RestoreWriterTestHarness h, IAbsoluteDirectoryPath directory)
    {
        return Directory.EnumerateFileSystemEntries(directory.PathExport, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(h.Owners.Root.PathExport, p).Replace('\\', '/'));
    }

    private static string Parent(string path) => path[..path.LastIndexOf('/')];
}
