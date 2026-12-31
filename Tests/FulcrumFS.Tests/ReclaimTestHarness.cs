using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// A repository with a backup policy whose runs are real and whose targets are scripted, for the tests of the reclaim: what a run deletes, seals and starts is what
// it is in an application, and a test says how far each target gets and what a reclaim finds of its chain.
internal sealed class ReclaimTestHarness : IAsyncDisposable
{
    private static readonly string[] _groupFiles = ["$main.txt", "thumbnail.jpg", "preview.webp"];

    private ReclaimTestHarness(BackupTargetWorkTestHarness targets)
    {
        Backup = targets;
        Run = RepoHousekeepingTestHarness.Over(targets.Repo, targets.Owner);
    }

    public BackupTargetWorkTestHarness Backup { get; }

    public RepoHousekeepingTestHarness Run { get; private set; }

    public ScriptedBackupTargetWork Work => Backup.Work;

    public RepoOwner Owner => Backup.Owner;

    public RepoBackupTargets Targets => Backup.Owner.BackupTargets;

    public RepoLayout Layout => Backup.Repo.Layout;

    public static Task<ReclaimTestHarness> OpenAsync(params string[] targets) => OpenAsync(null, targets);

    // A short access wait is for what the test makes run out.
    public static async Task<ReclaimTestHarness> OpenAsync(TimeSpan? accessWait, params string[] targets)
    {
        return new(await BackupTargetWorkTestHarness.OpenAsync(accessWait, targets));
    }

    // The same, with a chain for each target, whose base is at the run 1.
    public static Task<ReclaimTestHarness> OpenWithChainsAsync(params string[] targets) => OpenWithChainsAsync(null, targets);

    public static async Task<ReclaimTestHarness> OpenWithChainsAsync(TimeSpan? accessWait, params string[] targets)
    {
        var h = await OpenAsync(accessWait, targets);
        (await h.RunAsync()).SealedRun.ShouldBe(1);
        await h.SettleAsync();
        h.ChangeSets.ShouldBeEmpty();

        return h;
    }

    // Goes on in an instance of its own, as another process does.
    public async Task RestartAsync(Action? whileClosed = null)
    {
        await Owner.DisposeAsync();
        whileClosed?.Invoke();
        await Backup.OpenOwnerAsync();
        Run = RepoHousekeepingTestHarness.Over(Backup.Repo, Owner);
    }

