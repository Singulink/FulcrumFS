using FulcrumFS.Journal;

namespace FulcrumFS;

// The events of the public class (the plan's 15.1), end to end: each one reaches the subscribers of the public event with the repository as the
// sender; what the owner queued is raised at the end of the next operation, and what a handler throws there is listed in the next run's result; an
// operation's own corruption comes out of it if it succeeded; a dispose never throws a handler's exception; and every subscriber is called, one
// by one.
[PrefixTestClass]
public sealed class FileRepoEventsTests
{
    public required TestContext TestContext { get; set; }

    // What is queued, raised by the next operation

    [TestMethod]
    public async Task SessionRestarted_IsRaisedAtTheEndOfTheNextOperation_WithTheRepositoryAsTheSender_ButNotForTheFirstSession()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        var raised = new List<(FileRepo Sender, RepoSessionRestartInfo Info)>();

        repo.SessionRestarted += (sender, info) => raised.Add((sender, info));

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);
        raised.ShouldBeEmpty();

        // The take queues what the session start found, and the operation that made it raises it at its end.
        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);
        await repo.Owner.EnsureLockAsync(TestContext.CancellationToken);
        raised.ShouldBeEmpty();

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        (info.TransactionsAbandoned, info.TransactionsEndedAsLost).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Queued_HandlerThatThrows_DoesNotFailTheOperation_AndIsListedInTheNextRunsResultOnce()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var thrown = new InvalidOperationException("The handler failed.");

        repo.SessionRestarted += (_, _) => throw thrown;

        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        var first = await repo.RunHousekeepingAsync(TestContext.CancellationToken);
        var second = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        first.EventHandlerExceptions.ShouldBe([thrown]);
        second.EventHandlerExceptions.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task EverySubscriber_IsCalled_WhenOthersThrow_AndARunListsWhatEachThrew_InOrder()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var first = new InvalidOperationException("The first handler failed.");
        var second = new InvalidOperationException("The second handler failed.");
        var called = new List<string>();

        repo.SessionRestarted += (_, _) =>
        {
            called.Add("first");
            throw first;
        };

        repo.SessionRestarted += (_, _) => called.Add("between");

        repo.SessionRestarted += (_, _) =>
        {
            called.Add("second");
            throw second;
        };

        // A run raises what is queued once it is over, and lists what those handlers throw in its own result.
        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);
        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        called.ShouldBe(["first", "between", "second"]);
        result.EventHandlerExceptions.ShouldBe([first, second]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_RaisesWhatIsQueued_AndNeverThrowsAHandlersException(bool blocking)
    {
        var owners = new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners);
        int raised = 0;

        repo.SessionRestarted += (_, _) =>
        {
            raised++;
            throw new InvalidOperationException("The handler failed.");
        };

        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);
        await repo.Owner.EnsureLockAsync(TestContext.CancellationToken);
        raised.ShouldBe(0);

        if (blocking)
            repo.Dispose();
        else
            await repo.DisposeAsync();

        (raised, repo.Owner.IsDisposed).ShouldBe((1, true));
    }

    // The events of a session start that are not about a restart

    [TestMethod]
    public async Task IndeterminateFilesUnresolved_IsRaisedByTheOperationThatOpensARepositoryWithLostFilesAtTheThreshold()
    {
        var h = await RepoHousekeepingTestHarness.CreateAsync();

        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false);

        await h.DisposeAsync();

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<(FileRepo Sender, RepoUnresolvedFilesInfo Info)>();

        repo.IndeterminateFilesUnresolved += (sender, info) => raised.Add((sender, info));

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        (info.LostFileCount, info.HasResolver).ShouldBe((RepoEvents.IndeterminateFilesThreshold, false));
    }

    [TestMethod]
    public async Task HousekeepingOverdue_IsRaisedByTheOperationThatOpensARepositoryWhoseLastRunIsOverAWeekOld()
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        var lastRun = RepoOwnerTestHarness.StartTime - TimeSpan.FromDays(8);
        RepoLastRunFile.Write(owners.Layout.LastRunFilePath, lastRun).ShouldBeTrue();

        await using var repo = FileRepoTestHarness.NewRepo(owners);
        var raised = new List<(FileRepo Sender, RepoHousekeepingOverdueInfo Info)>();

        repo.HousekeepingOverdue += (sender, info) => raised.Add((sender, info));

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        (info.Reason, info.LastCompletedRun).ShouldBe((RepoHousekeepingOverdueReason.LastRunTooOld, lastRun));
    }

    // The report of a run

    [TestMethod]
    public async Task HousekeepingRunCompleted_IsRaisedBeforeTheCallReturns_WithItsResult_AndWhatItsHandlerThrowsIsListedInTheNextRunsResult()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<(FileRepo Sender, FileRepoRunResult Result, FileRepoRunResult? LastRun)>();

        repo.HousekeepingRunCompleted += (sender, result) =>
        {
            raised.Add((sender, result, sender.LastRun));

            if (raised.Count is 1)
                throw thrown;
        };

        var first = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        raised.ShouldBe([(repo, first, first)]);
        first.EventHandlerExceptions.ShouldBeEmpty();

        var second = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        raised.Count.ShouldBe(2);
        second.EventHandlerExceptions.ShouldBe([thrown]);
    }

    // An operation's own corruption, as the fetches and the adds raise it

    [TestMethod]
    public async Task OwnCorruption_IsRaisedThroughTheInterface_AndComesOutOfAnOperationThatSucceeded_OrIsListedForOneThatFailed()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var damage = new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, FileId.CreateSequential(), "thumb", "thumb.x.alias");
        var thrown = new InvalidOperationException("The handler failed.");
        var raised = new List<(IReadOnlyFileRepo Sender, RepoCorruptionInfo Info)>();

        IReadOnlyFileRepo view = repo;
        view.CorruptionDetected += (sender, info) =>
        {
            raised.Add((sender, info));
            throw thrown;
        };

        Should.Throw<InvalidOperationException>(() => repo.EndOperation([damage])).ShouldBeSameAs(thrown);

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        info.FileId.ShouldBe(damage.FileId);
        info.VariantId.ShouldBe("thumb");

        // A call that is failing throws its own exception: what the handler threw waits for the next run.
        repo.EndOperation([damage], isFailing: true);

        raised.Count.ShouldBe(2);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([thrown]);
    }

    [TestMethod]
    public async Task OwnCorruption_SeveralSubscribersThatThrow_AreEachCalled_AndWhatTheyThrowComesOutAsOneAggregate()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var damage = new RepoGroupDamage(RepoGroupDamageKind.MalformedAlias, FileId.CreateSequential(), "thumb", "thumb.x.alias");
        var first = new InvalidOperationException("The first handler failed.");
        var second = new InvalidOperationException("The second handler failed.");

        repo.CorruptionDetected += (_, _) => throw first;
        repo.CorruptionDetected += (_, _) => throw second;

        Should.Throw<AggregateException>(() => repo.EndOperation([damage])).InnerExceptions.ShouldBe([first, second]);
    }

    // Subscribing through the interfaces

    [TestMethod]
    public async Task TransactionCompletionFailed_SubscribedThroughTheInterface_IsTheEventOfTheClass()
    {
        var owners = new RepoOwnerTestHarness();
        await using var repo = await FileRepoTestHarness.CreateAsync(owners);
        var error = new IOException("The commit failed.");
        var raised = new List<(IFileRepo Sender, RepoTransactionCompletionFailureInfo Info)>();
        var transactionId = JournalTransactionId.Create();

        void Handler(IFileRepo sender, RepoTransactionCompletionFailureInfo info) => raised.Add((sender, info));

        IFileRepo view = repo;
        view.TransactionCompletionFailed += Handler;

        repo.Owner.Events.RaiseTransactionCompletionFailed(transactionId, error);

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);
        (info.TransactionId, info.Exception).ShouldBe((transactionId.ToString(), error));

        // Removed through the class.
        repo.TransactionCompletionFailed -= Handler;
        repo.Owner.Events.RaiseTransactionCompletionFailed(transactionId, error);

        raised.Count.ShouldBe(1);
        repo.TransactionCompletionFailedHandler.ShouldBeNull();
    }
}
