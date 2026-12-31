using FulcrumFS.Journal;
using static FulcrumFS.FileRepoTransactionTestHarness;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// The contract of the commit and the rollback of the public transaction, rebuilt from the version 2 tests of the commit contract (CommitContractTests)
// where a case still applies: what the call throws and when, what a database commit that throws leaves, that nothing is thrown once the database
// commit has returned but the exception of a completion-failed handler, the calls on a finished transaction, and the rollback and the dispose by the
// state of the transaction. What the internal layer does in the journal for each of these is tested by the RepoTransaction tests; these look at the
// public boundary, with the journal and the groups on disk as the evidence until the public reads arrive.
//
// The version 2 cases that no longer apply: the commit marker, the rename of the journal file and the cleaner's view of a commit that threw (the
// journal is shared and written by lines, and a run reads its state); the indeterminate commit of a transaction that was disposed unstaged (a
// transaction that was never staged has no database commit that can have happened, so it is rolled back); and a commit that throws for a failure of
// its own after the database commit (it never does: it is committed late, and a late commit that fails is the completion-failed event).
[PrefixTestClass]
public sealed class FileRepoTransactionCommitTests
{
    public required TestContext TestContext { get; set; }

    // A commit around a database commit

    [TestMethod]
    public async Task Commit_RunsTheDatabaseCommitOnce_WithTheCallersToken_CommitsTheBatch_AndTheObjectIsUsedForTheNext()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var token = TestContext.CancellationToken;
        int calls = 0;

        var first = await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await transaction.CommitAsync(
            ct =>
            {
                calls++;
                ct.ShouldBe(token);
                owners.StateInJournal(journal).ShouldBe(JournalReadState.Staged);
                return Task.CompletedTask;
            },
            token);

