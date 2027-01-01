using System.Globalization;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The base of a new chain (the plan's 10.3): what it copies, in which order it writes, what it leaves wherever it ends, and what the next pass makes of that. The
// runs are written by the test; BackupBaseHistoryTests has real ones beside a base.
[PrefixTestClass]
public sealed class BackupBaseTests
{
    private const string InfoKey = BackupChainLayout.ChainInfoFileKey;

    private static readonly string _manifestKey = BackupChainLayout.GetManifestKey(1);
    private static readonly string _aliasToA = RepoGroupEntryName.Alias("b", 0, "a", 0, ".png");

    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // --- What a base holds ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Base_HasWhatIsLiveOfEveryGroupThatIsNotDeleted_AndNothingElse(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        var expected = ArrangeRepository(h);
        h.SealBase(ChangeSetLine.Added(File(1)));
        h.MaxBatchGroups = 3;
        await h.OpenOwnerAsync();

        (await h.PassAsync(startsBase: true)).State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");
        h.FollowChain();
        var chain = await h.ReadChainAsync();

        Show(chain).ShouldBe(expected);
        MarkersOf(chain).ShouldBe([File(5), File(6)]);
        BackupsOf(chain).ShouldBe(["0000000001.manifest"]);

        // The manifest has no record, and follows none.
        var (header, lines, bytesChange) = ManifestOf(chain, 1);
        header.ShouldBe(new ManifestHeader(h.Address.ChainId, Reference(1), 1, null, Times(1)));
        (lines.Length, bytesChange).ShouldBe((0, 0));

        var info = await h.ReadInfoAsync();
        (info.AsOf, info.FirstRestorableRun, info.Content).ShouldBe((Reference(1), 2, BackupTargetContent.AllFiles));
        info.Bytes.ShouldBe(GroupsOf(chain).Values.Sum(Size));
        info.ShouldBe(info.WithPolicyValues(Policy));
        (h.HasCursor, h.HasBase, h.ReadCursor().AsOf).ShouldBe((true, false, Reference(1)));
        h.Status.ChainBytes.ShouldBe(info.Bytes);
        h.TempEntries.ShouldBeEmpty();

        // A restore gives every file back, as of a run after which nothing has happened.
        var results = await BackupChainRestoreTests.EvaluateAsync(h, chain, new RestoreSpan(2, 1));
        results.ShouldAllBe(r => r.IsInChain && r.Outcome == (r.FileGuid == File(5) || r.FileGuid == File(6) ? RestoreOutcome.Indeterminate : RestoreOutcome.Live));
        results.Count.ShouldBe(expected.Count);

        // What is wrong with a group is reported, and stops nothing. One without a main file is left out.
        DrainDamage(h).ShouldBe(
        [
            (File(7), RepoGroupDamageKind.DanglingAlias),
            (File(8), RepoGroupDamageKind.DuplicateEntry),
            (File(9), RepoGroupDamageKind.MissingMainFile),
        ]);
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    [TestMethod]
    public async Task Base_OfAnEmptyRepository_IsComplete()
    {
        await using var h = await CreateAsync();
        h.SealBase();
        await h.OpenOwnerAsync();
        (await h.PassAsync(startsBase: true)).State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");
        h.FollowChain();

        var info = await h.ReadInfoAsync();
        (info.AsOf, info.FirstRestorableRun, info.Bytes).ShouldBe((Reference(1), 2, 0));
        (await h.ReadChainAsync()).Keys.ShouldBe([_manifestKey, InfoKey]);
    }

    // The base file before anything on the target, and again before each write of chain.info, with the ID of that write; chain.info as of no run before a copy; a
    // marker before the group that it is about; the manifest once the copies are durable; the bytes and chain.info after it; and the cursor last. The chain is
    // listed once for the walk and once for the bytes, and is not asked about any group by itself.
    [TestMethod]
    public async Task Base_WritesInAnOrderThatNeverClaimsTooMuch()
    {
        await using var h = await CreateAsync();
        var expected = ArrangeRepository(h);
        h.SealBase();
        h.Target = new FakeBackupTarget(1) { Visibility = FakeBackupVisibility.AtFlush };
        h.MaxBatchGroups = 2;
        await h.OpenOwnerAsync();

        var commits = new List<string>();
        var lists = new List<string>();
        var writeIds = new List<Guid>();
        BackupBaseFile? begun = null;

        h.Fake.Calling = call =>
        {
            // The rest of the pass is that over any chain.
            if (h.HasCursor)
                return Task.CompletedTask;

            var file = h.ReadBase();
            begun ??= file;
            (file with { WriteId = null, PreviousWriteIds = [] }).ShouldBe(begun);
            h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
            h.Status.State.ShouldBe(BackupTargetState.BaseRunning);
            h.Status.AppliedThroughRun.ShouldBeNull();
            call.Chain.ChainId.ShouldBe(begun.ChainId);

            var objects = h.Fake.GetObjects(call.Chain);

            if (objects.TryGetValue(InfoKey, out byte[]? there))
                file.IsOwnWrite(BackupChainInfoFile.Parse(there).File!.WriteId).ShouldBeTrue();

            if (call is { Operation: FakeBackupOperation.Commit, Key: InfoKey })
            {
                file.PreviousWriteIds.ShouldBe(writeIds);
                writeIds.Add(file.WriteId!.Value);
            }

            if (call.Operation is FakeBackupOperation.Put)
            {
                objects.Keys.ShouldContain(InfoKey);

                // The target shows only what was flushed.
                foreach (var unresolved in new[] { File(5), File(6) }.Where(f => call.Key!.StartsWith(BackupChainLayout.GetGroupKey(f), StringComparison.Ordinal)))
                    objects.Keys.ShouldContain(BackupChainLayout.GetIndeterminateKey(unresolved));
            }
            else if (call.Operation is FakeBackupOperation.List && call.Key != "backups/")
            {
                lists.Add(call.Key!);
            }

            if (call.Operation is not FakeBackupOperation.Commit)
                return Task.CompletedTask;

            commits.Add(call.Key!);

            if (objects.TryGetValue(InfoKey, out byte[]? info))
                BackupChainInfoFile.Parse(info).File!.AsOf.ShouldBeNull();

            if (call.Key == _manifestKey)
                objects.Keys.Count(k => k.StartsWith("files/", StringComparison.Ordinal) && k.Contains("$main", StringComparison.Ordinal)).ShouldBe(expected.Count + 1);

            return Task.CompletedTask;
        };

        (await h.PassAsync(startsBase: true)).State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");

        commits.ShouldBe([InfoKey, _manifestKey, InfoKey]);
        lists.ShouldBe(["files/", "indeterminate/", "files/"]);
        writeIds.Distinct().Count().ShouldBe(2);
        begun.ShouldNotBeNull().Run.ShouldBe(Reference(1));
        h.ReadCursor().ChainId.ShouldBe(begun.ChainId);
        h.HasBase.ShouldBeFalse();
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBe(Reference(1));
    }

    // The number that the newest sealed run has when the walk has ended decides, and not that of the base.
    [TestMethod]
    public async Task FirstRestorableRun_IsOneAboveTheRunsThatWereSealedDuringTheWalk_AndThoseAreAppliedRightAfter()
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=one");
        h.AddToBase(2, "$main.txt=two");
        h.SealBase();
        h.MaxBatchGroups = 1;
        await h.OpenOwnerAsync();
        bool isSealed = false;
        BackupChainInfoFile? completed = null;

        h.Fake.Calling = call =>
        {
            // Two runs complete while the base is at its second group. They find the target busy.
            if (!isSealed && call.Operation is FakeBackupOperation.Put && call.Key!.Contains(File(2).ToString(), StringComparison.Ordinal))
            {
                isSealed = true;
                h.SetGroup(File(1), RepoGroupPlace.Retained, "$main.txt=one");
                h.SetGroup(File(0), RepoGroupPlace.Files, "$main.txt=zero");
                h.Seal(ChangeSetLine.Deleted(File(1)));
                h.CompleteRun(2);
                h.Seal(ChangeSetLine.Added(File(0)));
                h.CompleteRun(3);
            }

            if (h.Fake.GetObjects(h.Address).TryGetValue(InfoKey, out byte[]? info) && BackupChainInfoFile.Parse(info).File is { AsOf: not null } file)
                completed ??= file;

            return Task.CompletedTask;
        };

        h.WriteBase();
        await h.OpenOwnerAsync();
        h.CompleteRun(1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.HasCursor && h.Status is { State: BackupTargetState.UpToDate, AppliedThroughRun: 3 });

        isSealed.ShouldBeTrue();
        (completed.ShouldNotBeNull().AsOf, completed.FirstRestorableRun).ShouldBe((Reference(1), 4));
        var chain = await h.ReadChainAsync();
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Deleted(2, File(1), 3)]);
        ManifestOf(chain, 3).Lines.ShouldBe([ManifestLine.Added(3, File(0), 4)]);

        var results = await BackupChainRestoreTests.EvaluateAsync(h, chain, new RestoreSpan(4, 3));
        results.Select(r => r.Outcome).ShouldBe([RestoreOutcome.Live, RestoreOutcome.LeftOut, RestoreOutcome.Live]);
    }

    // --- An end at every call ---

    [TestMethod]
    [DataRow("crash")]
    [DataRow("lease")]
    [DataRow("unreachable")]
    [DataRow("lost answer")]
    [DataRow("space")]
    public async Task BaseThatEndsAtAnyOfItsCalls_IsGoneOnWithToTheSameEnd_AndCopiesNothingTwice(string what)
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.MaxBatchGroups = 3;
        int calls = 0;

        // The base alone, which is what the chain has to be whenever it says that its base is complete.
        await StartAsync(new FakeBackupTarget(0));
        await h.ShouldSucceedAsync(1);
        int baseCalls = calls;
        var complete = await h.ReadChainAsync();

        SealChanges(h);
        await StartAsync(new FakeBackupTarget(0));
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();
        baseCalls.ShouldBeGreaterThan(20);
        int interrupted = 0;
        int completeBeforeTheCursor = 0;

        // And a few calls into the first apply.
        for (int end = 1; end <= baseCalls + 6; end++)
        {
            string at = $"{what} at the call {end}";
            await StartAsync(new FakeBackupTarget(end));
            FakeBackupCall? ended = null;

            h.Fake.Calling = call =>
            {
                if (++calls != end)
                    return Task.CompletedTask;

                ended = call;
                BackupChainInterruptionTests.End(h, call, what);
                return Task.CompletedTask;
            };

            var status = await h.PassAsync();
            h.Fake.Calling = null;
            at += $", {ended?.Operation} {ended?.Key}";

            if (status.State is not BackupTargetState.UpToDate)
            {
                interrupted++;
                status.State.ShouldBe(BackupTargetState.Failed, $"{at}: {status.Failure}");
            }

            completeBeforeTheCursor += await CheckInterruptedAsync(h, complete, at) ? 1 : 0;

            // The next run comes to the same instance or to another one.
            if (end % 2 is 0)
                await h.OpenOwnerAsync();

            var there = h.Fake.GetObjects(h.Address);
            var again = new List<string>();

            h.Fake.Calling = call =>
            {
                if (call.Operation is FakeBackupOperation.Put && there.ContainsKey(call.Key!))
                    again.Add(call.Key!);

                return Task.CompletedTask;
            };

            await h.ShouldSucceedAsync(because: at);
            h.Fake.Calling = null;
            (await h.DescribeChainAsync()).ShouldBe(expected, at);
            h.TempEntries.ShouldBeEmpty(at);
            h.HasBase.ShouldBeFalse(at);

            // A V line has its variant copied again, and an apply puts the marker of an I line whatever is there.
            again.ShouldAllBe(k => k.EndsWith("/a.png", StringComparison.Ordinal) || k == BackupChainLayout.GetIndeterminateKey(File(13)), at);
        }

        interrupted.ShouldBeGreaterThan(what is "space" ? baseCalls / 4 : baseCalls);
        TestContext.WriteLine($"{what}: {baseCalls + 6} ends, {interrupted} of them interrupted, {completeBeforeTheCursor} with a complete chain and no cursor.");

        async Task StartAsync(FakeBackupTarget target)
        {
            h.ClearBase(target, hasBegun: true);
            calls = 0;
            target.Calling = _ =>
            {
                calls++;
                return Task.CompletedTask;
            };

            await h.OpenOwnerAsync();
        }
    }

    [TestMethod]
    public async Task BaseThatEndsAgainAndAgain_ComesToTheSameEnd()
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.MaxBatchGroups = 2;
        h.ClearBase(new FakeBackupTarget(0), hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        var complete = await h.ReadChainAsync();

        // Once more with the changes there already, as each base below finds them.
        SealChanges(h);
        h.ClearBase(new FakeBackupTarget(0), hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();
        string[] kinds = ["crash", "lease", "unreachable", "lost answer", "space"];

        for (int seed = 1; seed <= 25; seed++)
        {
            var random = new Random(seed);
            h.ClearBase(new FakeBackupTarget(seed) { RepeatsPuts = seed % 2 is 0, PageLength = 1 + (seed % 3) }, hasBegun: true);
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
                await CheckInterruptedAsync(h, complete, $"seed {seed}: {string.Join("; ", ends)}");
            }

            string because = $"seed {seed}: {string.Join("; ", ends)}";
            await h.ShouldSucceedAsync(because: because);
            (await h.DescribeChainAsync()).ShouldBe(expected, because);
        }
    }

    // What an end after a write of the repository leaves: the base file and no chain is the first end above, and these are the other two.
    [TestMethod]
    [DataRow("cursor not written")]
    [DataRow("base file not removed")]
    public async Task BaseThatEndsAroundTheCursor_IsGoneOnWith(string what)
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.ClearBase(h.Target, hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();
        int walks = 0;

        if (what is "cursor not written")
            h.Layout.Backup.GetCursorFile(TargetId).Delete();

        h.WriteBase(writeId: (await h.ReadInfoAsync()).WriteId);
        await h.OpenOwnerAsync();
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBe(h.HasCursor ? Reference(1) : null);

        h.Fake.Calling = call =>
        {
            walks += call is { Operation: FakeBackupOperation.List, Key: "files/" } ? 1 : 0;
            call.Operation.ShouldNotBe(FakeBackupOperation.Put);
            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        (await h.DescribeChainAsync()).ShouldBe(expected);
        (h.HasCursor, h.HasBase).ShouldBe((true, false));

        // The cursor says that the base is complete, and nothing is walked again.
        walks.ShouldBe(what is "cursor not written" ? 2 : 0);
    }

    // The last write of chain.info arrived and the cursor was not written, so the chain can be restored from while the next attempt writes into it: the markers of
    // files that came since, and then their groups. Wherever that attempt ends, a real restore succeeds, has every file of the base, and takes no marker whose
    // group was not copied for a file that is missing.
    [TestMethod]
    public async Task AttemptThatEndsAtAnyCall_InAChainThatCanBeRestored_IsNoDamageToARestore()
    {
        await using var h = await CreateAsync();

        for (ushort i = 1; i <= 3; i++)
            h.AddToBase(i, $"$main.txt=base {i}", "thumb.txt=thumb");

        h.SealBase();
        h.MaxBatchGroups = 2;
        Guid[] unresolved = [File(4), File(5), File(6)];
        var lost = new JournalLostFileName(JournalTransactionId.Create(), RepoOwnerTestHarness.StartTime.UtcDateTime, isReported: true);
        var lostFile = lost.GetFile(h.Layout.Journal.LostDirectory);
        var destination = h.Repo.Root.CombineDirectory("restored", PathOptions.None);
        int markersWithoutAGroup = 0;
        int restores = 0;

        for (int end = 1; ; end++)
        {
            string at = $"the call {end}";
            lostFile.TryDelete();

            foreach (var file in unresolved)
                h.RemoveGroup(file);

            h.ClearBase(new FakeBackupTarget(end), hasBegun: true);
            h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = InfoKey, Skip = 1, IsCarriedOut = true });
            await h.OpenOwnerAsync();
            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed, at);
            (h.HasCursor, (await h.ReadInfoAsync()).AsOf).ShouldBe((false, Reference(1)), at);

            foreach (var file in unresolved)
                h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=unresolved");

            System.IO.File.WriteAllBytes(lostFile.PathExport, RepoHousekeepingTestHarness.RecordContent([.. unresolved.Select(JournalLine.Add)]));
            await h.OpenOwnerAsync();
            int calls = 0;

            h.Fake.Calling = _ =>
            {
                if (++calls == end)
                    h.Fake.CrashWriter(h.Address);

                return Task.CompletedTask;
            };

            await h.PassAsync();
            h.Fake.Calling = null;

            var chain = await h.ReadChainAsync();
            var groups = GroupsOf(chain);
            int without = MarkersOf(chain).Count(m => !groups.ContainsKey(m));
            markersWithoutAGroup += without > 0 ? 1 : 0;

            var info = (await FileRepoBackup.ListChainsAsync(h.Target, cancellationToken: TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken))
                .ShouldHaveSingleItem();
            var result = await FileRepoBackup.RestoreAsync(
                h.Target, info, 2, RestoreEnd.LiveRepositoryIsLost, RestoreIdentity.Replace, destination, TestContext.CancellationToken);

            result.MissingFiles.ShouldBeEmpty(at);
            result.PossiblyMissingFiles.ShouldBeEmpty(at);
            result.FileProblems.ShouldBeEmpty(at);
            result.Gaps.ShouldBeEmpty(at);
            result.MissingBytes.ShouldBe(0, at);

            // What the attempt has copied is not in the record of the one before, which has the size of its own end.
            long excess = groups.Values.Sum(Size) - ParseInfo(chain[InfoKey]).Bytes;
            result.SizeCheck.ShouldBe(excess is 0 ? RestoreSizeCheck.Passed : RestoreSizeCheck.MoreThanRecorded, at);
            result.IndeterminateFiles.ShouldBe(groups.Keys.Count(unresolved.Contains), at);
            result.RestoredFiles.ShouldBe(groups.Count, at);

            var layout = new RepoLayout(destination);

            foreach (var file in h.Base.Keys)
                System.IO.File.ReadAllText(layout.GetGroupDirectory(file).CombineFile("$main.txt", PathOptions.None).PathExport).ShouldBe(h.Base[file].Files["$main.txt"], at);

            foreach (var file in unresolved)
                layout.GetGroupDirectory(file).Exists.ShouldBe(groups.ContainsKey(file), at);

            destination.Delete(recursive: true);
            restores++;

            if (calls < end)
                break;
        }

        // Among them the ends right after the flush of the markers of a batch, and after the first of its copies.
        markersWithoutAGroup.ShouldBeGreaterThan(3);
        TestContext.WriteLine($"{restores} restores, {markersWithoutAGroup} of them with a marker that has no group.");
    }

    // On the file system: the pass ends at each source file in turn, and what it had put stays as it is.
    [TestMethod]
    public async Task FileSystemTarget_BaseThatEndsAtAnySourceFile_IsGoneOnWithToTheSameEnd()
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that nothing else can read it");

        await using var h = await CreateAsync(isFileSystem: true);
        ArrangeRepository(h);
        h.SealBase();
        h.MaxBatchGroups = 5;
        h.ClearBase(h.Target, hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();
        var complete = await h.ReadChainAsync();
        int failed = 0;

        foreach (string file in Directory.GetFiles(h.Layout.FilesDirectory.PathExport, "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0))
        {
            await h.ClearChainAsync();
            h.ClearBase(h.Target, hasBegun: true);
            h.AccessWait = TimeSpan.FromMilliseconds(100);
            await h.OpenOwnerAsync();

            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                failed += (await h.PassAsync()).State is BackupTargetState.Failed ? 1 : 0;
                await CheckInterruptedAsync(h, complete, $"{file}: {h.Status.Failure}");
            }

            h.AccessWait = null;
            await h.OpenOwnerAsync();
            await h.ShouldSucceedAsync(because: file);
            (await h.DescribeChainAsync()).ShouldBe(expected, file);
        }

        failed.ShouldBeGreaterThan(8);
    }

    // --- Going on ---

    // The chain has gone since the base began, or somebody has put another, empty target in its place: the base is made from its beginning, in the same chain.
    [TestMethod]
    [DataRow("chain gone", 3)]
    [DataRow("chain gone", 1000)]
    [DataRow("chain.info gone", 3)]
    [DataRow("chain.info gone", 1000)]
    [DataRow("empty target", 3)]
    [DataRow("empty target", 1000)]
    public async Task ChainThatHasGoneDuringItsBase_IsMadeAgain(string what, int after)
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.MaxBatchGroups = 2;
        h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();

        // The base ends after a few copies, or right before its last write of chain.info.
        h.ClearBase(new FakeBackupTarget(2), hasBegun: true);
        await h.OpenOwnerAsync();
        int infos = 0;

        h.Fake.Calling = call =>
        {
            infos += call is { Operation: FakeBackupOperation.Commit, Key: InfoKey } ? 1 : 0;

            if ((call.Operation is FakeBackupOperation.Put && --after < 0) || infos is 2)
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection is gone.");

            return Task.CompletedTask;
        };

        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        h.Fake.Calling = null;

        switch (what)
        {
            case "chain gone":
                h.Fake.RemoveChain(h.Address);
                break;
            case "chain.info gone":
                h.Fake.RemoveObject(h.Address, InfoKey);
                break;
            default:
                h.Target = new FakeBackupTarget(3);
                break;
        }

        await h.ShouldSucceedAsync();
        (await h.DescribeChainAsync()).ShouldBe(expected);
    }

    // The base file of a target that had the ID before, with another content, says nothing about this one: a new base begins, in a chain of its own.
    [TestMethod]
    public async Task BaseFileOfAnotherContent_IsALeftover_AndTheBaseIsANewOne()
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        await h.OpenOwnerAsync();
        h.WriteBase(content: BackupTargetContent.DeletedFilesOnly);
        var old = h.Address;

        (await h.PassAsync(startsBase: true)).State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");
        h.FollowChain();
        h.Address.ShouldNotBe(old);
        h.Fake.GetObjects(old).ShouldBeEmpty();
        h.HasBase.ShouldBeFalse();
    }

    // What says that the chain is not the one whose base is under way stops the target, with nothing written.
    [TestMethod]
    [DataRow("closed", "is closed")]
    [DataRow("being deleted", "is being deleted")]
    [DataRow("another content", "holds the content")]
    [DataRow("another chain", "is that of another chain")]
    [DataRow("malformed", "cannot be read")]
    [DataRow("ahead", "is as of the change set")]
    [DataRow("as of another change set of the run", "is as of the change set")]
    [DataRow("manifest of a later run", "has a manifest of run 2")]
    [DataRow("manifest of another change set", "has a manifest of run 1")]
    [DataRow("manifest damaged", "has a manifest of run 1")]
    [DataRow("plan of an apply", "has the plan of an apply")]
    [DataRow("plan of an apply at the run of the base", "has the plan of an apply")]
    [DataRow("change set gone", "is gone from the repository")]
    [DataRow("change set damaged", "cannot be read")]
    [DataRow("another change set", "and the base began at")]
    [DataRow("another write", "last written by another history")]
    [DataRow("a write before the first attempt", "last written by another history")]
    public async Task ChainThatIsNotThatOfTheBase_StopsTheTarget_AndNothingIsWritten(string problem, string message)
    {
        foreach (var content in Enum.GetValues<BackupTargetContent>())
            await CheckThatItStopsAsync(content, problem, message);
    }

    private static async Task CheckThatItStopsAsync(BackupTargetContent content, string problem, string message)
    {
        await using var h = await CreateAsync(content: content);
        ArrangeRepository(h);
        h.SealBase();
        var writeId = Guid.NewGuid();
        h.WriteBase(writeId: writeId);
        await h.OpenOwnerAsync();
        var info = new BackupChainInfoFile(h.Address.ChainId, h.Address.RepositoryId, content, Policy);
        SetInfo(info);

        switch (problem)
        {
            case "closed":
                SetInfo(info with { Closing = new BackupChainClosing(null, null) });
                break;
            case "being deleted":
                SetInfo(info with { Closing = new BackupChainClosing(null, null), IsBeingDeleted = true });
                break;
            case "another content":
                SetInfo(new BackupChainInfoFile(info.ChainId, info.RepositoryId, BackupTargetContent.DeletedFilesOnly - (int)content, Policy));
                break;
            case "another chain":
                SetInfo(new BackupChainInfoFile(Guid.NewGuid(), info.RepositoryId, content, Policy));
                break;
            case "malformed":
                h.Fake.SetObject(h.Address, InfoKey, "version=1\n"u8.ToArray());
                break;
            case "ahead":
                SetInfo(info with { AsOf = Reference(2), FirstRestorableRun = 2 });
                break;
            case "as of another change set of the run":
                SetInfo(info with { AsOf = new ChangeSetReference(1, Guid.NewGuid()), FirstRestorableRun = 2 });
                break;
            case "manifest of a later run":
                SetManifest(new ManifestHeader(info.ChainId, Reference(2), 2, Reference(1), Times(2)));
                break;
            case "manifest of another change set":
                SetManifest(new ManifestHeader(info.ChainId, new ChangeSetReference(1, Guid.NewGuid()), 1, null, Times(1)));
                break;
            case "plan of an apply":
                SetPlan(2, new ManifestHeader(info.ChainId, Reference(2), 2, Reference(1), Times(2)));
                break;
            case "plan of an apply at the run of the base":
                SetPlan(1, new ManifestHeader(info.ChainId, Reference(1), 1, null, Times(1)));
                break;
            case "manifest damaged":
                h.Fake.SetObject(h.Address, _manifestKey, "FULCRUMFS MANIFEST 1\n"u8.ToArray());
                break;
            case "change set gone":
                h.Layout.Backup.GetChangeSetFile(1).Delete();
                break;
            case "change set damaged":
                System.IO.File.AppendAllText(h.Layout.Backup.GetChangeSetFile(1).PathExport, "x");
                break;
            case "another change set":
                h.WriteChangeSet(new ChangeSetHeader(new ChangeSetReference(1, Guid.NewGuid()), null, Times(1)));
                break;
            case "another write":
                writeId = Guid.NewGuid();
                SetInfo(info);
                break;
            case "a write before the first attempt":
                h.WriteBase();
                await h.OpenOwnerAsync();
                break;
        }

        var before = h.Fake.GetObjects(h.Address);
        var baseFile = h.ReadBase();

        for (int i = 0; i < 2; i++)
        {
            (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain(message);
            var after = h.Fake.GetObjects(h.Address);
            after.Keys.ShouldBe(before.Keys);
            after.Values.ShouldBe(before.Values);
            (h.HasCursor, h.ReadBase()).ShouldBe((false, baseFile));
            h.TempEntries.ShouldBeEmpty();
        }

        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();

        void SetInfo(BackupChainInfoFile file) => h.Fake.SetObject(h.Address, InfoKey, file.GetContent(writeId));

        void SetPlan(long run, ManifestHeader header)
        {
            h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(run), RestoreTestHarness.Write(header, [], isPlan: true));
        }

        void SetManifest(ManifestHeader header) => h.Fake.SetObject(h.Address, BackupChainLayout.GetManifestKey(header.LastRun), RestoreTestHarness.Write(header, []));
    }

    // The volume of the repository was set back to an image from before the last attempt, and the chain has what that attempt copied. A variant that has changed
    // since then has the same name and length there, and the repository of the image has no touch for it.
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task RepositoryThatWasSetBackDuringTheBase_StopsTheTarget_AndTheOneThatWasNotGoesOn(int attemptsBeforeTheImage)
    {
        await using var h = await CreateAsync();

        for (ushort i = 1; i <= 5; i++)
            h.AddToBase(i, $"$main.txt={i}", "thumb.png=old");

        h.SealBase();
        h.MaxBatchGroups = 1;
        h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
        await h.OpenOwnerAsync();
        var baseFile = h.Layout.Backup.GetBaseFile(TargetId);
        byte[]? image = null;

        // Each attempt copies one group and ends.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt == attemptsBeforeTheImage)
                image = System.IO.File.ReadAllBytes(baseFile.PathExport);

            if (attempt is 2)
                h.SetGroup(File(3), RepoGroupPlace.Files, "$main.txt=3", "thumb.png=new");

            int mains = 0;
            h.Fake.Calling = call => call.Operation is FakeBackupOperation.Put && call.Key!.EndsWith("/$main.txt", StringComparison.Ordinal) && ++mains is 2
                ? throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection is gone.")
                : Task.CompletedTask;

            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        }

        h.Fake.Calling = null;
        var before = h.Fake.GetObjects(h.Address);
        GroupsOf(await h.ReadChainAsync())[File(3)].Files["thumb.png"].ShouldBe("new");
        byte[] current = System.IO.File.ReadAllBytes(baseFile.PathExport);

        System.IO.File.WriteAllBytes(baseFile.PathExport, image.ShouldNotBeNull());
        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>().Message.ShouldContain("another history");
        h.Fake.GetObjects(h.Address).Values.ShouldBe(before.Values);
        System.IO.File.ReadAllBytes(baseFile.PathExport).ShouldBe(image);

        System.IO.File.WriteAllBytes(baseFile.PathExport, current);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        GroupsOf(await h.ReadChainAsync()).Count.ShouldBe(5);
    }

    // The write of chain.info that begins an attempt fails, in one attempt after another, with and without having arrived. The chain is still that of the base.
    [TestMethod]
    [DataRow(false, false, 4)]
    [DataRow(false, true, 4)]
    [DataRow(true, false, 4)]
    [DataRow(true, true, 4)]
    [DataRow(false, false, BackupBaseFile.MaxPreviousWriteIds + 4)]
    [DataRow(true, false, BackupBaseFile.MaxPreviousWriteIds + 4)]
    public async Task WriteThatBeginsAnAttempt_AndFails_DoesNotStopTheNextAttempt(bool isInAChainThatIsThere, bool isCarriedOut, int attempts)
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.WriteBase();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();

        h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
        await h.OpenOwnerAsync();
        var written = new HashSet<Guid?>();

        if (isInAChainThatIsThere)
        {
            h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.Unreachable) { Skip = 2 });
            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        }

        // Without a chain the first write creates the object, or is to.
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = InfoKey, IsCarriedOut = isCarriedOut });
            (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed, $"{attempt}: {h.Status.Failure}");
            written.Add(h.Fake.GetObjects(h.Address).TryGetValue(InfoKey, out byte[]? info) ? BackupChainInfoFile.Parse(info).File!.WriteId : null);
        }

        written.Count.ShouldBe(isCarriedOut ? attempts : 1);
        await h.ShouldSucceedAsync();
        (await h.DescribeChainAsync()).ShouldBe(expected);
    }

    // The first write of all takes its effect while the next attempt, which found no chain.info, is about to create one. It is that of this repository.
    [TestMethod]
    public async Task FirstWriteThatArrivesDuringTheNextAttempt_DoesNotStopTheTarget()
    {
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.WriteBase();
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = InfoKey });
        await h.OpenOwnerAsync();
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        var first = h.ReadBase().WriteId.ShouldNotBeNull();
        h.Fake.GetObjects(h.Address).ShouldBeEmpty();

        h.Fake.Calling = call =>
        {
            var info = new BackupChainInfoFile(h.Address.ChainId, h.Address.RepositoryId, BackupTargetContent.AllFiles, Policy);

            if (call is { Operation: FakeBackupOperation.Commit, Key: InfoKey })
                h.Fake.SetObject(h.Address, InfoKey, info.GetContent(first));

            return Task.CompletedTask;
        };

        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        h.Fake.Calling = null;
        (await h.ReadInfoAsync()).WriteId.ShouldBe(first);
        await h.ShouldSucceedAsync();
    }

    // The bytes that a batch copies end it as the number of its groups does.
    [TestMethod]
    public async Task BatchOfTheBase_EndsAtItsBytes()
    {
        await using var h = await CreateAsync();

        for (ushort i = 1; i <= 6; i++)
            h.AddToBase(i, "$main.txt=0123456789");

        h.SealBase();
        string oneByOne = await GetCallsAsync(1, long.MaxValue);
        string inPairs = await GetCallsAsync(2, long.MaxValue);
        string together = await GetCallsAsync(128, long.MaxValue);
        new[] { oneByOne, inPairs, together }.Distinct().Count().ShouldBe(3);

        (await GetCallsAsync(128, 10)).ShouldBe(oneByOne);
        (await GetCallsAsync(128, 11)).ShouldBe(inPairs);
        (await GetCallsAsync(128, 61)).ShouldBe(together);

        async Task<string> GetCallsAsync(int maxGroups, long maxBytes)
        {
            (h.MaxBatchGroups, h.MaxBatchBytes) = (maxGroups, maxBytes);
            h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
            await h.OpenOwnerAsync();
            var calls = new List<FakeBackupOperation>();

            h.Fake.Calling = call =>
            {
                calls.Add(call.Operation);
                return Task.CompletedTask;
            };

            await h.ShouldSucceedAsync();
            return string.Join(' ', calls);
        }
    }

    // Each commit of the base finds that it was made already, as after an answer that was lost inside the target.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConflictWithOnesOwnCommit_IsSettledByReadingBack(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        ArrangeRepository(h);
        h.SealBase();
        h.WriteBase();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();

        await h.ClearChainAsync();
        var target = new RepeatingBackupTarget(h.Target);
        h.ClearBase(target, hasBegun: true);
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();

        target.Conflicts.ShouldBe([InfoKey, _manifestKey, InfoKey]);
        (await h.DescribeChainAsync()).ShouldBe(expected);
    }

    // --- Targets that fail ---

    // Whatever fails at whichever kind of call ends the pass and stops nothing for good, the gate holds, and the next pass goes on.
    [TestMethod]
    [DataRow(FakeBackupOperation.OpenWriter)]
    [DataRow(FakeBackupOperation.OpenRead)]
    [DataRow(FakeBackupOperation.List)]
    [DataRow(FakeBackupOperation.Put)]
    [DataRow(FakeBackupOperation.Flush)]
    [DataRow(FakeBackupOperation.Commit)]
    public async Task CallThatFails_WithAnyError_EndsThePass_HoldsTheGate_AndIsMadeAgainByTheNextRun(object operation)
    {
        var failing = (FakeBackupOperation)operation;
        await using var h = await CreateAsync();
        ArrangeRepository(h);
        h.SealBase();
        h.MaxBatchGroups = 4;
        h.WriteBase();
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        string expected = await h.DescribeChainAsync();
        int cases = 0;

        foreach (var kind in Enum.GetValues<BackupTargetErrorKind>())
        {
            // A chain.info that is not found is a chain that is new.
            if (failing is FakeBackupOperation.OpenRead && kind is BackupTargetErrorKind.NotFound)
                continue;

            // The first calls of the kind: BaseThatEndsAtAnyOfItsCalls has an end at every one.
            for (int skip = 0; skip < 3; skip++)
            {
                var failure = new FakeBackupFailure(failing, kind) { Skip = skip, Times = 2 };

                try
                {
                    failure.Validate();
                }
                catch (ArgumentException)
                {
                    break;
                }

                h.ClearBase(new FakeBackupTarget(skip), hasBegun: true);
                h.Fake.Fail(failure);
                await h.OpenOwnerAsync();
                var status = await h.PassAsync();

                // The base makes no more calls of the kind.
                if (status.State is BackupTargetState.UpToDate)
                    break;

                string at = $"{failing} {kind} {skip}";
                status.State.ShouldBe(BackupTargetState.Failed, at);
                status.Failure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(kind, at);

                // The base is complete, and the pass goes on as over any chain.
                if (h.HasCursor)
                    break;

                (h.HasCursor, h.HasBase).ShouldBe((false, true), at);
                h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull(at);
                h.Owner.BackupTargets.IsWorkDue.ShouldBeTrue(at);
                cases++;

                // The second failure is gone with the target that is asked in vain once more.
                await h.PassAsync();
                await h.ShouldSucceedAsync(because: at);
                (await h.DescribeChainAsync()).ShouldBe(expected, at);
            }
        }

        cases.ShouldBeGreaterThan(5);
        TestContext.WriteLine($"{failing}: {cases} cases.");
    }

    // --- The repository while the base is made ---

    // A shard that is listed and gone is a volume that went away, and no repository without those files.
    [TestMethod]
    public async Task ShardThatGoesDuringTheWalk_FailsThePass_AndTheBaseIsNotComplete()
    {
        await using var h = await CreateAsync();
        h.AddToBase(0x0101, "$main.txt=one");
        h.AddToBase(0x0102, "$main.txt=two");
        h.SealBase();
        h.WriteBase();
        h.MaxBatchGroups = 1;
        await h.OpenOwnerAsync();
        var shard = h.Layout.GetGroupDirectory(h.Base.Keys.Last()).ParentDirectory!;
        string away = shard.PathExport.TrimEnd('\\', '/') + "-away";

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put && !Directory.Exists(away))
                Directory.Move(shard.PathExport, away);

            return Task.CompletedTask;
        };

        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeAssignableTo<IOException>();
        h.HasCursor.ShouldBeFalse();
        (await h.ReadInfoAsync()).AsOf.ShouldBeNull();

        h.Fake.Calling = null;
        Directory.Move(away, shard.PathExport);
        await h.ShouldSucceedAsync();
        GroupsOf(await h.ReadChainAsync()).Count.ShouldBe(2);
    }

    // The session ends while the target has the base in a call. The pass that comes back late writes nothing in the repository, and no group whose state it cannot
    // know goes to the chain.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SessionThatEndsDuringTheWalk_EndsTheBase_AndTheNextSessionGoesOnWithIt(bool hasLateToken)
    {
        await using var h = await CreateAsync();

        for (ushort i = 1; i <= 6; i++)
            h.AddToBase(i, $"$main.txt={i}");

        h.SealBase();
        h.WriteBase();
        h.MaxBatchGroups = 1;
        h.HasLateToken = hasLateToken;
        await h.OpenOwnerAsync();
        var called = new TaskCompletionSource();
        var goesOn = new TaskCompletionSource();
        int puts = 0;

        h.Fake.Calling = async call =>
        {
            if (call.Operation is FakeBackupOperation.Put && ++puts is 2)
            {
                called.SetResult();
                await goesOn.Task;
            }
        };

        h.CompleteRun(1);
        await called.Task.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        goesOn.SetResult();
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

        (h.HasCursor, h.HasBase).ShouldBe((false, true));
        h.Fake.Calling = null;

        // The pass of this run starts once the cancelled one has returned.
        h.CompleteRun(1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Status.State is BackupTargetState.UpToDate);
        GroupsOf(await h.ReadChainAsync()).Count.ShouldBe(6);
        puts.ShouldBe(2);
    }

    // --- The same checks as in an apply ---

    // An attempt that ends says nothing of the damage that it found, since the next one finds it again, and the one that is complete says it once. A group with
    // nothing in it can be what a failed add left, whose transaction has a deletion of the file: the journal says which.
    [TestMethod]
    public async Task DamageOfTheRepository_IsReportedOnce_AndWhatAFailedAddLeftIsNone()
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=one");
        h.SetGroup(File(2), RepoGroupPlace.Files, "a.png=1");
        h.SetGroup(File(3), RepoGroupPlace.Files);
        h.SetGroup(File(4), RepoGroupPlace.Files);
        h.SetGroup(File(5), RepoGroupPlace.Files);
        h.AddToBase(6, "$main.txt=six");
        h.SealBase();
        h.WriteBase();
        var tx = JournalTransactionId.Create();
        var time = RepoOwnerTestHarness.StartTime.UtcDateTime;
        System.IO.File.WriteAllBytes(
            JournalFileName.Segment(1000).GetFile(h.Layout.Journal.Directory).PathExport,
            JournalReaderTestHarness.Content(
                JournalSegmentLine.Add(tx, File(4)), JournalSegmentLine.Delete(tx, File(4)), JournalSegmentLine.Staged(tx), JournalSegmentLine.Committed(tx, time)));
        System.IO.File.WriteAllBytes(
            new JournalLostFileName(JournalTransactionId.Create(), time, isReported: true).GetFile(h.Layout.Journal.LostDirectory).PathExport,
            RepoHousekeepingTestHarness.RecordContent([JournalLine.Add(File(5)), JournalLine.Delete(File(5))]));
        await h.OpenOwnerAsync();

        h.Fake.Fail(new(FakeBackupOperation.Flush, BackupTargetErrorKind.Unreachable));
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        DrainDamage(h).ShouldBeEmpty();

        await h.ShouldSucceedAsync();
        DrainDamage(h).ShouldBe([(File(2), RepoGroupDamageKind.MissingMainFile), (File(3), RepoGroupDamageKind.MissingMainFile)]);
        h.Status.FilesLeftOut.ShouldBe(2);
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([File(1), File(6)]);
    }

    // An earlier attempt has left data files that the chain does not read their variants from. One has the content of the repository, and one has another of the
    // same length: that one is put again, and the first is not.
    [TestMethod]
    public async Task DataFileOfAnEarlierAttempt_WhoseVariantIsNotReadFromIt_IsComparedWithThatOfTheRepository()
    {
        await using var h = await CreateAsync();
        string marker = RepoGroupEntryName.DeleteMarker("thumb", 0);
        h.AddToBase(1, "$main.txt=one", "thumb.png=same");
        h.AddToBase(2, "$main.txt=two", "thumb.png=mine");
        h.SealBase();
        h.ClearBase(new FakeBackupTarget(1) { KeepsChecksums = true }, hasBegun: true);
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = _manifestKey });
        await h.OpenOwnerAsync();
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);

        h.Fake.SetObject(h.Address, $"{BackupChainLayout.GetGroupKey(File(2))}/thumb.png", "text"u8.ToArray());

        foreach (ushort shard in new ushort[] { 1, 2 })
            h.Fake.SetObject(h.Address, $"{BackupChainLayout.GetGroupKey(File(shard))}/{marker}", []);

        var puts = new List<string>();
        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put)
                puts.Add(call.Key!);

            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        puts.ShouldBe([$"{BackupChainLayout.GetGroupKey(File(2))}/thumb.png"]);
        Show(await h.ReadChainAsync()).Values.ShouldBe(["$main.txt=one thumb.png=same", "$main.txt=two thumb.png=mine"]);
    }

    // A variant changes after its group was listed and before it is copied, with another file and with the same name again: the group is listed again.
    [TestMethod]
    [DataRow("a@1.png=new")]
    [DataRow("a.png=new")]
    [DataRow("a.png=newer")]
    public async Task VariantThatChangesBetweenItsListingAndItsCopy_IsCopiedAsItIsThen(string changed)
    {
        await using var h = await CreateAsync();
        h.AddToBase(1, "$main.txt=one");
        h.AddToBase(2, "$main.txt=two", "a.png=old");
        h.SealBase();
        h.WriteBase();
        await h.OpenOwnerAsync();
        bool isChanged = false;

        h.Fake.Calling = call =>
        {
            if (!isChanged && call.Operation is FakeBackupOperation.Put)
            {
                isChanged = true;
                h.SetGroup(File(2), RepoGroupPlace.Files, "$main.txt=two", changed);
                var file = h.Layout.GetGroupDirectory(File(2)).CombineFile(changed.Split('=')[0], PathOptions.None);
                System.IO.File.SetLastWriteTimeUtc(file.PathExport, new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }

            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        isChanged.ShouldBeTrue();
        Show(await h.ReadChainAsync())[File(2)].ShouldBe($"$main.txt=two {changed}");
    }

    // --- What costs calls ---

    // The groups are in the chain without a marker, as those of files that became indeterminate after an earlier attempt had copied them. As many markers as a batch
    // has groups are flushed together, and not every one that the repository has.
    [TestMethod]
    public async Task MarkersOfGroupsThatAreInTheChain_AreFlushedInBatches()
    {
        await using var h = await CreateAsync();

        for (ushort i = 1; i <= 5; i++)
            h.AddToBase(i, $"$main.txt={i}");

        h.SealBase();
        h.WriteBase();
        h.MaxBatchGroups = 2;
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { Key = _manifestKey });
        await h.OpenOwnerAsync();
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);

        var lost = new JournalLostFileName(JournalTransactionId.Create(), RepoOwnerTestHarness.StartTime.UtcDateTime, isReported: true);
        System.IO.File.WriteAllBytes(
            lost.GetFile(h.Layout.Journal.LostDirectory).PathExport,
            RepoHousekeepingTestHarness.RecordContent([.. h.Base.Keys.Select(JournalLine.Delete)]));

        var calls = new List<FakeBackupOperation>();
        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Flush)
                calls.Add(call.Operation);

            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        const FakeBackupOperation Put = FakeBackupOperation.Put;
        const FakeBackupOperation Flush = FakeBackupOperation.Flush;
        calls.ShouldBe([Put, Put, Flush, Put, Put, Flush, Put, Flush]);
        MarkersOf(await h.ReadChainAsync()).ShouldBe(h.Base.Keys, ignoreOrder: true);
    }

    // --- What the tests arrange ---

    // A group of every kind there is, and what the chain has to hold of each.
    private static Dictionary<Guid, string> ArrangeRepository(BackupApplyTestHarness h)
    {
        var expected = new Dictionary<Guid, string>();
        string brokenAlias = RepoGroupEntryName.Alias("b", 0, "x", 0, ".png");

        // Live, with a variant that is retired; and with a data file that is there only for an alias.
        Add(1, "$main.txt=main a.png=1 " + _aliasToA, "$main.txt=main", "a.png=1", _aliasToA, "c.png=3", RepoGroupEntryName.DeleteMarker("c", 0));
        Add(2, $"$main.txt=two {RepoGroupEntryName.DeleteMarker("a", 0)} a.png=1 {_aliasToA}", "$main.txt=two", "a.png=1", RepoGroupEntryName.DeleteMarker("a", 0), _aliasToA);

        // Deleted: stuck in the files directory, and moved out of it.
        Add(3, null, "$main.txt=stuck", "$deleted");
        h.SetGroup(File(4), RepoGroupPlace.Retained, "$main.txt=retained");

        // Indeterminate, by a lost file that a run has reported and one that it has not. The third file that they list is deleted.
        Add(5, "$main.txt=perhaps", "$main.txt=perhaps");
        Add(6, "$main.txt=deleted?", "$main.txt=deleted?");
        WriteLostFile(isReported: false, JournalLine.Add(File(5)), JournalLine.Delete(File(4)));
        WriteLostFile(isReported: true, JournalLine.Delete(File(6)));

        // Damaged: an alias without its file, two main files, none.
        Add(7, "$main.txt=damaged", "$main.txt=damaged", brokenAlias);
        Add(8, "$main.png=22 $main.txt=1", "$main.txt=1", "$main.png=22");
        Add(9, null, "a.png=1");

        // What a tidy has not removed yet.
        Add(10, "$main.txt=ten a@1.png=new", "$main.txt=ten", "a.png=old", "a@1.png=new");
        Add(0x0a01, "$main.txt=" + new string('x', 300), "$main.txt=" + new string('x', 300));

        // Nothing that the repository knows.
        h.Layout.FilesDirectory.CombineDirectory("zz/00", PathFormat.Universal).Create();
        h.Layout.FilesDirectory.CombineDirectory($"00/02/{File(1)}", PathFormat.Universal).Create();
        h.Layout.FilesDirectory.CombineDirectory("00/02/something", PathFormat.Universal).Create();
        System.IO.File.WriteAllText(h.Layout.FilesDirectory.CombineFile("a file", PathOptions.None).PathExport, "of somebody");

        return expected;

        void Add(ushort shard, string? inChain, params string[] files)
        {
            h.SetGroup(File(shard), RepoGroupPlace.Files, files);

            if (inChain is not null)
                expected.Add(File(shard), inChain);
        }

        void WriteLostFile(bool isReported, params JournalLine[] lines)
        {
            var name = new JournalLostFileName(JournalTransactionId.Create(), RepoOwnerTestHarness.StartTime.UtcDateTime, isReported);
            string path = name.GetFile(h.Layout.Journal.LostDirectory).PathExport;
            System.IO.File.WriteAllBytes(path, RepoHousekeepingTestHarness.RecordContent(lines));
        }
    }

    // What two runs have sealed since: a file of the base that is deleted, one that is new and deleted already, one that is unresolved, a variant, and the end of
    // what was unresolved before.
    private static void SealChanges(BackupApplyTestHarness h)
    {
        h.SetGroup(File(10), RepoGroupPlace.Retained, "$main.txt=ten", "a@1.png=new");
        h.SetGroup(File(12), RepoGroupPlace.Retained, "$main.txt=short-lived");
        h.SetGroup(File(13), RepoGroupPlace.Files, "$main.txt=unresolved");

        h.Seal(ChangeSetLine.Deleted(File(10)), ChangeSetLine.Deleted(File(12)), ChangeSetLine.Indeterminate(File(13)));
        h.Seal(ChangeSetLine.Resolved(File(6)), ChangeSetLine.VariantChanged(File(1), "a"));
    }

    private static List<(Guid File, RepoGroupDamageKind Kind)> DrainDamage(BackupApplyTestHarness h)
    {
        var notices = RepoOwnerTestHarness.DrainNotices(h.Owner).Where(n => n.Kind is RepoOwnerNoticeKind.DamagedGroup);
        return notices.Select(n => (n.GroupDamage!.Value.FileId.Guid, n.GroupDamage!.Value.Kind)).ToList();
    }

    private static Dictionary<Guid, string> Show(SortedDictionary<string, string> chain)
    {
        return GroupsOf(chain).ToDictionary(g => g.Key, g => BackupGroupCopyCheck.Show(g.Value));
    }

    // What has to be true of the chain and the repository wherever a pass that makes a base ends. Returns whether the chain is complete and the cursor missing.
    //
    // The groups that were there at the base and are deleted since are the exception: the walk that comes after their deletion does not see them.
    private static async Task<bool> CheckInterruptedAsync(BackupApplyTestHarness h, SortedDictionary<string, string> complete, string at)
    {
        var chain = await h.ReadChainAsync();
        BackupChainInterruptionTests.CheckAliases(GroupsOf(chain), at);
        var info = chain.TryGetValue(InfoKey, out string? text) ? ParseInfo(text) : null;
        long newest = BackupsOf(chain).Where(b => b.EndsWith(".manifest", StringComparison.Ordinal))
            .Select(b => long.Parse(b.Split('.')[0], CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();

        if (h.HasCursor)
        {
            info.ShouldNotBeNull(at).AsOf.ShouldNotBeNull(at);
            newest.ShouldBeGreaterThanOrEqualTo(1, at);
        }
        else
        {
            h.HasBase.ShouldBeTrue(at);
            h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull(at);
            newest.ShouldBeLessThanOrEqualTo(1, at);
        }

        if (info?.AsOf is null)
            return false;

        // It says that it can be restored from, so it has every file and every marker of the base.
        newest.ShouldBeGreaterThanOrEqualTo(1, at);
        var groups = Show(chain);

        foreach (var (file, group) in Show(complete).Where(g => !h.Layout.GetRetainedGroupDirectory(g.Key).Exists))
            groups.ShouldContainKeyAndValue(file, group, at);

        if (!h.HasCursor)
            MarkersOf(chain).ShouldBe(MarkersOf(complete), at);

        return !h.HasCursor;
    }
}
