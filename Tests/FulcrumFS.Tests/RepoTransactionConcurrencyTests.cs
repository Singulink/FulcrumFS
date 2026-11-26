using FulcrumFS.Journal;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// A dispose on another thread against the end of a database commit, and many transactions at once.
//
// A dispose that comes while the database commit runs does not wait for the transaction's lock, which the commit holds across the delegate: it leaves
// a request, and the commit makes the dispose once the delegate has ended. Each side writes its own flag and then reads the other's: the dispose
// leaves its request and looks at the flag of the database commit again, and the commit clears that flag and then looks for a request. So at least
// one of the two sees the other, wherever the dispose falls. The first four tests hold one side at each point between its write and its read and
// let the other go by; the fifth lets the two race.
[PrefixTestClass]
public sealed class RepoTransactionConcurrencyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_OnAnotherThread_WhileTheDatabaseCommitRuns_ReturnsAtOnce_AndIsMadeWhenTheDelegateHasEnded(bool throws)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var delegateEntered = NewSignal();
        var delegateMayEnd = NewSignal();

        var commit = StartCommit(transaction, delegateEntered, delegateMayEnd.Task, throws);
        await delegateEntered.Task.WaitAsync(RepoOwnerTestHarness.Timeout);

        // It does not wait for the database commit, which has not ended.
        await Task.Run(async () => await transaction.DisposeAsync()).WaitAsync(RepoOwnerTestHarness.Timeout);

        transaction.EndReason.ShouldBeNull();
        (journal.State, h.KindsOf(journal)).ShouldBe((JournalTransactionState.Staged, "AS"));

        delegateMayEnd.SetResult();
        await commit.WaitAsync(RepoOwnerTestHarness.Timeout);

        ShouldBeDisposedAsTheDatabaseCommitEnded(h, transaction, file, journal, throws);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_WhoseRequestComesAfterTheCommitHasLookedForOne_GoesOnAsAnyDispose(bool throws)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var delegateEntered = NewSignal();
        var delegateMayEnd = NewSignal();
        var disposeHeld = HoldAt(h, RepoTransactionStep.DisposeFoundDatabaseCommit);

        var commit = StartCommit(transaction, delegateEntered, delegateMayEnd.Task, throws);
        await delegateEntered.Task.WaitAsync(RepoOwnerTestHarness.Timeout);

        // The dispose finds the database commit running, and is held before it has left its request.
        var dispose = Task.Run(async () => await transaction.DisposeAsync());
        disposeHeld.WaitUntilReached();

        // Meanwhile the delegate ends and the commit goes all the way: it looks for a request and finds none.
        delegateMayEnd.SetResult();
        await commit.WaitAsync(RepoOwnerTestHarness.Timeout);
        transaction.EndReason.ShouldBeNull();

        // The dispose leaves its request, which nobody will look for, and looks at the flag again: the database commit is over, so it goes on
        // as any dispose does. Without that second look it would return here, and the object would be left usable.
        disposeHeld.Open();
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        ShouldBeDisposedAsTheDatabaseCommitEnded(h, transaction, file, journal, throws);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_WhoseRequestTheCommitFindsBeforeTheDisposeLooksAgain_IsMadeByTheCommit_AndOnce(bool throws)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var delegateEntered = NewSignal();
        var delegateMayEnd = NewSignal();
        var disposeHeld = HoldAt(h, RepoTransactionStep.DisposeRequested);

        var commit = StartCommit(transaction, delegateEntered, delegateMayEnd.Task, throws);
        await delegateEntered.Task.WaitAsync(RepoOwnerTestHarness.Timeout);

        // The dispose has left its request and is held before it looks at the flag again.
        var dispose = Task.Run(async () => await transaction.DisposeAsync());
        disposeHeld.WaitUntilReached();

        // The delegate ends, and the commit finds the request and makes the dispose.
        delegateMayEnd.SetResult();
        await commit.WaitAsync(RepoOwnerTestHarness.Timeout);
        ShouldBeDisposedAsTheDatabaseCommitEnded(h, transaction, file, journal, throws);

        // The dispose then finds the database commit over and goes on itself, which does nothing more.
        disposeHeld.Open();
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        ShouldBeDisposedAsTheDatabaseCommitEnded(h, transaction, file, journal, throws);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_ThatComesOnceTheCommitHasClearedItsFlag_WaitsForTheCommit_AndIsNotLeftAsARequest(bool throws)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var delegateEntered = NewSignal();
        var commitHeld = HoldAt(h, RepoTransactionStep.DatabaseCommitEnded);

        // The delegate ends at once. The commit has cleared its flag and is held before it looks for a request.
        var commit = StartCommit(transaction, delegateEntered, Task.CompletedTask, throws);
        commitHeld.WaitUntilReached();

        // A dispose that comes now finds no database commit running, so it waits for the transaction's lock, which the commit still holds. If
        // the commit looked for a request before it cleared its flag, this dispose would find the flag set, leave a request that nobody looks
        // for any more, and return at once.
        var dispose = Task.Run(async () => await transaction.DisposeAsync());

        (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMilliseconds(300)))).ShouldNotBeSameAs(dispose);
        transaction.EndReason.ShouldBeNull();

        commitHeld.Open();
        await commit.WaitAsync(RepoOwnerTestHarness.Timeout);
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        ShouldBeDisposedAsTheDatabaseCommitEnded(h, transaction, file, journal, throws);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_OnAnotherThread_RacingTheEndOfTheDatabaseCommit_IsNeverLost_AndNeverEndsTheTransactionWrongly(bool throws)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        int lostDisposes = 0;
        int wrongEndStates = 0;

        for (int i = 0; i < 300; i++)
        {
            var (transaction, file) = await h.OpenTransactionAsync();
            var journal = transaction.Journal!;
            var delegateEntered = NewSignal();
            var delegateMayEnd = NewSignal();
            int spins = (i % 50) * 20;

            var disposer = Task.Run(async () =>
            {
                await delegateEntered.Task;
                delegateMayEnd.SetResult();

                // So that the dispose lands at different points around the end of the delegate.
                for (int spin = 0; spin < spins; spin++)
                    Thread.SpinWait(1);

                await transaction.DisposeAsync();
            });

            await StartCommit(transaction, delegateEntered, delegateMayEnd.Task, throws).WaitAsync(RepoOwnerTestHarness.Timeout);
            await disposer.WaitAsync(RepoOwnerTestHarness.Timeout);

            if (transaction.EndReason is not RepoTransactionEndReason.Disposed)
                lostDisposes++;

            // Returned: committed, and the file stays. Threw a definite failure: rolled back, and the file goes.
            if (h.HasGroup(file) == throws || h.Journal.IsInMemory(journal.TransactionId))
                wrongEndStates++;
        }

        (lostDisposes, wrongEndStates).ShouldBe((0, 0));
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task ManyTransactionsInParallel_EachEndsAsItShould_AndNothingIsLeftInTheJournalsMemory()
    {
        const int Count = 32;

        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var existing = Enumerable.Range(0, Count).Select(_ => new FileId(h.Repo.CreateExistingFile())).ToArray();

        // Three adds and a deletion each. A third commit, a third fail definitely at their database commit and are disposed, a third roll back.
        var results = await Task.WhenAll(Enumerable.Range(0, Count).Select(i => Task.Run(async () =>
        {
            await using var transaction = h.Begin();
            var files = new List<FileId>();

            for (int k = 0; k < 3; k++)
                files.Add(await RepoTransactionTestHarness.AddAsync(transaction, $"content {i} {k}"));

            await transaction.DeleteAsync(existing[i]);

            switch (i % 3)
            {
                case 0:
                    await transaction.CommitAsync(_ => Task.CompletedTask);
                    return (Files: files, IsCommitted: true);

                case 1:
                    await Should.ThrowAsync<DatabaseFailure>(
                        async () => await transaction.CommitAsync(_ => Task.FromException(new DatabaseFailure(definite: true))));

                    return (Files: files, IsCommitted: false);

                default:
                    await transaction.RollbackAsync();
                    return (Files: files, IsCommitted: false);
            }
        })));

        foreach (var (files, isCommitted) in results)
        {
            foreach (var file in files)
                h.HasGroup(file).ShouldBe(isCommitted);
        }

        // No deletion was carried out. The journal reads without damage: each transaction that committed is committed in it, and every other
        // has ended.
        existing.ShouldAllBe(file => h.HasGroup(file));

        var reading = h.Repo.ReadJournal();
        int committed = results.Count(r => r.IsCommitted);

        reading.IsDamaged.ShouldBeFalse();
        reading.Transactions.Values.Count(s => s.State is JournalReadState.Committed).ShouldBe(committed);
        reading.Transactions.Values.Count(s => s.State is JournalReadState.Ended).ShouldBe(Count - committed);
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
        h.TempEntries().ShouldBeEmpty();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A commit on another thread whose database commit says when it has been entered, ends when it is allowed to, and then returns or throws a
    // failure that the classifier calls definite, which the caller of the commit catches.
    private static Task StartCommit(RepoTransaction transaction, TaskCompletionSource delegateEntered, Task delegateMayEnd, bool throws)
    {
        return Task.Run(async () =>
        {
            try
            {
                await transaction.CommitAsync(async _ =>
                {
                    delegateEntered.TrySetResult();
                    await delegateMayEnd;

                    if (throws)
                        throw new DatabaseFailure(definite: true);
                });
            }
            catch (DatabaseFailure)
            {
            }
        });
    }

    // Holds whichever thread reaches a step of the transaction until the returned gate is opened.
    private static RepoOwnerTestHarness.Gate HoldAt(RepoTransactionTestHarness h, RepoTransactionStep where)
    {
        var gate = new RepoOwnerTestHarness.Gate();

        h.Factory.StepHook = (step, _) =>
        {
            if (step == where)
                gate.Enter();
        };

        return gate;
    }

    // The dispose was made, by what the database commit came to: it returned, so the commit was made first and the file stays; or it threw a
    // definite failure, so the transaction was rolled back and the file is gone.
    private static void ShouldBeDisposedAsTheDatabaseCommitEnded(
        RepoTransactionTestHarness h, RepoTransaction transaction, FileId file, JournalTransaction journal, bool throws)
    {
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
        h.HasGroup(file).ShouldBe(!throws);
        h.KindsOf(journal).ShouldBe(throws ? "ASUE" : "ASC");
        (h.Journal.TransactionCount, h.Journal.FileCount).ShouldBe((0, 0));
    }
}
