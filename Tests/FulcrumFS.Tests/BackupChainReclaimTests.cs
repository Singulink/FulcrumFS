using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The reclaim with real chains (the plan's 9.3): what the look at a chain accepts, and a reclaim after and beside real applies. The reclaim by itself, with
// scripted targets, is in RepoBackupTargetsReclaimTests.
[PrefixTestClass]
public sealed class BackupChainReclaimTests
{
    private const string InfoKey = BackupChainLayout.ChainInfoFileKey;

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // The repository has the cursor at the run 1, and a change set of run 2.
    [TestMethod]
    [DataRow("in order", null)]
    [DataRow("one ahead", null)]
    [DataRow("two ahead", "is as of the change set")]
    [DataRow("behind", "is as of the change set")]
    [DataRow("another change set", "is as of the change set")]
    [DataRow("another next change set", "is as of the change set")]
    [DataRow("closed", "is closed")]
    [DataRow("being deleted", "is being deleted")]
    [DataRow("another content", "holds the content")]
    [DataRow("no base", "has no complete base")]
    [DataRow("another chain", "is that of another chain")]
    [DataRow("another repository", "is that of another chain")]
    [DataRow("malformed", "cannot be read")]
    [DataRow("newer", "cannot be read")]
    [DataRow("missing", "is not on the target")]
    public async Task Check_AcceptsAChainThatIsAsOfItsCursorOrTheNextChangeSet_AndNoOther_AndChangesNothing(string what, string? message)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        var info = await h.ReadInfoAsync();
        var expected = new BackupChainPosition(h.Address.ChainId, BackupTargetContent.AllFiles, Reference(what is "behind" ? 2 : 1), what is "behind" ? null : Reference(2));

        switch (what)
        {
            case "one ahead":
                Set(info with { AsOf = Reference(2) });
                break;
            case "two ahead":
                Set(info with { AsOf = Reference(3) });
                break;
            case "another change set":
                Set(info with { AsOf = new ChangeSetReference(1, Guid.NewGuid()) });
                break;
            case "another next change set":
                Set(info with { AsOf = new ChangeSetReference(2, Guid.NewGuid()) });
                break;
            case "closed":
                Set(info with { Closing = new BackupChainClosing(1, null) });
                break;
            case "being deleted":
                Set(info with { Closing = new BackupChainClosing(1, null), IsBeingDeleted = true });
                break;
            case "another content":
                expected = expected with { Content = BackupTargetContent.DeletedFilesOnly };
                break;
            case "no base":
                Set(info with { AsOf = null, FirstRestorableRun = null });
                break;
            case "another chain":
                Set(new BackupChainInfoFile(Guid.NewGuid(), info.RepositoryId, info.Content, Policy) { AsOf = info.AsOf, FirstRestorableRun = 2 });
                break;
            case "another repository":
                Set(new BackupChainInfoFile(info.ChainId, Guid.NewGuid(), info.Content, Policy) { AsOf = info.AsOf, FirstRestorableRun = 2 });
                break;
            case "malformed":
                h.Fake.SetObject(h.Address, InfoKey, "nothing"u8.ToArray());
                break;
            case "newer":
                h.Fake.SetObject(h.Address, InfoKey, "version=2\n"u8.ToArray());
                break;
            case "missing":
                h.Fake.RemoveChain(h.Address);
                break;
        }

        var before = h.Fake.GetObjects(h.Address);
        var calls = new List<FakeBackupOperation>();

        h.Fake.Calling = call =>
        {
            calls.Add(call.Operation);
            return Task.CompletedTask;
        };

        var check = new BackupChainCheck();
        var request = new BackupTargetRequest(TargetId, h.Address.RepositoryId);
        var result = check.CheckAsync(h.Target, request, expected, TestContext.CancellationToken);

        if (message is null)
            await result;
        else
            (await Should.ThrowAsync<BackupTargetStoppedException>(result)).Message.ShouldContain(message);

        calls.ShouldBeSubsetOf([FakeBackupOperation.OpenWriter, FakeBackupOperation.OpenRead, FakeBackupOperation.GiveUp]);
        h.Fake.Calling = null;
        h.Fake.GetObjects(h.Address).ShouldBe(before);

        // The writer has been given up.
        await using var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.CreateIfMissing, TestContext.CancellationToken);

        void Set(BackupChainInfoFile file) => h.Fake.SetObject(h.Address, InfoKey, file.GetContent(Guid.NewGuid()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Check_WhileTheChainIsInUse_SaysSo(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();
        await using var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken);

        var expected = new BackupChainPosition(h.Address.ChainId, BackupTargetContent.AllFiles, Reference(1), null);
        var check = new BackupChainCheck().CheckAsync(
            h.Target, new BackupTargetRequest(TargetId, h.Address.RepositoryId), expected, TestContext.CancellationToken);

        (await Should.ThrowAsync<BackupTargetException>(check)).Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeletedGroups_GoOnceTheChainHasThem_AndTheChainKeepsThem(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        h.IsReclaimed = true;
        var old = h.AddToBase(3, "$main.txt=old", "small.jpg=small");
        await h.MakeBaseAsync();

        // One that the base has, and one that was added and deleted between two runs, which the chain has never seen.
        h.SetGroup(old, RepoGroupPlace.Retained, "$main.txt=old", "small.jpg=small");
        h.SetGroup(File(7), RepoGroupPlace.Retained, "$main.txt=new", "large.jpg=large");
        h.Seal(ChangeSetLine.Deleted(old), ChangeSetLine.Deleted(File(7)));

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.BackupTargets.IsReclaiming);

        foreach (var file in new[] { old, File(7) })
            h.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeFalse();

        SealedChangeSets.FileNames(h.Layout).ShouldBeEmpty();
        h.TempEntries.ShouldBeEmpty();
        var groups = GroupsOf(await h.ReadChainAsync());
        groups[old].Files.Keys.ShouldBe(["$main.txt", "small.jpg"], ignoreOrder: true);
        groups[File(7)].Files.ShouldBe(BackupGroupModel.Create(["$main.txt=new", "large.jpg=large"]).Files, ignoreOrder: true);
        (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(2));

        // The change sets that follow are applied to a chain whose earlier ones are gone from the repository.
        h.SetGroup(File(9), RepoGroupPlace.Files, "$main.txt=later");
        h.Seal(ChangeSetLine.Added(File(9)));
        await h.ShouldSucceedAsync();
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([old, File(7), File(9)], ignoreOrder: true);

        // The reclaim after that pass has the writer of the chain, whose directory goes with the test.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.BackupTargets.IsReclaiming && !h.Owner.BackupTargets.IsCheckingChain);
        SealedChangeSets.FileNames(h.Layout).ShouldBeEmpty();
    }

    // Two change sets name the group. The reclaim of the first destroys it while the second is being applied, at each call that the apply makes.
    [TestMethod]
    public async Task GroupThatAnApplyIsCopying_IsDestroyedByAnEarlierChangeSet_AndTheChainKeepsItWhole()
    {
        bool isReached = true;

        for (int at = 1; isReached; at++)
        {
            await using var h = await CreateAsync();
            h.IsReclaimed = true;
            var file = h.AddToBase(3, "$main.txt=main", "a.jpg=a", "b.jpg=b");
            await h.MakeBaseAsync();
            h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main", "a.jpg=a2", "b.jpg=b2");
            h.Seal(ChangeSetLine.Deleted(file), ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"));
            await h.OpenOwnerAsync();
            var gate = new RepoOwnerTestHarness.Gate();
            var targets = h.Owner.BackupTargets;

            targets.ReclaimHook = (step, _) =>
            {
                if (step is BackupReclaimStep.Checked)
                    gate.Enter();
            };

            await h.ShouldSucceedAsync();
            gate.WaitUntilReached();
            h.Seal(ChangeSetLine.Deleted(file), ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"));
            int calls = 0;

            h.Fake.Calling = async _ =>
            {
                if (++calls != at)
                    return;

                gate.Open();
                await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Layout.GetRetainedGroupDirectory(file).Exists);
            };

            await h.ShouldSucceedAsync(because: $"at the call {at}");
            isReached = calls >= at;
            h.Fake.Calling = null;
            targets.ReclaimHook = null;
            gate.Open();

            var chain = await h.ReadChainAsync();
            GroupsOf(chain)[file].Files.ShouldBe(BackupGroupModel.Create(["$main.txt=main", "a.jpg=a2", "b.jpg=b2"]).Files, ignoreOrder: true, $"at the call {at}");
            ManifestOf(chain, 3).Lines.ShouldHaveSingleItem().Kind.ShouldBe(ManifestLineKind.Deleted);
        }
    }

    [TestMethod]
    public async Task ChainThatWasSetBack_IsFoundByTheReclaim_AfterThePass_AndNothingIsDestroyed()
    {
        await using var h = await CreateAsync();
        h.IsReclaimed = true;
        await h.MakeBaseAsync();
        h.SetGroup(File(7), RepoGroupPlace.Retained, "$main.txt=new");
        h.Seal(ChangeSetLine.Deleted(File(7)));
        await h.OpenOwnerAsync();
        int opened = 0;

        // Between the pass and the reclaim, which opens the writer next.
        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.OpenWriter && ++opened is 2)
            {
                var info = ParseInfo(System.Text.Encoding.UTF8.GetString(h.Fake.GetObjects(h.Address)[InfoKey]));
                h.Fake.SetObject(h.Address, InfoKey, (info with { AsOf = Reference(1) }).GetContent(Guid.NewGuid()));
            }

            return Task.CompletedTask;
        };

        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Status.State is BackupTargetState.Stopped);
        h.Status.Failure.ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain("is as of the change set");
        h.Layout.GetRetainedGroupDirectory(File(7)).Exists.ShouldBeTrue();
        SealedChangeSets.FileNames(h.Layout).ShouldBe(["0000000002.changes"]);
    }
}
