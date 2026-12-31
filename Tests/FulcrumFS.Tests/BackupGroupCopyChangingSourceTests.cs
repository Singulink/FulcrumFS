using System.Globalization;
using System.Runtime.InteropServices;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The apply of slice T2 and T3 as it is, over groups that go on changing: while it copies them, and after the change sets that it applies.
[PrefixTestClass]
public sealed class BackupGroupCopyChangingSourceTests
{
    private static readonly DateTime _start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public required TestContext TestContext { get; set; }

    // Variants are added, replaced, made aliases of each other and retired, in the change sets that are waiting and between any two calls to the target, and
    // the writer is lost now and then. Every content has the same length and says whose it was, so whatever can be seen of a chain is held against what each
    // variant has had, at every call.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RepositoryThatChangesAllTheTime_NeverGivesAVariantWhatItNeverHad(bool keepsChecksums)
    {
        int looks = 0;
        int changesDuringPasses = 0;

        for (int seed = 1; seed <= 25; seed++)
        {
            var random = new Random(seed);
            await using var h = await CreateAsync();
            var groups = new List<ChangingGroup>();

            for (ushort i = 1; i <= 2; i++)
                groups.Add(new(h, h.AddToBase(i, "$main.txt=main"), random));

            await h.MakeBaseAsync(new FakeBackupTarget(seed) { KeepsChecksums = keepsChecksums });
            h.MaxBatchGroups = random.Next(1, 3);

            for (int round = 0; round < 5; round++)
            {
                // Some change sets that wait, over a repository that is at the last of them, or further.
                for (int sets = random.Next(1, 4); sets > 0; sets--)
                {
                    foreach (var group in groups)
                    {
                        for (int i = random.Next(4); i > 0; i--)
                            group.Change();
                    }

                    // Not every change is in the next change set: a run lists the touches at one moment.
                    h.Seal([.. groups.SelectMany(g => g.TakeLines(all: random.Next(3) is not 0))]);
                }

                int crashAt = random.Next(2) is 0 ? random.Next(5, 40) : -1;
                int changesLeft = random.Next(4);

                h.Fake.Calling = call =>
                {
                    Look($"seed {seed}, round {round}, at {call.Operation} {call.Key}");

                    if (changesLeft > 0 && random.Next(6) is 0)
                    {
                        changesLeft--;
                        changesDuringPasses++;
                        groups[random.Next(groups.Count)].Change();
                    }

                    if (--crashAt is 0)
                        h.Fake.CrashWriter(h.Address);

                    return Task.CompletedTask;
                };

                await h.OpenOwnerAsync();
                await h.PassAsync();
                h.Fake.Calling = null;
                Look($"seed {seed}, round {round}, after the pass");
            }

            // Once everything has been said, the chain has it.
            h.Seal([.. groups.SelectMany(g => g.TakeLines(all: true))]);
            await h.ShouldSucceedAsync(because: $"seed {seed}");
            var chain = GroupsOf(await h.ReadChainAsync());

            foreach (var group in groups)
                chain[group.File].Files.ShouldBe(group.Model.Files, $"seed {seed}");

            void Look(string at)
            {
                looks++;
                var seen = GroupsOf(new(h.Fake.GetObjects(h.Address).ToDictionary(o => o.Key, o => System.Text.Encoding.UTF8.GetString(o.Value))));

                foreach (var group in groups)
                {
                    foreach (string variantId in seen[group.File].Variants())
                    {
                        if (seen[group.File].Read(variantId) is { } content)
                        {
                            group.HasHad(variantId, content).ShouldBeTrue(
                                $"{at}: {variantId} reads {content} in {BackupGroupCopyCheck.Show(seen[group.File])}; source: {BackupGroupCopyCheck.Show(group.Model)}");
                        }
                    }
                }
            }
        }

        TestContext.WriteLine($"{looks} looks at the chain, {changesDuringPasses} changes during a pass");
        changesDuringPasses.ShouldBeGreaterThan(50);
    }

