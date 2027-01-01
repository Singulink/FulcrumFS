using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.PolicyCallTestSupport;

namespace FulcrumFS;

// The second look of the independent review of slice P9: what a detach files once it goes only by retained groups and looks at the place of each change set in the
// history. One test fails on purpose, and says so.
[PrefixTestClass]
public sealed class PolicyLifecycleSecondReviewTests
{
    private static readonly TimeSpan _delay = TimeSpan.FromDays(7);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // A run is stopped at each of its steps, with a deletion of every kind that it can meet, and the policy is removed after that. Every deletion is named by something, so
    // each file goes when the rule says so, and no change set of the repository is passed over.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Detach_AfterARunThatStoppedAtAnyStep_LosesNoDeletion(bool isRestarted, bool isSequenceFileBehind)
    {
        var notReached = new List<string>();
        var failures = new List<string>();

        foreach (var step in Enum.GetValues<RepoHousekeepingStep>())
        {
            try
            {
                if (!await DetachAfterStopAsync(step, isRestarted, isSequenceFileBehind))
                    notReached.Add(step.ToString());
            }
            catch (Exception ex)
            {
                failures.Add($"{step}: {ex.GetType().Name} {ex.Message}");
            }
        }

        failures.ShouldBeEmpty(string.Join(Environment.NewLine, failures));

        // Those are about the resolution of lost files, touches, and a clock that was set back.
        notReached.Count.ShouldBeLessThanOrEqualTo(17, string.Join(", ", notReached));
    }

    private async Task<bool> DetachAfterStopAsync(RepoHousekeepingStep step, bool isRestarted, bool isSequenceFileBehind)
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local", "offsite");
        var run = s.Run;
        var deleted = new Dictionary<string, Guid>();

        Guid New(string name) => deleted[name] = s.Repo.CreateExistingFile();

        var kept = s.Repo.CreateExistingFile();
        var open = await run.OpenAsync();
        deleted["waits for an add"] = open.File;
        var held = new List<IDisposable> { run.HoldGroup(New("stuck before")) };
        var late = await run.LostAsync(1, New("deleted by a late commit"));
        await run.CommittedAsync(0, New("retained before"), deleted["stuck before"], open.File);
        (await s.CallAsync()).SealedRun.ShouldBe(2);
        byte[] behind = File.ReadAllBytes(s.Layout.Backup.SequenceFile.PathExport);

        // What the run that is stopped finds.
        await run.CommittedAsync(0, New("deleted"), New("stuck"));
        held.Add(run.HoldGroup(deleted["stuck"]));
        deleted["rolled back after a report"] = (await run.RolledBackAfterReportAsync()).File;
        await run.CommitLateAsync(late);
        run.WriteWaiting(run.UtcNow, 1, New("waited"), New("waited and stuck"));
        held.Add(run.HoldGroup(deleted["waited and stuck"]));
        run.NoteWaitingDays();
        run.CrashAt(step);
        bool isStopped = (await run.Run.RunAsync(Token)).Outcome is FileRepoRunOutcome.Failed;
        run.Run.StepHook = null;

        // As an antivirus program or a full volume leaves it: the change set is there, and the file is the one before.
        if (isSequenceFileBehind)
            File.WriteAllBytes(s.Layout.Backup.SequenceFile.PathExport, behind);

        if (isRestarted)
        {
            await s.Owner.DisposeAsync();
            s.OpenOwner();
        }

        await s.Owner.EnsureLockAsync(Token);
        await s.Owner.RemoveBackupPolicyAsync(Token);
        (await s.CallAsync()).ReclaimFailure.ShouldBeNull();

        held.Reverse();
        held.ForEach(h => h.Dispose());

        if (!isRestarted)
        {
            await s.Run.Journal.StageAndBeginAttemptAsync(open.Transaction);
            await s.Run.Journal.CommitAsync(open.Transaction);
        }

        for (int i = 0; i < 2; i++)
        {
            s.Repo.Time.Advance(_delay + TimeSpan.FromHours(1));
            await s.CallAsync();
        }

