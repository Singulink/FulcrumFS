using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The run on the journal over the owner of a repository, with the real lock: what it does with a transaction of its input, by the
// transaction's lines, which is the table of the plan's 7.1, row for row, and whether it cuts at all.
[PrefixTestClass]
public sealed class RepoHousekeepingTests
{
    // The table of 7.1: committed

    [TestMethod]
    public async Task Committed_ADeletionThatTheCutOffReleases_IsCarriedOut_AndOneThatItDoesNot_IsFiledAsWaiting()
    {
        await using var h = await CreateAsync();
        var (released, waiting) = (h.CreateFile(), h.CreateFile());

        var first = await h.CommittedAsync(adds: 1, released);
        var firstTime = h.UtcNow;

        h.Time.Advance(10 * Second);

        var second = await h.CommittedAsync(adds: 0, waiting);
        var secondTime = h.UtcNow;

        // The cut-off lies between the two commits.
        var result = await h.RunToCompletionAsync(RepoRunCutOff.At(firstTime.AddSeconds(5)));

        (result.HasCut, result.Committed, result.DeletionLines, result.FilesRemoved, result.DeletionsFiled, result.WaitingFilesWritten)
            .ShouldBe((true, 2, 2, 1, 1, 1));

        // An add means nothing to a run while no policy is attached: the file is a file.
        (h.WhereIs(released), h.WhereIs(waiting), h.WhereIs(first.File)).ShouldBe(("gone", "files", "files"));

        // The deletion that was not released is filed in the folder of its commit date, named for its commit time and for the highest number of
        // the run's input.
        string waitingFile = h.WaitingFiles().ShouldHaveSingleItem();

        waitingFile.ShouldBe(WaitingName(secondTime, 1));
        h.ReadWaiting(waitingFile).ShouldBe([JournalLine.Delete(waiting)]);

        // Nothing of either transaction is carried: the input is consumed, and the carry has the number of the segment that the cut closed.
        (result.CarryNumber, result.CarryLines, result.InputFilesLeft).ShouldBe((1, 0, 0));
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
        h.Read().Lines.ShouldBeEmpty();

        (h.Set().Count, h.Journal.TransactionCount).ShouldBe((0, 0));
        h.LostFiles().ShouldBeEmpty();
        second.Transaction.State.ShouldBe(JournalTransactionState.Committed);
    }

    [TestMethod]
    public async Task Committed_WithAnLAmongItsLines_HasItsCCopiedIntoTheCarry_WhereTheNextRunFindsItAsALateCommit()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        // Lost, and then committed while its lines are still in the journal: the commit came late, and before any run.
        var tx = await h.LostAsync(adds: 1, deleted);
        await h.CommitLateAsync(tx);
        var commitTime = h.UtcNow;

        h.Kinds(tx).ShouldBe("ADSLC");
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        // It is committed: its deletion is carried out, its add is a file, and no lost file is written for it.
        (result.Committed, result.LateCommits, result.FilesRemoved, result.LostFilesWritten).ShouldBe((1, 0, 1, 0));
        (h.WhereIs(deleted), h.WhereIs(tx.File)).ShouldBe(("gone", "files"));
        h.LostFiles().ShouldBeEmpty();

        // The C is carried, so that a lost file that an interrupted run wrote would be found and removed.
        h.CarryLines().ShouldBe([JournalSegmentLine.Committed(tx.Id, commitTime)]);
        h.Journal.IsLateCommitNoted(tx.Id).ShouldBeTrue();

