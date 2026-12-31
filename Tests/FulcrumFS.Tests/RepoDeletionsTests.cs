using FulcrumFS.Journal;

namespace FulcrumFS;

// The deletion step for one file: what a committed deletion does to the group of the file it deletes, row by row of the plan's table (7.3).
[PrefixTestClass]
public sealed class RepoDeletionsTests
{
    private static readonly TimeSpan _noWait = TimeSpan.Zero;

    [TestMethod]
    public async Task GroupInTheFilesDirectory_IsMovedOutByOneRenameAndDestroyed()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        string? whereWhenMoved = null;

        h.Run.Deletions.MovedHook = moved => whereWhenMoved = h.WhereIs(moved);

        var outcome = await CarryOutAsync(h, file);

        outcome.ShouldBe(RepoDeletionOutcome.Removed);
        RepoDeletions.IsDone(outcome).ShouldBeTrue();

        // It left the files directory whole, into the retained directory, and was destroyed there.
        whereWhenMoved.ShouldBe("retained");
        h.WhereIs(file).ShouldBe("gone");

        // Carried out a second time, it finds the group in neither, in directories that are both there.
        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.NotFound);
    }

    [TestMethod]
    public async Task GroupInTheRetainedDirectory_IsDestroyed()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        h.MoveToRetained(file);

        var outcome = await CarryOutAsync(h, file);

        outcome.ShouldBe(RepoDeletionOutcome.RemovedFromRetained);
        RepoDeletions.IsDone(outcome).ShouldBeTrue();
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    public async Task GroupInNeither_IsDone_WhileBothDirectoriesCanBeRead()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();

        var outcome = await CarryOutAsync(h, RepoHousekeepingTestHarness.NewFileId());

        outcome.ShouldBe(RepoDeletionOutcome.NotFound);
        RepoDeletions.IsDone(outcome).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task GroupThatIsNotFound_WhileADirectoryCannotBeRead_FinishesNothing(bool filesDirectoryAway, bool isReleased)
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        // A volume that has stopped answering reports every directory as missing.
        var directory = filesDirectoryAway ? h.Layout.FilesDirectory : h.Layout.RetainedDirectory;
        var away = h.Owners.Root.CombineDirectory("away", PathOptions.None);
        var missing = filesDirectoryAway ? file : RepoHousekeepingTestHarness.NewFileId();

        directory.MoveTo(away);

        try
        {
            var outcome = await CarryOutAsync(h, missing, isReleased);

            outcome.ShouldBe(RepoDeletionOutcome.Unknown);
            RepoDeletions.IsDone(outcome).ShouldBeFalse();
        }
        finally
        {
            away.MoveTo(directory);
        }

        // Once it is back, the deletion comes to what it comes to for any group: the one that is there is removed, or is left to readers if the
        // deletion is not released, and the one that never was is in neither.
        var expected = !filesDirectoryAway
            ? RepoDeletionOutcome.NotFound
            : isReleased
                ? RepoDeletionOutcome.Removed
                : RepoDeletionOutcome.NotReleased;

        (await CarryOutAsync(h, missing, isReleased)).ShouldBe(expected);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GroupThatCannotBeLookedAt_IsNotTakenForOneThatIsGone(bool isReleased)
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        // The access to the directory that holds the group is denied. The move fails with something that is no outcome of a move, and a look at
        // the group says nothing: it is not thereby gone. Finished, the deletion's record would be consumed with the group still in the files
        // directory and nothing recording that it is deleted.
        using (JournalTestSupport.DenyAccess(h.GetGroupParent(file)))
        {
            var outcome = await CarryOutAsync(h, file, isReleased);

            outcome.ShouldBe(RepoDeletionOutcome.Unknown);
            RepoDeletions.IsDone(outcome).ShouldBeFalse();
        }

        // Nothing was moved and nothing written. Once the group can be looked at, the deletion is carried out as any other.
        h.WhereIs(file).ShouldBe("files");
        (await CarryOutAsync(h, file, isReleased)).ShouldBe(isReleased ? RepoDeletionOutcome.Removed : RepoDeletionOutcome.NotReleased);
    }

    [TestMethod]
    public async Task GroupInTheRetainedDirectoryThatCannotBeLookedAt_IsNotTakenForOneThatIsGone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        h.MoveToRetained(file);

        using (JournalTestSupport.DenyAccess(h.GetRetainedGroupParent(file)))
            (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Unknown);

        h.WhereIs(file).ShouldBe("retained");
        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.RemovedFromRetained);
    }

    [TestMethod]
    public async Task SomethingThatIsNoGroup_UnderAGroupsNameInTheRetainedDirectory_FinishesNothing()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = RepoHousekeepingTestHarness.NewFileId();
        var group = h.Layout.GetRetainedGroupDirectory(file);
        var path = group.ParentDirectory!.CombineFile(group.Name, PathOptions.None);

        // Nothing of the repository puts a file there, and nothing is decided from one.
        path.ParentDirectory.Create();
        File.WriteAllText(path.PathExport, "not a group");

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Unknown);
        File.ReadAllText(path.PathExport).ShouldBe("not a group");
    }

    [TestMethod]
    public async Task GroupThatCannotBeMoved_GetsTheMarker_AndIsMovedOnceItCanBe()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        using (h.HoldGroup(file))
        {
            var outcome = await CarryOutAsync(h, file);

            outcome.ShouldBe(RepoDeletionOutcome.Stuck);
            RepoDeletions.IsDone(outcome).ShouldBeFalse();

            // Every reader treats the group as not found from here on.
            h.WhereIs(file).ShouldBe("files, marked");
            h.Owner.Groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);

            // The marker is written once.
            (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Stuck);
            h.WhereIs(file).ShouldBe("files, marked");
        }

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Removed);
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    public async Task GroupWithAFileThatAReaderHoldsOpen_IsStuckOnWindows()
    {
        RepoOwnerTestHarness.RequireWindows("The rename of a directory fails while a file in it is open");

        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        var main = h.Layout.GetGroupDirectory(file).GetChildFiles().Single();

        // Whether or not the handle shares deletion.
        using (main.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Stuck);
            h.WhereIs(file).ShouldBe("files, marked");
        }

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Removed);
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    public async Task GroupThatLeftTheFilesDirectoryAndCannotBeDestroyed_IsLeftInTheRetainedDirectory()
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open without sharing deletion cannot be deleted");

        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        FileStream? held = null;

        // Something opens a file of the group once it has been moved, as a scanner does.
        h.Run.Deletions.MovedHook = moved =>
        {
            var main = h.Layout.GetRetainedGroupDirectory(moved).GetChildFiles().Single();
            held = main.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read);
        };

        try
        {
            var outcome = await CarryOutAsync(h, file);

            outcome.ShouldBe(RepoDeletionOutcome.RetainedNotDestroyed);
            RepoDeletions.IsDone(outcome).ShouldBeFalse();
            h.WhereIs(file).ShouldBe("retained");
        }
        finally
        {
            held?.Dispose();
        }

        h.Run.Deletions.MovedHook = null;

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.RemovedFromRetained);
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    public async Task FileThatAnUnreportedTransactionIsAdding_IsLeftAlone_UntilTheAddHasFinished()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var open = await h.OpenAsync();
        var staged = await h.StagedAsync();
        var (openFile, stagedFile) = (open.Added[0], staged.Added[0]);

        // Open, and staged with no run having reported it: the deletion waits, and nothing is looked at.
        (await CarryOutAsync(h, openFile)).ShouldBe(RepoDeletionOutcome.WaitingForAdd);
        (await CarryOutAsync(h, stagedFile)).ShouldBe(RepoDeletionOutcome.WaitingForAdd);
        RepoDeletions.IsDone(RepoDeletionOutcome.WaitingForAdd).ShouldBeFalse();

        h.WhereIs(openFile).ShouldBe("files");
        h.WhereIs(stagedFile).ShouldBe("files");

        // Once the add has committed, the deletion is carried out.
        (await h.Journal.CommitAsync(staged.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await CarryOutAsync(h, stagedFile)).ShouldBe(RepoDeletionOutcome.Removed);

        // If it is rolled back, the deletion finds no group and is done.
        (await h.Journal.RollbackAsync(open.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (await CarryOutAsync(h, openFile)).ShouldBe(RepoDeletionOutcome.NotFound);
    }

    [TestMethod]
    public async Task FileOfAnUnreportedTransaction_WhoseGroupIsNotThereYet_IsNotTakenForOneThatIsGone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var transaction = h.Journal.Begin();
        var file = RepoHousekeepingTestHarness.NewFileId();

        // The file is in the set of files being added and has no group: the set is asked before the disk.
        using (await h.Owner.FileLocks.LockAsync(file))
            (await h.Journal.AddAsync(transaction, file)).ShouldBe(JournalAddResult.Added);

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.WaitingForAdd);
    }

    [TestMethod]
    public async Task FileOfAStagedTransactionThatARunHasReported_HoldsNoDeletionUp()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var staged = await h.StagedAsync();

        // A transaction that a run has reported is known to the backup, so a deletion of its file leaves through a run like any other.
        JournalEngineTestHarness.MarkReported(h.Journal, staged.Transaction);

        (await CarryOutAsync(h, staged.Added[0])).ShouldBe(RepoDeletionOutcome.Removed);
    }

    [TestMethod]
    public async Task DeletionThatIsNotReleased_TakesNoFileAwayFromReaders()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var readable = h.CreateFile();
        var marked = h.CreateFile();
        var retained = h.CreateFile();

        h.Owner.Groups.TryWriteDeletedMarker(marked).ShouldBeTrue();
        h.MoveToRetained(retained);

        // A file that is still readable stays.
        var outcome = await CarryOutAsync(h, readable, isReleased: false);

        outcome.ShouldBe(RepoDeletionOutcome.NotReleased);
        RepoDeletions.IsDone(outcome).ShouldBeFalse();
        h.WhereIs(readable).ShouldBe("files");

        // One that readers have lost already is removed: that frees its space and makes nothing unreadable.
        (await CarryOutAsync(h, marked, isReleased: false)).ShouldBe(RepoDeletionOutcome.Removed);
        (await CarryOutAsync(h, retained, isReleased: false)).ShouldBe(RepoDeletionOutcome.RemovedFromRetained);
        (await CarryOutAsync(h, RepoHousekeepingTestHarness.NewFileId(), isReleased: false)).ShouldBe(RepoDeletionOutcome.NotFound);

        h.WhereIs(marked).ShouldBe("gone");
        h.WhereIs(retained).ShouldBe("gone");
    }

    [TestMethod]
    public async Task UnderAPolicy_AGroupIsMovedToTheRetainedDirectory_AndNeverDestroyed()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        var outcome = await CarryOutAsync(h, file, hasBackupPolicy: true);

        outcome.ShouldBe(RepoDeletionOutcome.Retained);
        RepoDeletions.IsDone(outcome).ShouldBeFalse();
        h.WhereIs(file).ShouldBe("retained");
        h.Layout.GetRetainedGroupDirectory(file).GetChildFiles().Count().ShouldBe(1);

        // An earlier run moved it: the gate holds it, and it stays.
        (await CarryOutAsync(h, file, hasBackupPolicy: true)).ShouldBe(RepoDeletionOutcome.Retained);
        h.WhereIs(file).ShouldBe("retained");

        (await CarryOutAsync(h, RepoHousekeepingTestHarness.NewFileId(), hasBackupPolicy: true)).ShouldBe(RepoDeletionOutcome.NotFound);
    }

    [TestMethod]
    public async Task UnderAPolicy_AGroupThatCannotBeMoved_GetsTheMarker()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        using (h.HoldGroup(file))
            (await CarryOutAsync(h, file, hasBackupPolicy: true)).ShouldBe(RepoDeletionOutcome.Stuck);

        h.WhereIs(file).ShouldBe("files, marked");
    }

    [TestMethod]
    public async Task WhatAnEarlierRemovalLeftInTheRetainedDirectory_DoesNotKeepAGroupStuck()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        // Both are the same deleted file. It takes a file ID that is used twice, or a repository that was put together by hand.
        var leftover = h.Layout.GetRetainedGroupDirectory(file);
        leftover.Create();
        File.WriteAllText(leftover.CombineFile("leftover.bin", PathOptions.None).PathExport, "what an earlier removal left");

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Removed);
        h.WhereIs(file).ShouldBe("gone");
    }

    [TestMethod]
    public async Task UnderAPolicy_WhatIsInTheRetainedDirectory_IsNotDestroyedToMakeRoom()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        var leftover = h.Layout.GetRetainedGroupDirectory(file);
        leftover.Create();
        var kept = leftover.CombineFile("kept.bin", PathOptions.None);
        File.WriteAllText(kept.PathExport, "what the gate holds");

        (await CarryOutAsync(h, file, hasBackupPolicy: true)).ShouldBe(RepoDeletionOutcome.Stuck);

        kept.Exists.ShouldBeTrue();
        h.WhereIs(file).ShouldBe("both");
        h.HasDeletedMarker(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task FileWhoseLockIsHeld_IsBusy_WhenTheLockIsOnlyTried_AndNothingIsLookedAt()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();

        using (h.Owner.FileLocks.Lock(file))
        {
            var outcome = await CarryOutAsync(h, file, lockWait: _noWait);

            outcome.ShouldBe(RepoDeletionOutcome.Busy);
            RepoDeletions.IsDone(outcome).ShouldBeFalse();

            (await CarryOutAsync(h, file, lockWait: TimeSpan.FromMilliseconds(20))).ShouldBe(RepoDeletionOutcome.Busy);
        }

        // The group is as it was: still readable, with no marker.
        h.WhereIs(file).ShouldBe("files");
        h.Owner.FileLocks.IsLocked(file).ShouldBeFalse();

        (await CarryOutAsync(h, file, lockWait: _noWait)).ShouldBe(RepoDeletionOutcome.Removed);
    }

    [TestMethod]
    public async Task FileWhoseLockIsNotFree_IsWaitedFor_AndTheLockIsGivenBackWithNothingDone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        var other = h.CreateFile();
        using var cancellation = new CancellationTokenSource();
        int moves = 0;

        h.Owner.Groups.MovingHook = _ => moves++;

        Task<RepoDeletionOutcome> waiting;
        Task<RepoDeletionOutcome> cancelled;

        using (h.Owner.FileLocks.Lock(file))
        using (h.Owner.FileLocks.Lock(other))
        {
            waiting = CarryOutAsync(h, file).AsTask();
            cancelled = CarryOutAsync(h, other, cancellationToken: cancellation.Token).AsTask();

            await Task.Delay(50);
            waiting.IsCompleted.ShouldBeFalse();
            cancelled.IsCompleted.ShouldBeFalse();

            cancellation.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        }

        // The confirmation of ownership that the caller made before the call is as old as the wait was long, and none is made under a file's
        // lock. So a deletion that had to wait does not act: it says that it waited, with the lock given back and nothing looked at.
        var outcome = await waiting.WaitAsync(RepoOwnerTestHarness.Timeout);

        outcome.ShouldBe(RepoDeletionOutcome.Waited);
        RepoDeletions.IsDone(outcome).ShouldBeFalse();
        moves.ShouldBe(0);
        h.WhereIs(file).ShouldBe("files");
        h.Owner.FileLocks.IsLocked(file).ShouldBeFalse();

        // The caller confirms ownership and calls again.
        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Removed);

        h.WhereIs(other).ShouldBe("files");
        h.Owner.FileLocks.IsLocked(other).ShouldBeFalse();
    }

    [TestMethod]
    public async Task TheFilesLock_IsHeldWhileTheGroupIsMovedAndDestroyed_AndGivenUpAfterwards()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var file = h.CreateFile();
        var deletions = h.Run.Deletions;
        bool lockedWhenMoving = false;
        bool lockedWhenMoved = false;

        h.Owner.Groups.MovingHook = moving => lockedWhenMoving = h.Owner.FileLocks.IsLocked(moving);
        deletions.MovedHook = moved => lockedWhenMoved = h.Owner.FileLocks.IsLocked(moved);

        (await CarryOutAsync(h, file)).ShouldBe(RepoDeletionOutcome.Removed);

        lockedWhenMoving.ShouldBeTrue();
        lockedWhenMoved.ShouldBeTrue();
        h.Owner.FileLocks.IsLocked(file).ShouldBeFalse();
    }

    private static ValueTask<RepoDeletionOutcome> CarryOutAsync(
        RepoHousekeepingTestHarness h,
        Guid file,
        bool isReleased = true,
        bool hasBackupPolicy = false,
        TimeSpan? lockWait = null,
        CancellationToken cancellationToken = default)
    {
        return h.Run.Deletions.CarryOutAsync(file, isReleased, hasBackupPolicy, lockWait ?? Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
