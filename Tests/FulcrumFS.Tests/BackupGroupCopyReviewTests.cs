using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What the review of slice T2 found, each as the smallest case of it.
[PrefixTestClass]
public sealed class BackupGroupCopyReviewTests
{
    private const string AliasOfA = "b.a.png.alias";

    // --- What was wrong ---

    // The numbering of "a" has started again, so its new file replaces the old one under the alias that "b" had. The apply ends before the alias is deleted: at
    // each of its flushes, and with each seed other puts of that stage are there.
    [TestMethod]
    [DataRow("$main.txt=main a.png=new", null, DisplayName = "b was retired")]
    [DataRow("$main.txt=main a.png=new b@1.png=two", "two", DisplayName = "b was replaced")]
    [DataRow("$main.txt=main a.png=new b.png=two", "two", DisplayName = "b was retired and added again")]
    public async Task ApplyThatEndsBeforeTheDeletions_NeverLeavesAVariantWithTheContentOfAnother(string source, string? contentOfB)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=old", AliasOfA);
        h.SetGroup(file, RepoGroupPlace.Files, source.Split(' '));
        h.Seal(ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"));
        var wrong = new SortedSet<string>();

        for (int seed = 0; seed < 8; seed++)
        {
            for (int end = 1; end <= 3; end++)
            {
                await h.MakeBaseAsync(new FakeBackupTarget(seed));
                int flushes = 0;

                h.Fake.Calling = call =>
                {
                    if (call.Operation is FakeBackupOperation.Flush && ++flushes == end)
                        h.Fake.CrashWriter(h.Address);

                    return Task.CompletedTask;
                };

                await h.OpenOwnerAsync();
                await h.PassAsync();
                h.Fake.Calling = null;

                var group = GroupsOf(await h.ReadChainAsync())[file];

                if (group.Read("b") is { } content && content != "old" && content != contentOfB)
                    wrong.Add(BackupGroupCopyCheck.Show(group));
            }
        }

        wrong.ShouldBeEmpty();
    }

    // The same change of the source made after the run that sealed the change set: "a" and "b" are named by the next one only, and this one names another variant.
    // The apply succeeds, and the chain is as of a run with it.
    [TestMethod]
    public async Task ChangeAfterTheSeal_NeverLeavesAVariantWithTheContentOfAnother()
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main", "a.png=old");
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=new", AliasOfA, "c.png=3");
        h.Seal(ChangeSetLine.VariantChanged(file, "c"));
        await h.ApplyAllAsync();

