using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The chain of a target for deleted files only (the plan's 10.12): what its base puts, what each kind of line brings to it, what a pass leaves wherever it ends,
// and what it says of a group that the repository has lost. BackupBaseHistoryTests has it beside real runs, and BackupTwoKindsTests beside a chain of all files.
[PrefixTestClass]
public sealed class BackupDeletedFilesOnlyTests
{
    private const BackupTargetContent Content = BackupTargetContent.DeletedFilesOnly;

    private static readonly string _aliasToA = RepoGroupEntryName.Alias("b", 0, "a", 0, ".png");

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // --- The lines ---

    // Only a deletion brings a group, and only the add of a file that nothing has said to be there before is recorded as one.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EachKindOfLine_BringsWhatItSaysToTheChainAndTheManifest(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem, Content);
        Guid[] perhaps = [File(1), File(2), File(3), File(4), File(5)];
        var (added, resolved, deleted, stuck, unknown, changed) = (File(11), File(12), File(13), File(14), File(15), File(16));

        await h.MakeBaseAsync();

        foreach (var file in perhaps)
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=perhaps");

        h.Seal(perhaps.Select(ChangeSetLine.Indeterminate));
        var chain = await h.ApplyAllAsync();

        // An I puts the marker, and has no record.
        chain.Keys.Where(k => k.StartsWith("files/", StringComparison.Ordinal)).ShouldBeEmpty();
        MarkersOf(chain).ShouldBe(perhaps);
        (ManifestOf(chain, 2).Lines.Length, ManifestOf(chain, 2).BytesChange).ShouldBe((0, 0));

        h.SetGroup(perhaps[2], RepoGroupPlace.Retained, "$main.txt=perhaps", "thumb.png=1");
        h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=added", "thumb.png=1");
        h.SetGroup(resolved, RepoGroupPlace.Files, "$main.txt=resolved");
        h.SetGroup(deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "a.png=1", _aliasToA, "a@1.png=22", "c.png=3", RepoGroupEntryName.DeleteMarker("c", 0));
        h.SetGroup(stuck, RepoGroupPlace.Files, "$main.txt=stuck", "$deleted", "a.png=1");
        h.SetGroup(changed, RepoGroupPlace.Files, "$main.txt=changed", "a.png=1");

        h.Seal(
            ChangeSetLine.Added(perhaps[0]),
            ChangeSetLine.Resolved(perhaps[1]),
            ChangeSetLine.Deleted(perhaps[2]),
            ChangeSetLine.VariantChanged(perhaps[3], "a"),
            ChangeSetLine.Indeterminate(perhaps[4]),
            ChangeSetLine.Added(added),
            ChangeSetLine.VariantChanged(added, "thumb"),
            ChangeSetLine.Resolved(resolved),
            ChangeSetLine.Deleted(deleted),
            ChangeSetLine.VariantChanged(deleted, "a"),
            ChangeSetLine.Deleted(stuck),
            ChangeSetLine.Deleted(unknown),
            ChangeSetLine.VariantChanged(changed, "a"));

        string repository = h.DescribeRepository();
        chain = await h.ApplyAllAsync();

        // The groups as they were when they were deleted, and whole.
        Show(chain).ShouldBe(
        [
            (perhaps[2], "$main.txt=perhaps thumb.png=1"),
            (deleted, $"$main.txt=deleted a.png=1 a@1.png=22 {_aliasToA}"),
            (stuck, "$main.txt=stuck a.png=1"),
        ], ignoreOrder: true);

        MarkersOf(chain).ShouldBe([perhaps[3], perhaps[4]]);

        var (_, lines, bytes) = ManifestOf(chain, 3);
        lines.ShouldBe(
        [
            ManifestLine.Resolved(3, perhaps[0]),
            ManifestLine.Resolved(3, perhaps[1]),
            ManifestLine.Deleted(3, perhaps[2], 8),
            ManifestLine.Resolved(3, perhaps[2]),
            ManifestLine.Added(3, added, 0),
            ManifestLine.Resolved(3, resolved),
            ManifestLine.Deleted(3, deleted, 10),
            ManifestLine.Deleted(3, stuck, 6),
        ]);

        bytes.ShouldBe(8 + 10 + 6);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(bytes);
        h.Status.ChainBytes.ShouldBe(bytes);
        h.DescribeRepository().ShouldBe(repository);
        h.TempEntries.ShouldBeEmpty();
        h.DrainDamage().ShouldBeEmpty();

        // What the chain holds follows the variants of a group that is still stuck, and stays when the group is gone. An add that is reported once more, or a second
        // time after the deletion, brings nothing.
        h.SetGroup(stuck, RepoGroupPlace.Files, "$main.txt=stuck", "$deleted", "a@1.png=333");
        h.RemoveGroup(deleted);
        h.Seal(ChangeSetLine.VariantChanged(stuck, "a"), ChangeSetLine.Deleted(deleted), ChangeSetLine.Added(added), ChangeSetLine.Added(perhaps[2]));
        var next = await h.ApplyAllAsync();

        Show(next).ShouldBe([.. Show(chain).Where(g => g.File != stuck), (stuck, "$main.txt=stuck a@1.png=333")], ignoreOrder: true);
        ManifestOf(next, 4).Lines.ShouldBe([ManifestLine.Added(4, added, 0), ManifestLine.Deleted(4, deleted, 10)], ignoreOrder: true);
        ManifestOf(next, 4).BytesChange.ShouldBe(2);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(GroupsOf(next).Values.Sum(Size));
        h.DrainDamage().ShouldBeEmpty();
    }

    // The group of a deleted file could be neither moved nor given its delete marker, so it looks live. The chain has it from the run that reported the deletion on, as
    // it was then. A variant that changes after that is changed after the deletion: the chain does not follow it while the group looks live, and the next report of
    // the deletion, or a change once the group is known to be deleted, brings it.
    [TestMethod]
    [DataRow('V')]
    [DataRow('D')]
    public async Task StuckGroupWithoutItsDeleteMarker_StaysAsItWasWhenItsDeletionWasApplied(char next)
    {
        await using var h = await CreateAsync(content: Content);
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=main", "a.png=1", _aliasToA);
        h.Seal(ChangeSetLine.Deleted(File(1)), ChangeSetLine.VariantChanged(File(1), "a"));
        var chain = await h.ApplyAllAsync();
        Show(chain).ShouldBe([(File(1), $"$main.txt=main a.png=1 {_aliasToA}")]);

        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=main", "a@1.png=22");
        h.Seal(ChangeSetLine.VariantChanged(File(1), "a"));
        var later = await h.ApplyAllAsync();
        GroupsOf(later)[File(1)].Files.ShouldBe(GroupsOf(chain)[File(1)].Files);
        (ManifestOf(later, 3).Lines.Length, ManifestOf(later, 3).BytesChange, (await h.ReadInfoAsync()).Bytes).ShouldBe((0, 0, 5));
        MarkersOf(later).ShouldBeEmpty();

        // The next run has moved the group, or reports the deletion again and could not move it either.
        h.SetGroup(File(1), next is 'D' ? RepoGroupPlace.Files : RepoGroupPlace.Retained, "$main.txt=main", "a@1.png=22");
        h.Seal(next is 'D' ? ChangeSetLine.Deleted(File(1)) : ChangeSetLine.VariantChanged(File(1), "a"));
        Show(await h.ApplyAllAsync()).ShouldBe([(File(1), "$main.txt=main a@1.png=22")]);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(6);
    }

    // The manifests and the markers of a random history, read back by the evaluator over every span: a file is what its history says. The one row that slice X2 is
    // to change is the add after the span, which leaves a file out as in a chain of all files.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task RandomHistory_ReadBackWithTheEvaluator_IsWhatHappened(int seed)
    {
        const int Runs = 9;
        await using var h = await CreateAsync(content: Content);
        var random = new Random(seed);

        // Of each file, what each run has said of it.
        var histories = new Dictionary<Guid, SortedDictionary<long, char>>();
        await h.MakeBaseAsync(new FakeBackupTarget(seed));
        h.MaxBatchGroups = 3;

        for (long run = 2; run <= Runs; run++)
        {
            var lines = new List<ChangeSetLine>();

            for (int i = random.Next(3); i >= 0; i--)
            {
                var file = File((ushort)((run * 10) + i));
                histories.Add(file, []);
                h.SetGroup(file, RepoGroupPlace.Files, $"$main.txt={new string('n', random.Next(20))}", "a.png=1", _aliasToA);
            }

            foreach (var (file, history) in histories.Where(f => !f.Value.ContainsValue('D')))
            {
                bool isUnresolved = history.Count > 0 && history.Values.Last() is 'I';
                char kind = history.Count is 0 ? "TIDR"[random.Next(4)] : isUnresolved ? "TRDI.."[random.Next(6)] : "DI..."[random.Next(5)];

                if (kind is '.')
                    continue;

                history.Add(run, kind);
                lines.Add(kind switch
                {
                    'T' => ChangeSetLine.Added(file),
                    'I' => ChangeSetLine.Indeterminate(file),
                    'R' => ChangeSetLine.Resolved(file),
                    _ => ChangeSetLine.Deleted(file),
                });
            }

            h.Seal(lines);
        }

        // All deletions are there from the first apply on, but each comes to the chain with its own run.
        foreach (var file in histories.Where(f => f.Value.ContainsValue('D')).Select(f => f.Key))
            h.SetGroup(file, RepoGroupPlace.Retained, h.Groups[file]);

        await h.OpenOwnerAsync();

        for (long run = 2; run <= Runs; run++)
        {
            int calls = random.Next(4, 60);
            h.Fake.Calling = _ =>
            {
                if (--calls is 0)
                    h.Fake.CrashWriter(h.Address);

                return Task.CompletedTask;
            };

            await h.PassAsync(run);
            h.Fake.Calling = null;
            await h.ShouldSucceedAsync(run);

            var there = await h.ReadChainAsync();
            GroupsOf(there).Keys.ShouldBe(histories.Where(f => f.Value.Any(l => l.Value is 'D' && l.Key <= run)).Select(f => f.Key), ignoreOrder: true);
            MarkersOf(there).ShouldBe(
                histories.Where(f => f.Value.LastOrDefault(l => l.Key <= run).Value is 'I').Select(f => f.Key), ignoreOrder: true);
        }

        var chain = await h.ReadChainAsync();

        foreach (var (file, group) in GroupsOf(chain))
            group.Files.ShouldBe(h.Groups[file].Files);

        (await h.ReadInfoAsync()).Bytes.ShouldBe(GroupsOf(chain).Values.Sum(Size));

        for (long last = 1; last <= Runs; last++)
        {
            for (long first = 2; first <= last + 1; first++)
            {
                var span = new RestoreSpan(first, last);
                var results = await BackupChainRestoreTests.EvaluateAsync(h, chain, span);
                results.Select(r => r.FileGuid).ShouldBe(histories.Where(f => f.Value.Count > 0).Select(f => f.Key), ignoreOrder: true);

                foreach (var result in results)
                {
                    var history = histories[result.FileGuid];
                    var expected = RestoreOutcome.Live;

                    if (history.Any(l => l.Value is 'D' && l.Key < first) || (history.First().Value is 'T' && history.First().Key > last))
                        expected = RestoreOutcome.LeftOut;
                    else if (history.Any(l => l.Value is not 'I' && span.Contains(l.Key)) || IsUnresolvedAt(history, last))
                        expected = RestoreOutcome.Indeterminate;

                    result.Outcome.ShouldBe(expected, $"seed {seed}, {first} to {last}, {string.Join(' ', history.Select(l => $"{l.Value}{l.Key}"))}");
                    result.IsInChain.ShouldBe(history.ContainsValue('D'));
                }
            }
        }

        // What was unresolved at the end of the span, or was reported so later: its marker, or its end, says no more than that.
        static bool IsUnresolvedAt(SortedDictionary<long, char> history, long last)
        {
            return history.Values.Last() is 'I' || history.Any(l => l.Key > last && (l.Value is 'R' || (l.Value is 'T' or 'D' && IsAfterI(l.Key))));

            bool IsAfterI(long run) => history.LastOrDefault(l => l.Key < run).Value is 'I';
        }
    }

    // --- An end at every call ---

    [TestMethod]
    [DataRow("crash")]
    [DataRow("lease")]
    [DataRow("unreachable")]
    [DataRow("lost answer")]
    [DataRow("late")]
    [DataRow("lease afterwards")]
    [DataRow("space")]
    public async Task PassThatEndsAtAnyOfItsCalls_IsGoneOnWithToTheSameEnd(string what)
    {
        await using var h = await CreateAsync(content: Content);
        h.MaxBatchGroups = 2;
        Arrange(h);
        int calls = 0;
        await StartAsync(0);
        await h.ShouldSucceedAsync();
        int count = calls;
        string expected = await h.DescribeChainAsync();
        count.ShouldBeGreaterThan(60);
        int interrupted = 0;

        for (int end = 1; end <= count; end++)
        {
            await StartAsync(end);
            FakeBackupCall? ended = null;

            h.Fake.Calling = call =>
            {
                if (++calls == end)
                {
                    ended = call;
                    BackupChainInterruptionTests.End(h, call, what);
                }

                return Task.CompletedTask;
            };

            var status = await h.PassAsync();
            h.Fake.Calling = null;
            string at = $"{what} at the call {end}, {ended?.Operation} {ended?.Key}";
            CheckInterrupted(h, await h.ReadChainAsync(), at);

            if (status.State is not BackupTargetState.UpToDate)
            {
                interrupted++;
                status.State.ShouldBe(BackupTargetState.Failed, $"{at}: {status.Failure}");
            }

            if (end % 2 is 0)
                await h.OpenOwnerAsync();

            await h.ShouldSucceedAsync(because: at);
            (await h.DescribeChainAsync()).ShouldBe(expected, at);
            h.TempEntries.ShouldBeEmpty(at);
            h.HasBase.ShouldBeFalse(at);
        }

        interrupted.ShouldBeGreaterThan(what is "space" or "lease afterwards" ? count / 4 : count - 3);

        async Task StartAsync(int seed)
        {
            h.ClearBase(new FakeBackupTarget(seed), hasBegun: true);
            calls = 0;
            h.Fake.Calling = _ =>
            {
                calls++;
                return Task.CompletedTask;
            };

            await h.OpenOwnerAsync();
        }
    }

    [TestMethod]
    public async Task PassThatEndsAgainAndAgain_ComesToTheSameEnd()
    {
        await using var h = await CreateAsync(content: Content);
        h.MaxBatchGroups = 2;
        Arrange(h);
        h.ClearBase(new FakeBackupTarget(0), hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();
        string[] kinds = ["crash", "lease", "unreachable", "lost answer", "late", "lease afterwards", "space"];

        for (int seed = 1; seed <= 30; seed++)
        {
            var random = new Random(seed);
            h.ClearBase(
                new FakeBackupTarget(seed) { RepeatsPuts = seed % 2 is 0, PageLength = 1 + (seed % 3), YieldsCalls = seed % 4 is 0, IsWriteOnce = seed % 3 is 0 },
                hasBegun: true);

            await h.OpenOwnerAsync();
            var ends = new List<string>();

            for (int i = 0; i < 6; i++)
            {
                int end = random.Next(1, 30);
                string what = kinds[random.Next(kinds.Length)];

                h.Fake.Calling = call =>
                {
                    if (--end is 0)
                    {
                        ends.Add($"{what} at {call.Operation} {call.Key}");
                        BackupChainInterruptionTests.End(h, call, what);
                    }

                    return Task.CompletedTask;
                };

                await h.PassAsync();
                h.Fake.Calling = null;
                CheckInterrupted(h, await h.ReadChainAsync(), $"seed {seed}: {string.Join("; ", ends)}");
            }

            string because = $"seed {seed}: {string.Join("; ", ends)}";
            await h.ShouldSucceedAsync(because: because);
            (await h.DescribeChainAsync()).ShouldBe(expected, because);
            h.Fake.RefusedCalls.ShouldBeEmpty(because);
        }
    }

    // On the file system the pass is ended by a source file that nothing else can read. While the copy is not complete, the chain opened as a repository gives none
    // of the files that it is bringing as settled.
    [TestMethod]
    public async Task FileSystemTarget_PassThatEndsAtAnySourceFile_IsGoneOnWithToTheSameEnd()
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that nothing else can read it");

        await using var h = await CreateAsync(isFileSystem: true, Content);
        h.MaxBatchGroups = 1;
        Arrange(h);
        h.WriteBase();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();

        var files = Directory.GetFiles(h.Layout.RetainedDirectory.PathExport, "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0).ToList();
        int partial = 0;
        files.Count.ShouldBeGreaterThan(5);

        foreach (string file in files)
        {
            await h.ClearChainAsync();
            h.ClearBase(h.Target, hasBegun: true);
            h.AccessWait = TimeSpan.FromMilliseconds(100);
            await h.OpenOwnerAsync();

            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
                (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed, file);

            var chain = await h.ReadChainAsync();
            CheckInterrupted(h, chain, file);
            partial += await CheckEnumerationAsync(h, chain, file);

            h.AccessWait = null;
            await h.OpenOwnerAsync();
            await h.ShouldSucceedAsync(because: file);
            (await h.DescribeChainAsync()).ShouldBe(expected, file);
        }

        partial.ShouldBeGreaterThan(3);
    }

    // Returns the number of groups that only the pending plan names.
    private async Task<int> CheckEnumerationAsync(BackupApplyTestHarness h, SortedDictionary<string, string> chain, string at)
    {
        var info = (await FileRepoBackup.ListChainsAsync(h.Target, cancellationToken: TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken)).Single();
        await using var repo = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)h.Target, info);
        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(repo, TestContext.CancellationToken);
        entries.Keys.ShouldBe(GroupsOf(chain).Keys, ignoreOrder: true, at);

        var whole = BackupsOf(chain).Where(b => b.EndsWith(".manifest", StringComparison.Ordinal))
            .SelectMany(b => ParseManifest(chain[$"backups/{b}"]).Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();

        var pending = entries.Keys.Where(f => !whole.Contains(f)).ToList();
        pending.ShouldAllBe(f => entries[f].IsIndeterminate, at);
        return pending.Count;
    }

    // --- The base ---

    // It puts the markers of the files that are unresolved, makes them durable, and copies nothing.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Base_PutsTheMarkers_AndCopiesNothing(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem, Content);
        h.AddToBase(1, "$main.txt=live", "a.png=1");
        h.AddToBase(2, "$main.txt=perhaps");
        h.AddToBase(3, "$main.txt=perhaps deleted");
        h.AddToBase(6, "$main.txt=perhaps", "$deleted");
        h.SetGroup(File(4), RepoGroupPlace.Retained, "$main.txt=deleted");
        h.SetGroup(File(5), RepoGroupPlace.Files, "a.png=1");
        WriteLostFile(h, isReported: false, JournalLine.Add(File(2)), JournalLine.Delete(File(4)), JournalLine.Add(File(5)), JournalLine.Add(File(7)));
        WriteLostFile(h, isReported: true, JournalLine.Delete(File(3)), JournalLine.Delete(File(6)));
        h.SealBase(ChangeSetLine.Added(File(1)), ChangeSetLine.Deleted(File(4)));
        await h.OpenOwnerAsync();
        var calls = new List<string>();

        if (!isFileSystem)
        {
            h.Fake.Calling = call =>
            {
                if (!h.HasCursor && call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit)
                    calls.Add($"{call.Operation} {call.Key}");

                return Task.CompletedTask;
            };
        }

        (await h.PassAsync(startsBase: true)).State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");
        h.FollowChain();
        var chain = await h.ReadChainAsync();

        // Neither a file whose group is stuck or in the retained directory, whose deletion was reported, nor one that has no group or no main file.
        Show(chain).ShouldBeEmpty();
        MarkersOf(chain).ShouldBe([File(2), File(3)]);
        BackupsOf(chain).ShouldBe(["0000000001.manifest"]);
        ManifestOf(chain, 1).Lines.ShouldBeEmpty();

        var info = await h.ReadInfoAsync();
        (info.Content, info.AsOf, info.FirstRestorableRun, info.Bytes).ShouldBe((Content, Reference(1), 2, 0));
        (h.HasCursor, h.HasBase, h.ReadCursor().Content).ShouldBe((true, false, Content));

        // The group without a main file is damage, and the chain was not to have it.
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingMainFile(new FileId(File(5)))]);
        h.Status.FilesLeftOut.ShouldBe(0);

        if (!isFileSystem)
        {
            calls.ShouldBe(
            [
                "Commit chain.info", $"Put indeterminate/{File(2)}", $"Put indeterminate/{File(3)}", "Flush ", "Commit backups/0000000001.manifest", "Commit chain.info",
            ]);
        }
    }

    // The target was away for some runs after its base had begun. The markers are those of now, so nothing can be said of the runs in between: a file that was
    // unresolved at the base and is resolved since has no marker, and one that has become so since has one.
    [TestMethod]
    public async Task FirstRestorableRun_IsAboveTheRunsThatWereSealedBeforeTheMarkersWereRead()
    {
        await using var h = await CreateAsync(content: Content);
        h.AddToBase(1, "$main.txt=resolved since");
        h.AddToBase(2, "$main.txt=unresolved since");
        h.SetGroup(File(3), RepoGroupPlace.Retained, "$main.txt=deleted since");
        WriteLostFile(h, isReported: true, JournalLine.Add(File(2)));
        h.SealBase();
        h.WriteBase();
        h.Seal(ChangeSetLine.Added(File(1)), ChangeSetLine.Deleted(File(3)));
        h.Seal(ChangeSetLine.Indeterminate(File(2)));

        BackupChainInfoFile? completed = null;
        Guid[]? markers = null;
        h.Fake.Calling = _ =>
        {
            if (completed is null && h.Fake.GetObjects(h.Address).TryGetValue(BackupChainLayout.ChainInfoFileKey, out byte[]? content) &&
                BackupChainInfoFile.Parse(content).File is { AsOf: not null } info)
            {
                completed = info;
                markers = [.. h.Fake.GetObjects(h.Address).Keys.Where(k => k.StartsWith("indeterminate/", StringComparison.Ordinal)).Select(k => Guid.Parse(k.Split('/')[1]))];
            }

            return Task.CompletedTask;
        };

        var chain = await h.ApplyAllAsync();
        (completed.ShouldNotBeNull().AsOf, completed.FirstRestorableRun).ShouldBe((Reference(1), 4));
        markers.ShouldBe([File(2)]);

        // A deletion that was reported after the base comes to the chain, whatever restore it is for.
        Show(chain).ShouldBe([(File(3), "$main.txt=deleted since")]);
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Added(2, File(1), 0), ManifestLine.Deleted(2, File(3), 13)]);
        MarkersOf(chain).ShouldBe([File(2)]);
    }

    // A run takes the group of an unresolved file away between the two readings of the journal, and ends before its seal. Nothing but its marker would say that it
    // was unresolved at the run of the base.
    [TestMethod]
    public async Task FileWhoseGroupIsMovedDuringTheBase_AndThatNoRunHasReported_IsMarked()
    {
        await using var world = await BackupBaseWorld.CreateAsync(1, content: Content);
        var files = new List<Guid>();

        for (int i = 0; i < 4; i++)
            files.Add(await world.AddCommittedFileAsync(withVariants: false));

        var file = files[1];
        await world.LoseDeletionAsync(file);
        bool isMoved = false;

        world.Target.Calling = async call =>
        {
            // The listing that goes with the first look at a group, after the journal was read.
            if (isMoved || world.HasCursor || call is not { Operation: FakeBackupOperation.List, Key: "files/" })
                return;

            isMoved = true;
            world.PassTime();
            await world.RunAsync(RepoHousekeepingStep.DeletionsCarriedOut);
            world.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeTrue();
        };

        // The run of the base reports the file as unresolved.
        (await world.RunAsync()).SealedRun.ShouldBe(1);
        await world.WaitForThePassAsync();
        isMoved.ShouldBeTrue();
        world.HasCursor.ShouldBeTrue($"{world.Status.Failure}");

        var objects = world.Target.GetObjects(world.Address!.Value);
        BackupChainInfoFile.Parse(objects[BackupChainLayout.ChainInfoFileKey]).File!.FirstRestorableRun.ShouldBe(2);
        objects.Keys.ShouldContain(BackupChainLayout.GetIndeterminateKey(file));
        world.CheckEveryRestoreThatTheChainAllows();
        world.SpansChecked.ShouldBeGreaterThan(0);

        await world.SettleAsync();
        world.CheckEveryRestoreThatTheChainAllows();
        await world.CheckTheEndAsync();
    }

    // The repository was set back to a state before the last attempt at the base, which the chain has the markers of.
    [TestMethod]
    public async Task RepositoryThatWasSetBackDuringTheBase_StopsTheTarget()
    {
        await using var h = await CreateAsync(content: Content);
        h.AddToBase(1, "$main.txt=perhaps");
        WriteLostFile(h, isReported: true, JournalLine.Add(File(1)));
        h.SealBase();
        h.WriteBase();
        byte[] image = System.IO.File.ReadAllBytes(h.Layout.Backup.GetBaseFile(TargetId).PathExport);
        await h.OpenOwnerAsync();
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = BackupChainLayout.GetManifestKey(1) });
        await h.ShouldStopAsync(BackupTargetState.Failed);
        string before = await h.DescribeChainAsync();
        MarkersOf(await h.ReadChainAsync()).ShouldBe([File(1)]);

        System.IO.File.WriteAllBytes(h.Layout.Backup.GetBaseFile(TargetId).PathExport, image);
        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain("another history");
        (await h.DescribeChainAsync()).ShouldBe(before);
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
    }

    // --- What the repository has lost ---

    // Damage of a live file is reported, and the file does not count as left out, since the chain was not to have it. That of a deleted one does.
    [TestMethod]
    public async Task GroupThatIsLostOrDamaged_IsReported_AndCountsOnlyIfItsFileIsDeleted()
    {
        await using var h = await CreateAsync(content: Content);
        await h.MakeBaseAsync();
        h.SetGroup(File(2), RepoGroupPlace.Files, "a.png=1");
        h.SetGroup(File(3), RepoGroupPlace.Retained, "a.png=1");
        h.SetGroup(File(4), RepoGroupPlace.Retained);
        h.Seal(ChangeSetLine.Added(File(1)), ChangeSetLine.Indeterminate(File(2)), ChangeSetLine.Deleted(File(3)), ChangeSetLine.Deleted(File(4)));

        var chain = await h.ApplyAllAsync();
        ManifestOf(chain, 2).Lines.ShouldBeEmpty();
        MarkersOf(chain).ShouldBeEmpty();
        Show(chain).ShouldBeEmpty();

        h.DrainDamage().ShouldBe(
        [
            RepoGroupDamage.ForMissingGroup(new FileId(File(1))),
            RepoGroupDamage.ForMissingMainFile(new FileId(File(2))),
            RepoGroupDamage.ForMissingMainFile(new FileId(File(3))),
        ]);
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    // The group of a deleted file goes after the plan was made to copy it. The deletion has no A in such a chain, and is known by its size to have lost something.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task DeletedGroupThatIsLostAfterThePlan_IsReported(bool isInterrupted, bool isHeldInPart)
    {
        await using var h = await CreateAsync(content: Content);
        await h.MakeBaseAsync();
        var lost = File(1);
        var again = File(2);
        h.SetGroup(again, RepoGroupPlace.Retained, "$main.txt=there");
        h.Seal(ChangeSetLine.Deleted(again));
        await h.ApplyAllAsync();

        // The second report of a file that the chain has, whose group is gone in good order.
        h.RemoveGroup(again);
        h.SetGroup(lost, RepoGroupPlace.Retained, "$main.txt=main", "a.png=1");
        h.Seal(ChangeSetLine.Deleted(lost), ChangeSetLine.Deleted(again));
        string key = isHeldInPart ? $"{BackupChainLayout.GetGroupKey(lost)}/a.png" : BackupChainLayout.GetPlanKey(3);

        h.Fake.Calling = call =>
        {
            if (call.Key != key || call.Operation is not (FakeBackupOperation.Put or FakeBackupOperation.Commit))
                return Task.CompletedTask;

            h.Fake.Calling = null;

            if (isInterrupted)
                h.Fake.Fail(new(call.Operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = !isHeldInPart });
            else
                h.RemoveGroup(lost);

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();

        if (isInterrupted)
        {
            await h.ShouldStopAsync(BackupTargetState.Failed);

            // What was put and not flushed can be there.
            if (isHeldInPart)
                h.Fake.SetObject(h.Address, $"{BackupChainLayout.GetGroupKey(lost)}/$main.txt", "main"u8.ToArray());

            h.RemoveGroup(lost);
        }

        await h.ShouldSucceedAsync();
        var chain = await h.ReadChainAsync();
        ManifestLine[] expected = isHeldInPart ? [ManifestLine.Deleted(3, lost, 4), ManifestLine.Deleted(3, again, 5)] : [ManifestLine.Deleted(3, again, 5)];
        ManifestOf(chain, 3).Lines.ShouldBe(expected);
        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(lost))]);
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    // A marker says that the file was there, as the group does that a chain of all files holds. So its deletion is recorded and ends the marker also where there
    // is nothing to copy, and is not taken for a rolled back add. Nothing would end the marker later.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MarkedFileWhoseGroupIsLostWhenItIsDeleted_LosesItsMarker_AndIsReported(bool hasGroupWithoutMainFile)
    {
        await using var h = await CreateAsync(content: Content);
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=perhaps");
        h.Seal(ChangeSetLine.Indeterminate(File(1)));
        MarkersOf(await h.ApplyAllAsync()).ShouldBe([File(1)]);

        if (hasGroupWithoutMainFile)
            h.SetGroup(File(1), RepoGroupPlace.Retained);
        else
            h.RemoveGroup(File(1));

        h.Seal(ChangeSetLine.Deleted(File(1)));
        var chain = await h.ApplyAllAsync();
        ManifestOf(chain, 3).Lines.ShouldBe([ManifestLine.Deleted(3, File(1), 0), ManifestLine.Resolved(3, File(1))]);
        MarkersOf(chain).ShouldBeEmpty();
        h.DrainDamage().ShouldHaveSingleItem().FileId.Guid.ShouldBe(File(1));
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    // --- What the tests arrange ---

    // A base with markers, and two runs after it that have every kind of line.
    private static void Arrange(BackupApplyTestHarness h)
    {
        for (ushort i = 1; i <= 4; i++)
            h.AddToBase(i, "$main.txt=perhaps", "a.png=1");

        WriteLostFile(h, isReported: true, [.. h.Base.Keys.Select(JournalLine.Add)]);
        h.SealBase();

        h.SetGroup(File(2), RepoGroupPlace.Retained, "$main.txt=perhaps", "a.png=1");
        h.SetGroup(File(10), RepoGroupPlace.Files, "$main.txt=added");
        h.SetGroup(File(11), RepoGroupPlace.Files, "$main.txt=unresolved");
        h.SetGroup(File(12), RepoGroupPlace.Files, "$main.txt=resolved");
        h.SetGroup(File(13), RepoGroupPlace.Retained, "$main.txt=deleted", "a.png=1", _aliasToA, RepoGroupEntryName.DeleteMarker("a", 0));
        h.SetGroup(File(14), RepoGroupPlace.Files, "$main.txt=stuck", "$deleted", "a.png=1");
        h.SetGroup(File(15), RepoGroupPlace.Retained, "$main.txt=short", "c@2.png=4444");
        h.SetGroup(File(16), RepoGroupPlace.Retained, "$main.txt=was unresolved");

        // The run that comes first after the base has moved the group of the file 2 and reported it, so the base does not mark it.
        h.Seal(
            ChangeSetLine.Added(File(1)), ChangeSetLine.Added(File(10)), ChangeSetLine.Indeterminate(File(11)), ChangeSetLine.Indeterminate(File(12)),
            ChangeSetLine.Deleted(File(2)), ChangeSetLine.Deleted(File(13)), ChangeSetLine.Deleted(File(14)), ChangeSetLine.Indeterminate(File(16)));

        h.Seal(
            ChangeSetLine.Resolved(File(3)), ChangeSetLine.Resolved(File(12)), ChangeSetLine.VariantChanged(File(14), "a"), ChangeSetLine.VariantChanged(File(1), "a"),
            ChangeSetLine.Deleted(File(15)), ChangeSetLine.VariantChanged(File(15), "c"), ChangeSetLine.Deleted(File(16)), ChangeSetLine.Added(File(10)));
    }

    // Wherever a pass ends: the chain has no group but those that a deletion after the base names, in a manifest or in the plan of the apply that did not end, and
    // each that a manifest names is whole. No alias is without its file.
    private static void CheckInterrupted(BackupApplyTestHarness h, SortedDictionary<string, string> chain, string at)
    {
        var groups = GroupsOf(chain);
        BackupChainInterruptionTests.CheckAliases(groups, at);

        var names = BackupsOf(chain).ToLookup(b => b.EndsWith(".manifest", StringComparison.Ordinal), b => ParseManifest(chain[$"backups/{b}"]).Lines);
        var whole = names[true].SelectMany(l => l).Where(l => l.Kind is ManifestLineKind.Deleted).ToList();
        var pending = names[false].SelectMany(l => l).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid);

        groups.Keys.ShouldBeSubsetOf([.. whole.Select(l => l.FileGuid), .. pending], at);

        foreach (var line in whole)
        {
            groups.ShouldContainKey(line.FileGuid, at);
            Size(groups[line.FileGuid]).ShouldBe(line.Bytes, at);
        }

        if (!h.HasCursor)
        {
            groups.ShouldBeEmpty(at);
            h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull(at);
        }

        // It says that it can be restored from, so it has the markers of the base.
        if (!h.HasCursor && chain.TryGetValue(BackupChainLayout.ChainInfoFileKey, out string? info) && ParseInfo(info).AsOf is not null)
            MarkersOf(chain).ShouldBe([File(1), File(3), File(4)], at);
    }

    private static void WriteLostFile(BackupApplyTestHarness h, bool isReported, params JournalLine[] lines)
    {
        var name = new JournalLostFileName(JournalTransactionId.Create(), RepoOwnerTestHarness.StartTime.UtcDateTime, isReported);
        System.IO.File.WriteAllBytes(name.GetFile(h.Layout.Journal.LostDirectory).PathExport, RepoHousekeepingTestHarness.RecordContent(lines));
    }

    private static List<(Guid File, string Group)> Show(SortedDictionary<string, string> chain)
    {
        return GroupsOf(chain).Select(g => (g.Key, BackupGroupCopyCheck.Show(g.Value))).ToList();
    }
}
