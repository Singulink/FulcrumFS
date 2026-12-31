using System.Runtime.CompilerServices;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.BackupTargetWorkTestHarness;

namespace FulcrumFS;

// What the second check of the workers of the backup targets looked at: that the gate says no more than the targets have, also with another instance and a volume
// that goes away in between, that every target gets the pass that it needs, and what comes of a provider that a call has stopped waiting for.
[PrefixTestClass]
public sealed class RepoBackupTargetsSecondVerificationTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;

    public required TestContext TestContext { get; set; }

    // Whenever nothing but what hangs is under way, the gate says no more than the cursors on disk and nothing while a stop stands, and a target that lacks
    // something makes work due. At the end, runs that report nothing and are made only where work is due bring every target that has a chain to the last run.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task History_WithAnotherInstanceAndAVolumeThatGoesAway_IsSafe_AndLeavesNoTargetWithoutItsPass(int seed)
    {
        int steps = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_GATE_HISTORY_STEPS"), out int given) ? given : 60;
        var random = new Random(seed);
        var sync = new Lock();
        var stopped = new HashSet<string>();
        var stopsDuring = new Dictionary<string, HashSet<BackupTargetPass>>();
        var running = new HashSet<BackupTargetPass>();
        var hanging = new List<(BackupTargetPass Pass, TaskCompletionSource Release)>();
        string[] targets = ["local", "offsite"];
        int run = 1;
        int opened = 0;
        bool isCalm = false;
        string last = string.Empty;

        await using var h = await OpenWithChainsAsync(targets);

        foreach (string target in targets)
            h.Work.Script(target, PassAsync);

        for (int step = 0; step < steps; step++)
        {
            await StepAsync(random.Next(12));
            await RepoOwnerTestHarness.WaitUntilAsync(IsQuiet);
            await h.Owner.EnsureLockAsync(TestContext.CancellationToken);
            string where = $"seed {seed}, step {step} ({last})";

            // The end of a pass that hung and has returned is noted a moment after its work has ended, and only adds to what is due.
            foreach (var status in h.Targets.GetStatuses())
            {
                if (status.AppliedThroughRun is { } applied && (applied < run || status.State is BackupTargetState.Stopped or BackupTargetState.Failed))
                    h.Targets.IsWorkDue.ShouldBeTrue(where);
            }

            lock (sync)
            {
                if (h.Targets.ReadGate().DestroyableThrough is not { } through)
                    continue;

                opened++;
                stopped.ShouldBeEmpty(where);

                foreach (string target in targets)
                    h.CursorOnDisk(target).ShouldNotBeNull(where).AsOf.Run.ShouldBeGreaterThanOrEqualTo(through.Run, where);
            }
        }

        opened.ShouldBeGreaterThan(steps / 20);

        lock (sync)
        {
            isCalm = true;

            foreach (var (_, release) in hanging)
                release.TrySetResult();

            hanging.Clear();
        }

        // A target without a chain gets its base from a run that asks for its number. From then on only what is due is made, and nothing is reported.
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Targets.GetStatuses().All(s => s.AppliedThroughRun is not null) || !StartBases());

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            if (h.Targets.GetStatuses().All(s => s.State is BackupTargetState.UpToDate && s.Failure is null) && !h.Targets.IsWorkDue)
                return true;

            if (h.Targets.IsWorkDue)
                h.CompleteRun(run);

            return false;
        });

        h.Targets.ReadGate().DestroyableThrough.ShouldBe(ChangeSet(run));

        bool StartBases()
        {
            var bases = h.Targets.AskHighestRunsAsync(CancellationToken.None).GetAwaiter().GetResult();

            if (bases.Count > 0)
                h.CompleteRun(++run, [.. bases.Select(b => b.TargetId)]);

            return true;
        }

        async Task StepAsync(int kind)
        {
            string name = targets[random.Next(targets.Length)];

            switch (kind)
            {
                case 0 or 1 or 2:
                    last = "run";
                    var bases = await h.Targets.AskHighestRunsAsync(TestContext.CancellationToken);
                    h.CompleteRun(++run, [.. bases.Select(b => b.TargetId)]);
                    break;

                case 3 or 4:
                    last = "run that reports nothing";

                    if (h.Targets.IsWorkDue)
                        h.CompleteRun(run);

                    break;

                case 5:
                    last = "stop";

                    lock (sync)
                    {
                        stopped.Add(name);
                        stopsDuring[name] = [.. running.Where(p => p.TargetId == name)];
                        h.Targets.NoteStopped(name, new BackupTargetStoppedException("The chain is not that of the cursor."));
                    }

                    break;

                case 6:
                    last = "session";
                    RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                    break;

                case 7:
                    last = "session start while the volume is gone";
                    RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                    await FailTakeWithTheVolumeGoneAsync(h);
                    break;

                case 8:
                    last = "session with a cursor that is denied";
                    RepoOwnerTestHarness.FailHealthCheck(h.Owner);
                    var file = h.Repo.Layout.Backup.GetCursorFile(name);

                    if (!file.Exists || !OperatingSystem.IsWindows())
                        break;

                    using (new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.None))
                        await h.Owner.EnsureLockAsync(TestContext.CancellationToken);

                    break;

                case 9:
                    last = "session after another instance";
                    RepoOwnerTestHarness.FailHealthCheck(h.Owner);

                    // It has given the target a new chain, which is behind, is at its base, or has not begun.
                    h.Repo.Layout.Backup.GetCursorFile(name).Delete();
                    h.Repo.Layout.Backup.GetBaseFile(name).Delete();

                    if (random.Next(3) is var state && state is 0)
                        WriteCursor(h.Repo, name, Guid.NewGuid(), Math.Max(1, run - 1));
                    else if (state is 1)
                        WriteBase(h.Repo, name, Guid.NewGuid(), run);

                    lock (sync)
                        stopped.Remove(name);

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
                outcome = isCalm ? 7 : random.Next(8);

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

    // What the first call asked for comes too late, and is not used. The second asks for itself, beside it.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnswerOfAProvider_ThatComesAfterTheCallWasCancelled_IsNotUsed(bool isKnown)
    {
        await using var h = await OpenAsync("local");
        var policy = h.Owner.BackupPolicy;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        string added = isKnown ? "offsite" : "unknown";

        h.Provider.Inside = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        };

        var first = h.Owner.SetBackupPolicyAsync(NewPolicy("local", added), BackupPolicyChanges.None, cancellation.Token);
        await asked.Task.WaitAsync(_timeout, TestContext.CancellationToken);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => first.WaitAsync(_timeout));

        h.Provider.Inside = null;
        var next = NewPolicy("local", "third");
        await h.Owner.SetBackupPolicyAsync(next, BackupPolicyChanges.None, TestContext.CancellationToken).WaitAsync(_timeout, TestContext.CancellationToken);

        answer.SetResult();
        await Task.Delay(100, TestContext.CancellationToken);
        h.Owner.BackupPolicy.ShouldBe(next);
        next.ShouldNotBe(policy);
        h.Provider.RequestedIds.ShouldBe([added, "third"]);
        h.Targets.GetStatuses().Select(s => s.TargetId).ShouldBe(["local", "third"]);
    }

    // What the request that the call has stopped waiting for fails with, and what a callback of the host throws at a cancellation, would otherwise be reported
    // to the application by the runtime as an exception that nobody has observed.
    [TestMethod]
    [DoNotParallelize]
    [DataRow("request")]
    [DataRow("callback")]
    public async Task FailureOfTheHost_ThatNobodyWaitsFor_IsNotLeftUnobserved(string what)
    {
        await using var h = await OpenAsync("local");
        var failure = new InvalidOperationException("Too late: " + Guid.NewGuid());
        int unobserved = 0;

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.Flatten().InnerExceptions.Contains(failure))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            if (what is "request")
                await CancelAndFailAsync(h, failure);
            else
                CancelWithCallback(failure);

            for (int i = 0; i < 10 && Volatile.Read(ref unobserved) is 0; i++)
            {
                await Task.Delay(50, TestContext.CancellationToken);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        unobserved.ShouldBe(0);
    }

    // Apart, so that nothing of it is still referenced by the test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CancelAndFailAsync(BackupTargetWorkTestHarness h, Exception failure)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        h.Provider.Inside = async (_, _) =>
        {
            asked.TrySetResult();
            await goOn.Task;
            throw failure;
        };

        var change = h.Owner.SetBackupPolicyAsync(NewPolicy("local", "offsite"), BackupPolicyChanges.None, cancellation.Token);
        await asked.Task.WaitAsync(_timeout);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => change.WaitAsync(_timeout));
        h.Provider.Inside = null;
        goOn.SetResult();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CancelWithCallback(Exception failure)
    {
        using var cancellation = new HostCancellation(CancellationToken.None);
        cancellation.Token.Register(() => throw failure);
        cancellation.Cancel();
    }

    // As in RepoBackupTargetsVerificationTests: a take that finds no file of a target, and then fails its ownership check.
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
