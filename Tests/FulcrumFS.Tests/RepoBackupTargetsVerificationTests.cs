using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// What the check of the fixes to the workers of the backup targets found, and what came of it.
[PrefixTestClass]
public sealed class RepoBackupTargetsVerificationTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;

    public required TestContext TestContext { get; set; }

    // The gate

    // The start of a session that finds the volume gone takes the files of the targets for missing, and then fails. What it has read must not count: the next
    // one reads the same cursor of the same chain.
    [TestMethod]
    public async Task StopOfATarget_IsKeptByASessionStartThatFails_WhileTheVolumeIsGone()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var reason = new BackupTargetStoppedException("The chain is closed.");
        h.Targets.NoteStopped("local", reason);
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await FailTakeWithTheVolumeGoneAsync(h);

        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        h.CursorOnDisk("local")!.AsOf.Run.ShouldBe(1);
        (h.StatusOf("local").State, h.StatusOf("local").Failure, h.Targets.ReadGate().DestroyableThrough)
            .ShouldBe((BackupTargetState.Stopped, reason, null));
    }

    // The same for a pass that looks at the files of its target again. Taken for missing, they would have the next run make a new base beside the chain.
    [TestMethod]
    public async Task PassThatReadsTheFilesOfItsTargetWhileTheVolumeIsGone_EndsTheSession_AndSaysNothingOfTheTarget()
    {
        await using var h = await OpenWithChainsAsync("local");
        var cursorFile = h.Repo.Layout.Backup.GetCursorFile("local");
        byte[] content = await File.ReadAllBytesAsync(cursorFile.PathExport, TestContext.CancellationToken);
        await h.Owner.DisposeAsync();
        await File.WriteAllTextAsync(cursorFile.PathExport, "version=1\n", TestContext.CancellationToken);
        await h.OpenOwnerAsync();
        cursorFile.Delete();

        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        h.CompleteRun(2);
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.IsLockHeld);

        await File.WriteAllBytesAsync(cursorFile.PathExport, content, TestContext.CancellationToken);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        (h.StateOf("local"), h.Targets.ReadGate().DestroyableThrough).ShouldBe(((BackupTargetState.Stopped, 1), null));
    }

    // The slot of the target no longer has the pass.
    [TestMethod]
    [DataRow("session")]
    [DataRow("policy")]
    public async Task EntryThatAPassHasLeftOpen_IsWaitedForAfterThePassHasEnded(string what)
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        BackupGateEntry? entry = null;

        h.Work.Script("local", async pass =>
        {
            await ScriptedBackupTargetWork.SucceedAsync(pass);
            entry = pass.EnterGate();
        });

        h.CompleteRun(2);
        await h.SettleAsync(2, "local", "offsite");
        Task wait;

        if (what is "policy")
        {
            wait = h.ChangeTargetsAsync("offsite");
        }
        else
        {
            RepoOwnerTestHarness.FailHealthCheck(h.Owner);
            wait = h.Targets.WaitUntilGateIsEmptyAsync(TestContext.CancellationToken);
        }

        // Neither goes on by itself: each has looked at the gate before it returned.
        wait.IsCompleted.ShouldBeFalse();
        entry!.Dispose();
        await wait.WaitAsync(_timeout, TestContext.CancellationToken);
    }

    // The entry of the gate is refused to it (see RepoBackupTargetsReviewTests), and nothing was cut short.
    [TestMethod]
    public async Task PassThatHasEnded_HasItsTokenNotCancelled()
    {
        await using var h = await OpenWithChainsAsync("local");
        var pass = h.Work.PassesOf("local").ShouldHaveSingleItem();

        Should.Throw<OperationCanceledException>(() => pass.EnterGate().Dispose());
        pass.CancellationToken.IsCancellationRequested.ShouldBeFalse();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        pass.CancellationToken.IsCancellationRequested.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow("same chain", true)]
    [DataRow("another chain", false)]
    public async Task StopThatACancelledPassFinds_IsKept_UnlessTheTargetHasAnotherChainByThen(string what, bool isKept)
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        var hanging = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await hanging.EnteredAsync();
        await h.SettleAsync(2, "offsite");
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        if (what is "another chain")
            WriteCursor(h.Repo, "local", Guid.NewGuid(), 2);

        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        var next = h.Work.HoldNext("local");
        h.CompleteRun(3);
        hanging.Fail(new BackupTargetStoppedException("The chain is closed."));

        // The next pass begins once the cancelled one has returned, and ends the stop when it completes.
        await next.EnteredAsync();
        var gate = h.Targets.ReadGate();
        (gate.Targets[0].Target.Id, gate.Targets[0].IsStopped, gate.DestroyableThrough is null).ShouldBe(("local", isKept, isKept));
        next.Release();
        await h.SettleAsync(3, "local", "offsite");
        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(3));
    }

    [TestMethod]
    public async Task SessionStart_WaitsForAnEntryOfAPassThatHasEnded()
    {
        await using var h = await OpenWithChainsAsync("local");
        BackupGateEntry? entry = null;

        h.Work.Script("local", async pass =>
        {
            await ScriptedBackupTargetWork.SucceedAsync(pass);
            entry = pass.EnterGate();
        });

        h.CompleteRun(2);
        await h.SettleAsync(2, "local");
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);

        var start = h.Owner.EnsureLockAsync(TestContext.CancellationToken).AsTask();
        await Task.WhenAny(start, Task.Delay(500, TestContext.CancellationToken));
        bool hasWaited = !start.IsCompleted;
        entry!.Dispose();
        await start.WaitAsync(_timeout, TestContext.CancellationToken);
        hasWaited.ShouldBeTrue();
    }

    // A history of runs, sessions, stops, targets that come and go, cursors that cannot be read, and passes that succeed, fail, stop and hang. Whenever nothing
    // but what hangs is under way, the gate says no more than what the cursor on disk of every target says, and nothing while a stop stands.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task Gate_NeverSaysMoreThanEveryTargetHas_InAnyHistory(int seed)
    {
        int steps = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_GATE_HISTORY_STEPS"), out int given) ? given : 60;
        var random = new Random(seed);
        var sync = new Lock();
        var stopped = new HashSet<string>();
        var stopsDuring = new Dictionary<string, HashSet<BackupTargetPass>>();
        var running = new HashSet<BackupTargetPass>();
        var hanging = new List<(BackupTargetPass Pass, TaskCompletionSource Release)>();
        string[] names = ["local", "offsite", "third"];
        string[] targets = ["local", "offsite"];
        int run = 1;
        int opened = 0;
        string last = string.Empty;

        await using var h = await OpenWithChainsAsync(targets);

        foreach (string name in names)
            h.Work.Script(name, PassAsync);

        for (int step = 0; step < steps; step++)
        {
            await StepAsync(random.Next(10));
            await RepoOwnerTestHarness.WaitUntilAsync(IsQuiet);
            await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

            lock (sync)
            {
                if (h.Targets.ReadGate().DestroyableThrough is not { } through)
                    continue;

                opened++;
                string where = $"seed {seed}, step {step} ({last})";
                stopped.Overlaps(targets).ShouldBeFalse(where);

                foreach (string target in targets)
                {
                    var asOf = h.CursorOnDisk(target).ShouldNotBeNull(where).AsOf;
                    asOf.Run.ShouldBeGreaterThanOrEqualTo(through.Run, where);
                }
            }
        }

        // The history has to be one in which the gate has something to say.
        opened.ShouldBeGreaterThan(steps / 20);

        foreach (var (_, release) in hanging)
            release.TrySetResult();

        async Task StepAsync(int kind)
        {
            switch (kind)
            {
                case 0 or 1 or 2 or 3:
                    last = "run";
                    var bases = await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken);
                    h.CompleteRun(++run, [.. bases.Select(b => b.TargetId)]);
                    break;

                case 4:
                    last = "stop";
                    string name = targets[random.Next(targets.Length)];

                    lock (sync)
                    {
                        stopped.Add(name);
                        stopsDuring[name] = [.. running.Where(p => p.TargetId == name)];
                        h.Targets.NoteStopped(name, new BackupTargetStoppedException("The chain is not that of the cursor."));
                    }

                    break;

                case 5:
                    last = "session";
                    RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                    break;

                case 6:
                    last = "session with a cursor that is denied";
                    RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                    var file = h.Repo.Layout.Backup.GetCursorFile(targets[random.Next(targets.Length)]);

                    if (!file.Exists || !OperatingSystem.IsWindows())
                        break;

                    using (new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
                        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

                    break;

                case 7:
                    last = "policy";
                    string[] changed = targets.Contains("third") ? ["local", "offsite"] : names;

                    if (random.Next(3) is 0)
                        changed = ["offsite"];

                    string[] gone = [.. targets.Except(changed)];

                    // The policy first, as the removal of a target is to do it: a session start reads it from disk.
                    BackupKeyFile.Write(h.Repo.Layout.Backup.PolicyFile, new BackupPolicyFile(NewPolicy(changed)).GetContent());
                    await h.ChangeTargetsAsync(changed);
                    targets = changed;

                    foreach (string target in gone)
                    {
                        h.Repo.Layout.Backup.GetCursorFile(target).Delete();
                        h.Repo.Layout.Backup.GetBaseFile(target).Delete();

                        lock (sync)
                            stopped.Remove(target);
                    }

                    break;

                default:
                    last = "release";
                    TaskCompletionSource? release = null;

                    lock (sync)
                    {
                        if (hanging.Count > 0)
                        {
                            release = hanging[0].Release;
                            hanging.RemoveAt(0);
                        }
                    }

                    release?.TrySetResult();
                    break;
            }
        }

        async Task PassAsync(BackupTargetPass pass)
        {
            TaskCompletionSource? release = null;
            int outcome;

            lock (sync)
            {
                running.Add(pass);
                outcome = random.Next(8);

                if (outcome is 0)
                    hanging.Add((pass, release = new(TaskCreationOptions.RunContinuationsAsynchronously)));
            }

            try
            {
                if (release is not null)
                    await release.Task;

                if (outcome is 1)
                    throw new IOException("The target cannot be reached.");

                if (outcome is 2)
                {
                    lock (sync)
                    {
                        if (!pass.CancellationToken.IsCancellationRequested)
                        {
                            stopped.Add(pass.TargetId);
                            stopsDuring[pass.TargetId] = [];
                        }
                    }

                    throw new BackupTargetStoppedException("The chain is closed.");
                }

                await ScriptedBackupTargetWork.SucceedAsync(pass);

                lock (sync)
                {
                    if (!pass.CancellationToken.IsCancellationRequested && !(stopsDuring.GetValueOrDefault(pass.TargetId)?.Contains(pass) ?? false))
                        stopped.Remove(pass.TargetId);
                }
            }
            finally
            {
                lock (sync)
                    running.Remove(pass);
            }
        }

        bool IsQuiet()
        {
            var working = h.Targets.GetStatuses().Where(s => s.State is BackupTargetState.ApplyRunning or BackupTargetState.BaseRunning).Select(s => s.TargetId);

            lock (sync)
                return working.All(t => hanging.Exists(p => p.Pass.TargetId == t)) && running.All(p => hanging.Exists(l => l.Pass == p));
        }
    }

    // The status

    // No later run asks a target whose question hangs, whatever an earlier one failed with.
    [TestMethod]
    public async Task TargetWhoseCancelledQuestionHangs_SaysSo_ThoughAnEarlierOneFailed()
    {
        await using var h = await OpenAsync("local");
        h.Work.HighestRun = (_, _) => throw new IOException("The target cannot be reached.");
        await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken);
        h.StateOf("local").State.ShouldBe(BackupTargetState.Failed);

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Work.HighestRun = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        };

        var question = h.Targets.AskHighestRunsAsync(TestContext.CancellationToken);
        await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await question.WaitAsync(_timeout, TestContext.CancellationToken);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

        // No later run asks the target again.
        (await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken)).ShouldBeEmpty();
        h.CompleteRun(1);
        var failure = h.StatusOf("local").Failure.ShouldNotBeNull();
        answer.SetResult(0);
        failure.Message.ShouldContain("has not returned");
    }

    // The two were cancelled at different times, and the wait is over when the later one has had its time as well.
    [TestMethod]
    public async Task WaitForTwoTargetsWhoseCancelledPassesHang_ReturnsOnceBothHaveHadTheAccessWait()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        await h.Owner.DisposeAsync();
        await h.OpenOwnerAsync(hasManualTimers: true);
        var first = h.Work.HoldNext("local", ignoresCancellation: true);
        h.CompleteRun(2);
        await first.EnteredAsync();
        await h.SettleAsync(2, "offsite");
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

        h.Repo.Time.Advance(_timeout / 3);
        var second = h.Work.HoldNext("offsite", ignoresCancellation: true);
        h.CompleteRun(3);
        await second.EnteredAsync();
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
        h.CompleteRun(4);

        int timers = h.Repo.Time.ManualTimersSet;
        var wait = h.WaitAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Repo.Time.ManualTimersSet > timers);

        // The first has had its time. The wait looks again, and goes on for the second with a timer of its own.
        h.Repo.Time.Advance(_timeout * 2 / 3);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Repo.Time.ManualTimersSet > timers);
        wait.IsCompleted.ShouldBeFalse();

        h.Repo.Time.Advance(_timeout / 3);
        (await wait).ShouldAllBe(s => s.State == BackupTargetState.Behind && s.Failure != null);
        first.Release();
        second.Release();
    }

    // Chains that are to be closed

    [TestMethod]
    public async Task ChainThatCannotBeClosed_CostsTheTargetsOfThePolicyNothing_AndSaysWhy()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        int requests = h.Provider.Requests.Count;
        h.Targets.CloseAtNextRun([new("unknown", Guid.NewGuid())]);
        h.Targets.GetChainsToClose().ShouldHaveSingleItem().Failure.ShouldBeNull();

        // Runs that have nothing to report.
        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            h.Targets.IsWorkDue.ShouldBeTrue();
            h.CompleteRun(1);
            return h.Provider.Requests.Count >= requests + 5;
        });

        h.Work.Passes.Count.ShouldBe(2);
        h.Provider.RequestedIds.Skip(requests).Distinct().ShouldBe(["unknown"]);
        h.Targets.GetChainsToClose().ShouldHaveSingleItem().Failure!.Message.ShouldContain("'unknown'");

        // One that has something to report brings it to the targets all the same.
        h.CompleteRun(2);
        await h.SettleAsync(2, "local", "offsite");
        h.Work.Passes.Count.ShouldBe(4);
    }

    [TestMethod]
    public async Task RunThatReportsNothing_StartsAPassOnlyForTheTargetThatNeedsOne()
    {
        await using var h = await OpenWithChainsAsync("local", "offsite");
        h.Work.Script("local", _ => throw new IOException("The target cannot be reached."));
        h.CompleteRun(2);
        await h.WaitForStateAsync("local", BackupTargetState.Failed);
        await h.SettleAsync(2, "offsite");

        h.Work.Script("local", null);
        h.CompleteRun(2);
        await h.SettleAsync(2, "local");
        (h.Work.RunsOf("local").Count, h.Work.RunsOf("offsite").Count).ShouldBe((3, 2));
    }

    [TestMethod]
    public async Task ChainThatWasToBeClosed_KeepsTheLastFailure_InTheStatusOfItsTarget()
    {
        await using var h = await OpenAsync("local");
        var failure = new IOException("Something else holds the lease.");
        h.Targets.CloseAtNextRun([new("local", Guid.NewGuid())]);
        h.Work.Closing = (_, _) => throw failure;

        h.CompleteRun(1);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").ChainsToClose[0].Failure is not null);
        h.StatusOf("local").ChainsToClose.ShouldHaveSingleItem().Failure.ShouldBe(failure);
    }

    // The base file of a chain that never got to a cursor.
    [TestMethod]
    public async Task LeftoverBaseOfAnotherContentKindThatCouldNotBeDeleted_HasItsChainClosed()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        await using var h = await OpenAsync("local");
        await h.Owner.DisposeAsync();
        var chain = Guid.NewGuid();
        var baseFile = h.Repo.Layout.Backup.GetBaseFile("local");
        BackupKeyFile.Write(baseFile, new BackupBaseFile(chain, BackupTargetContent.DeletedFilesOnly, ChangeSet(1)).GetContent());

        using (new FileStream(baseFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.Read))
            await h.OpenOwnerAsync();

        h.Targets.GetChainsToClose().ShouldBeEmpty();
        h.CompleteRun(2, "local");
        await h.SettleAsync(2, "local");
        h.Targets.GetChainsToClose().ShouldHaveSingleItem().ChainId.ShouldBe(chain);
    }

    // Another instance has taken the repository, given the target the other content kind, and started a chain for that: it is no leftover.
    [TestMethod]
    public async Task FilesOfAnotherOwner_AreNotTakenForLeftovers()
    {
        await using var h = await OpenAsync("local");
        var cursor = new BackupCursorFile(Guid.NewGuid(), BackupTargetContent.DeletedFilesOnly, ChangeSet(1));
        BackupKeyFile.Write(h.Repo.Layout.Backup.GetCursorFile("local"), cursor.GetContent());

        RepoOwnerTestHarness.FailNextProbe(h.Owner);
        h.CompleteRun(2, "local");
        await RepoOwnerTestHarness.WaitUntilAsync(() => !h.Owner.IsLockHeld);
        (h.Targets.GetChainsToClose().Count, h.Work.Passes.Count).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task SessionStartThatIsCutShortWhileItRemovesLeftovers_KeepsTheChainsOfThoseItHasRemoved()
    {
        await using var h = await OpenAsync("local");
        var chain = Guid.NewGuid();
        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        WriteCursor(h.Repo, "offsite", chain, 1);
        WriteCursor(h.Repo, "third", Guid.NewGuid(), 1);
        int read = 0;

        h.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TargetFileReading && ++read is 2)
                throw new InvalidOperationException("The start was cut short.");
        };

        await Should.ThrowAsync<InvalidOperationException>(() => h.Owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken));
        h.Owner.StepHook = null;
        TargetFiles(h.Repo.Layout).ShouldBe(["third"]);
        h.Targets.GetChainsToClose().ShouldHaveSingleItem().ChainId.ShouldBe(chain);
    }

    // The provider

    [TestMethod]
    [DataRow("dispose", false)]
    [DataRow("dispose", true)]
    [DataRow("token", false)]
    [DataRow("token", true)]
    public async Task PolicyChange_WhoseProviderIgnoresItsToken_ReturnsWhenItIsCancelled(string what, bool blocks)
    {
        await using var h = await OpenAsync("local");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        h.Provider.Inside = (_, _) =>
        {
            asked.TrySetResult();

            if (blocks)
                never.Task.Wait(_timeout, CancellationToken.None);

            return never.Task;
        };

        var policy = h.Owner.BackupPolicy;
        var change = h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, cancellation.Token);
        await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);

        try
        {
            if (what is "dispose")
            {
                await h.Owner.DisposeAsync();
                await Should.ThrowAsync<ObjectDisposedException>(() => change.WaitAsync(_timeout / 3));
            }
            else
            {
                await cancellation.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => change.WaitAsync(_timeout / 3));
                h.Owner.BackupPolicy.ShouldBe(policy);
            }
        }
        finally
        {
            never.SetResult();
        }
    }

    // The cancellation of what the host is given

    [TestMethod]
    [DataRow("first")]
    [DataRow("second")]
    [DataRow("both")]
    [DataRow("before")]
    [DataRow("itself")]
    public async Task HostCancellation_RunsACallbackOnce_OnAnotherThread_AndWaitsForItNowhere(string what)
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        if (what is "before")
            await first.CancelAsync();

        var cancellation = new HostCancellation(first.Token, second.Token);
        cancellation.Token.IsCancellationRequested.ShouldBe(what is "before");

        // The one that comes after it runs all the same.
        cancellation.Token.Register(() => Interlocked.Increment(ref calls));

        if (what is not "before")
        {
            cancellation.Token.Register(() =>
            {
                entered.SetResult(Environment.CurrentManagedThreadId);
                unblock.Wait(_timeout);
                throw new InvalidOperationException("Of the host.");
            });
        }

        // On one thread, so that a callback that ran inside any of these calls would block it.
        await Task.Run(
            () =>
            {
                if (what is "first" or "both")
                    first.Cancel();

                if (what is "second" or "both")
                    second.Cancel();

                if (what is "itself" or "both")
                    cancellation.Cancel();

                cancellation.Token.IsCancellationRequested.ShouldBeTrue();
                cancellation.Dispose();
                unblock.IsSet.ShouldBeFalse();
            },
            TestContext.CancellationToken).WaitAsync(_timeout / 3, TestContext.CancellationToken);

        if (what is not "before")
            await entered.Task.WaitAsync(_timeout, TestContext.CancellationToken);

        unblock.Set();
        await RepoOwnerTestHarness.WaitUntilAsync(() => Volatile.Read(ref calls) > 0);
        cancellation.Cancel();
        calls.ShouldBe(1);
    }

    // A take that has written its session ID and finds nothing in the directory of the targets, as on a volume that goes away at that moment, and then fails its
    // ownership check. The volume is back after that.
    private async Task FailTakeWithTheVolumeGoneAsync(BackupTargetWorkTestHarness h)
    {
        string[] files = Directory.GetFiles(h.Repo.Layout.Backup.TargetsDirectory.PathExport);
        bool isWritten = false;
        bool isGone = false;

        h.Owner.StepHook = step =>
        {
            switch (step)
            {
                case RepoOwnerStep.SessionIdWritten:
                    isWritten = true;
                    break;

                case RepoOwnerStep.PolicyFileReading when isWritten && !isGone:
                    isGone = true;

                    foreach (string file in files)
                        File.Move(file, GetPathAway(file));

                    break;

                case RepoOwnerStep.Probing when isGone:
                    throw new IOException("The volume has gone.");
            }
        };

        await Should.ThrowAsync<IOException>(() => h.Owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken));
        h.Owner.StepHook = null;
        isGone.ShouldBeTrue();

        foreach (string file in files)
            File.Move(GetPathAway(file), file);

        string GetPathAway(string file) => Path.Combine(h.Repo.Root.PathExport, Path.GetFileName(file));
    }
}
