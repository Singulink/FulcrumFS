using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The second look at the base of a chain: the write IDs that tie it to its chain, and the markers that go before the copies. The Finding tests failed before what
// they are about was changed.
[PrefixTestClass]
public sealed class ReviewBaseSecondLookTests
{
    private const string InfoKey = BackupChainLayout.ChainInfoFileKey;

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // A write of chain.info got no answer and arrives after the time that the target allows for it, which the plan's 16.4 (slice O2) says can happen. The base file
    // has to name each write of its own that can still arrive, and not only the last one that was begun and the one that was found.
    [TestMethod]
    [DataRow("before the next write", true)]
    [DataRow("after the next write failed too", true)]
    [DataRow("before the next write", false)]
    [DataRow("after the next write failed too", false)]
    public async Task Finding_WriteOfTheBaseThatArrivesLate_DoesNotStopTheTargetForGood(string arrives, bool isInAChainThatIsThere)
    {
        await using var h = await BackupApplyTestHarness.CreateAsync();

        for (ushort i = 1; i <= 3; i++)
            h.AddToBase(i, $"$main.txt={i}");

        h.SealBase();
        h.MaxBatchGroups = 1;
        h.ClearBase(new FakeBackupTarget(1) { Visibility = FakeBackupVisibility.AtOnce }, hasBegun: true);
        await h.OpenOwnerAsync();

        if (isInAChainThatIsThere)
        {
            h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.Unreachable) { Skip = 1 });
            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        }
        else
        {
            // One more write that never arrives: the base file names the last one that was begun for as long as there is no chain.info.
            await FailWriteAsync(null);
        }

        await FailWriteAsync(null);
        var late = h.ReadBase().WriteId.ShouldNotBeNull();

        if (arrives is "before the next write")
        {
            // The next attempt finds that somebody has written, and ends, as it has to.
            await FailWriteAsync(late, isFailure: false);
        }
        else
        {
            await FailWriteAsync(null);

            if (!isInAChainThatIsThere)
                await FailWriteAsync(null);

            Arrive(late);
        }

        // Nothing but this repository has written to the chain.
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure?.Message}");
        GroupsOf(await h.ReadChainAsync()).Count.ShouldBe(3);

        async Task FailWriteAsync(Guid? arriving, bool isFailure = true)
        {
            if (isFailure)
                h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = InfoKey });

            h.Fake.Calling = call =>
            {
                if (arriving is { } id && call is { Operation: FakeBackupOperation.Commit, Key: InfoKey })
                {
                    arriving = null;
                    Arrive(id);
                }

                return Task.CompletedTask;
            };

            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed, $"{h.Status.Failure}");
            h.Fake.Calling = null;
        }

        void Arrive(Guid writeId)
        {
            var info = new BackupChainInfoFile(h.Address.ChainId, h.Address.RepositoryId, BackupTargetContent.AllFiles, Policy);
            h.Fake.SetObject(h.Address, InfoKey, info.GetContent(writeId));
        }
    }

    // A KNOWN LIMIT, which the documentation names (see BackupBaseFile and BackupTargetState.Stopped). The image was taken while an attempt was copying, and the
    // volume was lost before that attempt ended, so the chain has the write ID that the image names, as after any interruption. A variant that was copied after the
    // image, with the name and the length that it has in the image, stays in the chain with the other content, and nothing says so. A main file never changes, so
    // none is wrong. Whoever sets a repository back has to start a new chain.
    [TestMethod]
    public async Task RepositoryThatWasSetBackWithinAnAttempt_KeepsAVariantOfTheOtherHistory_WhichIsNotDetected()
    {
        await using var h = await BackupApplyTestHarness.CreateAsync();

        for (ushort i = 1; i <= 4; i++)
            h.AddToBase(i, $"$main.txt={i}", "thumb.png=old");

        h.SealBase();
        h.MaxBatchGroups = 1;
        h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
        await h.OpenOwnerAsync();
        var baseFile = h.Layout.Backup.GetBaseFile(TargetId);
        byte[]? image = null;

        h.Fake.Calling = call =>
        {
            if (call.Operation is not FakeBackupOperation.Put)
                return Task.CompletedTask;

            if (image is null)
            {
                image = System.IO.File.ReadAllBytes(baseFile.PathExport);
                h.SetGroup(File(3), RepoGroupPlace.Files, "$main.txt=3", "thumb.png=new");
            }

            return call.Key!.StartsWith(BackupChainLayout.GetGroupKey(File(4)), StringComparison.Ordinal)
                ? throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The machine is gone.")
                : Task.CompletedTask;
        };

        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        h.Fake.Calling = null;
        GroupsOf(await h.ReadChainAsync())[File(3)].Files["thumb.png"].ShouldBe("new");

        System.IO.File.WriteAllBytes(baseFile.PathExport, image.ShouldNotBeNull());
        h.SetGroup(File(3), RepoGroupPlace.Files, "$main.txt=3", "thumb.png=old");
        await h.OpenOwnerAsync();
        var status = await h.PassAsync();

        status.State.ShouldBe(BackupTargetState.UpToDate, $"{status.Failure}");
        var groups = GroupsOf(await h.ReadChainAsync());
        groups.Keys.ShouldBe(h.Base.Keys, ignoreOrder: true);

        foreach (var (file, group) in h.Base)
        {
            groups[file].Files["$main.txt"].ShouldBe(group.Files["$main.txt"]);
            groups[file].Files["thumb.png"].ShouldBe(file == File(3) ? "new" : "old");
        }
    }

    // The author's third doubt. The lost file was resolved and could not be deleted, so what it says is over: the run has the answers. A run leaves it out of its
    // map of unresolved files (RepoHousekeeping.ListsNothing), and the reading of the base does not.
    [TestMethod]
    public async Task Finding_FileThatWasResolvedAndKept_IsNotMarked_WhenItsLostFileCouldNotBeDeleted()
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that it cannot be deleted");

        await using var s = await ReviewBaseFindingTests.Repository.CreateAsync();
        var kept = await s.H.CommittedAsync(adds: 1);
        await s.H.LostAsync(0, kept.File);
        await s.RunAndWaitAsync(expectUpToDate: true);
        s.H.Time.Advance(TimeSpan.FromMinutes(31));
        string lost = Directory.GetFiles(s.H.Directory.LostDirectory.PathExport).ShouldHaveSingleItem();

        using (new FileStream(lost, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await s.RunAndWaitAsync(expectUpToDate: true);
            s.Resolver.Asked.ShouldBe([kept.File]);
            System.IO.File.Exists(lost).ShouldBeTrue();

            await s.StartNewChainAsync();
            await s.RunAndWaitAsync(expectUpToDate: true);
        }

        await s.RunAndWaitAsync(expectUpToDate: true);
        await s.RunAndWaitAsync(expectUpToDate: true);
        System.IO.File.Exists(lost).ShouldBeFalse();
        MarkersOf(s.ReadChain()).ShouldBeEmpty();
    }

    // The attempt ends between the flush of a marker and the copy of its group, in a chain that can be restored from. The restore gets the name of a file that the
    // chain has no group for, which says nothing about the chain: the file came after its run. The next attempt goes on, and the marker ends with the file,
    // whatever becomes of it.
    [TestMethod]
    [DataRow("committed")]
    [DataRow("rolled back")]
    [DataRow("lost and deleted")]
    public async Task MarkerWithoutItsGroup_IsHarmless_AndEnds(string end)
    {
        await using var s = await ReviewBaseFindingTests.Repository.CreateAsync();
        await s.H.CommittedAsync(adds: 1);
        s.Target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Skip = 2, IsCarriedOut = true });
        (await s.RunAndWaitAsync()).State.ShouldBe(BackupTargetState.Failed);
        var tx = await s.H.AttemptingAsync();
        bool isDone = false;

        s.Target.Calling = call =>
        {
            if (isDone || call.Operation is not FakeBackupOperation.Put || !call.Key!.StartsWith("files/", StringComparison.Ordinal))
                return Task.CompletedTask;

            isDone = true;
            throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection is gone.");
        };

        (await s.RunAndWaitAsync()).State.ShouldBe(BackupTargetState.Failed);
        var chain = s.ReadChain();
        MarkersOf(chain).ShouldBe([tx.File]);
        GroupsOf(chain).Keys.ShouldNotContain(tx.File);
        var result = (await s.EvaluateAsync(chain, new RestoreSpan(2, 1))).Single(r => r.FileGuid == tx.File);
        (result.Outcome, result.IsInChain).ShouldBe((RestoreOutcome.Indeterminate, false));

        switch (end)
        {
            case "committed":
                await s.H.Journal.CommitAsync(tx.Transaction);
                break;
            case "rolled back":
                await s.H.Journal.RollbackAsync(tx.Transaction, callerKnowsNotCommitted: true);
                break;
            default:
                await s.H.Journal.RollbackAsync(tx.Transaction);
                s.H.Time.Advance(TimeSpan.FromMinutes(31));
                s.Resolver.Answer = _ => IndeterminateResolution.Delete;
                break;
        }

        for (int i = 0; i < 3; i++)
            await s.RunAndWaitAsync(expectUpToDate: true);

        chain = s.ReadChain();
        MarkersOf(chain).ShouldBeEmpty();
        long newest = ParseInfo(chain[InfoKey]).AsOf!.Value.Run;
        var results = await s.EvaluateAsync(chain, new RestoreSpan(newest + 1, newest));
        results.Any(r => r.FileGuid == tx.File && r.Outcome is RestoreOutcome.Live).ShouldBe(end is "committed");
    }
}
