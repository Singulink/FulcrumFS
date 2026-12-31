using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// Cases that the independent review of the apply of change sets found missed.
[PrefixTestClass]
public sealed class BackupChainApplyReviewTests
{
    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    private static RepoGroupDamage[] DamageOf(BackupApplyTestHarness h)
    {
        return [.. RepoOwnerTestHarness.DrainNotices(h.Owner).Where(n => n.Kind is RepoOwnerNoticeKind.DamagedGroup).Select(n => n.GroupDamage!.Value)];
    }

    // A file that was added and has lost its main file gets no record and no copy, and is reported.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileWithoutItsMainFile_IsReported(bool isIndeterminate)
    {
        await using var h = await CreateAsync();
        var file = File(1);
        h.SetGroup(file, RepoGroupPlace.Files, "thumb.png=1");
        await h.MakeBaseAsync();
        h.Seal(isIndeterminate ? ChangeSetLine.Indeterminate(file) : ChangeSetLine.Added(file));

        var chain = await h.ApplyAllAsync();

        GroupsOf(chain).ShouldBeEmpty();
        ManifestOf(chain, 2).Lines.ShouldBeEmpty();
        DamageOf(h).ShouldNotBeEmpty();
    }

    // What is found wrong with a group when it is listed again after a source file went is reported, the loss of the whole group included.
    [TestMethod]
    [DataRow("lost", false)]
    [DataRow("lost", true)]
    [DataRow("dangling", false)]
    public async Task DamageFoundWhenAGroupIsDecidedAgain_IsReported(string what, bool isDeleted)
    {
        await using var h = await CreateAsync();
        var file = File(1);
        h.SetGroup(file, isDeleted ? RepoGroupPlace.Retained : RepoGroupPlace.Files, "$main.txt=main", "a.png=1");
        await h.MakeBaseAsync();
        h.Seal(isDeleted ? ChangeSetLine.Deleted(file) : ChangeSetLine.Added(file));
        bool isChanged = false;

        h.Fake.Calling = call =>
        {
            if (!isChanged && call.Operation is FakeBackupOperation.Put)
            {
                isChanged = true;

                if (what is "lost")
                    h.RemoveGroup(file);
                else
                    h.SetGroup(file, RepoGroupPlace.Files, "$main.jpg=main", RepoGroupEntryName.Alias("b", 0, "a", 0, ".png"));
            }

            return Task.CompletedTask;
        };

        var chain = await h.ApplyAllAsync();

        isChanged.ShouldBeTrue();
        ManifestOf(chain, 2).Lines.Length.ShouldBe(what is "lost" ? 0 : 1);
        DamageOf(h).ShouldNotBeEmpty();
    }

