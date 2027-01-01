using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;
using static FulcrumFS.PolicyCallTestSupport;

namespace FulcrumFS;

// The review of the detach that files every group in the retained directory.
[PrefixTestClass]
public sealed class DetachByListingReviewTests
{
    private static readonly TimeSpan _delay = TimeSpan.FromDays(7);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // A file that is in use, and of which something else has put a copy into the retained directory, is left alone only if the look at the files directory can be made.
    // Exists answers "no" as well where it could not look (see the remarks of RepoDeletions), so a shard that is denied for a moment would have the copy filed, and the
    // file in use would go with it once it can be reached again. The detach fails there.
    [TestMethod]
    public async Task Detach_ThatCannotLookIntoTheFilesDirectory_DoesNotFileAGroupThatMayBeInUse()
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local");
        var inUse = s.Repo.CreateExistingFile();
        var group = s.Layout.GetGroupDirectory(inUse);
        var copy = s.Layout.GetRetainedGroupDirectory(inUse);
        copy.Create();
        File.WriteAllText(copy.CombineFile("$main.txt", PathOptions.None).PathExport, "a copy");

        using (JournalTestSupport.DenyAccess(group.ParentDirectory!))
        {
            try
            {
                await s.Owner.RemoveBackupPolicyAsync(Token);
            }
            catch (IOException)
            {
                // To fail is as good: nothing is filed then.
            }
        }

        await s.CallAsync();
        s.Repo.Time.Advance(_delay + TimeSpan.FromHours(1));
        await s.CallAsync();
        group.Exists.ShouldBeTrue("the file is in use, and is gone");
    }

    // The reclaim destroys what the targets have at the very moment at which the policy is removed, and the detach is interrupted or not, restarted or not. Whoever gets to
    // a group first, it goes, and no other does.
    [TestMethod]
    public async Task Detach_WhileAReclaimIsAtWork_LosesNoDeletion()
    {
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_DETACH_ROUNDS"), out int given) ? given : 20;
        int seed = Environment.TickCount & 0xFFFFFF;
        int reclaimed = 0, filed = 0;
        RepoOwnerStep[] steps =
        [
            RepoOwnerStep.DetachBegun, RepoOwnerStep.DetachCut, RepoOwnerStep.DetachWaitingFileMoved, RepoOwnerStep.DetachCarryMoved, RepoOwnerStep.DetachSequenceFileReady,
            RepoOwnerStep.DetachChangeSetsRemoved, RepoOwnerStep.DetachBackupRemoved,
        ];

        for (int round = 0; round < rounds; round++)
        {
            var random = new Random(seed + round);
            await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local", "offsite");
            var kept = s.Repo.CreateExistingFile();
            var deleted = new List<Guid>();

            for (int i = 0; i < 12; i++)
                deleted.Add(s.Repo.CreateExistingFile());

            await s.Run.CommittedAsync(0, [.. deleted]);
            int moved = 0;
            int until = random.Next(12);
            var isAtWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            s.Owner.BackupTargets.ReclaimHook = (step, _) =>
            {
                if (step is BackupReclaimStep.GroupMoved && Interlocked.Increment(ref moved) > until)
                    isAtWork.TrySetResult();
            };

            s.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
            await s.CallAsync();
            await isAtWork.Task.WaitAsync(RepoOwnerTestHarness.Timeout, Token);

            if (random.Next(2) is 0)
            {
                InterruptAt(s.Owner, steps[random.Next(steps.Length)]);
                await Should.ThrowAsync<InterruptedException>(() => s.Owner.RemoveBackupPolicyAsync(Token));
                s.Owner.StepHook = null;

                // What is deleted while the detach is not finished is for the run after it.
                deleted.Add(s.Repo.CreateExistingFile());
                await s.Run.CommittedAsync(deletes: deleted[^1]);

                if (random.Next(2) is 0)
                {
                    await s.Owner.DisposeAsync();
                    s.OpenOwner();
                    await s.Owner.EnsureLockAsync(Token);
                }
            }
            else
            {
                await s.Owner.RemoveBackupPolicyAsync(Token);
            }

            await s.CallAsync();
            reclaimed += moved;
            filed += s.Run.WaitingDeletions().Distinct().Count();
            s.Repo.Time.Advance(_delay + TimeSpan.FromHours(1));
            await s.CallAsync();
            deleted.Select(s.Run.WhereIs).ShouldAllBe(w => w == "gone", $"seed {seed + round}");
            s.Run.WhereIs(kept).ShouldBe("files");
            Directory.EnumerateFiles(s.Layout.RetainedDirectory.PathExport, "*", SearchOption.AllDirectories).ShouldBeEmpty($"seed {seed + round}");
        }

        reclaimed.ShouldBeGreaterThan(rounds);
        filed.ShouldBeGreaterThan(rounds);
    }

    // What has been filed waits for the removal rule. Under a policy that is attached before that, it goes through the gate again: nothing is destroyed until the base is complete.
    [TestMethod]
    public async Task Group_ThatADetachHasFiled_IsHeldByTheGateOfTheNextPolicy()
    {
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.After(_delay), "local");
        var file = s.Repo.CreateExistingFile();
        await s.Run.CommittedAsync(deletes: file);
        (await s.CallAsync()).SealedRun.ShouldBe(2);
        await s.SettleAsync();
        await s.Owner.RemoveBackupPolicyAsync(Token);
        await s.Owner.SetBackupPolicyAsync(NewPolicy("offsite"), BackupPolicyChanges.None, Token);
        s.Work.ChainCheck = (_, _, _) => Task.CompletedTask;
        var held = s.Work.HoldNext("offsite");
        (await s.CallAsync()).SealedRun.ShouldBe(3);
        await held.EnteredAsync();
        s.Repo.Time.Advance(_delay * 2);
        await s.CallAsync();
        s.Run.WhereIs(file).ShouldBe("retained");
        new SealedChangeSets(s.Layout).Last.ShouldContain(l => l.Kind == ChangeSetLineKind.Deleted && l.FileGuid == file);

        held.Release();
        await RepoOwnerTestHarness.WaitUntilAsync(() => s.Run.WhereIs(file) is "gone");
    }

    // The author named this one as not tested.
    [TestMethod]
    public async Task Detach_WithASequenceFileThatCannotBeRead_SaysSo_AndTheNumbersGoOnOnceItCan()
    {
        RepoOwnerTestHarness.RequireWindows("An open file is denied");
        await using var s = await ReviewScene.CreateAsync(DeletedFileRemoval.Manual, TimeSpan.FromSeconds(1), "local");
        await s.Run.CommittedAsync(deletes: s.Repo.CreateExistingFile());
        (await s.CallAsync()).SealedRun.ShouldBe(2);
        await s.SettleAsync();
        var file = s.Layout.Backup.SequenceFile;

        using (new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            string message = (await Should.ThrowAsync<IOException>(() => s.Owner.RemoveBackupPolicyAsync(Token))).Message;
            message.ShouldContain($"the file '{file.PathDisplay}'");
            message.ShouldContain("cannot be read");
        }

        await s.CallAsync();
        s.Owner.IsDetaching.ShouldBeFalse();
        await s.Owner.SetBackupPolicyAsync(NewPolicy("local"), BackupPolicyChanges.None, Token);
        (await s.CallAsync()).SealedRun.ShouldBe(3);
    }
}
