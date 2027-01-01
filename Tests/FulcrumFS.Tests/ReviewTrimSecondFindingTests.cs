using System.Text;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The second look of a review at the trim of one chain. A test whose name begins with "Limit" shows what happens where something is known not to hold, which the
// remarks of BackupChainTrim and BackupContentRules say as well. Every other one says what holds.
[PrefixTestClass]
public sealed class ReviewTrimSecondFindingTests
{
    private static readonly Guid _kept = File(1);
    private static readonly Guid _deleted = File(2);
    private static readonly Guid _other = File(3);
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

    private static async Task<long> SumBytesAsync(BackupApplyTestHarness h) => GroupsOf(await h.ReadChainAsync()).Values.Sum(Size);

    private async Task<(RestoreResult Result, Guid[] Files)> RestoreAsync(BackupApplyTestHarness h, long first, long last)
    {
        var destination = h.Repo.Root.CombineDirectory($"restored_{Guid.NewGuid():N}", PathOptions.None);
        var result = await new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, destination).RunAsync(default);

        TestContext.WriteLine(
            $"runs {first} to {last}: {result.SizeCheck}, {result.MissingBytes} bytes, {result.MissingFiles.Count} files missing, " +
            $"{result.PossiblyMissingFiles.Count} possibly missing");

        return (result,
        [
            .. Directory.EnumerateDirectories(new RepoLayout(destination).FilesDirectory.PathExport, "*", SearchOption.AllDirectories)
                .Select(d => Path.GetFileName(d)!).Where(n => n.Length is BackupText.IdLength).Select(Guid.Parse),
        ]);
    }

    private static async Task<BackupApplyTestHarness> ArrangeAsync(BackupTargetContent content = BackupTargetContent.AllFiles)
    {
        var h = await CreateAsync(content: content);
        h.AddToBase(1, "$main.txt=kept");
        h.AddToBase(2, "$main.txt=deleted", "thumb.txt=thumb");
        h.AddToBase(3, "$main.txt=other");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=thumb");
        h.Seal(ChangeSetLine.Deleted(_deleted));

        return h;
    }

    // Has the pass through a run fail once everything is copied and before its manifest is committed.
    private static async Task FailBeforeManifestAsync(BackupApplyTestHarness h, long run)
    {
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.OutOfSpace) { Key = BackupChainLayout.GetManifestKey(run) });
        (await h.PassAsync(run)).State.ShouldBe(BackupTargetState.Failed);
    }

    private static async Task DeleteFromChainAsync(BackupApplyTestHarness h, string key)
    {
        await using var writer = await h.Fake.AsService.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, default);
        await writer.DeleteAsync([key], default);
        await writer.FlushAsync(default);
    }

    // --- A deletion that three runs report, where a trim through the first comes before the apply of the third, and one through the second after it ---

    // The copy that the third run brings again goes with the second run, whose manifest names the file as well. The manifest of the third says that the chain got it, so a
    // restore gives the file as missing. Its deletion has expired, and the bytes are exact.
    [TestMethod]
    public async Task Limit1_CopyThatAnEarlierReportOfTheSameDeletionTakesAway_IsGivenAsMissing()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.Deleted(_deleted));
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        await TrimAsync(h, DueOf(2));
        await h.ShouldSucceedAsync(4);
        await TrimAsync(h, DueOf(3));

        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
        var result = (await RestoreAsync(h, 4, 4)).Result;
        (result.SizeCheck, result.MissingFiles.ShouldHaveSingleItem().Guid).ShouldBe((RestoreSizeCheck.Passed, _deleted));
    }

    // --- The add that a resumed apply puts into its plan ---

    // The apply copies the group again, and ends before its manifest. Every target has the run 2, so the repository destroys the group. The chain has all of it, so
    // nothing is missing, whatever the add in the plan says.
    [TestMethod]
    public async Task SecondFinding2_GroupThatAResumedApplyHasCopiedAgain_IsNotReportedAsMissingOnceItIsReclaimed()
    {
        await using var h = await ArrangeAsync();
        h.Seal();
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        await FailBeforeManifestAsync(h, 4);
        await TrimAsync(h, DueOf(2));
        await FailBeforeManifestAsync(h, 4);
        GroupsOf(await h.ReadChainAsync())[_deleted].Files.Count.ShouldBe(2);

        h.RemoveGroup(_deleted);
        h.DrainDamage().ShouldBeEmpty();
        await h.ShouldSucceedAsync(4);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
        h.DrainDamage().ShouldBeEmpty();
    }

    // The same, but a file of the copy is gone from the chain when the repository has destroyed the group. That is a loss, and the chain has less than the plan says.
    [TestMethod]
    public async Task GroupThatAResumedApplyHasCopiedAgain_AndThatIsNotWholeAnyMore_IsReported()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await FailBeforeManifestAsync(h, 3);
        await TrimAsync(h, DueOf(2));
        await FailBeforeManifestAsync(h, 3);
        await DeleteFromChainAsync(h, $"{BackupChainLayout.GetGroupKey(_deleted)}/thumb.txt");

        h.RemoveGroup(_deleted);
        h.DrainDamage().ShouldBeEmpty();
        await h.ShouldSucceedAsync(3);
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(_deleted))]);
    }

    // For every span, with the group trimmed between the two halves and copied again: the file was deleted before all of them, and is never live.
    [TestMethod]
    public async Task AddOfAResumedApply_IsRightForEverySpan()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.Deleted(_other));
        h.SetGroup(_other, RepoGroupPlace.Retained, "$main.txt=other");
        h.Seal(ChangeSetLine.Deleted(_deleted));
        h.Seal();
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        await FailBeforeManifestAsync(h, 4);
        await TrimAsync(h, DueOf(2));
        await h.ShouldSucceedAsync(5);

        // The database is asked about the file where its second report is in the span.
        (await RestoreAsync(h, 3, 3)).Files.ShouldBe([_kept, _other], ignoreOrder: true);
        (await RestoreAsync(h, 3, 4)).Files.ShouldBe([_kept, _other, _deleted], ignoreOrder: true);
        (await RestoreAsync(h, 4, 4)).Files.ShouldBe([_kept, _deleted], ignoreOrder: true);
        (await RestoreAsync(h, 5, 5)).Files.ShouldBe([_kept]);
        (await RestoreAsync(h, 6, 5)).Files.ShouldBe([_kept]);
        (await RestoreAsync(h, 3, 5)).Result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
    }

    // The chain has lost the group between the two halves, and no trim has anything to do with it: this run is the first that reports the deletion. So the
    // copy that is made again gets no add, and serves a restore to an earlier run.
    [TestMethod]
    public async Task SecondFinding3_GroupThatTheChainHasLost_IsNotTakenForATrimmedOne()
    {
        await using var h = await ArrangeAsync();
        h.Seal();
        h.Seal(ChangeSetLine.Deleted(_other));
        h.SetGroup(_other, RepoGroupPlace.Retained, "$main.txt=other");
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        await FailBeforeManifestAsync(h, 4);
        await TrimAsync(h, DueOf(2));

        await DeleteFromChainAsync(h, $"{BackupChainLayout.GetGroupKey(_other)}/$main.txt");

        await h.ShouldSucceedAsync(4);
        (await RestoreAsync(h, 3, 3)).Files.ShouldBe([_kept, _other], ignoreOrder: true);
    }

    // Only a deletion in the change set of a trimmed run says that a trim has removed the group. One that reports a changed variant does not, and one that is damaged
    // says nothing and is no obstacle.
    [TestMethod]
    public async Task GroupThatTheChainHasLost_IsNotTakenForATrimmedOne_ForAChangedVariantOrADamagedChangeSet()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.VariantChanged(_other, "thumb"));
        h.Seal();
        h.Seal(ChangeSetLine.Deleted(_other));
        h.SetGroup(_other, RepoGroupPlace.Retained, "$main.txt=other");
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(4);
        await FailBeforeManifestAsync(h, 5);
        (await TrimAsync(h, DueOf(3))).TrimmedManifests.ShouldBe(3);
        await DeleteFromChainAsync(h, $"{BackupChainLayout.GetGroupKey(_other)}/$main.txt");
        System.IO.File.WriteAllText(h.Repo.Layout.Backup.GetChangeSetFile(2).PathExport, "damaged");

        await h.ShouldSucceedAsync(5);
        (await RestoreAsync(h, 4, 4)).Files.ShouldBe([_kept, _other], ignoreOrder: true);
    }

    // --- A plan that the trim has gone by, and that the next apply cannot ---

    // The trim has left the group among the bytes for the apply to take off. But the plan is damaged by then, and the new one finds nothing of the group: the total stays too
    // high by it.
    [TestMethod]
    public async Task Limit4_PlanThatIsDamagedAfterATrimHasGoneByIt_LeavesTheBytesTooHigh()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await FailBeforeManifestAsync(h, 3);
        h.RemoveGroup(_deleted);
        (await TrimAsync(h, DueOf(2))).TrimmedManifests.ShouldBe(2);

        h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(3), Encoding.UTF8.GetBytes("damaged"));
        await h.ShouldSucceedAsync(3);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h) + "deletedthumb".Length);
        (await RestoreAsync(h, 4, 3)).Result.SizeCheck.ShouldBe(RestoreSizeCheck.BytesMissing);
    }

    // --- What a restore says beside a manifest that a trim has left ---

    // The manifest of the run 2 is left for a key that could not be deleted. It is also the only one that names a file which the run added and which the chain has lost.
    // Something has to say so: with an unfinished apply beside it the sizes are not compared.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SecondFinding5_FileThatOnlyAManifestOfATrimmedRunNames_AndThatIsLost_IsSaid(bool hasPendingPlan)
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=kept");
        h.AddToBase(2, "$main.txt=deleted", "thumb.txt=thumb");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=thumb");
        h.SetGroup(_added, RepoGroupPlace.Files, "$main.txt=added");
        h.Seal(ChangeSetLine.Deleted(_deleted), ChangeSetLine.Added(_added));
        h.Seal(ChangeSetLine.VariantChanged(_kept, "thumb"));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);

        if (hasPendingPlan)
            await FailBeforeManifestAsync(h, 3);

        string key = $"{BackupChainLayout.GetGroupKey(_deleted)}/$main.txt";
        h.Fake.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = key });
        (await TrimAsync(h, DueOf(2))).FailedDeletions.ShouldBe(1);

        await DeleteFromChainAsync(h, $"{BackupChainLayout.GetGroupKey(_added)}/$main.txt");

        var (result, _) = await RestoreAsync(h, 3, 2);
        result.MissingFiles.Concat(result.PossiblyMissingFiles).Select(f => f.Guid).ShouldBe([_added]);
    }

    // --- A chain of deleted files only ---

    // The chain had the group from the run 2, whose trim removed it between the two halves of the apply, and the repository has destroyed it since every target had it.
    // The plan does not say whether the chain had the group, so it is reported as missing. The bytes are exact.
    [TestMethod]
    public async Task Limit6_DeletedFilesOnly_GroupThatWasTrimmedAndReclaimed_IsReportedAsMissing()
    {
        await using var h = await ArrangeAsync(BackupTargetContent.DeletedFilesOnly);
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await FailBeforeManifestAsync(h, 3);
        await TrimAsync(h, DueOf(2));
        h.RemoveGroup(_deleted);
        h.DrainDamage().ShouldBeEmpty();
        await h.ShouldSucceedAsync(3);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(_deleted))]);
    }

    // No interruption at all: the chain gets the group again with the second report, and only a D of that run says anything of it. To a restore that ends before it, the
    // file is one that was deleted later, and was live.
    [TestMethod]
    public async Task Limit7_DeletedFilesOnly_GroupThatComesBackAfterItsTrim_LooksLiveBeforeItsSecondReport()
    {
        await using var h = await ArrangeAsync(BackupTargetContent.DeletedFilesOnly);
        h.Seal();
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        await TrimAsync(h, DueOf(2));
        await h.ShouldSucceedAsync(4);

        var chain = await h.ReadChainAsync();
        TestContext.WriteLine(string.Join(", ", ManifestOf(chain, 4).Lines.Select(l => $"{l.Kind} {l.Run}")));
        var records = default(RestoreFileRecords);
        var span = new RestoreSpan(3, 3);

        foreach (var line in ManifestOf(chain, 4).Lines)
            records.Add(line, span);

        records.GetOutcome(span, isMarked: false).ShouldBe(RestoreOutcome.Live);
    }
}
