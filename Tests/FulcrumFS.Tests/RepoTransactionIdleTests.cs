using FulcrumFS.Journal;

namespace FulcrumFS;

// A transaction that is not staged and through which no call is made for longer than the longest idle time (the plan's 5.4, decision 177): a run rolls
// it back, its later calls say so, and a call that is under way or a staging keeps it from that.
[PrefixTestClass]
public sealed class RepoTransactionIdleTests
{
    private const string IdleMessage = "The transaction was rolled back because it was idle for longer than the MaxTransactionIdleTime of the repository.";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task IdleForLongerThanTheLimit_IsRolledBackByARun_AndEveryLaterCallThrows(bool dispose)
    {
        await using var h = await CreateAsync();
        var (transaction, first) = await h.OpenTransactionAsync();
        var second = await RepoTransactionTestHarness.AddAsync(transaction);
        var deleted = new FileId(h.Repo.CreateExistingFile());
        await transaction.DeleteAsync(deleted);
        var journal = transaction.Journal!;

        // At the limit, and not over it.
        h.Repo.Time.Advance(Limit);
        (await h.RunAsync()).RolledBackAsIdle.ShouldBe(0);
        transaction.EndReason.ShouldBeNull();

        h.Repo.Time.Advance(Tick);
        var result = await h.RunAsync();

        // What it added is gone, what it deleted stays, and the same run has consumed its lines.
        (result.RolledBackAsIdle, result.EndedOverAge, result.RollbacksFinished, result.RollbacksUnfinished).ShouldBe((1, 0, 1, 0));
        (h.HasGroup(first), h.HasGroup(second), h.HasGroup(deleted)).ShouldBe((false, false, true));
        h.LinesOf(journal).ShouldBeEmpty();
        (h.Journal.TransactionCount, h.Journal.FileCount, h.Journal.HeldDeletionCount).ShouldBe((0, 0, 0));

        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Idle);
        await ShouldBeFinishedAsIdleAsync(transaction, deleted);

        // Ending it does nothing and does not throw, and the reason stays.
        if (dispose)
            await transaction.DisposeAsync();
        else
            (await transaction.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);

        await ShouldBeFinishedAsIdleAsync(transaction, deleted);
        (await h.RunAsync()).RolledBackAsIdle.ShouldBe(0);
        h.HasGroup(deleted).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ACallThatIsUnderWayForLongerThanTheLimit_KeepsTheTransaction_AndTheTimeBeginsWhenItEnds(bool isInJournal)
    {
        await using var h = await CreateAsync();

        // An add whose pipeline takes for ever is the first call of the transaction, which is not in the journal then, or a later one.
        var transaction = h.Begin();
        var earlier = isInJournal ? await RepoTransactionTestHarness.AddAsync(transaction) : null;
        (int EndedOverAge, int RolledBackAsIdle, JournalRollbacksResult Rollbacks) step = default;

        h.Factory.StepHook = (at, _) =>
        {
            if (at is RepoTransactionStep.AddPipelineCompleted)
            {
                h.Repo.Time.Advance(100 * Limit);
                step = h.RunFirstStepAsync().GetAwaiter().GetResult();
            }
        };

        var added = await RepoTransactionTestHarness.AddAsync(transaction);
        h.Factory.StepHook = null;

        step.ShouldBe((0, 0, new JournalRollbacksResult(IsOwner: true, 0, 0)));
        transaction.EndReason.ShouldBeNull();

        h.Repo.Time.Advance(Limit);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(0);
        h.HasGroup(added).ShouldBeTrue();

        h.Repo.Time.Advance(Tick);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(1);
        h.HasGroup(added).ShouldBeFalse();

        if (earlier is not null)
            h.HasGroup(earlier).ShouldBeFalse();

        await ShouldBeFinishedAsIdleAsync(transaction, added);
    }

    [TestMethod]
    [DataRow("Add")]
    [DataRow("AddThatFails")]
    [DataRow("Delete")]
    [DataRow("DeleteOfNoFile")]
    [DataRow("DeleteOfItsOwnAdd")]
    [DataRow("StagingThatIsRefused")]
    public async Task ACallThatEnds_StartsTheTimeAgain_WhateverItCameTo(string call)
    {
        await using var h = await CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());

        h.Repo.Time.Advance(Limit);