        var group = GroupsOf(await h.ReadChainAsync())[file];
        new[] { null, "new" }.ShouldContain(group.Read("b"), BackupGroupCopyCheck.Show(group));
    }

    // The main file of the repository or of the chain has lost bytes. The chain has had the file since its base, so a restore to a point before the deletion has to
    // bring it back.
    [TestMethod]
    [DataRow("$main.txt=mai", "$main.txt=main", DisplayName = "the main file of the repository is short")]
    [DataRow("$main.txt=main", "$main.txt=mai", DisplayName = "the main file of the chain is short")]
    public async Task MainFileOfAnotherLength_IsNotRecordedAsAdded(string source, string chain)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, chain);
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, source);
        h.Seal();
        h.Seal();
        h.SetGroup(file, RepoGroupPlace.Retained, source);
        h.Seal(ChangeSetLine.Deleted(file));
        var objects = await h.ApplyAllAsync();

        // Run 4 has deleted the file, and the restore is to run 3.
        var directory = h.Repo.Root.CombineDirectory("restore", PathOptions.None);
        directory.Create();
        using var evaluator = new RestoreEvaluator(h.Address.ChainId, new RestoreSpan(3, 3), trimmedThrough: null, [], directory, new RestoreEvaluatorOptions(), default);

        foreach (var (key, text) in objects.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)))
            evaluator.AddManifest(key, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));

        var result = (await evaluator.EvaluateAsync(new[] { file }.ToAsyncEnumerable()).ToListAsync()).ShouldHaveSingleItem();
        result.Outcome.ShouldBe(RestoreOutcome.Live, string.Join("; ", ManifestOf(objects, 4).Lines));

        // The chain keeps the copy that it has, which can be the only good one, and the difference is reported.
        ManifestOf(objects, 4).Lines.ShouldBe([ManifestLine.Deleted(4, file, h.Base[file].Files["$main.txt"].Length)]);
        BackupGroupCopyCheck.Show(GroupsOf(objects)[file]).ShouldBe(chain);

        RepoOwnerTestHarness.DrainNotices(h.Owner).Where(n => n.Kind is RepoOwnerNoticeKind.DamagedGroup).ShouldHaveSingleItem().GroupDamage.ShouldBe(
            RepoGroupDamage.ForBackupMismatch(new FileId(file), "$main.txt", source.Length - "$main.txt=".Length, chain.Length - "$main.txt=".Length) with
            {
                TargetId = TargetId,
            });
    }

    // A main file never changes, so one of another length is damage on one of the two sides, and the good copy can be the chain's.
    [TestMethod]
    public void MainFileOfAnotherLength_IsReported()
    {
        BackupGroupCopyCheck.Decide(Parse("$main.txt=mai"), Parse("$main.txt=main"), "a").Damage.ShouldNotBeEmpty();
    }

    // "a" is reported once more and has not changed, which "changes nothing" by the plan's 7.2, and the only good copy of the damaged "b" goes.
    [TestMethod]
    public void SecondReportOfAVariant_DoesNotTakeADamagedOneFromTheChain()
    {
        var source = Parse("$main.txt=main a.png=one b.x.alias");
        var chain = Parse($"$main.txt=main a.png=one {AliasOfA}");

        BackupGroupCopyCheck.CarryOut(BackupGroupCopyCheck.Decide(source, chain), source, chain).Read("b").ShouldBe("one");
        BackupGroupCopyCheck.CarryOut(BackupGroupCopyCheck.Decide(source, chain, "a"), source, chain).Read("b").ShouldBe("one");
    }

    // "a" is damaged, and what the chain shows of it is an alias whose file gets other content. Once the alias is gone, the generation that "a" had before it, which
    // is there for the alias "c" alone, is read as "a".
    [TestMethod]
    public void DamagedVariant_WhoseAliasGoes_DoesNotGoBackToAnOlderGeneration()
    {
        var source = Parse("$main.txt=main a.png=older a@1.x.alias b.png=new c.a.png.alias");
        var chain = Parse("$main.txt=main a.png=older a@1.b.png.alias b.png=old c.a.png.alias");
        var end = BackupGroupCopyCheck.CarryOut(BackupGroupCopyCheck.Decide(source, chain, "b"), source, chain);

        chain.Read("a").ShouldBe("old");
        new[] { null, "old" }.ShouldContain(end.Read("a"), BackupGroupCopyCheck.Show(end));
    }

    // --- What was suspected and holds: these pass ---

    // A file system that does not tell the case of names apart, with a name in the chain that nothing of FulcrumFS writes.
    [TestMethod]
    public async Task NameOfAnotherCaseInTheChain_DoesNotTakeTheLiveFileWithIt()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        await FileSystemBackupTestChain.PutAsync(writer, (chain.GroupKey + "$main.txt", "main"));
        await writer.FlushAsync(default);
        await File.WriteAllTextAsync(chain.GetFile(chain.GroupKey + "A.PNG").PathExport, "alien");

        // It is no key, so a plan never sees it and never deletes it.
        (await FileSystemBackupTestChain.ListAsync(writer, chain.GroupKey)).ShouldBe([chain.GroupKey + "$main.txt"]);

        await FileSystemBackupTestChain.PutAsync(writer, (chain.GroupKey + "a.png", "live"));
        await writer.FlushAsync(default);
        (await FileSystemBackupTestChain.ListAsync(writer, chain.GroupKey)).ShouldBe([chain.GroupKey + "$main.txt", chain.GroupKey + "a.png"]);
        (await FileSystemBackupTestChain.ReadAsync(writer, chain.GroupKey + "a.png")).ShouldBe("live");
    }

    private static BackupGroupModel Parse(string files) => BackupGroupModel.Create(files.Split(' '));
}
