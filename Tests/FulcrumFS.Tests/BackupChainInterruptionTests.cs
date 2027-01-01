using System.Globalization;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What an apply leaves that something ended at one of its calls to the target, and what the next pass makes of it: the same chain that an apply comes to which
// nothing has interrupted. And the answers that a target can give in between: a conflict, a source file that goes, a deletion that is refused.
[PrefixTestClass]
public sealed class BackupChainInterruptionTests
{
    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // --- An end at every call ---

    [TestMethod]
    [DataRow("crash")]
    [DataRow("lease")]
    [DataRow("unreachable")]
    [DataRow("lost answer")]
    [DataRow("late")]
    [DataRow("lease afterwards")]
    [DataRow("space")]
    public async Task ApplyThatEndsAtAnyOfItsCalls_IsGoneOnWithToTheSameEnd(string what)
    {
        await using var h = await CreateAsync();
        h.MaxBatchGroups = 3;
        Arrange(h);

        await h.MakeBaseAsync(new FakeBackupTarget(0));
        int calls = 0;

        h.Fake.Calling = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        int count = calls;
        string expected = await h.DescribeChainAsync();

        // Otherwise the history does not need what this test is about.
        count.ShouldBeGreaterThan(50);
        int interrupted = 0;

        for (int end = 1; end <= count; end++)
        {
            // Another seed each time: what was not flushed is there afterwards or not, and can be seen early or late.
            string at = $"{what} at the call {end}";
            await h.MakeBaseAsync(new FakeBackupTarget(end));
            calls = 0;
            FakeBackupCall? ended = null;

            h.Fake.Calling = call =>
            {
                if (++calls != end)
                    return Task.CompletedTask;

                ended = call;
                End(h, call, what);
                return Task.CompletedTask;
            };

            await h.OpenOwnerAsync();
            var status = await h.PassAsync();
            h.Fake.Calling = null;
            at += $", {ended?.Operation} {ended?.Key}";

            await CheckInterruptedAsync(h, at);

            if (status.State is not BackupTargetState.UpToDate)
            {
                interrupted++;
                status.State.ShouldBe(BackupTargetState.Failed, $"{at}: {status.Failure}");
            }

            // The next run comes to the same instance or to another one.
            if (end % 2 is 0)
                await h.OpenOwnerAsync();

            await h.ShouldSucceedAsync(because: at);
            (await h.DescribeChainAsync()).ShouldBe(expected, at);
            h.TempEntries.ShouldBeEmpty(at);
        }

        // A target can only be out of space where something is written, and only what is written can be carried out before the lease is found to be lost.
        interrupted.ShouldBeGreaterThan(what is "space" or "lease afterwards" ? count / 4 : count - 3);
    }

    // Two ends one after another, the second in what the pass after the first one does.
    [TestMethod]
    public async Task ApplyThatEndsAgainAndAgain_ComesToTheSameEnd()
    {
        await using var h = await CreateAsync();
        h.MaxBatchGroups = 2;
        Arrange(h);
        await h.MakeBaseAsync(new FakeBackupTarget(0));
        await h.ApplyAllAsync();
        string expected = await h.DescribeChainAsync();

        string[] kinds = ["crash", "lease", "unreachable", "lost answer", "late", "lease afterwards", "space"];

        for (int seed = 1; seed <= 30; seed++)
        {
            var random = new Random(seed);
            bool repeatsPuts = seed % 2 is 0;
            int pageLength = 1 + (seed % 3);

            // Some of them hold the apply to what the remote backup service allows.
            await h.MakeBaseAsync(new FakeBackupTarget(seed)
            {
                RepeatsPuts = repeatsPuts, PageLength = pageLength, YieldsCalls = seed % 4 is 0, IsWriteOnce = seed % 3 is 0,
            });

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
                        End(h, call, what);
                    }

                    return Task.CompletedTask;
                };

