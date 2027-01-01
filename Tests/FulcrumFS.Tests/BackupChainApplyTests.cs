using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The apply of change sets to the chain of a target (the plan's 10.3): what each kind of line brings to the chain and to the manifest, the markers of the files
// that are indeterminate, and the order of the calls. What an interruption leaves is in the BackupChainInterruptionTests.
[PrefixTestClass]
public sealed class BackupChainApplyTests
{
    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // --- The lines ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EveryKindOfLine_BringsWhatItSaysToTheChainAndTheManifest(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);

        var added = File(1);
        var indeterminate = File(2);
        var resolved = File(3);
        var addedAndHeld = h.AddToBase(4, "$main.txt=held");
        var deleted = h.AddToBase(5, "$main.txt=deleted");
        var deletedAndStuck = h.AddToBase(6, "$main.txt=stuck");
        var deletedAndGone = h.AddToBase(7, "$main.txt=gone!");
        var deletedAndNeverHeld = File(8);
        var deletedAndUnknown = File(9);
        var changed = h.AddToBase(10, "$main.txt=main", "thumb.png=1");
        var untouched = h.AddToBase(11, "$main.txt=untouched");

        await h.MakeBaseAsync();

        h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=added", "thumb.png=t");
        h.SetGroup(indeterminate, RepoGroupPlace.Files, "$main.txt=perhaps");
        h.SetGroup(resolved, RepoGroupPlace.Files, "$main.txt=resolved");
        h.SetGroup(deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "thumb.png=late");
        h.SetGroup(deletedAndStuck, RepoGroupPlace.Files, "$main.txt=stuck", "$deleted");
        h.RemoveGroup(deletedAndGone);
        h.SetGroup(deletedAndNeverHeld, RepoGroupPlace.Retained, "$main.txt=short life");
        h.SetGroup(changed, RepoGroupPlace.Files, "$main.txt=main", "thumb@1.png=22");

        // It is not in the change set, so the chain does not get to know.
        h.SetGroup(untouched, RepoGroupPlace.Files, "$main.txt=untouched", "thumb.png=new");

        h.Seal(
            ChangeSetLine.Added(added),
            ChangeSetLine.VariantChanged(added, "thumb"),
            ChangeSetLine.Indeterminate(indeterminate),
            ChangeSetLine.Resolved(resolved),
            ChangeSetLine.Added(addedAndHeld),
            ChangeSetLine.Deleted(deleted),
            ChangeSetLine.VariantChanged(deleted, "thumb"),
            ChangeSetLine.Deleted(deletedAndStuck),
            ChangeSetLine.Deleted(deletedAndGone),
            ChangeSetLine.Deleted(deletedAndNeverHeld),
            ChangeSetLine.Deleted(deletedAndUnknown),
            ChangeSetLine.VariantChanged(changed, "thumb"));

        string repository = h.DescribeRepository();
        var chain = await h.ApplyAllAsync();

        var groups = GroupsOf(chain);
        groups.Keys.Order().ShouldBe(h.Base.Keys.Concat([added, indeterminate, resolved, deletedAndNeverHeld]).Order());
        Show(added).ShouldBe("$main.txt=added thumb.png=t");
        Show(indeterminate).ShouldBe("$main.txt=perhaps");
        Show(resolved).ShouldBe("$main.txt=resolved");
        Show(addedAndHeld).ShouldBe("$main.txt=held");
        Show(deleted).ShouldBe("$main.txt=deleted thumb.png=late");
        Show(deletedAndStuck).ShouldBe("$main.txt=stuck");
        Show(deletedAndGone).ShouldBe("$main.txt=gone!");
        Show(deletedAndNeverHeld).ShouldBe("$main.txt=short life");
        Show(changed).ShouldBe("$main.txt=main thumb@1.png=22");
        Show(untouched).ShouldBe("$main.txt=untouched");

        var (header, lines, bytes) = ManifestOf(chain, 2);
        header.ShouldBe(new ManifestHeader(h.Address.ChainId, Reference(2), 2, Reference(1), Times(2)));

        lines.ShouldBe(
        [
            ManifestLine.Added(2, added, 6),
            ManifestLine.Added(2, indeterminate, 7),
            ManifestLine.Added(2, resolved, 8),
            ManifestLine.Resolved(2, resolved),
            ManifestLine.Deleted(2, deleted, 11),
            ManifestLine.Deleted(2, deletedAndStuck, 5),
            ManifestLine.Deleted(2, deletedAndGone, 5),
            ManifestLine.Added(2, deletedAndNeverHeld, 10),
            ManifestLine.Deleted(2, deletedAndNeverHeld, 10),
        ]);

        bytes.ShouldBe(6 + 7 + 8 + 4 + 10 + 1);

        MarkersOf(chain).ShouldBe([indeterminate]);
        BackupsOf(chain).ShouldBe(["0000000001.manifest", "0000000002.manifest"]);

        var info = await h.ReadInfoAsync();
        (info.AsOf, info.Bytes).ShouldBe((Reference(2), groups.Values.Sum(Size)));
        (info.FirstRestorableRun, info.Closing, info.TrimmedThrough).ShouldBe((2, null, null));

        // The apply reads the repository and changes nothing in it but the cursor.
        h.DescribeRepository().ShouldBe(repository);
        h.TempEntries.ShouldBeEmpty();
        h.Status.ChainBytes.ShouldBe(info.Bytes);
        RepoOwnerTestHarness.DrainNotices(h.Owner).ShouldNotContain(n => n.Kind == RepoOwnerNoticeKind.DamagedGroup);

        string Show(Guid file) => BackupGroupCopyCheck.Show(groups[file]);
    }

    // A file is indeterminate until a line of another kind says something of it. Only a line of a variant says nothing of the file itself.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndeterminateFile_IsMarkedUntilALineEndsIt(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();

        Guid[] files = [File(1), File(2), File(3), File(4), File(5)];

        foreach (var file in files)
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");

        h.Seal(files.Select(ChangeSetLine.Indeterminate));
        MarkersOf(await h.ApplyAllAsync()).ShouldBe(files);

        h.SetGroup(files[2], RepoGroupPlace.Retained, "$main.txt=main");
        h.SetGroup(files[3], RepoGroupPlace.Files, "$main.txt=main", "thumb.png=1");

        h.Seal(
            ChangeSetLine.Added(files[0]),
            ChangeSetLine.Resolved(files[1]),
            ChangeSetLine.Deleted(files[2]),
            ChangeSetLine.VariantChanged(files[3], "thumb"),
            ChangeSetLine.Indeterminate(files[4]));

        await h.ShouldSucceedAsync();

        var chain = await h.ReadChainAsync();
        MarkersOf(chain).ShouldBe([files[3], files[4]]);

        ManifestOf(chain, 3).Lines.ShouldBe(
        [
            ManifestLine.Resolved(3, files[0]),
            ManifestLine.Resolved(3, files[1]),
            ManifestLine.Deleted(3, files[2], 4),
            ManifestLine.Resolved(3, files[2]),
        ]);
    }

    // The rules of a group are those of BackupGroupCopyPlan, whose tests have them all. Here is that each entry of a group gets to a real chain.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Group_IsCopiedWithItsVariantsAliasesAndMarkers_AndWhatIsNoLongerInItGoes(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);

        var file = h.AddToBase(
            1, "$main.txt=main", "old.png=1", RepoGroupEntryName.Alias("same", 0, null, 0, ".txt"), RepoGroupEntryName.Alias("other", 0, "old", 0, ".png"));

        await h.MakeBaseAsync();

        // The variant of the alias is retired and its file goes on backing another alias, a variant was replaced, and leftovers are still there.
        var group = BackupGroupModel.Create(
            "$main.txt=main",
            "old.png=1",
            RepoGroupEntryName.DeleteMarker("old", 0),
            RepoGroupEntryName.Alias("other", 0, "old", 0, ".png"),
            "same.png=22",
            "same@1.jpg=333",
            "gone.png=4444",
            RepoGroupEntryName.DeleteMarker("gone", 0),
            "nobody knows this");

        h.SetGroup(file, RepoGroupPlace.Files, group);
        h.Seal(ChangeSetLine.VariantChanged(file, "old"), ChangeSetLine.VariantChanged(file, "same"));

        var chain = await h.ApplyAllAsync();
        var copy = GroupsOf(chain)[file];

        copy.Files.ShouldBe(BackupGroupCopyCheck.CarryOut(
            BackupGroupCopyCheck.Decide(group, h.Base[file], "old", "same"), group, h.Base[file]).Files);

        (copy.Read("old"), copy.Read("other"), copy.Read("same"), copy.Read("gone")).ShouldBe((null, "1", "333", null));
        ManifestOf(chain, 2).Lines.ShouldBeEmpty();
        (await h.ReadInfoAsync()).Bytes.ShouldBe(Size(copy));
    }

    // A variant that was replaced by one of the same length and name is put again only because a line names it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangedVariantOfTheSameNameAndLength_IsPutAgain(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        var named = h.AddToBase(1, "$main.txt=main", "thumb.png=1");
        var notNamed = h.AddToBase(2, "$main.txt=main", "thumb.png=1");
        await h.MakeBaseAsync();

        h.SetGroup(named, RepoGroupPlace.Files, "$main.txt=main", "thumb.png=2");
        h.SetGroup(notNamed, RepoGroupPlace.Files, "$main.txt=main", "thumb.png=2");
        h.Seal(ChangeSetLine.VariantChanged(named, "thumb"), ChangeSetLine.VariantChanged(notNamed, "large"));

        var groups = GroupsOf(await h.ApplyAllAsync());
        (groups[named].Read("thumb"), groups[notNamed].Read("thumb")).ShouldBe(("2", "1"));
    }

    // --- Damage in the repository ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DamageInTheRepository_IsReported_AndDoesNotStopTheTarget(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);

        string alias = RepoGroupEntryName.Alias("thumb", 1, "large", 0, ".png");
        var damaged = h.AddToBase(1, "$main.txt=main", "thumb.png=1");
        var twoMains = File(2);
        var noMain = File(3);
        var missing = File(4);
        var missingAndHeld = h.AddToBase(5, "$main.txt=held");
        var healthy = File(6);
        await h.MakeBaseAsync();

        h.SetGroup(damaged, RepoGroupPlace.Files, "$main.txt=main", "thumb.png=1", alias);
        h.SetGroup(twoMains, RepoGroupPlace.Files, "$main.jpg=11", "$main.txt=2");
        h.SetGroup(noMain, RepoGroupPlace.Files, "thumb.png=1");
        h.SetGroup(healthy, RepoGroupPlace.Files, "$main.txt=main");
        h.RemoveGroup(missingAndHeld);

        h.Seal(
            ChangeSetLine.VariantChanged(damaged, "thumb"),
            ChangeSetLine.Added(twoMains),
            ChangeSetLine.Added(noMain),
            ChangeSetLine.Added(missing),
            ChangeSetLine.Resolved(missingAndHeld),
            ChangeSetLine.Added(healthy));

        var chain = await h.ApplyAllAsync();
        var groups = GroupsOf(chain);

        // What the chain holds of a damaged variant stays, and so does its copy of a file that the repository has lost.
        BackupGroupCopyCheck.Show(groups[damaged]).ShouldBe("$main.txt=main thumb.png=1");
        BackupGroupCopyCheck.Show(groups[twoMains]).ShouldBe("$main.jpg=11 $main.txt=2");
        BackupGroupCopyCheck.Show(groups[missingAndHeld]).ShouldBe("$main.txt=held");
        groups.Keys.Order().ShouldBe(new[] { damaged, twoMains, missingAndHeld, healthy }.Order());
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Added(2, twoMains, 3), ManifestLine.Added(2, healthy, 4)]);

        h.DrainDamage().ShouldBe(
        [
            new(RepoGroupDamageKind.DanglingAlias, new FileId(damaged), "thumb", alias, null, "large", ".png"),
            new(RepoGroupDamageKind.DuplicateEntry, new FileId(twoMains), null, "$main.jpg", "$main.txt"),
            RepoGroupDamage.ForMissingMainFile(new FileId(noMain)),
            RepoGroupDamage.ForMissingGroup(new FileId(missing)),
            RepoGroupDamage.ForMissingGroup(new FileId(missingAndHeld)),
        ]);

        // Of the damaged variant and the second main file the chain has what there is.
        h.Status.FilesLeftOut.ShouldBe(3);
    }

    // The groups of a deletion are removed as a whole and only once the target has them, so a group in the retained directory without its main file is damage.
    // So is that of a file of which the change set only names a variant.
    [TestMethod]
    public async Task GroupWithoutItsMainFile_IsReported_WhateverTheChangeSetSaysOfTheFile()
    {
        await using var h = await CreateAsync();
        var deleted = File(1);
        var deletedAndHeld = h.AddToBase(2, "$main.txt=held");
        var changed = h.AddToBase(3, "$main.txt=held");
        await h.MakeBaseAsync();

        h.SetGroup(deleted, RepoGroupPlace.Retained, "a.png=1");
        h.SetGroup(deletedAndHeld, RepoGroupPlace.Retained, "a.png=1");
        h.SetGroup(changed, RepoGroupPlace.Files, "a.png=1");
        h.Seal(ChangeSetLine.Deleted(deleted), ChangeSetLine.Deleted(deletedAndHeld), ChangeSetLine.VariantChanged(changed, "a"));

        var chain = await h.ApplyAllAsync();
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Deleted(2, deletedAndHeld, 4)]);
        GroupsOf(chain).Keys.ShouldBe([deletedAndHeld, changed], ignoreOrder: true);
        h.DrainDamage().ShouldBe([.. new[] { deleted, deletedAndHeld, changed }.Select(f => RepoGroupDamage.ForMissingMainFile(new FileId(f)))]);
        h.Status.FilesLeftOut.ShouldBe(3);
    }

    // An empty group is what an add leaves that failed, and no damage. But not where the chain has the file, or was to get it by the plan.
    [TestMethod]
    [DataRow("never there", false)]
    [DataRow("held by the chain", true)]
    [DataRow("emptied after the plan", true)]
    [DataRow("variant alone", true)]
    [DataRow("added", true)]
    public async Task EmptyGroupOfADeletedFile_IsDamageOnlyIfTheFileWasThere(string what, bool isDamage)
    {
        await using var h = await CreateAsync();
        var file = what is "held by the chain" ? h.AddToBase(1, "$main.txt=main") : File(1);
        string[] group = what switch
        {
            "emptied after the plan" => ["$main.txt=main"],
            "variant alone" => ["a.png=1"],
            _ => [],
        };

        h.SetGroup(file, RepoGroupPlace.Retained, group);
        await h.MakeBaseAsync();
        h.Seal(what is "added" ? ChangeSetLine.Added(file) : ChangeSetLine.Deleted(file));

        h.Fake.Calling = call =>
        {
            if (what is "emptied after the plan" && call.Operation is FakeBackupOperation.Commit && call.Key == BackupChainLayout.GetPlanKey(2))
                h.SetGroup(file, RepoGroupPlace.Retained);

            return Task.CompletedTask;
        };

        await h.ApplyAllAsync();
        h.DrainDamage().ShouldBe(isDamage ? [RepoGroupDamage.ForMissingMainFile(new FileId(file))] : []);
        h.Status.FilesLeftOut.ShouldBe(isDamage ? 1 : 0);
    }

    // A marker says that the file was there, so its deletion is recorded and ends the marker, whenever the group was lost: nothing else would end it. But the chain
    // never got the group, and an A would say so: a restore to the run before would leave the file out by it, and not say that it is missing.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MarkedFileThatTheChainLacks_WhoseGroupIsLostWhenItIsDeleted_HasItsDeletionAndNoAdd(bool isLostAfterThePlan)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        var lost = File(1);
        var there = File(2);

        foreach (var file in new[] { lost, there })
        {
            h.Fake.SetObject(h.Address, BackupChainLayout.GetIndeterminateKey(file), []);
            h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main");
        }

        h.Seal(ChangeSetLine.Deleted(lost), ChangeSetLine.Deleted(there));
        ManifestLine[]? planned = null;

        if (!isLostAfterThePlan)
            h.RemoveGroup(lost);

        h.Fake.Calling = call =>
        {
            // The first copy, which is that of the file itself if its group is still there. The plan is committed by then, and says what was to come.
            if (planned is null && call.Operation is FakeBackupOperation.Put)
            {
                planned = ParseManifest(System.Text.Encoding.UTF8.GetString(h.Fake.GetObjects(h.Address)[BackupChainLayout.GetPlanKey(2)])).Lines;
                h.RemoveGroup(lost);
            }

            return Task.CompletedTask;
        };

        var chain = await h.ApplyAllAsync();

        planned.ShouldNotBeNull().Where(l => l.FileGuid == lost).Select(l => l.Kind).ShouldBe(
            isLostAfterThePlan ? [ManifestLineKind.Added, ManifestLineKind.Deleted, ManifestLineKind.Resolved] : [ManifestLineKind.Deleted, ManifestLineKind.Resolved]);

        ManifestOf(chain, 2).Lines.ShouldBe(
        [
            ManifestLine.Deleted(2, lost, 0),
            ManifestLine.Resolved(2, lost),
            ManifestLine.Added(2, there, 4),
            ManifestLine.Deleted(2, there, 4),
            ManifestLine.Resolved(2, there),
        ]);

        GroupsOf(chain).Keys.ShouldBe([there]);
        MarkersOf(chain).ShouldBeEmpty();
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(lost))]);
        h.Status.FilesLeftOut.ShouldBe(1);

        var results = await BackupChainRestoreTests.EvaluateAsync(h, chain, new RestoreSpan(2, 1));
        var result = results.Single(r => r.FileGuid == lost);
        (result.Outcome, result.IsInChain, result.HasDeletion).ShouldBe((RestoreOutcome.Indeterminate, false, true));
        results.Single(r => r.FileGuid == there).Outcome.ShouldBe(RestoreOutcome.LeftOut);
    }

    // Format version 2 accepted extensions that are not well-formed text, which no key can have. The main file is there, so it is not said to be missing.
    [TestMethod]
    public async Task GroupWhoseMainFileHasNoKey_IsLeftOut_AndIsReportedForThatOnly()
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere .NET cannot give a file such a name");

        await using var h = await CreateAsync();
        var file = File(1);
        var healthy = File(2);
        string name = $"$main.a{(char)0xD83D}";
        await h.MakeBaseAsync();

        h.SetGroup(file, RepoGroupPlace.Files, $"{name}=1");
        h.SetGroup(healthy, RepoGroupPlace.Files, "$main.txt=1");
        h.Seal(ChangeSetLine.Added(file), ChangeSetLine.Added(healthy));

        GroupsOf(await h.ApplyAllAsync()).Keys.ShouldBe([healthy]);
        h.DrainDamage().ShouldBe([new(RepoGroupDamageKind.NoBackupKey, new FileId(file), null, name)]);
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    // The number outlasts the reports, the passes that find nothing and the session, but not the instance.
    [TestMethod]
    public async Task FilesLeftOut_AreCountedOverThePassesOfTheInstance()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)), ChangeSetLine.Added(File(2)));
        await h.OpenOwnerAsync();
        h.Status.FilesLeftOut.ShouldBe(0);
        await h.ShouldSucceedAsync();
        h.Status.FilesLeftOut.ShouldBe(2);

        h.DrainDamage().Length.ShouldBe(2);
        h.Seal();
        await h.ShouldSucceedAsync();
        h.Status.FilesLeftOut.ShouldBe(2);

        h.Seal(ChangeSetLine.Resolved(File(1)));
        await h.ShouldSucceedAsync();
        await h.ShouldSucceedAsync();
        h.Status.FilesLeftOut.ShouldBe(3);

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        h.Status.FilesLeftOut.ShouldBe(0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DamageThatAnApplyFinds_IsRaisedByTheEventOfTheRepository(bool hasGroup)
    {
        await using var h = await CreateAsync();

        if (hasGroup)
            h.SetGroup(File(1), RepoGroupPlace.Files, "thumb.png=1");

        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)));
        await h.ApplyAllAsync();

        var raised = new List<RepoCorruptionInfo>();
        h.Owner.Events.CorruptionDetected += raised.Add;
        h.Owner.Events.RaiseQueued();

        var info = raised.ShouldHaveSingleItem();
        (info.Kind, info.FileId, info.VariantId).ShouldBe((RepoCorruptionKind.MissingFile, new FileId(File(1)), null));
        info.Message.ShouldContain(File(1).ToString());
        info.Message.ShouldContain(hasGroup ? "no main file" : "no files");
    }

    [TestMethod]
    public async Task MainFileThatDiffers_IsRaisedWithBothLengths_AndTheChainKeepsWhatItHas()
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=1");
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=mai", "a@1.png=2");
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));
        var chain = await h.ApplyAllAsync();

        // The rest of the group is copied as ever.
        BackupGroupCopyCheck.Show(GroupsOf(chain)[file]).ShouldBe("$main.txt=main a@1.png=2");

        var raised = new List<RepoCorruptionInfo>();
        h.Owner.Events.CorruptionDetected += raised.Add;
        h.Owner.Events.RaiseQueued();

        var info = raised.ShouldHaveSingleItem();
        (info.Kind, info.FileId, info.VariantId).ShouldBe((RepoCorruptionKind.BackupMismatch, new FileId(file), null));
        info.Message.ShouldContain($"with 3 bytes in the repository and with 4 bytes in the backup on the target '{TargetId}'");
    }

    // A variant that is reported once more and has not changed, with a damaged one that the chain reads from its file. A target that has the checksum of the
    // file tells that it is the same.
    [TestMethod]
    [DataRow("the same, with checksums", "one", "one", true)]
    [DataRow("the same, without", "one", null, false)]
    [DataRow("another, with checksums", "two", null, true)]
    public async Task SecondReportOfAVariant_LeavesADamagedOneThatIsReadFromIt_IfTheContentIsKnownToBeTheSame(
        string what, string content, string? expected, bool keepsChecksums)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=one", "b.a.png.alias");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { KeepsChecksums = keepsChecksums });
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", $"a.png={content}", "b.x.alias");
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));
        var group = GroupsOf(await h.ApplyAllAsync())[file];

        group.Read("a").ShouldBe(content, what);
        group.Read("b").ShouldBe(expected, what);
    }

    // An alias of a file that the chain has already does not bring the file again, if the target can tell that it is the same.
    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 1)]
    public async Task NewAliasOfAFileThatHasNotChanged_CopiesTheFileOnlyWithoutChecksums(bool keepsChecksums, int copies)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=one");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { KeepsChecksums = keepsChecksums });
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=one", "b.a.png.alias");
        h.Seal(ChangeSetLine.VariantChanged(file, "b"));
        int puts = 0;

        h.Fake.Calling = call =>
        {
            puts += call.Operation is FakeBackupOperation.Put && call.Key!.EndsWith("/a.png", StringComparison.Ordinal) ? 1 : 0;
            return Task.CompletedTask;
        };

        BackupGroupCopyCheck.Show(GroupsOf(await h.ApplyAllAsync())[file]).ShouldBe("$main.txt=main a.png=one b.a.png.alias");
        puts.ShouldBe(copies);
    }

    // The file goes while the copy compares it, after the plan has been made. It is not the same then, and not another one: the group is listed again, before
    // anything of the chain is given up.
    [TestMethod]
    [DataRow("the group is moved", "one", "one")]
    [DataRow("the variant is another by now", "two", null)]
    public async Task SourceFileThatGoesWhileItIsCompared_HasTheGroupDecidedAgain(string what, string content, string? expected)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=one", "b.a.png.alias");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { KeepsChecksums = true });
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=one", "b.x.alias");
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));
        int comparisons = 0;

        h.Fake.Calling = call =>
        {
            if (IsComparison(call) && ++comparisons is 2)
            {
                h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main", $"a.png={content}", "b.x.alias");
                SetWriteTime(h, file, 5);
            }

            return Task.CompletedTask;
        };

        var group = GroupsOf(await h.ApplyAllAsync())[file];

        comparisons.ShouldBe(3, what);
        group.Read("a").ShouldBe(content, what);
        group.Read("b").ShouldBe(expected, what);
    }

    [TestMethod]
    public async Task SourceFileThatIsAnotherAtEachComparison_FailsThePass_AndDoesNotGoOnForEver()
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=one", "b.a.png.alias");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { KeepsChecksums = true });
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=one", "b.x.alias");
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));
        int comparisons = 0;

        h.Fake.Calling = call =>
        {
            if (IsComparison(call))
                SetWriteTime(h, file, ++comparisons);

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<IOException>().Message.ShouldContain(file.ToString());
        comparisons.ShouldBe(16);

        h.Fake.Calling = null;
        await h.ShouldSucceedAsync();
        GroupsOf(await h.ReadChainAsync())[file].Read("b").ShouldBe("one");
    }

    private static bool IsComparison(FakeBackupCall call)
    {
        return call.Operation is FakeBackupOperation.GetInfo && call.Key!.EndsWith("/a.png", StringComparison.Ordinal);
    }

    private static void SetWriteTime(BackupApplyTestHarness h, Guid file, int seconds)
    {
        var directory = h.Layout.GetGroupDirectory(file) is { Exists: true } group ? group : h.Layout.GetRetainedGroupDirectory(file);
        System.IO.File.SetLastWriteTimeUtc(directory.CombineFile("a.png").PathExport, new DateTime(2027, 1, 1, 0, 0, seconds, DateTimeKind.Utc));
    }

    [TestMethod]
    public async Task SecondReportOfAVariant_OnAFileSystemThatKeepsChecksums_LeavesADamagedOneThatIsReadFromIt()
    {
        await using var h = await CreateAsync(isFileSystem: true);
        var file = h.AddToBase(1, "$main.txt=main", "a.png=one", "b.a.png.alias");
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=one", "b.x.alias");
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));

        BackupGroupCopyCheck.Show(GroupsOf(await h.ApplyAllAsync())[file]).ShouldBe("$main.txt=main a.png=one b.a.png.alias");
    }

    // --- Several change sets ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SeveralChangeSets_AreAppliedInOrder_AndNoneAfterTheLastOneOfThePass(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();

        for (int i = 1; i <= 4; i++)
        {
            h.SetGroup(File((ushort)i), RepoGroupPlace.Files, $"$main.txt={new string('x', i)}");
            h.Seal(ChangeSetLine.Added(File((ushort)i)));
        }

        // A change set of a run that has not completed its steps is on disk and left alone.
        await h.OpenOwnerAsync();
        (await h.PassAsync(4)).AppliedThroughRun.ShouldBe(4);
        h.ReadCursor().AsOf.ShouldBe(Reference(4));

        var chain = await h.ReadChainAsync();
        BackupsOf(chain).ShouldBe(["0000000001.manifest", "0000000002.manifest", "0000000003.manifest", "0000000004.manifest"]);
        GroupsOf(chain).Keys.ShouldBe([File(1), File(2), File(3)], ignoreOrder: true);
        ((await h.ReadInfoAsync()).AsOf, (await h.ReadInfoAsync()).Bytes).ShouldBe((Reference(4), 6));

        for (int run = 2; run <= 4; run++)
        {
            var (header, lines, _) = ManifestOf(chain, run);
            (header.Newest, header.Previous).ShouldBe((Reference(run), Reference(run - 1)));
            lines.ShouldBe([ManifestLine.Added(run, File((ushort)(run - 1)), run - 1)]);
        }

        await h.ShouldSucceedAsync(5);
        GroupsOf(await h.ReadChainAsync()).Count.ShouldBe(4);
    }

    // The runs of a repository are not numbered without gaps: a run with nothing to report seals nothing, and another chain can have taken a number.
    [TestMethod]
    public async Task RunNumbersWithGaps_AreFollowedByTheChangeSetsThemselves()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=1");
        h.WriteChangeSet(new ChangeSetHeader(Reference(5), Reference(1), Times(5)), ChangeSetLine.Added(File(1)));
        h.WriteChangeSet(new ChangeSetHeader(Reference(9), Reference(5), Times(9)));

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(9);

        BackupsOf(await h.ReadChainAsync()).ShouldBe(["0000000001.manifest", "0000000005.manifest", "0000000009.manifest"]);
    }

    // More groups than one batch takes, whose copies need every stage.
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(100)]
    public async Task BatchesOfAnySize_BringTheSame(int size)
    {
        await using var h = await CreateAsync();
        var lines = new List<ChangeSetLine>();

        for (ushort i = 1; i <= 10; i++)
        {
            var file = h.AddToBase(i, "$main.txt=main", "a.png=1", RepoGroupEntryName.Alias("b", 0, "a", 0, ".png"), "c.png=3");
            lines.AddRange([ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"), ChangeSetLine.VariantChanged(file, "c")]);
        }

        await h.MakeBaseAsync();

        foreach (var file in h.Base.Keys)
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a@1.png=22", RepoGroupEntryName.Alias("c", 1, "a", 1, ".png"));

        h.Seal(lines);
        h.MaxBatchGroups = size;

        int flushes = 0;
        h.Fake.Calling = call =>
        {
            flushes += call.Operation is FakeBackupOperation.Flush ? 1 : 0;
            return Task.CompletedTask;
        };

        var chain = await h.ApplyAllAsync();

        foreach (var group in GroupsOf(chain).Values)
            BackupGroupCopyCheck.Show(group).ShouldBe("$main.txt=main a@1.png=22 c@1.a@1.png.alias");

        // A flush for each stage that a batch has something for: the data files, the aliases, and the removals of aliases and of data files.
        flushes.ShouldBe(4 * (int)Math.Ceiling(10.0 / size));
    }

    // A batch takes no more groups once it has as many bytes to copy as it may. Groups with nothing to copy count for nothing.
    [TestMethod]
    [DataRow(1, 7)]
    [DataRow(8, 4)]
    [DataRow(9, 3)]
    [DataRow(1000, 1)]
    public async Task Batch_IsEndedByTheBytesThatItHasToCopy(int bytes, int batches)
    {
        await using var h = await CreateAsync();
        var lines = new List<ChangeSetLine>();

        for (ushort i = 1; i <= 14; i++)
        {
            var file = i % 2 is 0 ? h.AddToBase(i, "$main.txt=held") : File(i);
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
            lines.Add(ChangeSetLine.Added(file));
        }

        await h.MakeBaseAsync();
        h.Seal(lines);
        h.MaxBatchBytes = bytes;
        int flushes = 0;

        h.Fake.Calling = call =>
        {
            flushes += call.Operation is FakeBackupOperation.Flush ? 1 : 0;
            return Task.CompletedTask;
        };

        GroupsOf(await h.ApplyAllAsync()).Count.ShouldBe(14);
        flushes.ShouldBe(batches);
    }

    // --- The order of the calls ---

    [TestMethod]
    public async Task Pass_MakesItsCallsInTheOrderThatTheChainNeeds()
    {
        await using var h = await CreateAsync();
        var resolved = h.AddToBase(1, "$main.txt=main");
        var added = File(2);
        await h.MakeBaseAsync(new FakeBackupTarget(1) { Visibility = FakeBackupVisibility.AtFlush });
        h.Seal(ChangeSetLine.Indeterminate(resolved));
        await h.ApplyAllAsync();

        h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=main", RepoGroupEntryName.Alias("thumb", 0, null, 0, ".txt"));
        h.Seal(ChangeSetLine.Resolved(resolved), ChangeSetLine.Indeterminate(added));

        var calls = new List<string>();

        h.Fake.Calling = call =>
        {
            string cursor = $"cursor {h.ReadCursor().AsOf.Run}";
            string? key = call.Key?.Replace(BackupChainLayout.GetGroupKey(added), "ADDED").Replace(added.ToString(), "ID");
            calls.Add($"{call.Operation} {key}, {cursor}".Replace(" ,", ","));
            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();

        string group = BackupChainLayout.GetGroupKey(resolved) + "/";

        calls.ShouldBe(
        [
            "OpenWriter, cursor 2",
            "OpenRead chain.info, cursor 2",
            "List backups/, cursor 2",
            "OpenRead backups/0000000003.plan, cursor 2",
            "List indeterminate/, cursor 2",
            $"List {group}, cursor 2",
            "List ADDED/, cursor 2",
            "Commit backups/0000000003.plan, cursor 2",
            $"List {group}, cursor 2",
            "List ADDED/, cursor 2",
            "Put ADDED/$main.txt, cursor 2",
            "Flush, cursor 2",
            "Put ADDED/thumb.$main.txt.alias, cursor 2",
            "Flush, cursor 2",
            "Put indeterminate/ID, cursor 2",
            "Commit backups/0000000003.manifest, cursor 2",
            "Delete, cursor 2",
            "Commit chain.info, cursor 2",
        ]);

        h.ReadCursor().AsOf.ShouldBe(Reference(3));
    }

    // --- The remote backup service ---

    // What an apply asks of a target that holds its clients to the rules of the plan's 10.10. Some of the rows have a mark (see BackupTargetTestGap), which says
    // what the plan of a group still asks for.
    [TestMethod]
    [DataRow("nothing but variants", "$main.txt=main a.png=1", "$main.txt=main a.png=22")]
    [DataRow("a main file that is there", "$main.txt=main", "$main.txt=main a.png=1")]
    [DataRow("a main file of another length", "$main.txt=main", "$main.txt=longer")]
    [DataRow("a main file with another extension", "$main.txt=main", "$main.jpg=main")]
    [DataRow("one main file where the chain has two", "$main.jpg=11 $main.txt=main", "$main.txt=main")]
    [DataRow("an alias that cannot be read", "$main.txt=main x.alias=", "$main.txt=main")]
    [DataRow("a marker of format version 2", "$main.txt=main a.b.rebase=", "$main.txt=main")]
    [DataRow("a name that nobody knows", "$main.txt=main thumbs.db.x=", "$main.txt=main")]
    public async Task WriteOnceTarget_IsAskedForNothingThatItRefuses(string what, string chain, string source)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, chain.Split(' '));
        await h.MakeBaseAsync(new FakeBackupTarget(1) { IsWriteOnce = true });
        h.SetGroup(file, RepoGroupPlace.Files, source.Split(' '));
        h.Seal(ChangeSetLine.Added(file), ChangeSetLine.VariantChanged(file, "a"));
        await h.OpenOwnerAsync();
        var status = await h.PassAsync();

        await BackupTargetTestGap.RunAsync(BackupTargetTestGap.FindForApply(what), () =>
        {
            h.Fake.RefusedCalls.Select(c => $"{c.Operation} {c.Key?.Split('/')[^1]}").ToArray().ShouldBeEmpty();
            status.State.ShouldBe(BackupTargetState.UpToDate, $"{status.Failure}");
            return Task.CompletedTask;
        });
    }

    // --- What the status says of the chain ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Status_SaysHowFarTheChainIsTrimmed_UnlessTheTargetTrimsItself(bool trimsItself)
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=main");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { IsTrimmingItself = trimsItself });
        await h.ChangeInfoAsync(info => info with { TrimmedThrough = new BackupRunBound(1, RepoOwnerTestHarness.StartTime.UtcDateTime) });
        await h.OpenOwnerAsync();

        var status = await h.PassAsync(1);
        (status.ChainBytes, status.TrimmedThroughRun).ShouldBe((4, trimsItself ? null : 1));
    }

    // The byte total is what the applies have counted, and a wrong one is no reason to stop.
    [TestMethod]
    public async Task ByteTotalThatIsTooLow_DoesNotGoBelowZero()
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=12345");
        await h.MakeBaseAsync();
        await h.ChangeInfoAsync(info => info with { Bytes = 2 });
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));

        var chain = await h.ApplyAllAsync();

        GroupsOf(chain)[file].Files.Keys.ShouldBe(["$main.txt"]);
        ManifestOf(chain, 2).BytesChange.ShouldBe(-5);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(0);
    }

    // As many keys in one call as a service takes that has a limit.
    [TestMethod]
    [DataRow(1000, 1)]
    [DataRow(2001, 3)]
    public async Task Deletion_OfManyKeys_IsMadeInCallsOfAThousand(int count, int calls)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        int deletions = 0;

        h.Fake.Calling = call =>
        {
            deletions += call.Operation is FakeBackupOperation.Delete ? 1 : 0;
            return Task.CompletedTask;
        };

        await using var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken);
        var keys = Enumerable.Range(0, count).Select(_ => BackupChainLayout.GetIndeterminateKey(Guid.NewGuid()));
        await writer.DeleteAllAsync(keys, TestContext.CancellationToken);

        deletions.ShouldBe(calls);
    }

    // --- The values of the policy ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ValuesOfThePolicy_AreWrittenWhereTheyDiffer_AlsoWithNothingToApply(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();

        var before = await h.ReadInfoAsync();
        await h.ShouldSucceedAsync(1);
        (await h.ReadInfoAsync()).ShouldBe(before);

        await h.ChangeInfoAsync(info => info.WithPolicyValues(
            new BackupPolicy(TimeSpan.FromDays(400), "x")
            {
                TimeValidation = BackupTimeValidation.ReferenceSource, AllowedClockOffset = TimeSpan.FromMinutes(9),
            }));

        // A run looks at a target that has nothing to apply once in a session and once after a change of the policy, which are the ways in which the values
        // of a chain come to differ. So a new session finds them.
        await h.OpenOwnerAsync();

        var other = await h.ReadInfoAsync();
        await h.ShouldSucceedAsync(1);

        var after = await h.ReadInfoAsync();
        after.WriteId.ShouldNotBe(other.WriteId);
        after.ShouldBe(before with { WriteId = after.WriteId });

        // With something to apply, both are written.
        await h.ChangeInfoAsync(info => info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(400), "x")));
        h.Seal();
        await h.ShouldSucceedAsync();
        after = await h.ReadInfoAsync();
        after.ShouldBe(before with { WriteId = after.WriteId, AsOf = Reference(2) });
    }

    // The record of the time that runs were sealed before does not say which clock gave it, so it goes when the policy asks for a better one, and only then.
    [TestMethod]
    [DataRow(BackupTimeValidation.SystemClock, BackupTimeValidation.ReferenceSource, false)]
    [DataRow(BackupTimeValidation.ReferenceSource, BackupTimeValidation.SystemClock, true)]
    [DataRow(BackupTimeValidation.SystemClock, BackupTimeValidation.SystemClock, true)]
    [DataRow(BackupTimeValidation.ReferenceSource, BackupTimeValidation.ReferenceSource, true)]
    public async Task RecordOfTheSealTime_GoesWhereThePolicyGoesOverToAReferenceSource(BackupTimeValidation from, BackupTimeValidation to, bool isKept)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        var record = new BackupRunBound(1, RepoOwnerTestHarness.StartTime.UtcDateTime);
        var before = await SetValidationAsync(h, from, to, record);

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(1);

        var after = await h.ReadInfoAsync();
        (after.Retention, after.TimeValidation, after.AllowedClockOffset).ShouldBe((TimeSpan.FromDays(45), to, TimeSpan.FromMinutes(9)));
        after.SealedBefore.ShouldBe(isKept ? record : null);
        after.ShouldBe(before.WithPolicyValues(PolicyOf(to)) with { WriteId = after.WriteId, SealedBefore = after.SealedBefore });

        // The apply that follows does not bring it back.
        h.Seal();
        await h.ShouldSucceedAsync();
        (await h.ReadInfoAsync()).SealedBefore.ShouldBe(isKept ? record : null);
    }

    // The values and the record are one commit, so the chain has both as they were or both as they are to be. A chain without a record gets none.
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public async Task RecordOfTheSealTime_GoesWithTheValuesOfThePolicy_WhereThePassEndsAtTheirCommit(bool isCarriedOut, bool hasRecord)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        BackupRunBound? record = hasRecord ? new BackupRunBound(1, RepoOwnerTestHarness.StartTime.UtcDateTime) : null;
        var before = await SetValidationAsync(h, BackupTimeValidation.SystemClock, BackupTimeValidation.ReferenceSource, record);
        var expected = before.WithPolicyValues(PolicyOf(BackupTimeValidation.ReferenceSource)) with { SealedBefore = null };
        h.Seal();

        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable)
        {
            Key = BackupChainLayout.ChainInfoFileKey,
            IsCarriedOut = isCarriedOut,
        });

        await h.OpenOwnerAsync();
        await h.ShouldStopAsync(BackupTargetState.Failed);
        var between = await h.ReadInfoAsync();
        between.ShouldBe((isCarriedOut ? expected : before) with { WriteId = between.WriteId });

        await h.ShouldSucceedAsync();
        var after = await h.ReadInfoAsync();
        after.ShouldBe(expected with { WriteId = after.WriteId, AsOf = Reference(2) });
    }

    private static BackupPolicy PolicyOf(BackupTimeValidation validation)
    {
        return new BackupPolicy(TimeSpan.FromDays(45), TargetId) { TimeValidation = validation, AllowedClockOffset = TimeSpan.FromMinutes(9) };
    }

    // Gives the chain the values of another policy than that of the repository, which goes by the other validation.
    private static async Task<BackupChainInfoFile> SetValidationAsync(
        BackupApplyTestHarness h, BackupTimeValidation chain, BackupTimeValidation repository, BackupRunBound? record)
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(400), "x") { TimeValidation = chain };
        h.Repo.AttachPolicyOnDisk(PolicyOf(repository));
        await h.ChangeInfoAsync(info => info.WithPolicyValues(policy) with { SealedBefore = record });

        return await h.ReadInfoAsync();
    }
}
