using System.Diagnostics;
using FulcrumFS.Backup;
using FulcrumFS.Journal;

namespace FulcrumFS;

// Removal at commit (the plan's 5.4): under AtCommit and while no backup policy is attached, a commit that stands removes the groups of the files it
// deleted, from the deletions it still holds in memory, after its line is confirmed; with the commits' side of the lock between a removal at commit
// and an attach.
[PrefixTestClass]
public sealed class RepoTransactionRemovalAtCommitTests
{
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;

    // Each form of commit

    [TestMethod]
    [DataRow("delegate")]
    [DataRow("without database")]
    [DataRow("stage")]
    public async Task Commit_UnderAtCommit_RemovesTheGroupsItDeleted_InEachForm(string form)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 3);
        var added = await RepoTransactionTestHarness.AddAsync(transaction);
        var journal = transaction.Journal!;

        var result = await CommitAsync(transaction, form);

        // The result is what it is without a removal: it does not say what was removed.
        (result.Outcome, result.Error).ShouldBe((JournalCommitOutcome.Committed, null));
        deleted.ShouldAllBe(f => !h.HasGroup(f));
        h.HasGroup(added).ShouldBeTrue();
        deleted.ShouldAllBe(f => !h.Repo.Layout.GetRetainedGroupDirectory(f.Guid).Exists);

        // The lines are left for a run, as every commit leaves them, and the transaction is free for its next batch.
        h.KindsOf(journal).ShouldBe("ADDDSC");
        (transaction.Journal, transaction.EndReason).ShouldBe((null, null));
        (h.Owner.PolicyLock.IsHeldForRead, h.Owner.PolicyLock.IsHeldForWrite).ShouldBe((false, false));
    }

    [TestMethod]
    [DataRow("After")]
    [DataRow("OnceBackedUp")]
    [DataRow("Manual")]
    public async Task Commit_UnderAnyOtherRule_RemovesNothing_AndNeverWaitsForThePolicyLock(string rule)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: GetRule(rule));

        // An attach would hold the lock for longer than the usual access wait. A commit that does not remove does not go near it.
        using (await h.Owner.PolicyLock.EnterWriteGuardAsync())
        {
            foreach (string form in Forms)
            {
                var (transaction, deleted) = await DeletingAsync(h, 2);
                var watch = Stopwatch.StartNew();

                (await CommitAsync(transaction, form).WaitAsync(_timeout)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

                watch.Elapsed.ShouldBeLessThan(h.Owner.AccessWait / 2);
                deleted.ShouldAllBe(f => h.HasGroup(f) && !h.Repo.Layout.GetRetainedGroupDirectory(f.Guid).Exists);
                h.Owner.PolicyLock.WaitingReadCount.ShouldBe(0);
            }
        }
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_WithABackupPolicyAttached_RemovesNothing_InAnyForm()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit, backupPolicy: true);
        h.Owner.HasBackupPolicy.ShouldBeTrue();

        foreach (string form in Forms)
        {
            var (transaction, deleted) = await DeletingAsync(h, 2);

            (await CommitAsync(transaction, form)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

            // The first run after the deletion moves the group to the retained directory for the gate. A commit touches nothing of it.
            deleted.ShouldAllBe(f => h.HasGroup(f) && !h.Repo.Layout.GetRetainedGroupDirectory(f.Guid).Exists);
        }

        h.Owner.PolicyLock.IsHeldForRead.ShouldBeFalse();
    }

    // What a commit leaves for a run

    [TestMethod]
    public async Task Commit_UnderAtCommit_FileWhoseLockIsHeld_IsLeftReadableWithNoMarker_AndTheNextRunRemovesIt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 3);
        var held = deleted[1];

        // A variant operation holds the file's lock, which can be for minutes. The commit does not wait for it.
        using (await h.Owner.FileLocks.LockAsync(held.Guid))
        {
            var watch = Stopwatch.StartNew();
            var result = await transaction.CommitAsync(_ => Task.CompletedTask).AsTask().WaitAsync(_timeout);

            result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
            watch.Elapsed.ShouldBeLessThan(h.Owner.AccessWait / 2);
        }

        (h.HasGroup(deleted[0]), h.HasGroup(held), h.HasGroup(deleted[2])).ShouldBe((false, true, false));

        // Still there for every reader: no marker, and its file can be read.
        h.Owner.Groups.GetState(held.Guid).ShouldBe(RepoGroupState.Live);
        RepoLayout.GetDeletedMarker(h.Repo.Layout.GetGroupDirectory(held.Guid)).Exists.ShouldBeFalse();
        h.ReadMain(held).ShouldBe("content of " + held.Guid.ToString("D"));

        var run = await h.RunAsync();

        (run.FilesRemoved, run.FilesAlreadyGone, run.DeletionsLeft).ShouldBe((1, 2, 0));
        h.HasGroup(held).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_GroupThatCannotBeMoved_GetsTheDeleteMarker_AsFromARun_AndTheNextRunRemovesIt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 2);
        var stuck = deleted[0];

        // The move fails as it does on Windows while a reader holds a file of the group open.
        h.Owner.Groups.MovingHook = moving =>
        {
            if (moving == stuck.Guid)
                throw new IOException("A reader holds a file of the group open.");
        };

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // The commit had the file's lock and acted on the group, as the run's step does: the group is there, and no reader is given the file.
        (h.HasGroup(stuck), h.HasGroup(deleted[1])).ShouldBe((true, false));
        h.Owner.Groups.GetState(stuck.Guid).ShouldBe(RepoGroupState.PendingDeletion);

        h.Owner.Groups.MovingHook = null;
        var run = await h.RunAsync();

        (run.FilesRemoved, run.FilesAlreadyGone).ShouldBe((1, 1));
        h.HasGroup(stuck).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_WithMoreDeletionsThanTheCap_RemovesTheFirstThousand_AndLeavesTheRestForARun()
    {
        // The journal's threshold for writing deletions out is raised, so that the transaction holds more of them in memory than one commit removes.
        await using var h = await RepoTransactionTestHarness.CreateAsync(
            removalRule: DeletedFileRemoval.AtCommit, journal: new JournalEngineOptions { DeletionSpillThreshold = 2000 });

        RepoTransaction.MaxRemovedAtCommit.ShouldBe(1000);

        var (transaction, deleted) = await DeletingAsync(h, RepoTransaction.MaxRemovedAtCommit + 3);
        transaction.Journal!.PendingDeletionCount.ShouldBe(deleted.Count);

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        deleted.Take(RepoTransaction.MaxRemovedAtCommit).ShouldAllBe(f => !h.HasGroup(f));
        deleted.Skip(RepoTransaction.MaxRemovedAtCommit).ShouldAllBe(f => h.HasGroup(f));

        var run = await h.RunAsync();

        (run.FilesRemoved, run.FilesAlreadyGone).ShouldBe((3, RepoTransaction.MaxRemovedAtCommit));
        deleted.ShouldAllBe(f => !h.HasGroup(f));
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_LeavesTheDeletionsThatWereWrittenOutEarlyForARun()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(
            removalRule: DeletedFileRemoval.AtCommit, journal: new JournalEngineOptions { DeletionSpillThreshold = 2 });

        // The third deletion passes the threshold: the three are appended and dropped from memory. The fourth and fifth are held.
        var (transaction, deleted) = await DeletingAsync(h, 5);
        transaction.Journal!.PendingDeletionCount.ShouldBe(2);

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // The commit reads no file: what is only in the journal is a run's.
        deleted.Take(3).ShouldAllBe(f => h.HasGroup(f));
        deleted.Skip(3).ShouldAllBe(f => !h.HasGroup(f));

        var run = await h.RunAsync();

        (run.FilesRemoved, run.FilesAlreadyGone).ShouldBe((3, 2));
        deleted.ShouldAllBe(f => !h.HasGroup(f));
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_WhoseLineIsNotConfirmed_RemovesNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit, accessWait: _shortWait);
        var (transaction, deleted) = await DeletingAsync(h, 2);
        var journal = transaction.Journal!;
        IDisposable? away = null;

        // The volume goes away once the database commit has returned: the line cannot be appended, and the late commit's take cannot be made.
        var result = await transaction.CommitAsync(_ =>
        {
            RepoOwnerTestHarness.FailJournalAppends(h.Owner);
            away = h.FailTakes();

            return Task.CompletedTask;
        });

        (result.Outcome, result.IsCommitted, result.CompletionFailed).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, true));
        deleted.ShouldAllBe(f => h.HasGroup(f));
        h.Owner.IsLockHeld.ShouldBeFalse();

        // The next owner finds the transaction staged and holds it as lost: its deletions are for a resolution against the database.
        away!.Dispose();
        (await h.Owner.TryEnsureLockAsync(_timeout)).Status.ShouldBe(RepoLockStatus.Held);

        h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
        deleted.ShouldAllBe(f => h.HasGroup(f));
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_OfAFileThatAnotherTransactionIsStillAdding_LeavesItForARun()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var other = new FileId(h.Repo.CreateExistingFile());

        // The add of another transaction is still open: the file is in the set of files being added.
        var adding = h.Begin();
        var file = await RepoTransactionTestHarness.AddAsync(adding);

        var transaction = h.Begin();
        await transaction.DeleteAsync(file);
        await transaction.DeleteAsync(other);

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        (h.HasGroup(file), h.HasGroup(other)).ShouldBe((true, false));

        // Once the add has committed, a run carries the deletion out.
        (await adding.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        var run = await h.RunAsync();

        (run.FilesRemoved, run.FilesAlreadyGone).ShouldBe((1, 1));
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_WhoseOwnershipCheckFailsPartWay_LeavesTheRest_TakesNoLock_StartsNoSession_AndStands()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 3);
        int moves = 0;

        // Once the first group is moved, the last confirmation is too old for the next group to go on it, and the check that is made fails.
        h.Owner.Groups.MovingHook = _ =>
        {
            if (Interlocked.Increment(ref moves) is 1)
            {
                h.Repo.Time.Advance(TimeSpan.FromSeconds(2));
                RepoOwnerTestHarness.FailNextProbe(h.Owner);
            }
        };

        var result = await transaction.CommitAsync(_ => Task.CompletedTask);

        // The commit stands, as it would have without the removal, and the object is free for its next batch.
        (result.Outcome, result.Error).ShouldBe((JournalCommitOutcome.Committed, null));
        (transaction.Journal, transaction.EndReason).ShouldBe((null, null));

        // The check gave the lock up, as every failed check does, and the removal stopped there and took nothing back.
        moves.ShouldBe(1);
        (h.HasGroup(deleted[0]), h.HasGroup(deleted[1]), h.HasGroup(deleted[2])).ShouldBe((false, true, true));
        (h.Owner.IsLockHeld, h.Owner.IsTakeInProgress, h.Owner.SessionCount).ShouldBe((false, false, 1));
        h.Owner.PolicyLock.IsHeldForRead.ShouldBeFalse();

        // The next operation takes the lock, and a run removes the rest.
        h.Owner.Groups.MovingHook = null;
        await h.Owner.EnsureLockAsync();
        var run = await h.RunAsync();

        (run.FilesRemoved, run.FilesAlreadyGone).ShouldBe((2, 1));
        deleted.ShouldAllBe(f => !h.HasGroup(f));
    }

    [TestMethod]
    public async Task Dispose_OfTheOwner_WhileACommitIsRemoving_WaitsForTheGroupItIsOn_AndTheRemovalStopsThere()
    {
        var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 3);
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int moves = 0;

        h.Owner.Groups.MovingHook = _ =>
        {
            if (Interlocked.Increment(ref moves) is 1)
            {
                reached.Set();
                release.Wait(_timeout).ShouldBeTrue();
            }
        };

        var commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask));
        reached.Wait(_timeout).ShouldBeTrue();

        var dispose = h.Owner.DisposeAsync().AsTask();

        // The dispose waits for the group that the removal is on: the lock is not free, so nothing is moved while another instance could own
        // the repository.
        await using (var other = h.Repo.NewOwner(accessWait: _shortWait))
        {
            (await other.TryEnsureLockAsync()).IsHeld.ShouldBeFalse();
            dispose.IsCompleted.ShouldBeFalse();
        }

        release.Set();

        (await commit.WaitAsync(_timeout)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        await dispose.WaitAsync(_timeout);

        // The removal finished the group that it was on and stopped before the next: its session had ended.
        (moves, h.HasGroup(deleted[0]), h.HasGroup(deleted[1]), h.HasGroup(deleted[2])).ShouldBe((1, false, true, true));

        // The lock is free now, and a commit on the disposed instance's later owner would start over: here another instance takes it.
        await using var next = h.Repo.NewOwner();
        (await next.TryEnsureLockAsync()).IsHeld.ShouldBeTrue();
    }

    // The lock between a removal at commit and an attach

    [TestMethod]
    public async Task Commit_UnderAtCommit_ReadsWhetherAPolicyIsAttached_OnlyOnceItHoldsThePolicyLock()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 2);
        Task<JournalCommitResult> commit;

        // An attach is making its two writes when the commit comes: the commit waits for the lock, and looks at the policy after it.
        using (await h.Owner.PolicyLock.EnterWriteGuardAsync())
        {
            commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask));

            SpinWait.SpinUntil(() => h.Owner.PolicyLock.WaitingReadCount is 1, _timeout).ShouldBeTrue();

            h.Owner.SetLoadedPolicy(new BackupPolicyFile(RepoOwnerTestHarness.Policy));
        }

        (await commit.WaitAsync(_timeout)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // The policy was attached by the time the commit had the lock: nothing is removed.
        deleted.ShouldAllBe(f => h.HasGroup(f) && !h.Repo.Layout.GetRetainedGroupDirectory(f.Guid).Exists);
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_WhilePolicyLockIsHeldExclusivelyForLongerThanTheAccessWait_SkipsTheRemoval_AndReturnsInTime()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit, accessWait: _shortWait);
        var (transaction, deleted) = await DeletingAsync(h, 2);

        using (await h.Owner.PolicyLock.EnterWriteGuardAsync())
        {
            var watch = Stopwatch.StartNew();
            var result = await transaction.CommitAsync(_ => Task.CompletedTask).AsTask().WaitAsync(_timeout);

            // It waited for the lock for the usual access wait and no longer, and the commit stands.
            result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
            watch.Elapsed.ShouldBeGreaterThanOrEqualTo(_shortWait - TimeSpan.FromMilliseconds(50));
            (transaction.Journal, transaction.EndReason).ShouldBe((null, null));

            deleted.ShouldAllBe(f => h.HasGroup(f));
            h.Owner.PolicyLock.WaitingReadCount.ShouldBe(0);
        }

        var run = await h.RunAsync();

        run.FilesRemoved.ShouldBe(2);
        deleted.ShouldAllBe(f => !h.HasGroup(f));
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_WhosePolicyLockIsReleasedWithinTheAccessWait_RemovesAfterIt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 2);
        var journal = transaction.Journal!;
        Task<JournalCommitResult> commit;

        using (await h.Owner.PolicyLock.EnterWriteGuardAsync())
        {
            commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask));

            // The commit's own work is done, and it waits for the lock before it reads whether a policy is attached.
            await RepoOwnerTestHarness.WaitUntilAsync(() => h.Owner.PolicyLock.WaitingReadCount is 1);

            commit.IsCompleted.ShouldBeFalse();
            h.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
            deleted.ShouldAllBe(f => h.HasGroup(f));
        }

        (await commit.WaitAsync(_timeout)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        deleted.ShouldAllBe(f => !h.HasGroup(f));
    }

    [TestMethod]
    public async Task PolicyLock_PrefersCommits_AndAnAttachThatArrivesWhileACommitIsRemovingWaitsUntilItHasStopped()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (first, firstDeleted) = await DeletingAsync(h, 2);
        var (second, secondDeleted) = await DeletingAsync(h, 1);
        var policyLock = h.Owner.PolicyLock;
        Task? attach = null;
        Task<JournalCommitResult>? secondCommit = null;
        bool firstRemovedWhenAttached = false;

        // While the first commit is removing its first group, an attach arrives and waits, and then the second commit is made.
        h.Owner.Groups.MovingHook = moving =>
        {
            if (moving != firstDeleted[0].Guid || attach is not null)
                return;

            policyLock.IsHeldForRead.ShouldBeTrue();

            attach = Task.Run(async () =>
            {
                using (await policyLock.EnterWriteGuardAsync())
                    firstRemovedWhenAttached = !h.HasGroup(firstDeleted[0]) && !h.HasGroup(firstDeleted[1]);
            });

            SpinWait.SpinUntil(() => policyLock.WaitingWriteCount is 1, _timeout).ShouldBeTrue();

            // The lock prefers commits: the second one gets its read hold while the attach waits, and removes.
            secondCommit = Task.Run(async () => await second.CommitAsync(_ => Task.CompletedTask));
            secondCommit.Wait(_timeout).ShouldBeTrue();

            policyLock.WaitingWriteCount.ShouldBe(1);
            attach.IsCompleted.ShouldBeFalse();
        };

        (await first.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        (await secondCommit!).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        secondDeleted.ShouldAllBe(f => !h.HasGroup(f));

        // The attach got the lock only once the first commit had stopped removing.
        await attach!.WaitAsync(_timeout);
        firstRemovedWhenAttached.ShouldBeTrue();
    }

    // A late commit, a run afterwards, and cancellation

    [TestMethod]
    [DataRow("delegate")]
    [DataRow("stage")]
    public async Task Commit_UnderAtCommit_ThatIsALateCommit_RemovesItsDeletions(string form)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 2);
        var journal = transaction.Journal!;
        JournalCommitResult result;

        // The session ends while the database commit is in flight: the commit's line is written as a late commit, with the take that it needs,
        // and is confirmed, since the transaction holds a deletion.
        if (form is "stage")
        {
            var stage = await transaction.StageAsync();
            h.EndSession();
            result = await stage.CommitAsync();
        }
        else
        {
            result = await transaction.CommitAsync(_ =>
            {
                h.EndSession();
                return Task.CompletedTask;
            });
        }

        (result.Outcome, h.Owner.SessionCount).ShouldBe((JournalCommitOutcome.CommittedLate, 2));
        h.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
        deleted.ShouldAllBe(f => !h.HasGroup(f));

        // The run reads the staging and the late C together, as a committed transaction, whose groups it finds gone.
        var run = await h.RunAsync();

        (run.Committed, run.FilesRemoved, run.FilesAlreadyGone, run.LostFilesWritten).ShouldBe((1, 0, 2, 0));
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_ThatReadsTheLinesOfATransactionWhoseGroupsTheCommitRemoved_FindsThemGone_AndLeavesNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 3);
        var kept = new FileId(h.Repo.CreateExistingFile());

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        var run = await h.RunAsync();

        (run.Committed, run.DeletionLines, run.FilesRemoved, run.FilesAlreadyGone, run.DeletionsLeft).ShouldBe((1, 3, 0, 3, 0));
        (run.DeletionsFiled, run.WaitingFilesWritten, run.LostFilesWritten).ShouldBe((0, 0, 0));
        h.HasGroup(kept).ShouldBeTrue();

        // Nothing is carried forward: the next run has nothing to read.
        var next = await h.RunAsync();
        (next.InputLines, next.FilesAlreadyGone).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Commit_UnderAtCommit_CancelledWhileRemoving_RemovesEverything_AndStands()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(removalRule: DeletedFileRemoval.AtCommit);
        var (transaction, deleted) = await DeletingAsync(h, 3);
        using var cancellation = new CancellationTokenSource();

        // The database commit has returned, so the commit observes no cancellation, its removal included.
        h.Owner.Groups.MovingHook = _ => cancellation.Cancel();

        var result = await transaction.CommitAsync(_ => Task.CompletedTask, cancellation.Token);

        (cancellation.IsCancellationRequested, result.Outcome).ShouldBe((true, JournalCommitOutcome.Committed));
        deleted.ShouldAllBe(f => !h.HasGroup(f));
    }

    private static readonly string[] Forms = ["delegate", "without database", "stage"];

    // A transaction that deletes the specified number of files that exist, and is not staged.
    private static async Task<(RepoTransaction Transaction, List<FileId> Deleted)> DeletingAsync(RepoTransactionTestHarness h, int count)
    {
        var transaction = h.Begin();
        var deleted = new List<FileId>(count);

        for (int i = 0; i < count; i++)
        {
            var file = new FileId(h.Repo.CreateExistingFile());
            await transaction.DeleteAsync(file);
            deleted.Add(file);
        }

        return (transaction, deleted);
    }

    private static async Task<JournalCommitResult> CommitAsync(RepoTransaction transaction, string form)
    {
        switch (form)
        {
            case "delegate":
                return await transaction.CommitAsync(_ => Task.CompletedTask);

            case "without database":
                return await transaction.CommitWithoutDatabaseAsync();

            default:
                var stage = await transaction.StageAsync();
                return await stage.CommitAsync();
        }
    }

    private static DeletedFileRemoval GetRule(string name) => name switch
    {
        "After" => DeletedFileRemoval.After(TimeSpan.Zero),
        "OnceBackedUp" => DeletedFileRemoval.OnceBackedUp(_ => default),
        _ => DeletedFileRemoval.Manual,
    };
}
