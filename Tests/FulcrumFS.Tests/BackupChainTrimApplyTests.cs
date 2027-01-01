using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// A trim between the passes of the library over the same chain: a base that the repository has not noted as complete, an apply that ended in the middle, and an apply
// that finds what an interrupted trim has left. The policy goes by the system clock and keeps what was deleted for 30 days.
[PrefixTestClass]
public sealed class BackupChainTrimApplyTests
{
    private static readonly Guid _kept = File(1);
    private static readonly Guid _deleted = File(2);
    private static readonly Guid _other = File(3);

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // The first moment at which a run has expired.
    private static DateTime DueOf(long run) => Times(run).SealedAt + Policy.Retention;

    private static async Task<BackupTrimResult> TrimAsync(BackupApplyTestHarness h, DateTime now)
    {
        var target = h.Target is FakeBackupTarget fake ? fake.AsService : h.Target;
        var options = new BackupTrimOptions { LookAtTime = (_, _) => new(new CheckedTime(now, 0, BackupTimeValidation.SystemClock)) };

        return (await BackupChainTrim.TrimChainAsync(target, h.Address, options, waitsForLease: false, TimeProvider.System, workDirectory: null, default)).ShouldNotBeNull();
    }

    // Two runs that report the deletion of the same file, as when the first was interrupted after its seal. Its group is still in the repository.
    private static void Arrange(BackupApplyTestHarness h)
    {
        h.AddToBase(1, "$main.txt=kept");
        h.AddToBase(2, "$main.txt=deleted", "thumb.txt=thumb");
        h.AddToBase(3, "$main.txt=other");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=thumb");
        h.Seal(ChangeSetLine.Deleted(_deleted));
        h.Seal(ChangeSetLine.Deleted(_deleted), ChangeSetLine.Deleted(_other));
    }

    private static async Task<long> SumBytesAsync(BackupApplyTestHarness h) => GroupsOf(await h.ReadChainAsync()).Values.Sum(Size);

    // --- A base ---

