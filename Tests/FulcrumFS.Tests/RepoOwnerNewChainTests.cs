using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.PolicyCallTestSupport;

namespace FulcrumFS;

// The call that starts a new chain for a target (the plan's 9.1): what it takes away and in which order, an interruption between, what the workers forget of the old
// chain, and what the gate holds until the new one has its base. The runs are real, and the work on the targets is scripted.
[PrefixTestClass]
public sealed class RepoOwnerNewChainTests
{
    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task NewChain_ForATargetThatIsStopped_IsStartedByTheNextRun_AndTheOldOneIsClosed()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        var other = CursorChain(h.Repo.Layout, "offsite").ShouldNotBeNull();
        h.Work.Script("local", _ => throw new BackupTargetStoppedException("The chain is not the one."));
        var file = h.Repo.CreateExistingFile();
        await run.CommittedAsync(deletes: file);
        await CallAsync(run);
        await h.WaitForStateAsync("local", BackupTargetState.Stopped);
        await h.SettleAsync(2, "offsite");

        (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldBeEmpty();
        h.Work.Closings.ShouldBe([("local", chain)]);
        TargetFiles(h.Repo.Layout).ShouldBe(["offsite"]);
        var status = h.StatusOf("local");
        (status.State, status.AppliedThroughRun, status.Failure).ShouldBe((BackupTargetState.Behind, null, null));
        (h.Targets.IsRunDue, h.Owner.RunDue.HasFlag(RepoRunDue.LeftByOperation)).ShouldBe((true, true));

        // Nothing goes before the base is complete, whatever the other target has. The file was deleted before it, so the new chain never gets it.
        h.Work.Script("local", null);
        var held = h.Work.HoldNext("local");
        (await CallAsync(run)).SealedRun.ShouldBe(3);
        (await held.EnteredAsync()).StartsBase.ShouldBeTrue();
        await h.SettleAsync(3, "offsite");
        (run.WhereIs(file), h.Targets.ReadGate().DestroyableThrough).ShouldBe(("retained", null));

        held.Release();
        await h.SettleAsync(3, "local");
        CursorChain(h.Repo.Layout, "local").ShouldNotBeNull().ShouldNotBe(chain);
        CursorChain(h.Repo.Layout, "offsite").ShouldBe(other);
        await RepoOwnerTestHarness.WaitUntilAsync(() => run.WhereIs(file) is "gone" && SealedChangeSets.FileNames(h.Repo.Layout).Count is 0);
    }

