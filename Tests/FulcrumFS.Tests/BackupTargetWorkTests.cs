using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The work on a target beside its passes: the highest run that it holds and the closing of a chain. And the owner with its own work, as an application gets it:
// a run wakes the worker, a wait returns when the target has the run, and a target that is stopped holds the gate.
[PrefixTestClass]
public sealed class BackupTargetWorkTests
{
    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // --- The highest run ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HighestRun_IsThatOfAllChainsOfTheRepository_ByTheirManifestsAndWhatTheyAreAsOf(bool isFileSystem)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.OpenOwnerAsync();
        (await AskAsync()).ShouldBe(0);

        await h.MakeBaseAsync();
        Guid[] openChains = [];
        (await AskAsync()).ShouldBe(1);

        // A manifest that is one run ahead, and one that a trim has removed.
        var header = new ManifestHeader(h.Address.ChainId, Reference(7), 7, Reference(1), Times(7));
        await h.CommitAsync(BackupChainLayout.GetManifestKey(7), RestoreTestHarness.Write(header, []));
        (await AskAsync()).ShouldBe(7);
        await h.ChangeInfoAsync(info => info with { AsOf = Reference(12) });
        (await AskAsync()).ShouldBe(12);

        // The plan of an apply that never committed counts for nothing. Neither do the chains of another repository.
        await h.CommitAsync(BackupChainLayout.GetPlanKey(20), RestoreTestHarness.Write(header, [], isPlan: true));
        await AddChainAsync(new(Guid.NewGuid(), Guid.NewGuid()), 30, isClosed: false);
        (await AskAsync()).ShouldBe(12);
        openChains.ShouldBe([h.Address.ChainId]);

        // Another chain of the repository does, also one that is closed.
        await AddChainAsync(new(h.Address.RepositoryId, Guid.NewGuid()), 15, isClosed: true);
        (await AskAsync()).ShouldBe(15);
        openChains.ShouldBe([h.Address.ChainId]);
        var open = new BackupChainAddress(h.Address.RepositoryId, Guid.NewGuid());
        await AddChainAsync(open, 14, isClosed: false);
        (await AskAsync()).ShouldBe(15);
        openChains.ShouldBe([h.Address.ChainId, open.ChainId], ignoreOrder: true);

        // A chain whose chain.info cannot be read holds up no new chain.
        await h.CommitAsync(BackupChainLayout.ChainInfoFileKey, "something"u8.ToArray());
        await h.CommitAsync(BackupChainLayout.GetManifestKey(16), RestoreTestHarness.Write(header, []));
        (await AskAsync()).ShouldBe(16);
        openChains.ShouldBe([open.ChainId]);

        async Task<long> AskAsync()
        {
            var request = new BackupTargetRequest(TargetId, h.Address.RepositoryId);
            var holdings = await new BackupTargetWork(h.Owner, h.Repo.Time).GetHoldingsAsync(h.Target, request, TestContext.CancellationToken);
            openChains = [.. holdings.OpenChains.Select(c => c.ChainId)];

            return holdings.HighestRun;
        }

