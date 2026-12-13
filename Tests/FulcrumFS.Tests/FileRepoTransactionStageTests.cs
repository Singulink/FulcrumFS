using FulcrumFS.Journal;
using static FulcrumFS.FileRepoTransactionTestHarness;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// The contract of the stage form of the public transaction, rebuilt from the version 2 tests of the staged transaction (FileRepoStagedTransactionTests)
// where a case still applies: the stage and its commit, report and rollback, what a stage leaves the transaction able to do, and how a stage ends
// when the transaction is rolled back or disposed under it. The journal and the groups on disk are the evidence.
//
// The version 2 cases that no longer apply: the staged transaction as an object of its own, with its own adds and its own commit (version 3 stages
// the transaction itself, which hands out a stage); the marker files and renames of a staging (it is a line of the shared journal); and the
// cleaner's handling of a staging that was left (a run ends it as lost after the longest database commit time, which the RepoTransaction tests cover).
[PrefixTestClass]
public sealed class FileRepoTransactionStageTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Stage_ThenCommit_CommitsTheAddsAndTheDeletionsTogether_AndTheTransactionIsUsedForTheNextBatch()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, DeletedFileRemoval.AtCommit);
        var deleted = await CommittedFileAsync(repo);
        await using var transaction = await repo.BeginTransactionAsync();

        var added = await AddAsync(transaction);
        await transaction.DeleteAsync(deleted);
        var journal = JournalOf(transaction);

        var stage = await transaction.StageAsync();
        (journal.State, owners.StateInJournal(journal)).ShouldBe((JournalTransactionState.Staged, JournalReadState.Staged));
        FileRepoTestHarness.HasGroup(repo, deleted).ShouldBeTrue();

        await stage.CommitAsync();

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, added), FileRepoTestHarness.HasGroup(repo, deleted))
            .ShouldBe((JournalReadState.Committed, true, false));

        // The transaction is free for its next batch, which stages with a stage of its own.
        var next = await AddAsync(transaction);
        var nextStage = await transaction.StageAsync();
        nextStage.ShouldNotBeSameAs(stage);

        await nextStage.CommitAsync();
        FileRepoTestHarness.HasGroup(repo, next).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Stage_CalledAgainForTheSameStaging_ReturnsTheSameStage_AlsoThroughTheInterface()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, _) = await StagedWithStageAsync(repo);
        await using var _ = transaction;

        (await transaction.StageAsync()).ShouldBeSameAs(stage);
        (await ((IFileRepoTransaction)transaction).StageAsync()).ShouldBeSameAs(stage);
        stage.Stage.Public.ShouldBeSameAs(stage);
    }

    [TestMethod]
    public async Task Stage_OfATransactionThatACommitLeftStaged_HandsOutItsStage_WhichCommitsIt()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, file) = await StagedAsync(repo);
        await using var _ = transaction;
        var journal = JournalOf(transaction);

        var stage = await transaction.StageAsync();
        await stage.CommitAsync();

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((JournalReadState.Committed, true));
    }

    [TestMethod]
    public async Task WhileAStageIsOpen_TheTransactionsCommitsAddsAndDeletions_ThrowAnInvalidOperation_AndTheStageStillCommits()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var other = await CommittedFileAsync(repo);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        await using var _ = transaction;
        var journal = JournalOf(transaction);
        bool called = false;

        await ShouldBeRefusedAsync(() => transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        await ShouldBeRefusedAsync(() => transaction.CommitAsync(0, (_, _) =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        await ShouldBeRefusedAsync(() => transaction.CommitWithoutDatabaseAsync());
        await ShouldBeRefusedAsync(() => AddAsync(transaction));
        await ShouldBeRefusedAsync(() => transaction.DeleteAsync(other));
        await ShouldBeRefusedAsync(() => transaction.TryDeleteAsync(other));

        (called, journal.State).ShouldBe((false, JournalTransactionState.Staged));

        await stage.CommitAsync();
        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file), FileRepoTestHarness.HasGroup(repo, other)).ShouldBe((JournalReadState.Committed, true, true));

        static async Task ShouldBeRefusedAsync(Func<Task> call) => (await Should.ThrowAsync<InvalidOperationException>(call)).ShouldBeOfType<InvalidOperationException>();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stage_WhenTheLockCannotBeHadInTime_ThrowsTheStagingException_AndTheTransactionIsAsItWas(bool staged)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var file = await AddAsync(transaction);

        if (staged)
            await Should.ThrowAsync<DatabaseFailure>(() => transaction.CommitAsync(_ => throw new DatabaseFailure()));

        var journal = JournalOf(transaction);
        var state = journal.State;

        MakeIdle(owners, repo);
        var check = RepoOwnerTestHarness.HoldAt(repo.Owner, RepoOwnerStep.Probing);

        var ex = await Should.ThrowAsync<RepoTransactionStagingException>(() => transaction.StageAsync());

        ex.InnerException.ShouldBeOfType<TimeoutException>();
        (transaction.Transaction.EndReason, journal.State, FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((null, state, true));

        check.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => repo.Owner.HealthChecksActive);

        await (await transaction.StageAsync()).CommitAsync();
        owners.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task Stage_WithATokenCancelledBeforehand_ThrowsACancellation_AndStagesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await Should.ThrowAsync<OperationCanceledException>(() => transaction.StageAsync(new CancellationToken(canceled: true)));

        (journal.State, transaction.Transaction.EndReason).ShouldBe((JournalTransactionState.Open, null));
    }

    // The rollback of a stage, and the report of a failure

    [TestMethod]
    public async Task StageRollback_RemovesWhatTheStagingAdded_FinishesTheTransaction_AndALaterStageCommitIsRefused()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        await using var _ = transaction;
        var journal = JournalOf(transaction);

        await stage.RollbackAsync(TestContext.CancellationToken);

        (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe((false, JournalReadState.Ended));
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => stage.CommitAsync())).Reason.ShouldBe(RepoTransactionEndReason.RolledBack);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => AddAsync(transaction))).Reason.ShouldBe(RepoTransactionEndReason.RolledBack);

        // A rollback of what is finished does nothing.
        await stage.RollbackAsync(TestContext.CancellationToken);
        await transaction.RollbackAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ReportFailure_ThenRollbackOrDispose_ActsOnWhatTheClassifierSaid_AndOnlyAStagingThatMayHaveCommittedStillCommits(
        bool definite, bool dispose)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.IsDefiniteDatabaseCommitFailure = DatabaseFailure.IsDefinite);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        var journal = JournalOf(transaction);
        var reason = dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack;

        stage.ReportFailure(new DatabaseFailure(definite));

        if (dispose)
            await transaction.DisposeAsync();
        else
            await transaction.RollbackAsync(TestContext.CancellationToken);

        transaction.Transaction.EndReason.ShouldBe(reason);

        if (definite)
        {
            // Certainly not committed: the rollback removed the file, and no commit is honoured for the staging afterwards.
            (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe((false, JournalReadState.Ended));
            (await Should.ThrowAsync<RepoTransactionFinishedException>(() => stage.CommitAsync())).Reason.ShouldBe(reason);
        }
        else
        {
            // Unknown: the transaction is lost with its file kept, and a stage commit that still arrives commits it late.
            (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe((true, JournalReadState.Lost));

            await stage.CommitAsync();
            (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe((true, JournalReadState.Committed));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RollbackOrDispose_OfATransactionWhoseStageHadNoReport_MakesItLost_AndTheStageCommitsLate(bool dispose)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.IsDefiniteDatabaseCommitFailure = DatabaseFailure.IsDefinite);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        var journal = JournalOf(transaction);

        // The attempt that the stage noted may still be running: nothing reported its end.
        if (dispose)
            await transaction.DisposeAsync();
        else
            await transaction.RollbackAsync(TestContext.CancellationToken);

        (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe((true, JournalReadState.Lost));

        await stage.CommitAsync();
        owners.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task ReportFailure_ThenAnotherStage_TheRetryCommits()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        await using var _ = transaction;
        var journal = JournalOf(transaction);

        stage.ReportFailure(new DatabaseFailure());

        var retry = await transaction.StageAsync();
        retry.ShouldBeSameAs(stage);
        await retry.CommitAsync();

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((JournalReadState.Committed, true));
    }

    [TestMethod]
    public async Task ReportFailure_WithNoException_ThrowsTheArgumentException_AndOnAStagingThatHasEnded_DoesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, _) = await StagedWithStageAsync(repo);

        Should.Throw<ArgumentNullException>(() => stage.ReportFailure(null!)).ParamName.ShouldBe("exception");

        await transaction.DisposeAsync();
        stage.ReportFailure(new DatabaseFailure(definite: true));

        await stage.CommitAsync();
        transaction.Transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
    }

    [TestMethod]
    public async Task AStageThatCommitted_CannotCommitOrRollBackAgain()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        await using var _ = transaction;

        await stage.CommitAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => stage.CommitAsync())).ShouldBeOfType<InvalidOperationException>();
        (await Should.ThrowAsync<InvalidOperationException>(() => stage.RollbackAsync(TestContext.CancellationToken))).ShouldBeOfType<InvalidOperationException>();

        // Its report does nothing, and the file stays.
        stage.ReportFailure(new DatabaseFailure(definite: true));
        FileRepoTestHarness.HasGroup(repo, file).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AStageOfAnEarlierBatch_CannotRollTheNextBatchBack()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, _) = await StagedWithStageAsync(repo);
        await using var _ = transaction;

        await stage.CommitAsync();
        var next = await AddAsync(transaction);

        await Should.ThrowAsync<InvalidOperationException>(() => stage.RollbackAsync(TestContext.CancellationToken));
        (transaction.Transaction.EndReason, FileRepoTestHarness.HasGroup(repo, next)).ShouldBe((null, true));
    }

    // A batch with nothing in it

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EmptyBatch_TheStageCommitReturns_AlsoAfterTheTransactionWasRolledBackOrDisposed(bool endTheTransaction)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var transaction = await repo.BeginTransactionAsync();

        var stage = await transaction.StageAsync();
        transaction.Transaction.Journal.ShouldBeNull();

        if (endTheTransaction)
            await transaction.DisposeAsync();

        // A staging with nothing in it that a dispose of the transaction ended may have had its database commit: the call returns, and the
        // transaction stays finished.
        await stage.CommitAsync();
        transaction.Transaction.EndReason.ShouldBe(endTheTransaction ? RepoTransactionEndReason.Disposed : null);

        await transaction.DisposeAsync();
    }

    [TestMethod]
    public async Task EmptyBatch_AfterTheStageRolledItBack_TheStageCommitIsRefused()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();

        var stage = await transaction.StageAsync();
        await stage.RollbackAsync(TestContext.CancellationToken);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => stage.CommitAsync())).Reason.ShouldBe(RepoTransactionEndReason.RolledBack);
        transaction.Transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
    }
}
