using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// What the tests of the public transaction and its stage do again and again: add a file through the interface, leave a transaction staged, end the
// session of the instance, make its takes fail, and look at a transaction in the journal. The repository is one of FileRepoTestHarness.
internal static class FileRepoTransactionTestHarness
{
    // The shortest access wait that the options take, for the tests in which the lock cannot be had. Where it can be had, a take can be slower than that on a
    // loaded machine, so a test makes it first with a wait of its own (see TakeLockAsync).
    public static readonly TimeSpan ShortAccessWait = TimeSpan.FromSeconds(1);

    // An instance with the shortest access wait, which has created the repository and holds its lock.
    public static async Task<FileRepo> CreateWithShortWaitAsync(
        RepoOwnerTestHarness owners, DeletedFileRemoval? removalRule = null, Action<FileRepoOptions>? configure = null)
    {
        var repo = FileRepoTestHarness.NewRepo(owners, removalRule, o =>
        {
            o.MaxAccessWaitOrRetryTime = ShortAccessWait;
            configure?.Invoke(o);
        });

        // One take with the usual bound of the tests: an open is bounded by the access wait.
        await repo.Owner.TakeOnceAsync(create: true).WaitAsync(RepoOwnerTestHarness.Timeout);

        return repo;
    }

    // Has an instance with a short access wait take the lock, however long that takes. Nothing after it waits for the lock while the session goes on.
    public static async Task TakeLockAsync(FileRepo repo)
    {
        (await repo.Owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
    }

    // Adds a file with the content through the interface, and returns its ID.
    public static async Task<FileId> AddAsync(IFileRepoTransaction transaction, string content = "content", CancellationToken cancellationToken = default)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var group = await transaction.AddAsync(stream, ".txt", leaveOpen: false, FileProcessingPipeline.Empty, cancellationToken);

        return group.FileId;
    }

    // Starts an add, or any call that returns a task with progress, which starts only when it is awaited. A call that throws at once gives a task
    // that has failed with its exception.
    public static async Task<T> Start<T>(Func<TaskWithProgress<T>> call) => await call();

    // A file that a transaction added and committed with no database commit.
    public static async Task<FileId> CommittedFileAsync(IFileRepo repo)
    {
        await using var transaction = await repo.BeginTransactionAsync();
        var file = await AddAsync(transaction);
        await transaction.CommitWithoutDatabaseAsync();

        return file;
    }

    // A transaction with one added file, staged because its database commit threw the failure. The classifier of the repository says what that
    // means for a rollback or a dispose.
    public static async Task<(FileRepoTransaction Transaction, FileId File)> StagedAsync(FileRepo repo, Exception? failure = null)
    {
        var transaction = await repo.BeginTransactionAsync();
        var file = await AddAsync(transaction);
        failure ??= new RepoTransactionTestHarness.DatabaseFailure();

        (await Should.ThrowAsync<Exception>(() => transaction.CommitAsync(_ => Task.FromException(failure)))).ShouldBeSameAs(failure);
        transaction.Transaction.Journal.ShouldNotBeNull().State.ShouldBe(JournalTransactionState.Staged);

        return (transaction, file);
    }

    // A transaction with one added file, staged through its stage, which is open.
    public static async Task<(FileRepoTransaction Transaction, FileRepoStage Stage, FileId File)> StagedWithStageAsync(FileRepo repo)
    {
        var transaction = await repo.BeginTransactionAsync();
        var file = await AddAsync(transaction);

        return (transaction, await transaction.StageAsync(), file);
    }

    // The journal transaction of the current batch of a public transaction, which a commit that succeeds forgets.
    public static JournalTransaction JournalOf(FileRepoTransaction transaction) => transaction.Transaction.Journal.ShouldNotBeNull();

    // The session of the instance ends, as at a health check that failed: the lock is given up, and every transaction in the journal has ended with
    // the session. The next operation of the application makes the take, which starts a new session.
    public static void EndSession(FileRepo repo) => RepoOwnerTestHarness.FailHealthCheck(repo.Owner);

    // Makes every take of the instance fail as it does while the volume is away, until the returned object is disposed.
    public static IDisposable FailTakes(FileRepo repo)
    {
        var owner = repo.Owner;
        var previous = owner.StepHook;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                throw new IOException("The volume is away.");

            previous?.Invoke(step);
        };

        return new Restore(() => owner.StepHook = previous);
    }

    // The instance has not been used for a health-check interval: it goes on holding the lock without having checked it, and its next operation
    // waits for one ownership check, which a test can hold up (RepoOwnerStep.Probing) for longer than the access wait. The session goes on.
    public static void MakeIdle(RepoOwnerTestHarness owners, FileRepo repo)
    {
        owners.Time.Advance(TimeSpan.FromHours(1));
        repo.Owner.RunHealthCheck();

        (repo.Owner.IsLockHeld, repo.Owner.HealthChecksActive).ShouldBe((true, false));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
