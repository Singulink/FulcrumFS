namespace FulcrumFS;

// The life of the public class: the constructors, which freeze the options and do no I/O; the two opens and the implicit open of an operation; and
// the two disposes, from outside, during a run, from an event handler, from a callback of a run, twice, and with a synchronization context that is
// never pumped; and the operations after a dispose.
[PrefixTestClass]
public sealed class FileRepoLifecycleTests
{
    private const string DisposedName = "FulcrumFS.FileRepo";

    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    public required TestContext TestContext { get; set; }

    // Construction

    [TestMethod]
    public async Task Constructor_FreezesTheOptions_AndDoesNoIO()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        var options = FileRepoTestHarness.NewOptions(owners);
        options.FileIdMode = FileIdMode.Sequential;

        await using var repo = new FileRepo(options, owners.Time, scheduler: null);

        repo.Options.ShouldBeSameAs(options);
        options.IsFrozen.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => options.FileIdMode = FileIdMode.Secure);

        (repo.BaseDirectory, repo.FileIdMode, repo.IsReadOnly).ShouldBe((owners.BaseDirectory, FileIdMode.Sequential, false));
        repo.FilesDirectory.ShouldBe(owners.BaseDirectory.CombineDirectory(FileRepoPaths.FilesDirectoryName, PathOptions.None));

        owners.BaseDirectory.Exists.ShouldBeFalse();
        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Constructor_WithTheRequiredOptions_AppliesTheConfiguration_AndFreezesTheOptionsItBuilds()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);

        await using var repo = new FileRepo(owners.BaseDirectory, RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit, o => o.FileIdMode = FileIdMode.Sequential);

        repo.Options.IsFrozen.ShouldBeTrue();
        (repo.Options.MinimumFormatVersion, repo.Options.DeletedFileRemoval, repo.FileIdMode)
            .ShouldBe((RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit, FileIdMode.Sequential));

        owners.BaseDirectory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void Constructor_WithOptionsThatAreNotValid_ThrowsListingEveryProblem_AndLeavesThemUnfrozen()
    {
        var options = Activator.CreateInstance<FileRepoOptions>();

        var error = Should.Throw<ArgumentException>(() => new FileRepo(options));

        error.ParamName.ShouldBe("options");
        error.Message.ShouldStartWith("FileRepoOptions.BaseDirectory is not set.");
        error.Message.ShouldContain("FileRepoOptions.MinimumFormatVersion must be set");
        error.Message.ShouldContain("FileRepoOptions.DeletedFileRemoval is not set.");
        options.IsFrozen.ShouldBeFalse();
    }

    [TestMethod]
    public void Constructor_WithReadOnlySet_CreatesAReadOnlyInstance_FromTheBaseDirectoryAlone_AndFreezesTheOptions()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        var options = Activator.CreateInstance<FileRepoOptions>();

        options.BaseDirectory = owners.BaseDirectory;
        options.ReadOnly = true;

        using var fromOptions = new FileRepo(options);

        (fromOptions.IsReadOnly, fromOptions.Options.IsFrozen, fromOptions.BaseDirectory).ShouldBe((true, true, owners.BaseDirectory));
        Should.Throw<InvalidOperationException>(() => fromOptions.Owner).Message.ShouldBe("A read-only FileRepo has no owner.");

        // The constructor that takes the required options gives a read-only instance too when its action sets the option.
        using var configured = new FileRepo(owners.BaseDirectory, RepoFormatVersion.Version3, DeletedFileRemoval.Manual, o => o.ReadOnly = true);
        configured.IsReadOnly.ShouldBeTrue();

        // Nothing was read or created.
        owners.BaseDirectory.Exists.ShouldBeFalse();
    }

    // Opening

    [TestMethod]
    public async Task EnsureCreated_CreatesTheBaseDirectoryAndTheRepository_AndTakesTheLock_AfterWhichTheIdOfTheRepositoryIsKnown()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        Guid created;

        await using (var repo = FileRepoTestHarness.NewRepo(owners))
        {
            Should.Throw<InvalidOperationException>(() => repo.RepositoryId).Message.ShouldContain("EnsureCreatedAsync");

            await repo.EnsureCreatedAsync(TestContext.CancellationToken);

            repo.Owner.IsLockHeld.ShouldBeTrue();
            created = repo.RepositoryId;
            created.ShouldNotBe(Guid.Empty);

            // A second call finds the repository open.
            await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            await repo.EnsureInitializedAsync(TestContext.CancellationToken);
            repo.RepositoryId.ShouldBe(created);
        }

        await using var next = FileRepoTestHarness.NewRepo(owners);
        await next.EnsureInitializedAsync(TestContext.CancellationToken);

        next.RepositoryId.ShouldBe(created);
    }

    [TestMethod]
    public async Task EnsureInitialized_OfADirectoryThatHoldsNoRepository_Throws_AndCreatesNothing()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = FileRepoTestHarness.NewRepo(owners, configure: o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<DirectoryNotFoundException>(() => repo.EnsureInitializedAsync(TestContext.CancellationToken));

        owners.BaseDirectory.GetChildEntries().ShouldBeEmpty();
        repo.Owner.IsLockHeld.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => repo.RepositoryId);
    }

    [TestMethod]
    public async Task EnsureCreated_OfADirectoryWithContentThatIsNotARepository_ThrowsAtOnce()
    {
        var owners = new RepoOwnerTestHarness();
        File.WriteAllText(owners.BaseDirectory.CombineFile("notes.txt", PathOptions.None).PathExport, "not a repository");

        // With the longest access wait there is: a directory that is not a repository is not waited for.
        await using var repo = FileRepoTestHarness.NewRepo(owners, configure: o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromMinutes(1));

        await Should.ThrowAsync<InvalidOperationException>(
            () => repo.EnsureCreatedAsync(TestContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20)));

        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Operation_OpensTheRepositoryItself()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        repo.Owner.IsLockHeld.ShouldBeFalse();

        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        (result.Outcome, repo.Owner.IsLockHeld).ShouldBe((FileRepoRunOutcome.Completed, true));
        result.RepositoryId.ShouldBe(repo.RepositoryId);
    }

    [TestMethod]
    public async Task EnsureOpen_OfAnOperation_TakesTheLock_AndRaisesNothing_WhichEndOperationDoes()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        int restarts = 0;

        repo.SessionRestarted += (_, _) => restarts++;
        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);

        await repo.EnsureOpenAsync(TestContext.CancellationToken);
        (repo.Owner.IsLockHeld, restarts).ShouldBe((true, 0));

        repo.EndOperation();
        restarts.ShouldBe(1);
    }

    // Disposing

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_GivesTheLockUp_AndASecondDisposeReturns(bool blocking)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);

        await DisposeAsync(repo, blocking);
        (repo.Owner.IsDisposed, repo.Owner.IsLockHeld).ShouldBe((true, false));

        await DisposeAsync(repo, blocking);
        await DisposeAsync(repo, !blocking);

        await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(owners);
    }

    [TestMethod]
    public async Task Dispose_OfAnInstanceThatWasNeverOpened_DoesNothingToTheDirectory()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        var repo = FileRepoTestHarness.NewRepo(owners);

        await repo.DisposeAsync();
        repo.Dispose();

        owners.BaseDirectory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task DisposeAsync_DuringARun_AndASecondOne_WaitForTheRunToStop_WhichEndsDisposed()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var gate = FileRepoTestHarness.HoldRunAt(repo, RepoHousekeepingStep.CheckedAndFinished);

        var run = repo.RunHousekeepingAsync(TestContext.CancellationToken);
        gate.WaitUntilReached();

        var first = repo.DisposeAsync().AsTask();
        var second = repo.DisposeAsync().AsTask();
        await Task.Delay(_shortWait, TestContext.CancellationToken);

        (first.IsCompleted, second.IsCompleted, repo.Owner.IsLockHeld).ShouldBe((false, false, true));

        gate.Open();
        await Task.WhenAll(first, second).WaitAsync(Timeout, TestContext.CancellationToken);

        var result = await run.WaitAsync(Timeout, TestContext.CancellationToken);
        (result.Outcome, repo.LastRun, repo.Owner.IsLockHeld).ShouldBe((FileRepoRunOutcome.Disposed, result, false));

        await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(owners);
    }

    [TestMethod]
    public async Task Dispose_BlockingOnAThreadWithASynchronizationContextThatIsNeverPumped_ReturnsOnceTheRunHasStopped()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        var gate = FileRepoTestHarness.HoldRunAt(repo, RepoHousekeepingStep.CheckedAndFinished);
        var context = new UnpumpedSynchronizationContext();
        Exception? thrown = null;

        var run = repo.RunHousekeepingAsync(TestContext.CancellationToken);
        gate.WaitUntilReached();

        var disposing = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);

            try
            {
                repo.Dispose();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        });

        disposing.Start();

        // The dispose waits for the run, which is held at its step. On a busy machine it can take a while to start.
        await RepoOwnerTestHarness.WaitUntilAsync(() => repo.Owner.IsDisposed);
        disposing.Join(_shortWait).ShouldBeFalse();

        gate.Open();

        disposing.Join(Timeout).ShouldBeTrue("the dispose never returned");
        thrown.ShouldBeNull();

        (await run.WaitAsync(Timeout, TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Disposed);
        (repo.Owner.IsDisposed, repo.Owner.IsLockHeld).ShouldBe((true, false));
    }

    [TestMethod]
    public async Task Dispose_FromAnEventHandlerOfAnOperation_Returns_AndTheOperationCompletes()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        bool? disposedInHandler = null;

        repo.SessionRestarted += (sender, _) => disposedInHandler = sender.DisposeAsync().AsTask().Wait(Timeout);
        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        (disposedInHandler, repo.Owner.IsDisposed, repo.Owner.IsLockHeld).ShouldBe((true, true, false));
        await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(owners);
    }

    [TestMethod]
    public async Task Dispose_FromInsideACallbackOfARun_ReturnsAtOnce_AndTheRunEndsDisposed()
    {
        var owners = new RepoOwnerTestHarness();
        FileRepo? repo = null;
        bool? completedAtOnce = null;

        var removalRule = DeletedFileRemoval.OnceBackedUp(async token =>
        {
            var dispose = repo!.DisposeAsync();
            completedAtOnce = dispose.IsCompleted;
            await dispose;

            // The run waits for this callback, and the dispose cancelled the run, which the callback observes.
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            return null;
        });

        repo = await FileRepoTestHarness.CreateAsync(owners, removalRule);
        var deleted = await FileRepoTestHarness.CommitDeletionAsync(repo);
        owners.Time.Advance(TimeSpan.FromSeconds(2));

        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken).WaitAsync(Timeout, TestContext.CancellationToken);

        (completedAtOnce, result.Outcome, repo.Owner.IsDisposed).ShouldBe((true, FileRepoRunOutcome.Disposed, true));
        FileRepoTestHarness.HasGroup(repo, deleted).ShouldBeTrue();

        // Once the run has returned, the lock is given up.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !repo.Owner.IsLockHeld);
        await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(owners);
    }

    [TestMethod]
    public async Task Operations_AfterADispose_ThrowObjectDisposed_NamingTheRepository()
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        await repo.DisposeAsync();

        // An asynchronous operation reports the dispose through its task, and never by throwing from the call itself: each of these calls returns.
        Task[] calls =
        [
            repo.EnsureCreatedAsync(TestContext.CancellationToken),
            repo.EnsureInitializedAsync(TestContext.CancellationToken),
            repo.RunHousekeepingAsync(TestContext.CancellationToken),
            repo.RunHousekeepingAsync(null, TestContext.CancellationToken),
        ];

        List<ObjectDisposedException> errors = [];

        foreach (var call in calls)
            errors.Add(await Should.ThrowAsync<ObjectDisposedException>(() => call));

        errors.AddRange(
        [
            await Should.ThrowAsync<ObjectDisposedException>(() => repo.EnsureOpenAsync(TestContext.CancellationToken).AsTask()),

            // The parts of the instance name it as well.
            await Should.ThrowAsync<ObjectDisposedException>(() => repo.Owner.EnsureLockAsync(TestContext.CancellationToken).AsTask()),
            await Should.ThrowAsync<ObjectDisposedException>(() => repo.Housekeeping.RunAsync(TestContext.CancellationToken)),
        ]);

        errors.ShouldAllBe(error => error.ObjectName == DisposedName);

        // What it knows stays readable.
        repo.RepositoryId.ShouldNotBe(Guid.Empty);
    }

    private static async Task DisposeAsync(FileRepo repo, bool blocking)
    {
        if (blocking)
            repo.Dispose();
        else
            await repo.DisposeAsync();
    }

    // A context whose posted work never runs, as on a UI thread that is blocked on the call: a continuation that was posted to it would never come.
    private sealed class UnpumpedSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
    }
}
