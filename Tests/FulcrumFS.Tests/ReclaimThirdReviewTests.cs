using FulcrumFS.Backup;

namespace FulcrumFS;

// What the third review of the reclaim made sure of: the time for which it holds the passes of the targets back, so that all chains can be checked together, and
// the damage in the repository that a check comes upon.
[PrefixTestClass]
public sealed class ReclaimThirdReviewTests
{
    private static readonly TimeSpan _accessWait = TimeSpan.FromSeconds(20);

    public required TestContext TestContext { get; set; }

    // The target whose pass is under way hangs for as long as it wants. The others wait for it for one hold and no more, whatever reclaims follow.
    [TestMethod]
    public async Task PassThatHangsDuringTheHold_HoldsTheOtherTargetBackOnce_AndNotAgainWhileItHangs()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "local", "offsite");
        var hold = await BeginHoldAsync(h);
        h.Backup.Repo.Time.Advance(RepoBackupTargets.LongestHold);

        // The clock of the tests fires no timer, and a run has the reclaim look again.
        await h.RunAsync();

        for (int i = 0; i < 4; i++)
        {
            await h.DeleteFilesAsync();
            long run = (await h.RunAsync()).SealedRun.ShouldNotBeNull();
            h.Backup.Repo.Time.Advance(RepoBackupTargets.LongestHold);
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Backup.StatusOf(hold.Free).AppliedThroughRun == run);
        }

        h.ShouldBeRetained(hold.File);
        hold.Pass.Release();
        await h.SettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(hold.File);
    }

    // Whatever cancels the reclaim ends the hold at once.
    [TestMethod]
    [DataRow("removal")]
    [DataRow("values")]
    [DataRow("session")]
    [DataRow("dispose")]
    public async Task Hold_EndsAtOnce_WithWhateverCancelsTheReclaim(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "local", "offsite");
        var hold = await BeginHoldAsync(h);

        switch (what)
        {
            case "removal":
                await h.Backup.ChangeTargetsAsync(hold.Free);
                break;

            case "values":
                await h.Owner.SetBackupPolicyAsync(
                    BackupPolicyTestSupport.NewPolicy(TimeSpan.FromDays(400), "local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken);
                break;

            case "session":
                await h.Run.LoseAndRetakeLockAsync();
                await h.RunAsync();
                break;

            default:
                await h.Owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
                h.Targets.IsReclaiming.ShouldBeFalse();
                h.ShouldBeRetained(hold.File);
                return;
        }

        // The pass that was held back is made, although the other one is still under way or has not returned.
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Backup.StatusOf(hold.Free).AppliedThroughRun >= hold.PendingRun);
        hold.Pass.Release();
        await h.SettleAsync();
        await h.RunAndSettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(hold.File);
    }

    // A chain is set back while its next pass is held back. The check that follows the hold is a new one.
    [TestMethod]
    public async Task ChainThatIsSetBackDuringTheHold_IsFound()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "local", "offsite");
        var hold = await BeginHoldAsync(h);
        h.SetChainMismatch(hold.Free);
        h.Work.Script(hold.Free, _ => throw new IOException("The target is away."));
        hold.Pass.Release();
        await h.SettleAsync();
        h.ShouldBeRetained(hold.File);
        h.Backup.StatusOf(hold.Free).State.ShouldBe(BackupTargetState.Stopped);
    }

    // After the hold both chains are looked at together. One of them is looked at again, since its next pass has failed, and that answer comes in time by itself, but
    // too late for the first look at the other. There is no further round.
    [TestMethod]
    public async Task ChecksThatAreTooFarApartInTheLastRound_EndTheReclaim()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "local", "offsite");
        var hold = await BeginHoldAsync(h);
        string other = hold.Free is "local" ? "offsite" : "local";
        var otherCheck = new ReclaimTestHarness.HeldCheck();
        var secondCheck = new ReclaimTestHarness.HeldCheck();
        var nextReclaim = new ReclaimTestHarness.HeldCheck();
        int looks = 0;

        h.Work.ChainCheck = (id, _, _) =>
        {
            if (id == other)
                return otherCheck.EnterAsync();

            return Interlocked.Increment(ref looks) switch
            {
                1 => Task.CompletedTask,
                2 => secondCheck.EnterAsync(),
                _ => nextReclaim.EnterAsync(),
            };
        };

        var pass = h.Work.HoldNext(hold.Free);
        hold.Pass.Release();
        await pass.EnteredAsync();
        await otherCheck.EnteredAsync();
        h.Backup.Repo.Time.Advance(_accessWait / 2);
        pass.Fail(new IOException("The target is away."));
        await secondCheck.EnteredAsync();
        var answered = h.Work.HoldNext(other);
        otherCheck.Release();

        // Its next pass begins once it has been looked at.
        await h.DeleteFilesAsync();
        await h.RunAsync();
        await answered.EnteredAsync();
        h.Backup.Repo.Time.Advance(_accessWait / 2);
        secondCheck.Release();

        // Cursors have moved, so another reclaim follows at once, with a first round of its own.
        await nextReclaim.EnteredAsync();
        var failure = h.Targets.TakeReclaimed().Failure;
        string where = h.WhereIs(hold.File);
        answered.Release();
        nextReclaim.Release();
        failure.ShouldBeOfType<TimeoutException>().Message.ShouldContain("at the same time");
        where.ShouldBe("retained");
        await h.SettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(hold.File);
    }

    // The change set after the cursor of a target is damaged, and the target is away for its pass, so that only the check comes upon it. The pass that reaches the
    // target stops it, and from then on the gate is closed and no run is due for the reclaim itself.
    [TestMethod]
    public async Task DamagedChangeSetAfterACursor_LeavesTheReclaimDueOnlyUntilThePassHasSeenIt()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        File.WriteAllText(h.Layout.Backup.GetChangeSetFile(3).PathExport, "damaged");
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);
        h.Targets.TakeReclaimed().Failure.ShouldBeOfType<InvalidDataException>();

        // As the real work does with a change set that it cannot read.
        h.Work.Script("offsite", _ => throw new BackupTargetStoppedException("The change set of run 3 cannot be read."));
        await h.RunAndSettleAsync();
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
        int checks = h.Work.Checks.Count;
        await h.RunAndSettleAsync();
        (h.Work.Checks.Count, h.Targets.IsReclaiming).ShouldBe((checks, false));
        h.ShouldBeRetained(files);
    }

    // Every target has everything, and a change set is of another history. No run can mend that, so none is made for it, and the results go on saying so.
    [TestMethod]
    public async Task ChangeSetOfAnotherHistory_LeavesNoRunDue_AndIsStillReported()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var known = new SealedChangeSets(h.Layout).All[0].Header;

        using (var stream = File.Create(h.Layout.Backup.GetChangeSetFile(2).PathExport))
        using (var writer = new ChangeSetWriter(stream, new ChangeSetHeader(new ChangeSetReference(2, Guid.NewGuid()), known.Previous, known.Times)))
            writer.Complete();

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((false, false));

        for (int run = 0; run < 2; run++)
            (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<InvalidDataException>();

        h.ChangeSets.ShouldBe([2, 3]);
        h.RetainedGroups.Count.ShouldBe(2);
    }

    // Brings a reclaim to where it holds the passes back: they overlap, and each lasts longer than the access wait. Returns a file that it is to destroy, the pass
    // that it waits for, and the target that has another pass coming, with the run that this pass is to reach.
    private static async Task<(Guid File, ScriptedBackupTargetWork.HeldPass Pass, string Free, long PendingRun)> BeginHoldAsync(ReclaimTestHarness h)
    {
        var file = (await h.DeleteFilesAsync()).Single();
        var held = h.Work.HoldNext("offsite", ignoresCancellation: true);
        await h.RunAsync();
        await held.EnteredAsync();
        await h.Backup.SettleAsync(2, "local");
        (string busy, string free) = ("offsite", "local");

        for (int i = 0; i < 3; i++)
        {
            await h.DeleteFilesAsync();
            var next = h.Work.HoldNext(free, ignoresCancellation: true);
            await h.RunAsync();
            await next.EnteredAsync();
            h.Backup.Repo.Time.Advance(_accessWait);
            int looks = h.Work.Checks.Count;
            held.Release();
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Checks.Count > looks && !h.Targets.IsCheckingChain);
            (held, busy, free) = (next, free, busy);
        }

        await h.DeleteFilesAsync();
        long run = (await h.RunAsync()).SealedRun.ShouldNotBeNull();
        await Task.Delay(100);
        h.Targets.IsReclaiming.ShouldBeTrue();
        h.Backup.StatusOf(free).State.ShouldBe(BackupTargetState.ApplyRunning);
        h.Backup.StatusOf(free).AppliedThroughRun.ShouldNotBeNull().ShouldBeLessThan(run);

        return (file, held, free, run);
    }
}
