using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// Restores of whole chains, on each kind of target. The chains are made by BackupTestChain, and what a restore wrote is looked at on disk and then opened as a
// repository.
public abstract class RestoreWriterTests
{
    public required TestContext TestContext { get; set; }

    protected CancellationToken Token => TestContext.CancellationToken;

    private static RestoreEnd Lost => RestoreEnd.LiveRepositoryIsLost;

    // --- What becomes of each file ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_FollowsEveryRowOfTheTable(bool isMerged)
    {
        await using var h = CreateHarness();
        await CreateChainWithEveryRowAsync(h);

        if (isMerged)
            await h.Chain.MergeAsync(3, 7);

        // As few manifests are open at once as can be, so that they are merged in rounds beside the destination.
        h.EvaluatorOptions = RestoreTestHarness.Smallest;

        var result = await h.RestoreAsync(4, 6);

        h.ShouldHave(
            result,
            live: ["old", "added before", "resolved before", "deleted after"],
            indeterminate: ["added in", "deleted in", "resolved in", "added in and deleted after", "marked", "resolved after", "indeterminate at the base"],
            leftOut: 4);

        result.FirstRun.ShouldBe(4);
        result.LastRun.ShouldBe(6);
        result.RepositoryId.ShouldBe(h.Chain.Address.RepositoryId);
    }

    // A file that was deleted twice, by a run whose record was lost and made again: the first deletion counts.
    [TestMethod]
    public async Task Restore_TakesTheEarliestDeletion()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D x, D y");

