using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What the review of slice X1 looked at: the records of a chain of deleted files only, read by the table of the plan's section 11 with the condition of 10.12, and
// what the slice changed for a chain of all files. A test whose name begins with FINDING says what should be and is not, and is ignored with the reason.
[PrefixTestClass]
public sealed class DeletedFilesOnlyReviewTests
{
    private const BackupTargetContent AllFiles = BackupTargetContent.AllFiles;
    private const BackupTargetContent DeletedFilesOnly = BackupTargetContent.DeletedFilesOnly;

    private const string WaitsForTheRestore =
        "Waits for the restore of chains of deleted files only (slice X2): a D after the last run is to be indeterminate where nothing earlier in the chain shows " +
        "that the file was there.";

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // --- The change that also touches chains of all files ---

    // The plan has A, D and R for a marked file that the chain lacks, and the group goes before it is copied. The chain did not get it, so nothing may say that it
    // did. By the A a restore to an earlier run leaves the file out without a word, where the D and the R alone make it a file that the chain has lost.
    [TestMethod]
    public async Task AllFiles_MarkedFileThatIsLostAfterThePlan_IsNotRecordedAsAdded()
    {
        await using var h = await CreateAsync(content: AllFiles);
        await h.MakeBaseAsync();
        h.Fake.SetObject(h.Address, BackupChainLayout.GetIndeterminateKey(File(1)), []);
        h.SetGroup(File(1), RepoGroupPlace.Retained, "$main.txt=perhaps");
        h.Seal(ChangeSetLine.Deleted(File(1)));

        h.Fake.Calling = call =>
        {
            if (call is { Operation: FakeBackupOperation.Commit } && call.Key == BackupChainLayout.GetPlanKey(2))
                h.RemoveGroup(File(1));

            return Task.CompletedTask;
        };

        var chain = await h.ApplyAllAsync();
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(File(1)))]);
        var result = (await BackupChainRestoreTests.EvaluateAsync(h, chain, new RestoreSpan(2, 1))).ShouldHaveSingleItem();
        TestContext.WriteLine($"{string.Join(" | ", ManifestOf(chain, 2).Lines)}: {result}");

        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Deleted(2, File(1), 0), ManifestLine.Resolved(2, File(1))]);
        (result.Outcome, result.IsInChain).ShouldBe((RestoreOutcome.Indeterminate, false));
    }

    // --- A deletion after the span of a file that was not there at its end ---

    // A chain of deleted files only has no A beside a D, so the two cannot be told from a file that was live at the end of the span: one that was added and deleted
    // between two runs after the span, and one whose deletion was reported before the base and is reported again. A chain of all files leaves both out.
    [TestMethod]
    [DataRow(AllFiles, false)]
    [DataRow(AllFiles, true)]
    [DataRow(DeletedFilesOnly, false, IgnoreMessage = WaitsForTheRestore)]
    [DataRow(DeletedFilesOnly, true, IgnoreMessage = WaitsForTheRestore)]
    public async Task FINDING_FileThatWasNotThereAtTheEndOfTheSpan_IsNotRestoredAsLive(BackupTargetContent content, bool isReportedAgain)
    {
        await using var h = await CreateAsync(content: content);
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Retained, "$main.txt=gone");

        if (isReportedAgain)
            h.SealBase(ChangeSetLine.Deleted(File(1)));

        h.Seal(ChangeSetLine.Deleted(File(1)));
        var chain = await h.ApplyAllAsync();

        // The database is that of the run 1, before the file was added, or after it was deleted.
        Outcome(chain, File(1), new RestoreSpan(2, 1), content).ShouldNotBe(RestoreOutcome.Live, string.Join(" | ", ManifestOf(chain, 2).Lines));
    }

    // --- A T that comes late ---

    // No run gives such a line: once a deletion was reported there is only another D (RepoReport). If one comes all the same, the file is asked about and never live,
    // and the chain has no group of it, whichever restore reads it.
    [TestMethod]
    [DataRow(RepoGroupPlace.Retained)]
    [DataRow(RepoGroupPlace.Files)]
    [DataRow(null)]
    public async Task LateAdd_OfAFileWhoseDeletionWasReportedBeforeTheBase_IsNeverLive(object? place)
    {
        await using var h = await CreateAsync(content: DeletedFilesOnly);
        await h.MakeBaseAsync();
        h.SealBase(ChangeSetLine.Deleted(File(1)));

        if (place is RepoGroupPlace.Files)
            h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=gone", "$deleted");
        else if (place is not null)
            h.SetGroup(File(1), RepoGroupPlace.Retained, "$main.txt=gone");

        h.Seal(ChangeSetLine.Added(File(1)));
        h.Seal();
        var chain = await h.ApplyAllAsync();

        GroupsOf(chain).ShouldBeEmpty();
        MarkersOf(chain).ShouldBeEmpty();
        ManifestOf(chain, 2).Lines.ShouldBe(place is null ? [] : [ManifestLine.Added(2, File(1), 0)]);

        if (place is null)
            return;

        Outcome(chain, File(1), new RestoreSpan(2, 1), DeletedFilesOnly).ShouldBe(RestoreOutcome.Indeterminate);
        Outcome(chain, File(1), new RestoreSpan(2, 3), DeletedFilesOnly).ShouldBe(RestoreOutcome.Indeterminate);

        // After the run that said it was added it is like any live file, which the base of the restore has or does not have.
        Outcome(chain, File(1), new RestoreSpan(3, 3), DeletedFilesOnly).ShouldBe(RestoreOutcome.Live);
    }

    // --- What each line leaves, for a file in each state ---

    // Every pair of a state that a file is in and a line that comes then, with the line in one run or in two, against a table that is written from the plan.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EachLine_ForAFileInEachState_LeavesWhatARestoreNeeds(bool isRepeated)
    {
        foreach (bool isMarked in new[] { false, true })
        {
            foreach (bool isHeld in new[] { false, true })
            {
                foreach (bool isLost in new[] { false, true })
                {
                    foreach (char kind in "TIRDV")
                        await CheckAsync(kind, isMarked, isHeld, isLost, isRepeated);
                }
            }
        }
    }

    private static async Task CheckAsync(char kind, bool isMarked, bool isHeld, bool isLost, bool isRepeated)
    {
        string at = $"{kind}, marked {isMarked}, held {isHeld}, lost {isLost}, repeated {isRepeated}";
        await using var h = await CreateAsync(content: DeletedFilesOnly);
        await h.MakeBaseAsync();
        var file = File(1);
        long run = 2;

        if (isHeld)
        {
            h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main", "a.png=1");
            h.Seal(ChangeSetLine.Deleted(file));
            await h.ApplyAllAsync();
            run++;
        }

        if (isMarked)
            h.Fake.SetObject(h.Address, BackupChainLayout.GetIndeterminateKey(file), []);

        if (isLost)
            h.RemoveGroup(file);
        else
            h.SetGroup(file, kind is 'D' || isHeld ? RepoGroupPlace.Retained : RepoGroupPlace.Files, "$main.txt=main", "a.png=1");

        for (int i = 0; i < (isRepeated ? 2 : 1); i++)
        {
            h.Seal(kind switch
            {
                'T' => ChangeSetLine.Added(file),
                'I' => ChangeSetLine.Indeterminate(file),
                'R' => ChangeSetLine.Resolved(file),
                'D' => ChangeSetLine.Deleted(file),
                _ => ChangeSetLine.VariantChanged(file, "a"),
            });
        }

        var chain = await h.ApplyAllAsync();
        bool isMarkedNow = isMarked;

        for (long at2 = run; at2 < run + (isRepeated ? 2 : 1); at2++)
        {
            var expected = new List<ManifestLine>();
            bool isHeldNow = isHeld || (kind is 'D' && !isLost);

            if (kind is 'T' && !isLost && !isHeld && !isMarkedNow)
                expected.Add(ManifestLine.Added(at2, file, 0));

            if (kind is 'D' && (isHeldNow || isMarkedNow))
                expected.Add(ManifestLine.Deleted(at2, file, isHeldNow ? 5 : 0));

            if ((kind is 'R' && !isLost) || (kind is 'T' && !isLost && isMarkedNow) || (kind is 'D' && isMarkedNow))
                expected.Add(ManifestLine.Resolved(at2, file));

            ManifestOf(chain, at2).Lines.ShouldBe([.. expected], at);

            if (expected.Exists(l => l.Kind is ManifestLineKind.Resolved))
                isMarkedNow = false;
            else if (kind is 'I' && (!isLost || isHeld))
                isMarkedNow = true;
        }

        MarkersOf(chain).ShouldBe(isMarkedNow ? [file] : [], at);
        GroupsOf(chain).ContainsKey(file).ShouldBe(isHeld || (kind is 'D' && !isLost), at);
    }

    // --- The first restorable run, and a base that is interrupted between its two readings of the journal ---

    // The first attempt reads that a file is unresolved and ends before its marker is there. A run then decides that the file is deleted, moves its group, and ends
    // before its seal, so the second attempt finds neither that the file is unresolved nor a change set that says what became of it. The chain says that it can be
    // restored from the run after that of the base on, where the file was unresolved.
    [TestMethod]
    [Ignore("A known limit of the base of a chain of either kind: a file that is settled between two attempts at it, and that no run has reported since, gets no " +
        "marker. It costs orphans only.")]
    [DataRow(AllFiles)]
    [DataRow(DeletedFilesOnly)]
    public async Task FINDING_FileThatIsSettledBetweenTwoAttemptsAtTheBase_IsAskedAbout(BackupTargetContent content)
    {
        await using var world = await BackupBaseWorld.CreateAsync(1, content: content);
        var files = new List<Guid>();

        for (int i = 0; i < 4; i++)
            files.Add(await world.AddCommittedFileAsync(withVariants: false));

        await world.LoseDeletionAsync(files[1]);
        bool isAway = true;

        world.Target.Calling = call => isAway && !world.HasCursor && call is { Operation: FakeBackupOperation.List, Key: "files/" }
            ? throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "Away.")
            : Task.CompletedTask;

        (await world.RunAsync()).SealedRun.ShouldBe(1);
        await world.WaitForThePassAsync();
        world.HasCursor.ShouldBeFalse();
        world.Target.GetObjects(world.Address!.Value).Keys.ShouldNotContain(k => k.StartsWith("indeterminate/", StringComparison.Ordinal));

        world.PassTime();
        await world.RunAsync(RepoHousekeepingStep.DeletionsCarriedOut);
        world.Layout.GetRetainedGroupDirectory(files[1]).Exists.ShouldBeTrue();

        // Whoever waits for the target has the pass made without another run.
        isAway = false;
        await world.Owner.WaitForTargetsAsync(1, null, TestContext.CancellationToken).WaitAsync(RepoOwnerTestHarness.LongTimeout);
        await world.WaitForThePassAsync();
        world.HasCursor.ShouldBeTrue($"{world.Status.Failure}");

        var objects = world.Target.GetObjects(world.Address!.Value);
        var info = BackupChainInfoFile.Parse(objects[BackupChainLayout.ChainInfoFileKey]).File.ShouldNotBeNull();
        (info.AsOf!.Value.Run, info.FirstRestorableRun).ShouldBe((1, 2));
        objects.Keys.ShouldContain(BackupChainLayout.GetIndeterminateKey(files[1]));
    }

    // --- What it costs ---

    // A chain of deleted files only never has the group of a file that is live, so there is nothing to look for there.
    [TestMethod]
    [DataRow('T')]
    [DataRow('I')]
    [DataRow('R')]
    [DataRow('V')]
    public async Task LineOfALiveFile_CostsNoListingOfItsGroupInTheChain(char kind)
    {
        const int Count = 50;

        await using var h = await CreateAsync(content: DeletedFilesOnly);
        await h.MakeBaseAsync();
        var files = Enumerable.Range(1, Count).Select(i => File((ushort)i)).ToList();

        foreach (var file in files)
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=1");

        h.Seal(files.Select(f => kind switch
        {
            'T' => ChangeSetLine.Added(f),
            'I' => ChangeSetLine.Indeterminate(f),
            'R' => ChangeSetLine.Resolved(f),
            _ => ChangeSetLine.VariantChanged(f, "a"),
        }));

        int listings = 0;

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.List && call.Key?.StartsWith("files/", StringComparison.Ordinal) is true)
                listings++;

            return Task.CompletedTask;
        };

        await h.ApplyAllAsync();
        TestContext.WriteLine($"{listings} listings of groups for {Count} lines '{kind}'");
        listings.ShouldBeLessThanOrEqualTo(2);
    }

    // The table of the plan's section 11, worked out here, for a chain of all files as it stands and for one of deleted files only with the condition of 10.12.
    internal static RestoreOutcome Outcome(SortedDictionary<string, string> chain, Guid file, RestoreSpan span, BackupTargetContent content)
    {
        var records = chain.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)).SelectMany(o => ParseManifest(o.Value).Lines)
            .Where(l => l.FileGuid == file).ToList();

        return Outcome(records, MarkersOf(chain).Contains(file), span, content);
    }

    internal static RestoreOutcome Outcome(IReadOnlyCollection<ManifestLine> records, bool isMarked, RestoreSpan span, BackupTargetContent content)
    {
        if (records.Any(l => l.Kind is ManifestLineKind.Deleted && l.Run < span.FirstRun))
            return RestoreOutcome.LeftOut;

        long? added = records.Where(l => l.Kind is ManifestLineKind.Added).Select(l => (long?)l.Run).Min();

        if (added > span.LastRun && !records.Any(l => l.Kind is ManifestLineKind.Resolved && l.Run < added))
            return content is AllFiles ? RestoreOutcome.LeftOut : RestoreOutcome.Indeterminate;

        return records.Any(l => span.Contains(l.Run)) || isMarked || records.Any(l => l.Kind is ManifestLineKind.Resolved && l.Run > span.LastRun)
            ? RestoreOutcome.Indeterminate
            : RestoreOutcome.Live;
    }
}
