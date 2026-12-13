using FulcrumFS.Journal;

namespace FulcrumFS;

// What a process that stops at each point of a transaction leaves, and what the next owner makes of it.
//
// A stop is simulated: the work of the transaction is held up at a step hook, its instance is disposed, which gives the lock up, ends the session
// and appends nothing, as a stop does, and another instance takes the repository. What that instance finds is what a crash at that point leaves.
// The first instance is then let go, and what it does as an instance that is no longer the owner is checked too.
[PrefixTestClass]
public sealed class RepoTransactionCrashTests
{
    [TestMethod]
    public async Task Stop_BetweenTheLineOfAnAddAndItsGroup_TheNextOwnerRollsTheTransactionBack()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var gate = HoldAt(h, RepoTransactionStep.AddLineConfirmed);

        var add = Task.Run(() => RepoTransactionTestHarness.AddAsync(transaction));
        gate.WaitUntilReached();

        var journal = transaction.Journal!;
        var file = new FileId(h.AddsOf(journal)[^1]);

        // The line is on disk and the group is not: a file being added is listed before it exists.
        (h.KindsOf(journal), h.UnflushedLength()).ShouldBe(("A", 0));
        h.HasGroup(file).ShouldBeFalse();

        await h.Owner.DisposeAsync();

        await using (var next = await h.Repo.OpenNewOwnerAsync(create: false))
        {
            // Never staged, so nothing references the file: rolled back, with no question and nothing left behind.
            h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
            h.GroupCount().ShouldBe(0);
            RepoOwnerTestHarness.DrainNotices(next).ShouldHaveSingleItem().SessionStart!.Journal.TransactionsRolledBack.ShouldBe(1);
        }

        // The stale instance goes on. The other owner cleared the working directory, which holds no reservation of its own for this add, so the
        // add finds its files gone when it moves them, removes the group it had begun and fails. Nothing is left that no transaction lists.
        gate.Open();
        await Should.ThrowAsync<IOException>(() => add);
        h.GroupCount().ShouldBe(0);

        // The transaction ended with its session, and says so at its next call. The database commit is not run.
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.CommitAsync(_ => Task.CompletedTask)))
            .Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
    }

    [TestMethod]
    public async Task Stop_OnceTheFilesOfAnAddAreInTheGroup_TheNextOwnerRemovesTheGroup()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var gate = HoldAt(h, RepoTransactionStep.AddFilesMoved);

        var add = Task.Run(() => RepoTransactionTestHarness.AddAsync(transaction));
        gate.WaitUntilReached();

        var journal = transaction.Journal!;
        var file = new FileId(h.AddsOf(journal)[^1]);
        h.HasGroup(file).ShouldBeTrue();

        await h.Owner.DisposeAsync();

        await using (await h.Repo.OpenNewOwnerAsync(create: false))
        {
            h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
            h.HasGroup(file).ShouldBeFalse();
            h.TempEntries().ShouldBeEmpty();
        }

        // The stale add finds its files gone when it flushes them, and fails without creating anything.
        gate.Open();
        await Should.ThrowAsync<IOException>(() => add);
        h.HasGroup(file).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Stop_WithATransactionOpen_TheNextOwnerRollsItBack_AndItsDeletionsMeanNothing()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;

        await h.Owner.DisposeAsync();
        await using var next = await h.Repo.OpenNewOwnerAsync(create: false);

        h.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
        h.HasGroup(added).ShouldBeFalse();
        h.HasGroup(existing).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Stop_WhileTheDatabaseCommitRuns_TheNextOwnerHoldsTheTransactionAsLost_AndKeepsItsFiles()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;
        RepoOwner? next = null;

        // The stop comes while the database commit is in flight, and the commit lands.
        var result = await transaction.CommitAsync(async _ =>
        {
            await h.Owner.DisposeAsync();
            next = await h.Repo.OpenNewOwnerAsync(create: false);
        });

        await using (next)
        {
            // Staged and not committed, so nobody knows whether its database commit happened: the files stay as though it had committed its add
            // and not its deletion, until a run resolves the transaction against the database.
            h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
            h.AddsOf(journal).ShouldBe([added.Guid]);
            h.DeletionsOf(journal).ShouldBe([existing.Guid]);
            (h.HasGroup(added), h.HasGroup(existing)).ShouldBe((true, true));

            // The stale instance cannot take the lock, so its late commit fails, which was its one try: it touches nothing on disk and does not
            // throw.
            result.Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
            h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
        }
    }

    [TestMethod]
    public async Task Stop_OnceTheDatabaseCommitHasReturned_BeforeItsLineIsAppended_TheNextOwnerHoldsTheTransactionAsLost()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, added) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var gate = HoldAt(h, RepoTransactionStep.DatabaseCommitReturned);

        var commit = Task.Run(async () => await transaction.CommitAsync(_ => Task.CompletedTask));
        gate.WaitUntilReached();

        // The database holds the commit, and the journal still says staged.
        h.KindsOf(journal).ShouldBe("AS");
        await h.Owner.DisposeAsync();

        await using (await h.Repo.OpenNewOwnerAsync(create: false))
        {
            h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
            h.HasGroup(added).ShouldBeTrue();
        }

        gate.Open();
        (await commit).Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);
        h.HasGroup(added).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Stop_AfterACommit_LeavesTheCommittedTransactionAndTheFiles_AndARunCarriesItsDeletionOut()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, added) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;

        (await transaction.CommitAsync(_ => Task.CompletedTask)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        await h.Owner.DisposeAsync();

        await using var next = await h.Repo.OpenNewOwnerAsync(create: false);

        // A session start carries a committed transaction as it is, and acts on nothing of it: the deletion waits for a run.
        h.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
        h.AddsOf(journal).ShouldBe([added.Guid]);
        h.DeletionsOf(journal).ShouldBe([existing.Guid]);
        (h.HasGroup(added), h.HasGroup(existing)).ShouldBe((true, true));

        await using var after = RepoTransactionTestHarness.For(h.Repo, next);
        await after.RunAsync(RepoRunCutOff.Everything);

        (h.HasGroup(added), h.HasGroup(existing)).ShouldBe((true, false));
    }

    [TestMethod]
    public async Task Stop_DuringThePipelineOfAnAdd_LeavesOnlyAWorkingDirectory_WhichTheNextOwnerClears()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var transaction = h.Begin();
        var gate = HoldAt(h, RepoTransactionStep.AddPipelineCompleted);

        var add = Task.Run(() => RepoTransactionTestHarness.AddAsync(transaction));
        gate.WaitUntilReached();

        // Nothing but the working directory: no line and no group.
        h.TempEntries().Count.ShouldBe(1);
        h.Repo.ReadJournal().Lines.ShouldBeEmpty();
        h.GroupCount().ShouldBe(0);

        await h.Owner.DisposeAsync();

        await using (await h.Repo.OpenNewOwnerAsync(create: false))
            h.TempEntries().ShouldBeEmpty();

        // The dispose ended the transaction with the session (decision 155).
        gate.Open();
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => add)).Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        h.GroupCount().ShouldBe(0);
    }

    // Holds the work of a transaction up at a step until the returned gate is opened.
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
}
