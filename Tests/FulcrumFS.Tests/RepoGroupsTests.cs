using FulcrumFS.Journal;

namespace FulcrumFS;

// The groups of a format version 3 repository: the whole-file delete marker in every state a reader can meet it, the removal of a group that nothing
// references, the working directory, and the files of the lock and the session.
[PrefixTestClass]
public sealed class RepoGroupsTests
{
    // The marker, as a reader meets it

    [TestMethod]
    public void Reader_NoGroup_FindsNothing()
    {
        var (h, groups) = Create();
        var file = FileId.CreateSequential().Guid;
        var names = new List<string> { "kept" };

        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        groups.List(file, names).ShouldBe(RepoGroupState.NotFound);
        names.ShouldBe(["kept"]);

        // The shard directories are there and the group is not.
        h.Layout.GetGroupDirectory(file).ParentDirectory!.Create();
        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        groups.List(file, names).ShouldBe(RepoGroupState.NotFound);
    }

    [TestMethod]
    public void Reader_LiveGroup_ListsItsFilesOnce()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var group = h.Layout.GetGroupDirectory(file);
        File.WriteAllText(group.CombineFile("thumbnail.png").PathExport, "variant");
        File.WriteAllBytes(group.CombineFile("small.thumbnail.png.alias").PathExport, []);
        group.CombineDirectory("a directory").Create();
        var names = new List<string> { "kept" };

        groups.GetState(file).ShouldBe(RepoGroupState.Live);
        groups.List(file, names).ShouldBe(RepoGroupState.Live);

