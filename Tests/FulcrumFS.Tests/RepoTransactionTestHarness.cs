using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// A repository with an owner and the factory of its transactions, and what the tests of a transaction do again and again: add a file, leave a
// transaction staged, end the session, look at the lines of a transaction in the journal, and make a run.
internal sealed class RepoTransactionTestHarness : IAsyncDisposable
{
    public static readonly FileProcessingPipeline Pipeline = FileProcessingPipeline.Empty;

    private RepoTransactionTestHarness(RepoOwnerTestHarness repo, RepoOwner owner, RepoTransactionOptions? options)
    {
        Repo = repo;
        Owner = owner;
        Factory = new RepoTransactionFactory(owner, options);
    }

    public RepoOwnerTestHarness Repo { get; }

    public RepoOwner Owner { get; }

    public RepoTransactionFactory Factory { get; }

    public JournalEngine Journal => Owner.Journal;

    // A repository that exists, and an owner of it on the harness's clock. The owner has taken the lock unless the test asks otherwise: the first
    // take starts a session, which the tests of the lazy begin want to see. Its removal rule is Manual unless the test gives one, so that no
    // commit removes anything.
    public static async Task<RepoTransactionTestHarness> CreateAsync(
        Func<Exception, bool>? classifier = null, TimeSpan? accessWait = null, bool open = true, bool backupPolicy = false,
        long minimumFreeSpace = 0, JournalEngineOptions? journal = null, DeletedFileRemoval? removalRule = null)
    {
        var repo = new RepoOwnerTestHarness();
        await repo.CreateRepositoryAsync();

        if (backupPolicy)
            repo.Layout.ReadInfoFile().WithBackupPolicyAttached(true).Write(repo.BaseDirectory);

        var owner = repo.NewOwner(accessWait: accessWait, minimumFreeSpace: minimumFreeSpace, journal: journal, removalRule: removalRule);

        if (open)
        {
            // A short access wait is for a take that the test makes fail. The take of the open succeeds, and on a loaded machine it can take longer than
            // that: the take goes on when the open times out, and is waited for with the usual wait.
            try
            {
                await owner.OpenAsync(create: false);
            }
            catch (TimeoutException) when (accessWait is not null)
            {
                (await owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
            }
        }

        return new RepoTransactionTestHarness(repo, owner, new RepoTransactionOptions { IsDefiniteDatabaseCommitFailure = classifier });
    }

    // An owner of a repository that was set up by the test, with the factory of its transactions.
    public static RepoTransactionTestHarness For(RepoOwnerTestHarness repo, RepoOwner owner, Func<Exception, bool>? classifier = null)
    {
        return new RepoTransactionTestHarness(repo, owner, new RepoTransactionOptions { IsDefiniteDatabaseCommitFailure = classifier });
    }

    public RepoTransaction Begin() => Factory.Begin();

    public static async Task<FileId> AddAsync(RepoTransaction transaction, string content = "content", FileProcessingPipeline? pipeline = null)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var group = await transaction.AddAsync(stream, ".txt", leaveOpen: false, pipeline ?? Pipeline);

        return group.FileId;
    }

    // A transaction with one added file, not staged.
    public async Task<(RepoTransaction Transaction, FileId File)> OpenTransactionAsync()
    {
        var transaction = Begin();
        return (transaction, await AddAsync(transaction));
    }

    // A transaction with one added file that is staged because its database commit threw. The classifier of the harness says what that means.
    public async Task<(RepoTransaction Transaction, FileId File)> StagedTransactionAsync(Exception? failure = null)
    {
        var (transaction, file) = await OpenTransactionAsync();
        failure ??= new DatabaseFailure();

        var thrown = await Should.ThrowAsync<Exception>(async () => await transaction.CommitAsync(_ => Task.FromException(failure)));

        thrown.ShouldBeSameAs(failure);
        transaction.Journal!.State.ShouldBe(JournalTransactionState.Staged);

        return (transaction, file);
    }

