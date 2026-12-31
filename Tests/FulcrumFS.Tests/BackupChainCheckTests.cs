using System.Text;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The check of a chain that every pass begins with (the plan's 9.3 and 10.3, step 1): what stops a target before anything is written, and what an interrupted
// apply leaves that is no reason to stop.
[PrefixTestClass]
public sealed class BackupChainCheckTests
{
    public required TestContext TestContext { get; set; }

    private static readonly Guid _file = BackupTestSupport.MakeFile(1, 1);

    // Each problem of a chain or of the change sets that the pass would apply to it. The repository has the change sets 2 to 4, and the cursor and the chain
    // are at the run 1.
    [TestMethod]
    [DataRow("chain missing", "not on the target")]
    [DataRow("chain.info missing", "not on the target")]
    [DataRow("chain.info malformed", "cannot be read")]
    [DataRow("chain.info of a newer version", "cannot be read")]
    [DataRow("another chain", "is that of another chain")]
    [DataRow("another repository", "is that of another chain")]
    [DataRow("closed", "is closed")]
    [DataRow("being deleted", "is being deleted")]
    [DataRow("another content", "holds the content")]
    [DataRow("no base", "no complete base")]
    [DataRow("as of another change set of the run", "is as of the change set")]
    [DataRow("as of the next run by another change set", "is as of the change set")]
    [DataRow("as of two runs ahead", "is as of the change set")]
    [DataRow("manifest of the next run by another change set", "has a manifest of run 2")]
    [DataRow("manifest of the next run of another chain", "has a manifest of run 2")]
    [DataRow("manifest of the next run damaged", "has a manifest of run 2")]
    [DataRow("manifest of a later run", "has a manifest of run 3")]
    [DataRow("plan of the next run by another change set", "the plan of an apply of the change set")]
    [DataRow("plan of the next run of another chain", "the plan of an apply of the change set")]
    [DataRow("plan of a later run", "the plan of an apply of the change set '0000000003")]
    [DataRow("plan of the next run of a newer version", "cannot be read")]
    [DataRow("first change set missing", "The change set of run 3")]
    [DataRow("change set missing in the middle", "The change set of run 4")]
    [DataRow("last change set missing", "no change sets from")]
    [DataRow("last change set another", "The change set of run 4")]
    [DataRow("change set that follows another", "The change set of run 2")]
    [DataRow("change set of another number", "The change set of run 3")]
    [DataRow("change set damaged", "The change set of run 3 cannot be read")]
    [DataRow("cursor at the run by another change set", "no change sets from")]
    public async Task ChainThatIsNotTheOneOfTheCursor_StopsTheTarget_AndNothingIsWritten(string problem, string message)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.SetGroup(_file, RepoGroupPlace.Files, "$main.txt=main");

        for (int run = 2; run <= 4; run++)
            h.Seal(ChangeSetLine.Added(_file));

        // Whatever is written to a chain first would be seen.
        await h.ChangeInfoAsync(info => info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(400), "x")));
        await ArrangeAsync(h, problem);

        var before = h.Fake.GetObjects(h.Address);
        var cursor = h.ReadCursor();
        await h.OpenOwnerAsync();

        // It stays like this until somebody does something about it.
        for (int i = 0; i < 2; i++)
        {
            var failure = await h.ShouldStopAsync();
            failure.ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain(message);

            var after = h.Fake.GetObjects(h.Address);
            after.Keys.ShouldBe(before.Keys);
            after.Values.ShouldBe(before.Values);
            h.ReadCursor().ShouldBe(cursor);
            h.TempEntries.ShouldBeEmpty();
        }

        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
    }

    private static async Task ArrangeAsync(BackupApplyTestHarness h, string problem)
    {
        const string InfoKey = BackupChainLayout.ChainInfoFileKey;
        var info = await h.ReadInfoAsync();
        var other = new ChangeSetReference(2, Guid.NewGuid());

        switch (problem)
        {
            case "chain missing":
                h.Fake.RemoveChain(h.Address);
                break;
            case "chain.info missing":
                h.Fake.RemoveObject(h.Address, InfoKey);
                break;
            case "chain.info malformed":
                h.Fake.SetObject(h.Address, InfoKey, "version=1\n"u8.ToArray());
                break;
            case "chain.info of a newer version":
                h.Fake.SetObject(h.Address, InfoKey, "version=2\n"u8.ToArray());
                break;
            case "another chain":
                SetInfo(new BackupChainInfoFile(Guid.NewGuid(), info.RepositoryId, info.Content, Policy) { AsOf = info.AsOf, FirstRestorableRun = 2 });
                break;
            case "another repository":
                SetInfo(new BackupChainInfoFile(info.ChainId, Guid.NewGuid(), info.Content, Policy) { AsOf = info.AsOf, FirstRestorableRun = 2 });
                break;
            case "closed":
                SetInfo(info with { Closing = new BackupChainClosing(1, null) });
                break;
            case "being deleted":
                SetInfo(info with { Closing = new BackupChainClosing(1, null), IsBeingDeleted = true });
                break;
            case "another content":
                SetInfo(new BackupChainInfoFile(info.ChainId, info.RepositoryId, BackupTargetContent.DeletedFilesOnly, Policy)
                {
                    AsOf = info.AsOf,
                    FirstRestorableRun = 2,
                });
                break;
            case "no base":
                SetInfo(info with { AsOf = null, FirstRestorableRun = null });
                break;
            case "as of another change set of the run":
                SetInfo(info with { AsOf = new ChangeSetReference(1, Guid.NewGuid()) });
                break;
            case "as of the next run by another change set":
                SetInfo(info with { AsOf = other });
                break;
            case "as of two runs ahead":
                SetInfo(info with { AsOf = Reference(3) });
                break;
            case "manifest of the next run by another change set":
                SetManifest(new ManifestHeader(info.ChainId, other, 2, Reference(1), Times(2)));
                break;
            case "manifest of the next run of another chain":
                SetManifest(new ManifestHeader(Guid.NewGuid(), Reference(2), 2, Reference(1), Times(2)));
                break;
            case "manifest of the next run damaged":
                h.Fake.SetObject(h.Address, BackupChainLayout.GetManifestKey(2), "FULCRUMFS MANIFEST 1\n"u8.ToArray());
                break;
            case "manifest of a later run":
                SetManifest(new ManifestHeader(info.ChainId, Reference(3), 3, Reference(2), Times(3)));
                break;
            case "plan of the next run by another change set":
                SetPlan(new ManifestHeader(info.ChainId, other, 2, Reference(1), Times(2)));
                break;
            case "plan of the next run of another chain":
                SetPlan(new ManifestHeader(Guid.NewGuid(), Reference(2), 2, Reference(1), Times(2)));
                break;
            case "plan of a later run":
                SetPlan(new ManifestHeader(info.ChainId, Reference(3), 3, Reference(2), Times(3)));
                break;
            case "plan of the next run of a newer version":
                h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(2), "FULCRUMFS MANIFEST 2\n"u8.ToArray());
                break;
            case "first change set missing":
                h.Layout.Backup.GetChangeSetFile(2).Delete();
                break;
            case "change set missing in the middle":
                h.Layout.Backup.GetChangeSetFile(3).Delete();
                break;
            case "last change set missing":
                h.Layout.Backup.GetChangeSetFile(4).Delete();
                break;
            case "last change set another":
                h.WriteChangeSet(new ChangeSetHeader(Reference(4), new ChangeSetReference(3, Guid.NewGuid()), Times(4)));
                break;
            case "change set that follows another":
                h.WriteChangeSet(new ChangeSetHeader(Reference(2), new ChangeSetReference(1, Guid.NewGuid()), Times(2)));
                break;
            case "change set of another number":
                // Everything but the name of its file fits.
                h.Layout.Backup.GetChangeSetFile(3).Delete();
                h.Layout.Backup.GetChangeSetFile(2).CopyTo(h.Layout.Backup.GetChangeSetFile(3));
                h.Layout.Backup.GetChangeSetFile(2).Delete();
                h.WriteChangeSet(new ChangeSetHeader(Reference(4), Reference(2), Times(4)));
                break;
            case "change set damaged":
                string path = h.Layout.Backup.GetChangeSetFile(3).PathExport;
                byte[] content = File.ReadAllBytes(path);
                content[^3] ^= 1;
                File.WriteAllBytes(path, content);
                break;
            default:
                var asOf = new ChangeSetReference(4, Guid.NewGuid());
                h.WriteCursor(asOf);
                SetInfo(info with { AsOf = asOf });
                break;
        }

        void SetInfo(BackupChainInfoFile file) => h.Fake.SetObject(h.Address, InfoKey, file.GetContent(Guid.NewGuid()));

        void SetManifest(ManifestHeader header)
        {
            h.Fake.SetObject(h.Address, BackupChainLayout.GetManifestKey(header.LastRun), RestoreTestHarness.Write(header, []));
        }

        void SetPlan(ManifestHeader header)
        {
            h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(header.LastRun), RestoreTestHarness.Write(header, [], isPlan: true));
        }
    }

    // A repository that was set back and has sealed nothing since. The chain is ahead of it, although chain.info does not say so yet.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ChainThatIsAhead_StopsTheTarget_WhereThereIsNothingToApply(bool isManifest)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        await h.ChangeInfoAsync(info => info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(400), "x")));
        var header = new ManifestHeader(h.Address.ChainId, Reference(2), 2, Reference(1), Times(2));
        string key = isManifest ? BackupChainLayout.GetManifestKey(2) : BackupChainLayout.GetPlanKey(2);
        h.Fake.SetObject(h.Address, key, RestoreTestHarness.Write(header, [], !isManifest));
        string before = await h.DescribeChainAsync();
        await h.OpenOwnerAsync();

        (await h.PassAsync(1)).Failure.ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain("the repository has nothing more for it");
        (await h.DescribeChainAsync()).ShouldBe(before);
    }

    // Nothing was copied under a plan that was never complete. It is replaced when the chain comes to its run.
    [TestMethod]
    public async Task PlanOfALaterRunThatCannotBeRead_IsNoReasonToStop()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(3), "something"u8.ToArray());
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(1);

        h.Seal();
        await h.ShouldSucceedAsync();
        h.Seal();
        await h.ShouldSucceedAsync();
        BackupsOf(await h.ReadChainAsync()).ShouldBe(["0000000001.manifest", "0000000002.manifest", "0000000003.manifest"]);
    }

    // The chain of a target that was stopped for a plan can still be read, and shows what the apply had done: a file that it had copied is indeterminate by the
    // plan, which stays, and a variant that it had deleted is not there.
    [TestMethod]
    public async Task ChainThatWasLeftUnderAForeignPlan_IsReadAsTheApplyLeftIt()
    {
        await using var h = await CreateAsync(isFileSystem: true);
        var file = h.AddToBase(1, "$main.txt=main", "a.png=1", "b.png=2");
        var copied = BackupTestSupport.MakeFile(2, 2);
        await h.MakeBaseAsync();
        var header = new ManifestHeader(h.Address.ChainId, new ChangeSetReference(2, Guid.NewGuid()), 2, Reference(1), Times(2));

        await using (var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken))
        {
            await CommitAsync(writer, BackupChainLayout.GetPlanKey(2), RestoreTestHarness.Write(header, [ManifestLine.Added(2, copied, 6)], isPlan: true));
            await writer.PutAsync($"{BackupChainLayout.GetGroupKey(copied)}/$main.txt", BackupContent.FromBytes("copied"u8.ToArray()), default);
            await writer.FlushAsync(default);
            await writer.DeleteAllAsync([$"{BackupChainLayout.GetGroupKey(file)}/a.png"], default);
            await writer.FlushAsync(default);
        }

        h.Seal();
        await h.OpenOwnerAsync();

        // Nobody is to be led to deleting the plan.
        (await h.ShouldStopAsync()).Message.ShouldContain("The plan is to stay where it is");

        var info = new BackupChainInfo(await h.ReadInfoAsync());
        await using var repo = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)h.Target, info);
        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(repo, TestContext.CancellationToken);

        entries.Keys.ShouldBe([file, copied], ignoreOrder: true);
        (entries[file].IsIndeterminate, entries[copied].IsIndeterminate).ShouldBe((false, true));
        (await repo.GetGroupAsync(new FileId(file), TestContext.CancellationToken)).VariantFiles.ShouldHaveSingleItem().VariantId.ShouldBe("b");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChainThatIsGone_StopsTheTarget_AndIsNotMadeAgain(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();
        h.WriteCursor(Reference(1), chainId: Guid.NewGuid());
        await h.OpenOwnerAsync();

        (await h.PassAsync(1)).Failure.ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain("not on the target");
        (await FileSystemBackupTestChain.ListChainsAsync(h.Target)).ShouldBe([h.Address]);
    }

    [TestMethod]
    public async Task ChainThatWasStopped_GoesOnOnceItsProblemIsGone()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal();
        await h.ChangeInfoAsync(info => info with { Closing = new BackupChainClosing(1, null) });
        await h.OpenOwnerAsync();
        await h.ShouldStopAsync();

        await h.ChangeInfoAsync(info => info with { Closing = null });
        await h.ShouldSucceedAsync();
        (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(2));
    }

    // One change set ahead is what an apply leaves that was interrupted before it wrote the cursor. The manifest is not asked for, since a target that trims
    // itself can have removed it by then.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChainOneChangeSetAhead_OnlyGetsItsCursor_AndGoesOn(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();

        // It would be copied if the change set were applied again.
        h.SetGroup(_file, RepoGroupPlace.Files, "$main.txt=main");
        h.Seal(ChangeSetLine.Added(_file));
        await h.ChangeInfoAsync(info => info with { AsOf = Reference(2) });
        string before = await h.DescribeChainAsync();

        await h.ApplyAllAsync();
        (await h.DescribeChainAsync()).ShouldBe(before);
        h.ReadCursor().AsOf.ShouldBe(Reference(2));

        // The same with more to apply.
        h.WriteCursor(Reference(1));
        h.Seal(ChangeSetLine.Added(_file));
        ManifestOf(await h.ApplyAllAsync(), 3).Lines.ShouldBe([ManifestLine.Added(3, _file, 4)]);
    }

    // The cursor says that the base is complete, and only the file of the base is left to be removed.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BaseFileBesideTheCursor_IsRemovedIfItIsOfTheSameChain(bool isSameChain)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        var file = new BackupBaseFile(isSameChain ? h.Address.ChainId : Guid.NewGuid(), BackupTargetContent.AllFiles, Reference(1));
        BackupKeyFile.Write(h.Layout.Backup.GetBaseFile(TargetId), file.GetContent());
        h.Seal();

        await h.ApplyAllAsync();
        h.Layout.Backup.GetBaseFile(TargetId).Exists.ShouldBe(!isSameChain);
    }

    // --- What cannot be done yet, and a lease that is held ---

    // The base and the chains of deleted files only are built by later slices. Until then such a pass fails without a call to the target, and holds the gate.
    [TestMethod]
    [DataRow("no cursor")]
    [DataRow("base under way")]
    [DataRow("deleted files only")]
    public async Task TargetThatNeedsWhatIsNotBuilt_FailsBeforeTheTargetIsAskedForAnything(string what)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Layout.Backup.GetCursorFile(TargetId).Delete();

        if (what is "base under way")
        {
            var file = new BackupBaseFile(h.Address.ChainId, BackupTargetContent.AllFiles, Reference(1));
            BackupKeyFile.Write(h.Layout.Backup.GetBaseFile(TargetId), file.GetContent());
        }
        else if (what is "deleted files only")
        {
            const BackupTargetContent Content = BackupTargetContent.DeletedFilesOnly;
            var policy = new BackupPolicy(TimeSpan.FromDays(30), new BackupPolicyTarget(TargetId) { Content = Content })
            {
                TimeValidation = BackupTimeValidation.SystemClock,
            };

            h.Repo.AttachPolicyOnDisk(policy);
            BackupKeyFile.Write(h.Layout.Backup.GetCursorFile(TargetId), new BackupCursorFile(h.Address.ChainId, Content, Reference(1)).GetContent());
        }

        int calls = 0;

        h.Fake.Calling = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        var files = BackupPolicyTestSupport.TargetFiles(h.Layout);

        h.CompleteRun(1, startsBase: true);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Status.State is BackupTargetState.Failed);

        h.Status.Failure.ShouldBeOfType<NotSupportedException>();
        calls.ShouldBe(0);
        BackupPolicyTestSupport.TargetFiles(h.Layout).ShouldBe(files);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LeaseThatAnotherWriterHolds_EndsThePass_AndTheNextRunTriesAgain(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();
        h.Seal();
        await h.OpenOwnerAsync();
        string before = await h.DescribeChainAsync();

        await using (await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken))
        {
            var failure = await h.ShouldStopAsync(BackupTargetState.Failed);
            failure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
        }

        (await h.DescribeChainAsync()).ShouldBe(before);
        await h.ShouldSucceedAsync();
    }

    // The writer is given up however the pass ends, so nobody has to wait for it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Writer_IsGivenUpAtTheEndOfEveryPass(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(1);
        await (await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken)).DisposeAsync();

        await h.ChangeInfoAsync(info => info with { Closing = new BackupChainClosing(1, null) });

        // A run looks at a target that has nothing to apply once in a session, so a new one finds what the chain says now.
        await h.OpenOwnerAsync();
        (await h.PassAsync(1)).State.ShouldBe(BackupTargetState.Stopped);
        await (await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken)).DisposeAsync();
    }

    // Nothing of a chain.info that a newer minor version of the library wrote gets lost when this one replaces it.
    [TestMethod]
    public async Task LinesOfChainInfoThatThisVersionDoesNotKnow_StayWhenItIsReplaced()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal();

        string text = (await h.ReadChainAsync())[BackupChainLayout.ChainInfoFileKey];
        text = text.Insert(text.LastIndexOf("crc32c=", StringComparison.Ordinal), "later=yes\n");
        h.Fake.SetObject(h.Address, BackupChainLayout.ChainInfoFileKey, BackupTestSupport.WithChecksum(text));

        (await h.ApplyAllAsync())[BackupChainLayout.ChainInfoFileKey].ShouldContain("later=yes");
    }
}