    // On a target that keeps no checksums the new alias brings its file once. It does not come back with each apply that names the group.
    [TestMethod]
    [DataRow("b.a.png.alias", "a.png=one")]
    [DataRow("a@1.png=two b.a.png.alias", "a.png=one")]
    [DataRow("a.del b.a.png.alias", "a.png=one")]
    [DataRow("b.a.png.alias c.x.alias", "a.png=one c.a.png.alias")]
    [DataRow("b.a.png.alias c.a.png.alias a@1.x.alias", "a.png=one")]
    public async Task FileOfANewAlias_IsCopiedOnce_AndNotByEveryApply(string added, string chain)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, ["$main.txt=main", .. chain.Split(' ')]);
        await h.MakeBaseAsync(new FakeBackupTarget(1));
        h.SetGroup(file, RepoGroupPlace.Files, ["$main.txt=main", "a.png=one", .. added.Split(' ')]);
        int puts = 0;

        h.Fake.Calling = call =>
        {
            puts += call.Operation is FakeBackupOperation.Put && call.Key!.EndsWith("/a.png", StringComparison.Ordinal) ? 1 : 0;
            return Task.CompletedTask;
        };

        h.Seal(ChangeSetLine.VariantChanged(file, "b"));
        await h.ApplyAllAsync();
        puts.ShouldBeLessThanOrEqualTo(1);
        puts = 0;

        for (int i = 0; i < 3; i++)
        {
            h.Seal(ChangeSetLine.VariantChanged(file, "b"), ChangeSetLine.Resolved(file));
            await h.ShouldSucceedAsync();
        }

        puts.ShouldBe(0);
    }

    // Something replaces the file each time that the apply is about to open it. The pass gives up after 16 rounds and has failed, which is no stop: the next one
    // goes on, and has the other group too.
    [TestMethod]
    [DataRow(15, true)]
    [DataRow(16, false)]
    public async Task GroupThatIsNeverSteady_FailsThePass_AndTheNextOneGoesOn(int replacements, bool succeeds)
    {
        await using var h = await CreateAsync();
        var busy = h.AddToBase(1, "$main.txt=main");
        var quiet = h.AddToBase(2, "$main.txt=main");
        await h.MakeBaseAsync(new FakeBackupTarget(1));
        h.SetGroup(busy, RepoGroupPlace.Files, "$main.txt=main", "a.png=0000");
        h.SetGroup(quiet, RepoGroupPlace.Files, "$main.txt=main", "a.png=calm");
        h.Seal(ChangeSetLine.VariantChanged(busy, "a"), ChangeSetLine.VariantChanged(quiet, "a"));
        string key = BackupChainLayout.GetGroupKey(busy) + "/";
        int count = 0;

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put && call.Key!.StartsWith(key, StringComparison.Ordinal) && count < replacements)
                h.SetGroup(busy, RepoGroupPlace.Files, "$main.txt=main", string.Create(CultureInfo.InvariantCulture, $"a@{++count}.png={count:0000}"));

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        var status = await h.PassAsync();
        status.State.ShouldBe(succeeds ? BackupTargetState.UpToDate : BackupTargetState.Failed, $"{status.Failure}");
        count.ShouldBe(replacements);

        if (!succeeds)
        {
            status.Failure.ShouldBeOfType<IOException>().Message.ShouldContain(busy.ToString());
            (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(1));
            await h.ShouldSucceedAsync();
        }

        var groups = GroupsOf(await h.ReadChainAsync());
        BackupGroupCopyCheck.Show(groups[busy]).ShouldBe(string.Create(CultureInfo.InvariantCulture, $"$main.txt=main a@{replacements}.png={replacements:0000}"));
        groups[quiet].Read("a").ShouldBe("calm");
    }

    // Without its time any file of its length would be taken for the one that was listed.
    [TestMethod]
    public async Task FileThatCannotBeLookedAt_IsNotListedWithoutItsTime()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        h.WriteEntry(file, "a.png", "one");
        string path = h.Group(file).CombineFile("a.png").PathExport;
        var listing = new BackupGroupListing { NamesListedHook = () => File.Move(path, path + ".away") };
        var chain = new BackupGroupListing();

        try
        {
            await listing.ReadSourceAsync(h.Owner, file.Guid, TimeSpan.Zero, default);
        }
        catch (IOException)
        {
            // That is as good: the pass fails, or lists again.
            return;
        }

        h.WriteEntry(file, "a.png", "two");
        File.SetLastWriteTimeUtc(path, _start);
        chain.Load(file.Guid, []);
        var plan = BackupGroupCopyPlan.Create(listing, chain);
        using var stream = plan.TryOpenSource(h.Layout, plan.Operations.Single(o => o.Name is "a.png"));
        stream.ShouldBeNull("a file that was not listed is copied for the one that was");
    }

    // NTFS keeps the length of a file in the entry of its directory too, and that is behind for a file that was written through another name. The chain and the
    // repository have the same file here.
    [TestMethod]
    public async Task MainFileWhoseEntryInTheDirectoryIsBehind_IsNotReportedAsDamaged()
    {
        RepoOwnerTestHarness.RequireWindows("NTFS keeps the length of a file in the entry of its directory");

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        string content = h.ReadEntry(file, "$main.txt");
        WriteThroughAnotherName(h, file, "$main.txt", content);

        var listing = new BackupGroupListing();
        var chain = new BackupGroupListing();
        await listing.ReadSourceAsync(h.Owner, file.Guid, TimeSpan.Zero, default);
        chain.Load(file.Guid, [new("$main.txt", content.Length)]);

        BackupGroupCopyPlan.Create(listing, chain).Damage.ShouldBeEmpty();
    }

    // The same for the file of a variant: it is listed as it is, so that the copy finds it so.
    [TestMethod]
    public async Task DataFileWhoseEntryInTheDirectoryIsBehind_IsListedAsItIs()
    {
        RepoOwnerTestHarness.RequireWindows("NTFS keeps the length of a file in the entry of its directory");

        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        WriteThroughAnotherName(h, file, "a.png", "the content");

        var listing = new BackupGroupListing();
        var chain = new BackupGroupListing();
        await listing.ReadSourceAsync(h.Owner, file.Guid, TimeSpan.Zero, default);
        listing.Files.Single(f => f.Name is "a.png").Length.ShouldBe("the content".Length);

        chain.Load(file.Guid, []);
        var plan = BackupGroupCopyPlan.Create(listing, chain);
        using var stream = plan.TryOpenSource(h.Layout, plan.Operations.Single(o => o.Name is "a.png"));
        stream.ShouldNotBeNull();
    }

    private static void WriteThroughAnotherName(RepoVariantsTestHarness h, FileId file, string name, string content)
    {
        string path = h.Group(file).CombineFile(name, PathOptions.None).PathExport;
        string other = h.Layout.BaseDirectory.CombineFile("other name").PathExport;
        File.WriteAllText(other, "x");
        File.Delete(path);
        CreateHardLink(path, other, 0).ShouldBeTrue();
        File.WriteAllText(other, content);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, nint securityAttributes);

    // A group of the repository that changes as the variant operations change one, each followed by its tidy.
    private sealed class ChangingGroup(BackupApplyTestHarness h, Guid file, Random random)
    {
        private static readonly string[] _variantIds = ["a", "b", "c"];

        private readonly HashSet<(string VariantId, string Content)> _had = [];
        private readonly Dictionary<string, int> _times = [];
        private readonly SortedSet<string> _unsaid = new(StringComparer.Ordinal);
        private int _count;

        public Guid File => file;

        public BackupGroupModel Model { get; private set; } = BackupGroupModel.Create("$main.txt=main");

        public bool HasHad(string variantId, string content) => _had.Contains((variantId, content));

        public void Change()
        {
            string variantId = _variantIds[random.Next(3)];
            var slot = Model.Slot(variantId);
            var next = Model.Clone();
            int generation = slot.Kind is RepoVariantSlotKind.Missing ? 0 : slot.Generation + 1;
            string other = _variantIds[random.Next(3)];

            switch (random.Next(5))
            {
                case 0 or 1:
                    string content = string.Create(CultureInfo.InvariantCulture, $"{variantId}{++_count:0000}");
                    _times[content] = _count;
                    next.Files[RepoGroupEntryName.Data(variantId, generation, ".png")] = content;
                    break;
                case 2 when other != variantId && Model.Slot(other) is { Exists: true, DataName: { } target }:
                    var data = RepoGroupEntry.Parse(target);
                    next.Files[RepoGroupEntryName.Alias(variantId, generation, data.VariantId, data.Generation, ".png")] = string.Empty;
                    break;
                case > 2 when slot.Exists:
                    // Numbering begins again only where nothing is left of a variant, which is what this is about.
                    next.Files[RepoGroupEntryName.DeleteMarker(variantId, slot.Generation)] = string.Empty;
                    break;
                default:
                    return;
            }

            Model = BackupGroupHistory.Tidied(next);
            _unsaid.Add(variantId);
            h.SetGroup(file, RepoGroupPlace.Files, Model);

            foreach (var (name, text) in Model.Files.Where(f => _times.ContainsKey(f.Value)))
                System.IO.File.SetLastWriteTimeUtc(h.Layout.GetGroupDirectory(file).CombineFile(name, PathOptions.None).PathExport, _start.AddSeconds(_times[text]));

            foreach (string v in _variantIds)
            {
                if (Model.Read(v) is { } read)
                    _had.Add((v, read));
            }
        }

        public List<ChangeSetLine> TakeLines(bool all)
        {
            var said = _unsaid.Where(_ => all || random.Next(2) is 0).ToList();
            _unsaid.ExceptWith(said);
            return said.ConvertAll(v => ChangeSetLine.VariantChanged(file, v));
        }
    }
}
