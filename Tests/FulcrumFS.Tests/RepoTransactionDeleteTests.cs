using FulcrumFS.Journal;

namespace FulcrumFS;

// The deletion of a transaction over the owner (the plan's 5.3): held in memory until the staging, never waiting on an add that is still open, and
// what deleting a file of the transaction's own unstaged batch does.
[PrefixTestClass]
public sealed class RepoTransactionDeleteTests
{
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    [TestMethod]
    public async Task Delete_ChecksThatTheFileExists_AndHoldsTheDeletionInMemory_WritingNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();

        await transaction.DeleteAsync(existing);
        (await transaction.TryDeleteAsync(existing)).ShouldBeTrue();

        // A file that is deleted twice is simply held twice. Nothing is on disk until the transaction is staged.
        var journal = transaction.Journal;
        journal.ShouldNotBeNull();
        (journal.State, journal.HasDeletions, journal.PendingDeletionCount, journal.HasLines).ShouldBe((JournalTransactionState.Open, true, 2, false));
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();
        h.HasGroup(existing).ShouldBeTrue();

        // A rollback forgets the deletion, and writes nothing for a transaction that has no line in the journal.
        (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        h.HasGroup(existing).ShouldBeTrue();
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();
        h.Journal.TransactionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Delete_OfAFileThatDoesNotExist_ThrowsOrSaysSo_AndTheTransactionDoesNotEnterTheJournal()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var missing = FileId.CreateSequential();
        var transaction = h.Begin();

        (await transaction.TryDeleteAsync(missing)).ShouldBeFalse();

        var ex = await Should.ThrowAsync<RepoFileNotFoundException>(async () => await transaction.DeleteAsync(missing));
        ex.Message.ShouldContain(missing.ToString());

        transaction.Journal.ShouldBeNull();
        transaction.EndReason.ShouldBeNull();
        h.Journal.TransactionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Delete_OfAFileWhoseGroupHasTheDeleteMarker_FindsNoFile()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var deleted = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();

        // The file is deleted and only the removal of its group is pending: to every reader it does not exist.
        h.Owner.Groups.TryWriteDeletedMarker(deleted.Guid).ShouldBeTrue();

        (await transaction.TryDeleteAsync(deleted)).ShouldBeFalse();
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await transaction.DeleteAsync(deleted));
        transaction.Journal.ShouldBeNull();
    }

    [TestMethod]
    public async Task Delete_WhenTheFilesDirectoryCannotBeReached_ThrowsInsteadOfReportingTheFileAsMissing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();
        var files = h.Repo.Layout.FilesDirectory;
        var away = h.Repo.Root.CombineDirectory("files-away", PathOptions.None);

        // A volume that has stopped answering reports every group as missing.
        files.MoveTo(away);

        try
        {
            await Should.ThrowAsync<IOException>(async () => await transaction.TryDeleteAsync(existing));
            (await Should.ThrowAsync<IOException>(async () => await transaction.DeleteAsync(existing))).ShouldNotBeOfType<RepoFileNotFoundException>();
        }
        finally
        {
            away.MoveTo(files);
        }

        transaction.Journal.ShouldBeNull();
        (await transaction.TryDeleteAsync(existing)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Delete_WhenTheLockCannotBeHad_ThrowsAndRecordsNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: _shortWait);
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();

        h.EndSession();

        using (h.FailTakes())
            await Should.ThrowAsync<TimeoutException>(async () => await transaction.TryDeleteAsync(existing));

        transaction.Journal.ShouldBeNull();
        transaction.EndReason.ShouldBeNull();

        // The short access wait is for the take that fails. The take that follows succeeds, and on a loaded machine it can take longer than that, so it
        // is made first with the usual wait.
        (await h.Owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);

        // The transaction has recorded nothing yet, so it had nothing in the session that ended, and enters the journal in the next one.
        (await transaction.TryDeleteAsync(existing)).ShouldBeTrue();
        h.Owner.SessionCount.ShouldBe(2);
    }

    [TestMethod]
    public async Task Delete_TheDeletionsAreWrittenAndMadeDurableWhenTheTransactionIsStaged()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var first = new FileId(h.Repo.CreateExistingFile());
        var second = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();
        await transaction.DeleteAsync(first);
        await transaction.DeleteAsync(second);
        var journal = transaction.Journal!;
        (string Lines, long Unflushed) duringCommit = default;

        // A transaction that only deletes has no line in the journal until its staging.
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();

        var result = await transaction.CommitAsync(_ =>
        {
            duringCommit = (h.KindsOf(journal), h.UnflushedLength());
            return Task.CompletedTask;
        });

        // The deletions and the staging are on disk before the database commit runs, which is all that is required.
        result.Outcome.ShouldBe(JournalCommitOutcome.Committed);
        duringCommit.ShouldBe(("DDS", 0));
        h.KindsOf(journal).ShouldBe("DDSC");
        h.DeletionsOf(journal).ShouldBe([first.Guid, second.Guid]);

        // The commit removes nothing: a run carries the deletions out.
        (h.HasGroup(first), h.HasGroup(second)).ShouldBe((true, true));
    }

    [TestMethod]
    public async Task Delete_PastTheThreshold_WritesTheDeletionsOutUnflushed_AndDropsThemFromMemory()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(journal: new JournalEngineOptions { DeletionSpillThreshold = 2 });
        var transaction = h.Begin();
        var files = new List<Guid>();

        for (int i = 0; i < 5; i++)
        {
            files.Add(h.Repo.CreateExistingFile());
            await transaction.DeleteAsync(new FileId(files[i]));
        }

        var journal = transaction.Journal!;

        // Three were written when the third came, without a flush, and two are held.
        (journal.PendingDeletionCount, journal.HasLines).ShouldBe((2, true));
        h.KindsOf(journal).ShouldBe("DDD");
        h.UnflushedLength().ShouldBeGreaterThan(0);

        (await transaction.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        h.KindsOf(journal).ShouldBe("DDDDDSC");
        h.DeletionsOf(journal).ShouldBe(files);
    }

    [TestMethod]
    public async Task Delete_PastTheTotalOfAllTransactions_WritesTheDeletionsOfThatTransactionOut_WhichARunCarriesOut()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(
            removalRule: DeletedFileRemoval.AtCommit, journal: new JournalEngineOptions { TotalDeletionSpillThreshold = 3 });

        var files = Enumerable.Range(0, 6).Select(_ => new FileId(h.Repo.CreateExistingFile())).ToArray();
        var holding = h.Begin();
        await holding.DeleteAsync(files[0]);
        await holding.DeleteAsync(files[1]);

        // The second deletion of this transaction is the fourth of the two together.
        var writing = h.Begin();
        await writing.DeleteAsync(files[2]);
        await writing.DeleteAsync(files[3]);

        (holding.Journal!.PendingDeletionCount, holding.Journal.WroteDeletionsOut).ShouldBe((2, false));
        (writing.Journal!.PendingDeletionCount, writing.Journal.WroteDeletionsOut).ShouldBe((0, true));
        h.KindsOf(writing.Journal).ShouldBe("DD");

        // What it deletes after that is held again.
        await writing.DeleteAsync(files[4]);
        (writing.Journal.PendingDeletionCount, h.Journal.HeldDeletionCount).ShouldBe((1, 3));

        // The commit of the first removes what it deleted, as it always did. That of the second removes what it still held, and leaves the deletions
        // that were written out for a run.
        (await holding.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await writing.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        files.Select(h.HasGroup).ShouldBe([false, false, true, true, false, true]);
        h.Journal.HeldDeletionCount.ShouldBe(0);

        h.Repo.Time.Advance(TimeSpan.FromSeconds(2));
        await h.RunAsync();
        files.Select(h.HasGroup).ShouldBe([false, false, false, false, false, true]);
    }

    [TestMethod]
    public async Task Delete_WhoseDeletionsCannotBeWrittenOut_EndsTheSession_AndTheTransactionWithIt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(journal: new JournalEngineOptions { DeletionSpillThreshold = 2 });
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();

        await transaction.DeleteAsync(existing);
        await transaction.DeleteAsync(existing);
        h.Owner.TakeRunDue();

        RepoOwnerTestHarness.FailJournalAppends(h.Owner);

        // The third one is written out with the two before it, and the append fails: one response to every fault.
        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.TryDeleteAsync(existing));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        ex.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe("The volume is full.");
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        (h.Owner.IsLockHeld, h.Owner.RunDue).ShouldBe((false, RepoRunDue.LeftByOperation));
        h.HasGroup(existing).ShouldBeTrue();
    }

    // A file that an open transaction is adding

    [TestMethod]
    public async Task Delete_OfAFileThatAnotherOpenTransactionIsAdding_DoesNotWait_AndIsRecordedLikeAnyOther()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (adding, file) = await h.OpenTransactionAsync();
        var deleting = h.Begin();

        (await deleting.TryDeleteAsync(file)).ShouldBeTrue();

        deleting.Journal!.PendingDeletionCount.ShouldBe(1);
        h.HasGroup(file).ShouldBeTrue();

        var deletingJournal = deleting.Journal;

        // The deletion commits first. A run carries it forward while the add is still open: the file stays.
        (await deleting.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        h.KindsOf(deletingJournal).ShouldBe("DSC");
        h.DeletionsOf(deletingJournal).ShouldBe([file.Guid]);

        (await h.RunAsync(RepoRunCutOff.Everything)).WaitingForAdd.ShouldBe(1);
        h.HasGroup(file).ShouldBeTrue();

        // Whatever the order of the two commits, the deletion wins: once the add has finished, a run carries it out.
        (await adding.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.RunAsync(RepoRunCutOff.Everything)).FilesRemoved.ShouldBe(1);

        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Delete_OfAFileOfItsOwnUnstagedBatch_RemovesTheGroupAtOnce_AndRecordsNoDeletion()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        await transaction.DeleteAsync(file);

        h.HasGroup(file).ShouldBeFalse();
        h.TempEntries().ShouldBeEmpty();
        h.Owner.FileLocks.IsLocked(file.Guid).ShouldBeFalse();
        (journal.HasDeletions, journal.PendingDeletionCount).ShouldBe((false, 0));
        h.Owner.RunDue.ShouldBe(RepoRunDue.None);

        // The file has left the set with its group, so a second deletion finds what any deletion of a file that is not there finds: no file.
        (await transaction.TryDeleteAsync(file)).ShouldBeFalse();
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await transaction.DeleteAsync(file));
        journal.HasDeletions.ShouldBeFalse();

        // The line of the add stays in the journal, where it means nothing once the group is gone, and the file has left the set.
        h.AddsOf(journal).ShouldBe([file.Guid]);
        h.Journal.TryGetFileStatus(file.Guid, out _).ShouldBeFalse();
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.KindsOf(journal).ShouldBe("ASC");
    }

    [TestMethod]
    public async Task Delete_OfAFileOfItsOwnUnstagedBatch_WhoseGroupCannotBeRemoved_GetsTheDeleteMarker_AndRecordsADeletion()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        h.Owner.TakeRunDue();

        // Something has a file of the group open, so its directory cannot be renamed.
        h.Owner.Groups.MovingHook = _ => throw new IOException("A file in the group is open.");

        (await transaction.TryDeleteAsync(file)).ShouldBeTrue();

        h.Owner.Groups.GetState(file.Guid).ShouldBe(RepoGroupState.PendingDeletion);
        (journal.HasDeletions, journal.PendingDeletionCount).ShouldBe((true, 1));
        h.Owner.RunDue.ShouldBe(RepoRunDue.LeftByOperation);

        // The commit sends the group through a run like any other deletion.
        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.KindsOf(journal).ShouldBe("ADSC");
        h.AddsOf(journal).ShouldBe([file.Guid]);
        h.DeletionsOf(journal).ShouldBe([file.Guid]);

        // Once nothing holds the group, a run removes it.
        h.Owner.Groups.MovingHook = null;
        await h.RunAsync(RepoRunCutOff.Everything);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Delete_OfAFileThatAnEarlierCommittedBatchOfTheSameObjectAdded_IsAnOrdinaryDeletion()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.CommitAsync(_ => Task.CompletedTask);

        await transaction.DeleteAsync(file);

        // Not "its own" any more: the group stays until the batch commits and a run carries the deletion out.
        h.HasGroup(file).ShouldBeTrue();
        transaction.Journal!.PendingDeletionCount.ShouldBe(1);

        await transaction.RollbackAsync();
        h.HasGroup(file).ShouldBeTrue();
    }

    // The end of a session

    [TestMethod]
    public async Task Delete_OnATransactionWhoseSessionHasEnded_ThrowsThatItIsFinished_WhateverTheFile_AndMakesNoTake()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();

        h.EndSession();

        // Also for a file that is not there: the answer is that the transaction is finished, not that the file is missing.
        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.TryDeleteAsync(FileId.CreateSequential()));

        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.DeleteAsync(existing)))
            .Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        // Nothing was rolled back and no take was made: the next session start rolls the transaction back.
        (h.Owner.IsLockHeld, h.Owner.SessionCount).ShouldBe((false, 1));
        h.HasGroup(added).ShouldBeTrue();

        await h.Owner.EnsureLockAsync();

        h.HasGroup(added).ShouldBeFalse();
        h.HasGroup(existing).ShouldBeTrue();
    }
}