    // The values of the policy are not written to a chain that is ahead of the repository, where there is nothing to apply either.
    [TestMethod]
    public async Task ManifestOfALaterRun_WithNothingToApply_StopsTheTarget_AndNothingIsWritten()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        await h.ChangeInfoAsync(info => info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(400), "x")));
        var header = new ManifestHeader(h.Address.ChainId, new ChangeSetReference(2, Guid.NewGuid()), 2, Reference(1), Times(2));
        h.Fake.SetObject(h.Address, BackupChainLayout.GetManifestKey(2), RestoreTestHarness.Write(header, []));
        string before = await h.DescribeChainAsync();

        await h.OpenOwnerAsync();
        var status = await h.PassAsync(1);

        (await h.DescribeChainAsync()).ShouldBe(before);
        status.State.ShouldBe(BackupTargetState.Stopped);
    }

    // A repository that is set back while the apply of its next run is interrupted. The chain keeps what the abandoned run did to the variants, and no later
    // change set says that they differ.
    [TestMethod]
    [DataRow("removed", false)]
    [DataRow("replaced", false)]
    [DataRow("removed", true)]
    public async Task RepositoryThatIsSetBackBehindAPlan_DoesNotGoOnWithAChainThatDiffersFromIt(string change, bool hasGap)
    {
        await using var h = await CreateAsync();
        string[] original = ["$main.txt=main", "a.png=1"];
        var file = h.AddToBase(1, original);
        var other = File(2);
        await h.MakeBaseAsync();

        // The history that is given up.
        var abandoned = new ChangeSetReference(2, Guid.NewGuid());
        h.SetGroup(file, RepoGroupPlace.Files, change is "removed" ? ["$main.txt=main"] : ["$main.txt=main", "a.png=2"]);
        h.WriteChangeSet(new ChangeSetHeader(abandoned, Reference(1), Times(2)), ChangeSetLine.VariantChanged(file, "a"));
        await h.OpenOwnerAsync();

        h.Fake.Calling = call =>
        {
            if (call is { Operation: FakeBackupOperation.Commit, Key: "backups/0000000002.manifest" })
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        Complete(h, abandoned);
        await h.WaitForTheEndAsync();
        h.Status.State.ShouldBe(BackupTargetState.Failed);
        h.Fake.Calling = null;

        // The image of the volume from before that run, and the run that is made on it.
        h.SetGroup(file, RepoGroupPlace.Files, original);
        h.SetGroup(other, RepoGroupPlace.Files, "$main.txt=other");
        long run = hasGap ? 3 : 2;

        if (hasGap)
            h.Layout.Backup.GetChangeSetFile(2).Delete();

        h.WriteChangeSet(new ChangeSetHeader(Reference(run), Reference(1), Times(run)), ChangeSetLine.Added(other));
        await h.OpenOwnerAsync();
        var status = await h.PassAsync(run);

        if (status.State is BackupTargetState.Stopped)
            return;

        status.State.ShouldBe(BackupTargetState.UpToDate, $"{status.Failure}");
        BackupGroupCopyCheck.Show(GroupsOf(await h.ReadChainAsync())[file]).ShouldBe(BackupGroupCopyCheck.Show(BackupGroupModel.Create(original)));
    }

    private static void Complete(BackupApplyTestHarness h, ChangeSetReference run)
    {
        BackupKeyFile.Write(h.Layout.Backup.SequenceFile, new BackupSequenceFile(run).GetContent());
        h.Owner.BackupTargets.NoteSealed(run);
        h.Owner.TryEnterRun(out var entry).ShouldBe(RepoRunEntry.Entered);

        using (entry)
            h.Owner.StartTargetWork(entry!, run, []);
    }

    [TestMethod]
    public async Task VariantThatGoesBetweenAnInterruptionAndItsContinuation_IsNotCountedInTheByteTotal()
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main");
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=" + new string('x', 100_000));
        h.Seal(ChangeSetLine.VariantChanged(file, "a"));
        await h.OpenOwnerAsync();

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put)
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        await h.ShouldStopAsync(BackupTargetState.Failed);
        h.Fake.Calling = null;
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        await h.ShouldSucceedAsync();

        (await h.ReadInfoAsync()).Bytes.ShouldBe(GroupsOf(await h.ReadChainAsync()).Values.Sum(Size));
    }

    // The pass is cancelled at each of its calls in turn, by the end of its instance, and the next instance comes to the same chain.
    [TestMethod]
    public async Task PassThatIsCancelledAtAnyOfItsCalls_IsGoneOnWithToTheSameEnd()
    {
        await using var h = await CreateAsync();
        var changed = h.AddToBase(1, "$main.txt=main", "a.png=1", "b.png=2");
        var deleted = h.AddToBase(2, "$main.txt=deleted");
        var added = File(3);
        h.SetGroup(changed, RepoGroupPlace.Files, "$main.txt=main", "a@1.png=22", RepoGroupEntryName.Alias("b", 1, "a", 1, ".png"));
        h.SetGroup(deleted, RepoGroupPlace.Retained, "$main.txt=deleted");
        h.SetGroup(added, RepoGroupPlace.Files, "$main.txt=added");
        h.Seal(ChangeSetLine.VariantChanged(changed, "a"), ChangeSetLine.Indeterminate(added));
        h.Seal(ChangeSetLine.Deleted(deleted), ChangeSetLine.Resolved(added));

        await h.MakeBaseAsync(new FakeBackupTarget(0));
        int calls = 0;
        h.Fake.Calling = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };

        // Not the calls of a reading of the chain.
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync();
        int count = calls;
        h.Fake.Calling = null;
        string expected = await h.DescribeChainAsync();

        for (int end = 1; end <= count; end++)
        {
            await h.MakeBaseAsync(new FakeBackupTarget(end));
            await h.OpenOwnerAsync();
            calls = 0;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int last = end;

            h.Fake.Calling = async _ =>
            {
                if (++calls != last)
                    return;

                entered.SetResult();
                await gate.Task;
            };

            h.CompleteRun(3);
            await entered.Task.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
            await h.Owner.DisposeAsync();
            var cursor = h.ReadCursor();
            gate.SetResult();
            await h.OpenOwnerAsync();

            while ((await h.PassAsync()).Failure is BackupTargetException { Kind: BackupTargetErrorKind.LeaseHeld })
                await Task.Delay(5, TestContext.CancellationToken);

            calls.ShouldBeGreaterThanOrEqualTo(end);
            h.Status.State.ShouldBe(BackupTargetState.UpToDate, $"call {end}: {h.Status.Failure}");
            h.ReadCursor().AsOf.Run.ShouldBeGreaterThanOrEqualTo(cursor.AsOf.Run);
            h.Fake.Calling = null;
            (await h.DescribeChainAsync()).ShouldBe(expected, $"call {end}");
        }
    }

    // A call to the target is made with no lock of a file held.
    [TestMethod]
    public async Task NoLockOfAFileIsHeld_WhileTheTargetIsCalled()
    {
        await using var h = await CreateAsync();
        var file = File(1);
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=1");
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(file));
        await h.OpenOwnerAsync();
        int calls = 0;

        h.Fake.Calling = async _ =>
        {
            using var held = await h.Owner.FileLocks.LockAsync(file, TimeSpan.Zero, TestContext.CancellationToken);
            calls++;
        };

        await h.ShouldSucceedAsync();
        calls.ShouldBeGreaterThan(8);
    }

    // A plan that cannot be read is replaced on the condition that it is still the one that was read.
    [TestMethod]
    public async Task PlanThatChangesWhileItIsReplaced_IsNotOverwritten()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.Seal();
        string key = BackupChainLayout.GetPlanKey(2);
        byte[] later = "another"u8.ToArray();
        h.Fake.SetObject(h.Address, key, "one"u8.ToArray());
        await h.OpenOwnerAsync();

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Commit && call.Key == key)
                h.Fake.SetObject(h.Address, key, later);

            return Task.CompletedTask;
        };

        (await h.ShouldStopAsync(BackupTargetState.Failed)).ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.Conflict);
        h.Fake.GetObjects(h.Address)[key].ShouldBe(later);

        h.Fake.Calling = null;
        await h.ShouldSucceedAsync();
    }

    // The groups that were copied under a plan of a history that was given up have no record, so a restore from a chain that is gone on with would bring them back
    // as live, to every run.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GroupCopiedUnderAPlanThatWasReplaced_IsNotLiveInARestoreToTheRunBeforeIt(bool isReportedAgain)
    {
        await using var h = await CreateAsync();
        var file = File(1);
        await h.MakeBaseAsync();

        var abandoned = new ChangeSetReference(3, Guid.NewGuid());
        h.Seal();
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        h.WriteChangeSet(new ChangeSetHeader(abandoned, Reference(2), Times(3)), ChangeSetLine.Added(file));
        await h.OpenOwnerAsync();

        h.Fake.Calling = call =>
        {
            if (call is { Operation: FakeBackupOperation.Commit, Key: "backups/0000000003.manifest" })
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        Complete(h, abandoned);
        await h.WaitForTheEndAsync();
        h.Status.State.ShouldBe(BackupTargetState.Failed);
        h.Fake.Calling = null;

        if (!isReportedAgain)
            h.RemoveGroup(file);

        h.WriteChangeSet(new ChangeSetHeader(Reference(3), Reference(2), Times(3)), isReportedAgain ? [ChangeSetLine.Added(file)] : []);
        await h.OpenOwnerAsync();
        var status = await h.PassAsync(3);

        if (status.State is BackupTargetState.Stopped)
            return;

        status.State.ShouldBe(BackupTargetState.UpToDate, $"{status.Failure}");
        (await GetOutcomeAsync(h, file, new RestoreSpan(2, 2))).ShouldBe(RestoreOutcome.LeftOut);
    }

    // A file that was missing when it was reported has no record. If somebody puts it back, the chain gets it with its next line only, whose A then says that it
    // was not there before: a restore to a run in between leaves out a file that was live and that the chain has.
    [TestMethod]
    [Ignore("A documented limit (see RepoCorruptionKind.MissingFile). A marker in the chain for a missing file would close it, which needs the format.")]
    public async Task FileThatWasMissingAndWasPutBack_IsNotLeftOutOfARestore()
    {
        await using var h = await CreateAsync();
        var file = File(1);
        await h.MakeBaseAsync();
        h.Seal(ChangeSetLine.Added(file));
        await h.ApplyAllAsync();

        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        h.Seal();
        await h.ApplyAllAsync();

        h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main");
        h.Seal(ChangeSetLine.Deleted(file));
        await h.ApplyAllAsync();

        (await GetOutcomeAsync(h, file, new RestoreSpan(3, 3))).ShouldBe(RestoreOutcome.Live);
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
