using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// Cases around the fixes of the review of the apply of change sets.
[PrefixTestClass]
public sealed class BackupChainFixReviewTests
{
    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // An add that could neither move its main file into the group that it had created nor remove that group leaves it empty, and its transaction records
    // a deletion of the file. A run reports that deletion, of a file that nobody ever had.
    [TestMethod]
    public async Task DeletedFileWhoseAddNeverBroughtAnything_IsNoDamage()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Retained);
        h.Seal(ChangeSetLine.Deleted(File(1)));

        ManifestOf(await h.ApplyAllAsync(), 2).Lines.ShouldBeEmpty();
        h.DrainDamage().ShouldBeEmpty();
        h.Status.FilesLeftOut.ShouldBe(0);
    }

    // A deleted file that an interrupted apply has copied in part and that is then lost is held by its main file alone, and what is missing is reported. The
    // repository has to keep it until the manifest is there, so it is lost whatever the chain has. The same file with a T is reported.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FileThatIsLostAfterAPartOfItWasCopied_IsReported(bool isDeleted)
    {
        await using var h = await CreateAsync();
        var file = File(1);
        h.SetGroup(file, isDeleted ? RepoGroupPlace.Retained : RepoGroupPlace.Files, "$main.txt=main", "a.png=1");
        await h.MakeBaseAsync();
        h.Seal(isDeleted ? ChangeSetLine.Deleted(file) : ChangeSetLine.Added(file));
        await h.OpenOwnerAsync();

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put && call.Key!.EndsWith("a.png", StringComparison.Ordinal))
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        await h.ShouldStopAsync(BackupTargetState.Failed);
        h.Fake.Calling = null;

        // What the target made of the put that was not flushed.
        h.Fake.SetObject(h.Address, BackupChainLayout.GetGroupKey(file) + "/$main.txt", "main"u8.ToArray());
        h.RemoveGroup(file);
        await h.ShouldSucceedAsync();

        GroupsOf(await h.ReadChainAsync())[file].Files.Keys.ShouldBe(["$main.txt"]);
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(file))]);
    }

    // The damage that an apply finds is raised by the attempt that comes to the end of the copies, and not by each one before it for as long as the target fails.
    [TestMethod]
    public async Task DamageThatWasRaised_IsNotRaisedAgainByEachFurtherAttempt()
    {
        await using var h = await CreateAsync();
        h.MaxBatchGroups = 1;
        h.SetGroup(File(2), RepoGroupPlace.Files, "$main.txt=main");
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)), ChangeSetLine.Added(File(2)));
        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Times = 3 });
        await h.OpenOwnerAsync();
        int raised = 0;

        for (int i = 0; i < 3; i++)
        {
            await h.ShouldStopAsync(BackupTargetState.Failed);
            raised += h.DrainDamage().Length;
        }

        await h.ShouldSucceedAsync();
        raised += h.DrainDamage().Length;

        h.Status.FilesLeftOut.ShouldBe(1);
        raised.ShouldBe(1);
    }

    // A chain that is as its own repository left it is not stopped: with a cursor that has lost its last write, in another instance, and with the runs that were
    // sealed meanwhile.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PlanOfTheRepositoryItself_IsGoneOnWith_ByAnotherInstanceAndAnOlderCursor(bool isCursorOlder)
    {
        await using var h = await CreateAsync();
        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=main");
        h.SetGroup(File(2), RepoGroupPlace.Files, "$main.txt=main");
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)));
        await h.ApplyAllAsync();
        h.Seal(ChangeSetLine.Added(File(2)));

        h.Fake.Calling = call =>
        {
            if (call is { Operation: FakeBackupOperation.Commit, Key: "backups/0000000003.manifest" })
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        await h.ShouldStopAsync(BackupTargetState.Failed);
        h.Fake.Calling = null;
        BackupsOf(await h.ReadChainAsync()).ShouldContain("0000000003.plan");

        if (isCursorOlder)
            h.WriteCursor(Reference(1));

        h.Seal();
        var chain = await h.ApplyAllAsync();
        ManifestOf(chain, 3).Lines.ShouldBe([ManifestLine.Added(3, File(2), 4)]);
        BackupsOf(chain).Length.ShouldBe(4);
    }

    // Whatever the groups become between any number of interruptions, the total is what the chain holds.
    [TestMethod]
    [DataRow(false, 10)]
    [DataRow(true, 2)]
    public async Task ByteTotal_IsWhatTheChainHolds_AfterAnyHistory(bool isFileSystem, int seeds)
    {
        string[] entries =
        [
            "a.png", "a@1.png", "a@2.jpg", "b.png", RepoGroupEntryName.Alias("b", 1, "a", 0, ".png"), RepoGroupEntryName.Alias("c", 0, "a", 1, ".png"),
            RepoGroupEntryName.DeleteMarker("a", 0), RepoGroupEntryName.DeleteMarker("b", 0), "$main.jpg",
        ];

        int interrupted = 0;

        for (int seed = 1; seed <= seeds; seed++)
        {
            await using var h = await CreateAsync(isFileSystem);
            var random = new Random(seed);
            h.MaxBatchGroups = random.Next(1, 4);
            var files = new List<Guid>();

            for (ushort i = 1; i <= 4; i++)
                files.Add(h.AddToBase(i, "$main.txt=main", "a.png=" + new string('b', i)));

            for (ushort i = 5; i <= 8; i++)
                files.Add(File(i));

            Change(1);

            for (int run = 0; run < 3; run++)
            {
                // The same files again and again, with every kind of line.
                h.Seal(files.Where(_ => random.Next(3) > 0).SelectMany(f => random.Next(5) switch
                {
                    0 => [ChangeSetLine.Added(f)],
                    1 => [ChangeSetLine.Deleted(f), ChangeSetLine.VariantChanged(f, "a")],
                    2 => [ChangeSetLine.Indeterminate(f)],
                    3 => [ChangeSetLine.Resolved(f), ChangeSetLine.VariantChanged(f, "b")],
                    _ => new[] { ChangeSetLine.VariantChanged(f, "a"), ChangeSetLine.VariantChanged(f, "c") },
                }));
            }

            await h.MakeBaseAsync(isFileSystem ? null : new FakeBackupTarget(seed) { RepeatsPuts = seed % 2 is 0 });
            await h.OpenOwnerAsync();

            for (int i = 0; i < 5 && !isFileSystem; i++)
            {
                int end = random.Next(1, 45);

                h.Fake.Calling = call =>
                {
                    if (--end is 0)
                        h.Fake.CrashWriter(h.Address);
                    else if (call.Operation is FakeBackupOperation.Put && random.Next(6) is 0)
                        Change(3);

                    return Task.CompletedTask;
                };

                interrupted += (await h.PassAsync()).State is BackupTargetState.Failed ? 1 : 0;
                h.Fake.Calling = null;
                Change(3);
            }

            for (long run = isFileSystem ? 2 : 4; run <= 4; run++)
            {
                await h.ShouldSucceedAsync(run, $"seed {seed}");
                Change(2);
            }

            var chain = await h.ReadChainAsync();
            long bytes = (await h.ReadInfoAsync()).Bytes;
            bytes.ShouldBe(GroupsOf(chain).Values.Sum(Size), $"seed {seed}");
            (bytes - h.Base.Values.Sum(Size)).ShouldBe(Enumerable.Range(2, 3).Sum(r => ManifestOf(chain, r).BytesChange), $"seed {seed}");

            string GetContent() => new('z', random.Next(1, 40));

            // Another content for about one group of so many.
            void Change(int oneOf)
            {
                foreach (var file in files.Where(_ => random.Next(oneOf) is 0))
                {
                    int kind = random.Next(10);

                    if (kind is 0)
                    {
                        h.RemoveGroup(file);
                        continue;
                    }

                    // Only data files have content.
                    var group = entries.Where(_ => random.Next(3) is 0)
                        .Select(e => RepoGroupEntry.Parse(e).Kind is RepoGroupEntryKind.Data or RepoGroupEntryKind.Main ? $"{e}={GetContent()}" : e).ToList();

                    if (kind is not 1)
                        group.Add("$main.txt=main");

                    h.SetGroup(file, random.Next(3) is 0 ? RepoGroupPlace.Retained : RepoGroupPlace.Files, [.. group]);
                }
            }
        }

        // Otherwise the histories do not need what this test is about.
        interrupted.ShouldBeGreaterThanOrEqualTo(isFileSystem ? 0 : seeds * 2);
    }

    // --- What no other test holds ---

    // A plan is that of the next change set only under the key of its run.
    [TestMethod]
    public async Task PlanOfTheNextChangeSet_UnderTheKeyOfALaterRun_StopsTheTarget()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal();
        var header = new ManifestHeader(h.Address.ChainId, Reference(2), 2, Reference(1), Times(2));
        h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(3), RestoreTestHarness.Write(header, [], isPlan: true));
        await h.OpenOwnerAsync();

        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>();
    }

    // The group of a file of which a variant changed can have gone by a later deletion, which is no damage.
    [TestMethod]
    public async Task GroupThatIsGone_OfAFileOfWhichOnlyAVariantChanged_IsNoDamage()
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main");
        await h.MakeBaseAsync();
        h.RemoveGroup(file);
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));
        await h.ApplyAllAsync();

        h.DrainDamage().ShouldBeEmpty();
        h.Status.FilesLeftOut.ShouldBe(0);
    }

    // A file that is put back before the manifest is there is not left out, and is not counted any more.
    [TestMethod]
    public async Task FileThatIsPutBackBeforeTheNextAttempt_IsNotCountedAsLeftOut()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)));
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = BackupChainLayout.GetManifestKey(2) });
        await h.OpenOwnerAsync();
        await h.ShouldStopAsync(BackupTargetState.Failed);

        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=main");
        await h.ShouldSucceedAsync();

        // The plan was made without the file, so it is in the chain with no record.
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([File(1)]);
        h.Status.FilesLeftOut.ShouldBe(0);
    }

    // The work of an instance is that on all of its targets, and on the chain that takes the place of another.
    [TestMethod]
    public async Task FilesLeftOut_AreCountedForEachChain()
    {
        await using var h = await CreateAsync();
        await h.OpenOwnerAsync();
        var work = new BackupTargetWork(h.Owner, h.Repo.Time);
        var chain = Guid.NewGuid();
        work.SetFilesLeftOut(Guid.NewGuid(), 2, 5);
        work.SetFilesLeftOut(chain, 2, 3);
        work.SetFilesLeftOut(chain, 3, 1);

        work.GetFilesLeftOut(chain).ShouldBe(4);
        work.GetFilesLeftOut(Guid.NewGuid()).ShouldBe(0);
    }

    // --- What a restore makes of it ---

    // A file that was missing and was put back comes to the chain with its next change. Only a deletion then has a record that leaves it out of the restores to the
    // runs in between: a file of which a variant changed counts as an old one, which every restore gives as live.
    [TestMethod]
    [DataRow(false, "LeftOut")]
    [DataRow(true, "Live")]
    public async Task FileThatWasPutBack_IsLeftOutOfTheRestoresInBetween_OnlyIfItsNextChangeIsItsDeletion(bool isVariantChanged, string outcome)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)));
        await h.ApplyAllAsync();
        h.SetGroup(File(1), isVariantChanged ? RepoGroupPlace.Files : RepoGroupPlace.Retained, "$main.txt=main", "a.png=1");
        h.Seal();
        h.Seal(isVariantChanged ? ChangeSetLine.VariantChanged(File(1), "a") : ChangeSetLine.Deleted(File(1)));
        await h.ApplyAllAsync();

        (await GetOutcomeAsync(h, File(1), new RestoreSpan(3, 3))).ToString().ShouldBe(outcome);
    }

    private static async Task<RestoreOutcome> GetOutcomeAsync(BackupApplyTestHarness h, Guid file, RestoreSpan span)
    {
        var chain = await h.ReadChainAsync();
        var directory = h.Repo.Root.CombineDirectory("restore", PathOptions.None);
        directory.Create();
        using var evaluator = new RestoreEvaluator(
            h.Address.ChainId, span, trimmedThrough: null, MarkersOf(chain), directory, new RestoreEvaluatorOptions(), CancellationToken.None);

        foreach (var (key, text) in chain.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)))
            evaluator.AddManifest(key, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));

        var walk = GroupsOf(chain).Keys.OrderBy(BackupChainLayout.GetGroupKey, StringComparer.Ordinal);
        return (await evaluator.EvaluateAsync(walk.ToAsyncEnumerable()).ToListAsync()).Single(r => r.FileGuid == file).Outcome;
    }
}