                await h.PassAsync();
                h.Fake.Calling = null;
                await CheckInterruptedAsync(h, $"seed {seed}: {string.Join("; ", ends)}");
            }

            string because = $"seed {seed}: {string.Join("; ", ends)}";
            await h.ShouldSucceedAsync(because: because);
            (await h.DescribeChainAsync()).ShouldBe(expected, because);
            h.Fake.RefusedCalls.ShouldBeEmpty(because);
        }
    }

    // The deletion of a marker whose answer says that nobody knows what became of it: the marker is there, is gone, or goes later.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task KeyWhoseDeletionHasAnUnknownOutcome_FailsThePass_AndIsDeletedByTheNextOne(bool isCarriedOut, bool isLate)
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync();

        h.Fake.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.Unreachable)
        {
            Key = BackupChainLayout.GetIndeterminateKey(File(4)), IsCarriedOut = isCarriedOut, IsLate = isLate,
        });

        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
        (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(2));

        await h.ShouldSucceedAsync();
        MarkersOf(await h.ReadChainAsync()).ShouldBe([File(8)]);
    }

    // A session that ends when a commit has just been carried out: the pass is cancelled and does not get to know of it.
    [TestMethod]
    [DataRow("backups/0000000002.plan")]
    [DataRow("backups/0000000002.manifest")]
    [DataRow("chain.info")]
    public async Task PassThatIsCancelledAfterACommitWasCarriedOut_IsGoneOnWithToTheSameEnd(string key)
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync(new FakeBackupTarget(0));
        await h.ApplyAllAsync();
        string expected = await h.DescribeChainAsync();

        await h.MakeBaseAsync(new FakeBackupTarget(1));
        await h.OpenOwnerAsync();

        var failure = new FakeBackupFailure(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable)
        {
            Key = key, IsCarriedOut = true, WaitsForCancellation = true,
        };

        h.Fake.Fail(failure);
        h.CompleteRun(3);
        await failure.CarriedOut.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        await h.Owner.DisposeAsync();

        h.ReadCursor().AsOf.ShouldBe(Reference(1));
        await h.OpenOwnerAsync();

        // The cancelled pass gives the chain up in its own time.
        while ((await h.PassAsync()).Failure is BackupTargetException { Kind: BackupTargetErrorKind.LeaseHeld })
            await Task.Delay(10, TestContext.CancellationToken);

        h.Status.State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");
        (await h.DescribeChainAsync()).ShouldBe(expected);
    }

    // After the end of a process nobody can tell at first that its lease is abandoned. The runs until then are refused, and the one after a period goes on.
    [TestMethod]
    public async Task ApplyAfterACrash_OnATargetWhoseLeaseHasToBeWatched_GoesOnAfterAPeriod()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync(new FakeBackupTarget(1, h.Repo.Time) { LeasePeriod = TimeSpan.FromMinutes(1), WatchesLease = true });

        h.Fake.Calling = call =>
        {
            if (call is { Operation: FakeBackupOperation.Commit, Key: "backups/0000000002.manifest" })
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<FakeBackupCrashException>();
        h.Fake.Calling = null;

        // The period begins with the first refusal and not with the crash.
        h.Repo.Time.Advance(TimeSpan.FromHours(1));

        for (int i = 0; i < 2; i++)
        {
            (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
            h.Repo.Time.Advance(TimeSpan.FromSeconds(30));
        }

        await h.ShouldSucceedAsync();
    }

    // The byte total counts what the chain came to hold, whichever attempt has brought it, and also where the groups are not what they were any more when the
    // apply is gone on with: files with a record and without one, that grow, shrink and go.
    [TestMethod]
    public async Task ByteTotal_IsExact_WhereverAnApplyEndsAndWhateverChangesBeforeItIsGoneOnWith()
    {
        await using var h = await CreateAsync();
        h.MaxBatchGroups = 2;
        var grows = h.AddToBase(1, "$main.txt=main", "a.png=1");
        var shrinks = h.AddToBase(2, "$main.txt=main", "a.png=" + new string('x', 100));
        var added = File(3);
        var addedAndHeld = h.AddToBase(4, "$main.txt=main");
        var deleted = File(5);
        var goes = h.AddToBase(6, "$main.txt=main");
        var lost = File(7);

        h.Seal(
            ChangeSetLine.VariantChanged(grows, "a"),
            ChangeSetLine.VariantChanged(shrinks, "a"),
            ChangeSetLine.Added(added),
            ChangeSetLine.Added(addedAndHeld),
            ChangeSetLine.Deleted(deleted),
            ChangeSetLine.VariantChanged(goes, "a"),
            ChangeSetLine.Added(lost));

        h.Seal(ChangeSetLine.VariantChanged(grows, "a"), ChangeSetLine.VariantChanged(added, "a"));

        int calls = 0;
        int count = int.MaxValue;

        for (int end = 1; end <= count; end++)
        {
            string at = $"call {end}";
            Set(10);
            await h.MakeBaseAsync(new FakeBackupTarget(end));
            calls = 0;

            h.Fake.Calling = call =>
            {
                if (++calls == end)
                    End(h, call, "crash");

                return Task.CompletedTask;
            };

            await h.OpenOwnerAsync();
            count = (await h.PassAsync()).State is BackupTargetState.UpToDate ? end : int.MaxValue;
            h.Fake.Calling = null;

            // A second end, with the groups changed again before it.
            Set(1000);
            int puts = end % 4;

            h.Fake.Calling = call =>
            {
                if (call.Operation is FakeBackupOperation.Put && puts-- is 0)
                    End(h, call, "crash");

                return Task.CompletedTask;
            };

            await h.PassAsync();
            h.Fake.Calling = null;
            Set(3);
            h.RemoveGroup(lost);
            h.RemoveGroup(goes);
            await h.ShouldSucceedAsync(because: at);

            var chain = await h.ReadChainAsync();
            long bytes = (await h.ReadInfoAsync()).Bytes;
            bytes.ShouldBe(GroupsOf(chain).Values.Sum(Size), at);
            (bytes - h.Base.Values.Sum(Size)).ShouldBe(ManifestOf(chain, 2).BytesChange + ManifestOf(chain, 3).BytesChange, at);
        }

        calls.ShouldBeGreaterThan(30);

        void Set(int length)
        {
            string content = new('y', length);
            h.SetGroup(grows, RepoGroupPlace.Files, "$main.txt=main", "a@1.png=" + content, "b.png=" + content);
            h.SetGroup(shrinks, RepoGroupPlace.Files, "$main.txt=main", "a@1.png=" + content);
            h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=added", "a.png=" + content);
            h.SetGroup(addedAndHeld, RepoGroupPlace.Files, "$main.txt=main", "a.png=" + content);
            h.SetGroup(deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "a.png=" + content);
            h.SetGroup(goes, RepoGroupPlace.Files, "$main.txt=main", "a.png=" + content);
            h.SetGroup(lost, RepoGroupPlace.Files, "$main.txt=lost", "a.png=" + content);
        }
    }

    // On the file system, where a process can end anywhere: the writer is stopped by a source file that cannot be opened, at each file in turn, and what it had
    // put stays as it is.
    [TestMethod]
    public async Task FileSystemTarget_ApplyThatEndsAtAnySourceFile_IsGoneOnWithToTheSameEnd()
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that nothing else can read it");

        await using var h = await CreateAsync(isFileSystem: true);
        Arrange(h);
        await h.MakeBaseAsync();
        await h.ApplyAllAsync();
        string expected = await h.DescribeChainAsync();

        var files = new[] { h.Layout.FilesDirectory, h.Layout.RetainedDirectory }
            .SelectMany(d => Directory.GetFiles(d.PathExport, "*", SearchOption.AllDirectories)).Where(f => new FileInfo(f).Length > 0).ToList();

        int failed = 0;

        foreach (string file in files)
        {
            await h.ClearChainAsync();
            await h.MakeBaseAsync();

            // Only this pass waits for no longer than it has to.
            h.AccessWait = TimeSpan.FromMilliseconds(100);
            await h.OpenOwnerAsync();

            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                failed += (await h.PassAsync()).State is BackupTargetState.Failed ? 1 : 0;
                await CheckInterruptedAsync(h, $"{file}: {h.Status.Failure}");
            }

            h.AccessWait = null;
            await h.OpenOwnerAsync();
            await h.ShouldSucceedAsync(because: file);
            (await h.DescribeChainAsync()).ShouldBe(expected, file);
        }

        failed.ShouldBeGreaterThan(5);
    }

    // Changes that need every stage of a copy, records of every kind, markers that come and go, and more groups than a batch has.
    private static void Arrange(BackupApplyTestHarness h)
    {
        string aliasToA = RepoGroupEntryName.Alias("b", 0, "a", 0, ".png");
        var replaced = h.AddToBase(1, "$main.txt=main", "a.png=1", aliasToA, "c.png=333");
        var deleted = h.AddToBase(2, "$main.txt=deleted");
        var untouched = h.AddToBase(3, "$main.txt=untouched");
        var resolved = File(4);
        var added = File(5);
        var retired = h.AddToBase(
            6, "$main.txt=main", "a.png=1", "d.png=4", RepoGroupEntryName.DeleteMarker("d", 0), RepoGroupEntryName.Alias("e", 0, "d", 0, ".png"));
        var shortLived = File(7);

        // The numbering of "a" has begun again, so its file gets other content of the same length under the aliases of variants that are other things by now.
        var again = h.AddToBase(
            9,
            "$main.txt=main",
            "a.png=1",
            aliasToA,
            RepoGroupEntryName.Alias("c", 0, "a", 0, ".png"),
            "d.png=4",
            RepoGroupEntryName.Alias("d", 1, "a", 0, ".png"));
        var perhaps = File(8);

        h.SetGroup(resolved, RepoGroupPlace.Files, "$main.txt=resolved");
        h.SetGroup(perhaps, RepoGroupPlace.Files, "$main.txt=perhaps");
        h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=added", "a.png=1", RepoGroupEntryName.DeleteMarker("a", 0), aliasToA);
        h.SetGroup(deleted, RepoGroupPlace.Retained, "$main.txt=deleted", "a.png=new");
        h.SetGroup(shortLived, RepoGroupPlace.Retained, "$main.txt=short");
        h.SetGroup(replaced, RepoGroupPlace.Files, "$main.txt=main", "a@1.png=22", RepoGroupEntryName.Alias("c", 1, "a", 1, ".png"));
        h.SetGroup(retired, RepoGroupPlace.Files, "$main.txt=main", "e@1.jpg=5");
        h.SetGroup(again, RepoGroupPlace.Files, "$main.txt=main", "a.png=2", "c@1.png=3");

        h.Seal(ChangeSetLine.Indeterminate(resolved), ChangeSetLine.Indeterminate(perhaps), ChangeSetLine.VariantChanged(replaced, "a"));

        h.Seal(
            ChangeSetLine.Added(added),
            ChangeSetLine.Resolved(resolved),
            ChangeSetLine.Deleted(deleted),
            ChangeSetLine.VariantChanged(deleted, "a"),
            ChangeSetLine.Deleted(shortLived),
            ChangeSetLine.VariantChanged(replaced, "c"),
            ChangeSetLine.VariantChanged(retired, "a"),
            ChangeSetLine.VariantChanged(retired, "d"),
            ChangeSetLine.VariantChanged(retired, "e"),
            ChangeSetLine.VariantChanged(again, "a"),
            ChangeSetLine.VariantChanged(again, "b"),
            ChangeSetLine.VariantChanged(again, "c"),
            ChangeSetLine.VariantChanged(again, "d"));

        h.Base.ShouldContainKey(untouched);
    }

    internal static void End(BackupApplyTestHarness h, FakeBackupCall call, string what) => End(h.Fake, h.Address, call, what);

    internal static void End(FakeBackupTarget target, BackupChainAddress chain, FakeBackupCall call, string what)
    {
        switch (what)
        {
            case "crash":
                if (call.Operation is FakeBackupOperation.OpenWriter)
                    throw new FakeBackupCrashException();

                target.CrashWriter(chain);
                break;
            case "lease" when call.Operation is not FakeBackupOperation.OpenWriter:
                target.TakeLeaseAway(chain);
                break;
            case "space":
                if (call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit)
                    target.Fail(new(call.Operation, BackupTargetErrorKind.OutOfSpace));

                break;
            case "lease afterwards":
                if (call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit or FakeBackupOperation.Delete)
                    target.Fail(new(call.Operation, BackupTargetErrorKind.LeaseLost) { IsCarriedOut = true });

                break;
            default:
                bool isLate = what is "late" && call.Operation is FakeBackupOperation.Put or FakeBackupOperation.Commit or FakeBackupOperation.Delete;
                target.Fail(new(call.Operation, BackupTargetErrorKind.Unreachable) { IsCarriedOut = what is "lost answer", IsLate = isLate });
                break;
        }
    }

    // What has to be true of a chain wherever an apply ends.
    private static async Task CheckInterruptedAsync(BackupApplyTestHarness h, string at)
    {
        var chain = await h.ReadChainAsync();
        var groups = GroupsOf(chain);
        long cursor = h.ReadCursor().AsOf.Run;
        long asOf = (await h.ReadInfoAsync()).AsOf!.Value.Run;
        long newest = BackupsOf(chain).Where(b => b.EndsWith(".manifest", StringComparison.Ordinal)).Max(RunOf);

        // The cursor only lags, by no more than one change set, and so does chain.info after the manifest.
        (asOf - cursor).ShouldBeInRange(0, 1, at);
        (newest - asOf).ShouldBeInRange(0, 1, at);

        // No alias names a file that the chain does not hold, and nothing is read from it that is the content of something else.
        CheckAliases(groups, at);
        CheckContents(h, groups, at);

        // Nothing is in the chain that neither the base nor a plan or a manifest names.
        var recorded = BackupsOf(chain).SelectMany(b => ParseManifest(chain[$"backups/{b}"]).Lines)
            .Where(l => l.Kind is ManifestLineKind.Added).Select(l => l.FileGuid).ToHashSet();

        groups.Keys.Where(f => !h.Base.ContainsKey(f)).ShouldAllBe(f => recorded.Contains(f), at);

        // Every group that a manifest gives a size has that size, and every file that it reports as unresolved is marked.
        foreach (var line in ManifestOf(chain, newest).Lines.Where(l => l.Kind is not ManifestLineKind.Resolved && newest > 1))
            groups[line.FileGuid].Files.Values.Sum(c => c.Length).ShouldBe((int)line.Bytes, at);

        if (newest is 2)
            MarkersOf(chain).ShouldBe([File(4), File(8)], at);

        static long RunOf(string name) => long.Parse(name.Split('.')[0], CultureInfo.InvariantCulture);
    }

    // What a restore gets of each variant if the repository is lost now: what the base has of it, what the repository has of it, or nothing.
    private static void CheckContents(BackupApplyTestHarness h, Dictionary<Guid, BackupGroupModel> groups, string at)
    {
        var none = BackupGroupModel.Create();

        foreach (var (file, group) in groups)
        {
            var start = h.Base.GetValueOrDefault(file, none);

            foreach (string variantId in group.Variants())
            {
                BackupGroupView.FindProblemAtStop(h.Groups[file].Files, start.Files, group.Files, variantId)
                    .ShouldBeNull($"{variantId} in {BackupGroupCopyCheck.Show(group)}; {at}");
            }

            foreach (var (name, content) in start.Files.Where(f => BackupGroupView.IsMain(f.Key)))
                group.Files.ShouldContainKeyAndValue(name, content, at);
        }
    }

    internal static void CheckAliases(Dictionary<Guid, BackupGroupModel> groups, string at)
    {
        foreach (var group in groups.Values)
        {
            foreach (var alias in group.Files.Keys.Select(RepoGroupEntry.Parse).Where(e => e.Kind is RepoGroupEntryKind.Alias))
                group.Files.ShouldContainKey(alias.AliasTarget!, at);
        }
    }

    // --- Conflicts ---

    // A commit whose answer was lost on the way to the target's own second try, which then finds the object there: at every plan, manifest and chain.info.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConflictWithOnesOwnCommit_IsSettledByReadingBack(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        Arrange(h);
        await h.MakeBaseAsync();
        await h.ApplyAllAsync();
        string expected = await h.DescribeChainAsync();

        await h.ClearChainAsync();
        await h.MakeBaseAsync();
        var target = new RepeatingBackupTarget(h.Target);
        h.Target = target;
        await h.ApplyAllAsync();

        target.Conflicts.ShouldBe(
        [
            "backups/0000000002.plan", "backups/0000000002.manifest", "chain.info",
            "backups/0000000003.plan", "backups/0000000003.manifest", "chain.info",
        ]);

        (await h.DescribeChainAsync()).ShouldBe(expected);
    }

    // A conflict after which nothing is there says that nothing stands in the way.
    [TestMethod]
    [DataRow("backups/0000000002.plan")]
    [DataRow("backups/0000000002.manifest")]
    public async Task ConflictWithAnObjectThatIsGone_IsCommittedAgain(string key)
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync();
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Conflict) { Key = key, Times = 2 });
        await h.ApplyAllAsync();

        // Not without an end.
        await h.MakeBaseAsync(new FakeBackupTarget(1));
        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Conflict) { Key = key, Times = 3 });
        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.Conflict);
        await h.ShouldSucceedAsync();
    }

    [TestMethod]
    public async Task ConflictWithTheCommitOfAnotherWriter_EndsTheApply_AndAtAPlanOrAManifestStopsTheTarget()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        var foreign = new ManifestHeader(h.Address.ChainId, new ChangeSetReference(2, Guid.NewGuid()), 2, Reference(1), Times(2));

        // At a plan: the chain has another history, now and at the next run. Nothing was copied.
        await StartAsync(1, BackupChainLayout.GetPlanKey(2), RestoreTestHarness.Write(foreign, [], isPlan: true));
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>();
        h.Fake.Calling = null;
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>();
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe(h.Base.Keys, ignoreOrder: true);

        // At a manifest it is the same.
        await StartAsync(2, BackupChainLayout.GetManifestKey(2), RestoreTestHarness.Write(foreign, []));
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>();
        h.Fake.Calling = null;
        (await h.ShouldStopAsync()).ShouldBeOfType<BackupTargetStoppedException>();
        (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(1));

        // At chain.info: the pass changes nothing more, and the check of the next one decides.
        var info = (await h.ReadInfoAsync()) with { Bytes = 5 };
        await StartAsync(3, BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.Conflict);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(5);
        h.ReadCursor().AsOf.ShouldBe(Reference(1));
        h.Fake.Calling = null;
        await h.ShouldSucceedAsync();

        async Task StartAsync(int seed, string key, byte[] content)
        {
            await h.MakeBaseAsync(new FakeBackupTarget(seed));
            await h.OpenOwnerAsync();

            h.Fake.Calling = call =>
            {
                if (call is { Operation: FakeBackupOperation.Commit } && call.Key == key)
                    h.Fake.SetObject(h.Address, key, content);

                return Task.CompletedTask;
            };
        }
    }

    // --- The plan ---

    // An apply goes on by a complete plan of its own change set and replaces what cannot be read. The plan of anything else stops the target (see the
    // BackupChainCheckTests).
    [TestMethod]
    [DataRow("its own", false)]
    [DataRow("cut short", true)]
    [DataRow("with the bytes of a manifest", true)]
    [DataRow("no plan at all", true)]
    public async Task PlanThatIsThere_IsGoneOnByIfItIsComplete_AndReplacedIfItCannotBeRead(string what, bool isReplaced)
    {
        await using var h = await CreateAsync();
        var file = File(1);
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(file));

        // The group is in the chain already, as an interrupted copy left it, and only the plan knows that this change set has brought it.
        h.Fake.SetObject(h.Address, BackupChainLayout.GetGroupKey(file) + "/$main.txt", "main"u8.ToArray());

        var stream = new MemoryStream();
        bool isPlan = what is not "with the bytes of a manifest";

        using (var writer = new ManifestWriter(stream, new ManifestHeader(h.Address.ChainId, Reference(2), 2, Reference(1), Times(2)), isPlan: isPlan))
        {
            // The chain had nothing of the group before.
            writer.Write(ManifestLine.Added(2, file, 4));
            writer.Complete(0);
        }

        byte[] plan = what switch
        {
            "cut short" => stream.ToArray()[..^5],
            "no plan at all" => "something"u8.ToArray(),
            _ => stream.ToArray(),
        };

        h.Fake.SetObject(h.Address, BackupChainLayout.GetPlanKey(2), plan);
        var chain = await h.ApplyAllAsync();

        // An apply copies nothing before its plan is there as a whole, so one that cannot be read was damaged later. The group then counts as an old one, which
        // costs an orphan at most.
        ManifestOf(chain, 2).Lines.ShouldBe(isReplaced ? [] : [ManifestLine.Added(2, file, 4)]);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(isReplaced ? 0 : 4);
        BackupsOf(chain).ShouldBe(["0000000001.manifest", "0000000002.manifest"]);
    }

    // The sizes of the manifest are those that the groups came to have, also where the group has changed since an interrupted apply made its plan.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GroupThatChangesAfterThePlan_HasItsNewSizeInTheManifestAndTheByteTotal(bool isInterrupted)
    {
        await using var h = await CreateAsync();
        var file = File(1);
        var deleted = h.AddToBase(2, "$main.txt=deleted");
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=1");
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(file), ChangeSetLine.Deleted(deleted));
        await h.OpenOwnerAsync();

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put)
            {
                h.Fake.Calling = null;
                h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a@1.png=22222");

                if (isInterrupted)
                    h.Fake.CrashWriter(h.Address);
            }

            return Task.CompletedTask;
        };

        if (isInterrupted)
            await h.ShouldStopAsync(BackupTargetState.Failed);

        await h.ShouldSucceedAsync();
        var chain = await h.ReadChainAsync();

        BackupGroupCopyCheck.Show(GroupsOf(chain)[file]).ShouldBe("$main.txt=main a@1.png=22222");
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Added(2, file, 9), ManifestLine.Deleted(2, deleted, 7)]);
        ManifestOf(chain, 2).BytesChange.ShouldBe(9);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(16);
    }

    // --- Space ---

    [TestMethod]
    public async Task TargetThatRunsOutOfSpace_EndsTheApply_KeepsThePlan_AndGoesOnByItOnceThereIsSpace()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync();
        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.OutOfSpace) { Skip = 1, Times = 3 });
        await h.OpenOwnerAsync();

        for (int i = 0; i < 3; i++)
        {
            (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.OutOfSpace);
            BackupsOf(await h.ReadChainAsync()).ShouldBe(["0000000001.manifest", "0000000002.plan"]);
            h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBe(Reference(1));
        }

        string plan = (await h.ReadChainAsync())["backups/0000000002.plan"];
        int plans = 0;

        h.Fake.Calling = call =>
        {
            plans += call is { Operation: FakeBackupOperation.Commit, Key: "backups/0000000002.plan" } ? 1 : 0;
            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        plans.ShouldBe(0);
        ManifestOf(await h.ReadChainAsync(), 2).Lines.ShouldBe(ParseManifest(plan).Lines);
    }

    // --- Answers that a call is repeated for, or not ---

    [TestMethod]
    [DataRow(FakeBackupOperation.Put)]
    [DataRow(FakeBackupOperation.Commit)]
    public async Task ContentThatArrivesDamaged_IsSentOnceMore(object operation)
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync();
        h.Fake.Fail(new((FakeBackupOperation)operation, BackupTargetErrorKind.Mismatch));
        await h.ApplyAllAsync();

        await h.MakeBaseAsync(new FakeBackupTarget(1));
        h.Fake.Fail(new((FakeBackupOperation)operation, BackupTargetErrorKind.Mismatch) { Times = 2 });
        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.Mismatch);
        await h.ShouldSucceedAsync();
    }

    [TestMethod]
    public async Task KeyThatCannotBeDeleted_FailsThePass_AndIsNamed()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync();
        string marker = BackupChainLayout.GetIndeterminateKey(File(4));
        h.Fake.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.Refused) { Key = marker });
        await h.OpenOwnerAsync();

        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Message.ShouldContain(marker);

        // The manifest is committed, and the marker that it ends is still there: the file is marked for longer than it need be, and never shorter.
        var chain = await h.ReadChainAsync();
        BackupsOf(chain).ShouldContain("0000000003.manifest");
        MarkersOf(chain).ShouldBe([File(4), File(8)]);
        (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(2));

        await h.ShouldSucceedAsync();
        MarkersOf(await h.ReadChainAsync()).ShouldBe([File(8)]);
    }

    // --- A source that changes ---

    // A tidy removes a file, or a run moves the group, after the group was listed and before the file is copied.
    [TestMethod]
    [DataRow("replaced", false)]
    [DataRow("replaced", true)]
    [DataRow("moved", false)]
    [DataRow("moved", true)]
    [DataRow("of another length", false)]
    public async Task SourceFileThatGoesWhileItsGroupIsCopied_HasTheGroupDecidedAgain(string change, bool repeatsPuts)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main");
        var other = File(2);
        string[] group = ["$main.txt=main", "a.png=1", RepoGroupEntryName.Alias("b", 0, "a", 0, ".png")];
        h.SetGroup(file, RepoGroupPlace.Files, group);
        h.SetGroup(other, RepoGroupPlace.Files, "$main.txt=other");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { RepeatsPuts = repeatsPuts });
        h.Seal(ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"), ChangeSetLine.Added(other));

        string[] after = change switch
        {
            "moved" => group,
            "replaced" => ["$main.txt=main", "a@1.png=22", RepoGroupEntryName.Alias("b", 1, "a", 1, ".png")],
            _ => ["$main.txt=main", "a.png=22", RepoGroupEntryName.Alias("b", 0, "a", 0, ".png")],
        };

        string key = BackupChainLayout.GetGroupKey(file);
        bool isChanged = false;

        h.Fake.Calling = async call =>
        {
            if (!isChanged && call.Operation is FakeBackupOperation.Put && call.Key == key + "/a.png")
            {
                isChanged = true;
                h.SetGroup(file, change is "moved" ? RepoGroupPlace.Retained : RepoGroupPlace.Files, after);
            }

            // Nothing more of the group is made by the listing that is out of date, such as the alias whose file has not come.
            else if (isChanged && call.Operation is FakeBackupOperation.Flush or FakeBackupOperation.Commit)
            {
                CheckAliases(GroupsOf(await h.ReadChainAsync()), "after the change");
            }
        };

        var chain = await h.ApplyAllAsync();

        isChanged.ShouldBeTrue();
        BackupGroupCopyCheck.Show(GroupsOf(chain)[file]).ShouldBe(BackupGroupCopyCheck.Show(BackupGroupModel.Create(after)));
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Added(2, other, 5)]);
        (await h.ReadInfoAsync()).Bytes.ShouldBe(GroupsOf(chain).Values.Sum(Size));
    }

    // What the plan says of a group that the chain then does not get is not in the manifest, since a restore would look for it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GroupThatIsLostAfterThePlan_HasNoRecordAndNoMarker_AndIsReported(bool isInterrupted)
    {
        await using var h = await CreateAsync();
        var added = File(1);
        var indeterminate = File(2);
        var healthy = File(3);

        foreach (var file in new[] { added, indeterminate, healthy })
            h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");

        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(added), ChangeSetLine.Indeterminate(indeterminate), ChangeSetLine.Added(healthy));

        bool isPlanned = false;

        h.Fake.Calling = call =>
        {
            if (isPlanned && isInterrupted)
            {
                h.Fake.Calling = null;
                throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection is gone.");
            }

            if (call.Operation is FakeBackupOperation.Commit && call.Key == BackupChainLayout.GetPlanKey(2))
            {
                // The plan is made, and on its way.
                h.RemoveGroup(added);
                h.RemoveGroup(indeterminate);
                isPlanned = true;
            }

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();

        if (isInterrupted)
            await h.ShouldStopAsync(BackupTargetState.Failed);

        await h.ShouldSucceedAsync();

        var chain = await h.ReadChainAsync();
        GroupsOf(chain).Keys.ShouldBe([healthy]);
        MarkersOf(chain).ShouldBeEmpty();
        ManifestOf(chain, 2).Lines.ShouldBe([ManifestLine.Added(2, healthy, 4)]);

        h.DrainDamage().ShouldBe([RepoGroupDamage.ForMissingGroup(new FileId(added)), RepoGroupDamage.ForMissingGroup(new FileId(indeterminate))]);
        h.Status.FilesLeftOut.ShouldBe(2);
    }

    // The manifest is committed by the pass that never gets to know of it, and the next one finishes by it without looking at the groups again. An attempt that did
    // not get so far does not count twice.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FilesLeftOut_AreCountedOnce_WhereTheCommitOfTheManifestHasNoAnswer(bool isCarriedOut)
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(File(1)));

        h.Fake.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable)
        {
            Key = BackupChainLayout.GetManifestKey(2),
            IsCarriedOut = isCarriedOut,
        });

        await h.OpenOwnerAsync();
        await h.ShouldStopAsync(BackupTargetState.Failed);
        await h.ShouldSucceedAsync();
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    [TestMethod]
    public async Task SourceThatNeverStaysAsItIs_FailsThePass_AndDoesNotGoOnForEver()
    {
        await using var h = await CreateAsync();
        var file = File(1);
        int generation = 0;
        Replace();
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(file));

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put && call.Key!.EndsWith(".png", StringComparison.Ordinal))
                Replace();

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<IOException>().Message.ShouldContain(file.ToString());
        generation.ShouldBe(17);
        BackupsOf(await h.ReadChainAsync()).ShouldNotContain("0000000002.manifest");

        h.Fake.Calling = null;
        await h.ShouldSucceedAsync();

        void Replace() => h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", RepoGroupEntryName.Data("a", ++generation, ".png") + "=1");
    }

    [TestMethod]
    public async Task SourceFileThatIsHeldOpen_IsWaitedForForTheAccessWait()
    {
        RepoOwnerTestHarness.RequireWindows("A file can be held open so that nothing else can read it");

        await using var h = await CreateAsync();
        var file = File(1);
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        string path = h.Layout.GetGroupDirectory(file).CombineFile("$main.txt", PathOptions.None).PathExport;
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(file));

        h.AccessWait = TimeSpan.FromMilliseconds(100);
        await h.OpenOwnerAsync();

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeAssignableTo<IOException>();

        // It is let go while the pass waits.
        h.AccessWait = null;
        await h.OpenOwnerAsync();
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put)
                _ = Task.Delay(50, CancellationToken.None).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);

            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        GroupsOf(await h.ReadChainAsync()).ShouldContainKey(file);
    }

    // A pass that is cancelled gives its writer up and writes no cursor, and a later one goes on from there.
    [TestMethod]
    public async Task SessionThatEndsDuringAnApply_LeavesAChainThatTheNextOneGoesOnWith()
    {
        await using var h = await CreateAsync();
        Arrange(h);
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();

        h.Fake.Calling = async call =>
        {
            if (call is { Operation: FakeBackupOperation.Commit, Key: "backups/0000000002.manifest" })
            {
                entered.TrySetResult();
                await gate.Task;
            }
        };

        h.CompleteRun(3);
        await entered.Task.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        await h.Owner.DisposeAsync();
        gate.SetResult();

        h.Fake.Calling = null;
        h.ReadCursor().AsOf.ShouldBe(Reference(1));
        await h.OpenOwnerAsync();

        // The cancelled pass gives the chain up in its own time.
        while ((await h.PassAsync()).Failure is BackupTargetException { Kind: BackupTargetErrorKind.LeaseHeld })
            await Task.Delay(10, TestContext.CancellationToken);

        h.Status.State.ShouldBe(BackupTargetState.UpToDate, $"{h.Status.Failure}");
    }
}