    // The last write of the base arrived, and the repository does not know. The chain can be restored from, and its run has expired, or has no time. A trim that
    // wrote chain.info would leave a write ID that the base has not named, and the target would need a new chain.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TrimOfAChainWhoseBaseIsNotNoted_LeavesTheBaseToGoOn(bool isValidated)
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=kept");
        h.WriteChangeSet(new ChangeSetHeader(Reference(1), null, isValidated ? Times(1) : NotValidated(Times(1))));
        h.ClearBase(h.Target, hasBegun: true);
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = BackupChainLayout.ChainInfoFileKey, Skip = 1, IsCarriedOut = true });
        await h.OpenOwnerAsync();
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        (h.HasCursor, (await h.ReadInfoAsync()).AsOf).ShouldBe((false, Reference(1)));

        var result = await TrimAsync(h, DueOf(1000));
        result.TrimmedManifests.ShouldBe(0);

        await h.ShouldSucceedAsync();
        h.HasCursor.ShouldBeTrue();

        static BackupRunTimes NotValidated(BackupRunTimes times) => new(times.ReadFrom, times.ReadTo, times.SealedAt, null);
    }

    // --- An apply that finds what a trim has left ---

    // The trim ended after it had deleted the group and before it deleted the manifest. The next pass finishes that first, so the group that its apply then copies again
    // belongs to its own run alone: it is in the bytes, is kept for the retention of that run, and a trim removes it with that run.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApplyAfterAnInterruptedTrim_FinishesItFirst_AndTheGroupThatItCopiesAgainStays(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        Arrange(h);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await InterruptTrimAsync(h);

        await h.ShouldSucceedAsync(3);
        var chain = await h.ReadChainAsync();
        BackupsOf(chain).ShouldBe(["0000000003.manifest"]);
        ManifestOf(chain, 3).Lines.Select(l => l.Kind).ShouldBe([ManifestLineKind.Added, ManifestLineKind.Deleted, ManifestLineKind.Deleted]);
        GroupsOf(chain).Keys.ShouldBe([_kept, _deleted, _other], ignoreOrder: true);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
        h.TempEntries.ShouldBeEmpty();

        await TrimAsync(h, DueOf(3).AddTicks(-1));
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([_kept, _deleted, _other], ignoreOrder: true);
        await ShouldRestoreAsync(h, 3, RestoreSizeCheck.Passed, []);

        await TrimAsync(h, DueOf(3));
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([_kept]);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // Where the pass cannot finish what was left, on a target that trims itself, the apply leaves the group alone: the manifest still names it, and the next trim would delete
    // the copy. The first run that reports the deletion is past its retention, so no restore needs the group.
    [TestMethod]
    public async Task ApplyOverWhatAnInterruptedTrimLeft_LeavesItAlone()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync(new FakeBackupTarget(1) { IsTrimmingItself = true });
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await InterruptTrimAsync(h);

        await h.ShouldSucceedAsync(3);
        var chain = await h.ReadChainAsync();
        BackupsOf(chain).ShouldBe(["0000000002.manifest", "0000000003.manifest"]);
        GroupsOf(chain).Keys.ShouldBe([_kept, _other], ignoreOrder: true);
        ManifestOf(chain, 3).Lines.Select(l => l.FileGuid).ShouldBe([_other]);
        await ShouldRestoreAsync(h, 3, RestoreSizeCheck.Passed, []);

        await TrimAsync(h, DueOf(2));
        BackupsOf(await h.ReadChainAsync()).ShouldBe(["0000000003.manifest"]);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
        await ShouldRestoreAsync(h, 3, RestoreSizeCheck.Passed, []);
    }

    // A group that was left to a trim when the plan was made, and a trim that comes to its end before the apply goes on: the plan has no record of the group, so a copy of it
    // would stay for good.
    [TestMethod]
    public async Task ApplyThatGoesOnAfterWhatWasLeftHasGone_DoesNotBringItBack()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync(new FakeBackupTarget(1) { IsTrimmingItself = true });
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        await InterruptTrimAsync(h);

        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.OutOfSpace) { Key = BackupChainLayout.GetManifestKey(3) });
        (await h.PassAsync(3)).State.ShouldBe(BackupTargetState.Failed);
        await TrimAsync(h, DueOf(2));

        await h.ShouldSucceedAsync(3);
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([_kept, _other], ignoreOrder: true);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // Has a trim through the run 2 end with the group deleted for good and the manifest still there.
    private static async Task InterruptTrimAsync(BackupApplyTestHarness h)
    {
        await TrimAsync(h, DueOf(2));
        var chain = await h.ReadChainAsync();
        BackupsOf(chain).ShouldBeEmpty();
        GroupsOf(chain).Keys.ShouldBe([_kept, _other], ignoreOrder: true);

        var header = new ManifestHeader(h.Address.ChainId, Reference(2), 2, Reference(1), Times(2));
        await h.CommitAsync(BackupChainLayout.GetManifestKey(2), RestoreTestHarness.Write(header, [ManifestLine.Deleted(2, _deleted, 12)]));
    }

    // --- An apply that was interrupted ---

    // The apply of the run 4 ends at each of its calls, with the run 2 past its retention, and then at another of them, with a trim after each end. Its plan has noted the
    // size of a group that the trim deletes, since the run 4 reports that deletion again. The bytes are those of a listing once the apply has completed. And no restore
    // gives the group as live, whether or not the repository still has it and the apply copies it again: also not one through the run 3, before the add.
    [TestMethod]
    [DataRow("crash", false, BackupTargetContent.AllFiles)]
    [DataRow("crash", true, BackupTargetContent.AllFiles)]
    [DataRow("lost answer", false, BackupTargetContent.AllFiles)]
    [DataRow("crash", false, BackupTargetContent.DeletedFilesOnly)]
    [DataRow("crash", true, BackupTargetContent.DeletedFilesOnly)]
    public async Task TrimsBetweenTheParts_OfAnApply_KeepTheBytesExact_AndTheGroupDeleted(string what, bool isReclaimed, BackupTargetContent content)
    {
        bool hasLiveFiles = content is BackupTargetContent.AllFiles;
        int pending = 0;
        int added = 0;

        for (int end = 1; ; end++)
        {
            await using var h = await CreateAsync(content: content);
            h.MaxBatchGroups = 1;
            h.AddToBase(1, "$main.txt=kept", "thumb.txt=1");
            h.AddToBase(2, "$main.txt=deleted", "thumb.txt=thumb");
            h.AddToBase(3, "$main.txt=other");
            h.SetGroup(_kept, RepoGroupPlace.Files, "$main.txt=kept", "thumb.txt=another");
            h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.txt=thumb");
            h.SetGroup(_other, RepoGroupPlace.Retained, "$main.txt=other");
            h.SetGroup(File(4), RepoGroupPlace.Files, "$main.txt=added");
            h.Seal(ChangeSetLine.Deleted(_deleted));
            h.Seal();

            h.Seal(
                ChangeSetLine.VariantChanged(_kept, "thumb"), ChangeSetLine.Deleted(_deleted), ChangeSetLine.Deleted(_other), ChangeSetLine.Added(File(4)));

            await h.MakeBaseAsync(new FakeBackupTarget(end));
            await h.OpenOwnerAsync();
            await h.ShouldSucceedAsync(3);

            int calls = await PassWithEndAsync(h, end);

            if (calls < end)
                break;

            string at = $"{what} at the call {end}";

            if (isReclaimed)
                h.RemoveGroup(_deleted);

            bool isPending = IsPending(BackupsOf(await h.ReadChainAsync()));
            pending += isPending ? 1 : 0;
            var result = await TrimAsync(h, DueOf(2));
            (result.RunHeldByApply, result.TrimmedManifests).ShouldBe((null, 2), at);
            await CheckAsync(h, at);

            int second = new Random(end).Next(1, 40);
            at += $" and {second}";
            await PassWithEndAsync(h, second);
            await CheckAsync(h, at);
            await TrimAsync(h, DueOf(2));
            await CheckAsync(h, at);

            await h.ShouldSucceedAsync(4, at);
            var chain = await h.ReadChainAsync();
            (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h), at);
            BackupsOf(chain).ShouldBe(["0000000003.manifest", "0000000004.manifest"], at);
            await CheckAsync(h, at);

            if (hasLiveFiles)
                await ShouldRestoreAsync(h, 4, RestoreSizeCheck.Passed, [], at);

            // A group that a trim has removed and that the repository has destroyed is not lost. In a chain of deleted files only the plan does not tell whether the chain
            // had it, so that can be said there.
            if (hasLiveFiles || !isReclaimed)
                h.DrainDamage().ShouldBeEmpty(at);

            bool isBack = GroupsOf(chain).ContainsKey(_deleted);

            if (isBack && ManifestOf(chain, 4).Lines.Any(l => l.FileGuid == _deleted && l.Kind == (hasLiveFiles ? ManifestLineKind.Added : ManifestLineKind.Deleted)))
                added++;
            else
                isBack.ShouldBeFalse(at);

            await TrimAsync(h, DueOf(4));
            GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe(hasLiveFiles ? [_kept, File(4)] : [], ignoreOrder: true, at);
            (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h), at);
        }

        pending.ShouldBeGreaterThan(4);
        added.ShouldBeGreaterThanOrEqualTo(isReclaimed ? 0 : pending);

        async Task<int> PassWithEndAsync(BackupApplyTestHarness h, int end)
        {
            int calls = 0;

            h.Fake.Calling = call =>
            {
                if (++calls == end)
                    BackupChainInterruptionTests.End(h, call, what);

                return Task.CompletedTask;
            };

            await h.PassAsync(4);
            h.Fake.Calling = null;

            return calls;
        }

        static bool IsPending(string[] backups) => backups.Contains("0000000004.plan") && !backups.Contains("0000000004.manifest");

        // Through the run 3, in which nothing happened: the files of the base that were not deleted by then.
        async Task CheckAsync(BackupApplyTestHarness h, string at)
        {
            if (!hasLiveFiles)
                return;

            bool isPending = IsPending(BackupsOf(await h.ReadChainAsync()));
            (await RestoreAsync(h, 3, 3, isPending ? RestoreSizeCheck.NotCheckedUnfinishedBackup : RestoreSizeCheck.Passed, [], at))
                .ShouldBe([_kept, _other], ignoreOrder: true, at);
        }
    }

    // What the trim deleted is still among the bytes that the chain records, until the apply goes on. That is no loss.
    [TestMethod]
    public async Task RestoreBesideAnUnfinishedApply_OfAChainWhoseLastGroupWasTrimmed_Succeeds()
    {
        await using var h = await CreateAsync();
        h.AddToBase(2, "$main.txt=deleted");
        h.SetGroup(_deleted, RepoGroupPlace.Retained, "$main.txt=deleted");
        h.Seal(ChangeSetLine.Deleted(_deleted));
        h.Seal(ChangeSetLine.Deleted(_deleted));
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.OutOfSpace) { Key = BackupChainLayout.GetManifestKey(3) });
        (await h.PassAsync(3)).State.ShouldBe(BackupTargetState.Failed);

        await TrimAsync(h, DueOf(2));
        GroupsOf(await h.ReadChainAsync()).ShouldBeEmpty();
        (await RestoreAsync(h, 3, 2, RestoreSizeCheck.NotCheckedUnfinishedBackup, [])).ShouldBeEmpty();

        // Nothing but that explains a chain without a group.
        await h.ChangeInfoAsync(i => i with { Bytes = i.Bytes + 1 });
        await Should.ThrowAsync<BackupTargetException>(() => RestoreAsync(h, 3, 2, RestoreSizeCheck.NotCheckedUnfinishedBackup, []));
    }

    // The trim frees the space that an apply ran out of.
    [TestMethod]
    public async Task TrimAfterAnApplyThatRanOutOfSpace_FreesWhatItCan()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        h.Seal(ChangeSetLine.Added(File(4)));
        h.SetGroup(File(4), RepoGroupPlace.Files, "$main.txt=added");
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);

        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace));
        (await h.PassAsync(4)).State.ShouldBe(BackupTargetState.Failed);
        BackupsOf(await h.ReadChainAsync()).ShouldContain("0000000004.plan");

        (await TrimAsync(h, DueOf(3))).TrimmedManifests.ShouldBe(3);
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([_kept]);
        await h.ShouldSucceedAsync(4);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(await SumBytesAsync(h));
    }

    // --- The look at the clock ---

    [TestMethod]
    public async Task OwnerLooksForATrim_ByTheValuesOfTheChain_AndNotOfThePolicy()
    {
        await using var h = await CreateAsync();
        await h.OpenOwnerAsync();
        var info = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), BackupTargetContent.AllFiles, Policy);

        (await h.Owner.LookAtTimeForTrimAsync(info, TestContext.CancellationToken)).ValidatedBy.ShouldBe(BackupTimeValidation.SystemClock);

        // The policy of the repository goes by the system clock, and this chain does not. The instance has no source.
        var other = info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(30), TargetId));
        (await h.Owner.LookAtTimeForTrimAsync(other, TestContext.CancellationToken)).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.NoSource);
    }

    private static Task ShouldRestoreAsync(BackupApplyTestHarness h, long run, RestoreSizeCheck sizeCheck, Guid[] missing, string? because = null)
    {
        return RestoreAsync(h, run, run, sizeCheck, missing, because);
    }

    // Returns the files that have a group in what was restored.
    private static async Task<Guid[]> RestoreAsync(
        BackupApplyTestHarness h, long first, long last, RestoreSizeCheck sizeCheck, Guid[] missing, string? because = null)
    {
        var destination = h.Repo.Root.CombineDirectory("restored", PathOptions.None);

        try
        {
            var result = await new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, destination).RunAsync(default);

            result.SizeCheck.ShouldBe(sizeCheck, because);
            result.MissingFiles.Select(f => f.Guid).ShouldBe(missing, because);

            return
            [
                .. Directory.EnumerateDirectories(new RepoLayout(destination).FilesDirectory.PathExport, "*", SearchOption.AllDirectories)
                    .Select(d => Path.GetFileName(d)!).Where(n => n.Length is BackupText.IdLength).Select(Guid.Parse),
            ];
        }
        finally
        {
            if (destination.Exists)
                destination.Delete(recursive: true);
        }
    }
}