        // The next run finds a C and no other line, and no lost file of the transaction: the line has been acted on and is dropped.
        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.LateCommits, next.LateCommitsCarried, next.CarryLines).ShouldBe((true, 1, 0, 0));
        h.Journal.IsLateCommitNoted(tx.Id).ShouldBe(false);
        h.CarryLines().ShouldBeEmpty();

        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Committed_WithAnLAmongItsLines_WhoseLostFileAnInterruptedRunWrote_HasThatFileRemovedByTheRunAfter(bool isHeld)
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);
        var lostTime = h.UtcNow;

        h.Time.Advance(2 * Second);

        // A run writes the lost file and is interrupted before its carry is in place.
        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(h.Due));
        h.Run.StepHook = null;

        h.LostFiles().ShouldBe([LostName(tx.Id, lostTime)]);

        // The commit arrives while the lines of the transaction are still in the journal, since nothing was consumed.
        await h.CommitLateAsync(tx);
        var commitTime = h.UtcNow;

        h.Time.Advance(2 * Second);

        // The run after reads the L and the C together: the transaction is committed, and its C is carried. The lost file is read as
        // committed as well, which finds the deletion carried out, and is deleted, unless something holds it.
        if (isHeld)
            h.At(RepoHousekeepingStep.LostFileDeleting, () => throw new IOException("Something holds the lost file."));

        var second = await h.RunToCompletionAsync(h.Due);

        (second.Committed, second.FilesRemoved, second.LostFilesWritten, second.LostFilesAlreadyWritten).ShouldBe((1, 1, 0, 0));
        (second.LostFilesReadAsCommitted, second.LostFilesDeleted, second.LostFilesNotDeleted).ShouldBe((1, isHeld ? 0 : 1, isHeld ? 1 : 0));
        (h.WhereIs(deleted), h.LostFiles().Count).ShouldBe(("gone", isHeld ? 1 : 0));
        h.CarryLines().ShouldBe([JournalSegmentLine.Committed(tx.Id, commitTime)]);

        h.Run.StepHook = null;

        // The one after that finds the C, and by it a lost file that was left, which it deletes.
        var third = await h.RunToCompletionAsync(h.Due);
        (third.LateCommits, third.LostFilesReadAsCommitted, third.LostFilesDeleted).ShouldBe((1, 0, isHeld ? 1 : 0));
        h.WhereIs(tx.File).ShouldBe("files");
        h.LostFiles().ShouldBeEmpty();

        // The C goes once no lost file of the transaction is left.
        await h.RunToCompletionAsync(h.Due);
        h.Journal.IsLateCommitNoted(tx.Id).ShouldBe(false);
        h.CarryLines().ShouldBeEmpty();
    }

    // The table of 7.1: rolled back after a report

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RolledBackAfterAReport_EachAddIsADeletionRecordedAtTheTimeOfTheB_AndEachDeletionIsKept(bool isReleased)
    {
        await using var h = await CreateAsync();
        var kept = h.CreateFile();

        var tx = await h.RolledBackAfterReportAsync(adds: 1, kept);
        var rollbackTime = h.UtcNow;

        h.Kinds(tx).ShouldBe("ADSB");
        (h.WhereIs(tx.File), h.Set().Count).ShouldBe(("files", 0));

        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(isReleased ? h.Due : RepoRunCutOff.None);

        (result.RolledBackAfterReport, result.DeletionLines).ShouldBe((1, 1));

        // The file that the transaction meant to delete is kept, whatever the cut-off.
        h.WhereIs(kept).ShouldBe("files");

        if (isReleased)
        {
            (h.WhereIs(tx.File), result.FilesRemoved).ShouldBe(("gone", 1));
            h.WaitingFiles().ShouldBeEmpty();
        }
        else
        {
            // Not released: the add waits as a deletion recorded at the time of the B.
            h.WhereIs(tx.File).ShouldBe("files");
            h.WaitingFiles().ShouldBe([WaitingName(rollbackTime, 1)]);
            h.ReadWaiting(h.WaitingFiles()[0]).ShouldBe([JournalLine.Delete(tx.File)]);
        }

        h.Read().Lines.ShouldBeEmpty();
    }

    // The table of 7.1: ended

    [TestMethod]
    public async Task Ended_IsDropped()
    {
        await using var h = await CreateAsync();
        var tx = await h.RolledBackAsync(adds: 2);

        h.Kinds(tx).ShouldBe("AAUE");

        var result = await h.RunToCompletionAsync(h.Due);

        (result.Ended, result.CarryLines, result.DeletionLines).ShouldBe((1, 0, 0));
        h.Read().Lines.ShouldBeEmpty();
        h.LostFiles().ShouldBeEmpty();
        h.WaitingFiles().ShouldBeEmpty();
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
    }

    // The table of 7.1: lost

    [TestMethod]
    public async Task Lost_IsWrittenToItsLostFile_NamedForTheTimeOfItsL_AndItsFilesLeaveTheSetOnlyOnceTheCarryIsInPlace()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 2, deleted);
        var lostTime = h.UtcNow;

        h.Time.Advance(TimeSpan.FromMinutes(3));

        var beforeCarry = new List<(int Files, bool IsWritten, bool IsCarryInPlace)>();
        (int Files, bool IsCarryInPlace) afterCarry = default;

        // The lost file is in place before the carry is, and the set holds the files until the carry is.
        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.FilesMovedIntoPlace or RepoHousekeepingStep.OwnershipConfirmedBeforeCarry)
                beforeCarry.Add((h.Set().Count, h.LostFiles().Count is 1, h.JournalFiles().Contains("0000000001.carry")));
            else if (step is RepoHousekeepingStep.CarryMoved)
                afterCarry = (h.Set().Count, h.JournalFiles().Contains("0000000001.carry"));
        };

        h.Set().Values.ShouldAllBe(s => s.Phase == JournalFilePhase.Lost && s.TransactionId == tx.Id);

        var result = await h.RunToCompletionAsync(h.Due);

        beforeCarry.ShouldBe([(2, true, false), (2, true, false)]);
        afterCarry.ShouldBe((0, true));

        // Named for the time of the L, not for the time of the run, and in the record format: the adds and the deletions of the transaction.
        string name = h.LostFiles().ShouldHaveSingleItem();

        name.ShouldBe(LostName(tx.Id, lostTime));
        h.ReadLost(name).ShouldBe([JournalLine.Add(tx.Added[0]), JournalLine.Add(tx.Added[1]), JournalLine.Delete(deleted)]);

        // From here on the lost file is the transaction: nothing of it is carried, and nothing of it is in memory. Its files are indeterminate,
        // so they stay where they are.
        (result.LostFilesWritten, result.CarryLines).ShouldBe((1, 0));
        (h.Journal.TransactionCount, h.Set().Count).ShouldBe((0, 0));
        h.Read().Lines.ShouldBeEmpty();
        (h.WhereIs(tx.Added[0]), h.WhereIs(tx.Added[1]), h.WhereIs(deleted)).ShouldBe(("files", "files", "files"));

        // The reading of when it became lost is kept: the wait before its resolution is measured from it.
        h.Journal.TryGetLostTimestamp(tx.Id, out _).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lost_WhoseLostFileIsThereUnderEitherExtension_IsWrittenAlready(bool isReported)
    {
        await using var h = await CreateAsync();
        var tx = await h.LostAsync(adds: 1);
        var other = h.CreateFile();

        // A run that was interrupted, or an instance that had lost the lock, wrote it. What it holds is not looked at.
        string name = h.WriteLost(tx.Id, h.UtcNow, isReported, JournalLine.Add(other));

        h.Time.Advance(2 * Second);
        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesWritten, result.LostFilesAlreadyWritten).ShouldBe((0, 1));
        h.LostFiles().ShouldBe([name]);
        h.ReadLost(name).ShouldBe([JournalLine.Add(other)]);

        // The lines are consumed and the files leave the set all the same: the lost file is the transaction.
        (h.Set().Count, h.Journal.TransactionCount).ShouldBe((0, 0));
        h.Read().Lines.ShouldBeEmpty();
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
    }

    [TestMethod]
    public async Task Lost_IsWrittenOnce_UnderRepeatedRuns()
    {
        await using var h = await CreateAsync();
        var tx = await h.LostAsync(adds: 1);
        var lostTime = h.UtcNow;

        // Three runs that each get as far as moving their lost files into place, and no further.
        for (int i = 0; i < 3; i++)
        {
            h.Time.Advance(TimeSpan.FromMinutes(1));
            h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);

            await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(h.Due));
            h.LostFiles().ShouldBe([LostName(tx.Id, lostTime)]);
        }

        h.Run.StepHook = null;
        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesWritten, result.LostFilesAlreadyWritten).ShouldBe((0, 1));
        h.LostFiles().ShouldBe([LostName(tx.Id, lostTime)]);
        h.ReadLost(h.LostFiles()[0]).ShouldBe([JournalLine.Add(tx.File)]);

        // The temporary files that the interrupted runs left are gone, and so is everything that they read.
        h.JournalFiles().ShouldBe(["0000000004.carry", "0000000005.log"]);
    }

    [TestMethod]
    public async Task Lost_WithNoAddAndNoDeletion_HasNothingToResolve_AndNoLostFile()
    {
        await using var h = await CreateAsync();

        // The engine writes no line for a transaction that added and deleted nothing, so such lines are those of something else: here a
        // segment that was left above the active one.
        h.WriteSegment(2, JournalSegmentLine.Staged(Tx(60)), JournalSegmentLine.Lost(Tx(60), h.UtcNow));
        await h.OpenAsync(adds: 1);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.HasCut, result.LostFilesWritten, result.LostFilesAlreadyWritten).ShouldBe((true, 0, 0));
        h.LostFiles().ShouldBeEmpty();
        h.Read().Lines.ShouldNotContain(l => l.Transaction == Tx(60));
        h.JournalFiles().ShouldBe(["0000000002.carry", "0000000003.log"]);
    }

    // The table of 7.1: unfinished in memory at the cut

    [TestMethod]
    public async Task UnfinishedInMemoryAtTheCut_NotStaged_Staged_AndBeingRolledBack_IsCopiedIntoTheCarryAsItIs()
    {
        await using var h = await CreateAsync();
        var open = await h.OpenAsync(adds: 1, h.CreateFile());
        var staged = await h.StagedAsync(adds: 1);

        // A rollback that could not remove its group: it has its U and no E, and stays in memory.
        var rollingBack = await h.OpenAsync(adds: 1);
        using var held = h.HoldGroup(rollingBack.File);

        (await h.Journal.RollbackAsync(rollingBack.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        var before = h.Read().Lines;
        var result = await h.RunToCompletionAsync(h.Due);

        // The first step tried the rollback again, and the group is still held.
        (result.RollbacksFinished, result.RollbacksUnfinished, result.UnfinishedCarried).ShouldBe((0, 1, 3));

        // Every line as it was, in the order it was written. A deletion of a transaction that is not staged means nothing yet.
        h.CarryLines().ShouldBe(before);
        (h.Kinds(open), h.Kinds(staged), h.Kinds(rollingBack)).ShouldBe(("A", "AS", "AU"));
        (h.Journal.TransactionCount, h.Set().Count).ShouldBe((3, 3));
        h.LostFiles().ShouldBeEmpty();
        h.WaitingFiles().ShouldBeEmpty();

        // A run that finds the same lines again, and nothing new, has nothing to consume.
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();

        // Each finishes in the new segment, and the next run reads the carried lines and the finishing line together.
        h.Journal.TryBeginAttempt(staged.Transaction).ShouldBe(JournalAttemptResult.Started);
        (await h.Journal.CommitAsync(staged.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Journal.RollbackAsync(open.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        held.Dispose();

        var next = await h.RunToCompletionAsync(h.Due);

        (next.RollbacksFinished, next.Committed, next.Ended, next.UnfinishedCarried, next.CarryLines).ShouldBe((1, 1, 2, 0, 0));
        (h.Journal.TransactionCount, h.Set().Count).ShouldBe((0, 0));
        h.Read().Lines.ShouldBeEmpty();
        (h.WhereIs(open.File), h.WhereIs(staged.File), h.WhereIs(rollingBack.File)).ShouldBe(("gone", "files", "gone"));
    }

    // The table of 7.1: unfinished and not in memory

    [TestMethod]
    public async Task UnfinishedAndNotInMemory_AStagedOneIsWrittenAsLostWithTheCurrentTime_AndOneThatIsNotStagedIsCarriedWithUAndEnteredAsARollback()
    {
        await using var h = await CreateAsync();
        var (notStaged, staged, rollingBack) = (Tx(50), Tx(51), Tx(52));
        var (f1, f2, f3) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

        // The lines of an instance that had lost the lock, in a segment that it created above the owner's active one. None of them was
        // confirmed. Their groups are there, as if they had been.
        JournalSegmentLine[] stale =
        [
            JournalSegmentLine.Add(notStaged, f1),
            JournalSegmentLine.Add(staged, f2),
            JournalSegmentLine.Staged(staged),
            JournalSegmentLine.Add(rollingBack, f3),
            JournalSegmentLine.RollingBack(rollingBack),
        ];

        h.WriteSegment(2, stale);
        h.Time.Advance(TimeSpan.FromMinutes(5));

        // The stale segment by itself makes no run due, since nothing in memory says that it is there. The next line of the owner does.
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();

        var own = await h.OpenAsync(adds: 1);
        var result = await h.RunToCompletionAsync(h.Due);

        (result.HasCut, result.AbandonedMadeLost, result.AbandonedRolledBack, result.LostFilesWritten, result.CarryNumber).ShouldBe((true, 1, 2, 1, 2));

        // The staged one is lost as of now: nobody knows whether its database commit happened.
        string lost = h.LostFiles().ShouldHaveSingleItem();

        lost.ShouldBe(LostName(staged, h.UtcNow));
        h.ReadLost(lost).ShouldBe([JournalLine.Add(f2)]);

        // The two that were never staged are carried as rollbacks, the first with the U that it lacked, and are in memory with their files.
        h.CarryLines().Where(l => l.Transaction != own.Id).ShouldBe(
        [
            JournalSegmentLine.Add(notStaged, f1),
            JournalSegmentLine.Add(rollingBack, f3),
            JournalSegmentLine.RollingBack(rollingBack),
            JournalSegmentLine.RollingBack(notStaged),
        ]);

        var set = h.Set();

        (set[f1].TransactionId, set[f1].Phase, set[f3].TransactionId, set[f3].Phase).ShouldBe((notStaged, JournalFilePhase.RollingBack, rollingBack, JournalFilePhase.RollingBack));
        set.ContainsKey(f2).ShouldBeFalse();

        // Nothing was removed by the run that found them: the first step of the next run finishes the rollbacks.
        (h.WhereIs(f1), h.WhereIs(f2), h.WhereIs(f3)).ShouldBe(("files", "files", "files"));

        var next = await h.RunToCompletionAsync(h.Due);

        (next.RollbacksFinished, next.Ended).ShouldBe((2, 2));
        (h.WhereIs(f1), h.WhereIs(f2), h.WhereIs(f3)).ShouldBe(("gone", "files", "gone"));
        h.Read().Lines.ShouldAllBe(l => l.Transaction == own.Id);
        h.Set().Keys.ShouldBe([own.File]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnfinishedAndNotInMemory_AStagedOne_WhoseLostFileAnInterruptedRunWrote_IsFoundWrittenAlready_UnderWhateverTimeItHas(bool isReported)
    {
        await using var h = await CreateAsync();
        var staged = Tx(51);
        var file = h.CreateFile();

        h.WriteSegment(2, JournalSegmentLine.Add(staged, file), JournalSegmentLine.Staged(staged));
        await h.OpenAsync(adds: 1);

        // A run writes the lost file, with its own time, since the transaction has no L line, and is interrupted before its carry is in place.
        var firstTime = h.UtcNow;

        h.CrashAt(RepoHousekeepingStep.FilesMovedIntoPlace);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(h.Due));
        h.Run.StepHook = null;

        h.LostFiles().ShouldBe([LostName(staged, firstTime)]);

        if (isReported)
        {
            var lost = h.Directory.LostDirectory;
            File.Move(lost.CombineFile(LostName(staged, firstTime), PathOptions.None).PathExport, lost.CombineFile(LostName(staged, firstTime, true), PathOptions.None).PathExport);
        }

        // The run after it is made at another time. It reads the same lines, and the time that it would give the transaction is its own.
        h.Time.Advance(TimeSpan.FromMinutes(5));

        var next = await h.RunToCompletionAsync(h.Due);

        // It finds the lost file written already, under the time that the file has and under either extension: one transaction, one lost file.
        (next.AbandonedMadeLost, next.LostFilesWritten, next.LostFilesAlreadyWritten).ShouldBe((1, 0, 1));
        h.LostFiles().ShouldBe([LostName(staged, firstTime, isReported)]);
        h.ReadLost(h.LostFiles()[0]).ShouldBe([JournalLine.Add(file)]);

        // The lines are consumed: the lost file is the transaction, and no later run writes another.
        h.Read().Lines.ShouldNotContain(l => l.Transaction == staged);

        h.Time.Advance(TimeSpan.FromMinutes(5));
        await h.RolledBackAsync(adds: 1);
        await h.RunToCompletionAsync(h.Due);

        h.LostFiles().ShouldBe([LostName(staged, firstTime, isReported)]);
    }

    // The table of 7.1: a C and no other line

    [TestMethod]
    public async Task LateCommit_ReadsEveryLostFileOfItsTransactionAsCommitted_AndDeletesThem_AndCarriesTheCUntilNoneIsLeft()
    {
        await using var h = await CreateAsync();
        var (first, second) = (h.CreateFile(), h.CreateFile());
        var tx = await h.LostAsync(adds: 1, first);
        var lostTime = h.UtcNow;

        h.Time.Advance(2 * Second);
        (await h.RunToCompletionAsync(h.Due)).LostFilesWritten.ShouldBe(1);

        // A second lost file of the same transaction under another time, as an instance that had lost the lock leaves one, and reported.
        string reported = h.WriteLost(tx.Id, lostTime.AddMinutes(1), isReported: true, JournalLine.Add(tx.File), JournalLine.Delete(second));

        h.LostFiles().ShouldBe([LostName(tx.Id, lostTime), reported]);

        // The commit arrives after a run has written the lost file and consumed the lines: a C and no other line.
        await h.CommitLateAsync(tx);
        var commitTime = h.UtcNow;

        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe(("C", true));
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        (result.LateCommits, result.LateCommitsCarried, result.LostFilesReadAsCommitted, result.LostFilesDeleted, result.FilesRemoved).ShouldBe((1, 1, 2, 2, 2));

        // Both files are read as the committed transaction: its deletions are carried out, and its add is a file.
        (h.WhereIs(first), h.WhereIs(second), h.WhereIs(tx.File)).ShouldBe(("gone", "gone", "files"));
        h.LostFiles().ShouldBeEmpty();

        // The C was written into the carry before the lost files were deleted, and the note is forgotten once they are.
        h.CarryLines().ShouldBe([JournalSegmentLine.Committed(tx.Id, commitTime)]);
        (h.Journal.IsLateCommitNoted(tx.Id), h.Journal.TryGetLostTimestamp(tx.Id, out _)).ShouldBe((false, false));

        // No lost file of the transaction is left, so the next run drops the line.
        var next = await h.RunToCompletionAsync(h.Due);

        (next.LateCommits, next.LateCommitsCarried, next.LostFilesReadAsCommitted).ShouldBe((1, 0, 0));
        h.CarryLines().ShouldBeEmpty();
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public async Task LateCommit_WhoseDeletionsTheCutOffDoesNotRelease_HasThemFiledAsWaiting_AtTheTimeOfItsC()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 0, deleted);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.Time.Advance(TimeSpan.FromMinutes(1));

        await h.CommitLateAsync(tx);
        var commitTime = h.UtcNow;

        // The deletion is in force from the time of the C, and the run has no cut-off.
        var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (result.LostFilesReadAsCommitted, result.DeletionsFiled, result.LostFilesDeleted).ShouldBe((1, 1, 1));
        h.WhereIs(deleted).ShouldBe("files");
        h.LostFiles().ShouldBeEmpty();
        h.WaitingFiles().ShouldBe([WaitingName(commitTime, 2)]);
        h.ReadWaiting(h.WaitingFiles()[0]).ShouldBe([JournalLine.Delete(deleted)]);
    }

    [TestMethod]
    public async Task LateCommit_WhoseLostFileCannotBeDeleted_IsCarried_AndTheFileIsNotReadAgain_ButOnlyDeleted()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        h.Time.Advance(2 * Second);
        await h.RunToCompletionAsync(h.Due);
        await h.CommitLateAsync(tx);
        h.Time.Advance(2 * Second);

        string name = h.LostFiles().ShouldHaveSingleItem();
        bool isHeld = true;

        // Something holds the lost file.
        h.Run.StepHook = (step, file) =>
        {
            if (step is RepoHousekeepingStep.LostFileDeleting && isHeld)
                throw new IOException("Something holds the file.");
        };

        var result = await h.RunToCompletionAsync(h.Due);

        (result.LostFilesReadAsCommitted, result.LostFilesDeleted, result.LostFilesNotDeleted, result.FilesRemoved).ShouldBe((1, 0, 1, 1));
        (h.WhereIs(deleted), h.Run.FilesLeftAfterActing).ShouldBe(("gone", 1));
        h.LostFiles().ShouldBe([name]);

        // The C is carried, so the file is not mistaken for a lost transaction again, and a resolution goes on skipping the transaction.
        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe(("C", true));

        // The next run does not read the file again: it was acted on while a carry came into place. It only tries the deletion.
        var second = await h.RunToCompletionAsync(h.Due);

        (second.HasCut, second.LostFilesReadAsCommitted, second.LostFilesNotDeleted, second.DeletionLines, h.Kinds(tx)).ShouldBe((true, 0, 1, 0, "C"));

        isHeld = false;
        var third = await h.RunToCompletionAsync(h.Due);

        (third.LostFilesReadAsCommitted, third.LostFilesDeleted, h.Run.FilesLeftAfterActing).ShouldBe((0, 1, 0));
        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe(("C", false));
        h.LostFiles().ShouldBeEmpty();

        await h.RunToCompletionAsync(h.Due);
        h.Kinds(tx).ShouldBe(string.Empty);
    }

    [TestMethod]
    public async Task LateCommit_WhoseLostFileCannotBeRead_IsCarried_AndEveryRunTriesAgainUntilTheFileCanBeRead()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        h.Time.Advance(2 * Second);
        await h.RunToCompletionAsync(h.Due);
        await h.CommitLateAsync(tx);
        h.Time.Advance(2 * Second);

        string name = h.LostFiles().ShouldHaveSingleItem();
        bool isHeld = true;

        // Something holds the lost file without sharing reads.
        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.LostFileOpening && isHeld)
                throw new IOException("Something holds the file.");
        };

        var result = await h.RunToCompletionAsync(h.Due);

        // Nothing of it was acted on, and it stays. The run consumes all the same: the C is carried, so the file is not mistaken for a lost
        // transaction, and a resolution goes on skipping the transaction.
        (result.UnreadableLostFiles, result.LostFilesReadAsCommitted, result.LateCommitsCarried, result.FilesRemoved, result.LostFilesDeleted).ShouldBe((1, 0, 1, 0, 0));
        (h.WhereIs(deleted), h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe(("files", "C", true));
        h.LostFiles().ShouldBe([name]);

        // The line is one that a run can act on, so every run cuts and tries the file again.
        var again = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (again.HasCut, again.UnreadableLostFiles, h.Kinds(tx)).ShouldBe((true, 1, "C"));

        isHeld = false;
        var read = await h.RunToCompletionAsync(h.Due);

        (read.LostFilesReadAsCommitted, read.LostFilesDeleted, read.FilesRemoved, h.WhereIs(deleted)).ShouldBe((1, 1, 1, "gone"));
        h.LostFiles().ShouldBeEmpty();

        await h.RunToCompletionAsync(h.Due);
        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe((string.Empty, false));
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public async Task LateCommit_WhoseLineIsDropped_IsForgottenOnceTheCarryIsInPlace_AlsoByARunThatIsStoppedBeforeItsEnd()
    {
        await using var h = await CreateAsync();
        var tx = await h.LostAsync(adds: 1);

        await h.CommitLateAsync(tx);
        h.Time.Advance(2 * Second);

        // The first run carries the C. The second finds no lost file of the transaction, and leaves the C out of its carry.
        await h.RunToCompletionAsync(h.Due);
        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe(("C", true));

        // It is stopped once its carry is in place, before it has deleted anything.
        h.CrashAt(RepoHousekeepingStep.CarryMoved);
        await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(h.Due));
        h.Run.StepHook = null;

        // The journal holds no line of the late commit, and no note of one either: a note never outlives its line.
        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id), h.Journal.TryGetLostTimestamp(tx.Id, out _)).ShouldBe((string.Empty, false, false));
    }

    [TestMethod]
    public async Task LateCommit_WhoseLostFileIsDamaged_DoesNotActOnALineOfIt_AndLeavesItForAResolution()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 0, deleted);

        h.Time.Advance(2 * Second);
        await h.RunToCompletionAsync(h.Due);

        // Damage in the lost file: content that a write cut short by a crash cannot explain.
        string name = h.LostFiles().ShouldHaveSingleItem();
        var file = h.Directory.LostDirectory.CombineFile(name, PathOptions.None);

        File.WriteAllBytes(file.PathExport, [.. RecordContent(JournalLine.Delete(deleted)), .. "garbage\n"u8, .. RecordContent(JournalLine.Delete(deleted))[^39..]]);

        await h.CommitLateAsync(tx);
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        // A line that parses is not thereby a line that was written, so nothing is removed on the strength of the file.
        (result.LateCommits, result.DamagedLostFiles, result.LostFilesReadAsCommitted, result.FilesRemoved, result.LateCommitsCarried).ShouldBe((1, 1, 0, 0, 0));
        h.WhereIs(deleted).ShouldBe("files");
        h.LostFiles().ShouldBe([name]);

        // The commit does not answer for it: the line is dropped and the note forgotten, so that a resolution puts the file to the database.
        (h.Kinds(tx), h.Journal.IsLateCommitNoted(tx.Id)).ShouldBe((string.Empty, false));
    }

    // Deletions of files that are being added

    [TestMethod]
    public async Task Deletion_OfAFileThatAnUnfinishedTransactionAdded_WaitsForOneThatIsNotStagedOrStaged_AndNotForOneThatIsLost()
    {
        await using var h = await CreateAsync();
        var open = await h.OpenAsync(adds: 1);
        var staged = await h.StagedAsync(adds: 1);
        var lost = await h.LostAsync(adds: 1);

        // A deletion never waits on an add when it is recorded: one commit deletes three files whose adding transactions are unfinished.
        await h.CommittedAsync(adds: 0, open.File, staged.File, lost.File);
        h.Time.Advance(2 * Second);

        var result = await h.RunToCompletionAsync(h.Due);

        // The files of a lost transaction are in the set until the carry is in place, which stops a resolution from asking about them and
        // stops nothing else: the deletion of one is carried out. The two whose add is not finished are carried as P lines.
        (result.WaitingForAdd, result.FilesRemoved, result.CarriedDeletions, result.LostFilesWritten).ShouldBe((2, 1, 2, 1));
        (h.WhereIs(open.File), h.WhereIs(staged.File), h.WhereIs(lost.File)).ShouldBe(("files", "files", "gone"));
        h.ReleasedDeletions().Order().ShouldBe(new[] { open.File, staged.File }.Order());

        // Nothing for a run to act on until an add has finished, which appends a line.
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();

        // The deletion wins whatever the order of the two commits: the staged transaction commits, adds only, and a run follows.
        h.Journal.TryBeginAttempt(staged.Transaction).ShouldBe(JournalAttemptResult.Started);
        (await h.Journal.CommitAsync(staged.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Journal.RollbackAsync(open.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        var next = await h.RunToCompletionAsync(h.Due);

        (next.HasCut, next.FilesRemoved, next.FilesAlreadyGone, next.CarriedDeletions).ShouldBe((true, 1, 1, 0));
        (h.WhereIs(open.File), h.WhereIs(staged.File)).ShouldBe(("gone", "gone"));
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Deletion_WhoseFilesLockIsNotHadInTime_IsCarried_AndEveryRunTriesAgain()
    {
        // A run that takes a file's lock only if it is free.
        await using var h = await CreateAsync(new RepoHousekeepingOptions { FileLockWait = TimeSpan.Zero });
        var (busy, free) = (h.CreateFile(), h.CreateFile());

        await h.CommittedAsync(adds: 0, busy, free);
        h.Time.Advance(2 * Second);

        RepoRunStepsResult first, second;

        // Something holds the lock of one of the files for longer than the run waits, as a variant pipeline can.
        using (await h.Owner.FileLocks.LockAsync(busy))
        {
            first = await h.RunToCompletionAsync(h.Due);
            second = await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        // Nothing of the file was looked at. The deletion was released and is not finished, so it is a P line, and one that any run acts on.
        (first.BusyFiles, first.FilesRemoved, first.CarriedDeletions).ShouldBe((1, 1, 1));
        (second.HasCut, second.BusyFiles, second.CarriedDeletions).ShouldBe((true, 1, 1));
        (h.WhereIs(busy), h.WhereIs(free)).ShouldBe(("files", "gone"));
        h.ReleasedDeletions().ShouldBe([busy]);

        // With the lock free, a run with no cut-off finds the file still readable and takes nothing away; one with a cut-off carries it out.
        var third = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (third.HasCut, third.NotReleased, h.WhereIs(busy)).ShouldBe((true, 1, "files"));
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        var fourth = await h.RunToCompletionAsync(h.Due);

        (fourth.HasCut, fourth.FilesRemoved, h.WhereIs(busy)).ShouldBe((true, 1, "gone"));
        h.ReleasedDeletions().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task RunWithNoCutOff_OverCarriedDeletions_FreesWhatReadersHadAlreadyLost_AndTakesNoReadableFileAway()
    {
        var h = await CreateAsync();

        try
        {
            var (marked, retained, readable) = (h.CreateFile(), h.CreateFile(), h.CreateFile());

            // As runs with a cut-off left them: one group could not be moved and has the marker, one was moved and not destroyed, and one
            // waited for another transaction's add, which has since committed, so that its file is still readable.
            h.Owner.Groups.TryWriteDeletedMarker(marked).ShouldBeTrue();
            h.MoveToRetained(retained);

            h.WriteCarry(
                h.ActiveSegmentNumber,
                JournalSegmentLine.ReleasedDeletion(marked),
                JournalSegmentLine.ReleasedDeletion(retained),
                JournalSegmentLine.ReleasedDeletion(readable));

            h = await h.RestartAsync();

            (h.WhereIs(marked), h.WhereIs(retained), h.WhereIs(readable)).ShouldBe(("files, marked", "retained", "files"));

            // The table of the plan's 7.4 for a carried line, the column of a run with no cut-off: the move is tried again, the group in the
            // retained directory is deleted, and the line of the readable file is carried forward again.
            var result = await h.RunToCompletionAsync(RepoRunCutOff.None);

            (result.HasCut, result.FilesRemoved, result.NotReleased, result.CarriedDeletions).ShouldBe((true, 2, 1, 1));
            (h.WhereIs(marked), h.WhereIs(retained), h.WhereIs(readable)).ShouldBe(("gone", "gone", "files"));
            h.ReleasedDeletions().ShouldBe([readable]);

            (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

            // The column of a run with a cut-off: the deletion is carried out.
            var withCutOff = await h.RunToCompletionAsync(h.Due);

            (withCutOff.FilesRemoved, h.WhereIs(readable)).ShouldBe((1, "gone"));
            h.ReleasedDeletions().ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Run_WhoseTemporaryFileOfReleasedDeletionsHoldsDamage_Fails_WithNothingConsumed()
    {
        // Four deletions are held before they are written out to a temporary file.
        await using var h = await CreateAsync(new RepoHousekeepingOptions { CarriedLineBufferSize = 4 });
        var files = h.CreateFiles(10);

        await h.CommittedAsync(adds: 0, files);
        h.Time.Advance(2 * Second);

        // Damage in the file between the reading, which wrote it, and the deletions, which read it back: the one temporary file in the record
        // format, since the other is the carry.
        h.At(RepoHousekeepingStep.InputRead, () =>
        {
            foreach (var file in h.Directory.Directory.GetChildFiles().Where(f => f.Name.EndsWith(".tmp", StringComparison.Ordinal)))
            {
                byte[] start = new byte[JournalRecordFormat.Header.Length];

                using (var stream = new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);

                if (start.AsSpan().SequenceEqual(JournalRecordFormat.Header))
                    File.AppendAllText(file.PathExport, "garbage\n");
            }
        });

        var result = await h.RunAsync(h.Due);

        // Read by its well-formed lines, the file would leave out deletions that were released, and the carry would be written without them.
        (result.Outcome, result.FilesRemoved, result.CarryNumber, h.Owner.IsLockHeld).ShouldBe((RepoRunStepsOutcome.Failed, 0, null, true));
        result.Error.ShouldBeOfType<InvalidDataException>();
        files.ShouldAllBe(f => h.WhereIs(f) == "files");

        // The run removed what it had written, and the next one reads the same input.
        h.JournalFiles().ShouldBe(["0000000001.log", "0000000002.log"]);
        h.Run.StepHook = null;

        var next = await h.RunToCompletionAsync(h.Due);

        (next.FilesRemoved, next.CarryLines).ShouldBe((10, 0));
        files.ShouldAllBe(f => h.WhereIs(f) == "gone");
    }

    // The first step

    [TestMethod]
    public async Task Run_EndsAsLostATransactionThatHasBeenStagedForLongerThanTheLongestDatabaseCommit_AndWritesItsLostFileInTheSameRun()
    {
        await using var h = await CreateAsync();
        var old = await h.AttemptingAsync(adds: 1);

        // The longest database commit is 30 minutes unless the options say otherwise.
        h.Time.Advance(TimeSpan.FromMinutes(31));

        var young = await h.StagedAsync(adds: 1);
        var result = await h.RunToCompletionAsync(h.Due);

        // Always lost, never rolled back: an attempt may be in flight. The L is appended by the first step, before the run decides whether it
        // cuts, so the same run reads it.
        (result.EndedOverAge, result.HasCut, result.LostFilesWritten, result.UnfinishedCarried).ShouldBe((1, true, 1, 1));
        (old.Transaction.State, young.Transaction.State).ShouldBe((JournalTransactionState.Lost, JournalTransactionState.Staged));

        h.LostFiles().ShouldBe([LostName(old.Id, h.UtcNow)]);
        (h.Kinds(old), h.Kinds(young)).ShouldBe((string.Empty, "AS"));
        (h.WhereIs(old.File), h.Set().Count).ShouldBe(("files", 1));

        // The attempt that was in flight returns: a late commit, which the next run finds by its C.
        await h.CommitLateAsync(old);
        h.Time.Advance(2 * Second);

        var next = await h.RunToCompletionAsync(h.Due);

        (next.LateCommits, next.LostFilesReadAsCommitted, next.LostFilesDeleted).ShouldBe((1, 1, 1));
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_ThatCuts_RemovesTheTemporaryFilesAndWhatIsLeftOverInTheJournalDirectory_AndARunThatDoesNotCutLooksAtNeither()
    {
        await using var h = await CreateAsync();
        var journal = h.Directory.Directory;

        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(h.Due);

        // What an interrupted write of a carry, a lost file or a waiting file leaves, what is numbered at or below the carry that counts, and
        // two names that the repository did not write.
        string temporary = JournalTemporaryFile.GetNewFile(journal).Name;

        File.WriteAllText(journal.CombineFile(temporary, PathOptions.None).PathExport, "half a carry");
        File.WriteAllText(journal.CombineFile("notes.tmp", PathOptions.None).PathExport, "not the repository's");
        File.WriteAllText(journal.CombineFile("0000000001.txt", PathOptions.None).PathExport, "not the repository's");
        h.WriteSegment(1);

        string[] before = ["0000000001.carry", "0000000001.log", "0000000001.txt", "0000000002.log", temporary, "notes.tmp"];

        h.JournalFiles().ShouldBe(before.Order(StringComparer.Ordinal));

        // A run with nothing to consume does no I/O for the journal, so it removes nothing.
        var idle = await h.RunToCompletionAsync(h.Due);

        (idle.HasCut, idle.TemporaryFilesRemoved).ShouldBe((false, 0));
        h.JournalFiles().ShouldBe(before.Order(StringComparer.Ordinal));

        await h.CommittedAsync(adds: 1);
        var result = await h.RunToCompletionAsync(h.Due);

        // Names are parsed strictly: a name that the repository did not write is not acted on.
        (result.HasCut, result.TemporaryFilesRemoved).ShouldBe((true, 1));
        h.JournalFiles().ShouldBe(["0000000001.txt", "0000000002.carry", "0000000003.log", "notes.tmp"]);
    }

    // Whether a run cuts

    [TestMethod]
    public async Task Run_WithNothingToConsume_MakesNoCut_AndCostsNoIOForTheJournal()
    {
        await using var h = await CreateAsync();
        var steps = h.RecordSteps();
        RepoRunStepsResult result;

        // Nothing in the journal directory can be listed, created, renamed or deleted while the run is made.
        using (JournalTestSupport.DenyAccess(h.Directory.Directory))
            result = await h.RunAsync(h.Due);

        (result.Outcome, result.HasCut, result.CarryNumber, result.InputLines).ShouldBe((RepoRunStepsOutcome.Completed, false, null, 0));
        steps.ShouldBe([
            RepoHousekeepingStep.CheckedAndFinished, RepoHousekeepingStep.TempCleared, RepoHousekeepingStep.NothingToConsume,
            RepoHousekeepingStep.TouchesListed, RepoHousekeepingStep.TouchedGroupsTidied,
        ]);
        h.JournalFiles().ShouldBe(["0000000001.log"]);

        // The session goes on: the next transaction appends to the segment that was there.
        await h.CommittedAsync(adds: 1);
        (h.ActiveSegmentNumber, h.Owner.JournalSession!.IsEnded).ShouldBe((1, false));
    }

    [TestMethod]
    public async Task Run_Cuts_WhenTheActiveSegmentHoldsALine()
    {
        await using var h = await CreateAsync();

        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();

        // One line of a transaction that is not even finished.
        var open = await h.OpenAsync(adds: 1);
        var result = await h.RunToCompletionAsync(h.Due);

        (result.HasCut, result.InputLines, result.CarryLines).ShouldBe((true, 1, 1));
        h.Kinds(open).ShouldBe("A");
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);

        // The line is in the carry now, where no run can act on it, and the active segment holds none.
        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
        h.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);
    }

    [TestMethod]
    public async Task Run_Cuts_WhenTheCarryHoldsALineItCanActOn_AndNotForOneThatOnlyARunWithACutOffActsOn()
    {
        await using var h = await CreateAsync();
        var (stuck, readable) = (h.CreateFile(), h.CreateFile());

        await h.CommittedAsync(adds: 0, stuck);
        h.Time.Advance(2 * Second);

        // A group that cannot be moved: the deletion was released and is not finished.
        var held = h.HoldGroup(stuck);
        var first = await h.RunToCompletionAsync(h.Due);

        (first.StuckGroups, first.CarriedDeletions, h.WhereIs(stuck)).ShouldBe((1, 1, "files, marked"));
        h.ReleasedDeletions().ShouldBe([stuck]);

        // Every run tries it again, with or without a cut-off: readers have lost the file already.
        var second = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (second.HasCut, second.StuckGroups).ShouldBe((true, 1));
        h.ReleasedDeletions().ShouldBe([stuck]);

        held.Dispose();
        var third = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (third.HasCut, third.FilesRemoved, h.WhereIs(stuck)).ShouldBe((true, 1, "gone"));
        h.ReleasedDeletions().ShouldBeEmpty();
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        // A carried deletion of a file that is still readable: a deletion that waited for another transaction's add, which has since committed.
        // (Written as a run leaves it, into a carry above everything.)
        h.WriteCarry(h.ActiveSegmentNumber, JournalSegmentLine.ReleasedDeletion(readable));
        await using var next = await h.RestartAsync();

        var withoutCutOff = await next.RunToCompletionAsync(RepoRunCutOff.None);

        // The first run after a session start reads what the start carried. With no cut-off it takes no readable file away.
        (withoutCutOff.HasCut, withoutCutOff.NotReleased, next.WhereIs(readable)).ShouldBe((true, 1, "files"));
        next.ReleasedDeletions().ShouldBe([readable]);

        // From then on a run with no cut-off has nothing to act on, and makes no cut. One with a cut-off carries the deletion out.
        (await next.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();

        var withCutOff = await next.RunToCompletionAsync(next.Due);

        (withCutOff.HasCut, withCutOff.FilesRemoved, next.WhereIs(readable)).ShouldBe((true, 1, "gone"));
        next.ReleasedDeletions().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Run_Cuts_WhenAWaitingFileIsDue_ByTheCutOffAndTheDayFoldersThatTheJournalHoldsInMemory()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();

        await h.CommittedAsync(adds: 0, deleted);
        var commitTime = h.UtcNow;

        // Filed, since the run has no cut-off.
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).WaitingFilesWritten.ShouldBe(1);
        h.WaitingDays().ShouldBe([commitTime.Date]);

        h.Time.Advance(TimeSpan.FromDays(3));

        // No cut-off, and a cut-off of a day before the folder: nothing is due, no folder is opened, and no cut is made.
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).HasCut.ShouldBeFalse();
        (await h.RunToCompletionAsync(RepoRunCutOff.At(commitTime.AddDays(-1)))).HasCut.ShouldBeFalse();

        // A cut-off on the day of the folder: the run cuts, opens the folder and checks each name's time.
        var early = await h.RunToCompletionAsync(RepoRunCutOff.At(commitTime));

        (early.HasCut, early.WaitingFilesNotDue, early.EarliestNotDueTime, early.WaitingFilesRead, h.WhereIs(deleted)).ShouldBe((true, 1, commitTime, 0, "files"));

        var due = await h.RunToCompletionAsync(RepoRunCutOff.At(commitTime.AddSeconds(1)));

        (due.HasCut, due.WaitingFilesRead, due.WaitingFilesDeleted, due.FilesRemoved, due.DayFoldersRemoved).ShouldBe((true, 1, 1, 1, 1));
        h.WhereIs(deleted).ShouldBe("gone");
        h.WaitingFiles().ShouldBeEmpty();
        h.WaitingDays().ShouldBeEmpty();

        (await h.RunToCompletionAsync(h.Due)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Run_AfterASessionStart_CutsForWhatTheStartCarried_AndNotForAnEmptyJournal()
    {
        await using var first = await CreateAsync();
        var deleted = first.CreateFile();

        await first.CommittedAsync(adds: 0, deleted);
        first.Time.Advance(2 * Second);

        // The owner stops before any run. The next one's session start does the reading of a run and none of its acting.
        await using var second = await first.RestartAsync();

        second.WhereIs(deleted).ShouldBe("files");
        second.JournalFiles().ShouldBe(["0000000001.carry", "0000000002.log"]);

        var result = await second.RunToCompletionAsync(second.Due);

        (result.HasCut, result.Committed, result.FilesRemoved, second.WhereIs(deleted)).ShouldBe((true, 1, 1, "gone"));

        // A session start that carried nothing leaves nothing for a run.
        await using var third = await second.RestartAsync();
        (await third.RunToCompletionAsync(third.Due)).HasCut.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Run_UnderABackupPolicy_MakesTheFirstStep_AndNoCut()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        owners.AttachPolicyOnDisk();

        await using var owner = owners.NewOwner();
        await owner.OpenAsync(create: false);

        var run = new RepoHousekeeping(owner, owners.Time);
        var transaction = owner.Journal.Begin();

        await RepoOwnerTestHarness.AddAsync(owner, transaction);

        string[] files = [.. owners.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];
        var result = await run.RunStepsAsync(RepoRunCutOff.Everything);

        (result.Outcome, result.HasBackupPolicy, result.HasCut, result.MadeItsSteps).ShouldBe((RepoRunStepsOutcome.BackupNotConfigured, true, false, true));

        // No cut: the journal has the files that it had, the carry of the session start and the segment of the session.
        files.ShouldBe(["0000000001.carry", "0000000002.log"]);
        owners.Layout.Journal.Directory.GetChildFiles().Select(f => f.Name).ShouldBe(files, ignoreOrder: true);
    }

    // The transaction whose ID spells the number.
    private static JournalTransactionId Tx(int number) => new((ulong)number);
}
