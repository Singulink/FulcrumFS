using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What a review of the trim of one chain found. Each finding is settled, and every test says what holds.
[PrefixTestClass]
public sealed class ReviewTrimFindingTests
{
    private static readonly Guid _kept = File(1);
    private static readonly Guid _deleted = File(2);
    private static readonly Guid _added = File(4);

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    private static DateTime DueOf(long run) => Times(run).SealedAt + Policy.Retention;

    private static string MainKey => $"{BackupChainLayout.GetGroupKey(_deleted)}/$main.txt";

    private static async Task<BackupTrimResult> TrimAsync(BackupApplyTestHarness h, DateTime now)
    {
        var options = new BackupTrimOptions { LookAtTime = (_, _) => new(new CheckedTime(now, 0, BackupTimeValidation.SystemClock)) };

        return (await BackupChainTrim.TrimChainAsync(
            h.Fake.AsService, h.Address, options, waitsForLease: false, TimeProvider.System, workDirectory: null, default)).ShouldNotBeNull();
    }

    private static async Task<long> SumBytesAsync(BackupApplyTestHarness h) => GroupsOf(await h.ReadChainAsync()).Values.Sum(Size);

    private static async Task<RestoreResult> RestoreAsync(BackupApplyTestHarness h, long first, long last)
    {
        var destination = h.Repo.Root.CombineDirectory($"restored_{Guid.NewGuid():N}", PathOptions.None);
        return await new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, destination).RunAsync(default);
    }

    // The run 2 deletes the file, and the run 3 has nothing but a V line of it: its touch was left by a run that ended between its carry and its touched groups, or was
    // written after that run had listed the touches. RepoReport gives the line for a group that is in the retained directory, without a D beside it.
    private static async Task<BackupApplyTestHarness> ArrangeAsync(bool hasOtherFile = true)
    {
        var h = await CreateAsync();

        if (hasOtherFile)
            h.AddToBase(1, "$main.txt=kept");

        h.AddToBase(2, "$main.txt=deleted", "thumb.txt=thumb");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=thumb");
        h.Seal(ChangeSetLine.Deleted(_deleted));

        return h;
    }

    // --- A variant line of a file whose deletion an earlier run reported ---

    // Why the report goes on giving a V line alone for a file whose deletion an earlier run has reported. That run could not list the touches, for a moment, and says only
    // that the file was deleted. The apply of that leaves a variant as it is in the chain that has the same name and length, since nothing says that it has changed.
    [TestMethod]
    public async Task VariantLineAfterTheDeletion_IsAllThatSaysThatAVariantHadChangedBeforeIt()
    {
        await using (var h = await RepoHousekeepingTestHarness.CreateUnderPolicyAsync())
        {
            var changeSets = new SealedChangeSets(h);
            var file = h.CreateFile();
            h.Layout.Touched.TryCreate(TouchMarker.ForVariant(file, "thumb"));
            await h.CommittedAsync(adds: 0, file);

            string directory = Path.TrimEndingDirectorySeparator(h.Layout.Touched.Directory.PathExport);
            h.At(RepoHousekeepingStep.ClosedSegmentFlushed, () => Directory.Move(directory, directory + "-away"));
            h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => Directory.Move(directory + "-away", directory));
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            changeSets.Last.ShouldBe([ChangeSetLine.Deleted(file)]);

            h.At(RepoHousekeepingStep.ClosedSegmentFlushed, () => { });
            h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => { });
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            changeSets.Last.ShouldBe([ChangeSetLine.VariantChanged(file, "thumb")]);
        }

        await using var chain = await CreateAsync();
        chain.AddToBase(2, "$main.txt=deleted", "thumb.txt=before");
        chain.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=after!");
        chain.Seal(ChangeSetLine.Deleted(_deleted));
        chain.Seal(ChangeSetLine.VariantChanged(_deleted, "thumb"));
        await chain.MakeBaseAsync();
        await chain.OpenOwnerAsync();
        await chain.ShouldSucceedAsync(2);
        GroupsOf(await chain.ReadChainAsync())[_deleted].Files["thumb.txt"].ShouldBe("before");
        await chain.ShouldSucceedAsync(3);
        GroupsOf(await chain.ReadChainAsync())[_deleted].Files["thumb.txt"].ShouldBe("after!");
    }

    // The apply of the run 3 ended for want of space after it had committed its plan. The plan has noted the size of the group, and has no record of it, so the trim does
    // not see that it is held: the bytes of the group are subtracted by the trim and again by the apply.
    [TestMethod]
    public async Task Finding1_PlanWithOnlyAVariantLineOfAnExpiredFile_KeepsTheBytesExact()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.VariantChanged(_deleted, "thumb"), ChangeSetLine.Added(_added));
        h.SetGroup(_added, RepoGroupPlace.Files, "$main.txt=added");
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);

        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Key = $"{BackupChainLayout.GetGroupKey(_added)}/$main.txt" });
        (await h.PassAsync(3)).State.ShouldBe(BackupTargetState.Failed);

        // Every target has the run 2, so the group is reclaimed.
        h.RemoveGroup(_deleted);
        var result = await TrimAsync(h, DueOf(2));
        TestContext.WriteLine($"held: {result.RunHeldByApply}, trimmed: {result.TrimmedManifests}");
        await h.ShouldSucceedAsync(3);

        var restored = await RestoreAsync(h, 3, 3);
        TestContext.WriteLine($"recorded {(await h.ReadInfoAsync()).Bytes}, held {await SumBytesAsync(h)}, {restored.SizeCheck}");

        // A later trim through everything.
        await TrimAsync(h, DueOf(3));
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // The same without any interruption: the run 2 was trimmed before the run 3 is applied, and another target keeps the group in the repository. The apply copies the
    // group again and records neither an add nor a deletion, so nothing names it: it stays for good, and every restore gives the file as live.
    [TestMethod]
    public async Task Finding2_VariantLineOfAFileThatWasTrimmed_DoesNotBringItBackForGood()
    {
        await using var h = await ArrangeAsync();
        h.Seal(ChangeSetLine.VariantChanged(_deleted, "thumb"));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await TrimAsync(h, DueOf(2));
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([_kept]);

        await h.ShouldSucceedAsync(3);
        ManifestOf(await h.ReadChainAsync(), 3).Lines.ShouldBeEmpty();
        await TrimAsync(h, DueOf(1000));
        var restored = await RestoreAsync(h, 4, 3);
        TestContext.WriteLine($"{restored.RestoredFiles} files, {restored.IndeterminateFiles} of them indeterminate, {restored.SizeCheck}");
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([_kept]);
    }

    // --- A plan, or a manifest that a trim left, that cannot be read for a moment ---

    private static void SealRepeatedDeletion(BackupApplyTestHarness h)
    {
        h.Seal(ChangeSetLine.Deleted(_deleted), ChangeSetLine.Added(_added));
        h.SetGroup(_added, RepoGroupPlace.Files, "$main.txt=added");
    }

    // The trim takes a plan that it cannot read for a damaged one, which the next apply replaces. But it is whole, and the apply goes on by it.
    [TestMethod]
    public async Task Finding3_PlanThatCannotBeReadForAMoment_HoldsItsRunAllTheSame()
    {
        await using var h = await ArrangeAsync();
        SealRepeatedDeletion(h);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);

        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Key = $"{BackupChainLayout.GetGroupKey(_added)}/$main.txt" });
        (await h.PassAsync(3)).State.ShouldBe(BackupTargetState.Failed);

        var failure = new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable) { Key = BackupChainLayout.GetPlanKey(3), Times = int.MaxValue };
        h.Fake.Fail(failure);
        var result = await TrimAsync(h, DueOf(2));
        h.Fake.Stop(failure);
        TestContext.WriteLine($"held: {result.RunHeldByApply}, trimmed: {result.TrimmedManifests}, damaged: {string.Join(' ', result.DamagedRuns.Select(r => r.Run))}");

        await h.ShouldSucceedAsync(3);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // A target of this library, and not one that trims itself: the pass could not read the manifest that an interrupted trim left, goes on without a word, and copies
    // the group again. The next trim reads the manifest and deletes the copy.
    [TestMethod]
    public async Task Finding4_ManifestOfAnInterruptedTrimThatCannotBeReadForAMoment_DoesNotCostTheNextCopy()
    {
        await using var h = await ArrangeAsync();
        SealRepeatedDeletion(h);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await InterruptTrimAsync(h);

        var failure = new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable)
        {
            Key = BackupChainLayout.GetManifestKey(2),
            Times = int.MaxValue,
        };

        h.Fake.Fail(failure);
        var status = await h.PassAsync(3);
        h.Fake.Stop(failure);
        TestContext.WriteLine($"{status.State}");
        await h.ShouldSucceedAsync(3);
        await TrimAsync(h, DueOf(2));

        var restored = await RestoreAsync(h, 3, 3);
        TestContext.WriteLine($"{restored.SizeCheck}, {restored.MissingBytes} bytes and {restored.MissingFiles.Count} files are missing");
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // And with a key that could not be deleted for a while, such as one under a lock of the bucket or a file that something holds open.
    [TestMethod]
    public async Task Finding4_KeyThatCannotBeDeletedForAWhile_DoesNotCostTheNextCopy()
    {
        await using var h = await ArrangeAsync();
        SealRepeatedDeletion(h);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);

        var failure = new FakeBackupFailure(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = MainKey, Times = int.MaxValue };
        h.Fake.Fail(failure);
        (await TrimAsync(h, DueOf(2))).FailedDeletions.ShouldBe(1);
        await h.ShouldSucceedAsync(3);
        h.Fake.Stop(failure);
        await TrimAsync(h, DueOf(2));

        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // What the drift can come to beyond a wrong report: a chain with nothing else in it cannot be restored from at all.
    [TestMethod]
    public async Task Finding4_ChainWithNothingElse_CanStillBeRestoredAfterTheDrift()
    {
        await using var h = await ArrangeAsync(hasOtherFile: false);
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync(new FakeBackupTarget(1) { IsTrimmingItself = true });
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await InterruptTrimAsync(h);
        await h.ShouldSucceedAsync(3);
        await TrimAsync(h, DueOf(3));
        TestContext.WriteLine($"recorded {(await h.ReadInfoAsync()).Bytes}, held {await SumBytesAsync(h)}");

        // The empty span at the end, in which the file is not.
        (await RestoreAsync(h, 4, 3)).SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
    }

    private static async Task InterruptTrimAsync(BackupApplyTestHarness h)
    {
        await TrimAsync(h, DueOf(2));
        var header = new ManifestHeader(h.Address.ChainId, Reference(2), 2, Reference(1), Times(2));
        await h.CommitAsync(BackupChainLayout.GetManifestKey(2), RestoreTestHarness.Write(header, [ManifestLine.Deleted(2, _deleted, 12)]));
    }

    // --- Bytes that were never counted ---

    // An entry with a name that no backup puts, as a file browser leaves one in a directory. It is not in the bytes of the chain, and a restore does not count it.
    [TestMethod]
    public async Task Finding5_EntryThatNoBackupPut_IsNotSubtracted()
    {
        await using var h = await ArrangeAsync();
        h.Seal();
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);
        h.Fake.SetObject(h.Address, $"{BackupChainLayout.GetGroupKey(_deleted)}/$other.txt", new byte[3]);
        RepoGroupEntry.Parse("$other.txt").Kind.ShouldBe(RepoGroupEntryKind.Other);
        (await RestoreAsync(h, 2, 3)).SizeCheck.ShouldBe(RestoreSizeCheck.Passed);

        await TrimAsync(h, DueOf(2));
        (await RestoreAsync(h, 3, 3)).SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
    }

    // --- An apply that needs the space of the run that it holds ---

    // The target is full. The apply needs space, and the trim that could free it waits for the apply, however long ago the retention has ended.
    [TestMethod]
    public async Task Finding6_RunThatIsHeldByAnApplyThatIsOutOfSpace_IsTrimmedInTheEnd()
    {
        await using var h = await ArrangeAsync();
        SealRepeatedDeletion(h);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Times = int.MaxValue });

        for (int day = 0; day < 5; day++)
        {
            (await h.PassAsync(3)).State.ShouldBe(BackupTargetState.Failed);
            var result = await TrimAsync(h, DueOf(1000 + (24 * day)));
            TestContext.WriteLine($"day {day}: held {result.RunHeldByApply}, trimmed {result.TrimmedBytes} bytes");
        }

        GroupsOf(await h.ReadChainAsync()).Keys.ShouldNotContain(_deleted);
    }
}
