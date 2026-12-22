using FulcrumFS.Journal;

namespace FulcrumFS;

// The adds and deletions of the journal, and the set of files being added (the plan's 5.3): the A line with its confirmed flush before the
// group is created, deletions held in memory and written out early past the threshold, an add that fails or is discarded, and what the set
// holds at each step.
[PrefixTestClass]
public sealed class JournalEngineAddTests
{
    [TestMethod]
    public async Task Begin_BeforeAnySessionWasStarted_Throws()
    {
        var h = new JournalEngineTestHarness();

        Should.Throw<InvalidOperationException>(() => h.Engine.Begin());
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task Begin_EntersTheTransactionInMemory_AndWritesNothing()
    {
        var h = await JournalEngineTestHarness.StartedAsync();

        var transaction = h.Engine.Begin();

        (transaction.State, transaction.IsFinished, transaction.Session).ShouldBe((JournalTransactionState.Open, false, h.Main.Session));
        transaction.TransactionId.IsDefault.ShouldBeFalse();
        (h.Engine.TransactionCount, h.Engine.FileCount, h.Engine.IsInMemory(transaction.TransactionId)).ShouldBe((1, 0, true));
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Add_AppendsItsLine_AndTheGroupIsCreatedOnlyOnceTheLineIsFlushedAndOwnershipConfirmedAfterIt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var events = new List<string>();
        var transaction = h.Engine.Begin();

        h.Main.Session!.StepHook = (step, _) =>
        {
            events.Add(step switch
            {
                JournalSessionStep.Appending => "append",
                JournalSessionStep.Flushing => "flush",
                JournalSessionStep.Flushed => "flushed",
                JournalSessionStep.OwnershipChecked => "checked",
                _ => "close",
            });
        };

        h.Main.Hold!.Checking = () => events.Add("check");

        var (result, file) = await h.Main.TryAddAsync(transaction, _ => events.Add("group"));

        // INVARIANT 2: a file being added is listed before it exists. The line is appended, flushed, and the instance is confirmed to be the
        // owner by a check that began after the flush, before anything is created.
        result.ShouldBe(JournalAddResult.Added);
        events.ShouldBe(["append", "flush", "flushed", "check", "checked", "group"]);

        h.LinesOf(transaction).ShouldBe([JournalSegmentLine.Add(transaction.TransactionId, file)]);
        h.StateOf(transaction).ShouldBe(JournalReadState.NotStaged);

        h.Engine.TryGetFileStatus(file, out var status).ShouldBeTrue();
        status.ShouldBe(new JournalFileStatus(transaction.TransactionId, JournalFilePhase.Open, IsReported: false, transaction.BeganTimestamp));
        (h.Engine.FileCount, transaction.State, transaction.HasLines).ShouldBe((1, JournalTransactionState.Open, true));
    }

    [TestMethod]
    public async Task Add_BetweenItsAppendAndItsConfirmation_HasItsFileInTheSet_AndNoGroup()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        (int Files, long Length, long Flushed, bool InSet)? atAppend = null;

        h.Engine.StepHook = (step, id) =>
        {
            if (step is JournalStep.AddAppended)
            {
                var segment = h.Main.ActiveSegment;
                atAppend = (h.Engine.FileCount, segment.Length, segment.FlushedLength, h.Main.FilesOf(id).Count is 1);
            }
        };

        var file = await h.Main.AddAsync(transaction);

        // The file entered the set in the hold that appended its line, and the line was not flushed yet.
        atAppend.ShouldNotBeNull();
        atAppend.Value.Files.ShouldBe(1);
        atAppend.Value.InSet.ShouldBeTrue();
        atAppend.Value.Flushed.ShouldBeLessThan(atAppend.Value.Length);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Add_WhoseFlushIsNotConfirmed_Fails_CreatesNothing_AndLeavesItsLineAndItsFileInTheSet(bool notOwner)
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var first = await h.Main.AddAsync(transaction);

        if (notOwner)
            h.Main.FailNextCheck();
        else
            h.Main.FailNextFlush();

        var (result, file) = await h.Main.TryAddAsync(transaction);

        // The add fails, and no group is created. The session has ended, whichever of the two it was, and the transaction with it.
        result.ShouldBe(JournalAddResult.SessionEnded);
        h.HasGroup(file).ShouldBeFalse();

        var session = h.Main.Session!;
        session.EndReason.ShouldBe(notOwner ? JournalSessionEndReason.LockGivenUp : JournalSessionEndReason.FlushFailed);
        (transaction.State, transaction.IsFinished).ShouldBe((JournalTransactionState.Open, true));

        // Nothing is taken back. The line stays, which is harmless: a file that is listed and has no group is treated as not there. And an
        // operation of an ended session changes nothing in the set.
        h.Kinds(transaction).ShouldBe("AA");
        h.Main.FilesOf(transaction).ShouldBe([first, file], ignoreOrder: true);
        h.HasGroup(first).ShouldBeTrue();

        // Every later operation on the transaction says that its session has ended, and changes nothing.
        (await h.Main.TryAddAsync(transaction)).Result.ShouldBe(JournalAddResult.SessionEnded);
        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        (h.Kinds(transaction), h.Engine.FileCount).ShouldBe(("AA", 2));

        // The next session start decides from the journal: the transaction was not staged, and is rolled back.
        var start = await h.Main.TakeAsync();

        (start.Abandoned, start.TransactionsRolledBack, start.RollbacksFinished).ShouldBe((1, 1, 1));
        (h.HasGroup(first), h.Engine.FileCount, transaction.State).ShouldBe((false, 0, JournalTransactionState.Abandoned));
        h.StateOf(transaction).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public async Task Add_WhoseAppendFails_Fails_AndNothingIsInTheSetOrTheJournal()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();

        h.Main.FailAppendsFrom(0);

        var (result, file) = await h.Main.TryAddAsync(transaction);

        result.ShouldBe(JournalAddResult.SessionEnded);
        (h.Main.Session!.EndReason, h.Engine.FileCount, h.HasGroup(file), transaction.HasLines).ShouldBe((JournalSessionEndReason.AppendFailed, 0, false, false));
        h.Read().Lines.ShouldBeEmpty();
        h.Main.Hold!.IsGivenUp.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Add_OfAFileThatAnUnfinishedTransactionIsAdding_Throws_AndAppendsNothing()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var first = h.Engine.Begin();
        var second = h.Engine.Begin();
        var file = await h.Main.AddAsync(first);

        await Should.ThrowAsync<InvalidOperationException>(async () => await h.Engine.AddAsync(second, file));

        h.Kinds(second).ShouldBe(string.Empty);
        h.Main.FilesOf(first).ShouldBe([file]);
        h.Main.Session!.IsEnded.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Add_AndDelete_OnAStagedTransaction_Throw_AndOnAFinishedOne_SayThatItHasEnded()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var staged = await h.Main.StagedAsync();
        var rolledBack = await h.Main.OpenAsync();

        (await h.Engine.RollbackAsync(rolledBack)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        await Should.ThrowAsync<InvalidOperationException>(async () => await h.Engine.AddAsync(staged, JournalEngineTestHarness.NewFile()));
        Should.Throw<InvalidOperationException>(() => h.Engine.Delete(staged, h.CreateExistingFile()));

        (await h.Engine.AddAsync(rolledBack, JournalEngineTestHarness.NewFile())).ShouldBe(JournalAddResult.TransactionEnded);
        h.Engine.Delete(rolledBack, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.TransactionEnded);

        (h.Kinds(staged), h.Kinds(rolledBack)).ShouldBe(("AS", "AUE"));
    }

    [TestMethod]
    public async Task Begin_InASessionThatHasEnded_GivesATransactionThatIsNotInMemory_AndWhoseOperationsFail()
    {
        var h = await JournalEngineTestHarness.StartedAsync();

        // A fault on another thread ends the session between a transaction's own take and its first call to the journal.
        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);

        var transaction = h.Engine.Begin();

        (h.Engine.TransactionCount, transaction.IsFinished).ShouldBe((0, true));
        (await h.Main.TryAddAsync(transaction)).Result.ShouldBe(JournalAddResult.SessionEnded);
        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        (await h.Engine.RollbackAsync(transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // Nothing was written, and nothing is in memory.
        h.Read().Lines.ShouldBeEmpty();
        (h.Engine.TransactionCount, h.Engine.FileCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Delete_IsHeldInMemory_AndWritesNothingUntilTheTransactionIsStaged()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        Guid a = h.CreateExistingFile(), b = h.CreateExistingFile();

        h.Engine.Delete(transaction, a).ShouldBe(JournalDeleteResult.Recorded);
        h.Engine.Delete(transaction, b).ShouldBe(JournalDeleteResult.Recorded);

        // A file that is deleted twice is simply held twice.
        h.Engine.Delete(transaction, a).ShouldBe(JournalDeleteResult.Recorded);

        (transaction.PendingDeletionCount, transaction.HasDeletions, transaction.HasLines).ShouldBe((3, true, false));
        h.Read().Lines.ShouldBeEmpty();
        (h.HasGroup(a), h.Engine.FileCount).ShouldBe((true, 0));

        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        var id = transaction.TransactionId;

        h.LinesOf(transaction).ShouldBe(
        [
            JournalSegmentLine.Delete(id, a),
            JournalSegmentLine.Delete(id, b),
            JournalSegmentLine.Delete(id, a),
            JournalSegmentLine.Staged(id),
        ]);

        // The deletions that the staging wrote stay in memory, for the removal at commit that works from them.
        transaction.PendingDeletionCount.ShouldBe(3);
    }

    [TestMethod]
    public async Task Deletions_PastTheThreshold_AreWrittenOutEarlyWithoutAFlush_AndDroppedFromMemory()
    {
        var h = await JournalEngineTestHarness.StartedAsync(new JournalEngineOptions { DeletionSpillThreshold = 3 });
        var transaction = h.Engine.Begin();
        var files = Enumerable.Range(0, 9).Select(_ => h.CreateExistingFile()).ToList();
        int appends = 0;
        int flushes = 0;

        h.Main.Session!.StepHook = (step, _) =>
        {
            appends += step is JournalSessionStep.Appending ? 1 : 0;
            flushes += step is JournalSessionStep.Flushing ? 1 : 0;
        };

        foreach (var file in files.Take(8))
            h.Engine.Delete(transaction, file).ShouldBe(JournalDeleteResult.Recorded);

        // The fourth and the eighth deletion each passed the threshold, and each was one append of the four held by then. Nothing was flushed:
        // the D lines of a transaction that is not staged mean nothing.
        (appends, flushes, transaction.PendingDeletionCount, transaction.HasLines).ShouldBe((2, 0, 0, true));
        h.Kinds(transaction).ShouldBe("DDDDDDDD");
        h.StateOf(transaction).ShouldBe(JournalReadState.NotStaged);

        h.Engine.Delete(transaction, files[8]).ShouldBe(JournalDeleteResult.Recorded);
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        // The staging wrote the one that was still in memory with its S, in one append, and its confirmed flush covers every line before it.
        (appends, flushes, transaction.PendingDeletionCount).ShouldBe((3, 1, 1));

        var id = transaction.TransactionId;
        h.LinesOf(transaction).ShouldBe([.. files.Select(f => JournalSegmentLine.Delete(id, f)), JournalSegmentLine.Staged(id)]);

        var segment = h.Main.ActiveSegment;
        segment.FlushedLength.ShouldBe(segment.Length);
    }

    [TestMethod]
    public async Task Deletions_WrittenOutEarly_WhoseAppendFails_EndTheSession()
    {
        var h = await JournalEngineTestHarness.StartedAsync(new JournalEngineOptions { DeletionSpillThreshold = 1 });
        var transaction = h.Engine.Begin();

        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        h.Main.FailAppendsFrom(0);

        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);

        (h.Main.Session!.EndReason, transaction.IsFinished).ShouldBe((JournalSessionEndReason.AppendFailed, true));
        h.Read().Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Deletions_ThatTakeTheTotalOfAllTransactionsPastItsThreshold_AreWrittenOutByTheTransactionThatMakesThem_AndNoOther()
    {
        var h = await JournalEngineTestHarness.StartedAsync(new JournalEngineOptions { DeletionSpillThreshold = 3, TotalDeletionSpillThreshold = 5 });
        var first = await h.Main.OpenAsync(adds: 0, deletions: 3);
        var second = await h.Main.OpenAsync(adds: 0, deletions: 2);
        var third = h.Engine.Begin();

        // At the threshold, and not past it.
        h.Engine.HeldDeletionCount.ShouldBe(5);
        h.Read().Lines.ShouldBeEmpty();

        // The one deletion that takes the total past it is written out by the transaction that made it, although it is far below its own threshold.
        h.Engine.Delete(third, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        (third.PendingDeletionCount, third.WroteDeletionsOut, third.HasDeletions, h.Kinds(third)).ShouldBe((0, true, true, "D"));

        // So is every one after it, for as long as the others hold what they do, which they are left with.
        h.Engine.Delete(third, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        h.Kinds(third).ShouldBe("DD");
        (first.PendingDeletionCount, first.WroteDeletionsOut, second.PendingDeletionCount, second.WroteDeletionsOut).ShouldBe((3, false, 2, false));
        h.Engine.HeldDeletionCount.ShouldBe(5);

        // A transaction that holds some already writes all of its own out.
        h.Engine.Delete(second, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        (second.PendingDeletionCount, h.Kinds(second), h.Engine.HeldDeletionCount).ShouldBe((0, "DDD", 3));

        // That made room, so the next deletions are held again.
        h.Engine.Delete(third, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        h.Engine.Delete(second, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        (second.PendingDeletionCount, third.PendingDeletionCount, h.Engine.HeldDeletionCount).ShouldBe((1, 1, 5));

        // The threshold of one transaction holds as before.
        (await h.Engine.RollbackAsync(second)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        h.Engine.HeldDeletionCount.ShouldBe(4);
        h.Engine.Delete(first, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);
        (first.PendingDeletionCount, h.Kinds(first), h.Engine.HeldDeletionCount).ShouldBe((0, "DDDD", 1));
    }

    [TestMethod]
    public async Task HeldDeletions_LeaveTheTotalOnce_HoweverTheirTransactionEnds()
    {
        var h = await JournalEngineTestHarness.StartedAsync();

        // Staged, a transaction still holds them, for the removal at its commit, and it goes on holding them once it is committed: but then it is no
        // longer one of the open transactions that the total is of.
        var committed = await h.Main.StagedAsync(deletions: 2);
        h.Engine.HeldDeletionCount.ShouldBe(2);
        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (committed.PendingDeletionCount, h.Engine.HeldDeletionCount).ShouldBe((2, 0));

        // Rolled back: not staged, with lines and with none, and staged.
        var open = await h.Main.OpenAsync(adds: 1, deletions: 3);
        var lineless = await h.Main.OpenAsync(adds: 0, deletions: 4);
        var staged = await h.Main.StagedAsync(deletions: 5);
        h.Engine.HeldDeletionCount.ShouldBe(12);

        await h.Engine.RollbackAsync(open);
        h.Engine.HeldDeletionCount.ShouldBe(9);
        await h.Engine.RollbackAsync(lineless);
        h.Engine.HeldDeletionCount.ShouldBe(5);
        await h.Engine.RollbackAsync(staged);
        h.Engine.HeldDeletionCount.ShouldBe(0);
        new[] { open, lineless, staged }.ShouldAllBe(t => t.State == JournalTransactionState.RolledBack && t.PendingDeletionCount == 0);

        // A rollback that is asked for again, and one that a run finishes, take nothing off twice.
        var other = await h.Main.OpenAsync(adds: 0, deletions: 1);
        await h.Engine.RollbackAsync(open);

        var stuck = await h.Main.OpenAsync(adds: 1, deletions: 2);
        h.Engine.HeldDeletionCount.ShouldBe(3);

        using (await h.Host.FileLocks.LockAsync(h.Main.FilesOf(stuck)[0]))
            (await h.Engine.RollbackAsync(stuck, cancellationToken: new CancellationToken(true))).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        h.Engine.HeldDeletionCount.ShouldBe(1);
        (await h.Engine.FinishRollbacksAsync()).Finished.ShouldBe(1);
        h.Engine.HeldDeletionCount.ShouldBe(1);

        // Lost, by a dispose with an outcome that is unknown and by a run. A late commit of it has them still, and takes nothing off twice.
        var lost = await h.Main.AttemptingAsync(deletions: 2);
        var overAge = await h.Main.StagedAsync(deletions: 3);
        (await h.Engine.RollbackAsync(lost)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        h.Engine.HeldDeletionCount.ShouldBe(4);

        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Engine.EndOverAgeStaged().ShouldBe(1);
        h.Engine.HeldDeletionCount.ShouldBe(1);

        (await h.Engine.CommitAsync(lost)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.Engine.ForgetLost([overAge.TransactionId]).ShouldBe(1);
        (lost.PendingDeletionCount, h.Engine.HeldDeletionCount).ShouldBe((2, 1));

        // Idle for too long.
        var idle = await h.Main.OpenAsync(adds: 1, deletions: 2);
        h.Engine.EndCall(idle);
        h.Time.Advance(h.Options.LongestTransactionIdle + TimeSpan.FromSeconds(1));
        h.Engine.RollBackIdle().ShouldBe(1);
        (idle.PendingDeletionCount, h.Engine.HeldDeletionCount).ShouldBe((0, 1));

        // With its session: the next session start ends every transaction in memory, and a deletion through one of an ended session is not counted.
        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);
        h.Engine.Delete(other, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);
        h.Engine.Delete(h.Engine.Begin(), h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);
        h.Engine.HeldDeletionCount.ShouldBe(1);

        await h.Main.TakeAsync();
        h.Engine.HeldDeletionCount.ShouldBe(0);
        await h.Engine.RollbackAsync(other);
        h.Engine.HeldDeletionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task HeldDeletions_WhoseWritingOutFails_StayInTheTotal_UntilTheNextSessionStart()
    {
        var h = await JournalEngineTestHarness.StartedAsync(new JournalEngineOptions { TotalDeletionSpillThreshold = 1 });
        var transaction = await h.Main.OpenAsync(adds: 0, deletions: 1);

        h.Main.FailAppendsFrom(0);
        h.Engine.Delete(transaction, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);

        (transaction.PendingDeletionCount, transaction.WroteDeletionsOut, h.Engine.HeldDeletionCount).ShouldBe((2, false, 2));
        h.Main.Session!.EndReason.ShouldBe(JournalSessionEndReason.AppendFailed);

        await h.Main.TakeAsync();
        h.Engine.HeldDeletionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task HeldDeletions_OfTransactionsThatDeleteAndEndAtTheSameTime_AreCountedExactly()
    {
        var h = await JournalEngineTestHarness.StartedAsync(new JournalEngineOptions { DeletionSpillThreshold = 7, TotalDeletionSpillThreshold = 20 });
        var file = h.CreateExistingFile();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (int i = 0; i < 60; i++)
            {
                var transaction = h.Engine.Begin();

                for (int j = 0; j < (worker + i) % 12; j++)
                    h.Engine.Delete(transaction, file).ShouldBe(JournalDeleteResult.Recorded);

                if (i % 2 is 0)
                {
                    await h.Engine.RollbackAsync(transaction);
                    continue;
                }

                (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
                (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
            }
        })));

        (h.Engine.TransactionCount, h.Engine.HeldDeletionCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task IsOwnUnstagedAdd_IsTrueOnlyForAFileOfTheTransactionsOwnUnstagedBatchInALiveSession()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var other = h.Engine.Begin();
        var own = await h.Main.AddAsync(transaction);
        var others = await h.Main.AddAsync(other);
        var existing = h.CreateExistingFile();

        h.Engine.IsOwnUnstagedAdd(transaction, own).ShouldBeTrue();
        h.Engine.IsOwnUnstagedAdd(transaction, others).ShouldBeFalse();
        h.Engine.IsOwnUnstagedAdd(transaction, existing).ShouldBeFalse();

        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        h.Engine.IsOwnUnstagedAdd(transaction, own).ShouldBeFalse();

        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);
        h.Engine.IsOwnUnstagedAdd(other, others).ShouldBeFalse();
    }

    [TestMethod]
    public async Task DiscardAdd_WhoseGroupIsGone_TakesTheFileOutOfTheSet_AndLeavesItsLine()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var kept = await h.Main.AddAsync(transaction);
        var discarded = await h.Main.AddAsync(transaction);

        // The transaction deletes a file that it added itself and has not staged: the group is removed at once, under the file's lock.
        var removal = await h.Host.RemoveGroupAsync(discarded, Timeout.InfiniteTimeSpan, default);
        h.Engine.DiscardAdd(transaction, discarded, removal).ShouldBe(JournalDiscardResult.Discarded);

        (removal, h.HasGroup(discarded)).ShouldBe((JournalGroupRemoval.Removed, false));
        h.Main.FilesOf(transaction).ShouldBe([kept]);
        (h.Kinds(transaction), transaction.HasDeletions).ShouldBe(("AA", false));

        // An add that failed before its group was created is settled the same way.
        var never = JournalEngineTestHarness.NewFile();
        (await h.Engine.AddAsync(transaction, never)).ShouldBe(JournalAddResult.Added);

        h.Engine.DiscardAdd(transaction, never, JournalGroupRemoval.NotFound).ShouldBe(JournalDiscardResult.Discarded);
        h.Main.FilesOf(transaction).ShouldBe([kept]);

        // The commit reports one file as added, and nothing of the discarded ones is left but their lines.
        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (h.Kinds(transaction), h.Engine.FileCount, h.HasGroup(kept)).ShouldBe(("AAASC", 0, true));
    }

    [TestMethod]
    public async Task FailedAdd_WhoseGroupIsStuck_StaysInTheSet_AndRecordsADeletion_SoThatACommitSendsItThroughARun()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var stuck = await h.Main.AddAsync(transaction);

        h.Host.SetStuck(stuck, true);

        var removal = await h.Host.RemoveGroupAsync(stuck, Timeout.InfiniteTimeSpan, default);
        h.Engine.DiscardAdd(transaction, stuck, removal).ShouldBe(JournalDiscardResult.DeletionRecorded);

        // The group could not be removed. The file stays in the set until its transaction is finished, and the transaction holds a deletion of
        // it.
        (removal, h.HasGroup(stuck)).ShouldBe((JournalGroupRemoval.Stuck, true));
        h.Main.FilesOf(transaction).ShouldBe([stuck]);
        (transaction.HasDeletions, transaction.PendingDeletionCount).ShouldBe((true, 1));

        (await h.Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        int checks = h.Main.Hold!.Checks;
        (await h.Engine.CommitAsync(transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // The commit holds a deletion, so its C was confirmed. The file left the set with the commit, and the journal lists the file as added
        // and as deleted by the same committed transaction, which a run carries out like any other deletion.
        h.Main.Hold.Checks.ShouldBe(checks + 1);
        (h.Engine.FileCount, h.Engine.TransactionCount, h.HasGroup(stuck)).ShouldBe((0, 0, true));

        var id = transaction.TransactionId;

        h.LinesOf(transaction).Select(l => (l.Kind, l.FileGuid)).ShouldBe(
        [
            (JournalSegmentLineKind.Add, stuck),
            (JournalSegmentLineKind.Delete, stuck),
            (JournalSegmentLineKind.Staged, Guid.Empty),
            (JournalSegmentLineKind.Committed, Guid.Empty),
        ]);

        h.StateOf(id).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task FailedAdd_WhoseGroupIsStuck_IsRemovedByTheRollbackOfItsTransaction_OrByARunAfterIt()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var good = await h.Main.AddAsync(transaction);
        var stuck = await h.Main.AddAsync(transaction);

        h.Host.SetStuck(stuck, true);
        h.Engine.DiscardAdd(transaction, stuck, await h.Host.RemoveGroupAsync(stuck, Timeout.InfiniteTimeSpan, default))
            .ShouldBe(JournalDiscardResult.DeletionRecorded);

        var rollback = await h.Engine.RollbackAsync(transaction);

        // The rollback took its files from the set, the stuck one among them, and could not remove that one either. The transaction stays in
        // memory as an unfinished rollback, with its U and no E and the file that is left.
        rollback.Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);
        (h.HasGroup(good), h.HasGroup(stuck), transaction.State).ShouldBe((false, true, JournalTransactionState.RollingBack));
        h.Main.FilesOf(transaction).ShouldBe([stuck]);
        h.Kinds(transaction).ShouldBe("AAU");

        h.Engine.TryGetFileStatus(stuck, out var status).ShouldBeTrue();
        status.Phase.ShouldBe(JournalFilePhase.RollingBack);

        // Whatever held the group lets go, and a run finishes the rollback.
        h.Host.SetStuck(stuck, false);

        var finished = await h.Engine.FinishRollbacksAsync();

        (finished.IsOwner, finished.Finished, finished.Unfinished).ShouldBe((true, 1, 0));
        (h.HasGroup(stuck), h.Engine.FileCount, h.Engine.TransactionCount, transaction.State).ShouldBe((false, 0, 0, JournalTransactionState.RolledBack));
        h.Kinds(transaction).ShouldBe("AAUE");
    }

    [TestMethod]
    public async Task DiscardAdd_OfAnEndedSession_ChangesNothingInTheSet()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var file = await h.Main.AddAsync(transaction);

        h.Main.Session!.End(JournalSessionEndReason.FlushFailed);

        h.Engine.DiscardAdd(transaction, file, JournalGroupRemoval.Removed).ShouldBe(JournalDiscardResult.SessionEnded);
        h.Engine.DiscardAdd(transaction, file, JournalGroupRemoval.Stuck).ShouldBe(JournalDiscardResult.SessionEnded);

        h.Main.FilesOf(transaction).ShouldBe([file]);
        transaction.HasDeletions.ShouldBeFalse();
    }

    [TestMethod]
    public async Task FailedAdd_OfAnEndedSession_LeavesTheEntryThatTheNewSessionMadeForTheSameTransactionsRollback()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = h.Engine.Begin();
        var first = await h.Main.AddAsync(transaction);
        var file = JournalEngineTestHarness.NewFile();
        JournalSessionStartResult start = default;

        // The add holds its file's lock, has appended its line, and its confirmed flush is under way when the session ends and the next
        // operation of the application starts a new one, in the same process.
        var fileLock = await h.Host.FileLocks.LockAsync(file);
        var firstSession = h.Main.Session!;

        h.Main.At(JournalSessionStep.Flushed, () =>
        {
            h.Main.Hold!.GiveUp();
            start = h.Main.TakeAsync().GetAwaiter().GetResult();
        });

        var result = await h.Engine.AddAsync(transaction, file);

        // The new session read both A lines and rolls the transaction back. It removed the first group, and could not have the lock of the file
        // whose add is still in flight, so that file is left in the set, in the entry of the new session.
        result.ShouldBe(JournalAddResult.SessionEnded);
        (start.Abandoned, start.TransactionsRolledBack, start.RollbacksUnfinished).ShouldBe((1, 1, 1));
        (firstSession.IsEnded, h.Main.Session!.IsEnded, h.HasGroup(first)).ShouldBe((true, false, false));

        h.Engine.TryGetFileStatus(file, out var status).ShouldBeTrue();
        (status.TransactionId, status.Phase).ShouldBe((transaction.TransactionId, JournalFilePhase.RollingBack));

        // The add of the ended session settles itself, as an add that failed does. It changes nothing in the set: the entry is the new session's.
        h.Engine.DiscardAdd(transaction, file, JournalGroupRemoval.NotFound).ShouldBe(JournalDiscardResult.TransactionEnded);
        h.Engine.TryGetFileStatus(file, out _).ShouldBeTrue();
        fileLock.Dispose();

        // A run finishes the rollback, now that the lock of the file is free.
        (await h.Engine.FinishRollbacksAsync()).Finished.ShouldBe(1);
        (h.Engine.FileCount, h.Engine.TransactionCount).ShouldBe((0, 0));
        h.StateOf(transaction).ShouldBe(JournalReadState.Ended);
    }
}
