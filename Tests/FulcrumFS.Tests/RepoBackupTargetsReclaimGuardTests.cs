using FulcrumFS.Backup;

namespace FulcrumFS;

// What a reclaim goes by before it destroys anything (the plan's 9.3), each guard by itself: when it looks at the chain of each target and for how long that
// counts, what becomes of a look that has no answer or whose answer comes too late, and what is above the gate or of another history.
[PrefixTestClass]
public sealed class RepoBackupTargetsReclaimGuardTests
{
    private static readonly TimeSpan _accessWait = TimeSpan.FromSeconds(20);

    public required TestContext TestContext { get; set; }

    // When the chains are looked at

    [TestMethod]
    public async Task PassForATargetWhoseChainIsStillToBeLookedAt_WaitsForThat()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync();
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.Listed);
        await h.RunAsync();
        reclaim.WaitUntilReached();

        // Before the look has begun.
        int looks = h.Work.Checks.Count;
        int looksBeforeThePass = 0;

        h.Work.Script("local", pass =>
        {
            looksBeforeThePass = h.Work.Checks.Count - looks;
            return ScriptedBackupTargetWork.SucceedAsync(pass);
        });

        int passes = h.Work.Passes.Count;
        var later = await h.DeleteFilesAsync();
        await h.RunAsync();
        await Task.Delay(100, TestContext.CancellationToken);
        h.Work.Passes.Count.ShouldBe(passes);
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.ApplyRunning, 2));

        reclaim.Open();
        await h.SettleAsync();
        looksBeforeThePass.ShouldBe(1);
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 3));
        h.ShouldBeGone([.. files, .. later]);
    }

    // The change sets that every target has are gone already, so it ends without a look at any chain.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PassThatWaitsForAReclaimThatLooksAtNoChain_StartsOnceThatHasEnded(bool isCancelled)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.Listed);
        await h.DeleteFilesAsync();
        await h.RunAsync();
        reclaim.WaitUntilReached();
        await h.DeleteFilesAsync();
        await h.RunAsync();
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.ApplyRunning, 2));

        if (isCancelled)
            await h.Backup.ChangeTargetsAsync("local");

        reclaim.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Backup.StatusOf("local").AppliedThroughRun is 3);
    }

    [TestMethod]
    public async Task ChainThatChangesWhileThePassOfAnotherTargetIsWaitedFor_IsLookedAtOnceMore()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var pass = h.Work.HoldNext("offsite");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await pass.EnteredAsync();
        await h.Backup.SettleAsync(2, "local");

        // By the cursors as they were there is nothing to destroy. The next reclaim finds something, and waits for the pass.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
        int looks = h.Work.Checks.Count;
        await ScriptedBackupTargetWork.ApplyAsync(await pass.EnteredAsync(), h.Backup.CursorOnDisk("local")!.AsOf);
        h.Targets.StartWork(h.Backup.CursorOnDisk("local")!.AsOf, []);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Checks.Count > looks && !h.Targets.IsCheckingChain);
        h.Targets.IsReclaiming.ShouldBeTrue();
        h.Work.Checks[looks..].ShouldBe(["local"]);

        h.SetChainMismatch("local");
        pass.Release();
        await h.SettleAsync();
        h.ShouldBeRetained(files);
        h.Backup.StatusOf("local").State.ShouldBe(BackupTargetState.Stopped);
    }

    [TestMethod]
    public async Task ChainWhosePassFailsAfterItWasLookedAt_IsLookedAtOnceMore()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var check = new ReclaimTestHarness.HeldCheck();
        int looks = 0;

        // The chain is in order at the first look at it, and not at the second.
        h.Work.ChainCheck = (id, _, _) =>
        {
            if (id is "offsite")
                return check.EnterAsync();

            return Interlocked.Increment(ref looks) is 1 ? Task.CompletedTask : throw new BackupTargetStoppedException("The chain is that of another history.");
        };

        // By a run that starts no pass, so that no other reason makes it look again.
        await h.RunAsync();
        await check.EnteredAsync();

        // The pass finds the target away, and what it has done to the chain is not known.
        var pass = h.Work.HoldNext("local");
        await h.DeleteFilesAsync();
        await h.RunAsync();
        await pass.EnteredAsync();
        looks.ShouldBe(1);
        pass.Fail(new IOException("The target is away."));
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Backup.StatusOf("local").State is not BackupTargetState.ApplyRunning);
        check.Release();
        await h.SettleAsync();
        looks.ShouldBe(2);
        h.ShouldBeRetained(files);
    }

    // Passes that last longer than an access wait and overlap all the time keep the looks at the chains too far apart. So the next passes are held back once, for
    // as long as the last one takes that is under way, but not for ever.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PassesThatOutlastTheAccessWait_AreHeldBackOnce_UntilAllChainsCanBeLookedAtTogether(bool ends)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "local", "offsite");
        var files = await h.DeleteFilesAsync();
        var held = h.Work.HoldNext("offsite");
        await h.RunAsync();
        await held.EnteredAsync();
        await h.Backup.SettleAsync(2, "local");
        (string busy, string free) = ("offsite", "local");
        ScriptedBackupTargetWork.HeldPass next;

        // Each time one target ends while the other works, which it has done for longer than the access wait. The reclaim begins with the first one that ends.
        for (int i = 0; i < 3; i++)
        {
            await h.DeleteFilesAsync();
            next = h.Work.HoldNext(free);
            await h.RunAsync();
            await next.EnteredAsync();
            h.Backup.Repo.Time.Advance(_accessWait);
            int looks = h.Work.Checks.Count;
            held.Release();
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.Checks.Count > looks && !h.Targets.IsCheckingChain);
            (held, busy, free) = (next, free, busy);
        }

        h.ShouldBeRetained(files);
        h.Targets.IsReclaiming.ShouldBeTrue();

        // Both of the first two rounds are over, and the third waits for the pass that is under way.
        next = h.Work.HoldNext(free);
        await h.DeleteFilesAsync();
        await h.RunAsync();
        await Task.Delay(100, TestContext.CancellationToken);
        (next.IsEntered, h.Backup.StatusOf(free).State).ShouldBe((false, BackupTargetState.ApplyRunning));

        if (ends)
        {
            held.Release();
            await next.EnteredAsync();
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.WhereIs(files[0]) is "gone");
        }
        else
        {
            h.Backup.Repo.Time.Advance(RepoBackupTargets.LongestHold);

            // The clock of the tests fires no timer, and a run has the reclaim look again.
            await h.RunAsync();
            await next.EnteredAsync();
            h.ShouldBeRetained(files);
            (await h.RunAsync()).ReclaimFailure.ShouldBeOfType<TimeoutException>().Message.ShouldContain("at the same time");
            held.Release();
        }

        next.Release();
        await h.SettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // Its answer in the first round was late as well, and it is asked once more. A third time would come to the same.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TargetThatIsTooSlowInTheSecondRoundAsWell_EndsTheReclaim_WhichStaysDue(bool answers)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var checks = new[] { new ReclaimTestHarness.HeldCheck(), new ReclaimTestHarness.HeldCheck() };
        int looks = 0;
        h.Work.ChainCheck = (_, _, _) => checks[Interlocked.Increment(ref looks) - 1].EnterAsync();

        await h.RunAsync();
        await checks[0].EnteredAsync();
        h.Backup.Repo.Time.Advance(_accessWait);
        checks[0].Release();
        await checks[1].EnteredAsync();
        h.Backup.Repo.Time.Advance(_accessWait);

        // The clock of the tests fires no timer, and what a run does has the reclaim look again.
        if (answers)
            checks[1].Release();
        else
            h.Targets.StartWork(h.Backup.CursorOnDisk("offsite")!.AsOf, []);

        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
        (looks, h.Targets.IsCheckingChain, h.Targets.IsWorkDue).ShouldBe((2, !answers, true));
        h.ShouldBeRetained(files);

        checks[1].Release();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsCheckingChain);
        h.Targets.TakeReclaimed().Failure.ShouldBeOfType<TimeoutException>().Message.ShouldContain("'offsite' did not say within the access wait");
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // A look that has no answer, or a late one

    [TestMethod]
    public async Task LookAtAChainThatDoesNotReturn_IsReported_AndEndsTheWaitForItsTarget()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(_accessWait, "local", "offsite");
        var check = h.HoldCheck("local");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await check.EnteredAsync();
        h.Targets.IsWorkDue.ShouldBeFalse();

        var later = await h.DeleteFilesAsync();
        (await h.RunAsync()).ReclaimFailure.ShouldBeNull();
        var wait = h.Backup.WaitAsync(3);
        await h.Backup.SettleAsync(3, "offsite");
        h.Backup.StatusOf("local").Failure.ShouldBeNull();
        wait.IsCompleted.ShouldBeFalse();

        // The passes of the other target go on, and no wait lasts for ever.
        h.Backup.Repo.Time.Advance(_accessWait);
        var statuses = await wait;
        statuses.Single(s => s.TargetId is "offsite").AppliedThroughRun.ShouldBe(3);
        var status = statuses.Single(s => s.TargetId is "local");
        (status.State, status.AppliedThroughRun).ShouldBe((BackupTargetState.Behind, 2));
        status.Failure.ShouldBeOfType<IOException>().Message.ShouldContain("has not returned");
        (await h.RunAsync()).ReclaimFailure.ShouldBeOfType<IOException>().Message.ShouldContain("'local'");
        h.ShouldBeRetained([.. files, .. later]);

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        check.Release();
        await h.SettleAsync();
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 3));
        h.Backup.StatusOf("local").Failure.ShouldBeNull();
        h.ShouldBeGone([.. files, .. later]);
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
    }

    [TestMethod]
    [DataRow("in order")]
    [DataRow("stopped")]
    public async Task AnswerForAReclaimThatWasCancelled_IsNotUsedByTheNext(string answer)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var check = h.HoldCheck("local");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await check.EnteredAsync();
        await h.Run.LoseAndRetakeLockAsync();

        // The next reclaim waits for the old call to return before it makes its own.
        var later = await h.DeleteFilesAsync();
        await h.RunAsync();
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.ApplyRunning, 2));

        if (answer is "in order")
        {
            h.SetChainMismatch("local");
            check.Release();
            await h.SettleAsync();
            h.Backup.StatusOf("local").State.ShouldBe(BackupTargetState.Stopped);
            h.ShouldBeRetained([.. files, .. later]);
        }
        else
        {
            h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
            check.Fail(new BackupTargetStoppedException("The chain is closed."));
            await h.SettleAsync();
            h.Backup.StatusOf("local").State.ShouldBe(BackupTargetState.UpToDate);
            h.ShouldBeGone([.. files, .. later]);
        }
    }

    // It does not wait for the target that does not answer, whose late answer says nothing any more.
    [TestMethod]
    [DataRow("stopped")]
    [DataRow("away")]
    public async Task ChainThatFailsTheLook_EndsTheReclaimAtOnce_WhateverIsStillUnderWay(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var held = new ReclaimTestHarness.HeldCheck();

        h.Work.ChainCheck = async (id, _, _) =>
        {
            if (id is "offsite")
                await held.EnterAsync();

            await held.EnteredAsync();
            throw what is "stopped" ? new BackupTargetStoppedException("The chain is closed.") : new IOException("The target is away.");
        };

        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await held.EnteredAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
        h.Targets.IsCheckingChain.ShouldBeTrue();
        h.Backup.StatusOf("local").State.ShouldBe(what is "stopped" ? BackupTargetState.Stopped : BackupTargetState.UpToDate);
        h.ShouldBeRetained(files);

        held.Fail(new BackupTargetStoppedException("The chain is closed."));
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsCheckingChain);
        h.Backup.StatusOf("offsite").State.ShouldBe(BackupTargetState.UpToDate);
        h.ShouldBeRetained(files);

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // The policy may stay as it is where a change of it has failed.
    [TestMethod]
    public async Task ReclaimThatWasCancelledForAChangeOfThePolicyThatIsNotMade_IsFollowedByAnother_WithNoRunInBetween()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.Checked);
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        reclaim.WaitUntilReached();

        (await h.Targets.CloseForAsync(["offsite"], TestContext.CancellationToken)).Dispose();
        reclaim.Open();
        await h.SettleAsync();
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ChainThatStaysInUse_IsReportedFromTheThirdRunOn()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();

        // A result has what the reclaims before its run came to.
        for (int run = 0; run < RepoBackupTargets.RunsUntilChainInUseIsReported; run++)
            (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();

        for (int run = 0; run < 2; run++)
            (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);

        h.ShouldBeRetained(files);
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);

        // It is counted from the start again.
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
    }

    // What the gate says

    [TestMethod]
    public async Task CursorThatGoesBackAfterTheChainsWereLookedAt_KeepsWhatIsAboveIt()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var first = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var second = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var sealedSets = new SealedChangeSets(h.Layout).All;

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.Checked);
        await h.RunAsync();
        reclaim.WaitUntilReached();

        // Nothing in the library does this. It is what the entry of the gate goes by, whatever was listed before.
        var pass = h.Work.HoldNext("offsite");
        var third = await h.DeleteFilesAsync();
        await h.RunAsync();
        h.Targets.Move(
            await pass.EnteredAsync(), p => p with { Cursor = p.Cursor! with { AsOf = sealedSets[0].Header.Reference } }, isCursor: false);

        reclaim.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
        h.ShouldBeGone(first);
        h.ShouldBeRetained([.. second, .. third]);
        h.ChangeSets.ShouldBe([3, 4]);
    }

    // What is above the gate is passed over before an entry is made for it, which would be refused and end the reclaim.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WhatIsAboveTheGate_DoesNotKeepAReportedDeletionBelowItFromGoing(bool isReported)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var stuck = (await h.DeleteFilesAsync()).Single();

        using (h.Run.HoldGroup(stuck))
            await h.RunAndSettleAsync();

        h.ChangeSets.ShouldBeEmpty();
        h.Work.KeepEverything();
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        var above = (await h.DeleteFilesAsync()).Single();
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(stuck, above);
        h.ChangeSets.ShouldBe([3]);

        if (isReported)
            h.Targets.NoteReportedRetained([new(above, 3), new(stuck, 2)]);

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        h.Targets.StartWork(new SealedChangeSets(h.Layout).LastHeader.Reference, []);
        await h.SettleAsync();
        h.ShouldBeGone(stuck);
        h.ShouldBeRetained(above);
        h.ChangeSets.ShouldBe([3]);
    }

    // The cursor beside it is a good one, and is not gone by while something is wrong with the files of the target.
    [TestMethod]
    public async Task TargetWhoseFilesCannotBeRead_HoldsEverything_AlsoWithACursorThatIsKnown()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;

        var pass = h.Work.HoldNext("offsite");
        await h.DeleteFilesAsync();
        await h.RunAsync();
        h.Targets.Move(await pass.EnteredAsync(), p => p with { Problem = new IOException("The file cannot be read.") }, isCursor: false);
        pass.Release();
        await h.SettleAsync();
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
        h.ShouldBeRetained(files);

        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // The change set is gone that would say by itself that a cursor is of another history. The one after it names the right one.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CursorThatTheNextChangeSetDoesNotName_HoldsEverything(bool isForeign)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.Script("local", _ => throw new IOException("The target is away."));
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();

        await h.RestartAsync(() =>
        {
            h.Layout.Backup.GetChangeSetFile(3).Delete();
            var file = h.Layout.Backup.GetCursorFile("offsite");
            var cursor = BackupCursorFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull();
            cursor.AsOf.Run.ShouldBe(3);

            if (isForeign)
                BackupKeyFile.Write(file, (cursor with { AsOf = new ChangeSetReference(3, Guid.NewGuid()) }).GetContent());
        });

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        var failure = (await h.RunAndSettleAsync()).ReclaimFailure;

        if (isForeign)
        {
            failure.ShouldBeOfType<InvalidDataException>();
            h.ShouldBeRetained(files);
            h.ChangeSets.ShouldBe([2, 4]);
        }
        else
        {
            failure.ShouldBeNull();
            h.ShouldBeGone(files);
            h.ChangeSets.ShouldBe([4]);
        }
    }

    // Damage in the number or an ID of a change set looks like one of another history, and is only found by the trailer.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DamageInTheHeaderOfAChangeSet_KeepsNothingButItself(bool isInPrevious)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var first = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var second = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var third = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.ChangeSets.ShouldBe([2, 3, 4]);

        var header = new SealedChangeSets(h.Layout).All[1].Header;
        string id = (isInPrevious ? header.Previous!.Value.Id : header.Reference.Id).ToString("N")[..8];
        string path = h.Layout.Backup.GetChangeSetFile(3).PathExport;
        byte[] content = File.ReadAllBytes(path);
        int at = System.Text.Encoding.Latin1.GetString(content).IndexOf(id, StringComparison.OrdinalIgnoreCase);
        at.ShouldBeGreaterThan(0);
        content[at] = (byte)(content[at] == '1' ? '2' : '1');
        File.WriteAllBytes(path, content);

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        await h.RunAndSettleAsync();
        h.ShouldBeGone([.. first, .. third]);
        h.ShouldBeRetained(second);
        h.ChangeSets.ShouldBe([3]);
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<InvalidDataException>();
    }

    // What is kept, and for how long

    // The number and the ID of the last change set are in the file backup/seq, which a run writes after the change set. One that is stopped in between leaves it
    // behind, and no change set is deleted that it does not reach. The next run writes it, which is due for that alone.
    [TestMethod]
    [DataRow("behind")]
    [DataRow("missing")]
    [DataRow("damaged")]
    public async Task ChangeSet_StaysUntilTheSequenceFileNamesItOrALaterOne(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var first = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var second = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.ChangeSets.ShouldBe([2, 3]);
        var file = h.Layout.Backup.SequenceFile;
        var last = h.Backup.CursorOnDisk("local")!.AsOf;

        await h.RestartAsync(() =>
        {
            if (what is "behind")
                BackupKeyFile.Write(file, new BackupSequenceFile(new SealedChangeSets(h.Layout).All[0].Header.Reference).GetContent());
            else if (what is "missing")
                file.Delete();
            else
                File.WriteAllText(file.PathExport, "damaged");
        });

        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;

        if (what is "damaged")
        {
            // Nothing is started at all, until somebody deletes it.
            (await h.RunAndSettleAsync()).NotSealed.ShouldBe(NotSealedReason.LastChangeSetUnreadable);
            h.ShouldBeRetained([.. first, .. second]);
            file.Delete();
        }

        // The groups go all the same.
        await h.RunAndSettleAsync();
        h.ShouldBeGone([.. first, .. second]);
        h.ChangeSets.ShouldBe(what is "behind" ? [3] : [2, 3]);
        (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((true, true));

        int passes = h.Work.Passes.Count;
        await h.RunAndSettleAsync();
        BackupSequenceFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull().Last.ShouldBe(last);
        h.ChangeSets.ShouldBeEmpty();
        h.Work.Passes.Count.ShouldBe(passes);
        (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((false, false));

        // The next change set follows it, by the number and the ID.
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        (await h.RunAndSettleAsync()).SealedRun.ShouldBe(4);
        new SealedChangeSets(h.Layout).LastHeader.Previous.ShouldBe(last);
    }

    [TestMethod]
    public async Task ChangeSetOfARunThatCouldNotWriteTheSequenceFile_GoesAfterTheRunThatCan()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync(TimeSpan.FromMilliseconds(200), "local");
        var files = await h.DeleteFilesAsync();

        h.Run.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.SequenceFileReady)
                throw new IOException("Something holds the file.");
        };

        for (int run = 0; run < 2; run++)
        {
            await h.RunAndSettleAsync();
            h.ShouldBeGone(files);
            h.ChangeSets.ShouldBe([2]);
            h.Targets.IsRunDue.ShouldBeTrue();
        }

        h.Run.Run.StepHook = null;
        await h.RunAndSettleAsync();
        h.ChangeSets.ShouldBeEmpty();
        h.Targets.IsRunDue.ShouldBeFalse();
    }

    // Nothing starts a pass for a target that has everything, and no pass is needed for this.
    [TestMethod]
    [DataRow("in use")]
    [DataRow("away")]
    [DataRow("held")]
    public async Task WhatAReclaimHadToLeave_GoesByTheNextRun_WhichStartsNoPass(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var files = await h.DeleteFilesAsync();

        if (what is "in use")
            h.Work.KeepEverything();
        else if (what is "away")
            h.Work.ChainCheck = (_, _, _) => throw new IOException("The target is away.");

        using (what is "held" ? h.HoldRetained(files) : null)
            await h.RunAndSettleAsync();

        h.ShouldBeRetained(files);
        (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((true, true));
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        int passes = h.Work.Passes.Count;
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
        h.Work.Passes.Count.ShouldBe(passes);
        (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((false, false));
    }

    // The reclaim moves a group out and deletes it while a run lists it for its report, which fails the listing. The run finds that it has gone, and seals.
    [TestMethod]
    public async Task GroupThatIsDestroyedWhileARunListsIt_DoesNotKeepTheRunFromSealing()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync(2);
        string retained = Path.TrimEndingDirectorySeparator(h.Layout.RetainedDirectory.PathExport);
        int failed = 0;

        h.Run.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.DeletionsCarriedOut)
            {
                Directory.Move(retained, retained + "-away");
            }
            else if (step is RepoHousekeepingStep.ReportedGroupNotListed && ++failed is 1)
            {
                Directory.Move(retained + "-away", retained);

                foreach (var file in files)
                {
                    using var destination = h.Owner.Temp.Reserve(file);
                    h.Owner.Groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.Moved);
                    RepoGroups.DeleteMoved(destination.Path);
                }
            }
        };

        var result = await h.RunAsync();
        h.Run.Run.StepHook = null;
        (result.Outcome, result.NotSealed, failed).ShouldBe((FileRepoRunOutcome.Completed, NotSealedReason.None, 1), result.Failure?.ToString());
        await h.SettleAsync();
        h.ShouldBeGone(files);
    }

    // The run is stopped between the listing that failed and the second one. Nothing is sealed or consumed by then, and the next run reports the deletion.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RunThatIsStoppedWhereItListsAGroupAgain_LosesNothingOfItsReport(bool restarts)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        string retained = Path.TrimEndingDirectorySeparator(h.Layout.RetainedDirectory.PathExport);

        h.Run.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.DeletionsCarriedOut)
                Directory.Move(retained, retained + "-away");
            else if (step is RepoHousekeepingStep.ReportedGroupNotListed)
                throw new SimulatedCrashException();
        };

        (await h.RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        h.Run.Run.StepHook = null;
        h.ChangeSets.ShouldBeEmpty();
        Directory.Move(retained + "-away", retained);

        if (restarts)
            await h.RestartAsync();

        (await h.RunAndSettleAsync()).SealedRun.ShouldBe(2);
        new SealedChangeSets(h.Layout).Last.ShouldBe([ChangeSetLine.Deleted(files[0])]);
        h.ShouldBeRetained(files);
    }

    [TestMethod]
    public async Task ChangeSetsGoFromTheOldestOn()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.ChangeSetDeleted);
        await h.RunAsync();
        reclaim.WaitUntilReached();
        h.ChangeSets.ShouldBe([3]);
        reclaim.Open();
        await h.SettleAsync();
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task GroupThatWasMoved_IsNotTakenByAClearingOfTheWorkingDirectory()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        await h.DeleteFilesAsync();
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.GroupMoved);
        await h.RunAsync();
        reclaim.WaitUntilReached();
        h.Owner.Temp.Clear();
        h.TempEntries.Length.ShouldBe(1);
        reclaim.Open();
        await h.SettleAsync();
        h.TempEntries.ShouldBeEmpty();
    }

    // A large group takes long, and what closes the gate would wait for it.
    [TestMethod]
    public async Task GroupIsDeletedOutsideTheGate_AfterItsMove()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync(2);
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.GroupDestroyed);
        await h.RunAsync();
        reclaim.WaitUntilReached();
        await h.Run.LoseAndRetakeLockAsync().WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);

        // The one that was cancelled destroys nothing more.
        reclaim.Open();
        await Task.Delay(100, TestContext.CancellationToken);
        files.Count(h.IsWhole).ShouldBe(1);
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // The policy file is on the volume as well, and tells a directory that something has removed from a volume that does not answer.
    [TestMethod]
    public async Task VolumeThatIsAway_IsNotTakenForChangeSetsThatAreGone()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var last = h.Backup.CursorOnDisk("local")!.AsOf;
        h.Targets.TakeReclaimed();
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        string backup = Path.GetDirectoryName(h.Layout.Backup.SequenceFile.PathExport)!;
        Directory.Move(backup, backup + "-away");

        h.Targets.StartWork(last, []);
        await h.SettleAsync();
        h.Targets.TakeReclaimed().Failure.ShouldBeOfType<DirectoryNotFoundException>();
        Directory.Move(backup + "-away", backup);
        h.Targets.IsWorkDue.ShouldBeTrue();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    // What one policy or one session has left behind

    [TestMethod]
    public async Task PolicyThatIsRemoved_TakesWithItWhatTheReclaimKnew()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var policy = h.Owner.BackupPolicy!;
        h.Work.KeepEverything();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Layout.Backup.GetChangeSetFile(2).Delete();
        h.Targets.NoteReportedRetained([new(Guid.NewGuid(), 1)]);
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        h.Targets.StartWork(h.Backup.CursorOnDisk("local")!.AsOf, []);
        await h.SettleAsync();
        h.Targets.TakeReclaimed().Failure.ShouldBeOfType<FileNotFoundException>();

        h.Targets.SetPolicy(null, null);
        h.Targets.TakeReclaimed().Failure.ShouldBeNull();
        h.Targets.SetPolicy(policy, null);
        var pass = h.Work.HoldNext("local");
        int looks = h.Work.Checks.Count;
        h.Targets.StartWork(new ChangeSetReference(3, Guid.NewGuid()), ["local"]);
        await pass.EnteredAsync();
        pass.Release();
        await h.SettleAsync();

        // Its base was a reason to look, and there is nothing to be destroyed or missed.
        h.Targets.ReadGate().DestroyableThrough!.Value.Run.ShouldBe(3);
        h.Targets.TakeReclaimed().Failure.ShouldBeNull();
        h.Work.Checks.Count.ShouldBe(looks);
    }

    [TestMethod]
    public async Task ReportedDeletionsOfTheSessionBefore_AreNotGoneBy()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.Targets.NoteReportedRetained([new(Guid.NewGuid(), 2)]);
        int looks = h.Work.Checks.Count;
        await h.Run.LoseAndRetakeLockAsync();
        h.Targets.StartWork(h.Backup.CursorOnDisk("local")!.AsOf, []);
        await h.SettleAsync();
        h.Targets.IsWorkDue.ShouldBeFalse();
        h.Work.Checks.Count.ShouldBe(looks);
    }

    // Another instance has the repository in between, and destroys what it may.
    [TestMethod]
    public async Task WhatACancelledReclaimHasListed_IsNotMissedInTheNextSession()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync();
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.Listed);
        await h.RunAsync();
        reclaim.WaitUntilReached();
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        h.Layout.Backup.GetChangeSetFile(2).Delete();
        h.Layout.GetRetainedGroupDirectory(files[0]).Delete(recursive: true);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

        reclaim.Open();
        await Task.Delay(100, TestContext.CancellationToken);
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
    }
}