        (calls, owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, first)).ShouldBe((1, JournalReadState.Committed, true));
        transaction.Transaction.Journal.ShouldBeNull();

        // The next batch is a transaction of its own in the journal.
        var second = await AddAsync(transaction);
        var next = JournalOf(transaction);
        next.TransactionId.ShouldNotBe(journal.TransactionId);

        await transaction.CommitAsync(_ =>
        {
            calls++;
            return Task.CompletedTask;
        });

        (calls, owners.StateInJournal(next), FileRepoTestHarness.HasGroup(repo, second)).ShouldBe((2, JournalReadState.Committed, true));
    }

    [TestMethod]
    public async Task CommitWithState_PassesTheStateAndTheToken_ToTheDatabaseCommit()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var token = TestContext.CancellationToken;
        object state = new();
        object? seen = null;

        await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await transaction.CommitAsync(
            state,
            (s, ct) =>
            {
                seen = s;
                ct.ShouldBe(token);
                return Task.CompletedTask;
            },
            token);

        seen.ShouldBeSameAs(state);
        owners.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task Commit_WithNothingInTheBatch_OnlyRunsTheDatabaseCommit_AndNeedsNeitherTheLockNorTheJournal()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        int calls = 0;

        EndSession(repo);
        using var away = FailTakes(repo);

        await transaction.CommitAsync(_ =>
        {
            calls++;
            return Task.CompletedTask;
        });

        await transaction.CommitWithoutDatabaseAsync();

        (calls, transaction.Transaction.EndReason, repo.Owner.IsLockHeld).ShouldBe((1, null, false));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_WhenTheLockCannotBeHadInTime_ThrowsTheStagingException_DoesNotRunTheDatabaseCommit_AndTheTransactionIsAsItWas(bool staged)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        var (transaction, file) = staged ? await StagedAsync(repo) : await OpenAsync(repo);
        await using var _ = transaction;
        var journal = JournalOf(transaction);
        var state = journal.State;
        bool called = false;

        // The instance has been idle, and the volume does not answer the ownership check it waits for within the access wait. Nothing has failed:
        // the session goes on.
        MakeIdle(owners, repo);
        var check = RepoOwnerTestHarness.HoldAt(repo.Owner, RepoOwnerStep.Probing);

        var ex = await Should.ThrowAsync<RepoTransactionStagingException>(() => transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        // The timeout of the wait is inside: the database commit can throw one of its own.
        ex.InnerException.ShouldBeOfType<TimeoutException>();
        (called, transaction.Transaction.EndReason, journal.State, FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((false, null, state, true));

        // The volume answers, and the same transaction commits.
        check.Open();
        await RepoOwnerTestHarness.WaitUntilAsync(() => repo.Owner.HealthChecksActive);

        await transaction.CommitAsync(_ => Task.CompletedTask);
        owners.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task AddOrDeletion_WhoseSessionEndsWhileItWaitsForTheLock_ThrowsThatTheTransactionIsFinished_AsACommitDoes()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        var existing = await CommittedFileAsync(repo);
        await using var transaction = await repo.BeginTransactionAsync();
        await AddAsync(transaction);

        // The instance has been idle, the ownership check that its next operation waits for fails, which ends the session, and the take that follows
        // cannot be made.
        MakeIdle(owners, repo);
        using var away = FailTakes(repo);
        RepoOwnerTestHarness.FailNextProbe(repo.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.TryDeleteAsync(existing));

        // What the wait came to is inside.
        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        ex.InnerException.ShouldBeOfType<TimeoutException>();

        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => AddAsync(transaction))).Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => transaction.CommitAsync(_ => Task.CompletedTask))).Reason
            .ShouldBe(RepoTransactionEndReason.SessionEnded);
    }

    [TestMethod]
    public async Task Add_WithAnExtensionThatIsNotValid_IsRefusedForIt_WhateverTheStateOfTheLock()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();

        // The lock cannot be had: an add that asked for it first would say that.
        EndSession(repo);
        using var away = FailTakes(repo);

        using var stream = new MemoryStream([1]);

        var ex = await Should.ThrowAsync<ArgumentException>(
            () => Start(() => transaction.AddAsync(stream, ".a/b", leaveOpen: true, FileProcessingPipeline.Empty)));

        ex.ParamName.ShouldBe("extension");
        transaction.Transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task Add_RefusedForATokenThatIsCancelledAlready_RaisesWhatIsQueued()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        int raised = 0;

        repo.SessionRestarted += (_, _) => raised++;

        // A session start that no operation has raised yet.
        EndSession(repo);
        await repo.Owner.EnsureLockAsync(TestContext.CancellationToken);
        await using var transaction = await repo.BeginTransactionAsync();
        raised.ShouldBe(0);

        await Should.ThrowAsync<OperationCanceledException>(() => AddAsync(transaction, cancellationToken: new CancellationToken(canceled: true)));

        raised.ShouldBe(1);
    }

    [TestMethod]
    public async Task Commit_WhoseDatabaseCommitThrows_RethrowsItsException_TheTransactionStaysStaged_AndTheNextCallCommits()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var failure = new DatabaseFailure();
        int calls = 0;

        var file = await AddAsync(transaction);
        var journal = JournalOf(transaction);

        (await Should.ThrowAsync<DatabaseFailure>(() => transaction.CommitAsync(_ =>
        {
            calls++;
            throw failure;
        }))).ShouldBeSameAs(failure);

        (journal.State, owners.StateInJournal(journal), transaction.Transaction.EndReason).ShouldBe((JournalTransactionState.Staged, JournalReadState.Staged, null));

        // The retry runs the database commit again and commits.
        await transaction.CommitAsync(_ =>
        {
            calls++;
            return Task.CompletedTask;
        });

        (calls, owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((2, JournalReadState.Committed, true));
    }

    [TestMethod]
    public async Task Commit_WhoseDatabaseCommitThrowsATimeout_RethrowsIt_AsItIs()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var failure = new TimeoutException("The database did not answer.");

        await AddAsync(transaction);

        // Not a staging exception: the database commit ran, and its own exception comes out.
        (await Should.ThrowAsync<TimeoutException>(() => transaction.CommitAsync(_ => throw failure))).ShouldBeSameAs(failure);
        JournalOf(transaction).State.ShouldBe(JournalTransactionState.Staged);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_WithATokenCancelledBeforeTheDatabaseCommit_ThrowsACancellation_DoesNotRunIt_AndTheCommitCanBeMadeAgain(bool staged)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, file) = staged ? await StagedAsync(repo) : await OpenAsync(repo);
        await using var _ = transaction;
        var journal = JournalOf(transaction);
        bool called = false;

        await Should.ThrowAsync<OperationCanceledException>(() => transaction.CommitAsync(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            new CancellationToken(canceled: true)));

        (called, transaction.Transaction.EndReason).ShouldBe((false, null));

        await transaction.CommitAsync(_ => Task.CompletedTask);
        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((JournalReadState.Committed, true));
    }

    [TestMethod]
    public async Task Commit_IgnoresItsToken_OnceTheDatabaseCommitHasReturned()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        using var cancellation = new CancellationTokenSource();

        await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await transaction.CommitAsync(
            _ =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            },
            cancellation.Token);

        owners.StateInJournal(journal).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task CallsOnTheTransaction_FromInsideItsDatabaseCommit_ThrowAnInvalidOperation_AndTheCommitIsMade()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var other = await CommittedFileAsync(repo);

        await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await transaction.CommitAsync(async _ =>
        {
            await ShouldBeRefusedAsync(() => transaction.CommitAsync(_ => Task.CompletedTask));
            await ShouldBeRefusedAsync(() => transaction.CommitAsync(0, (_, _) => Task.CompletedTask));
            await ShouldBeRefusedAsync(() => transaction.CommitWithoutDatabaseAsync());
            await ShouldBeRefusedAsync(() => transaction.StageAsync());
            await ShouldBeRefusedAsync(() => transaction.RollbackAsync());
            await ShouldBeRefusedAsync(() => AddAsync(transaction));
            await ShouldBeRefusedAsync(() => transaction.DeleteAsync(other));
            await ShouldBeRefusedAsync(() => transaction.TryDeleteAsync(other));
        });

        (owners.StateInJournal(journal), transaction.Transaction.EndReason).ShouldBe((JournalReadState.Committed, null));

        static async Task ShouldBeRefusedAsync(Func<Task> call) => (await Should.ThrowAsync<InvalidOperationException>(call)).ShouldBeOfType<InvalidOperationException>();
    }

    [TestMethod]
    public async Task Dispose_FromInsideTheDatabaseCommit_IsMadeOnceItReturns_AfterTheCommit()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var transaction = await repo.BeginTransactionAsync();

        var file = await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await transaction.CommitAsync(async _ => await transaction.DisposeAsync());

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((JournalReadState.Committed, true));
        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => AddAsync(transaction))).Reason.ShouldBe(RepoTransactionEndReason.Disposed);
    }

    // Nothing is thrown once the database commit has returned, but the exception of a completion-failed handler

    [TestMethod]
    public async Task AfterTheDatabaseCommit_TheLateCommitFails_TheCallReturns_AndRaisesTheEventOnce_WithTheRepositoryAsTheSender()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var raised = new List<(IFileRepo Sender, RepoTransactionCompletionFailureInfo Info)>();
        IDisposable? away = null;

        repo.TransactionCompletionFailed += (sender, info) => raised.Add((sender, info));

        var file = await AddAsync(transaction);
        var journal = JournalOf(transaction);

        // The session ends while the database commit runs, and the volume stays away for the whole access wait of the late commit's take.
        await transaction.CommitAsync(_ =>
        {
            EndSession(repo);
            away = FailTakes(repo);
            return Task.CompletedTask;
        });

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        info.TransactionId.ShouldBe(journal.TransactionId.ToString());
        info.Exception.ShouldNotBeNull();

        // The transaction is free for its next batch, which commits once the volume is back. The lost one keeps its file.
        away!.Dispose();
        await TakeLockAsync(repo);
        var next = await AddAsync(transaction);
        await transaction.CommitWithoutDatabaseAsync();

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file), FileRepoTestHarness.HasGroup(repo, next)).ShouldBe((JournalReadState.Lost, true, true));
        raised.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_ACompletionFailedHandlerThrows_ItsExceptionComesOut_AndUndoesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await CreateWithShortWaitAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var thrown = new InvalidOperationException("The handler failed.");
        IDisposable? away = null;

        repo.TransactionCompletionFailed += (_, _) => throw thrown;

        var file = await AddAsync(transaction);
        var journal = JournalOf(transaction);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => transaction.CommitAsync(_ =>
        {
            EndSession(repo);
            away = FailTakes(repo);
            return Task.CompletedTask;
        }));

        ex.ShouldBeSameAs(thrown);

        // The commit stands as a late commit that failed: the transaction is free for its next batch, and the file is kept.
        away!.Dispose();
        (transaction.Transaction.Journal, transaction.Transaction.EndReason).ShouldBe((null, null));
        await TakeLockAsync(repo);

        var next = await AddAsync(transaction);
        await transaction.CommitWithoutDatabaseAsync();

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file), FileRepoTestHarness.HasGroup(repo, next)).ShouldBe((JournalReadState.Lost, true, true));
    }

    [TestMethod]
    public async Task AfterTheDatabaseCommit_TheSessionEnds_TheCommitIsMadeLate_AndNothingIsRaised()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        int raised = 0;

        repo.TransactionCompletionFailed += (_, _) => raised++;

        var file = await AddAsync(transaction);
        var journal = JournalOf(transaction);

        await transaction.CommitAsync(_ =>
        {
            EndSession(repo);
            return Task.CompletedTask;
        });

        (raised, owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file), repo.Owner.IsLockHeld).ShouldBe((0, JournalReadState.Committed, true, true));
    }

    // The commit without a database commit

    [TestMethod]
    public async Task CommitWithoutDatabase_CommitsTheBatch_ButIsRefusedForAStagedTransaction()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var open = await repo.BeginTransactionAsync();

        var file = await AddAsync(open);
        var journal = JournalOf(open);

        await open.CommitWithoutDatabaseAsync();
        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((JournalReadState.Committed, true));

        // A staged transaction may have committed in the database: only a commit around a database commit, or a stage, can say that it did.
        var (staged, _) = await StagedAsync(repo);
        await using var __ = staged;

        (await Should.ThrowAsync<InvalidOperationException>(() => staged.CommitWithoutDatabaseAsync())).ShouldBeOfType<InvalidOperationException>();
        JournalOf(staged).State.ShouldBe(JournalTransactionState.Staged);
    }

    // A finished transaction

    [TestMethod]
    [DataRow(RepoTransactionEndReason.RolledBack)]
    [DataRow(RepoTransactionEndReason.Disposed)]
    [DataRow(RepoTransactionEndReason.SessionEnded)]
    [DataRow(RepoTransactionEndReason.Lost)]
    public async Task EveryCall_OnAFinishedTransaction_ThrowsTheFinishedException_WithItsReason_AndRunsNoDatabaseCommit(RepoTransactionEndReason reason)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var other = await CommittedFileAsync(repo);
        var (transaction, _) = reason is RepoTransactionEndReason.Lost ? await StagedAsync(repo) : await OpenAsync(repo);
        bool called = false;

        switch (reason)
        {
            case RepoTransactionEndReason.RolledBack:
                await transaction.RollbackAsync();
                break;
            case RepoTransactionEndReason.Disposed:
                await transaction.DisposeAsync();
                break;
            default:
                EndSession(repo);
                break;
        }

        await ShouldBeFinishedAsync(() => transaction.CommitAsync(DatabaseCommit));
        await ShouldBeFinishedAsync(() => transaction.CommitAsync(0, (_, ct) => DatabaseCommit(ct)));
        await ShouldBeFinishedAsync(() => transaction.CommitWithoutDatabaseAsync());
        await ShouldBeFinishedAsync(() => transaction.StageAsync());
        await ShouldBeFinishedAsync(() => AddAsync(transaction));
        await ShouldBeFinishedAsync(() => transaction.DeleteAsync(other));
        await ShouldBeFinishedAsync(() => transaction.TryDeleteAsync(other));

        called.ShouldBeFalse();

        // A rollback and a dispose of it do nothing, and the reason stays.
        await transaction.RollbackAsync();
        await transaction.DisposeAsync();
        await ShouldBeFinishedAsync(() => transaction.CommitWithoutDatabaseAsync());

        Task DatabaseCommit(CancellationToken cancellationToken)
        {
            called = true;
            return Task.CompletedTask;
        }

        async Task ShouldBeFinishedAsync(Func<Task> call) => (await Should.ThrowAsync<RepoTransactionFinishedException>(call)).Reason.ShouldBe(reason);
    }

    // The rollback and the dispose, by the state of the transaction

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RollbackOrDispose_OfATransactionThatIsNotStaged_RemovesWhatItAdded_AndKeepsWhatItDeleted(bool dispose)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var kept = await CommittedFileAsync(repo);
        var (transaction, file) = await OpenAsync(repo);
        var journal = JournalOf(transaction);

        await transaction.DeleteAsync(kept);
        await EndAsync(transaction, dispose);

        (FileRepoTestHarness.HasGroup(repo, file), FileRepoTestHarness.HasGroup(repo, kept)).ShouldBe((false, true));
        owners.StateInJournal(journal).ShouldBe(JournalReadState.Ended);
        transaction.Transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RollbackOrDispose_OfAStagedTransaction_ActsOnWhatTheClassifierSaidOfItsDatabaseCommit(bool definite, bool dispose)
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.IsDefiniteDatabaseCommitFailure = DatabaseFailure.IsDefinite);
        var (transaction, file) = await StagedAsync(repo, new DatabaseFailure(definite));
        var journal = JournalOf(transaction);

        await EndAsync(transaction, dispose);

        // A failure that proves the database did not commit lets the rollback remove the file. Any other leaves it indeterminate: the transaction is
        // lost, and its file is kept until it is resolved.
        (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe(definite ? (false, JournalReadState.Ended) : (true, JournalReadState.Lost));
        transaction.Transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    public async Task RollbackOrDispose_WithNoClassifier_TreatsEveryFailedDatabaseCommitAsOneThatMayHaveHappened()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, file) = await StagedAsync(repo, new DatabaseFailure(definite: true));
        var journal = JournalOf(transaction);

        await transaction.RollbackAsync();

        (FileRepoTestHarness.HasGroup(repo, file), owners.StateInJournal(journal)).ShouldBe((true, JournalReadState.Lost));
    }

    [TestMethod]
    public async Task Dispose_NeverThrows_WhenTheJournalCannotBeWritten()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.IsDefiniteDatabaseCommitFailure = DatabaseFailure.IsDefinite);
        var (transaction, file) = await StagedAsync(repo, new DatabaseFailure(definite: true));

        // The rollback of a staging that certainly did not commit waits for a confirmed flush, which fails.
        RepoOwnerTestHarness.FailNextJournalFlush(repo.Owner);
        await transaction.DisposeAsync();

        (transaction.Transaction.EndReason, FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((RepoTransactionEndReason.Disposed, true));
    }

    [TestMethod]
    public async Task AwaitUsing_AfterACommitWhoseDatabaseCommitThrew_LetsThatExceptionThrough()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners, configure: o => o.IsDefiniteDatabaseCommitFailure = DatabaseFailure.IsDefinite);
        var failure = new DatabaseFailure(definite: true);
        FileRepoTransaction? used = null;

        // The dispose at the end of the block rolls the staging back, and the confirmed flush of that fails.
        var ex = await Should.ThrowAsync<DatabaseFailure>(async () =>
        {
            await using var transaction = await repo.BeginTransactionAsync();
            used = transaction;

            await AddAsync(transaction);
            await transaction.CommitAsync(_ =>
            {
                RepoOwnerTestHarness.FailNextJournalFlush(repo.Owner);
                throw failure;
            });
        });

        ex.ShouldBeSameAs(failure);
        used!.Transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Rollback_WithATokenCancelledWhileItWaitsForAnotherCall_ThrowsACancellation_AndDoesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        await using var transaction = await repo.BeginTransactionAsync();
        var processor = new GateProcessor();
        using var cancellation = new CancellationTokenSource();

        // An add holds the transaction's lock while its pipeline runs.
        var add = Start(() => transaction.AddAsync(new MemoryStream([1, 2, 3]), ".bin", leaveOpen: false, processor.ToPipeline(), TestContext.CancellationToken));
        await processor.Entered.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);

        var rollback = transaction.RollbackAsync(cancellation.Token);
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => rollback.WaitAsync(RepoOwnerTestHarness.Timeout));

        processor.Release();
        var group = await add.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);

        transaction.Transaction.EndReason.ShouldBeNull();
        FileRepoTestHarness.HasGroup(repo, group.FileId).ShouldBeTrue();
    }

    // Events

    [TestMethod]
    public async Task EachCall_RaisesWhatIsQueuedAtItsEnd_AndAHandlersExceptionDoesNotFailIt()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var raised = new List<FileRepo>();

        repo.SessionRestarted += (sender, _) =>
        {
            raised.Add(sender);
            throw new InvalidOperationException("The handler failed.");
        };

        // The begin does no I/O and raises nothing; the add makes the take, which starts a session, and raises what the start queued.
        EndSession(repo);
        await using var transaction = await repo.BeginTransactionAsync();
        raised.ShouldBeEmpty();

        var file = await AddAsync(transaction);
        raised.ShouldBe([repo]);

        // A commit and a rollback raise it too.
        await transaction.CommitWithoutDatabaseAsync();
        raised.Count.ShouldBe(1);

        await AddAsync(transaction);
        EndSession(repo);
        await repo.Owner.EnsureLockAsync(TestContext.CancellationToken);
        await transaction.RollbackAsync();

        raised.ShouldBe([repo, repo]);
        FileRepoTestHarness.HasGroup(repo, file).ShouldBeTrue();
    }

    private static async Task<(FileRepoTransaction Transaction, FileId File)> OpenAsync(FileRepo repo)
    {
        var transaction = await repo.BeginTransactionAsync();
        return (transaction, await AddAsync(transaction));
    }

    private static async Task EndAsync(FileRepoTransaction transaction, bool dispose)
    {
        if (dispose)
            await transaction.DisposeAsync();
        else
            await transaction.RollbackAsync();
    }
}
