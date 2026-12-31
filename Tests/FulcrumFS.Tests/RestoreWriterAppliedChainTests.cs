using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// Restores from chains that the apply of the library has written, whole and as an apply leaves them that something ended at any of its calls to the target.
[PrefixTestClass]
public sealed class RestoreWriterAppliedChainTests
{
    private static readonly Guid _kept = File(1);
    private static readonly Guid _deletedFirst = File(2);
    private static readonly Guid _deletedLast = File(3);
    private static readonly Guid _added = File(4);
    private static readonly Guid _resolved = File(5);
    private static readonly Guid _addedLast = File(6);
    private static readonly Guid _unresolvedLast = File(7);

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_OfAppliedRuns(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        Arrange(h);
        await h.MakeBaseAsync();
        await h.ApplyAllAsync();

        await ShouldRestoreAsync(h, 2, 3, live: [_kept], indeterminate: [_deletedFirst, _deletedLast, _added, _resolved, _addedLast, _unresolvedLast], 0);
        await ShouldRestoreAsync(h, 2, 2, live: [_kept, _deletedLast], indeterminate: [_deletedFirst, _added, _resolved], leftOut: 2);
        await ShouldRestoreAsync(h, 3, 3, live: [_kept, _added], indeterminate: [_deletedLast, _resolved, _addedLast, _unresolvedLast], leftOut: 1);
        await ShouldRestoreAsync(h, 4, 3, live: [_kept, _added, _resolved, _addedLast], indeterminate: [_unresolvedLast], leftOut: 2);
    }

    // The chain is as of one run or the other, and nothing of the later one is in a restore through the earlier.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_OfAnApplyThatEndedAtAnyOfItsCalls_IsThatOfAWholeRun(bool repeatsPuts)
    {
        await using var h = await CreateAsync();
        Arrange(h);

        var lastRuns = new List<long>();
        int leftOutOfPending = 0;
        int unfinished = 0;

        for (int end = 1; ; end++)
        {
            string at = $"the call {end}";
            await h.MakeBaseAsync(new FakeBackupTarget(end) { RepeatsPuts = repeatsPuts });
            await h.OpenOwnerAsync();
            await h.ShouldSucceedAsync(2, at);

            int calls = 0;
            h.Fake.Calling = _ =>
            {
                if (++calls == end)
                    h.Fake.CrashWriter(h.Address);

                return Task.CompletedTask;
            };

            await h.PassAsync(3);
            h.Fake.Calling = null;

            var destination = GetDestination(h);
            var result = await RestoreAsync(h, destination, 3, RestoreEnd.LiveRepositoryIsLost);
            lastRuns.Add(result.LastRun);

            if (result.LastRun is 2)
            {
                ShouldHave(h, destination, result, live: [_kept, _deletedLast, _added], indeterminate: [_resolved], at);
                unfinished += result.SizeCheck is RestoreSizeCheck.NotCheckedUnfinishedBackup ? 1 : 0;
                result.SizeCheck.ShouldBeOneOf([RestoreSizeCheck.Passed, RestoreSizeCheck.NotCheckedUnfinishedBackup], at);
                leftOutOfPending = Math.Max(leftOutOfPending, (int)result.LeftOutFiles - 1);
            }
            else
            {
                ShouldHave(h, destination, result, [_kept, _added], [_deletedLast, _resolved, _addedLast, _unresolvedLast], at);
                result.LeftOutFiles.ShouldBe(1, at);

                // Also where chain.info is one run behind, whose bytes are those of the manifest.
                result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed, at);
            }

            destination.Delete(recursive: true);

            if (calls < end)
                break;
        }

        lastRuns.ShouldBe(lastRuns.Order());
        lastRuns.Count(r => r is 2).ShouldBeGreaterThan(5);
        lastRuns.Count(r => r is 3).ShouldBeGreaterThan(2);