    // A housekeeping run as an application calls it.
    public Task<FileRepoRunResult> RunAsync() => Run.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.Timeout);

    // A run, and everything that it brings about.
    public async Task<FileRepoRunResult> RunAndSettleAsync()
    {
        var result = await RunAsync();
        await SettleAsync();

        return result;
    }

    // Waits until no pass and no reclaim is under way. What the end of the one starts is started by the time that it is seen to have ended.
    public Task SettleAsync() => RepoOwnerTestHarness.WaitUntilAsync(() => IsIdle && !Targets.IsReclaiming && IsIdle);

    private bool IsIdle => Targets.GetStatuses().All(s => s.State is not (BackupTargetState.ApplyRunning or BackupTargetState.BaseRunning));

    // Files, each with a group of several files, whose deletion a transaction has committed.
    public async Task<Guid[]> DeleteFilesAsync(int count = 1)
    {
        var files = CreateFiles(count);
        await Run.CommittedAsync(deletes: files);

        return files;
    }

    public Guid[] CreateFiles(int count)
    {
        var files = new Guid[count];

        for (int i = 0; i < count; i++)
        {
            files[i] = NewFileId();
            CreateGroup(Layout.GetGroupDirectory(files[i]), files[i]);
        }

        return files;
    }

    public static void CreateGroup(IAbsoluteDirectoryPath group, Guid file)
    {
        group.Create();

        foreach (string name in _groupFiles)
            File.WriteAllText(group.CombineFile(name, PathOptions.None).PathExport, $"{name} of {file}");
    }

    // Whether the group of a file is in a tree of the repository with everything that it had.
    public bool IsWhole(Guid file)
    {
        return IsWhole(Layout.GetGroupDirectory(file)) || IsWhole(Layout.GetRetainedGroupDirectory(file));

        bool IsWhole(IAbsoluteDirectoryPath group)
        {
            try
            {
                return _groupFiles.All(name => File.ReadAllText(group.CombineFile(name, PathOptions.None).PathExport) == $"{name} of {file}");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
        }
    }

    public string WhereIs(Guid file) => Run.WhereIs(file);

    public void ShouldBeRetained(params Guid[] files)
    {
        foreach (var file in files)
            (WhereIs(file), IsWhole(file)).ShouldBe(("retained", true));
    }

    public void ShouldBeGone(params Guid[] files)
    {
        foreach (var file in files)
            WhereIs(file).ShouldBe("gone");
    }

    // The groups that are in the retained directory, whatever names them.
    public List<Guid> RetainedGroups
    {
        get {
            var names = Directory.EnumerateDirectories(Layout.RetainedDirectory.PathExport, "*", SearchOption.AllDirectories).Select(d => Path.GetFileName(d)!);
            return [.. names.Where(n => Guid.TryParse(n, out _)).Select(Guid.Parse)];
        }
    }

    // The numbers of the change sets that are there.
    public List<long> ChangeSets => [.. SealedChangeSets.FileNames(Layout).Where(n => n.EndsWith(".changes", StringComparison.Ordinal)).Select(n => long.Parse(n[..10]))];

    // The Q lines of the carry.
    public List<(Guid File, long Run)> ReportedDeletions
    {
        get { return [.. Run.CarryLines().Where(l => l.Kind is JournalSegmentLineKind.ReportedDeletion).Select(l => (l.FileGuid, l.Run))]; }
    }

    public string[] TempEntries => Layout.TempDirectory.Exists ? [.. Layout.TempDirectory.GetChildEntries().Select(e => e.Name)] : [];

    // Has the chain of a target be one that does not match its cursor, or in order again.
    public void SetChainMismatch(string targetId, bool isMismatched = true)
    {
        Work.ChainCheck = (id, _, _) =>
            isMismatched && id == targetId ? throw new BackupTargetStoppedException("The chain is that of another history.") : Task.CompletedTask;
    }

    // Holds the reclaim up at a step, the first time that it gets there, until the gate is opened. It waits on the thread it runs on.
    public RepoOwnerTestHarness.Gate HoldReclaimAt(BackupReclaimStep where)
    {
        var gate = new RepoOwnerTestHarness.Gate();
        int reached = 0;

        Targets.ReclaimHook = (step, _) =>
        {
            if (step == where && Interlocked.Increment(ref reached) is 1)
                gate.Enter();
        };

        return gate;
    }

    // Has the next check of the chain of a target not answer, whatever becomes of its token, until it is released. The other chains are in order.
    public HeldCheck HoldCheck(string targetId)
    {
        var held = new HeldCheck();
        Work.ChainCheck = (id, _, _) => id == targetId ? held.EnterAsync() : Task.CompletedTask;

        return held;
    }

    // Makes the move of a group out of the retained directory fail as it does when something holds a file of it open, until the returned object is disposed.
    public IDisposable HoldRetained(params Guid[] files)
    {
        var groups = Owner.Groups;

        groups.MovingRetainedHook = moving =>
        {
            if (files.Contains(moving))
                throw new IOException("Something holds a file of the group open.");
        };

        return new Release(() => groups.MovingRetainedHook = null);
    }

    public ValueTask DisposeAsync() => Backup.DisposeAsync();

    internal sealed class HeldCheck
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task EnteredAsync() => _entered.Task.WaitAsync(RepoOwnerTestHarness.Timeout);

        public void Release() => _released.TrySetResult();

        public void Fail(Exception exception) => _released.TrySetException(exception);

        public Task EnterAsync()
        {
            _entered.TrySetResult();
            return _released.Task;
        }
    }

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