        var result = await h.RestoreAsync(3, 3);
        h.ShouldHave(result, live: [], indeterminate: ["y"], leftOut: 1);
    }

    [TestMethod]
    public async Task Restore_EmptySpan_GivesWhatTheChainHoldsAsOfItsNewestRun()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "deleted"]);
        await h.Chain.ApplyAsync(2, "A added, D deleted, I marked");

        var result = await h.RestoreAsync(3, 2);
        h.ShouldHave(result, live: ["old", "added"], indeterminate: ["marked"], leftOut: 1);

        h.UseNewDestination();
        (await h.RestoreAsync(3, Lost)).LastRun.ShouldBe(2);

        // It is only at the newest run.
        h.UseNewDestination();
        await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1));
        h.Destination.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Restore_ChainWithNothingInIt()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, []);

        h.ShouldHave(await h.RestoreAsync(2, 1), live: [], indeterminate: [], leftOut: 0);
    }

    // The newest run is that of the newest manifest, also where chain.info is one behind it.
    [TestMethod]
    [DataRow(nameof(BackupTestApplyStep.ManifestCommitted))]
    [DataRow(nameof(BackupTestApplyStep.MarkersDeleted))]
    [DataRow(nameof(BackupTestApplyStep.PlanDeleted))]
    [DataRow(nameof(BackupTestApplyStep.Completed))]
    public async Task Restore_ApplyThatWasInterruptedAfterItsManifest_CountsAsTheNewestRun(string stoppedAfter)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "resolved"], ["resolved"]);
        await h.Chain.ApplyAsync(2, "A x");
        await h.Chain.ApplyAsync(3, "A y, R resolved", Enum.Parse<BackupTestApplyStep>(stoppedAfter));

        // Its plan is still there after the first two, and is not a pending one.
        var result = await h.RestoreAsync(3, Lost);

        h.ShouldHave(result, live: ["old", "x"], indeterminate: ["y", "resolved"], leftOut: 0);
        result.LastRun.ShouldBe(3);
    }

    // What a pending plan adds belongs to no run that the chain has. What it deletes or resolves has not happened yet.
    [TestMethod]
    [DataRow(nameof(BackupTestApplyStep.PlanCommitted))]
    [DataRow(nameof(BackupTestApplyStep.GroupsCopied))]
    [DataRow(nameof(BackupTestApplyStep.MarkersPut))]
    public async Task Restore_PendingPlan_LeavesOutWhatItAdds(string stoppedAfter)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "resolved", "deleted"], ["resolved"]);
        await h.Chain.ApplyAsync(2, "A x");

        var step = Enum.Parse<BackupTestApplyStep>(stoppedAfter);
        await h.Chain.ApplyAsync(3, "A y, D deleted, R resolved, I new, I x", step);

        var result = await h.RestoreAsync(2, Lost);

        h.ShouldHave(result, live: ["old", "deleted"], indeterminate: ["x", "resolved"], leftOut: step is BackupTestApplyStep.PlanCommitted ? 0 : 2,
            RestoreSizeCheck.NotCheckedUnfinishedBackup);
        result.LastRun.ShouldBe(2);

        h.UseNewDestination();
        await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 3));
    }

    // A trim that was interrupted has left groups that only the manifests below its run say are deleted.
    [TestMethod]
    public async Task Restore_TrimmedChain()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x, A z");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4, "A new");

        // The size does not count what is left, as chain.info does not any more.
        long bytes = h.Chain.Info.Bytes;
        await h.Chain.SetInfoAsync(i => i with { TrimmedThrough = new BackupRunBound(2, RestoreTestHarness.Hour(2)), Bytes = bytes - "content of x".Length });
        h.ShouldHave(await h.RestoreAsync(3, 4), live: ["old", "z"], indeterminate: ["y", "new"], leftOut: 1);

        h.UseNewDestination();
        await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 4));
        h.Destination.Exists.ShouldBeFalse();

        // Finished, it has left nothing of x, and no manifest up to run 2.
        await h.Chain.SetInfoAsync(i => i with { Bytes = bytes });
        await h.Chain.TrimAsync(2);
        h.ShouldHave(await h.RestoreAsync(3, 4), live: ["old", "z"], indeterminate: ["y", "new"], leftOut: 0);

        // A chain that is trimmed through its newest run has no manifest at all.
        h.UseNewDestination();
        await h.Chain.TrimAsync(4);
        h.ShouldHave(await h.RestoreAsync(5, Lost), live: ["old", "z", "new"], indeterminate: [], leftOut: 0);
    }

    // Every file is flushed, so this takes some seconds, and only one class for each kind of target makes it a test.
    private protected async Task RestoreManyIndeterminateFilesAsync()
    {
        const int Count = 1001;

        await using var h = CreateHarness();
        string[] files = [.. Enumerable.Range(0, Count).Select(i => $"f{i}")];

        await h.Chain.BaseAsync(1, []);
        await h.Chain.ApplyAsync(2, string.Join(',', files.Select(f => $"A {f}")));

        var placed = new List<string>();

        h.StepHook = (step, detail) =>
        {
            if (step is RestoreStep.LostFilePlaced)
                placed.Add(detail!);
        };

        h.ShouldHave(await h.RestoreAsync(2, 2), live: [], indeterminate: files, leftOut: 0);

        h.IndeterminateFiles().Counts.ShouldBe([1000, 1]);
        placed.ShouldBe(h.Layout.Journal.LostDirectory.GetChildFiles().Select(f => f.Name), ignoreOrder: true);
    }

    [TestMethod]
    public async Task Restore_CopiesAGroupAsItIs()
    {
        await using var h = CreateHarness();

        h.Chain.SetGroup(
            "x",
            ("$main.jpg", new string('m', 300_000)),
            ("empty.txt", string.Empty),
            ("large@2.jpg", "the third large one"),
            (RepoGroupEntryName.Alias("small", 1, "large", 2, ".jpg"), string.Empty),
            (RepoGroupEntryName.Data("backing", 0, ".png"), "a backing file"),
            (RepoGroupEntryName.Alias("other", 0, "backing", 0, ".png"), string.Empty),
            (RepoGroupEntryName.DeleteMarker("backing", 0), string.Empty));

        await h.Chain.BaseAsync(1, ["x"]);
        h.ShouldHave(await h.RestoreAsync(2, 1), live: ["x"], indeterminate: [], leftOut: 0);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var file = new FileId(h.Chain["x"]);

        (await ReadVariantAsync(repo, file, "large")).ShouldBe("the third large one");
        (await ReadVariantAsync(repo, file, "small")).ShouldBe("the third large one");
        (await ReadVariantAsync(repo, file, "other")).ShouldBe("a backing file");
        await Should.ThrowAsync<IOException>(() => ReadVariantAsync(repo, file, "backing"));
    }

    // --- The restored repository in use ---

    [TestMethod]
    public async Task RestoredRepository_Opens_AndAsksItsResolverAboutTheIndeterminateFiles()
    {
        await using var h = CreateHarness();
        await CreateChainWithEveryRowAsync(h);
        await h.RestoreAsync(4, 6);

        string[] indeterminate = [.. h.IndeterminateFiles().Files];
        string[] kept = ["added in", "marked", "indeterminate at the base"];
        var resolver = new TestFileResolver { Answer = f => kept.Contains(h.Chain.NameOf(f)) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete };

        await using (var repo = FileRepoTestHarness.NewRepo(h.Owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver))
        {
            await repo.EnsureInitializedAsync(Token);
            repo.RepositoryId.ShouldBe(h.Chain.Address.RepositoryId);

            foreach (string name in h.RestoredFiles())
                (await ReadAsync(repo, new FileId(h.Chain[name]))).ShouldBe($"content of {name}");

            var run = await repo.RunHousekeepingAsync(Token);

            resolver.Asked.Select(h.Chain.NameOf).ShouldBe(indeterminate, ignoreOrder: true);
            run.FilesResolvedKept.ShouldBe(kept.Length);
            run.FilesResolvedDeleted.ShouldBe(indeterminate.Length - kept.Length);

            // Nobody is asked twice.
            await repo.RunHousekeepingAsync(Token);
            resolver.Asked.Count.ShouldBe(indeterminate.Length);

            foreach (string name in kept)
                (await ReadAsync(repo, new FileId(h.Chain[name]))).ShouldBe($"content of {name}");
        }

        h.RestoredFiles().ShouldBe(["old", "added before", "resolved before", "deleted after", .. kept], ignoreOrder: true);
        h.IndeterminateFiles().Files.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Restore_AsACopy_GetsANewId()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);

        var result = await h.RestoreAsync(2, 1, RestoreIdentity.Copy);
        h.ShouldHave(result, live: ["x"], indeterminate: [], leftOut: 0);

        result.RepositoryId.ShouldNotBe(h.Chain.Address.RepositoryId);
        result.RepositoryId.ShouldNotBe(Guid.Empty);

        await using (var repo = FileRepoTestHarness.NewRepo(h.Owners))
        {
            await repo.EnsureInitializedAsync(Token);
            repo.RepositoryId.ShouldBe(result.RepositoryId);
        }

        h.UseNewDestination();
        (await h.RestoreAsync(2, 1, RestoreIdentity.Copy)).RepositoryId.ShouldNotBe(result.RepositoryId);
    }

    // --- The public call ---

    [TestMethod]
    public async Task PublicCall_Restores()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        await h.Chain.ApplyAsync(2, "A x");

        var chain = (await FileRepoBackup.ListChainsAsync(h.Target, h.Chain.Address.RepositoryId, Token).ToListAsync(Token)).ShouldHaveSingleItem();
        var result = await FileRepoBackup.RestoreAsync(h.Target, chain, 2, Lost, RestoreIdentity.Replace, h.Destination, Token);

        result.RestoredFiles.ShouldBe(2);
        h.IndeterminateFiles().Files.ShouldBe(["x"]);
        h.Layout.ReadInfoFile().RepositoryId.ShouldBe(h.Chain.Address.RepositoryId);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        h.UseNewDestination();

        await Should.ThrowAsync<OperationCanceledException>(
            () => FileRepoBackup.RestoreAsync(h.Target, chain, 2, Lost, RestoreIdentity.Replace, h.Destination, cancelled.Token));

        h.Destination.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task PublicCall_ChecksItsArguments()
    {
        await using var h = CreateHarness();
        var chain = h.Chain.Description;
        var root = h.Destination.RootDirectory;

        Should.Throw<ArgumentNullException>(() => Call(null!, chain, 1, Lost, RestoreIdentity.Copy, h.Destination)).ParamName.ShouldBe("target");
        Should.Throw<ArgumentNullException>(() => Call(h.Target, null!, 1, Lost, RestoreIdentity.Copy, h.Destination)).ParamName.ShouldBe("chain");
        Should.Throw<ArgumentOutOfRangeException>(() => Call(h.Target, chain, 0, Lost, RestoreIdentity.Copy, h.Destination)).ParamName.ShouldBe("firstRun");
        Should.Throw<ArgumentNullException>(() => Call(h.Target, chain, 1, null!, RestoreIdentity.Copy, h.Destination)).ParamName.ShouldBe("end");
        Should.Throw<ArgumentException>(() => Call(h.Target, chain, 1, Lost, (RestoreIdentity)2, h.Destination)).ParamName.ShouldBe("identity");
        Should.Throw<ArgumentNullException>(() => Call(h.Target, chain, 1, Lost, RestoreIdentity.Copy, null!));
        Should.Throw<ArgumentException>(() => Call(h.Target, chain, 1, Lost, RestoreIdentity.Copy, root)).Message.ShouldContain("root of a volume");

        var unfriendly = h.Owners.Root.CombineDirectory(" name", PathOptions.None);
        Should.Throw<ArgumentException>(() => Call(h.Target, chain, 1, Lost, RestoreIdentity.Copy, unfriendly)).Message.ShouldContain("friendly");

        Should.Throw<ArgumentOutOfRangeException>(() => RestoreEnd.AtRun(0));
        Should.Throw<ArgumentNullException>(() => RestoreEnd.Newest(null!));

        static Task<RestoreResult> Call(
            BackupTarget target, BackupChainInfo chain, long firstRun, RestoreEnd end, RestoreIdentity identity, IAbsoluteDirectoryPath destination)
        {
            return FileRepoBackup.RestoreAsync(target, chain, firstRun, end, identity, destination, CancellationToken.None);
        }
    }

    // --- What is refused before the destination is touched ---

    [TestMethod]
    [DataRow(2, 5, "before the first one")]
    [DataRow(4, 4, "does not hold the last run")]
    [DataRow(4, 6, "after the newest run")]
    [DataRow(6, 6, "after the newest run")]
    [DataRow(7, 5, "after the last")]
    public async Task Restore_RunsThatTheChainCannotServe_AreRefused(long firstRun, long lastRun, string message)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"], firstRestorableRun: 3);
        await h.Chain.ApplyAsync(3);
        await h.Chain.ApplyAsync(5);

        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(firstRun, lastRun))).Message.ShouldContain(message);
        h.Destination.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Restore_ChainWhoseBaseHasNotCompleted_IsRefused()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"], isCompleted: false);

        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(1, Lost))).Message.ShouldContain("has not completed");
        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(1, 1))).Message.ShouldContain("has not completed");
        h.Destination.Exists.ShouldBeFalse();
    }

    // The base ended between its manifest and the chain.info that says that it has completed. The chain is as of no run.
    [TestMethod]
    public async Task Restore_ChainWithAManifestThatIsAsOfNoRun_IsRefused()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.SetInfoAsync(i => i with { AsOf = null, FirstRestorableRun = null });

        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, Lost))).Message.ShouldContain("has not completed");
        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(1, 1))).Message.ShouldContain("has not completed");
        h.Destination.Exists.ShouldBeFalse();
    }

    // A base copies groups that are added while it runs, and the apply of their run finds them there and records no add. Whatever else is recorded of them counts,
    // also beside a plan that is pending.
    [TestMethod]
    public async Task Restore_GroupsThatNoManifestSaysWereAdded()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "early", "early and deleted", "early and unresolved"]);
        await h.Chain.ApplyAsync(2, "I early and unresolved");
        await h.Chain.ApplyAsync(3, "D early and deleted");
        await h.Chain.ApplyAsync(4, "A pending", BackupTestApplyStep.GroupsCopied);

        h.ShouldHave(
            await h.RestoreAsync(2, Lost), live: ["old", "early"], indeterminate: ["early and deleted", "early and unresolved"], leftOut: 1,
            RestoreSizeCheck.NotCheckedUnfinishedBackup);
    }

    [TestMethod]
    public async Task Restore_ChainThatIsBeingDeleted_IsRefused()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);

        // A closed one is not.
        await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(1, null) });
        await h.RestoreAsync(2, 1);
        h.UseNewDestination();

        await h.Chain.SetInfoAsync(i => i with { IsBeingDeleted = true });
        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain("is being deleted");
        h.Destination.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Restore_ChainThatIsNotThere_IsRefused()
    {
        await using var h = CreateHarness();
        (await Should.ThrowAsync<BackupTargetException>(() => h.RestoreAsync(1, 1))).Kind.ShouldBe(BackupTargetErrorKind.NotFound);
        h.Destination.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Restore_ChainOfDeletedFilesOnly_IsRefused()
    {
        await using var h = CreateHarness(BackupTargetContent.DeletedFilesOnly);
        await h.Chain.BaseAsync(1, []);
        await h.Chain.ApplyAsync(2, "A x, D x");

        (await h.ShouldFailAsync<NotSupportedException>(() => h.RestoreAsync(2, 2))).Message.ShouldContain("deleted files only");
        h.Destination.Exists.ShouldBeFalse();
    }

    // What is required of the repository is in RestoreLiveRepositoryTests. The runs are checked first.
    [TestMethod]
    public async Task Restore_ToTheNewestRunOfARepositoryThatTheChainIsNotOf_IsRefused()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"], firstRestorableRun: 2);

        var live = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(live);

        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, RestoreEnd.Newest(repo)))).Message.ShouldContain("another repository");
        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(1, RestoreEnd.Newest(repo)))).Message.ShouldContain("the first run is before");
        h.Destination.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Restore_DestinationThatIsNotEmpty_IsRefused_AndNotTouched()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);

        // An empty one is used as it is.
        h.Destination.Create();
        await h.RestoreAsync(2, 1);

        // The restored repository is not one that can be restored over.
        await ShouldBeRefusedAsync();
        h.UseNewDestination();

        // Nor is what an instance that could not create its repository leaves.
        h.Destination.Create();
        File.WriteAllText(h.Layout.LockFilePath.PathExport, string.Empty);
        await ShouldBeRefusedAsync();
        h.UseNewDestination();

        h.Destination.CombineDirectory("empty", PathOptions.None).Create();
        await ShouldBeRefusedAsync();
        h.UseNewDestination();

        var file = h.Owners.Root.CombineFile(h.Destination.Name, PathOptions.None);
        File.WriteAllText(file.PathExport, "a file");
        (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain("is a file");
        File.ReadAllText(file.PathExport).ShouldBe("a file");

        async Task ShouldBeRefusedAsync()
        {
            string before = RepoOwnerTestHarness.TreeSnapshot(h.Destination);
            (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain("empty or missing");
            RepoOwnerTestHarness.TreeSnapshot(h.Destination).ShouldBe(before);
        }
    }

    // Something is put into the destination after the first look at it.
    [TestMethod]
    public async Task Restore_DestinationThatIsFilledMeanwhile_IsRefused()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);

        h.StepHook = (step, _) =>
        {
            if (step is not RestoreStep.ManifestsCopied)
                return;

            h.Destination.Create();
            File.WriteAllText(h.Destination.CombineFile("notes.txt", PathOptions.None).PathExport, "notes");
        };

        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain("empty or missing");
        h.Layout.FilesDirectory.Exists.ShouldBeFalse();
    }

    // Nobody else can create a repository in the destination, or restore to it, while a restore runs there.
    [TestMethod]
    public async Task Restore_HoldsTheLockOfTheRepository()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        int checks = 0;

        h.StepHook = (step, _) =>
        {
            if (step < RestoreStep.DirectoriesCreated)
                return;

            Should.Throw<IOException>(() => RepoLockFile.Open(h.Layout.LockFilePath));
            checks++;
        };

        await h.RestoreAsync(2, 1);
        checks.ShouldBeGreaterThan(4);
    }

    // --- Damage in the chain ---

    [TestMethod]
    public async Task Restore_HoleInTheManifests_IsReported()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "x"]);
        await h.Chain.ApplyAsync(2, "A y");
        await h.Chain.ApplyAsync(3, "D x, A z");
        await h.Chain.ApplyAsync(4, "A new");
        await h.Chain.LoseAsync(BackupChainLayout.GetManifestKey(3));

        // The deletion of x and the add of z are not known, so x is back, and z is taken for an old file.
        var result = await h.RestoreAsync(4, 4);

        h.RestoredFiles().ShouldBe(["old", "x", "y", "z", "new"], ignoreOrder: true);
        h.IndeterminateFiles().Files.ShouldBe(["new"]);
        Gaps(result).ShouldBe([(2, 3, false)]);
        result.MissingFiles.ShouldBeEmpty();

        h.UseNewDestination();
        await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 3));
    }

    [TestMethod]
    public async Task Restore_GroupThatTheChainHasLost_IsReported_AndNothingIsMadeOfIt()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("no main", ("$main.txt", "main"), ("thumb.txt", "thumb"));

        await h.Chain.BaseAsync(1, ["old", "deleted", "deleted later"]);
        await h.Chain.ApplyAsync(2, "A live, D deleted, A no main, I marked");
        await h.Chain.ApplyAsync(3, "A in the span, D deleted later");

        await h.Chain.LoseGroupAsync("deleted");
        await h.Chain.LoseGroupAsync("live");
        await h.Chain.LoseGroupAsync("marked");
        await h.Chain.LoseGroupAsync("in the span");
        await h.Chain.LoseAsync(h.Chain.KeyOf("no main", "$main.txt"));

        var result = await h.RestoreAsync(3, 3);

        // That a file is missing whose deletion is before the span says nothing.
        result.MissingFiles.Select(f => h.Chain.NameOf(f.Guid)).ShouldBe(["live", "marked", "in the span", "no main"], ignoreOrder: true);
        result.RestoredFiles.ShouldBe(2);
        result.IndeterminateFiles.ShouldBe(1);
        result.LeftOutFiles.ShouldBe(0);
        result.Gaps.ShouldBeEmpty();

        h.RestoredFiles().ShouldBe(["old", "deleted later", "no main"], ignoreOrder: true);
        h.IndeterminateFiles().Files.ShouldBe(["deleted later"]);
        h.Layout.GetGroupDirectory(h.Chain["no main"]).GetChildFiles().Select(f => f.Name).ShouldNotContain("$main.txt");
        h.Layout.IsRepository.ShouldBeTrue();
    }

    // A manifest that is damaged, wherever the damage is, or that is another one is a hole like one that is missing, and is said to be damaged. One of a plan that
    // is not pending is not read.
    [TestMethod]
    [DataRow("header")]
    [DataRow("line")]
    [DataRow("end")]
    [DataRow("other run")]
    [DataRow("other chain")]
    [DataRow("nothing")]
    public async Task Restore_DamagedManifestOrPlan_IsAGap(string what)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "old"]);
        await h.Chain.ApplyAsync(2, "A y, D x");
        await h.Chain.ApplyAsync(3, "A z", BackupTestApplyStep.ManifestCommitted);
        await h.Chain.ApplyAsync(4, "A pending", BackupTestApplyStep.GroupsCopied);

        // Not that of a pending one.
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(3), "nothing"u8.ToArray());
        h.ShouldHave(await h.RestoreAsync(3, Lost), ["old", "y"], ["z"], leftOut: 2, RestoreSizeCheck.NotCheckedUnfinishedBackup);
        h.UseNewDestination();

        // The deletion of x is not known, and nor is it that y is not an old file.
        byte[] good = h.Chain.GetManifest(2);
        RestoreResult result;

        if (what is not "other chain")
        {
            await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), Damage(good));
            result = await h.RestoreAsync(2, Lost);
            Gaps(result).ShouldBe([(1, 2, true)]);
            h.RestoredFiles().ShouldBe(["old", "x", "y", "z"]);
            h.IndeterminateFiles().Files.ShouldBe(["z"]);
            result.LeftOutFiles.ShouldBe(1);
            h.UseNewDestination();

            // The check of the runs refuses to end at such a run, as at one whose manifest is missing.
            await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(2, 2));
            await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), good);
        }

        // What the plan has added is not known to belong to no run.
        var planHeader = new ManifestHeader(
            what is "other chain" ? Guid.NewGuid() : h.Chain.Address.ChainId, new ChangeSetReference(what is "other run" ? 5 : 4, Guid.NewGuid()),
            what is "other run" ? 5 : 4, null, RestoreTestHarness.Times(4));

        byte[] plan = RestoreTestHarness.Write(planHeader, [ManifestLine.Added(planHeader.LastRun, h.Chain["pending"], 1)], isPlan: true);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(4), what is "other chain" or "other run" ? plan : Damage(plan));
        result = await h.RestoreAsync(3, Lost);
        Gaps(result).ShouldBe([(3, 4, true)]);
        h.RestoredFiles().ShouldBe(["old", "pending", "y", "z"]);
        result.SizeCheck.ShouldBe(RestoreSizeCheck.NotCheckedUnfinishedBackup);
        result.LastRun.ShouldBe(3);

        byte[] Damage(byte[] content)
        {
            byte[] bad = [.. content];

            switch (what)
            {
                case "header":
                    bad[0] ^= 1;
                    return bad;

                case "line":
                    bad[content.AsSpan().IndexOf("\nA "u8) + 1] = (byte)'X';
                    return bad;

                case "end":
                    return bad[..^12];

                case "nothing":
                    return [];

                // Whole and undamaged.
                default:
                    return h.Chain.GetManifest(1);
            }
        }
    }

    // The chains of two targets have manifests of the same runs, and only the ID of the chain in them tells one that was copied into the other chain. That is no
    // damage but a mistake that can be put right, and the helper that suggests a span refuses it as well.
    [TestMethod]
    public async Task Restore_ManifestOfAnotherChain_IsRefusedAndNamed()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "A y");
        await h.Chain.ApplyAsync(3);

        byte[] good = h.Chain.GetManifest(2);
        string foreign = Encoding.UTF8.GetString(good).Replace($"{h.Chain.Address.ChainId:D}", $"{Guid.NewGuid():D}");
        var header = new ManifestHeader(Guid.NewGuid(), new ChangeSetReference(2, Guid.NewGuid()), 2, null, RestoreTestHarness.Times(2));
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), RestoreTestHarness.Write(header, []));

        var exception = await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(3, 3));
        exception.Message.ShouldContain("manifests of another chain");
        exception.Message.ShouldContain("'backups/0000000002.manifest'.");
        h.Destination.Exists.ShouldBeFalse();

        // All of them at once.
        byte[] newest = h.Chain.GetManifest(3);
        header = new ManifestHeader(Guid.NewGuid(), new ChangeSetReference(3, Guid.NewGuid()), 3, null, RestoreTestHarness.Times(3));
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(3), RestoreTestHarness.Write(header, []));
        (await h.ShouldFailAsync<InvalidOperationException>(() => h.RestoreAsync(3, 3))).Message
            .ShouldContain("'backups/0000000002.manifest', 'backups/0000000003.manifest'.");
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(3), newest);

        // One whose ID alone was changed does not have its checksum, and is damaged.
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), Encoding.UTF8.GetBytes(foreign));
        Gaps(await h.RestoreAsync(3, 3)).ShouldBe([(1, 2, true)]);
    }

    // A deletion that was reported twice, the first time in a run that has expired since. The group is gone with that, or it was lost, which nothing tells.
    [TestMethod]
    public async Task Restore_FileThatIsRightlyGoneOrLost_IsSaidToBePossiblyMissing()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "twice", "lost"]);
        await h.Chain.ApplyAsync(2, "D twice");
        await h.Chain.ApplyAsync(3, "D twice, A added");
        await h.Chain.TrimAsync(2);

        var result = await h.RestoreAsync(3, 3);
        result.PossiblyMissingFiles.ShouldBe([new FileId(h.Chain["twice"])]);
        result.MissingFiles.ShouldBeEmpty();
        result.LeftOutFiles.ShouldBe(0);
        result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
        h.RestoredFiles().ShouldBe(["added", "lost", "old"]);

        // A file that was added in the span is a loss that is proven.
        await h.Chain.LoseGroupAsync("added");
        h.UseNewDestination();
        result = await h.RestoreAsync(3, 3);
        result.PossiblyMissingFiles.ShouldBe([new FileId(h.Chain["twice"])]);
        result.MissingFiles.ShouldBe([new FileId(h.Chain["added"])]);
    }

    // The manifest that is one ahead of chain.info, whose run the chain is then not known to have got. By how much it changed the size is lost with it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_NewestManifestThatIsDamaged(bool isInChainInfo)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        await h.Chain.ApplyAsync(2, "A x", isInChainInfo ? BackupTestApplyStep.Completed : BackupTestApplyStep.PlanDeleted);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), "nothing"u8.ToArray());

        var result = await h.RestoreAsync(2, Lost);

        result.LastRun.ShouldBe(isInChainInfo ? 2 : 1);
        Gaps(result).ShouldBe([(1, 2, true)]);
        h.RestoredFiles().ShouldBe(["old", "x"]);
        result.SizeCheck.ShouldBe(isInChainInfo ? RestoreSizeCheck.Passed : RestoreSizeCheck.NotCheckedDamagedRecord);
    }

    // The plan has the records of its manifest: which files were added, deleted and resolved. By how much the size changed it does not say.
    [TestMethod]
    public async Task Restore_DamagedManifestBesideItsPlan_GoesByThePlan()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "deleted", "resolved"], ["resolved"]);
        await h.Chain.ApplyAsync(2, "A added, D deleted, R resolved", BackupTestApplyStep.MarkersDeleted);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), "nothing"u8.ToArray());

        h.ShouldHave(
            await h.RestoreAsync(2, Lost), live: ["old"], indeterminate: ["added", "deleted", "resolved"], leftOut: 0, RestoreSizeCheck.NotCheckedDamagedRecord);

        h.UseNewDestination();
        h.ShouldHave(
            await h.RestoreAsync(3, 2), live: ["old", "added", "resolved"], indeterminate: [], leftOut: 1, RestoreSizeCheck.NotCheckedDamagedRecord);

        // If the plan cannot be used either, the run is a gap, and still no pending one: what it added is there.
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(2), "nothing"u8.ToArray());
        h.UseNewDestination();
        var result = await h.RestoreAsync(2, Lost);
        Gaps(result).ShouldBe([(1, 2, true)]);
        result.SizeCheck.ShouldBe(RestoreSizeCheck.NotCheckedDamagedRecord);
        h.RestoredFiles().ShouldBe(["added", "deleted", "old", "resolved"]);
    }

    // One that cannot be read, on a target that can be, is no better than a damaged one.
    [TestMethod]
    public async Task Restore_ManifestThatCannotBeRead_IsAGap()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        await h.Chain.ApplyAsync(2);
        await h.Chain.ApplyAsync(3);

        h.Target.Calling = (operation, key) =>
        {
            if (operation is "OpenRead" && key == BackupChainLayout.GetManifestKey(2))
                throw NewUnreachable();
        };

        Gaps(await h.RestoreAsync(3, 3)).ShouldBe([(1, 2, true)]);
    }

    // The target gives a manifest that is not what it says it is, which is damage of that one object as well.
    [TestMethod]
    public async Task Restore_ManifestWhoseContentIsNotWhatTheTargetSays_IsAGap()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        await h.Chain.ApplyAsync(2, "D old");
        await h.Chain.ApplyAsync(3);
        h.Target.Opened = (info, _) => info.Key == BackupChainLayout.GetManifestKey(2) ? info with { Crc32C = 1 } : info;

        var result = await h.RestoreAsync(3, 3);
        Gaps(result).ShouldBe([(1, 2, true)]);
        h.RestoredFiles().ShouldBe(["old"]);
    }

    // A newer version of the library can read it, so it is not damage.
    [TestMethod]
    public async Task Restore_ManifestOfANewerVersion_StopsIt()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        await h.Chain.ApplyAsync(2);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), "FULCRUMFS MANIFEST 2\n"u8.ToArray());

        await h.ShouldFailAsync<NotSupportedException>(() => h.RestoreAsync(2, 2));
        h.Destination.Exists.ShouldBeFalse();
    }

    // --- What the size says ---

    [TestMethod]
    public async Task Restore_ComparesTheSizeOfEveryGroupWithThatOfTheChain()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$main.txt", "12345"), ("thumb.txt", "123"));
        await h.Chain.BaseAsync(1, ["old", "x", "deleted"]);
        await h.Chain.ApplyAsync(2, "D deleted, A y", BackupTestApplyStep.ManifestCommitted);

        // The bytes of the run that chain.info does not have yet are those of its manifest.
        h.ShouldHave(await h.RestoreAsync(3, 2), ["old", "x", "y"], [], leftOut: 1);

        // An old file, whose loss no manifest tells.
        await h.Chain.LoseAsync(h.Chain.KeyOf("x", "thumb.txt"));
        h.UseNewDestination();
        await ShouldLackAsync(3);

        await h.Chain.LoseGroupAsync("x");
        h.UseNewDestination();
        await ShouldLackAsync(8);

        // A group that is left out counts as well.
        await h.Chain.LoseGroupAsync("deleted");
        h.UseNewDestination();
        await ShouldLackAsync(8 + "content of deleted".Length);

        // More than is recorded is what an interrupted trim leaves.
        await h.Chain.SetInfoAsync(i => i with { Bytes = 1 });
        h.UseNewDestination();
        (await h.RestoreAsync(3, 2)).SizeCheck.ShouldBe(RestoreSizeCheck.MoreThanRecorded);

        async Task ShouldLackAsync(long bytes)
        {
            var result = await h.RestoreAsync(3, 2);
            result.SizeCheck.ShouldBe(RestoreSizeCheck.BytesMissing);
            result.MissingBytes.ShouldBe(bytes);
            result.MissingFiles.ShouldBeEmpty();
        }
    }

    // --- Damage of one file ---

    // Which of the files of a group is damaged decides what is left of it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_DamagedContent_IsLeftOutAndNamed(bool isIndeterminate)
    {
        await using var h = CreateHarness();
        string alias = RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".txt");
        (string, string)[] group = [("$main.txt", "main"), (alias, string.Empty), ("thumb.txt", "thumb")];
        h.Chain.SetGroup("main", group);
        h.Chain.SetGroup("thumb", group);
        await h.Chain.BaseAsync(1, ["old", "main", "thumb"], isIndeterminate ? ["main", "thumb"] : []);

        string[] damaged = [h.Chain.KeyOf("main", "$main.txt"), h.Chain.KeyOf("thumb", "thumb.txt")];
        h.Target.Opened = (info, _) => damaged.Contains(info.Key) ? info with { Crc32C = 1 } : info;

        var result = await h.RestoreAsync(2, 1);

        var main = new FileId(h.Chain["main"]);
        var thumb = new FileId(h.Chain["thumb"]);
        result.MissingFiles.ShouldBe([main]);

        // An alias of what was left out cannot be read either.
        result.FileProblems.Select(p => (p.Kind, p.FileId, p.VariantId, p.EntryName)).ShouldBe(
            [
                (RestoreFileProblemKind.DamagedContent, main, null, "$main.txt"),
                (RestoreFileProblemKind.DamagedContent, thumb, "thumb", "thumb.txt"),
                (RestoreFileProblemKind.DanglingAlias, thumb, "same", alias),
            ],
            ignoreOrder: true);

        result.FileProblems.Where(p => p.Kind is RestoreFileProblemKind.DamagedContent).ShouldAllBe(p => damaged.Any(d => p.Message.Contains(d)));

        // An indeterminate group without its main file would be deleted by the first run without a question.
        h.RestoredFiles().ShouldBe(isIndeterminate ? ["old", "thumb"] : ["main", "old", "thumb"]);
        h.IndeterminateFiles().Files.ShouldBe(isIndeterminate ? ["thumb"] : []);
        h.Layout.GetGroupDirectory(thumb.Guid).GetChildFiles().Select(f => f.Name).ShouldBe(["$main.txt", alias], ignoreOrder: true);

        result.RestoredFiles.ShouldBe(2);
        result.IndeterminateFiles.ShouldBe(isIndeterminate ? 1 : 0);
        result.RestoredBytes.ShouldBe("content of old".Length + "main".Length + (isIndeterminate ? 0 : "thumb".Length));

        // Nothing is gone from the chain.
        result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
    }

    // What is left out is not replaced by what is left of the variant: another entry of the same generation, or an older one that an alias keeps.
    [TestMethod]
    [DataRow("a@1.txt", "a.jpg a.txt", "a@1.del")]
    [DataRow("a.txt", "a.jpg", "a.del")]
    [DataRow("a@1.del", "a.txt", "a@1.del")]
    [DataRow("a@1.txt a@1.jpg", "a.txt", "a@1.del")]
    [DataRow("a.txt", "a@1.txt", null)]
    [DataRow("a@1.txt", "a@1.del a.txt", null)]
    [DataRow("a.txt", "", null)]
    public async Task Restore_NewestGenerationThatIsLeftOut_IsNotReplacedByAnother(string damaged, string others, string? marker)
    {
        await using var h = CreateHarness();
        string[] bad = damaged.Split(' ');
        string[] good = others.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        h.Chain.SetGroup("x", [("$main.txt", "main"), .. bad.Concat(good).Select(n => (n, n.EndsWith(".del", StringComparison.Ordinal) ? string.Empty : n))]);
        await h.Chain.BaseAsync(1, ["x"]);

        string[] keys = [.. bad.Select(n => h.Chain.KeyOf("x", n))];
        h.Target.Opened = (info, _) => keys.Contains(info.Key) ? info with { Crc32C = 1 } : info;
        var result = await h.RestoreAsync(2, 1);

        string[] expected = [.. good.Append("$main.txt").Concat(marker is null ? [] : [marker])];
        h.Layout.GetGroupDirectory(h.Chain["x"]).GetChildFiles().Select(f => f.Name).ShouldBe(expected, ignoreOrder: true);
        result.FileProblems.Count(p => p.Kind is RestoreFileProblemKind.DamagedContent).ShouldBe(bad.Length);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var group = await repo.GetGroupAsync(new FileId(h.Chain["x"]), Token);
        group.VariantFiles.Select(v => v.VariantId).ShouldBe(damaged is "a.txt" && others is "a@1.txt" ? ["a"] : []);
    }

    // Somebody has the damaged file open in the destination for a moment, such as a virus scanner.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_DeletionOfWhatIsLeftOut_IsTriedAgain(bool isIndeterminate)
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open cannot be deleted");
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$main.txt", "main"), ("thumb.txt", "thumb"));
        await h.Chain.BaseAsync(1, ["old", "x"], isIndeterminate ? ["x"] : []);
        string key = h.Chain.KeyOf("x", isIndeterminate ? "thumb.txt" : "$main.txt");
        FileStream? held = null;

        // The main file by itself, and then with the group what was copied after it.
        h.StepHook = (step, detail) =>
        {
            if (step is RestoreStep.FileWritten && detail == key)
                Hold("thumb.txt");
        };

        h.Target.Opened = (info, openings) =>
        {
            if (info.Key != h.Chain.KeyOf("x", "$main.txt"))
                return info;

            if (openings is 2 && !isIndeterminate)
                Hold("$main.txt");

            return info with { Crc32C = 1 };
        };

        var result = await h.RestoreAsync(2, 1);
        held.ShouldNotBeNull();
        result.MissingFiles.ShouldBe([new FileId(h.Chain["x"])]);
        h.RestoredFiles().ShouldBe(isIndeterminate ? ["old"] : ["old", "x"]);

        if (!isIndeterminate)
            h.Layout.GetGroupDirectory(h.Chain["x"]).GetChildFiles().Select(f => f.Name).ShouldBe(["thumb.txt"]);

        void Hold(string name)
        {
            string path = h.Layout.GetGroupDirectory(h.Chain["x"]).CombineFile(name, PathOptions.None).PathExport;
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            CloseSoon(held);
        }

        static async void CloseSoon(FileStream stream)
        {
            await Task.Delay(200).ConfigureAwait(false);
            await stream.DisposeAsync();
        }
    }

    // There is nothing to restore in a chain without files and in one whose files are all left out, and that is no failure. It is one if there is.
    [TestMethod]
    public async Task Restore_NotOneMainFile_IsAFailure_IfThereWereFilesToRestore()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "D x");
        h.ShouldHave(await h.RestoreAsync(3, 2), live: [], indeterminate: [], leftOut: 1);

        // The chain has lost all that there was.
        await h.Chain.ApplyAsync(3, "A y");
        await h.Chain.LoseGroupAsync("y");
        h.UseNewDestination();
        (await h.ShouldFailAsync(BackupTargetErrorKind.NotFound, () => h.RestoreAsync(3, 3))).Message.ShouldContain("Not one of the 1 files");

        // The variants alone are no file.
        h.Chain.SetGroup("z", ("$main.txt", "main"), ("thumb.txt", "thumb"));
        await h.Chain.ApplyAsync(4, "A z");
        h.Target.Opened = (info, _) => info.Key == h.Chain.KeyOf("z", "$main.txt") ? info with { Crc32C = 1 } : info;
        h.UseNewDestination();
        var exception = await h.ShouldFailAsync(BackupTargetErrorKind.Mismatch, () => h.RestoreAsync(5, 4));
        exception.Message.ShouldContain("Not one of the 2 files");
        exception.Message.ShouldContain(h.Chain.KeyOf("z", "$main.txt"));
    }

    // A group of which nothing can be copied leaves no directory.
    [TestMethod]
    public async Task Restore_GroupOfWhichNothingIsLeft()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old", "x"]);
        h.Target.Opened = (info, _) => info.Key == h.Chain.KeyOf("x", "$main.txt") ? info with { Crc32C = 1 } : info;

        var result = await h.RestoreAsync(2, 1);
        result.MissingFiles.ShouldBe([new FileId(h.Chain["x"])]);
        h.RestoredFiles().ShouldBe(["old"]);
    }

    // Of an indeterminate file whose main file the chain does not have the rest is restored, and is deleted without a question.
    [TestMethod]
    public async Task Restore_IndeterminateFileWithoutAMainFile_IsDeletedByTheFirstRun()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$main.txt", "main"), ("thumb.txt", "thumb"));
        await h.Chain.BaseAsync(1, ["old", "x"], ["x"]);
        await h.Chain.LoseAsync(h.Chain.KeyOf("x", "$main.txt"));

        (await h.RestoreAsync(2, 1)).MissingFiles.ShouldBe([new FileId(h.Chain["x"])]);
        h.RestoredFiles().ShouldBe(["old", "x"]);

        var resolver = new TestFileResolver();
        await using var repo = FileRepoTestHarness.NewRepo(h.Owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
        await repo.RunHousekeepingAsync(Token);

        resolver.Asked.ShouldBeEmpty();
        h.RestoredFiles().ShouldBe(["old"]);
    }

    [TestMethod]
    public async Task Restore_ChainInfoThatCannotBeUsed_StopsIt()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        string text = Encoding.UTF8.GetString(h.Chain.Info.GetContent(Guid.NewGuid()));

        await h.Chain.ReplaceAsync(BackupChainLayout.ChainInfoFileKey, "nothing"u8.ToArray());
        await h.ShouldFailAsync<InvalidDataException>(() => h.RestoreAsync(2, 1));

        await h.Chain.ReplaceAsync(
            BackupChainLayout.ChainInfoFileKey, BackupTestSupport.WithChecksum(text.Replace($"{h.Chain.Address.ChainId:D}", $"{Guid.NewGuid():D}")));

        (await h.ShouldFailAsync<InvalidDataException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain("is that of another chain");
        h.Destination.Exists.ShouldBeFalse();
    }

    // A name in a group becomes a part of a path, so one that no chain has is refused, and nothing is written outside the destination.
    [TestMethod]
    [DataRow("files/ff/ff/ffffffff-ffff-4fff-8fff-ffffffffffff/../../../../../../outside.txt")]
    [DataRow("files/ff/ff/ffffffff-ffff-4fff-8fff-ffffffffffff")]
    [DataRow("files/ff/fe/ffffffff-ffff-4fff-8fff-ffffffffffff/$main.txt")]
    [DataRow("files/notes.txt")]
    [DataRow("indeterminate/notes.txt")]
    [DataRow("backups/notes.txt")]
    [DataRow("backups/0000000001.changes")]
    public async Task Restore_KeyThatNoChainHas_StopsIt(string key)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        h.Target.ExtraKey = key;

        (await h.ShouldFailAsync<InvalidDataException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain(key);
    }

    // --- What is copied is what the target says it is ---

    [TestMethod]
    [DataRow("length")]
    [DataRow("checksum")]
    public async Task Restore_FileThatIsNotWhatTheTargetSays_IsCopiedOnceMore_AndThenLeftOut(string what)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "y"]);
        string key = h.Chain.KeyOf("x", "$main.txt");

        // The first reading only. The second has the right checksum, on a target that keeps none as well.
        uint checksum = Crc32C.Compute(Encoding.UTF8.GetBytes("content of x"));
        h.Target.Opened = (info, openings) => info.Key != key ? info : openings is 1 ? Change(info) : info with { Crc32C = checksum };
        (await h.RestoreAsync(2, 1)).RestoredFiles.ShouldBe(2);
        h.UseNewDestination();

        h.Target.Opened = (info, _) => info.Key == key ? Change(info) : info;
        await ShouldLeaveOutAsync(h, key, "x");

        // More content than was said, also where a reading ends just where the content should.
        if (what is "length")
        {
            h.UseNewDestination();
            h.Target.MaxPieceLength = 1;
            h.Target.Opened = (info, _) => info.Key == key ? info with { Length = 3, Crc32C = null } : info;
            await ShouldLeaveOutAsync(h, key, "x");
        }

        BackupObjectInfo Change(BackupObjectInfo info) => what is "length" ? info with { Length = info.Length + 1, Crc32C = null } : info with { Crc32C = 1 };
    }

    [TestMethod]
    public async Task Restore_ReadingThatBreaksOff_GoesOnWhereItWas()
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$main.txt", string.Concat(Enumerable.Range(0, 5000).Select(i => $"{i},"))));
        await h.Chain.BaseAsync(1, ["old", "x"]);
        string key = h.Chain.KeyOf("x", "$main.txt");
        int reads = 0;

        // Every second reading breaks off, so each opening gives one piece.
        h.Target.Calling = (operation, k) =>
        {
            if (operation is "Read" && k == key && ++reads % 2 is 0)
                throw NewUnreachable();
        };

        // The checksum is only given for a reading from the start, and is still the one that the content is checked against.
        h.Target.Opened = (info, openings) => info.Key == key && openings > 1 ? info with { Crc32C = null } : info;

        h.ShouldHave(await h.RestoreAsync(2, 1), live: ["old", "x"], indeterminate: [], leftOut: 0);
        reads.ShouldBeGreaterThan(10);

        // An object that is another one after the break, by its tag or its length, is not joined to the first.
        h.UseNewDestination();
        h.Target.Opened = (info, openings) => info.Key == key ? info with { Tag = $"{openings}" } : info;
        await ShouldLeaveOutAsync(h, key, "x");

        h.UseNewDestination();
        h.Target.Opened = (info, openings) => info.Key == key && openings % 2 is 0 ? info with { Length = info.Length + 1 } : info;
        (await ShouldLeaveOutAsync(h, key, "x")).Message.ShouldContain("was replaced");

        // One that never gives anything is left out, for as long as the target can be read otherwise.
        h.UseNewDestination();
        h.Target.Opened = null;
        h.Target.Calling = (operation, k) =>
        {
            if (operation is "Read" && k == key)
                throw NewUnreachable();
        };

        await ShouldLeaveOutAsync(h, key, "x", RestoreFileProblemKind.UnreadableContent);

        h.UseNewDestination();
        var callsAfter = new List<string?>();
        bool isGone = false;
        h.Target.Calling = (operation, k) =>
        {
            if (isGone)
                callsAfter.Add(k);

            isGone |= operation is "Read" && k == key;

            if (isGone)
                throw NewUnreachable();
        };

        // Whether the target is there is asked once, and nothing more of the chain is read.
        (await h.ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => h.RestoreAsync(2, 1))).Message.ShouldBe(NewUnreachable().Message);
        callsAfter.Where(k => k != key).ShouldBe([BackupChainLayout.ChainInfoFileKey]);

        // An outage that is over by the second attempt costs nothing.
        h.UseNewDestination();
        int failures = 0;
        h.Target.Calling = (operation, k) =>
        {
            if (operation is "OpenRead" && k == key && failures++ is 0)
                throw NewUnreachable();
        };

        h.ShouldHave(await h.RestoreAsync(2, 1), live: ["old", "x"], indeterminate: [], leftOut: 0);
        failures.ShouldBe(2);
    }

    // The files of a group that could not be read are tried once more after all others, and nothing of the first attempt is left or said then.
    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task Restore_FileThatCannotBeRead_IsTriedAgainAtTheEnd(int failures)
    {
        await using var h = CreateHarness();
        h.Chain.SetGroup("x", ("$main.txt", "the main file"), ("thumb.txt", "a variant"), ("notes~of somebody", "abc"));
        await h.Chain.BaseAsync(1, ["a", "b", "c", "d", "lost", "x"], ["x"]);
        await h.Chain.LoseGroupAsync("lost");
        await h.Chain.ApplyAsync(2, "D lost");

        string key = h.Chain.KeyOf("x", "thumb.txt");
        var opened = new List<string?>();

        h.Target.Calling = (operation, k) =>
        {
            if (operation is not "OpenRead" || k?.StartsWith("files/", StringComparison.Ordinal) is not true)
                return;

            opened.Add(k);

            if (k == key && opened.Count(o => o == key) <= failures)
                throw NewUnreachable();
        };

        var result = await h.RestoreAsync(2, 2);
        bool isRead = failures is 2;

        opened.Count(o => o == key).ShouldBe(3);
        opened[^1].ShouldBe(key);
        h.RestoredFiles().ShouldBe(["a", "b", "c", "d", "x"]);
        h.IndeterminateFiles().Files.ShouldBe(["x"]);
        (result.RestoredFiles, result.IndeterminateFiles).ShouldBe((5, 1));
        result.MissingFiles.Select(f => h.Chain.NameOf(f.Guid)).ShouldBe(["lost"]);

        RestoreFileProblemKind[] problems = isRead
            ? [RestoreFileProblemKind.UnknownEntry]
            : [RestoreFileProblemKind.UnknownEntry, RestoreFileProblemKind.UnreadableContent];

        result.FileProblems.Select(p => p.Kind).Order().ShouldBe(problems.Order());
        h.Layout.GetGroupDirectory(h.Chain["x"]).CombineFile("thumb.txt").Exists.ShouldBe(isRead);
    }

    // What is said is in the order of the files, also of those that were tried again.
    [TestMethod]
    public async Task Restore_FilesThatCannotBeRead_AreNamedInOrder()
    {
        await using var h = CreateHarness();
        string[] names = [.. Enumerable.Range(0, 12).Select(i => $"f{i:D2}")];
        await h.Chain.BaseAsync(1, names);
        await h.Chain.ApplyAsync(2, string.Join(',', names[..4].Select(n => $"D {n}")));

        foreach (string name in names[..4])
            await h.Chain.LoseGroupAsync(name);

        HashSet<string> unreadable = [.. names[4..8].Select(n => h.Chain.KeyOf(n, "$main.txt"))];

        h.Target.Calling = (operation, k) =>
        {
            if (operation is "OpenRead" && unreadable.Contains(k!))
                throw NewUnreachable();
        };

        var result = await h.RestoreAsync(2, 2);
        Guid[] missing = [.. names[..8].Select(n => h.Chain[n])];
        Guid[] problems = [.. names[4..8].Select(n => h.Chain[n])];
        Array.Sort(missing, BackupFileOrder.Compare);
        Array.Sort(problems, BackupFileOrder.Compare);

        result.MissingFiles.Select(f => f.Guid).ShouldBe(missing);
        result.FileProblems.Select(p => p.FileId.Guid).ShouldBe(problems);
    }

    // --- The chain that has lost every group ---

    // What it has lost is not of the restore, which is that of a repository without a file.
    [TestMethod]
    [DataRow("deleted before")]
    [DataRow("added after")]
    public async Task Restore_EmptyRepositoryWhoseChainHasLostALeftOutFile_Succeeds(string what)
    {
        await using var h = CreateHarness();
        bool isDeleted = what is "deleted before";
        await h.Chain.BaseAsync(1, isDeleted ? ["x"] : []);
        await h.Chain.ApplyAsync(2);
        await h.Chain.ApplyAsync(3, isDeleted ? "D x" : "A x");
        await h.Chain.LoseGroupAsync("x");

        var result = isDeleted ? await h.RestoreAsync(4, 3) : await h.RestoreAsync(2, 2);
        (result.RestoredFiles, result.MissingFiles.Count, result.SizeCheck).ShouldBe((0, 0, RestoreSizeCheck.BytesMissing));
        h.Layout.IsRepository.ShouldBeTrue();
    }

    // Something of the chain looks as if it could account for the bytes of the lost file, and does not.
    [TestMethod]
    [DataRow("group that is not recorded yet")]
    [DataRow("entry that no backup puts")]
    public async Task Restore_ChainThatHasLostEveryGroup_Fails(string what)
    {
        await using var h = CreateHarness();

        if (what is "group that is not recorded yet")
        {
            await h.Chain.BaseAsync(1, ["x"]);
            await h.Chain.ApplyAsync(2);
            await h.Chain.ApplyAsync(3, "A y", BackupTestApplyStep.ManifestCommitted);
            await h.Chain.LoseGroupAsync("x");
            await h.Chain.LoseGroupAsync("y");

            await h.ShouldFailAsync(BackupTargetErrorKind.NotFound, () => h.RestoreAsync(2, 2));
            return;
        }

        await h.Chain.BaseAsync(1, ["x", "y"]);
        await h.Chain.ApplyAsync(2, "D y");
        await h.Chain.LoseGroupAsync("x");
        await h.Chain.LoseGroupAsync("y");

        await using (var writer = await h.TryOpenWriterAsync())
        {
            await writer.PutAsync(h.Chain.KeyOf("y", "notes~of somebody"), BackupContent.FromBytes("abc"u8.ToArray()), default);
            await writer.FlushAsync(default);
        }

        await h.ShouldFailAsync(BackupTargetErrorKind.NotFound, () => h.RestoreAsync(3, 2));
    }

    // A base puts the marker of an indeterminate file before it copies the group, and the file can be gone by then.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Restore_MarkerOfAFileThatWasNeverCopied_IsNoDamage(bool hasOtherFiles)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, hasOtherFiles ? ["x", "marked"] : [], hasOtherFiles ? ["marked", "never copied"] : ["never copied"]);
        await h.Chain.ApplyAsync(2);

        string[] indeterminate = hasOtherFiles ? ["marked"] : [];
        var result = await h.RestoreAsync(3, 2);

        h.ShouldHave(result, live: hasOtherFiles ? ["x"] : [], indeterminate, leftOut: 0);

        if (!hasOtherFiles)
            return;

        // One that a run has recorded as well was in the chain.
        await h.Chain.ApplyAsync(3, "I lost");
        await h.Chain.LoseGroupAsync("lost");

        h.UseNewDestination();
        result = await h.RestoreAsync(4, 3);
        result.MissingFiles.ShouldBe([new FileId(h.Chain["lost"])]);
        h.IndeterminateFiles().Files.ShouldBe(["marked"]);
    }

    // An apply that was interrupted leaves a plan that names the change set that the chain is as of. One that names another is not of the manifest beside it.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Restore_PlanBesideADamagedManifest_IsReadIfItFollowsTheChain(bool follows)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["old"]);
        var previous = follows ? h.Chain.Info.AsOf : new ChangeSetReference(1, Guid.NewGuid());
        await h.Chain.ApplyAsync(2, "A x", BackupTestApplyStep.ManifestCommitted);

        var header = new ManifestHeader(h.Chain.Address.ChainId, new ChangeSetReference(2, Guid.NewGuid()), 2, previous, RestoreTestHarness.Times(2));
        byte[] plan = RestoreTestHarness.Write(header, [ManifestLine.Added(2, h.Chain["x"], 1)], isPlan: true);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(2), plan);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), []);

        var result = await h.RestoreAsync(2, follows ? 2 : 1);
        result.Gaps.Select(g => (g.ThroughRun, g.IsDamaged)).ShouldBe(follows ? [] : [(2L, true)]);
        h.IndeterminateFiles().Files.ShouldBe(follows ? ["x"] : []);
    }

    // --- The chain that changes under a restore ---

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Restore_ChainThatIsTrimmedMeanwhile_FailsIfTheTrimReachesTheFirstRun(bool reachesFirstRun)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2);
        await h.Chain.ApplyAsync(3);
        await h.Chain.ApplyAsync(4);

        long throughRun = reachesFirstRun ? 3 : 2;
        CommitAtTheEnd(h, h.Chain.Info with { TrimmedThrough = new BackupRunBound(throughRun, RestoreTestHarness.Hour(3)) });

        if (reachesFirstRun)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(3, 4))).Message.ShouldContain("was trimmed through run 3");
            h.ShouldBeNoRepository();
        }
        else
        {
            await h.RestoreAsync(3, 4);
            h.Layout.IsRepository.ShouldBeTrue();
        }
    }

    [TestMethod]
    public async Task Restore_ChainThatIsMarkedAsBeingDeletedMeanwhile_Fails()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        CommitAtTheEnd(h, h.Chain.Info with { Closing = new BackupChainClosing(1, null), IsBeingDeleted = true });

        (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1))).Message.ShouldContain("is being deleted");
        h.ShouldBeNoRepository();
    }

    [TestMethod]
    public async Task Restore_ChainThatIsDeletedMeanwhile_Fails()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);

        h.StepHook = (step, _) =>
        {
            if (step is RestoreStep.FilesCompleted)
                h.Target.Writer.DeleteChainAsync(default).AsTask().GetAwaiter().GetResult();
        };

        var exception = await Should.ThrowAsync<BackupTargetException>(() => h.RestoreAsync(2, 1));
        exception.Kind.ShouldBe(BackupTargetErrorKind.NotFound);
        exception.Message.ShouldContain("was deleted while it was being restored");
        h.ShouldBeNoRepository();
    }

    // --- Failures ---

    // Each point of a restore, with an exception thrown there, the lease lost there, and the restore cancelled there. The info file is there at none of them but
    // the last, which RestoreWriterTestHarness checks.
    [TestMethod]
    [DataRow(nameof(RestoreStep.ChainOpened))]
    [DataRow(nameof(RestoreStep.ManifestsCopied))]
    [DataRow(nameof(RestoreStep.DirectoriesCreated))]
    [DataRow(nameof(RestoreStep.GroupCopying))]
    [DataRow(nameof(RestoreStep.FileWritten))]
    [DataRow(nameof(RestoreStep.LostFilePlaced))]
    [DataRow(nameof(RestoreStep.FilesCompleted))]
    [DataRow(nameof(RestoreStep.ChainInfoReadAgain))]
    [DataRow(nameof(RestoreStep.InfoFileMoved))]
    public async Task Restore_ThatEndsAtAPoint_LeavesNoRepository_AndCanBeMadeAgain(string at)
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "A y");

        var where = Enum.Parse<RestoreStep>(at);
        using var cancelling = new CancellationTokenSource();
        Action? action = null;

        h.StepHook = (step, _) =>
        {
            if (step == where)
                action?.Invoke();
        };

        action = () => throw new IOException("The volume is full.");
        (await h.ShouldFailAsync<IOException>(() => h.RestoreAsync(2, 2))).Message.ShouldBe("The volume is full.");
        await ShouldBeRefusedUntilEmptyAsync();

        // Once the info file has its name the restore is made.
        if (where is not RestoreStep.InfoFileMoved)
        {
            action = h.Target.LoseLease;
            await h.ShouldFailAsync(BackupTargetErrorKind.LeaseLost, () => h.RestoreAsync(2, 2));
            await ShouldBeRefusedUntilEmptyAsync();

            action = cancelling.Cancel;
            await h.ShouldFailAsync<OperationCanceledException>(() => h.RestoreAsync(2, Lost, cancellationToken: cancelling.Token));
            await ShouldBeRefusedUntilEmptyAsync();
        }

        action = null;
        h.ShouldHave(await h.RestoreAsync(2, 2), live: ["x"], indeterminate: ["y"], leftOut: 0);

        async Task ShouldBeRefusedUntilEmptyAsync()
        {
            h.Destination.Exists.ShouldBe(where >= RestoreStep.DirectoriesCreated);

            if (!h.Destination.Exists)
                return;

            // What is left is no repository, cannot be made one, and is not taken for an empty directory.
            await using (var repo = FileRepoTestHarness.NewRepo(h.Owners, configure: o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1)))
            {
                repo.Owner.Layout.InfoFileWait = TimeSpan.Zero;

                await Should.ThrowAsync<IOException>(() => repo.EnsureInitializedAsync(Token));
                await Should.ThrowAsync<InvalidOperationException>(() => repo.EnsureCreatedAsync(Token));
            }

            var current = action;
            action = null;
            (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(2, 2))).Message.ShouldContain("empty or missing");
            action = current;

            h.Destination.Delete(recursive: true);
        }
    }

    // Every call on the target in turn fails once and is right the next time, every object that a listing gives, and the first reading of every stream. How many readings follow that one is
    // up to the target, so they are not counted.
    [TestMethod]
    public async Task Restore_TargetThatFailsAnywhere_LeavesNoRepository()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "A y, I z");
        await h.Chain.ApplyAsync(3, "A new", BackupTestApplyStep.GroupsCopied);

        var operations = new HashSet<string>();
        int failing = 0;

        while (true)
        {
            int calls = 0;
            string last = string.Empty;
            string failed = string.Empty;
            failing++;

            h.Target.Calling = (operation, key) =>
            {
                bool isCounted = operation is not "Read" || last is not "Read";
                last = operation;

                if (!isCounted || ++calls != failing)
                    return;

                operations.Add(failed = $"{operation} {key?.Split('/')[0]}");
                throw new BackupTargetException(BackupTargetErrorKind.Refused, "The target refuses.");
            };

            var restore = h.RestoreAsync(2, 2);
            await ((Task)restore).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (calls < failing)
            {
                h.ShouldHave(await restore, live: ["x"], indeterminate: ["y", "z"], leftOut: 1, RestoreSizeCheck.NotCheckedUnfinishedBackup);
                break;
            }

            // One object that cannot be read the first time is read the second time, and the restore is right.
            if (failed.StartsWith("OpenRead files", StringComparison.Ordinal) || failed.StartsWith("Read files", StringComparison.Ordinal) ||
                failed.StartsWith("OpenRead backups", StringComparison.Ordinal) || failed.StartsWith("Read backups", StringComparison.Ordinal))
            {
                h.ShouldHave(await restore, live: ["x"], indeterminate: ["y", "z"], leftOut: 1, RestoreSizeCheck.NotCheckedUnfinishedBackup);
                h.UseNewDestination();
                continue;
            }

            (await Should.ThrowAsync<BackupTargetException>(() => restore)).Kind.ShouldBe(BackupTargetErrorKind.Refused);
            h.ShouldBeNoRepository();
            h.UseNewDestination();
        }

        TestContext.WriteLine($"{failing - 1} places.");

        operations.ShouldBe(
            [
                "OpenWriter ", "OpenRead chain.info", "Read chain.info", "List backups", "OpenRead backups", "Read backups", "List indeterminate", "List files",
                "OpenRead files", "Read files",
            ],
            ignoreOrder: true);
    }

    [TestMethod]
    public async Task Restore_WhoseLeaseTheTargetTakes_Fails()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x", "y", "z"]);
        int groups = 0;

        h.StepHook = (step, _) =>
        {
            if (step is RestoreStep.GroupCopying && ++groups is 2)
                h.TakeLeaseAwayAsync().GetAwaiter().GetResult();
        };

        await h.ShouldFailAsync(BackupTargetErrorKind.LeaseLost, () => h.RestoreAsync(2, 1));
        groups.ShouldBe(2);
    }

    [TestMethod]
    public async Task Restore_HoldsTheChain_AndDoesNotGetOneThatIsHeld()
    {
        await using var h = CreateHarness();
        await h.Chain.BaseAsync(1, ["x"]);
        int checks = 0;

        h.StepHook = (_, _) =>
        {
            Should.Throw<BackupTargetException>(() => h.TryOpenWriterAsync().AsTask()).Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
            checks++;
        };

        await h.RestoreAsync(2, 1);
        checks.ShouldBeGreaterThan(5);

        // Given up afterwards.
        await h.Chain.ApplyAsync(2);
    }

    // A chain in which every row of the table of the plan's section 11 has a file, for a restore from run 4 through run 6. Its newest run is 9.
    private static async Task CreateChainWithEveryRowAsync(RestoreWriterTestHarness h)
    {
        await h.Chain.BaseAsync(
            1, ["old", "deleted before", "deleted in", "deleted after", "indeterminate at the base", "resolved before"],
            indeterminateFiles: ["indeterminate at the base", "resolved before"]);

        await h.Chain.ApplyAsync(2, "A added before, D deleted before, A added and deleted before, I marked, I resolved in, I resolved after");
        await h.Chain.ApplyAsync(3, "R resolved before, D added and deleted before");
        await h.Chain.ApplyAsync(4, "A added in, D deleted in");
        await h.Chain.ApplyAsync(5, "R resolved in, A added in and deleted after");
        await h.Chain.ApplyAsync(6);
        await h.Chain.ApplyAsync(7, "A added after, D deleted after, D added in and deleted after, R resolved after");
        await h.Chain.ApplyAsync(8, "A added and deleted after");
        await h.Chain.ApplyAsync(9, "D added and deleted after");
    }

    // Commits a chain.info through the writer that the restore holds, as a trimmer that had stalled can on some targets.
    private static void CommitAtTheEnd(RestoreWriterTestHarness h, BackupChainInfoFile info)
    {
        h.StepHook = (step, _) =>
        {
            if (step is RestoreStep.FilesCompleted)
            {
                h.Target.Writer.CommitAsync(
                    BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(info.GetContent(Guid.NewGuid())), BackupCondition.None, default)
                    .AsTask().GetAwaiter().GetResult();
            }
        };
    }

    private static List<(long? AfterRun, long ThroughRun, bool IsDamaged)> Gaps(RestoreResult result)
    {
        return [.. result.Gaps.Select(g => (g.AfterRun, g.ThroughRun, g.IsDamaged))];
    }

    // A restore of a base at the run 1 that leaves out the one object of a file.
    private static async Task<RestoreFileProblem> ShouldLeaveOutAsync(
        RestoreWriterTestHarness h, string key, string name, RestoreFileProblemKind kind = RestoreFileProblemKind.DamagedContent)
    {
        var result = await h.RestoreAsync(2, 1);
        result.MissingFiles.ShouldBe([new FileId(h.Chain[name])]);
        h.RestoredFiles().ShouldNotContain(name);

        var problem = result.FileProblems.Single();
        problem.Kind.ShouldBe(kind);
        problem.Message.ShouldContain(key);

        return problem;
    }

    private static BackupTargetException NewUnreachable() => new(BackupTargetErrorKind.Unreachable, "The connection broke.");

    private async Task<string> ReadAsync(FileRepo repo, FileId file)
    {
        await using var stream = await repo.OpenAsync(file, FileAccessPattern.Sequential, Token);
        using var reader = new StreamReader(stream);

        return await reader.ReadToEndAsync(Token);
    }

    private async Task<string> ReadVariantAsync(FileRepo repo, FileId file, string variantId)
    {
        await using var stream = await repo.OpenVariantAsync(file, variantId, FileAccessPattern.Sequential, Token);
        using var reader = new StreamReader(stream);

        return await reader.ReadToEndAsync(Token);
    }

    private protected abstract RestoreWriterTestHarness CreateHarness(BackupTargetContent content = BackupTargetContent.AllFiles);
}