        // The two groups that the later run brings were in the chain before its manifest was.
        leftOutOfPending.ShouldBe(2);
        unfinished.ShouldBeGreaterThan(5);
    }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // A base and two runs after it.
    private static void Arrange(BackupApplyTestHarness h)
    {
        for (ushort i = 1; i <= 3; i++)
            h.AddToBase(i, $"$main.txt=base {i}", "thumb.txt=thumb");

        h.SetGroup(_added, RepoGroupPlace.Files, "$main.txt=added", "thumb.png=thumb", RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".png"));
        h.SetGroup(_resolved, RepoGroupPlace.Files, "$main.txt=resolved");
        h.SetGroup(_addedLast, RepoGroupPlace.Files, "$main.txt=added last", "thumb.txt=thumb");
        h.SetGroup(_unresolvedLast, RepoGroupPlace.Files, "$main.txt");

        h.Seal(ChangeSetLine.Added(_added), ChangeSetLine.Deleted(_deletedFirst), ChangeSetLine.Indeterminate(_resolved));

        h.Seal(
            ChangeSetLine.Added(_addedLast), ChangeSetLine.Deleted(_deletedLast), ChangeSetLine.Resolved(_resolved),
            ChangeSetLine.Indeterminate(_unresolvedLast));
    }

    private static IAbsoluteDirectoryPath GetDestination(BackupApplyTestHarness h) => h.Repo.Root.CombineDirectory("restored", PathOptions.None);

    private static async Task<RestoreResult> RestoreAsync(BackupApplyTestHarness h, IAbsoluteDirectoryPath destination, long firstRun, RestoreEnd end)
    {
        var writer = new RestoreWriter(h.Target, h.Address, firstRun, end, RestoreIdentity.Replace, destination);
        return await writer.RunAsync(CancellationToken.None);
    }

    private static async Task ShouldRestoreAsync(
        BackupApplyTestHarness h, long firstRun, long lastRun, Guid[] live, Guid[] indeterminate, long leftOut)
    {
        var destination = GetDestination(h);
        var result = await RestoreAsync(h, destination, firstRun, RestoreEnd.AtRun(lastRun));

        ShouldHave(h, destination, result, live, indeterminate, $"runs {firstRun} to {lastRun}");
        result.LeftOutFiles.ShouldBe(leftOut);
        result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
        destination.Delete(recursive: true);
    }

    private static void ShouldHave(
        BackupApplyTestHarness h, IAbsoluteDirectoryPath destination, RestoreResult result, Guid[] live, Guid[] indeterminate, string because)
    {
        var layout = new RepoLayout(destination);
        Guid[] all = [.. live, .. indeterminate];

        layout.ReadInfoFile().RepositoryId.ShouldBe(h.Address.RepositoryId);
        result.RestoredFiles.ShouldBe(all.Length, because);
        result.IndeterminateFiles.ShouldBe(indeterminate.Length, because);
        result.MissingFiles.ShouldBeEmpty(because);
        result.FileProblems.ShouldBeEmpty(because);
        result.Gaps.ShouldBeEmpty(because);

        Directory.EnumerateDirectories(layout.FilesDirectory.PathExport, "*", SearchOption.AllDirectories).Select(d => Path.GetFileName(d)!)
            .Where(n => n.Length is BackupText.IdLength).Select(Guid.Parse).ShouldBe(all, ignoreOrder: true, because);

        layout.Journal.LostDirectory.GetChildFiles().SelectMany(RestoreWriterTestHarness.ReadLostFile).ShouldBe(indeterminate, ignoreOrder: true, because);

        // The groups are those that the repository has, or has had, and hold nothing else.
        foreach (var file in all)
        {
            var directory = layout.GetGroupDirectory(file);
            var expected = h.Base.TryGetValue(file, out var group) ? group : ReadGroup(h.Layout.GetGroupDirectory(file));

            ReadGroup(directory).Files.ShouldBe(expected.Files, ignoreOrder: true, because);
        }
    }

    private static BackupGroupModel ReadGroup(IAbsoluteDirectoryPath directory)
    {
        return BackupGroupModel.Create([.. directory.GetChildFiles().Select(f => $"{f.Name}={System.IO.File.ReadAllText(f.PathExport)}")]);
    }
}
