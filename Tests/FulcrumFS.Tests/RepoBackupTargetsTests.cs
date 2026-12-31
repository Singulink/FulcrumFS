using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// The workers of the backup targets (the plan's 7.1 step 8, and 9.3): what starts a pass and up to where it applies, what a target that hangs or fails holds up,
// the files that a pass writes, and the gate. What the end of a session, a dispose and a change of the policy do to them is in the RepoBackupTargetsStopTests,
// and the waits are in the RepoBackupTargetsWaitTests.
[PrefixTestClass]
public sealed class RepoBackupTargetsTests
{
    public required TestContext TestContext { get; set; }

    // What a run starts

    [TestMethod]
    public async Task Run_StartsTheBasesThatItNames_AndALaterOneAPassForEveryTargetWithAChain()
    {
        await using var h = await OpenAsync("local", "offsite", "third");

        h.CompleteRun(3, "local", "offsite");
        await h.SettleAsync(3, "local", "offsite");

        foreach (string target in new[] { "local", "offsite" })
        {
            var pass = h.Work.PassesOf(target).ShouldHaveSingleItem();
            (pass.StartsBase, pass.Through, pass.Target.Id, pass.RepositoryId).ShouldBe((true, ChangeSet(3), target, h.Owner.RepositoryId));
            pass.Policy.ShouldBe(h.Owner.BackupPolicy);
            h.CursorOnDisk(target).ShouldNotBeNull().AsOf.ShouldBe(ChangeSet(3));
        }

        // The base file is gone, and the target that the run did not name has not been touched.
        TargetFiles(h.Repo.Layout).ShouldBe(["local", "offsite"]);
        h.StateOf("third").ShouldBe((BackupTargetState.Behind, null));
        var chain = h.CursorOnDisk("local")!.ChainId;

        h.CompleteRun(4);
        await h.SettleAsync(4, "local", "offsite");

        h.Work.PassesOf("local")[1].StartsBase.ShouldBeFalse();
        h.CursorOnDisk("local")!.ChainId.ShouldBe(chain);
        h.Work.PassesOf("third").ShouldBeEmpty();
        h.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 4));
        h.StatusOf("local").LastAppliedAt.ShouldBe(h.Repo.Time.GetUtcNow());

        // A base is not started a second time for a target that has a chain.
        h.CompleteRun(5, "local", "third");
        await h.SettleAsync(5, "local", "offsite", "third");
        h.Work.PassesOf("local")[2].StartsBase.ShouldBeFalse();
        h.Work.PassesOf("third").ShouldHaveSingleItem().StartsBase.ShouldBeTrue();
    }

    [TestMethod]
    public async Task TargetThatHangs_HoldsUpNoOther_AndItsRunningPassIsLeftAloneByTheRunsThatFollow()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var held = h.Work.HoldNext("local");

        h.CompleteRun(2);
        var pass = await held.EnteredAsync();
        await h.SettleAsync(2, "offsite");

        for (int run = 3; run <= 5; run++)
        {
            h.CompleteRun(run);
            await h.SettleAsync(run, "offsite");
        }

        h.Work.RunsOf("offsite").ShouldBe([1, 2, 3, 4, 5]);
        h.StateOf("local").ShouldBe((BackupTargetState.ApplyRunning, 1));
        pass.CancellationToken.IsCancellationRequested.ShouldBeFalse();

        // It applies up to the run that started it and no further, and it is the next run that brings the target on.
        held.Release();
        await h.SettleAsync(2, "local");
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, 2));
        (h.Targets.IsWorkDue, h.Targets.NewestSealedRun).ShouldBe((true, 5));

        h.CompleteRun(6);
        await h.SettleAsync(6, "local", "offsite");
        h.Work.RunsOf("local").ShouldBe([1, 2, 6]);
        h.Targets.IsWorkDue.ShouldBeFalse();
    }

    [TestMethod]
    public async Task RunsThatCompleteWhileABaseIsMade_AreAppliedRightAfterIt()
    {
        await using var h = await OpenAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(1, "local");
        await held.EnteredAsync();
        h.StateOf("local").ShouldBe((BackupTargetState.BaseRunning, null));

        h.CompleteRun(2);
        h.CompleteRun(3);
        held.Release();

        await h.SettleAsync(3, "local");
        h.Work.RunsOf("local").ShouldBe([1, 3]);
        h.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 3));
    }

    [TestMethod]
    public async Task ChangeSetOfARunThatHasNotCompletedItsSteps_IsNotApplied()
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local");

        h.CompleteRun(2);
        var pass = await held.EnteredAsync();
        h.Targets.NoteSealed(ChangeSet(3));

        (pass.Through.Run, pass.NewestSealedRun).ShouldBe((2, 3));
        await Should.ThrowAsync<ArgumentException>(() => pass.WriteCursorAsync(pass.Position.Cursor! with { AsOf = ChangeSet(3) }).AsTask());

        held.Release();
        await h.SettleAsync(2, "local");
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, 2));
        h.Work.RunsOf("local").ShouldBe([1, 2]);
    }

    [TestMethod]
    public async Task Pass_RunsInAFlowOfItsOwn_WithNoLockHeld_AndOutsideTheRun()
    {
        await using var h = await OpenAsync("local");
        var flow = new AsyncLocal<string?> { Value = "of the test" };
        var held = h.Work.HoldNext("local");
        string? seen = "nothing";
        (bool InsideCall, bool InsideQuestion, bool InsideRun, bool PolicyLock)? inside = null;

        h.Work.Script("local", async pass =>
        {
            seen = flow.Value;
            inside = (h.Targets.IsInsideTargetCall, h.Targets.IsInsideTargetQuestion, h.Owner.IsInsideRunCallback, h.Owner.PolicyLock.IsHeldForWrite);
            await ScriptedBackupTargetWork.SucceedAsync(pass);
        });

        // Started from inside a callback of the run.
        h.Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        {
            await run!.CallOutAsync(
                (_, _) =>
                {
                    h.Owner.StartTargetWork(run, ChangeSet(1), ["local"]);
                    return ValueTask.CompletedTask;
                },
                0,
                TestContext.CancellationToken);
        }

        // The run has left its steps while the pass goes on.
        await held.EnteredAsync();
        h.Owner.TryEnterRun(out var next).ShouldBe(RepoRunEntry.Entered);
        next!.Dispose();

        held.Release();
        await h.SettleAsync(1, "local");
        (seen, inside).ShouldBe((null, (true, false, false, false)));
        h.Targets.IsInsideTargetCall.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow("services")]
    [DataRow("policy")]
    public async Task WithoutServicesOrAPolicy_ARunStartsNothing(string missing)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();

        if (missing is not "policy")
            repo.AttachPolicyOnDisk(NewPolicy("local"));

        var work = new ScriptedBackupTargetWork();
        var provider = new RecordingProvider();
        await using var owner = repo.NewOwner(backupServices: missing is "services" ? null : provider.ToServices(), backupTargetWork: work);

        await owner.OpenAsync(create: false, TestContext.CancellationToken);
        (await owner.BackupTargets.AskHighestRunsAsync(TestContext.CancellationToken)).ShouldBeEmpty();

        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
            owner.StartTargetWork(run!, ChangeSet(1), ["local"]);

        var statuses = await owner.WaitForTargetsAsync(null, null, TestContext.CancellationToken);
        statuses.Select(s => s.State).ShouldBe(missing is "policy" ? [] : [BackupTargetState.NotProvided]);
        (work.Passes.Count, provider.Requests.Count, owner.BackupTargets.IsWorkDue).ShouldBe((0, 0, false));
    }

    // How a pass ends

    [TestMethod]
    public async Task PassThatFails_IsReported_AndTheNextRunMakesAnother()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        h.Work.Script("local", _ => throw new InvalidOperationException("The target is full."));

        h.CompleteRun(2);
        await h.SettleAsync(2, "offsite");
        await h.WaitForStateAsync("local", BackupTargetState.Failed);

        var status = h.StatusOf("local");
        (status.AppliedThroughRun, status.Failure!.Message, h.Targets.IsWorkDue).ShouldBe((1, "The target is full.", true));
        h.StatusOf("offsite").Failure.ShouldBeNull();

        // A failure does not hold the gate by itself: the cursor does.
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(1));

        h.Work.Script("local", null);
        h.CompleteRun(3);
        await h.SettleAsync(3, "local", "offsite");
        (h.StatusOf("local").State, h.StatusOf("local").Failure, h.Targets.IsWorkDue).ShouldBe((BackupTargetState.UpToDate, null, false));
    }

    [TestMethod]
    public async Task PassThatReturnsBeforeItsTargetHasEverything_IsAFailure()
    {
        await using var h = await OpenWithChainsAsync("local");
        h.Work.Script("local", pass => ScriptedBackupTargetWork.ApplyAsync(pass, ChangeSet(2)));

        h.CompleteRun(3);
        await h.WaitForStateAsync("local", BackupTargetState.Failed);

        (h.StatusOf("local").AppliedThroughRun, h.StatusOf("local").Failure).ShouldBe((2, h.StatusOf("local").Failure.ShouldBeOfType<InvalidOperationException>()));
        h.Work.RunsOf("local").ShouldBe([1, 3]);
    }

    [TestMethod]
    public async Task TargetThatIsStopped_HoldsTheGate_UntilAPassHasCompleted()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(1));

        h.Work.Script("local", _ => throw new BackupTargetStoppedException("The chain is not that of the cursor."));
        h.CompleteRun(2);
        await h.SettleAsync(2, "offsite");
        await h.WaitForStateAsync("local", BackupTargetState.Stopped);

        var gate = h.Targets.ReadGate();
        gate.DestroyableThrough.ShouldBeNull();
        gate.Targets.Select(t => (t.Target.Id, t.IsStopped)).ShouldBe([("local", true), ("offsite", false)]);

        // A target that cannot be reached any more says nothing about its chain.
        h.Work.Script("local", _ => throw new IOException("The target cannot be reached."));
        h.CompleteRun(3);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.RunsOf("local").Contains(3) && h.StatusOf("local").State is not BackupTargetState.ApplyRunning);
        (h.StatusOf("local").State, h.StatusOf("local").Failure!.Message).ShouldBe((BackupTargetState.Stopped, "The chain is not that of the cursor."));
        await h.SettleAsync(3, "offsite");

        h.Work.Script("local", null);
        h.CompleteRun(4);
        await h.SettleAsync(4, "local", "offsite");
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(4));

        // As a reclaim finds it.
        h.Targets.NoteStopped("offsite", new BackupTargetStoppedException("The chain is closed."));
        (h.StatusOf("offsite").State, h.Targets.ReadGate().DestroyableThrough, h.Targets.IsWorkDue).ShouldBe((BackupTargetState.Stopped, null, true));
    }

    // The reclaim runs inside a pass, before its end, and can find the chain of that pass's own target.
    [TestMethod]
    public async Task StopThatIsNotedDuringAPass_EndsWithTheNextOneThatCompletes()
    {
        await using var h = await OpenWithChainsAsync("local");
        var reason = new BackupTargetStoppedException("The chain is closed.");

        h.Work.Script("local", async pass =>
        {
            await ScriptedBackupTargetWork.SucceedAsync(pass);
            h.Targets.NoteStopped("local", reason);
        });

        h.CompleteRun(2);
        await h.WaitForStateAsync("local", BackupTargetState.Stopped);
        (h.StatusOf("local").Failure, h.StatusOf("local").AppliedThroughRun, h.Targets.IsWorkDue).ShouldBe((reason, 2, true));
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();

        // A run that has nothing to report makes the pass that looks at the chain again.
        h.Work.Script("local", null);
        h.CompleteRun(2);
        await h.SettleAsync(2, "local");
        h.Work.RunsOf("local").ShouldBe([1, 2, 2]);
        (h.StatusOf("local").Failure, h.Targets.ReadGate().DestroyableThrough).ShouldBe((null, ChangeSet(2)));
    }

    [TestMethod]
    public async Task TargetThatTheProviderDoesNotKnow_IsNotProvided_AndAProviderThatThrowsIsAFailure()
    {
        await using var h = await OpenAsync("local", "unknown");
        h.CompleteRun(1, "local", "unknown");
        await h.SettleAsync(1, "local");
        await h.WaitForStateAsync("unknown", BackupTargetState.NotProvided);
        h.Work.PassesOf("unknown").ShouldBeEmpty();
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();

        h.Provider.Inside = (_, _) => throw new InvalidOperationException("No credentials.");
        h.CompleteRun(2);
        await h.WaitForStateAsync("local", BackupTargetState.Failed);
        h.StatusOf("local").Failure!.Message.ShouldBe("No credentials.");
    }

    // The files of a target

    [TestMethod]
    public async Task Pass_CannotWriteACursorOrABaseThatDoesNotFollow()
    {
        await using var h = await OpenAsync("local");
        var held = h.Work.HoldNext("local");
        h.CompleteRun(2, "local");
        var pass = await held.EnteredAsync();
        var chain = Guid.NewGuid();

        await Should.ThrowAsync<InvalidOperationException>(() => pass.RemoveBaseAsync().AsTask());
        await Should.ThrowAsync<ArgumentException>(
            () => pass.WriteBaseAsync(new BackupBaseFile(chain, BackupTargetContent.DeletedFilesOnly, ChangeSet(2))).AsTask());

        await pass.WriteBaseAsync(new BackupBaseFile(chain, BackupTargetContent.AllFiles, ChangeSet(2)));
        pass.Position.Base!.ChainId.ShouldBe(chain);
        await Should.ThrowAsync<InvalidOperationException>(
            () => pass.WriteBaseAsync(new BackupBaseFile(Guid.NewGuid(), BackupTargetContent.AllFiles, ChangeSet(2))).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(
            () => pass.WriteBaseAsync(new BackupBaseFile(chain, BackupTargetContent.AllFiles, ChangeSet(1))).AsTask());

        // The same base again, with the ID of a write.
        var rewritten = new BackupBaseFile(chain, BackupTargetContent.AllFiles, ChangeSet(2)) { WriteId = Guid.NewGuid() };
        await pass.WriteBaseAsync(rewritten);
        pass.Position.Base.ShouldBe(rewritten);
        BackupTargetPosition.Read(h.Repo.Layout.Backup, pass.Target).Base.ShouldBe(rewritten);

        await ShouldRefuseAsync(new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, ChangeSet(2)));
        await ShouldRefuseAsync(new BackupCursorFile(chain, BackupTargetContent.DeletedFilesOnly, ChangeSet(2)));
        await ShouldRefuseAsync(new BackupCursorFile(chain, BackupTargetContent.AllFiles, ChangeSet(3)));

        var cursor = new BackupCursorFile(chain, BackupTargetContent.AllFiles, ChangeSet(2));
        await pass.WriteCursorAsync(cursor);
        await Should.ThrowAsync<InvalidOperationException>(() => pass.WriteBaseAsync(rewritten).AsTask());
        await ShouldRefuseAsync(cursor with { AsOf = ChangeSet(1) });
        await ShouldRefuseAsync(new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, ChangeSet(2)));
        h.CursorOnDisk("local").ShouldBe(cursor);

        held.Release();
        await h.SettleAsync(2, "local");
        TargetFiles(h.Repo.Layout).ShouldBe(["local"]);

        async Task ShouldRefuseAsync(BackupCursorFile file) => await Should.ThrowAsync<ArgumentException>(() => pass.WriteCursorAsync(file).AsTask());
    }

    [TestMethod]
    public async Task CursorThatAReaderHasOpen_IsWrittenOnceTheReaderIsDone()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be replaced");

        await using var h = await OpenWithChainsAsync("local");

        using (new FileStream(h.Repo.Layout.Backup.GetCursorFile("local").PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            h.CompleteRun(2);
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Work.RunsOf("local").Contains(2));
            await Task.Delay(50, TestContext.CancellationToken);
            h.StateOf("local").ShouldBe((BackupTargetState.ApplyRunning, 1));
        }

        await h.SettleAsync(2, "local");
        h.StateOf("local").ShouldBe((BackupTargetState.UpToDate, 2));
    }

    [TestMethod]
    public async Task WhatAPassReportsOfTheChain_IsInTheStatus()
    {
        await using var h = await OpenWithChainsAsync("local");
        var trimmed = RepoOwnerTestHarness.StartTime;

        h.Work.Script("local", async pass =>
        {
            pass.ReportChain(new BackupChainReport
            {
                ChainBytes = 1234,
                FilesLeftOut = 5,
                LastTrimmedAt = trimmed,
                TrimmedThroughRun = 1,
                TrimSkipped = true,
            });

            await ScriptedBackupTargetWork.SucceedAsync(pass);
        });

        h.StatusOf("local").ChainBytes.ShouldBeNull();
        h.CompleteRun(2);
        await h.SettleAsync(2, "local");

        var status = h.StatusOf("local");
        (status.ChainBytes, status.FilesLeftOut, status.LastTrimmedAt, status.TrimmedThroughRun, status.TrimSkipped).ShouldBe((1234, 5, trimmed, 1, true));
    }

    // What a session start reads

    [TestMethod]
    public async Task SessionStart_KnowsHowFarTheTargetsAre_AndStartsNothingBeforeARunHasCompleted()
    {
        await using var h = await OpenAsync("local", "offsite", "third");
        await h.Owner.DisposeAsync();
        var (chain, begun) = (Guid.NewGuid(), Guid.NewGuid());
        WriteCursor(h.Repo, "local", chain, 4);
        WriteBase(h.Repo, "offsite", begun, 3);
        h.Repo.Layout.Backup.ChangesDirectory.Create();
        BackupKeyFile.Write(h.Repo.Layout.Backup.SequenceFile, new BackupSequenceFile(ChangeSet(5)).GetContent());

        await h.OpenOwnerAsync();
        (h.Targets.NewestSealedRun, h.Targets.IsWorkDue, h.Work.Passes.Count).ShouldBe((5, true, 0));
        h.Targets.GetStatuses().Select(s => (s.State, s.AppliedThroughRun)).ShouldBe(
            [(BackupTargetState.Behind, 4), (BackupTargetState.Behind, null), (BackupTargetState.Behind, null)]);

        // A base goes on in the chain that it began, and only a target with neither file waits for a run that starts its base.
        h.CompleteRun(6);
        await h.SettleAsync(6, "local", "offsite");
        (h.CursorOnDisk("local")!.ChainId, h.CursorOnDisk("offsite")!.ChainId).ShouldBe((chain, begun));
        h.Work.PassesOf("offsite").ShouldHaveSingleItem().StartsBase.ShouldBeFalse();
        h.Work.PassesOf("third").ShouldBeEmpty();
    }

    [TestMethod]
    public async Task SessionStart_TakesTheHighestNumberFromTheChangeSetsWhereTheLastOneIsMissing()
    {
        await using var h = await OpenWithChainsAsync("local");
        await h.Owner.DisposeAsync();
        h.Repo.Layout.Backup.ChangesDirectory.Create();

        foreach (long run in new long[] { 2, 7, 3 })
        {
            string name = new BackupRunFileName(BackupRunFileKind.ChangeSet, run).ToString();
            File.WriteAllText(h.Repo.Layout.Backup.ChangesDirectory.CombineFile(name, PathOptions.None).PathExport, "not read");
        }

        await h.OpenOwnerAsync();
        h.Targets.NewestSealedRun.ShouldBe(7);
        h.StateOf("local").ShouldBe((BackupTargetState.Behind, 1));
    }

    [TestMethod]
    public async Task TargetWhoseCursorCannotBeRead_IsStopped_GetsNoNewBase_AndGoesOnOnceItCanBe()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var chain = h.CursorOnDisk("local")!.ChainId;
        await h.Owner.DisposeAsync();
        File.WriteAllText(h.Repo.Layout.Backup.GetCursorFile("local").PathExport, "version=1\n");

        await h.OpenOwnerAsync();
        h.StateOf("local").ShouldBe((BackupTargetState.Stopped, null));
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken)).ShouldBeEmpty();

        h.CompleteRun(2, "local");
        await h.SettleAsync(2, "offsite");
        await h.WaitForStateAsync("local", BackupTargetState.Stopped);
        h.StatusOf("local").Failure!.Message.ShouldContain(h.Repo.Layout.Backup.GetCursorFile("local").PathDisplay);
        h.Work.RunsOf("local").ShouldBe([1]);

        WriteCursor(h.Repo, "local", chain, 1);
        h.CompleteRun(3);
        await h.SettleAsync(3, "local", "offsite");
        (h.StatusOf("local").State, h.CursorOnDisk("local")!.ChainId, h.Targets.ReadGate().DestroyableThrough)
            .ShouldBe((BackupTargetState.UpToDate, chain, ChangeSet(3)));
    }

    // Unlike one that cannot be parsed, it says nothing about the chain: the file is there, and something else has it open.
    [TestMethod]
    public async Task TargetWhoseCursorIsDenied_HasFailed_AndIsNotStopped()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing cannot be read");

        await using var h = await OpenWithChainsAsync("local", "offsite");
        await h.Owner.DisposeAsync();

        using (new FileStream(h.Repo.Layout.Backup.GetCursorFile("local").PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await h.OpenOwnerAsync();
            h.StateOf("local").ShouldBe((BackupTargetState.Failed, null));

            // The pass looks at the file again, and finds the same.
            h.CompleteRun(2);
            h.StateOf("local").State.ShouldBe(BackupTargetState.ApplyRunning);
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.StateOf("local").State is not BackupTargetState.ApplyRunning);
            h.StateOf("local").ShouldBe((BackupTargetState.Failed, null));
            (h.Targets.ReadGate().DestroyableThrough, h.Work.RunsOf("local").Count).ShouldBe((null, 1));
            await h.SettleAsync(2, "offsite");
        }

        h.CompleteRun(3);
        await h.SettleAsync(3, "local", "offsite");
        (h.StatusOf("local").Failure, h.Targets.ReadGate().DestroyableThrough).ShouldBe((null, ChangeSet(3)));
    }

    [TestMethod]
    public async Task TargetWhoseFilesAreGoneWhenAPassLooksAtThemAgain_GetsNoPass_AndANewBaseByTheNextRun()
    {
        await using var h = await OpenWithChainsAsync("local");
        var cursorFile = h.Repo.Layout.Backup.GetCursorFile("local");
        await h.Owner.DisposeAsync();
        File.WriteAllText(cursorFile.PathExport, "version=1\n");
        await h.OpenOwnerAsync();
        h.StateOf("local").State.ShouldBe(BackupTargetState.Stopped);
        cursorFile.Delete();

        // Neither the target nor the provider is asked for anything.
        int requests = h.Provider.Requests.Count;
        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StateOf("local").State is not BackupTargetState.ApplyRunning and not BackupTargetState.BaseRunning);
        (h.Work.RunsOf("local").Count, h.Provider.Requests.Count, h.Targets.ReadGate().DestroyableThrough).ShouldBe((1, requests, null));
        h.StatusOf("local").Failure.ShouldNotBeNull();

        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken)).ShouldHaveSingleItem().TargetId.ShouldBe("local");
        h.CompleteRun(3, "local");
        await h.SettleAsync(3, "local");
        h.Work.PassesOf("local")[^1].StartsBase.ShouldBeTrue();
        h.StatusOf("local").Failure.ShouldBeNull();
    }

    [TestMethod]
    [DataRow("same chain", true)]
    [DataRow("denied", true)]
    [DataRow("another chain", false)]
    [DataRow("no chain", false)]
    public async Task StopOfATarget_IsKeptByASessionStart_UnlessTheTargetHasAnotherChainOrNone(string what, bool isKept)
    {
        if (what is "denied")
            RepoOwnerTestHarness.RequireWindows("A file that is open without sharing cannot be read");

        await using var h = await OpenWithChainsAsync("local", "offsite");
        var cursorFile = h.Repo.Layout.Backup.GetCursorFile("local");
        var reason = new BackupTargetStoppedException("The chain is closed.");
        h.Targets.NoteStopped("local", reason);
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        switch (what)
        {
            case "denied":
                // A session in between that cannot read the file learns nothing from it.
                using (new FileStream(cursorFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
                    (h.StateOf("local"), h.StatusOf("local").Failure).ShouldBe(((BackupTargetState.Stopped, null), reason));
                }

                RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                break;

            case "another chain":
                // Another instance that had the repository in between has started a new one.
                WriteCursor(h.Repo, "local", Guid.NewGuid(), 1);
                break;

            case "no chain":
                cursorFile.Delete();
                break;
        }

        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        var state = isKept ? BackupTargetState.Stopped : what is "no chain" ? BackupTargetState.Behind : BackupTargetState.UpToDate;
        (h.StatusOf("local").State, h.StatusOf("local").Failure).ShouldBe((state, isKept ? reason : null));
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(what is "another chain" ? ChangeSet(1) : null);

        // And a pass that completes ends it, as in the session that it was noted in.
        h.CompleteRun(2, "local");
        await h.SettleAsync(2, "local", "offsite");
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(2));
    }

    [TestMethod]
    public async Task CursorOfAnotherContentKind_IsNoPositionOfTheTarget()
    {
        var repo = new RepoOwnerTestHarness();
        repo.Layout.Backup.TargetsDirectory.Create();
        WriteCursorAndBase(repo.Layout, "local", BackupTargetContent.DeletedFilesOnly);

        BackupTargetPosition.Read(repo.Layout.Backup, new BackupPolicyTarget("local")).HasNoChain.ShouldBeTrue();

        var position = BackupTargetPosition.Read(repo.Layout.Backup, new BackupPolicyTarget("local") { Content = BackupTargetContent.DeletedFilesOnly });
        (position.HasNoChain, position.Problem, position.Cursor!.AsOf, position.Base!.Run).ShouldBe(
            (false, null, BackupTestSupport.Reference, BackupTestSupport.Reference));
    }

    // The gate

    [TestMethod]
    public async Task Gate_SaysThroughWhichChangeSetEveryTargetIs()
    {
        await using var h = await OpenAsync("local", "offsite");
        h.CompleteRun(1, "local");
        await h.SettleAsync(1, "local");

        // A target whose base has not completed holds it.
        var gate = h.Targets.ReadGate();
        gate.DestroyableThrough.ShouldBeNull();
        gate.Targets.Select(t => (t.Target.Id, t.Cursor?.AsOf.Run)).ShouldBe([("local", 1L), ("offsite", null)]);

        h.CompleteRun(2, "offsite");
        await h.SettleAsync(2, "local", "offsite");
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(2));

        var held = h.Work.HoldNext("offsite");
        h.CompleteRun(3);
        await held.EnteredAsync();
        await h.SettleAsync(3, "local");
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(2));

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
    }

    [TestMethod]
    public async Task Gate_IsHeldByTwoCursorsAtOneNumberWithDifferentChangeSets()
    {
        await using var h = await OpenAsync("local", "offsite");
        await h.Owner.DisposeAsync();
        WriteCursor(h.Repo, "local", Guid.NewGuid(), 4);
        var other = new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.AllFiles, new ChangeSetReference(4, Guid.NewGuid()));
        BackupKeyFile.Write(h.Repo.Layout.Backup.GetCursorFile("offsite"), other.GetContent());

        await h.OpenOwnerAsync();
        h.Targets.ReadGate().DestroyableThrough.ShouldBeNull();
    }

    [TestMethod]
    public async Task EntryOfTheGate_FollowsAnOwnershipCheck_ThatEndsTheSessionIfItFails()
    {
        await using var h = await OpenWithChainsAsync("local");
        var held = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        var pass = await held.EnteredAsync();

        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        Should.Throw<OperationCanceledException>(() => pass.EnterGate());
        (h.Owner.IsLockHeld, pass.CancellationToken.IsCancellationRequested).ShouldBe((false, true));

        // Nothing is left inside, so the next session starts, and the pass changes nothing in it.
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken).AsTask().WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        Should.Throw<OperationCanceledException>(() => pass.EnterGate());
        held.Release();
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(1);
    }
}
