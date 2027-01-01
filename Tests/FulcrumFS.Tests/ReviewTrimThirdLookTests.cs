using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The last look of a review at the trim of one chain. Every test says what holds, and those named as a limit say what is accepted.
[PrefixTestClass]
public sealed class ReviewTrimThirdLookTests
{
    private static readonly Guid _kept = File(1);
    private static readonly Guid _deleted = File(2);
    private static readonly Guid _added = File(4);

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    private static DateTime DueOf(long run) => Times(run).SealedAt + Policy.Retention;

    private static async Task<BackupTrimResult> TrimAsync(BackupApplyTestHarness h, DateTime now)
    {
        var options = new BackupTrimOptions { LookAtTime = (_, _) => new(new CheckedTime(now, 0, BackupTimeValidation.SystemClock)) };

        return (await BackupChainTrim.TrimChainAsync(
            h.Fake.AsService, h.Address, options, waitsForLease: false, TimeProvider.System, workDirectory: null, default)).ShouldNotBeNull();
    }

    private static async Task<(RestoreResult Result, Guid[] Files)> RestoreAsync(BackupApplyTestHarness h, long first, long last)
    {
        var destination = h.Repo.Root.CombineDirectory($"restored_{Guid.NewGuid():N}", PathOptions.None);
        var result = await new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, destination).RunAsync(default);

        return (result,
        [
            .. Directory.EnumerateDirectories(new RepoLayout(destination).FilesDirectory.PathExport, "*", SearchOption.AllDirectories)
                .Select(d => Path.GetFileName(d)!).Where(n => n.Length is BackupText.IdLength).Select(Guid.Parse),
        ]);
    }

    // The runs 2 and 4 report the deletion of a file, and the apply of the run 4 ends before its manifest. The run 2 is trimmed then, and the group with it, which the
    // repository still has.
    private static async Task<BackupApplyTestHarness> ArrangeTrimmedBetweenTwoAttemptsAsync(BackupTargetContent content = BackupTargetContent.AllFiles)
    {
        var h = await CreateAsync(content: content);
        h.AddToBase(1, "$main.txt=kept");
        h.AddToBase(2, "$main.txt=deleted", "thumb.txt=thumb");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=thumb");
        h.Seal(ChangeSetLine.Deleted(_deleted));
        h.Seal();
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.OutOfSpace) { Key = BackupChainLayout.GetManifestKey(4) });
        (await h.PassAsync(4)).State.ShouldBe(BackupTargetState.Failed);
        await TrimAsync(h, DueOf(2));

        return h;
    }

    // --- The change sets of the trimmed runs ---

    // The target has the run 2 for long, and nothing else of the apply needs its change set. If that cannot be read, as on a damaged part of a disk, it counts as one that
    // does not report the deletion, and the passes go on. A chain of deleted files only does not look at it.
    [TestMethod]
    [DataRow(BackupTargetContent.AllFiles)]
    [DataRow(BackupTargetContent.DeletedFilesOnly)]
    public async Task OldChangeSetThatCannotBeRead_DoesNotStopTheTarget(BackupTargetContent content)
    {
        await using var h = await ArrangeTrimmedBetweenTwoAttemptsAsync(content);
        string changeSet = h.Repo.Layout.Backup.GetChangeSetFile(2).PathExport;

        await using (new FileStream(changeSet, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            for (int i = 0; i < 2; i++)
            {
                var status = await h.PassAsync(4);
                TestContext.WriteLine($"{status.State}: {status.Failure?.GetType().Name} {status.Failure?.Message}");
            }

            h.Status.State.ShouldBe(BackupTargetState.UpToDate);
        }
    }

    // What the remarks give as a limit: without the change set the copy has no add. It is an orphan to a restore that ends before the run, and no file is lost.
    [TestMethod]
    public async Task Limit_TrimmedGroupWhoseChangeSetIsGone_LooksLiveBeforeItsSecondReport()
    {
        await using var h = await ArrangeTrimmedBetweenTwoAttemptsAsync();
        h.Repo.Layout.Backup.GetChangeSetFile(2).Delete();
        await h.ShouldSucceedAsync(4);

        ManifestOf(await h.ReadChainAsync(), 4).Lines.Select(l => l.Kind).ShouldBe([ManifestLineKind.Deleted]);
        (await RestoreAsync(h, 3, 3)).Files.ShouldBe([_kept, _deleted], ignoreOrder: true);
        var (result, files) = await RestoreAsync(h, 5, 4);
        (result.SizeCheck, files.ShouldHaveSingleItem()).ShouldBe((RestoreSizeCheck.Passed, _kept));
    }

    // --- The size that says that a copy is whole ---

    // A limit: the apply ended between the data files of a group and its alias, which is empty. The repository then lost the group. The chain has as many bytes as were
    // planned, so its copy counts as whole, and the variant that it lacks is not reported.
    [TestMethod]
    public async Task Limit_CopyThatLacksAnEmptyEntry_IsNotReported()
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=kept");
        string alias = RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".txt");
        h.SetGroup(_added, RepoGroupPlace.Retained, "$main.txt=added", "thumb.txt=thumb", alias);
        h.Seal(ChangeSetLine.Deleted(_added));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Key = $"{BackupChainLayout.GetGroupKey(_added)}/{alias}" });
        (await h.PassAsync(2)).State.ShouldBe(BackupTargetState.Failed);
        GroupsOf(await h.ReadChainAsync())[_added].Names.ShouldBe(["$main.txt", "thumb.txt"]);

        h.RemoveGroup(_added);
        h.DrainDamage().ShouldBeEmpty();
        await h.ShouldSucceedAsync(2);
        h.DrainDamage().ShouldBeEmpty();
        GroupsOf(await h.ReadChainAsync())[_added].Names.ShouldBe(["$main.txt", "thumb.txt"]);
    }

    // --- The way out where the manifest of an interrupted trim cannot be read ---

    [TestMethod]
    public async Task ManifestOfAnInterruptedTrimThatStaysUnreadable_IsNamed_AndTheTargetGoesOnOnceItIsDeleted()
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=kept");
        h.AddToBase(2, "$main.txt=deleted");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted");
        h.Seal(ChangeSetLine.Deleted(_deleted));
        h.Seal();
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        h.Fake.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = $"{BackupChainLayout.GetGroupKey(_deleted)}/$main.txt" });
        (await TrimAsync(h, DueOf(2))).FailedDeletions.ShouldBe(1);

        string key = BackupChainLayout.GetManifestKey(2);
        h.Fake.Fail(new(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable) { Key = key, Times = int.MaxValue });
        var status = await h.PassAsync(3);
        status.State.ShouldBe(BackupTargetState.Failed);
        status.Failure!.Message.ShouldContain(key);

        await using (var writer = await h.Fake.AsService.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, default))
        {
            await writer.DeleteAsync([key], default);
            await writer.FlushAsync(default);
        }

        // What the remarks say that it costs: the file is back as a live one, and the chain holds more than it records.
        await h.ShouldSucceedAsync(3);
        var (result, files) = await RestoreAsync(h, 3, 3);
        files.ShouldBe([_kept, _deleted], ignoreOrder: true);
        (result.SizeCheck, result.Gaps.Count, result.MissingFiles.Count).ShouldBe((RestoreSizeCheck.MoreThanRecorded, 0, 0));
    }
}
