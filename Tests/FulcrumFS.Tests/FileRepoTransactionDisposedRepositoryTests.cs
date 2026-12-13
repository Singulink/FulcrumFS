using FulcrumFS.Journal;
using static FulcrumFS.FileRepoTransactionTestHarness;

namespace FulcrumFS;

// The transactions of a repository that has been disposed (decision 155): the dispose ends the session for good, and with it every transaction of the
// instance, also one that never entered the journal. An add, a deletion, a staging and a commit throw a RepoTransactionFinishedException whose
// reason is SessionEnded, or Lost for a transaction that was staged, from the moment the dispose begins; never the ObjectDisposedException of the
// instance or the staging exception of a lock that could not be had. A rollback or a dispose of the transaction does nothing. A begin is an operation
// of the instance, and reports its ObjectDisposedException through its task. And the rollback of a stage whose staging had already ended (decision
// 157): it returns, a later commit of the stage is refused, and the transaction stays lost for the resolver.
[PrefixTestClass]
public sealed class FileRepoTransactionDisposedRepositoryTests
{
    private const string DisposedName = "FulcrumFS.FileRepo";

    public required TestContext TestContext { get; set; }

    public enum Batch
    {
        // Begun, and never in the journal.
        NeverEntered,

        // An add is in the journal, not staged.
        Open,

        // A batch was committed, after which the transaction is out of the journal again.
        Committed,
    }

    [TestMethod]
    public async Task Begin_AfterTheRepositoryIsDisposed_ReportsTheObjectDisposedExceptionThroughItsTask_AlsoThroughTheInterface()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        await repo.DisposeAsync();

        var begin = repo.BeginTransactionAsync();
        var viewBegin = ((IFileRepo)repo).BeginTransactionAsync();

