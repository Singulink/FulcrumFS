using System.Diagnostics;

namespace FulcrumFS;

// The readers of the info file that do not hold the repository lock, while the instance that holds it replaces the file: the open of a read-only instance and
// its enumeration, the dry run of an upgrade, and the look that an owner takes before it opens the lock file. On Windows the name is not there at some moments
// of such a rename, and an open can be denied. That moment is held by hand here, and hit by luck in the last test.
[PrefixTestClass]
public sealed class RepoInfoFileReplacementTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Readers_WhileTheInfoFileIsAway_WaitForIt(bool isDenied)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        var repositoryId = h.Layout.ReadInfoFile().RepositoryId;

        var layout = new RepoLayout(h.BaseDirectory) { InfoFileWait = _timeout };
        var opening = new RepoReadOnlyAccess(h.BaseDirectory) { Layout = { InfoFileWait = _timeout } };
        var enumerating = new RepoReadOnlyAccess(h.BaseDirectory) { Layout = { InfoFileWait = _timeout } };
        await enumerating.EnsureOpenAsync(TestContext.CancellationToken);

        await using var owner = h.NewOwner();
        owner.Layout.InfoFileWait = _timeout;

        List<Task> readers;

        using (RepoLockFile.Open(h.Layout.LockFilePath))
        {
            var putBack = TakeAway(h, isDenied);

            // What a dry run of an upgrade reads with is the first of these.
            readers =
            [
                Task.Run(() => layout.ReadAnyInfoFile().RepositoryId.ShouldBe(repositoryId)),
                Task.Run(() => opening.EnsureOpenAsync(TestContext.CancellationToken).AsTask()),
                Task.Run(async () => await enumerating.ReadFileFlagsAsync(TestContext.CancellationToken)),
                owner.OpenAsync(create: true),
            ];

            // This one only asks for the name, which is still there while access is denied.
            if (!isDenied)
                readers.Add(Task.Run(layout.PrepareForCreate));

            await Task.Delay(_shortWait, TestContext.CancellationToken);

            foreach (var reader in readers)
                reader.IsCompleted.ShouldBeFalse();

            putBack();
        }

        await Task.WhenAll(readers).WaitAsync(_timeout, TestContext.CancellationToken);

        opening.RepositoryId.ShouldBe(repositoryId);
        owner.RepositoryId.ShouldBe(repositoryId.ShouldNotBeNull());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Readers_OfAnInfoFileThatStaysAway_FailOnceTheWaitIsOver(bool isDenied)
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        var putBack = TakeAway(h, isDenied);

        var layout = new RepoLayout(h.BaseDirectory) { InfoFileWait = _shortWait };
        var stopwatch = Stopwatch.StartNew();

        if (isDenied)
            Should.Throw<IOException>(() => layout.ReadInfoFileOfAnyVersion()).ShouldNotBeOfType<DirectoryNotFoundException>();
        else
            Should.Throw<DirectoryNotFoundException>(() => layout.ReadInfoFileOfAnyVersion()).Message.ShouldContain("is not a FulcrumFS repository");

        stopwatch.Elapsed.ShouldBeGreaterThan(_shortWait / 2);

        if (!isDenied)
        {
            stopwatch.Restart();
            Should.Throw<InvalidOperationException>(layout.PrepareForCreate).Message.ShouldContain("does not belong to a repository");
            stopwatch.Elapsed.ShouldBeGreaterThan(_shortWait / 2);
        }

        putBack();
        layout.ReadInfoFile();
    }

    [TestMethod]
    public void Readers_OfADirectoryWithoutALockFile_DoNotWait()
    {
        var h = new RepoOwnerTestHarness();
        var layout = new RepoLayout(h.BaseDirectory) { InfoFileWait = TimeSpan.FromMinutes(5) };
        var stopwatch = Stopwatch.StartNew();

        Should.Throw<DirectoryNotFoundException>(() => layout.ReadInfoFileOfAnyVersion());
        layout.PrepareForCreate();

        File.WriteAllText(h.BaseDirectory.CombineFile("notes.txt", PathOptions.None).PathExport, "not a repository");
        Should.Throw<DirectoryNotFoundException>(() => layout.ReadInfoFileOfAnyVersion());
        Should.Throw<InvalidOperationException>(layout.PrepareForCreate);

        // A creation that was interrupted before the info file was written leaves a lock file, and is taken up without a wait.
        h.BaseDirectory.CombineFile("notes.txt", PathOptions.None).Delete();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
        layout.PrepareForCreate();

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1));
    }

    // Hits the moment by luck, about once in some thousand replacements.
    [TestMethod]
    public async Task Readers_WhileTheInfoFileIsReplacedAgainAndAgain_AlwaysFindTheRepository()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        var info = h.Layout.ReadInfoFile();
        int replaced = 0;

        using var lockFile = RepoLockFile.Open(h.Layout.LockFilePath);
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var replacing = Task.Run(() =>
        {
            while (!end.IsCancellationRequested)
            {
                try
                {
                    info.Write(h.BaseDirectory);
                    replaced++;
                }
                catch (IOException)
                {
                    // A reader has the file open.
                }
            }
        });

        Action[] reads =
        [
            () => FileRepo.DryRunUpgrade(h.BaseDirectory).IsNeeded.ShouldBeFalse(),
            () => new RepoLayout(h.BaseDirectory).PrepareForCreate(),
            () => new RepoReadOnlyAccess(h.BaseDirectory).EnsureOpenAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult(),
        ];

        var reading = reads.Select(read => Task.Run(() =>
        {
            while (!replacing.IsCompleted)
                read();
        }));

        await Task.WhenAll([replacing, .. reading]);
        replaced.ShouldBeGreaterThan(0);
    }

    // Takes the info file away, as it is at some moments of its replacement: the name is not there, or it is there and access to it is denied, as for a file
    // whose deletion is pending. Returns what puts the file back.
    private static Action TakeAway(RepoOwnerTestHarness h, bool isDenied)
    {
        var file = h.Layout.InfoFilePath;
        var away = h.Root.CombineFile("away", PathOptions.None);
        IDisposable? pending = null;

        if (isDenied)
        {
            File.Copy(file.PathExport, away.PathExport);
            pending = JournalTestSupport.DeleteAndKeepPending(file);
        }
        else
        {
            file.MoveTo(away);
        }

        return () =>
        {
            pending?.Dispose();
            away.MoveTo(file);
        };
    }
}