    // A transaction with one added file that is staged and whose database commit was never called: the token was cancelled once the staging had
    // been made.
    public async Task<(RepoTransaction Transaction, FileId File)> StagedWithoutAttemptAsync()
    {
        var (transaction, file) = await OpenTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        bool called = false;

        Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.Staged)
                cancellation.Cancel();
        };

        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () => await transaction.CommitAsync(
                _ =>
                {
                    called = true;
                    return Task.CompletedTask;
                },
                cancellation.Token));
        }
        finally
        {
            Factory.StepHook = null;
        }

        called.ShouldBeFalse();
        transaction.Journal!.State.ShouldBe(JournalTransactionState.Staged);

        return (transaction, file);
    }

    public bool HasGroup(FileId file) => Repo.HasGroup(file.Guid);

    public string ReadMain(FileId file)
    {
        return File.ReadAllText(Repo.Layout.GetGroupDirectory(file.Guid).CombineFile(FileRepoPaths.MainFileName + ".txt", PathOptions.None).PathExport);
    }

    // The lines of a transaction in the journal, in the order they stand, as a session start and a run read them.
    public List<JournalSegmentLine> LinesOf(JournalTransaction transaction) => LinesOf(transaction.TransactionId);

    public List<JournalSegmentLine> LinesOf(JournalTransactionId transaction)
    {
        return [.. Repo.ReadJournal().Lines.Where(l => l.Transaction == transaction)];
    }

    // The kinds of the lines of a transaction in the journal, as the letters they are written with: "AAS" for two adds and a staging.
    public string KindsOf(JournalTransaction transaction) => Repo.KindsInJournal(transaction);

    // The files that the lines of a transaction list as added, and as deleted, in the order they stand.
    public List<Guid> AddsOf(JournalTransaction transaction)
    {
        return [.. LinesOf(transaction).Where(l => l.Kind is JournalSegmentLineKind.Add).Select(l => l.FileGuid)];
    }

    public List<Guid> DeletionsOf(JournalTransaction transaction)
    {
        return [.. LinesOf(transaction).Where(l => l.Kind is JournalSegmentLineKind.Delete).Select(l => l.FileGuid)];
    }

    // The state that the state lines of a transaction give it, as a session start and a run read it, or null if the journal holds no line of it.
    public JournalReadState? StateInJournal(JournalTransaction transaction)
    {
        return Repo.ReadJournal().Transactions.TryGetValue(transaction.TransactionId, out var status) ? status.State : null;
    }

    // The session of the instance ends, as at a health check that failed: the lock is given up, and every transaction has ended with the
    // session. The next operation of the application makes the take, which starts a new session.
    public void EndSession() => RepoOwnerTestHarness.FailHealthCheck(Owner);

    // The instance has not been used for a health-check interval: it stops its health checks and goes on holding the lock without having checked
    // it. Its session goes on, and its next operation waits for one ownership check, which takes the place of a take.
    public void MakeIdle()
    {
        Repo.Time.Advance(TimeSpan.FromHours(1));
        Owner.RunHealthCheck();

        (Owner.IsLockHeld, Owner.HealthChecksActive).ShouldBe((true, false));
    }

    // The number of bytes at the end of the active segment that have been appended and not flushed yet.
    public long UnflushedLength()
    {
        using var journal = Owner.JournalSession.ShouldNotBeNull().EnterLock();
        return journal.ActiveSegment.Length - journal.ActiveSegment.FlushedLength;
    }

    // The session of the instance ends and the instance takes the lock again, which starts a new session: the journal's memory holds what the
    // session start made of the journal.
    public async Task EndSessionAndTakeAgainAsync()
    {
        EndSession();
        await Owner.EnsureLockAsync();
    }

    // Makes every take of the owner fail as it does while the volume is away, until the returned object is disposed.
    public IDisposable FailTakes()
    {
        var owner = Owner;
        var previous = owner.StepHook;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                throw new IOException("The volume is away.");

            previous?.Invoke(step);
        };

        return new Restore(() => owner.StepHook = previous);
    }

    // Makes every ownership check of the owner fail, until the returned object is disposed.
    public IDisposable FailProbes()
    {
        var owner = Owner;
        var previous = owner.StepHook;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                throw new IOException("The volume has gone.");

            previous?.Invoke(step);
        };

        return new Restore(() => owner.StepHook = previous);
    }

    // The first step of a run, made as a run makes it: inside its entry, and never asking for the lock. The transactions that have been staged
    // for too long are ended as lost, those that are not staged and have been idle for too long are rolled back, and the rollbacks that are
    // unfinished in memory are finished.
    public async Task<(int EndedOverAge, int RolledBackAsIdle, JournalRollbacksResult Rollbacks)> RunFirstStepAsync()
    {
        Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        {
            int ended = Journal.EndOverAgeStaged();
            int idle = Journal.RollBackIdle();

            return (ended, idle, await Journal.FinishRollbacksAsync(run!.CancellationToken));
        }
    }

    // A whole run, which is expected to make all of its steps. It goes by the owner's removal rule: a cut-off is given only under Manual, where
    // none removes nothing.
    public async Task<RepoRunStepsResult> RunAsync(RepoRunCutOff? cutOff = null)
    {
        var result = await new RepoHousekeeping(Owner, Repo.Time).RunStepsAsync(cutOff);

        result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, result.Error?.ToString());
        return result;
    }

    // The names of the lost files.
    public List<JournalLostFileName> LostFiles()
    {
        var names = new List<JournalLostFileName>();
        Repo.Layout.Journal.ListLostFiles(names);

        return names;
    }

    // The number of groups in the files directory, whatever shard they are in.
    public int GroupCount()
    {
        return Directory.EnumerateDirectories(Repo.Layout.FilesDirectory.PathExport)
            .SelectMany(Directory.EnumerateDirectories)
            .SelectMany(Directory.EnumerateDirectories)
            .Count();
    }

    // The entries of the working directory.
    public List<string> TempEntries() => [.. Repo.Layout.TempDirectory.GetChildEntries().Select(e => e.Name)];

    // The file that an add in progress is adding, from the name of its working directory: "{file-id} {16 hex digits}".
    public FileId FileBeingAdded()
    {
        var entries = TempEntries();

        entries.Count.ShouldBeGreaterThan(0, "the add has no working directory");
        return FileId.Parse(entries[0][..36]);
    }

    public ValueTask DisposeAsync() => Owner.DisposeAsync();

    // A failure of a database commit that the classifiers of these tests tell apart by its Definite property.
    internal sealed class DatabaseFailure(bool definite = false) : Exception(definite ? "A constraint was violated." : "The connection was lost.")
    {
        public bool Definite { get; } = definite;

        public static bool IsDefinite(Exception ex) => ex is DatabaseFailure { Definite: true };
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