        (begin.IsFaulted, viewBegin.IsFaulted).ShouldBe((true, true));
        (await Should.ThrowAsync<ObjectDisposedException>(async () => await begin)).ObjectName.ShouldBe(DisposedName);
        (await Should.ThrowAsync<ObjectDisposedException>(async () => await viewBegin)).ObjectName.ShouldBe(DisposedName);
    }

    [TestMethod]
    [DataRow(Batch.NeverEntered)]
    [DataRow(Batch.Open)]
    [DataRow(Batch.Committed)]
    public async Task EveryCall_OfATransactionAfterTheRepositoryIsDisposed_ThrowsTheFinishedException_WithSessionEnded(Batch batch)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var other = await CommittedFileAsync(repo);
        var transaction = await BeginAsync(repo, batch);
        var source = owners.Root.CombineFile("source.txt", PathOptions.None);
        bool called = false;

        File.WriteAllText(source.PathExport, "content");
        await repo.DisposeAsync();

        // An add closes the stream it was given, unless it was told to leave it open.
        var stream = new CloseCountingStream([1, 2, 3]);
        await ShouldBeEndedAsync(() => Start(() => transaction.AddAsync(stream, ".bin", leaveOpen: false, FileProcessingPipeline.Empty)));
        stream.CloseCount.ShouldBe(1);

        await using (var file = new FileStream(source.PathExport, FileMode.Open, FileAccess.Read))
        {
            await ShouldBeEndedAsync(() => Start(() => transaction.AddAsync(file, leaveOpen: true, FileProcessingPipeline.Empty)));
            file.CanRead.ShouldBeTrue();
        }

        await ShouldBeEndedAsync(() => transaction.DeleteAsync(other));
        await ShouldBeEndedAsync(() => transaction.TryDeleteAsync(other));
        await ShouldBeEndedAsync(() => transaction.StageAsync());
        await ShouldBeEndedAsync(() => transaction.CommitAsync(DatabaseCommit));
        await ShouldBeEndedAsync(() => transaction.CommitAsync(0, (_, ct) => DatabaseCommit(ct)));
        await ShouldBeEndedAsync(() => transaction.CommitWithoutDatabaseAsync());

        called.ShouldBeFalse();

        // A rollback and a dispose do nothing, and the reason stays.
        await transaction.RollbackAsync(TestContext.CancellationToken);
        await transaction.DisposeAsync();

        await ShouldBeEndedAsync(() => transaction.CommitWithoutDatabaseAsync());
        transaction.Transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);

        Task DatabaseCommit(CancellationToken cancellationToken)
        {
            called = true;
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task EveryCall_OfAStagedTransactionAfterTheRepositoryIsDisposed_ThrowsTheFinishedException_WithLost_AndItsFileIsKept()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, file) = await StagedAsync(repo);
        var journal = JournalOf(transaction);
        bool called = false;

        await repo.DisposeAsync();

        await ShouldBeLostAsync(() => AddAsync(transaction));
        await ShouldBeLostAsync(() => transaction.StageAsync());
        await ShouldBeLostAsync(() => transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        await transaction.RollbackAsync(TestContext.CancellationToken);
        await transaction.DisposeAsync();
        called.ShouldBeFalse();

        // The next instance holds the staging as lost, with its file kept for the resolver.
        await using var next = FileRepoTestHarness.NewRepo(owners);
        await next.EnsureInitializedAsync(TestContext.CancellationToken);

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(next, file)).ShouldBe((JournalReadState.Lost, true));

        static async Task ShouldBeLostAsync(Func<Task> call) =>
            (await Should.ThrowAsync<RepoTransactionFinishedException>(call)).Reason.ShouldBe(RepoTransactionEndReason.Lost);
    }

    [TestMethod]
    [DataRow(Batch.NeverEntered)]
    [DataRow(Batch.Open)]
    public async Task Commit_WhileTheRepositoryIsBeingDisposed_ThrowsTheFinishedException_NotTheStagingException(Batch batch)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var transaction = await BeginAsync(repo, batch);
        var marked = RepoOwnerTestHarness.HoldAt(repo.Owner, RepoOwnerStep.DisposeMarked);

        // The dispose has marked the instance and not yet ended its session.
        var dispose = Task.Run(() => repo.DisposeAsync().AsTask(), TestContext.CancellationToken);
        marked.WaitUntilReached();

        try
        {
            var add = new CloseCountingStream([1]);

            await ShouldBeEndedAsync(() => transaction.CommitAsync(_ => Task.CompletedTask));
            await ShouldBeEndedAsync(() => transaction.StageAsync());
            await ShouldBeEndedAsync(() => Start(() => transaction.AddAsync(add, ".bin", leaveOpen: false, FileProcessingPipeline.Empty)));

            add.CloseCount.ShouldBe(1);
        }
        finally
        {
            marked.Open();
            await dispose;
        }

        await transaction.DisposeAsync();
        transaction.Transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);
    }

    // A stage of a repository that has been disposed

    [TestMethod]
    public async Task StageCommit_AfterTheRepositoryIsDisposed_Returns_AndRaisesTheCompletionThatFailed()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        var journal = JournalOf(transaction);
        var raised = new List<RepoTransactionCompletionFailureInfo>();

        repo.TransactionCompletionFailed += (_, info) => raised.Add(info);

        // The database commit happened after the dispose: the stage's commit is a late commit whose take cannot be made, and it does not throw.
        await repo.DisposeAsync();
        await stage.CommitAsync();

        var info = raised.ShouldHaveSingleItem();
        info.TransactionId.ShouldBe(journal.TransactionId.ToString());
        info.Exception.ShouldBeOfType<ObjectDisposedException>();

        await using var next = FileRepoTestHarness.NewRepo(owners);
        await next.EnsureInitializedAsync(TestContext.CancellationToken);

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(next, file)).ShouldBe((JournalReadState.Lost, true));
    }

    [TestMethod]
    public async Task StageCommit_OfABatchWithNothingInIt_AfterTheRepositoryIsDisposed_Returns()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var transaction = await repo.BeginTransactionAsync();
        var stage = await transaction.StageAsync();

        await repo.DisposeAsync();
        await stage.CommitAsync();

        await transaction.DisposeAsync();
        transaction.Transaction.EndReason.ShouldBe(RepoTransactionEndReason.SessionEnded);
    }

    // The rollback of a stage whose staging had ended (decision 157)

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StageRollback_AfterTheSessionOrTheRepositoryHasEnded_Returns_ALaterStageCommitIsRefused_AndTheTransactionStaysLost(bool disposeRepository)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var (transaction, stage, file) = await StagedWithStageAsync(repo);
        var journal = JournalOf(transaction);

        if (disposeRepository)
            await repo.DisposeAsync();
        else
            EndSession(repo);

        // The caller's word that the database did not commit is taken, and nothing else is done: the staging had ended, and the next session start
        // decides about it.
        await stage.RollbackAsync(TestContext.CancellationToken);
        journal.RollbackAccepted.ShouldBeTrue();

        (await Should.ThrowAsync<RepoTransactionFinishedException>(() => stage.CommitAsync())).Reason.ShouldBe(RepoTransactionEndReason.Lost);

        // The refusal wrote nothing. The next session holds the staging as lost, with its file kept for the resolver.
        await using var next = disposeRepository ? FileRepoTestHarness.NewRepo(owners) : null;
        await (next ?? repo).EnsureInitializedAsync(TestContext.CancellationToken);

        (owners.StateInJournal(journal), FileRepoTestHarness.HasGroup(repo, file)).ShouldBe((JournalReadState.Lost, true));

        await transaction.DisposeAsync();
        await repo.DisposeAsync();
    }

    private static async Task<FileRepoTransaction> BeginAsync(FileRepo repo, Batch batch)
    {
        var transaction = await repo.BeginTransactionAsync();

        if (batch is not Batch.NeverEntered)
            await AddAsync(transaction);

        if (batch is Batch.Committed)
        {
            await transaction.CommitWithoutDatabaseAsync();
            transaction.Transaction.Journal.ShouldBeNull();
        }

        return transaction;
    }

    private static async Task ShouldBeEndedAsync(Func<Task> call)
    {
        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(call);
        ex.Reason.ShouldBe(RepoTransactionEndReason.SessionEnded);
    }
}