        // Directories are no part of a group.
        names.ShouldBe(["kept", "$main.txt", "small.thumbnail.png.alias", "thumbnail.png"], ignoreOrder: true);
    }

    [TestMethod]
    public void Reader_GroupWithTheMarker_DoesNotExist_WhateverElseIsInIt()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var group = h.Layout.GetGroupDirectory(file);
        File.WriteAllText(group.CombineFile("thumbnail.png").PathExport, "variant");
        var names = new List<string> { "kept" };

        groups.TryWriteDeletedMarker(file).ShouldBeTrue();

        RepoLayout.GetDeletedMarker(group).Exists.ShouldBeTrue();
        RepoLayout.GetDeletedMarker(group).Length.ShouldBe(0);
        groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);
        groups.List(file, names).ShouldBe(RepoGroupState.PendingDeletion);

        // A reader is handed nothing of a group that has the marker, wherever in the listing the marker came.
        names.ShouldBe(["kept"]);

        // The data is still there for a handle that was open already, and for the removal that is pending.
        group.CombineFile("$main.txt").Exists.ShouldBeTrue();

        // Writing the marker again changes nothing.
        groups.TryWriteDeletedMarker(file).ShouldBeTrue();
        groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);
    }

    [TestMethod]
    public void Reader_GroupWithOnlyTheMarker_DoesNotExist()
    {
        var (h, groups) = Create();
        var file = FileId.CreateSequential().Guid;
        h.Layout.GetGroupDirectory(file).Create();
        var names = new List<string>();

        // A failed add can leave a group with nothing in it yet.
        groups.GetState(file).ShouldBe(RepoGroupState.Live);
        groups.List(file, names).ShouldBe(RepoGroupState.Live);
        names.ShouldBeEmpty();

        groups.TryWriteDeletedMarker(file).ShouldBeTrue();

        groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);
        groups.List(file, names).ShouldBe(RepoGroupState.PendingDeletion);
        names.ShouldBeEmpty();
    }

    [TestMethod]
    public void Reader_NamesThatAreNotTheMarker_AreNotTakenForIt()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var group = h.Layout.GetGroupDirectory(file);
        var names = new List<string>();

        // Only a file with exactly the marker's name is the marker: a name the repository did not write is not acted on.
        group.CombineDirectory(RepoLayout.DeletedMarkerName).Create();
        File.WriteAllBytes(group.CombineFile("$deleted.txt").PathExport, []);
        File.WriteAllBytes(group.CombineFile("x$deleted").PathExport, []);

        groups.GetState(file).ShouldBe(RepoGroupState.Live);
        groups.List(file, names).ShouldBe(RepoGroupState.Live);
        names.ShouldBe(["$main.txt", "$deleted.txt", "x$deleted"], ignoreOrder: true);
    }

    [TestMethod]
    public void Reader_MarkerInAnotherCase_IsTakenTheSameWayByALookAndByAListing()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var names = new List<string>();

        // Nothing writes the marker's name in another case. If something else does, the two ways of reading a group must not disagree: where the
        // file system finds the marker under that name, so does the listing.
        File.WriteAllBytes(h.Layout.GetGroupDirectory(file).CombineFile("$DELETED").PathExport, []);

        var expected = RepoLayout.GetDeletedMarker(h.Layout.GetGroupDirectory(file)).Exists ? RepoGroupState.PendingDeletion : RepoGroupState.Live;

        expected.ShouldBe(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? RepoGroupState.PendingDeletion : RepoGroupState.Live);
        groups.GetState(file).ShouldBe(expected);
        groups.List(file, names).ShouldBe(expected);
        names.ShouldBe(expected is RepoGroupState.Live ? ["$main.txt", "$DELETED"] : [], ignoreOrder: true);
    }

    [TestMethod]
    public void Reader_GroupInTheRetainedDirectory_IsNotFound()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        groups.TryWriteDeletedMarker(file).ShouldBeTrue();

        // A run moves the group out once nothing holds it. The marker goes with it, and a reader never looks there.
        var retained = h.Layout.GetRetainedGroupDirectory(file);
        retained.ParentDirectory!.Create();
        h.Layout.GetGroupDirectory(file).MoveTo(retained);

        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        groups.List(file, []).ShouldBe(RepoGroupState.NotFound);
        RepoLayout.GetDeletedMarker(retained).Exists.ShouldBeTrue();
    }

    [TestMethod]
    public void Marker_NoGroupToWriteItInto_IsNotWritten()
    {
        var (h, groups) = Create();
        var file = FileId.CreateSequential().Guid;

        groups.TryWriteDeletedMarker(file).ShouldBeFalse();

        h.Layout.GetGroupDirectory(file).Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void Marker_DirectoryThatSomethingElsePutUnderItsName_IsNotAMarker()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        h.Layout.GetGroupDirectory(file).CombineDirectory(RepoLayout.DeletedMarkerName, PathOptions.None).Create();

        // Only a file is a marker to a reader, so the group has none, and writing one says so although something has the name.
        groups.TryWriteDeletedMarker(file).ShouldBeFalse();

        groups.GetState(file).ShouldBe(RepoGroupState.Live);
        groups.List(file, []).ShouldBe(RepoGroupState.Live);
    }

    [TestMethod]
    public void Marker_WrittenAgain_IsThereAndIsLeftAsItIs()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var marker = RepoLayout.GetDeletedMarker(h.Layout.GetGroupDirectory(file));
        File.WriteAllText(marker.PathExport, "kept");

        groups.TryWriteDeletedMarker(file).ShouldBeTrue();
        groups.TryWriteDeletedMarker(file).ShouldBeTrue();

        File.ReadAllText(marker.PathExport).ShouldBe("kept");
        groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);
    }

    [TestMethod]
    public void Reader_FilesDirectoryCannotBeReached_FindsNothing_AndARemovalIsStuck()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var away = h.Root.CombineDirectory("files-away", PathOptions.None);

        h.Layout.FilesDirectory.MoveTo(away);

        try
        {
            groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
            groups.List(file, []).ShouldBe(RepoGroupState.NotFound);

            // A volume that has stopped answering must not make the journal take a file for dealt with.
            groups.Remove(file).ShouldBe(JournalGroupRemoval.Stuck);
            groups.Remove(FileId.CreateSequential().Guid).ShouldBe(JournalGroupRemoval.Stuck);
        }
        finally
        {
            away.MoveTo(h.Layout.FilesDirectory);
        }

        groups.GetState(file).ShouldBe(RepoGroupState.Live);
    }

    // Removal

    [TestMethod]
    public void Remove_Group_LeavesTheFilesDirectoryByOneRename_AndIsDeleted()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var other = h.CreateExistingFile();

        groups.Remove(file).ShouldBe(JournalGroupRemoval.Removed);

        h.HasGroup(file).ShouldBeFalse();
        h.HasGroup(other).ShouldBeTrue();
        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
        h.Layout.RetainedDirectory.GetChildEntries().ShouldBeEmpty();

        // There is no group any more, and the files directory can be read.
        groups.Remove(file).ShouldBe(JournalGroupRemoval.NotFound);
    }

    [TestMethod]
    public void Remove_GroupThatWasNeverCreated_InADirectoryThatWasNeverCreated_IsNotFound()
    {
        var (h, groups) = Create();
        var file = FileId.CreateSequential().Guid;
        var group = h.Layout.GetGroupDirectory(file);

        // Groups are spread over directories that are created with the first group in them, so the directory that would hold this one is not
        // there. That is how a volume that is away looks too, and what tells them apart is that the files directory is there (see
        // Reader_FilesDirectoryCannotBeReached_FindsNothing_AndARemovalIsStuck for the other case).
        group.ParentDirectory!.Exists.ShouldBeFalse();

        groups.Remove(file).ShouldBe(JournalGroupRemoval.NotFound);

        // Nothing was created for it, and no reservation or entry is left in the working directory.
        group.ParentDirectory.Exists.ShouldBeFalse();
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public void Remove_FileThatSomethingElsePutAtAGroupsPath_IsNoGroup_AndIsLeftAsItIs()
    {
        var (h, groups) = Create();
        var file = FileId.CreateSequential().Guid;
        var group = h.Layout.GetGroupDirectory(file);
        string path = group.PathExport.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        group.ParentDirectory!.Create();
        File.WriteAllText(path, "not a group");

        // To a reader there is no group, and to a removal there is none either: the move fails on what is not a directory, and there is nothing
        // to be stuck or to mark as deleted.
        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        groups.Remove(file).ShouldBe(JournalGroupRemoval.NotFound);

        File.ReadAllText(path).ShouldBe("not a group");
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public void Remove_GroupThatCannotBeLookedAt_IsStuck_AndIsNotTakenForOneThatIsGone()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();

        // The access to the directory that holds the group is denied: the move fails with something that is no outcome of a move, and the look
        // that follows it cannot see the group either. A look that answers "no" to that would have the journal take the file for dealt with.
        using (JournalTestSupport.DenyAccess(h.Layout.GetGroupDirectory(file).ParentDirectory!))
            groups.Remove(file).ShouldBe(JournalGroupRemoval.Stuck);

        // Nothing was moved and nothing written: the record that lists the file is kept, and the removal is made by a later run.
        groups.GetState(file).ShouldBe(RepoGroupState.Live);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();

        groups.Remove(file).ShouldBe(JournalGroupRemoval.Removed);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public void Remove_GroupThatCannotBeMoved_GetsTheMarker_AndIsRemovedLater()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        int attempts = 0;

        groups.MovingHook = moving =>
        {
            moving.ShouldBe(file);
            attempts++;
            throw new IOException("A reader has a file of the group open.");
        };

        groups.Remove(file).ShouldBe(JournalGroupRemoval.Stuck);

        // The group is whole and where it was, and to every reader the file is gone.
        h.HasGroup(file).ShouldBeTrue();
        h.Layout.GetGroupDirectory(file).CombineFile("$main.txt").Exists.ShouldBeTrue();
        groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();

        // Each later attempt is the same, with the marker already there.
        groups.Remove(file).ShouldBe(JournalGroupRemoval.Stuck);
        attempts.ShouldBe(2);

        groups.MovingHook = null;
        groups.Remove(file).ShouldBe(JournalGroupRemoval.Removed);

        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public void Remove_GroupWithAFileThatAReaderHoldsOpen_OnWindowsIsStuckUntilTheReaderLetsGo()
    {
        RepoOwnerTestHarness.RequireWindows("An open file keeps its directory from being renamed");

        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        var main = h.Layout.GetGroupDirectory(file).CombineFile("$main.txt");

        using (var reader = main.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            // The rename of a directory fails while any file in it is open, whether or not the handle shares deletion.
            groups.Remove(file).ShouldBe(JournalGroupRemoval.Stuck);
            groups.GetState(file).ShouldBe(RepoGroupState.PendingDeletion);

            // The reader that holds the file goes on reading it; no new reader gets it.
            new StreamReader(reader).ReadToEnd().ShouldStartWith("content of ");
            groups.List(file, []).ShouldBe(RepoGroupState.PendingDeletion);
        }

        groups.Remove(file).ShouldBe(JournalGroupRemoval.Removed);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public void Remove_WithoutDeleting_LeavesTheGroupInTheWorkingDirectoryForTheNextClearing()
    {
        var (h, groups) = Create();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);
        groups = new RepoGroups(h.Layout, temp);
        var file = h.CreateExistingFile();

        groups.Remove(file, deleteMoved: false).ShouldBe(JournalGroupRemoval.Removed);

        // The file is gone for every reader, which is all that a removal has to see to.
        groups.GetState(file).ShouldBe(RepoGroupState.NotFound);
        groups.List(file, []).ShouldBe(RepoGroupState.NotFound);
        groups.Remove(file).ShouldBe(JournalGroupRemoval.NotFound);

        // The group is in the working directory, whole, under a name of its own and with no reservation, so the next clearing removes it.
        var moved = h.Layout.TempDirectory.GetChildEntries().ShouldHaveSingleItem();

        moved.Name.ShouldMatch("^" + file.ToString("D") + " [0-9a-f]{16}$");
        ((IAbsoluteDirectoryPath)moved).CombineFile("$main.txt").Exists.ShouldBeTrue();
        temp.ReservedCount.ShouldBe(0);

        temp.Clear().ShouldBe(0);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public void Remove_WorkingDirectoryIsMissing_CreatesItAndRemovesTheGroup()
    {
        var (h, groups) = Create();
        var file = h.CreateExistingFile();
        h.Layout.TempDirectory.Delete(recursive: true);

        groups.Remove(file).ShouldBe(JournalGroupRemoval.Removed);

        h.HasGroup(file).ShouldBeFalse();
        h.Layout.TempDirectory.Exists.ShouldBeTrue();
    }

    // Removal through the owner, as the journal asks for it

    [TestMethod]
    public async Task Rollback_ThroughTheOwner_RemovesTheGroups_AndAStuckOneIsFinishedByARun()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var transaction = owner.Journal.Begin();
        var files = new List<Guid>();

        for (int i = 0; i < 3; i++)
            files.Add(await RepoOwnerTestHarness.AddAsync(owner, transaction));

        var deleted = h.CreateExistingFile();
        owner.Journal.Delete(transaction, deleted);

        owner.Groups.MovingHook = file =>
        {
            if (file == files[1])
                throw new IOException("A reader has a file of the group open.");
        };

        var result = await owner.Journal.RollbackAsync(transaction);

        (result.Outcome, result.IsLeftToRun).ShouldBe((JournalRollbackOutcome.Unfinished, true));
        owner.Groups.GetState(files[0]).ShouldBe(RepoGroupState.NotFound);
        owner.Groups.GetState(files[1]).ShouldBe(RepoGroupState.PendingDeletion);
        owner.Groups.GetState(files[2]).ShouldBe(RepoGroupState.NotFound);

        // A deletion of a transaction that is rolled back means nothing.
        owner.Groups.GetState(deleted).ShouldBe(RepoGroupState.Live);
        h.KindsInJournal(transaction).ShouldBe("AAAU");
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();

        owner.Groups.MovingHook = null;
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
            (await owner.Journal.FinishRollbacksAsync(run!.CancellationToken)).Finished.ShouldBe(1);

        owner.Groups.GetState(files[1]).ShouldBe(RepoGroupState.NotFound);
        h.KindsInJournal(transaction).ShouldBe("AAAUE");
    }

    [TestMethod]
    public async Task RemoveGroup_WaitsForTheFilesLock_AndObservesCancellation()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var file = h.CreateExistingFile();

        using var cancellation = new CancellationTokenSource();
        Task<JournalGroupRemoval> cancelled;
        Task<JournalGroupRemoval> waiting;

        // An add holds the file's lock from before its line is written until it returns.
        using (owner.FileLocks.Lock(file))
        {
            cancelled = owner.RemoveGroupAsync(file, Timeout.InfiniteTimeSpan, cancellation.Token).AsTask();
            waiting = owner.RemoveGroupAsync(file, Timeout.InfiniteTimeSpan, CancellationToken.None).AsTask();
            await Task.Delay(50);

            (cancelled.IsCompleted, waiting.IsCompleted).ShouldBe((false, false));
            h.HasGroup(file).ShouldBeTrue();

            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => cancelled.WaitAsync(RepoOwnerTestHarness.Timeout));
            h.HasGroup(file).ShouldBeTrue();
        }

        (await waiting.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalGroupRemoval.Removed);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task RemoveGroup_WithALimitOnTheWaitForTheFilesLock_GivesUpWhenItRunsOut_AndLooksAtNothing()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var file = h.CreateExistingFile();
        int moves = 0;
        owner.Groups.MovingHook = _ => moves++;

        using (owner.FileLocks.Lock(file))
        {
            // Zero takes the lock only if it is free, which is what a session start asks for once its budget is spent.
            (await owner.RemoveGroupAsync(file, TimeSpan.Zero, CancellationToken.None)).ShouldBe(JournalGroupRemoval.Busy);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            (await owner.RemoveGroupAsync(file, TimeSpan.FromMilliseconds(100), CancellationToken.None)).ShouldBe(JournalGroupRemoval.Busy);
            stopwatch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(50));
        }

        // The group is as it was: not moved, and not marked as deleted.
        moves.ShouldBe(0);
        owner.Groups.GetState(file).ShouldBe(RepoGroupState.Live);

        // A lock that is free is taken whatever the limit. The second removal tries the move too: the move itself finds that there is no group.
        (await owner.RemoveGroupAsync(file, TimeSpan.Zero, CancellationToken.None)).ShouldBe(JournalGroupRemoval.Removed);
        (await owner.RemoveGroupAsync(file, TimeSpan.Zero, CancellationToken.None)).ShouldBe(JournalGroupRemoval.NotFound);
        moves.ShouldBe(2);
    }

    // The layout

    [TestMethod]
    public void Layout_GroupDirectory_IsTheOneOfFormatVersion2()
    {
        var h = new RepoOwnerTestHarness();

        foreach (var fileId in new[] { FileId.CreateSequential(), FileId.CreateSecure(), FileId.CreateSequential() })
        {
            h.Layout.GetGroupDirectory(fileId.Guid).PathExport.ShouldBe(h.Layout.FilesDirectory.Combine(fileId.RelativeDirectory).PathExport);
            h.Layout.GetRetainedGroupDirectory(fileId.Guid).PathExport.ShouldBe(h.Layout.RetainedDirectory.Combine(fileId.RelativeDirectory).PathExport);
        }

        RepoLayout.GetDeletedMarker(h.Layout.FilesDirectory).Name.ShouldBe("$deleted");
    }

    // The working directory

    [TestMethod]
    public void Temp_Reserve_GivesNamesThatAreNeverUsedTwice()
    {
        var h = new RepoOwnerTestHarness();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);
        var file = FileId.CreateSequential();

        using var main = temp.Reserve(file.Guid);
        using var variant = temp.Reserve(file.Guid);
        using var again = temp.Reserve(file.Guid);

        // The name says the ID that the entry was reserved with and nothing else: the working directory of a variant is named like any other, so that no
        // variant ID, which can be as long as 218 characters, makes a name that a file system refuses.
        main.Path.ParentDirectory!.PathExport.ShouldBe(h.Layout.TempDirectory.PathExport);

        foreach (var entry in new[] { main, variant, again })
        {
            entry.Path.Name.ShouldMatch("^" + file + " [0-9a-f]{16}$");
            entry.Path.Name.Length.ShouldBe(53);
        }

        new[] { main.Path.Name, variant.Path.Name, again.Path.Name }.Distinct().Count().ShouldBe(3);
        temp.ReservedCount.ShouldBe(3);

        // A reservation creates nothing.
        h.Layout.TempDirectory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void Temp_Clear_RemovesWhatNoOperationUses_AndLeavesWhatCannotBeDeleted()
    {
        var h = new RepoOwnerTestHarness();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);

        // Creates the directory if something removed it.
        temp.Clear().ShouldBe(0);
        h.Layout.TempDirectory.Exists.ShouldBeTrue();

        var inUse = temp.Reserve(FileId.CreateSequential().Guid);
        inUse.Path.Create();
        File.WriteAllText(inUse.Path.CombineFile("upload.tmp").PathExport, "half an upload");

        var leftover = h.Layout.TempDirectory.CombineDirectory("left by another process");
        leftover.CombineDirectory("nested").Create();
        File.WriteAllText(leftover.CombineFile("data.bin").PathExport, "leftover");
        File.WriteAllText(h.Layout.TempDirectory.CombineFile("a file").PathExport, "leftover");

        var held = h.Layout.TempDirectory.CombineDirectory("held open");
        held.Create();

        using (held.CombineFile("data.bin").OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            int left = temp.Clear();

            // On Windows a file that is open without sharing its deletion cannot be deleted; elsewhere it can.
            left.ShouldBe(OperatingSystem.IsWindows() ? 1 : 0);
            held.Exists.ShouldBe(OperatingSystem.IsWindows());
        }

        // The working directory of an operation of this instance is skipped, and everything else is gone.
        inUse.Path.CombineFile("upload.tmp").Exists.ShouldBeTrue();
        leftover.Exists.ShouldBeFalse();
        h.Layout.TempDirectory.CombineFile("a file").Exists.ShouldBeFalse();

        // What could not be deleted is tried again, and a directory that is no longer reserved goes too.
        inUse.Dispose();
        temp.ReservedCount.ShouldBe(0);
        temp.Clear().ShouldBe(0);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public void Temp_Clear_UntilAPointInTime_OnlyCountsWhatIsLeftOnceTheTimeIsUp()
    {
        var h = new RepoOwnerTestHarness();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);
        long deadline = h.Time.GetTimestamp() + TimeSpan.FromSeconds(4).Ticks;

        void Fill()
        {
            for (int i = 0; i < 6; i++)
            {
                var entry = h.Layout.TempDirectory.CombineDirectory("left " + i);
                entry.Create();
                File.WriteAllText(entry.CombineFile("data.bin").PathExport, "leftover");
            }

            File.WriteAllText(h.Layout.TempDirectory.CombineFile("a file").PathExport, "leftover");
        }

        h.Layout.TempDirectory.Create();
        using var inUse = temp.Reserve(FileId.CreateSequential().Guid);
        inUse.Path.Create();

        // Before the time is up, everything that is not reserved is deleted.
        Fill();
        temp.Clear(h.Time, deadline, out bool isCutShort).ShouldBe(0);
        isCutShort.ShouldBeFalse();
        h.Layout.TempDirectory.GetChildEntries().ShouldHaveSingleItem().Name.ShouldBe(inUse.Path.Name);

        // From the moment it is up, nothing is deleted, and what is left is counted. What an operation still uses is not counted either way.
        Fill();
        h.Time.Advance(TimeSpan.FromSeconds(4));
        temp.Clear(h.Time, deadline, out isCutShort).ShouldBe(7);
        isCutShort.ShouldBeTrue();
        h.Layout.TempDirectory.GetChildEntries().Count().ShouldBe(8);

        // A clearing without a limit, which is what a run makes, deletes it.
        temp.Clear().ShouldBe(0);
        h.Layout.TempDirectory.GetChildEntries().ShouldHaveSingleItem().Name.ShouldBe(inUse.Path.Name);
    }

    // The lock file and the session file

    [TestMethod]
    public void LockFile_IsExclusive_ProbesInPlace_AndStaysWhenItIsClosed()
    {
        var h = new RepoOwnerTestHarness();
        var file = h.Layout.LockFilePath;

        using (var held = RepoLockFile.Open(file))
        {
            Should.Throw<IOException>(() => RepoLockFile.Open(file));

            held.Probe();
            held.Probe();
            held.IsClosed.ShouldBeFalse();
        }

        file.Exists.ShouldBeTrue();
        file.Length.ShouldBe(1);

        var again = RepoLockFile.Open(file);
        again.Dispose();

        again.IsClosed.ShouldBeTrue();
        Should.Throw<ObjectDisposedException>(again.Probe);
        file.Exists.ShouldBeTrue();
    }

    [TestMethod]
    public void SessionFile_ReadByPath_SaysWhatIsAtThePathNow()
    {
        var h = new RepoOwnerTestHarness();
        var file = h.Layout.SessionFilePath;

        SessionFile.ReadByPath(file, out var id).ShouldBe(SessionIdRead.Missing);
        id.ShouldBe(Guid.Empty);
        SessionFile.ReadByPath(h.Root.CombineDirectory("nowhere").CombineFile(SessionFile.FileName), out _).ShouldBe(SessionIdRead.Missing);

        using (var session = SessionFile.Open(h.BaseDirectory))
        {
            session.File.PathExport.ShouldBe(file.PathExport);

            // Created empty, which no instance writes.
            SessionFile.ReadByPath(file, out _).ShouldBe(SessionIdRead.Unknown);

            // The owner keeps its handle open for writing; the read by path fails neither.
            var written = session.WriteNew();
            SessionFile.ReadByPath(file, out id).ShouldBe(SessionIdRead.Id);
            id.ShouldBe(written);

            var next = session.WriteNew();
            SessionFile.ReadByPath(file, out id).ShouldBe(SessionIdRead.Id);
            id.ShouldBe(next);
        }

        File.WriteAllText(file.PathExport, "torn");
        SessionFile.ReadByPath(file, out _).ShouldBe(SessionIdRead.Unknown);

        using (file.OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            SessionFile.ReadByPath(file, out _).ShouldBe(SessionIdRead.Unavailable);
    }

    [TestMethod]
    public void SessionFile_LockOnARangeOfIt_KeepsItFromBeingReadOnWindowsAndNowhereElse()
    {
        // FileStream.Lock is not there on macOS.
        if (OperatingSystem.IsMacOS())
            throw new AssertInconclusiveException("A range of a file cannot be locked this way on macOS.");

        var h = new RepoOwnerTestHarness();
        var file = h.Layout.SessionFilePath;

        using var session = SessionFile.Open(h.BaseDirectory);
        var written = session.WriteNew();

        // The one thing that can keep the owner's own file from being read while the owner has it open: a handle that the sharing rules allow
        // beside the owner's, which then locks a range of the file.
        using (var agent = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            agent.Lock(0, 1024);

            if (OperatingSystem.IsWindows())
            {
                // No other handle reads those bytes, the owner's own included, and the failure is not content: the file still holds the ID.
                SessionFile.ReadByPath(file, out _).ShouldBe(SessionIdRead.Unavailable);
                Should.Throw<IOException>(() => session.WriteNew());
            }
            else
            {
                // The lock is advisory: it stops no read and no write.
                SessionFile.ReadByPath(file, out var read).ShouldBe(SessionIdRead.Id);
                read.ShouldBe(written);
            }

            agent.Unlock(0, 1024);
        }

        // A write that failed against the lock has changed nothing.
        SessionFile.ReadByPath(file, out var after).ShouldBe(SessionIdRead.Id);
        after.ShouldBe(written);
    }

    [TestMethod]
    public void SessionFile_WhileTheOwnerKeepsItsHandle_NothingElseCanKeepItFromBeingOpenedByItsPath()
    {
        var h = new RepoOwnerTestHarness();
        var file = h.Layout.SessionFilePath;

        using var session = SessionFile.Open(h.BaseDirectory);
        var written = session.WriteNew();

        // Whatever would keep the file from being read cannot be opened beside the owner's handle: a handle that does not share reads or writes, on
        // Windows by the sharing rules and on Unix because the runtime's exclusive lock does not go with the owner's shared one.
        foreach (var share in new[] { FileShare.None, FileShare.Read, FileShare.Write, FileShare.Delete })
        {
            foreach (var access in new[] { FileAccess.Read, FileAccess.Write, FileAccess.ReadWrite })
            {
                // On Unix only a handle that shares nothing is told apart: every other kind of sharing is one shared lock.
                if (!OperatingSystem.IsWindows() && share is not FileShare.None)
                    continue;

                Should.Throw<IOException>(() => file.OpenHandle(FileMode.Open, access, share).Dispose(), $"{access}, sharing {share}");
            }
        }

        // What can be opened beside it is a reader that shares everything the owner does, such as a scanner or a backup agent, and that keeps
        // nothing from being read.
        using (file.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (file.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            SessionFile.ReadByPath(file, out var id).ShouldBe(SessionIdRead.Id);
            id.ShouldBe(written);

            // And the owner goes on writing in place under it.
            var next = session.WriteNew();
            SessionFile.ReadByPath(file, out id).ShouldBe(SessionIdRead.Id);
            id.ShouldBe(next);
        }
    }

    // Out of the retained directory

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MoveRetainedOut_TakesTheGroupAwayWhole_AndLeavesTheFilesDirectoryAlone(bool isTempMissing)
    {
        var (h, groups) = Create();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);
        var file = Retain(h);
        RepoOwnerTestHarness.CreateGroup(h.Layout, file);

        if (isTempMissing)
            h.Layout.TempDirectory.Delete(recursive: true);

        using var destination = temp.Reserve(file);
        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.Moved);
        h.Layout.GetRetainedGroupDirectory(file).Exists.ShouldBeFalse();
        destination.Path.CombineFile("$main.txt").Exists.ShouldBeTrue();
        (h.HasGroup(file), RepoLayout.GetDeletedMarker(h.Layout.GetGroupDirectory(file)).Exists).ShouldBe((true, false));

        // A second time there is nothing.
        using var other = temp.Reserve(file);
        groups.MoveRetainedOut(file, other.Path).ShouldBe(RepoRetainedMove.NotFound);

        RepoGroups.DeleteMoved(destination.Path);
        destination.Path.Exists.ShouldBeFalse();
        RepoGroups.DeleteMoved(destination.Path);
    }

    [TestMethod]
    public void MoveRetainedOut_WhereNothingCanBeSaidOfTheGroup_DoesNotTakeItForGone()
    {
        var (h, groups) = Create();
        var temp = new RepoTempDirectory(h.Layout.TempDirectory);
        var file = Retain(h);
        var never = FileId.CreateSequential().Guid;
        using var destination = temp.Reserve(file);
        groups.MoveRetainedOut(never, destination.Path).ShouldBe(RepoRetainedMove.NotFound);

        // A volume that has stopped answering reports every directory as missing.
        var away = h.Root.CombineDirectory("away", PathOptions.None);
        h.Layout.RetainedDirectory.MoveTo(away);
        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.NotMoved);
        groups.MoveRetainedOut(never, destination.Path).ShouldBe(RepoRetainedMove.NotMoved);
        away.MoveTo(h.Layout.RetainedDirectory);

        using (JournalTestSupport.DenyAccess(h.Layout.GetRetainedGroupDirectory(file).ParentDirectory!))
            groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.NotMoved);

        groups.MovingRetainedHook = _ => throw new IOException("Something holds a file of the group open.");
        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.NotMoved);
        groups.MoveRetainedOut(never, destination.Path).ShouldBe(RepoRetainedMove.NotFound);

        groups.MovingRetainedHook = null;
        groups.MoveRetainedOut(file, destination.Path).ShouldBe(RepoRetainedMove.Moved);
    }

    private static Guid Retain(RepoOwnerTestHarness h)
    {
        var file = h.CreateExistingFile();
        var retained = h.Layout.GetRetainedGroupDirectory(file);
        retained.ParentDirectory!.Create();
        h.Layout.GetGroupDirectory(file).MoveTo(retained);

        return file;
    }

    private static (RepoOwnerTestHarness Harness, RepoGroups Groups) Create()
    {
        var h = new RepoOwnerTestHarness();
        h.Layout.FilesDirectory.Create();
        h.Layout.TempDirectory.Create();
        h.Layout.RetainedDirectory.Create();

        return (h, new RepoGroups(h.Layout, new RepoTempDirectory(h.Layout.TempDirectory)));
    }
}