        async Task AddChainAsync(BackupChainAddress address, long run, bool isClosed)
        {
            await using var writer = await h.Target.OpenWriterAsync(address, BackupChainOpenMode.CreateIfMissing, TestContext.CancellationToken);

            var info = new BackupChainInfoFile(address.ChainId, address.RepositoryId, BackupTargetContent.AllFiles, Policy)
            {
                AsOf = Reference(run),
                FirstRestorableRun = 2,
                Closing = isClosed ? new BackupChainClosing(run, null) : null,
            };

            await CommitAsync(writer, BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));
        }
    }

    [TestMethod]
    public async Task HighestRun_LeavesOutAChainThatIsDeletedOnceItWasListed()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        await h.OpenOwnerAsync();

        h.Fake.Calling = async call =>
        {
            if (call.Operation is not FakeBackupOperation.OpenReader)
                return;

            h.Fake.Calling = null;
            await using var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, TestContext.CancellationToken);
            await writer.DeleteChainAsync(TestContext.CancellationToken);
        };

        var request = new BackupTargetRequest(TargetId, h.Address.RepositoryId);
        var holdings = await new BackupTargetWork(h.Owner, h.Repo.Time).GetHoldingsAsync(h.Target, request, TestContext.CancellationToken);
        (holdings.HighestRun, holdings.OpenChains.Count).ShouldBe((0, 0));
        h.Fake.Calling.ShouldBeNull();
    }

    // --- Closing ---

    [TestMethod]
    [DataRow(false, BackupTimeValidation.SystemClock)]
    [DataRow(true, BackupTimeValidation.SystemClock)]
    [DataRow(false, BackupTimeValidation.ReferenceSource)]
    public async Task Close_RecordsTheRunAndATimeThatIsValidated_AndIsDoneOnce(bool isFileSystem, BackupTimeValidation validation)
    {
        await using var h = await CreateAsync(isFileSystem);
        await h.MakeBaseAsync();
        await h.ChangeInfoAsync(info => info.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(30), "x") { TimeValidation = validation }));
        await h.OpenOwnerAsync();
        var before = await h.ReadInfoAsync();

        // A clock that is behind the seal of the last run in the chain gives no time.
        h.Repo.Time.UtcNow = new DateTimeOffset(Times(1).SealedAt).AddHours(1);
        await CloseAsync(h.Address.ChainId);

        var after = await h.ReadInfoAsync();
        DateTime? time = validation is BackupTimeValidation.SystemClock ? h.Repo.Time.UtcNow.UtcDateTime : null;
        after.Closing.ShouldBe(new BackupChainClosing(1, time));
        after.ShouldBe(before with { Closing = after.Closing, WriteId = after.WriteId });

        // Again, and for a chain that is not there, there is nothing to do.
        h.Repo.Time.UtcNow += TimeSpan.FromHours(1);
        await CloseAsync(h.Address.ChainId);
        (await h.ReadInfoAsync()).ShouldBe(after);
        await CloseAsync(Guid.NewGuid());
        (await FileSystemBackupTestChain.ListChainsAsync(h.Target)).ShouldBe([h.Address]);

        // The target that still had it is stopped from now on.
        (await h.PassAsync(1)).Failure.ShouldBeOfType<BackupTargetStoppedException>();

        Task CloseAsync(Guid chainId)
        {
            var work = new BackupTargetWork(h.Owner, h.Repo.Time);
            return work.CloseChainAsync(h.Target, new BackupTargetRequest(TargetId, h.Address.RepositoryId), chainId, TestContext.CancellationToken);
        }
    }

    // --- The owner with its own work ---

    // Nothing is given to the owner but the services, as the repository gives them.
    [TestMethod]
    public async Task OwnerWithServices_WorksOnItsTargetsByItself()
    {
        await using var h = await CreateAsync(isFileSystem: true);
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=main");
        h.Seal(ChangeSetLine.Added(File(1)));
        await h.OpenOwnerAsync(withDefaultWork: true);

        // No run has completed in this session yet, so the target is behind and nothing is started.
        h.Status.State.ShouldBe(BackupTargetState.Behind);
        (h.Status.AppliedThroughRun, h.Status.ChainBytes).ShouldBe((1, null));

        h.CompleteRun(2);
        await h.Owner.WaitForTargetsAsync(null, null, TestContext.CancellationToken).WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);

        // The wait is over as soon as the cursor has the run, and the pass has its writer to give up after that.
        h.Status.AppliedThroughRun.ShouldBe(2);
        await h.WaitForTheEndAsync();

        (h.Status.State, h.Status.AppliedThroughRun, h.Status.ChainBytes).ShouldBe((BackupTargetState.UpToDate, 2, 4));
        h.Status.LastAppliedAt.ShouldBe(h.Repo.Time.GetUtcNow());
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBe(Reference(2));
        GroupsOf(await h.ReadChainAsync()).ShouldContainKey(File(1));
    }

    [TestMethod]
    public async Task WaitForTheTargets_MakesThePassThatARunCouldNotFinish_AndAStoppedTargetHoldsTheGate()
    {
        await using var h = await CreateAsync();
        await h.MakeBaseAsync();
        h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=main");
        h.Seal(ChangeSetLine.Added(File(1)));
        await h.OpenOwnerAsync(withDefaultWork: true);

        h.Fake.Fail(new(FakeBackupOperation.Put, BackupTargetErrorKind.Unreachable));
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBe(Reference(1));

        (await h.Owner.WaitForTargetsAsync(2, TargetId, TestContext.CancellationToken)).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(2);
        await h.WaitForTheEndAsync();
        (h.Status.State, h.Status.Failure).ShouldBe((BackupTargetState.UpToDate, null));
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBe(Reference(2));

        await h.ChangeInfoAsync(info => info with { AsOf = new ChangeSetReference(2, Guid.NewGuid()) });
        h.Seal();
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Stopped);
        var status = (await h.Owner.WaitForTargetsAsync(null, null, TestContext.CancellationToken)).ShouldHaveSingleItem();
        (status.State, status.AppliedThroughRun).ShouldBe((BackupTargetState.Stopped, 2));
        h.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
    }
}