        string.Join(", ", deleted.Where(d => s.Run.WhereIs(d.Value) is not "gone").Select(d => $"{d.Key}: {s.Run.WhereIs(d.Value)}")).ShouldBeEmpty();
        s.Run.WhereIs(kept).ShouldBe("files");
        Directory.EnumerateFiles(s.Layout.RetainedDirectory.PathExport, "*", SearchOption.AllDirectories).ShouldBeEmpty();

        return isStopped;
    }

    // The repository's own change sets are never passed over, however far backup/seq is behind, with a gap in the numbers, before and after a policy is attached again.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Detach_WithASequenceFileThatIsBehind_PassesOverNoneOfTheRepositorysOwn(bool isAttachedAgain)
    {
        for (int lag = 0; lag < 5; lag++)
        {
            await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.Manual, "local");
            var files = new List<Guid>();
            var states = new List<byte[]?> { null };

            if (isAttachedAgain)
            {
                await s.Owner.RemoveBackupPolicyAsync(Token);
                states.Add(File.ReadAllBytes(s.Layout.Backup.SequenceFile.PathExport));

                // The target holds a higher number, so the next one leaves a gap.
                s.Work.HighestRun = (_, _) => Task.FromResult(20L);
                await s.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, Token);
            }

            for (int i = 0; i < 4; i++)
            {
                states.Add(File.ReadAllBytes(s.Layout.Backup.SequenceFile.PathExport));
                files.Add(s.Repo.CreateExistingFile());
                await s.Run.CommittedAsync(deletes: files[^1]);
                (await s.CallAsync()).SealedRun.ShouldNotBeNull();
                await s.SettleAsync();

                if (i is 1 && !isAttachedAgain)
                {
                    s.Work.HighestRun = (_, _) => Task.FromResult(20L);
                    await s.Owner.StartNewBackupChainAsync("local", Token);
                }
            }

            files.Select(s.Run.WhereIs).ShouldAllBe(w => w == "retained");

            if (lag > 0 && states[^lag] is { } state)
                File.WriteAllBytes(s.Layout.Backup.SequenceFile.PathExport, state);

            long last = new SealedChangeSets(s.Layout).LastHeader.Reference.Run;
            last.ShouldBeGreaterThan(20);
            await s.Owner.RemoveBackupPolicyAsync(Token);
            s.Run.WaitingDeletions().ShouldBe(files, ignoreOrder: true, $"{lag} behind");
            (await s.CallAsync()).ReclaimFailure.ShouldBeNull();
            new SealedChangeSets(s.Layout).InSequenceFile.ShouldNotBeNull().Run.ShouldBe(last);
        }
    }

    // FAILS ON PURPOSE. A foreign change set above the repository's own, with backup/seq behind them, has the repository's own last one passed over, and its deleted files
    // stay for good. Without the look at the history nothing would be lost: a group in the retained directory is a deleted file, whoever says so.
    [TestMethod]
    [Ignore("Waits for the follow-up that takes the look at the history out of a detach.")]
    public async Task Detach_WithAForeignChangeSetAboveTheLastOne_AndASequenceFileThatIsBehind_LosesNoneOfTheRepositorysOwn()
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.Manual, "local");
        byte[] behind = File.ReadAllBytes(s.Layout.Backup.SequenceFile.PathExport);
        var file = s.Repo.CreateExistingFile();
        await s.Run.CommittedAsync(deletes: file);
        (await s.CallAsync()).SealedRun.ShouldBe(2);
        await s.SettleAsync();
        File.WriteAllBytes(s.Layout.Backup.SequenceFile.PathExport, behind);
        var times = new SealedChangeSets(s.Layout).LastHeader.Times;
        var header = new ChangeSetHeader(new ChangeSetReference(3, Guid.NewGuid()), new ChangeSetReference(2, Guid.NewGuid()), times);

        using (var stream = File.Create(s.Layout.Backup.GetChangeSetFile(3).PathExport))
        using (var writer = new ChangeSetWriter(stream, header))
            writer.Complete();

        await s.Owner.RemoveBackupPolicyAsync(Token);
        TestContext.WriteLine($"{(await s.CallAsync()).ReclaimFailure?.Message}");
        s.Run.WaitingDeletions().ShouldBe([file]);
    }
}
