using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// The reclaim (the plan's 9.3): which deleted groups and change sets it destroys and when, what holds it back, and what goes on beside it. What an interruption
// or a loss of ownership leaves is in RepoBackupTargetsReclaimInterruptionTests, and random histories against a model in RepoBackupTargetsReclaimModelTests.
[PrefixTestClass]
public sealed class RepoBackupTargetsReclaimTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;

    public required TestContext TestContext { get; set; }

    // What goes, and when

    [TestMethod]
    public async Task DeletedGroups_AndTheirChangeSets_StayUntilEveryTargetHasThem_AndThenGo()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var files = await h.DeleteFilesAsync(3);
        var held = h.Work.HoldNext("offsite");

        (await h.RunAsync()).SealedRun.ShouldBe(2);
        await held.EnteredAsync();
        await h.Backup.SettleAsync(2, "local");
        h.ShouldBeRetained(files);
        h.ChangeSets.ShouldBe([2]);

        // Another run, for the target that is behind still.
        var later = await h.DeleteFilesAsync();
        var result = await h.RunAsync();
        await h.Backup.SettleAsync(3, "local");
        (result.FilesReclaimed, result.ReclaimFailure).ShouldBe((0, null));
        h.ShouldBeRetained([.. files, .. later]);
        h.ChangeSets.ShouldBe([2, 3]);

        // It gets the first of the two, and what that one reports goes.
        held.Release();
        await h.SettleAsync();
        h.ShouldBeGone(files);
        h.ShouldBeRetained(later);
        h.ChangeSets.ShouldBe([3]);

        // The run that brings it the rest is one that has nothing to report.
        result = await h.RunAndSettleAsync();
        (result.SealedRun, result.FilesReclaimed).ShouldBe((null, 3));
        h.ShouldBeGone(later);
        h.ChangeSets.ShouldBeEmpty();
        h.TempEntries.ShouldBeEmpty();

        // Nothing is left to be done, and no target is asked for anything more.
        int checks = h.Work.Checks.Count;
        result = await h.RunAndSettleAsync();
        (result.FilesReclaimed, h.Targets.IsWorkDue, h.Work.Checks.Count).ShouldBe((1, false, checks));
    }

    [TestMethod]
    public async Task FilesDeletedBeforeTheBaseOfATarget_AreHeldUntilItIsComplete_AndGoWithoutHavingBeenCopied()
    {
        await using var h = await ReclaimTestHarness.OpenAsync("local", "offsite");
        var files = await h.DeleteFilesAsync(2);
        var held = h.Work.HoldNext("offsite");

        (await h.RunAsync()).SealedRun.ShouldBe(1);
        await held.EnteredAsync();
        await h.Backup.SettleAsync(1, "local");
        h.ShouldBeRetained(files);

        held.Release();
        await h.SettleAsync();
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ChangeSetWithoutDeletions_GoesAsWell_AndAGroupThatAnotherLineNamesStays()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var added = (await h.Run.CommittedAsync(adds: 2)).Added;

        await h.RunAndSettleAsync();
        h.ChangeSets.ShouldBeEmpty();
        added.ShouldAllBe(file => h.WhereIs(file) == "files");
    }

    [TestMethod]
    public async Task GroupThatTwoChangeSetsName_GoesWithTheFirst_AndTheOtherFindsItGone()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync(2);

        // A run that is stopped after its seal: the next one reports the same once more.
        h.Run.CrashAt(RepoHousekeepingStep.ReportCommitted);
        (await h.RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        await h.RestartAsync();
        h.ChangeSets.ShouldBe([2]);

        // The target takes the first of the two only.
        h.Work.Script("local", pass => ScriptedBackupTargetWork.ApplyAsync(pass, new SealedChangeSets(h.Layout).All[0].Header.Reference));
        (await h.RunAndSettleAsync()).SealedRun.ShouldBe(3);
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBe([3]);

        h.Work.Script("local", null);
        (await h.RunAndSettleAsync()).FilesReclaimed.ShouldBe(2);
        h.ChangeSets.ShouldBeEmpty();
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();
    }

    [TestMethod]
    public async Task GroupInTheRetainedDirectoryThatNothingNames_IsLeftAlone_AndIsReportedByTheRunThatFindsItsLine()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var file = (await h.DeleteFilesAsync()).Single();
        var stray = h.CreateFiles(1).Single();
        h.Run.MoveToRetained(stray);

        // Moved by a run that was stopped before its seal.
        h.Run.CrashAt(RepoHousekeepingStep.DeletionsCarriedOut);
        (await h.RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Failed);
        h.ShouldBeRetained(file, stray);

        // Every target is up to date, and a reclaim is made.
        await h.RestartAsync();
        h.Run.At(RepoHousekeepingStep.DeletionsCarriedOut, () => h.ShouldBeRetained(file, stray));
        (await h.RunAndSettleAsync()).SealedRun.ShouldBe(2);
        h.ShouldBeGone(file);

        // Nothing in the repository says that this one was deleted.
        h.ShouldBeRetained(stray);
    }

    // What holds it back

    [TestMethod]
    [DataRow("away")]
    [DataRow("stopped")]
    [DataRow("not provided")]
    [DataRow("hangs")]
    [DataRow("cancels")]
    public async Task TargetThatDoesNotGetAChangeSet_HoldsEverythingThatItReports(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        ScriptedBackupTargetWork.HeldPass? held = null;

        switch (what)
        {
            case "away":
                h.Work.Script("offsite", _ => throw new IOException("The target is away."));
                break;
            case "stopped":
                h.Work.Script("offsite", _ => throw new BackupTargetStoppedException("The chain is closed."));
                break;
            case "cancels":
                h.Work.Script("offsite", _ => throw new OperationCanceledException());
                break;
            case "not provided":
                h.Backup.Provider.IsUnknown = id => id is "offsite";
                break;
            default:
                held = h.Work.HoldNext("offsite", ignoresCancellation: true);
                break;
        }

        var files = await h.DeleteFilesAsync(2);
        await h.RunAsync();
        await h.Backup.SettleAsync(2, "local");

        for (int run = 0; run < 3; run++)
        {
            await h.RunAsync();
            h.ShouldBeRetained(files);
            h.ChangeSets.ShouldBe([2]);
        }

        h.Work.Script("offsite", null);
        h.Backup.Provider.IsUnknown = null;
        held?.Release();
        await h.SettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow("local")]
    [DataRow("offsite")]
    public async Task ChainThatDoesNotMatchItsCursor_StopsItsTarget_AndNothingIsDestroyed_UntilAPassHasCompleted(string targetId)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.SetChainMismatch(targetId);
        var files = await h.DeleteFilesAsync(2);

        // The passes succeed. It is the reclaim that sees it.
        await h.RunAndSettleAsync();
        (h.Backup.StatusOf(targetId).State, h.Targets.ReadGate().DestroyableThrough).ShouldBe((BackupTargetState.Stopped, null));
        h.Backup.StatusOf(targetId).Failure.ShouldBeOfType<BackupTargetStoppedException>();
        h.ShouldBeRetained(files);

        // It is due, and another run finds the same.
        h.Targets.IsWorkDue.ShouldBeTrue();
        await h.RunAndSettleAsync();
        h.Backup.StatusOf(targetId).State.ShouldBe(BackupTargetState.Stopped);
        h.ShouldBeRetained(files);
        h.ChangeSets.ShouldBe([2]);

        h.SetChainMismatch(targetId, isMismatched: false);
        await h.RunAndSettleAsync();
        h.Backup.StatusOf(targetId).State.ShouldBe(BackupTargetState.UpToDate);
        h.ShouldBeGone(files);
    }

    [TestMethod]
    [DataRow("in use")]
    [DataRow("away")]
    [DataRow("not provided")]
    public async Task ChainThatCannotBeLookedAt_EndsTheReclaim_AndTheNextRunMakesAnother_AlsoWithNothingToReport(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");

        if (what is "not provided")
        {
            // Asked for by the pass of the target, and then by the reclaim.
            h.Backup.Provider.IsUnknown = id => id is "offsite" && h.Backup.StatusOf(id).AppliedThroughRun is 2 && h.Targets.IsCheckingChain;
        }
        else
        {
            var kind = what is "in use" ? BackupTargetErrorKind.LeaseHeld : BackupTargetErrorKind.Unreachable;
            h.Work.ChainCheck = (id, _, _) => id is "offsite" ? throw new BackupTargetException(kind, "Not now.") : Task.CompletedTask;
        }

        var files = await h.DeleteFilesAsync(2);
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);
        h.Targets.IsRunDue.ShouldBeTrue();

        // Its target is not said to have failed: it has everything. One that is not provided is said to be that, and gets a pass again.
        h.Backup.StateOf("offsite").ShouldBe((what is "not provided" ? BackupTargetState.NotProvided : BackupTargetState.UpToDate, 2));
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        h.Backup.Provider.IsUnknown = null;

        // A chain that is in use is an ordinary state, and the status of a target that is not provided says so.
        var result = await h.RunAndSettleAsync();
        result.SealedRun.ShouldBeNull();
        (result.ReclaimFailure is not null).ShouldBe(what is "away");
        h.ShouldBeGone(files);

        result = await h.RunAndSettleAsync();
        (result.FilesReclaimed, result.ReclaimFailure, h.Targets.IsRunDue).ShouldBe((2, null, false));
    }

    [TestMethod]
    public async Task ReclaimIsToldWhatEachChainHasToBe()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var seen = new List<(string TargetId, BackupChainPosition Position)>();
        await h.DeleteFilesAsync();
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        await h.RunAndSettleAsync();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var sealedSets = new SealedChangeSets(h.Layout).All;
        h.ChangeSets.ShouldBe([2, 3]);

        h.Work.ChainCheck = (id, position, _) =>
        {
            lock (seen)
                seen.Add((id, position));

            return Task.CompletedTask;
        };

        // One target has everything, and for the other there is one change set after the one it has.
        h.Work.Script("offsite", pass => ScriptedBackupTargetWork.ApplyAsync(pass, sealedSets[0].Header.Reference));
        await h.RunAndSettleAsync();

        var local = h.Backup.CursorOnDisk("local").ShouldNotBeNull();
        var offsite = h.Backup.CursorOnDisk("offsite").ShouldNotBeNull();
        seen.OrderBy(s => s.TargetId).ShouldBe(
            [
                ("local", new BackupChainPosition(local.ChainId, BackupTargetContent.AllFiles, sealedSets[1].Header.Reference, null)),
                ("offsite", new(offsite.ChainId, BackupTargetContent.AllFiles, sealedSets[0].Header.Reference, sealedSets[1].Header.Reference)),
            ]);
        h.ChangeSets.ShouldBe([3]);
    }

    // Three cursors, two of which name different change sets at one number, behind which the third is.
    [TestMethod]
    public async Task TwoCursorsThatDisagree_BehindATargetThatIsBehindBoth_HoldEverything()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite", "third");
        h.Work.Script("offsite", pass => throw new IOException("The target is away."));
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        var reported = new SealedChangeSets(h.Layout).LastHeader.Reference;
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();

        await h.RestartAsync(() =>
        {
            Move("offsite", reported);
            Move("third", new ChangeSetReference(3, Guid.NewGuid()));
        });

        foreach (string target in new[] { "local", "offsite", "third" })
            h.Work.Script(target, _ => Task.CompletedTask);

        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);

        // The gate alone says so. No target is stopped, and nothing would be reported otherwise.
        h.Targets.GetStatuses().ShouldAllBe(s => s.State != BackupTargetState.Stopped);
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<InvalidDataException>().Message.ShouldContain("different change sets of the same run");
        h.ShouldBeRetained(files);

        void Move(string targetId, ChangeSetReference asOf)
        {
            var file = h.Layout.Backup.GetCursorFile(targetId);
            var cursor = BackupCursorFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull();
            BackupKeyFile.Write(file, (cursor with { AsOf = asOf }).GetContent());
        }
    }

    [TestMethod]
    public async Task TargetThatIsStopped_HoldsEverythingInTheNextSessionToo()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var files = await h.DeleteFilesAsync();

        // Its work brings the cursor to the change set, and finds only after that that the chain is not its own.
        h.Work.Script("offsite", async pass =>
        {
            await ScriptedBackupTargetWork.SucceedAsync(pass);
            throw new BackupTargetStoppedException("The chain has a manifest of another history.");
        });

        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);

        for (int session = 0; session < 2; session++)
        {
            await h.Run.LoseAndRetakeLockAsync();
            await h.RunAndSettleAsync();
            h.Backup.StatusOf("offsite").State.ShouldBe(BackupTargetState.Stopped);
            h.ShouldBeRetained(files);
        }
    }

    // What cannot be destroyed

    [TestMethod]
    public async Task GroupThatCannotBeMoved_StaysWhole_WithItsChangeSet_AndIsReported_AndGoesLater()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync(3);

        using (h.HoldRetained(files[1]))
        {
            await h.RunAndSettleAsync();
            h.ShouldBeGone(files[0], files[2]);
            h.ShouldBeRetained(files[1]);
            h.ChangeSets.ShouldBe([2]);
            (h.Targets.IsWorkDue, h.Targets.IsRunDue).ShouldBe((true, true));

            // A change set after it goes all the same.
            var later = await h.DeleteFilesAsync();
            var held = await h.RunAndSettleAsync();
            (held.FilesReclaimed, held.ReclaimFailure is IOException).ShouldBe((2, true));
            held.ReclaimFailure!.Message.ShouldContain(files[1].ToString());
            h.ShouldBeGone(later);
            h.ChangeSets.ShouldBe([2]);
        }

        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
        var result = await h.RunAndSettleAsync();
        (result.FilesReclaimed, result.ReclaimFailure).ShouldBe((1, null));
    }

    [TestMethod]
    public async Task GroupWithAFileThatIsHeldOpen_IsNeverDestroyedInPart()
    {
        RepoOwnerTestHarness.RequireWindows("The rename of a directory fails while a file in it is open");

        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var file = (await h.DeleteFilesAsync()).Single();
        var held = h.Work.HoldNext("offsite");
        await h.RunAsync();
        await held.EnteredAsync();
        var open = h.Layout.GetRetainedGroupDirectory(file).CombineFile("$main.txt", PathOptions.None);

        // As something outside the library does that shares everything. The variants could be deleted one by one.
        using (open.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            held.Release();
            await h.SettleAsync();
            h.ShouldBeRetained(file);
        }

        await h.RunAndSettleAsync();
        h.ShouldBeGone(file);
    }

    [TestMethod]
    [DataRow("damaged")]
    [DataRow("of another number")]
    [DataRow("of another ID")]
    public async Task ChangeSetThatIsNotWhatTheTargetsHave_KeepsItsGroups_AndNoOthers(string what)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var first = await h.DeleteFilesAsync(2);

        using (h.HoldRetained(first))
            await h.RunAndSettleAsync();

        // It was read by the target before this happened to it.
        var file = h.Layout.Backup.GetChangeSetFile(2);
        byte[] before = File.ReadAllBytes(file.PathExport);
        File.WriteAllBytes(file.PathExport, Change(h, before, what));
        var second = await h.DeleteFilesAsync();

        // The newest that the target has is told by its ID as well.
        if (what is "of another ID")
        {
            await h.RunAndSettleAsync();
            h.ShouldBeRetained(first);
            h.ShouldBeRetained(second);
            return;
        }

        await h.RunAndSettleAsync();
        h.ShouldBeRetained(first);
        h.ShouldBeGone(second);
        h.ChangeSets.ShouldBe([2]);

        // It is reported, and is no reason for another run: no run can mend it.
        h.Targets.IsRunDue.ShouldBeFalse();
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<InvalidDataException>();

        File.WriteAllBytes(file.PathExport, before);
        await h.Run.CommittedAsync(adds: 1);
        await h.RunAndSettleAsync();
        h.ShouldBeGone(first);
        (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeNull();

        static byte[] Change(ReclaimTestHarness h, byte[] content, string what)
        {
            if (what is "damaged")
                return [.. content[..^20]];

            using var reader = ChangeSetReader.Open(new MemoryStream(content));
            var header = reader.Header;
            var stream = new MemoryStream();

            var reference = what is "of another ID" ? new ChangeSetReference(header.Reference.Run, Guid.NewGuid()) : new(5, header.Reference.Id);

            if (what is "of another ID")
            {
                // Has the pass fail, so that the cursor stays at this one.
                h.Work.Script("local", _ => throw new IOException("The target is away."));
            }

            using (var writer = new ChangeSetWriter(stream, new ChangeSetHeader(reference, header.Previous, header.Times)))
            {
                while (reader.TryRead(out var line))
                    writer.Write(line);

                writer.Complete();
            }

            return stream.ToArray();
        }
    }

    [TestMethod]
    public async Task ChangeSetThatIsLost_LeavesItsGroupsWhereTheyAre_AndIsReported_AndMakesNoRunDue()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));
        var files = await h.DeleteFilesAsync(2);
        await h.RunAndSettleAsync();

        // Something outside the library removes it before a target has it. That target has no way to go on, but this one goes by its cursor alone.
        h.Layout.Backup.GetChangeSetFile(2).Delete();
        h.Work.Script("offsite", null);
        var later = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(files);
        h.ShouldBeGone(later);
        h.Targets.IsRunDue.ShouldBeFalse();

        for (int run = 0; run < 2; run++)
        {
            var failure = (await h.RunAndSettleAsync()).ReclaimFailure.ShouldBeOfType<FileNotFoundException>();
            failure.Message.ShouldContain("0000000002.changes");
        }

        await h.RestartAsync();
        await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        await h.RunAndSettleAsync();
        h.RetainedGroups.ShouldBe(files, ignoreOrder: true);
    }

    // Reported deletions whose group moves only later

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GroupThatWasStuckWhenItsChangeSetWent_IsDestroyedByItsLineInTheCarry_OnceItHasMoved(bool isRestarted)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var files = await h.DeleteFilesAsync(2);
        var stuck = files[0];

        using (h.Run.HoldGroup(stuck))
        {
            await h.RunAndSettleAsync();
            (h.WhereIs(stuck), h.WhereIs(files[1])).ShouldBe(("files, marked", "gone"));
            h.ChangeSets.ShouldBeEmpty();
            h.ReportedDeletions.ShouldBe([(stuck, 2)]);
        }

        if (isRestarted)
            await h.RestartAsync();

        // It moves now, and the check of a chain fails at that moment.
        h.SetChainMismatch("offsite");
        (await h.RunAndSettleAsync()).SealedRun.ShouldBeNull();
        h.ShouldBeRetained(stuck);
        h.ReportedDeletions.ShouldBe([(stuck, 2)]);

        // Nothing is in the journal that a run acts on, and still one is due.
        (h.Targets.IsRunDue, h.Targets.IsWorkDue).ShouldBe((true, true));

        if (isRestarted)
            await h.RestartAsync();

        h.SetChainMismatch("offsite", isMismatched: false);
        await h.RunAndSettleAsync();
        h.ShouldBeGone(stuck);

        // The line stays in an idle repository, and is no reason for a run.
        (await h.RunAndSettleAsync()).SealedRun.ShouldBeNull();
        h.ReportedDeletions.ShouldBe([(stuck, 2)]);
        (h.Targets.IsRunDue, h.Targets.IsWorkDue).ShouldBe((false, false));

        // The next run that cuts drops it.
        await h.Run.CommittedAsync(adds: 1);
        await h.RunAndSettleAsync();
        h.ReportedDeletions.ShouldBeEmpty();
        h.ChangeSets.ShouldBeEmpty();
        h.Targets.IsWorkDue.ShouldBeFalse();
    }

    [TestMethod]
    public async Task GroupThatWasStuck_AndMovesWhileATargetStillLacksItsChangeSet_StaysUntilTheTargetHasIt()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var stuck = (await h.DeleteFilesAsync()).Single();
        h.Work.Script("offsite", _ => throw new IOException("The target is away."));

        using (h.Run.HoldGroup(stuck))
            await h.RunAndSettleAsync();

        await h.RunAndSettleAsync();
        await h.RunAndSettleAsync();
        h.ShouldBeRetained(stuck);
        h.ReportedDeletions.ShouldBe([(stuck, 2)]);

        h.Work.Script("offsite", null);
        await h.RunAndSettleAsync();
        h.ShouldBeGone(stuck);
        h.ChangeSets.ShouldBeEmpty();
    }

    // Beside other work

    [TestMethod]
    public async Task PassInsideTheGate_KeepsWhatItsTargetMayStillNeed_WhileAReclaimDestroysTheRest()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var first = await h.DeleteFilesAsync(2);
        var reclaim = h.HoldReclaimAt(BackupReclaimStep.Checked);
        await h.RunAsync();
        reclaim.WaitUntilReached();

        // The next run starts passes beside it. One of them stays inside the gate, with its cursor not written yet.
        var second = await h.DeleteFilesAsync(2);
        var pass = h.Work.HoldNext("offsite", ignoresCancellation: true);
        (await h.RunAsync()).SealedRun.ShouldBe(3);
        var entry = (await pass.EnteredAsync()).EnterGate();
        await h.Backup.SettleAsync(3, "local");

        // The reclaim is not held up by it, and passes over what the target does not have.
        reclaim.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming);
        h.ShouldBeGone(first);
        h.ShouldBeRetained(second);
        h.ChangeSets.ShouldBe([3]);

        entry.Dispose();
        pass.Release();
        await h.SettleAsync();
        h.ShouldBeGone(second);
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task GateIsReadAgainForEachGroup()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var files = await h.DeleteFilesAsync(5);
        int moved = 0;

        // A stop that is noted halfway, by the pass of a run that comes meanwhile for example.
        h.Targets.ReclaimHook = (step, _) =>
        {
            if (step is BackupReclaimStep.GroupDestroyed && ++moved is 2)
                h.Targets.NoteStopped("local", new BackupTargetStoppedException("The chain is closed."));
        };

        await h.RunAndSettleAsync();
        h.RetainedGroups.Count.ShouldBe(3);
        files.Count(h.IsWhole).ShouldBe(3);
        h.ChangeSets.ShouldBe([2]);

        h.Targets.ReclaimHook = null;
        await h.RunAndSettleAsync();
        h.ShouldBeGone(files);
    }

    [TestMethod]
    public async Task RunWhileAChainIsBeingChecked_WaitsWithItsPassForThatTarget_AndSaysThatItIsUnderWay()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var check = h.HoldCheck("local");
        var files = await h.DeleteFilesAsync();
        await h.RunAsync();
        await check.EnteredAsync();
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 2));

        // The other target goes on.
        var later = await h.DeleteFilesAsync();
        await h.RunAsync();
        await h.Backup.SettleAsync(3, "offsite");
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.ApplyRunning, 2));
        var wait = h.Backup.WaitAsync(3);
        await Task.Delay(50, TestContext.CancellationToken);
        wait.IsCompleted.ShouldBeFalse();

        // The scripted work sees to it that the two were never at the chain at the same time.
        h.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        check.Release();
        (await wait).ShouldAllBe(s => s.AppliedThroughRun == 3);
        await h.SettleAsync();
        h.ShouldBeGone([.. files, .. later]);
    }

    [TestMethod]
    public async Task PassThatBeginsWhileAnotherChainIsBeingChecked_HoldsNothingUp()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        h.Work.KeepEverything();
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();

        // By a run that starts no pass, so that the reclaim has nothing to wait for when it begins.
        var check = h.HoldCheck("local");
        await h.RunAsync();
        await check.EnteredAsync();

        var pass = h.Work.HoldNext("offsite");
        var later = await h.DeleteFilesAsync();
        await h.RunAsync();
        await pass.EnteredAsync();
        check.Release();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.ChangeSets is [3]);
        h.ShouldBeGone(files);
        h.ShouldBeRetained(later);

        pass.Release();
        await h.SettleAsync();
        h.ShouldBeGone(later);
    }

    [TestMethod]
    public async Task FileWhoseLockIsHeld_IsWaitedForOutsideTheGate_AndIsWholeUntilThen()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var file = (await h.DeleteFilesAsync()).Single();
        var gate = h.HoldReclaimAt(BackupReclaimStep.Checked);
        await h.RunAsync();
        gate.WaitUntilReached();

        // As an apply has it while it lists the group.
        var fileLock = await h.Owner.FileLocks.LockAsync(file, TestContext.CancellationToken);
        gate.Open();
        await Task.Delay(100, TestContext.CancellationToken);
        h.ShouldBeRetained(file);
        h.Targets.IsReclaiming.ShouldBeTrue();

        // Nothing is inside the gate, so what closes it does not wait: neither a session start nor a dispose waits for the lock of a file.
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Targets.WaitUntilGateIsEmptyAsync(TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        h.ShouldBeRetained(file);

        fileLock.Dispose();
        await h.RunAndSettleAsync();
        h.ShouldBeGone(file);
    }

    [TestMethod]
    [DataRow("session", true)]
    [DataRow("session", false)]
    [DataRow("dispose", true)]
    [DataRow("dispose", false)]
    [DataRow("removal", true)]
    [DataRow("removal", false)]
    public async Task WhateverClosesTheGate_WaitsForWhatAReclaimHasInsideIt_AndForNothingElse(string what, bool isInside)
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local", "offsite");
        var files = await h.DeleteFilesAsync(3);

        // Inside the gate it has just moved a group. Outside it, a target does not answer and does not observe its cancellation.
        var gate = isInside ? h.HoldReclaimAt(BackupReclaimStep.GroupMoved) : null;
        var check = isInside ? null : h.HoldCheck("offsite");
        await h.RunAsync();
        gate?.WaitUntilReached();
        await (check?.EnteredAsync() ?? Task.CompletedTask);

        var closing = what switch
        {
            "session" => Task.Run(async () =>
            {
                RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                await h.Owner.EnsureLockAsync();
            }),
            "dispose" => Task.Run(async () => await h.Owner.DisposeAsync()),
            _ => Task.Run(() => h.Backup.ChangeTargetsAsync("local")),
        };

        if (gate is not null)
        {
            // Long enough for each of them to have returned, if it did not wait.
            await Task.Delay(1000, TestContext.CancellationToken);
            closing.IsCompleted.ShouldBeFalse();
            gate.Open();
        }

        await closing.WaitAsync(_timeout, TestContext.CancellationToken);

        if (what is not "removal")
        {
            // The one that it had moved is gone, and no other is, whatever the reclaim goes on to do.
            h.RetainedGroups.Count.ShouldBe(isInside ? 2 : 3);
            check?.Release();
            await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsReclaiming && !h.Targets.IsCheckingChain);
            files.Count(h.IsWhole).ShouldBe(isInside ? 2 : 3);
            h.ChangeSets.ShouldBe([2]);

            if (what is "dispose")
                await h.RestartAsync();

            await h.RunAndSettleAsync();
        }
        else
        {
            // The target that is left has everything, so another reclaim follows with no run in between.
            check?.Release();
            await h.SettleAsync();
        }

        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task StopThatAReclaimFindsForATargetThatIsOfANewSession_IsNotNoted()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var check = h.HoldCheck("local");
        await h.DeleteFilesAsync();
        await h.RunAsync();
        await check.EnteredAsync();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        check.Fail(new BackupTargetStoppedException("The chain is closed."));
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Targets.IsCheckingChain);
        h.Backup.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 2));
    }

    [TestMethod]
    public async Task TargetThatIsAddedWhileAReclaimIsUnderWay_HoldsTheGate_UntilItHasABase()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync(4);
        var gate = h.HoldReclaimAt(BackupReclaimStep.GroupDestroyed);
        await h.RunAsync();
        gate.WaitUntilReached();

        await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken)
            .WaitAsync(_timeout, TestContext.CancellationToken);
        gate.Open();
        await h.SettleAsync();
        h.RetainedGroups.Count.ShouldBe(3);
        files.Count(h.IsWhole).ShouldBe(3);

        // A target without a chain is no reason for work, but its base is.
        await h.RunAndSettleAsync();
        h.Backup.StateOf("offsite").ShouldBe((BackupTargetState.UpToDate, 3));
        h.ShouldBeGone(files);
        h.ChangeSets.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TargetThatIsAddedAndHasItsBase_WhileAReclaimIsUnderWay_IsLookedAtBeforeAnythingIsDestroyed()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync(2);
        var gate = h.HoldReclaimAt(BackupReclaimStep.Checked);
        await h.RunAsync();
        gate.WaitUntilReached();

        await h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, TestContext.CancellationToken)
            .WaitAsync(_timeout, TestContext.CancellationToken);
        var check = h.HoldCheck("offsite");
        await h.RunAsync();
        await check.EnteredAsync();

        // By the cursors alone the gate is open again. The one that was cancelled goes on, and gets nothing done.
        h.Targets.ReadGate().DestroyableThrough!.Value.Run.ShouldBe(3);
        gate.Open();
        await Task.Delay(100, TestContext.CancellationToken);
        h.ShouldBeRetained(files);

        check.Fail(new BackupTargetStoppedException("The chain is that of another history."));
        await h.SettleAsync();
        h.ShouldBeRetained(files);
        h.Backup.StatusOf("offsite").State.ShouldBe(BackupTargetState.Stopped);
    }

    [TestMethod]
    public async Task WaitForTheTargets_FromInsideTheCheckOfAChain_IsRefused()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        Exception? refusal = null;

        h.Work.ChainCheck = async (_, _, _) => refusal = await Should.ThrowAsync<InvalidOperationException>(() => h.Backup.WaitAsync());
        var files = await h.DeleteFilesAsync();
        await h.RunAndSettleAsync();
        refusal.ShouldNotBeNull();
        h.ShouldBeGone(files);
    }

    [TestMethod]
    public async Task WorkingDirectoryThatIsMissing_IsMadeForTheGroup()
    {
        await using var h = await ReclaimTestHarness.OpenWithChainsAsync("local");
        var files = await h.DeleteFilesAsync();
        var gate = h.HoldReclaimAt(BackupReclaimStep.Checked);
        await h.RunAsync();
        gate.WaitUntilReached();
        h.Layout.TempDirectory.Delete(recursive: true);
        gate.Open();
        await h.SettleAsync();
        h.ShouldBeGone(files);
    }
}