    // A base that is under way has no cursor. With its file in place the next pass would go on with the chain that is given up.
    [TestMethod]
    public async Task NewChain_WhileABaseIsUnderWay_IsAnotherOne()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);

        h.Work.Script("local", async pass =>
        {
            if (pass.StartsBase)
                await pass.WriteBaseAsync(new BackupBaseFile(Guid.NewGuid(), pass.Target.Content, pass.Through));

            await Task.Delay(System.Threading.Timeout.Infinite, pass.CancellationToken);
        });

        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Repo.Layout.Backup.GetBaseFile("local").Exists);
        var chain = BaseChain(h.Repo.Layout, "local").ShouldNotBeNull();

        (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldBeEmpty();
        TargetFiles(h.Repo.Layout).ShouldBeEmpty();
        h.Work.Closings.ShouldBe([("local", chain)]);

        h.Work.Script("local", null);
        await CallAsync(run);
        await h.SettleAsync(2, "local");
        CursorChain(h.Repo.Layout, "local").ShouldNotBeNull().ShouldNotBe(chain);

        // Asked for once more before the run has begun, there is nothing to give up.
        await h.Owner.StartNewBackupChainAsync("local", Token);
        int closings = h.Work.Closings.Count;
        (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldBeEmpty();
        h.Work.Closings.Count.ShouldBe(closings);
    }

    // The worker of the target stays the same. A pass of the old chain that hangs and then finds it wrong must not stop the new one.
    [TestMethod]
    public async Task PassOfTheOldChain_ThatReportsAStopLate_DoesNotStopTheNewOne()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        await run.CommittedAsync(adds: 1);
        await CallAsync(run);
        await held.EnteredAsync();

        // The chain cannot be closed while the pass may be writing to it.
        var left = (await h.Owner.StartNewBackupChainAsync("local", Token).WaitAsync(Timeout, Token)).ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("local", chain));
        left.Failure.ShouldBeOfType<TimeoutException>();
        h.StatusOf("local").ChainsToClose.ShouldHaveSingleItem().ChainId.ShouldBe(chain);

        held.Fail(new BackupTargetStoppedException("The old chain is not the one."));
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Work.IsRunning("local"));
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").Failure is null);
        h.StatusOf("local").State.ShouldBe(BackupTargetState.Behind);

        await CallAsync(run);
        await h.SettleAsync(3, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 0);
        h.Work.Closings.ShouldBe([("local", chain)]);
        CursorChain(h.Repo.Layout, "local").ShouldNotBeNull().ShouldNotBe(chain);
    }

    // The same before the first chain has been begun: the files of the target say nothing about it then.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stop_BeforeAChainWasBegun_IsForgottenWithTheNewOne(bool isReportedLate)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        await CallAsync(run);
        await held.EnteredAsync();
        TargetFiles(h.Repo.Layout).ShouldBeEmpty();

        if (!isReportedLate)
        {
            held.Fail(new BackupTargetStoppedException("The target cannot be written to."));
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").State is BackupTargetState.Stopped);
        }

        (await h.Owner.StartNewBackupChainAsync("local", Token).WaitAsync(Timeout, Token)).ShouldBeEmpty();

        if (isReportedLate)
        {
            held.Fail(new BackupTargetStoppedException("The target cannot be written to."));
            await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Work.IsRunning("local"));
        }

        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").Failure is null);
        await CallAsync(run);
        await h.SettleAsync(2, "local");
    }

    // Until the cursor is gone the target has its old chain, and goes on with it. From then on it has none, and the next run starts another.
    [TestMethod]
    [DataRow(nameof(RepoOwnerStep.PolicyChangeEntered), false)]
    [DataRow(nameof(RepoOwnerStep.TargetBaseFileDropped), false)]
    [DataRow(nameof(RepoOwnerStep.TargetCursorDropped), true)]
    public async Task NewChain_InterruptedAtAStep_IsAskedForOrNot(string interruptedAt, bool isAskedFor)
    {
        foreach (bool isRestarted in new[] { false, true })
        {
            await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
            h.Work.KeepEverything();
            var run = await StartChainsAsync(h);
            var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();

            // One that an interruption at the end of a base has left beside the cursor.
            BackupTargetWorkTestHarness.WriteBase(h.Repo, "local", chain, 1);
            InterruptAt(h.Owner, Enum.Parse<RepoOwnerStep>(interruptedAt));
            await Should.ThrowAsync<InterruptedException>(() => h.Owner.StartNewBackupChainAsync("local", Token));
            h.Owner.StepHook = null;
            CursorChain(h.Repo.Layout, "local").ShouldBe(isAskedFor ? null : chain);

            if (isRestarted)
            {
                await h.Owner.DisposeAsync();
                await h.OpenOwnerAsync();
                run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
            }

            h.Work.OpenChains = _ => [OpenChain(h, chain)];
            await run.CommittedAsync(adds: 1);
            await CallAsync(run);
            await h.SettleAsync(2, "local");
            var now = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
            (now == chain).ShouldBe(!isAskedFor);
            h.StatusOf("local").State.ShouldBe(BackupTargetState.UpToDate);

            if (!isAskedFor)
            {
                h.Work.Closings.ShouldBeEmpty();
            }
            else if (!isRestarted)
            {
                await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Closings.Contains(("local", chain)));
                h.StatusOf("local").OtherOpenChains.ShouldBeEmpty();
            }
            else
            {
                // Nothing knows of it any more, so nothing closes it. The status names it.
                (h.Work.Closings.Count, h.Targets.GetChainsToClose().Count).ShouldBe((0, 0));
                h.StatusOf("local").OtherOpenChains.ShouldHaveSingleItem().ChainId.ShouldBe(chain);
            }
        }
    }

    // A file that cannot be deleted leaves the target as it was: with its old chain, and stopped if it was.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task NewChain_ThatCannotRemoveAFile_Fails_AndTheTargetGoesOnAsItWas(int failsFrom)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        h.Work.Script("local", _ => throw new BackupTargetStoppedException("The chain is not the one."));
        await run.CommittedAsync(adds: 1);
        await CallAsync(run);
        await h.WaitForStateAsync("local", BackupTargetState.Stopped);
        int deletions = 0;

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TargetFileDropping && ++deletions >= failsFrom)
                throw new IOException("Something has the file open.");
        };

        await Should.ThrowAsync<IOException>(() => h.Owner.StartNewBackupChainAsync("local", Token));
        deletions.ShouldBeGreaterThan(failsFrom);
        CursorChain(h.Repo.Layout, "local").ShouldBe(chain);
        (h.StateOf("local"), h.Work.Closings.Count, h.Targets.GetChainsToClose().Count).ShouldBe(((BackupTargetState.Stopped, 1L), 0, 0));

        // A deletion that fails once is made again.
        deletions = failsFrom - 3;
        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TargetFileDropping && ++deletions == failsFrom - 2)
                throw new IOException("Something has the file open.");
        };

        (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldBeEmpty();
        h.Work.Closings.ShouldBe([("local", chain)]);
    }

    // A base file that was beside the cursor is gone by then, and the target goes on without it.
    [TestMethod]
    public async Task NewChain_ThatCannotRemoveTheCursor_GoesByWhatIsLeft()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local");
        await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        BackupTargetWorkTestHarness.WriteBase(h.Repo, "local", chain, 1);
        await h.Owner.DisposeAsync();
        await h.OpenOwnerAsync();
        await h.Owner.EnsureLockAsync(Token);
        h.Targets.IsWorkDue.ShouldBeTrue();
        int deletions = 0;

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TargetFileDropping && ++deletions >= 2)
                throw new IOException("Something has the file open.");
        };

        await Should.ThrowAsync<IOException>(() => h.Owner.StartNewBackupChainAsync("local", Token));
        h.Owner.StepHook = null;
        (BaseChain(h.Repo.Layout, "local"), CursorChain(h.Repo.Layout, "local")).ShouldBe((null, chain));

        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        await run.CommittedAsync(adds: 1);
        BackupTargetPosition? seen = null;

        h.Work.Script("local", pass =>
        {
            seen = pass.Position;
            return ScriptedBackupTargetWork.SucceedAsync(pass);
        });

        await CallAsync(run);
        await h.SettleAsync(2, "local");
        (seen.ShouldNotBeNull().Base, seen.Cursor.ShouldNotBeNull().ChainId).ShouldBe((null, chain));
    }

    // What is on disk decides: without its files the target has given the chain up, whatever the call ended with.
    [TestMethod]
    public async Task NewChain_ThatFailsAlthoughTheFilesAreGone_HasGivenTheOldOneUp()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();

        h.Owner.StepHook = step =>
        {
            if (step is not RepoOwnerStep.TargetFileDropping)
                return;

            h.Repo.Layout.Backup.GetCursorFile("local").Delete();
            throw new IOException("The deletion was made, and its answer was lost.");
        };

        await Should.ThrowAsync<IOException>(() => h.Owner.StartNewBackupChainAsync("local", Token));
        h.Owner.StepHook = null;
        h.Targets.GetChainsToClose().ShouldHaveSingleItem().ChainId.ShouldBe(chain);
        h.Targets.IsRunDue.ShouldBeTrue();

        await CallAsync(run);
        await h.SettleAsync(2, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 0);
        h.Work.Closings.ShouldBe([("local", chain)]);
        CursorChain(h.Repo.Layout, "local").ShouldNotBeNull().ShouldNotBe(chain);
    }

    [TestMethod]
    [DataRow(nameof(RepoOwnerStep.PolicyChangeEntered))]
    [DataRow(nameof(RepoOwnerStep.TargetBaseFileDropped))]
    public async Task NewChain_WhoseOwnershipIsLost_LeavesTheCursorToTheNewOwner(string lostAt)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        LoseAfter(h.Owner, Enum.Parse<RepoOwnerStep>(lostAt));
        (await Should.ThrowAsync<IOException>(() => h.Owner.StartNewBackupChainAsync("local", Token))).Message.ShouldContain("session ended");
        CursorChain(h.Repo.Layout, "local").ShouldBe(chain);
        h.Work.Closings.ShouldBeEmpty();

        (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldBeEmpty();
        h.Work.Closings.ShouldBe([("local", chain)]);
    }

    // What a session start stops a target for is no reason to refuse it a new chain. A cursor that cannot be read names no chain that could be closed, and the
    // call says so.
    [TestMethod]
    public async Task NewChain_ForATargetWhoseCursorCannotBeRead_IsStarted()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await StartChainsAsync(h);
        await h.Owner.DisposeAsync();
        File.WriteAllText(h.Repo.Layout.Backup.GetCursorFile("local").PathExport, "nothing");
        await h.OpenOwnerAsync();
        h.StatusOf("local").State.ShouldBe(BackupTargetState.Stopped);

        var left = (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("local", null));
        left.Failure.ShouldBeOfType<InvalidDataException>().Message.ShouldContain(h.Repo.Layout.Backup.GetCursorFile("local").PathDisplay);
        h.Targets.GetChainsToClose().ShouldBeEmpty();
        h.StatusOf("local").State.ShouldBe(BackupTargetState.Behind);
        (await CallAsync(RepoHousekeepingTestHarness.Over(h.Repo, h.Owner))).SealedRun.ShouldBe(2);
        await h.SettleAsync(2, "local");
        h.Work.Closings.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task NewChain_ForATargetWhoseFilesNameTwoChains_GivesBothUp()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await StartChainsAsync(h);
        var (chain, begun) = (CursorChain(h.Repo.Layout, "local").ShouldNotBeNull(), Guid.NewGuid());
        BackupTargetWorkTestHarness.WriteBase(h.Repo, "local", begun, 1);
        h.Work.Closing = (_, _) => throw new IOException("The target is away.");

        var left = await h.Owner.StartNewBackupChainAsync("local", Token);
        left.Select(c => c.ChainId).ShouldBe([chain, begun], ignoreOrder: true);
        left.ShouldAllBe(c => c.TargetId == "local" && c.Failure is IOException);
    }

    // A chain that is not known can be closed by nothing, so a result has to name it: that of the next call if the one that gave it up fails.
    [TestMethod]
    [DataRow("new chain")]
    [DataRow("change")]
    [DataRow("removal")]
    public async Task ChainThatIsNotKnown_OfACallThatFails_IsNamedByTheNext(string next)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local", "offsite");
        await StartChainsAsync(h);
        File.WriteAllText(h.Repo.Layout.Backup.GetCursorFile("local").PathExport, "nothing");
        InterruptAt(h.Owner, RepoOwnerStep.TargetCursorDropped);
        await Should.ThrowAsync<InterruptedException>(() => h.Owner.StartNewBackupChainAsync("local", Token));
        h.Owner.StepHook = null;

        var left = next switch
        {
            "new chain" => await h.Owner.StartNewBackupChainAsync("local", Token),
            "change" => (await h.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.RemoveTargets, Token)).ChainsLeftOpen,
            _ => (await h.Owner.RemoveBackupPolicyAsync(Token)).ChainsLeftOpen,
        };

        (left.ShouldHaveSingleItem().TargetId, left[0].ChainId).ShouldBe(("local", null));

        // Once is enough.
        if (next is "new chain")
            (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldBeEmpty();
    }

    // The same of a change of the policy that fails once it has removed a leftover.
    [TestMethod]
    public async Task LeftoverThatIsNotKnown_OfAChangeThatFails_IsNamedByTheNext()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        File.WriteAllText(h.Repo.Layout.Backup.GetCursorFile("offsite").PathExport, "nothing");
        InterruptAt(h.Owner, RepoOwnerStep.PolicyDirectoriesReady);
        await Should.ThrowAsync<InterruptedException>(() => h.Owner.SetBackupPolicyAsync(NewPolicy("local", "third"), BackupPolicyChanges.None, Token));
        h.Owner.StepHook = null;

        // Also if it changes nothing.
        var left = (await h.Owner.SetBackupPolicyAsync(h.Owner.BackupPolicy!, BackupPolicyChanges.None, Token)).ChainsLeftOpen.ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("offsite", null));
    }

    // A leftover of another target that the call removes, or that the session start has removed, is named by no other result.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LeftoverOfAnotherTargetThatIsNotKnown_IsNamedByTheCallThatStartsAChain(bool isRemovedByASessionStart)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await StartChainsAsync(h);
        var file = h.Repo.Layout.Backup.GetCursorFile("offsite");

        if (isRemovedByASessionStart)
            await h.Owner.DisposeAsync();

        File.WriteAllText(file.PathExport, "nothing");

        if (isRemovedByASessionStart)
            await h.OpenOwnerAsync();

        var left = (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldHaveSingleItem();
        (left.TargetId, left.ChainId).ShouldBe(("offsite", null));
        left.Failure.ShouldNotBeNull().Message.ShouldContain(file.PathDisplay);
        file.Exists.ShouldBeFalse();
    }

    // The files that name the chain are read by this call alone, and are no longer there when it is to be closed.
    [TestMethod]
    public async Task OldChain_WhoseTargetIsAway_IsReturned_AndClosedByALaterRun()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = await StartChainsAsync(h);
        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        h.Work.Closing = (_, _) => throw new IOException("The target is away.");

        var left = (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldHaveSingleItem();
        (left.TargetId, left.ChainId, left.Failure?.Message).ShouldBe(("local", chain, "The target is away."));

        h.Work.Closing = (_, _) => Task.CompletedTask;
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 0);
        await h.SettleAsync(2, "local");
    }

    [TestMethod]
    public async Task NewChain_ThatCannotBeBegun_IsRefused_AndTheOldOneStays()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await StartChainsAsync(h);
        string before = RepoOwnerTestHarness.TreeSnapshot(h.Repo.Layout.Backup.TargetsDirectory);

        (await RefusedAsync(h.Owner, "offsite")).ShouldContain("names no target with the ID 'offsite'");
        h.Provider.IsUnknown = _ => true;
        (await RefusedAsync(h.Owner, "local")).ShouldContain("knows no target with the ID 'local'");
        await h.Owner.DisposeAsync();

        await using (var owner = h.Repo.NewOwner())
            (await RefusedAsync(owner, "local")).ShouldContain("has no backup services");

        RepoOwnerTestHarness.TreeSnapshot(h.Repo.Layout.Backup.TargetsDirectory).ShouldBe(before);

        var repo = new RepoOwnerTestHarness();
        await using var none = await repo.OpenNewOwnerAsync();
        (await RefusedAsync(none, "local")).ShouldContain("has no backup policy");
    }

    // --- The other chains of a target ---

    // Those that were open when the target was asked before the base, but for one that the instance is to close itself, which goes when it is closed.
    [TestMethod]
    public async Task OtherOpenChains_AreThoseThatTheTargetHeldBeforeTheBase()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var foreign = Guid.NewGuid();
        h.Work.OpenChains = _ => [OpenChain(h, foreign)];
        var run = await StartChainsAsync(h);
        h.StatusOf("local").OtherOpenChains.ShouldHaveSingleItem().ChainId.ShouldBe(foreign);

        var chain = CursorChain(h.Repo.Layout, "local").ShouldNotBeNull();
        h.Work.OpenChains = _ => [OpenChain(h, foreign), OpenChain(h, chain)];
        h.Work.Closing = (_, _) => throw new IOException("The target is away.");
        (await h.Owner.StartNewBackupChainAsync("local", Token)).ShouldHaveSingleItem();
        h.StatusOf("local").OtherOpenChains.ShouldBeEmpty();

        await CallAsync(run);
        await h.SettleAsync(2, "local");
        var status = h.StatusOf("local");
        status.OtherOpenChains.ShouldHaveSingleItem().ChainId.ShouldBe(foreign);
        status.ChainsToClose.ShouldHaveSingleItem().ChainId.ShouldBe(chain);

        h.Work.Closing = (_, _) => Task.CompletedTask;
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetChainsToClose().Count is 0);
        h.StatusOf("local").OtherOpenChains.ShouldHaveSingleItem().ChainId.ShouldBe(foreign);
    }

    // --- The number of the last run ---

    // A session start takes the highest number from the names of the change sets. Once a run knows better, a file that was put there and is gone again must not keep the
    // target behind, and bring a run at every interval.
    [TestMethod]
    public async Task ChangeSetWithTheHighestNumber_ThatWasPutThereAndIsRemoved_LeavesNoTargetBehind()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await StartChainsAsync(h);
        await h.Owner.DisposeAsync();
        var stray = h.Repo.Layout.Backup.GetChangeSetFile(BackupText.MaxRun);
        File.WriteAllText(stray.PathExport, "nothing that a run wrote");
        await h.OpenOwnerAsync();
        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, 1L));

        (await run.Run.RunAsync().WaitAsync(Timeout, Token)).Outcome.ShouldBe(FileRepoRunOutcome.NotSealed);
        stray.Delete();
        await CallAsync(run);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StateOf("local") == (BackupTargetState.UpToDate, 1L) && !h.Targets.IsRunDue);
        h.Targets.NewestSealedRun.ShouldBe(1);
    }

    private static BackupChainInfo OpenChain(BackupTargetWorkTestHarness h, Guid chainId)
    {
        return new(new BackupChainInfoFile(chainId, h.Owner.RepositoryId, BackupTargetContent.AllFiles, NewPolicy("local")));
    }

    private async Task<string> RefusedAsync(RepoOwner owner, string targetId)
    {
        return (await Should.ThrowAsync<InvalidOperationException>(() => owner.StartNewBackupChainAsync(targetId, Token))).Message;
    }

    private static async Task<RepoHousekeepingTestHarness> StartChainsAsync(BackupTargetWorkTestHarness h)
    {
        var run = RepoHousekeepingTestHarness.Over(h.Repo, h.Owner);
        (await CallAsync(run)).SealedRun.ShouldBe(1);
        await h.SettleAsync(1, [.. h.Owner.BackupPolicy!.Targets.Select(t => t.Id)]);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetStatuses().All(s => s.State is BackupTargetState.UpToDate));

        return run;
    }

    private static async Task<FileRepoRunResult> CallAsync(RepoHousekeepingTestHarness h)
    {
        var result = await h.Run.RunAsync().WaitAsync(Timeout);
        result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"{result.NotSealed} {result.Failure}");

        return result;
    }
}