        switch (call)
        {
            case "Add":
                await RepoTransactionTestHarness.AddAsync(transaction);
                break;

            case "AddThatFails":
                await Should.ThrowAsync<ArgumentException>(async () =>
                    await transaction.AddAsync(new MemoryStream(), "no period", leaveOpen: false, RepoTransactionTestHarness.Pipeline));
                break;

            case "Delete":
                await transaction.DeleteAsync(existing);
                break;

            case "DeleteOfNoFile":
                (await transaction.TryDeleteAsync(FileId.CreateSequential())).ShouldBeFalse();
                break;

            case "DeleteOfItsOwnAdd":
                await transaction.DeleteAsync(file);
                break;

            default:
                await Should.ThrowAsync<OperationCanceledException>(async () => await transaction.StageAsync(new CancellationToken(true)));
                break;
        }

        h.Repo.Time.Advance(Limit);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(0);
        transaction.EndReason.ShouldBeNull();

        h.Repo.Time.Advance(Tick);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(1);
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Idle);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AStagedTransaction_IsNotRolledBackAsIdle_AndHasItsOwnLimit(bool hasStage)
    {
        await using var h = await CreateAsync();
        RepoTransaction transaction;
        FileId file;

        if (hasStage)
        {
            (transaction, file) = await h.OpenTransactionAsync();
            await transaction.StageAsync();
        }
        else
        {
            (transaction, file) = await h.StagedTransactionAsync();
        }

        h.Repo.Time.Advance(20 * Limit);
        var step = await h.RunFirstStepAsync();
        (step.EndedOverAge, step.RolledBackAsIdle, transaction.EndReason).ShouldBe((0, 0, null));

        h.Repo.Time.Advance(20 * Limit);
        step = await h.RunFirstStepAsync();
        (step.EndedOverAge, step.RolledBackAsIdle, transaction.EndReason).ShouldBe((1, 0, RepoTransactionEndReason.Lost));
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task ATransactionWithNothingInTheJournal_IsNeverIdle()
    {
        await using var h = await CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());

        // One that was never called, one whose last batch committed, and one that is staged with nothing in it.
        var unused = h.Begin();
        var (committed, _) = await h.OpenTransactionAsync();
        await committed.CommitWithoutDatabaseAsync();
        var staged = h.Begin();
        var stage = await staged.StageAsync();

        // Runs come by long after the time of each has passed, and find nothing of them to roll back.
        h.Repo.Time.Advance(Limit + Tick);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(0);
        h.Repo.Time.Advance(Limit + Tick);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(0);

        (unused.EndReason, committed.EndReason, staged.EndReason).ShouldBe((null, null, null));

        // Each is used as if no time had passed.
        await unused.DeleteAsync(existing);
        (await unused.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        await RepoTransactionTestHarness.AddAsync(committed);
        (await committed.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        staged.EndReason.ShouldBeNull();

        // Once one of them holds something again, its time runs from the end of the call that made it so.
        var file = await RepoTransactionTestHarness.AddAsync(committed);
        h.Repo.Time.Advance(Limit);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(0);
        h.Repo.Time.Advance(Tick);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(1);
        committed.EndReason.ShouldBe(RepoTransactionEndReason.Idle);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task AFirstAddThatIsUnderWay_WhenARunComesByAfterTheTimeOfTheTransaction_IsNotFinishedByIt()
    {
        await using var h = await CreateAsync();
        var transaction = h.Begin();

        // Its time is over, and no run has come by yet. The add comes first, and then the run.
        h.Repo.Time.Advance(2 * Limit);

        h.Factory.StepHook = (at, _) =>
        {
            if (at is RepoTransactionStep.AddPipelineCompleted)
                h.RunFirstStepAsync().GetAwaiter().GetResult().RolledBackAsIdle.ShouldBe(0);
        };

        var file = await RepoTransactionTestHarness.AddAsync(transaction);
        h.Factory.StepHook = null;

        (await transaction.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AnIdleTransaction_WhoseGroupCannotBeRemoved_IsFinishedForItsCaller_AndLeftForTheNextRun()
    {
        await using var h = await CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        h.Repo.Time.Advance(Limit + Tick);

        h.Owner.Groups.MovingHook = _ => throw new IOException("A reader holds a file of the group open.");
        var result = await h.RunAsync();

        (result.RolledBackAsIdle, result.RollbacksFinished, result.RollbacksUnfinished).ShouldBe((1, 0, 1));
        await ShouldBeFinishedAsIdleAsync(transaction, file);
        await transaction.DisposeAsync();

        // Counted once, by the run that rolled it back.
        h.Owner.Groups.MovingHook = null;
        result = await h.RunAsync();
        (result.RolledBackAsIdle, result.RollbacksFinished, result.RollbacksUnfinished).ShouldBe((0, 1, 0));
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task AnIdleTransaction_SaysSo_AlsoAfterItsSessionAndTheRepositoryHaveEnded()
    {
        await using var h = await CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();

        h.Repo.Time.Advance(Limit + Tick);
        (await h.RunFirstStepAsync()).RolledBackAsIdle.ShouldBe(1);

        await h.EndSessionAndTakeAgainAsync();
        await ShouldBeFinishedAsIdleAsync(transaction, file);

        await h.Owner.DisposeAsync();
        await ShouldBeFinishedAsIdleAsync(transaction, file);
        await transaction.DisposeAsync();
    }

    [TestMethod]
    public async Task IdleTransactions_AgainstRunsAndCallsAtTheSameTime_AreNeverRolledBackUnderACall()
    {
        // The clock runs so fast that a staging would be over any usual age before its flush has returned.
        await using var h = await CreateAsync(longestDatabaseCommit: TimeSpan.FromDays(100_000));
        using var stop = new CancellationTokenSource();

        // An add that has got its line into the journal has its transaction to its end: at each of its later steps the transaction is still open.
        int endedUnderACall = 0;

        h.Factory.StepHook = (step, transaction) =>
        {
            if (step is RepoTransactionStep.AddLineConfirmed or RepoTransactionStep.AddFilesMoved && transaction.Journal?.State is not JournalTransactionState.Open)
                Interlocked.Increment(ref endedUnderACall);
        };

        // Runs that come all the time, and a clock on which every pause between two calls can be over the limit.
        var runs = Task.Run(async () =>
        {
            int rolledBack = 0;

            while (!stop.IsCancellationRequested)
            {
                h.Repo.Time.Advance(Limit + Tick);
                rolledBack += (await h.RunFirstStepAsync()).RolledBackAsIdle;
            }

            return rolledBack;
        });

        int[] results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            int ended = 0;

            for (int i = 0; i < 25; i++)
            {
                var transaction = h.Begin();
                var files = new List<FileId>();

                try
                {
                    // An add that returns had its transaction to its end, so a group that it created is there when it does, or was removed after it.
                    for (int j = 0; j < 3; j++)
                        files.Add(await RepoTransactionTestHarness.AddAsync(transaction));

                    await transaction.CommitWithoutDatabaseAsync();
                    files.ShouldAllBe(f => h.HasGroup(f));
                }
                catch (RepoTransactionFinishedException ex)
                {
                    ex.Reason.ShouldBe(RepoTransactionEndReason.Idle);
                    ended += files.Count > 0 ? 1 : 0;

                    await transaction.DisposeAsync();
                }
            }

            return ended;
        })));

        await stop.CancelAsync();

        (await runs).ShouldBe(results.Sum());
        endedUnderACall.ShouldBe(0);
        await h.RunFirstStepAsync();
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
    }

    private static Task<RepoTransactionTestHarness> CreateAsync(TimeSpan? longestDatabaseCommit = null)
    {
        return RepoTransactionTestHarness.CreateAsync(journal: new JournalEngineOptions {
            LongestTransactionIdle = Limit,
            LongestDatabaseCommit = longestDatabaseCommit ?? TimeSpan.FromMinutes(30),
        });
    }

    // Every call that throws on a finished transaction says that it was idle, and the database commit is not run.
    private static async Task ShouldBeFinishedAsIdleAsync(RepoTransaction transaction, FileId file)
    {
        bool called = false;

        Func<Task>[] calls =
        [
            async () => await RepoTransactionTestHarness.AddAsync(transaction),
            async () => await transaction.DeleteAsync(file),
            async () => await transaction.TryDeleteAsync(file),
            async () => await transaction.StageAsync(),
            async () => await transaction.CommitWithoutDatabaseAsync(),
            async () => await transaction.CommitAsync(_ =>
            {
                called = true;
                return Task.CompletedTask;
            }),
        ];

        foreach (var call in calls)
        {
            var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(call);

            ex.Reason.ShouldBe(RepoTransactionEndReason.Idle);
            ex.Message.ShouldStartWith(IdleMessage);
        }

        called.ShouldBeFalse();
    }
}
