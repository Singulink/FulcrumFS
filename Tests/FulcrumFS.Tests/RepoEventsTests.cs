using FulcrumFS.Journal;

namespace FulcrumFS;

// The events of the instance (the plan's 15.1): an event is raised only once the work of the call that raises it is done and its locks are given
// up; what the owner queued is raised by the next operation, and a handler's exception there is listed in the next run's result; the commit's own
// event in each form of commit, whose handler's exception comes out of the commit; a dispose that never throws; a run that raises nothing while it
// runs; and the reports of runs that overlap, with which result takes the exceptions that wait.
[PrefixTestClass]
public sealed class RepoEventsTests
{
    private const string DatabaseCommit = "database commit";
    private const string NoDatabaseCommit = "no database commit";
    private const string Stage = "stage";

    private static readonly TimeSpan Timeout = RepoOwnerTestHarness.Timeout;

    // For the late commit whose take is made to fail. A take that has to succeed is waited for with the usual wait: on a loaded machine it can take longer.
    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(300);

    // What is queued, raised by the next operation

    [TestMethod]
    public async Task Queued_IsRaisedByTheNextOperation_OnceItsWorkIsDoneAndItsLocksAreGivenUp_AndAHandlerCanCallBackIntoTheRepository()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var run = new RepoHousekeeping(h.Owner, h.Repo.Time);
        var transaction = h.Begin();
        var seen = new List<(int Session, bool IsTakeInProgress, RepoRunEntry Entry, bool RolledBack, FileRepoRunOutcome NestedRun)>();

        h.Owner.Events.SessionRestarted = start =>
        {
            // No lock of the instance is held: a run can enter, a call on the same transaction does not wait for the add that raised this,
            // and a housekeeping call is an ordinary one.
            var entry = h.Owner.TryEnterRun(out var entered);
            entered?.Dispose();

            bool rolledBack = transaction.RollbackAsync().AsTask().Wait(Timeout);
            var nested = run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout).GetAwaiter().GetResult();

            seen.Add((h.Owner.SessionCount, h.Owner.IsTakeInProgress, entry, rolledBack, nested.Outcome));
        };

        // The session start that the add's take makes raises nothing itself: the add raises it, at its end.
        h.EndSession();
        await RepoTransactionTestHarness.AddAsync(transaction);

        seen.ShouldBe([(2, false, RepoRunEntry.Entered, true, FileRepoRunOutcome.Completed)]);
        (transaction.EndReason, h.Owner.NoticeCount).ShouldBe((RepoTransactionEndReason.RolledBack, 0));
    }

    [TestMethod]
    public async Task Queued_SessionStart_TellsHowManyTransactionsEndedWithTheSessionBefore_AbandonedAndLost()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var restarts = new List<RepoSessionRestartInfo>();

        // Two transactions that were not staged, and one that was.
        await h.OpenTransactionAsync();
        await h.OpenTransactionAsync();
        await h.StagedTransactionAsync();

        h.Owner.Events.SessionRestarted = restarts.Add;

        h.EndSession();
        await h.Owner.EnsureLockAsync();
        await h.Begin().RollbackAsync();

        var restart = restarts.ShouldHaveSingleItem();
        (restart.TransactionsAbandoned, restart.TransactionsEndedAsLost).ShouldBe((2, 1));

        // A session that had no transaction in memory.
        h.EndSession();
        await h.Owner.EnsureLockAsync();
        await h.Begin().RollbackAsync();

        (restarts.Count, restarts[1].TransactionsAbandoned, restarts[1].TransactionsEndedAsLost).ShouldBe((2, 0, 0));
    }

    [TestMethod]
    public async Task Queued_SessionStart_RaisesNothingForTheFirstSession_NorWhileOnlyTheOwnerHasBeenCalled()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(open: false);
        var raised = new List<string>();

        h.Owner.Events.SessionRestarted = _ => raised.Add($"restarted {h.Owner.SessionCount}");
        h.Owner.Events.IndeterminateFilesUnresolved = _ => raised.Add("warning");

        // The open and the take are calls of the owner: they queue what the session start found, and raise nothing.
        await h.Owner.OpenAsync(create: false);
        h.Owner.NoticeCount.ShouldBe(1);

        // The first session's start is taken off the queue by the next operation, and raises nothing.
        await using (var transaction = h.Begin())
            await RepoTransactionTestHarness.AddAsync(transaction);

        (h.Owner.NoticeCount, raised.Count).ShouldBe((0, 0));

        h.EndSession();
        await h.Owner.EnsureLockAsync();

        (h.Owner.NoticeCount, raised.Count).ShouldBe((1, 0));

        await h.Begin().RollbackAsync();

        raised.ShouldBe(["restarted 2"]);
    }

    [TestMethod]
    public async Task Queued_RaisedByEachCallOnATransactionAndItsStage_ButAReportOfAFailure()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var raised = new List<string?>();

        h.Owner.Events.CorruptionDetected = info => raised.Add(info.JournalFilePath);

        // Queues a report of damage, makes the call, and says whether the call raised the report.
        async Task<bool> RaisedByAsync(Func<Task> call)
        {
            var name = NewLostName(h.Repo.Time);
            h.Owner.ReportDamagedLostFile(name);

            await call();

            return raised.Contains(JournalDirectory.GetRelativePath(name));
        }

        var transaction = h.Begin();
        var existing = new FileId(h.Repo.CreateExistingFile());
        RepoTransactionStage? stage = null;

        (await RaisedByAsync(() => RepoTransactionTestHarness.AddAsync(transaction))).ShouldBeTrue("add");
        (await RaisedByAsync(async () => await transaction.DeleteAsync(existing))).ShouldBeTrue("delete");
        (await RaisedByAsync(async () => stage = await transaction.StageAsync())).ShouldBeTrue("stage");
        (await RaisedByAsync(() => Task.Run(() => stage!.ReportFailure(new RepoTransactionTestHarness.DatabaseFailure())))).ShouldBeFalse("report");
        (await RaisedByAsync(async () => await stage!.CommitAsync())).ShouldBeTrue("commit of the stage, which raises what was queued before");

        await RepoTransactionTestHarness.AddAsync(transaction);
        (await RaisedByAsync(async () => await transaction.CommitAsync(_ => Task.CompletedTask))).ShouldBeTrue("commit");

        await RepoTransactionTestHarness.AddAsync(transaction);
        (await RaisedByAsync(async () => await transaction.CommitWithoutDatabaseAsync())).ShouldBeTrue("commit with no database commit");

        await RepoTransactionTestHarness.AddAsync(transaction);
        var rolledBackStage = await transaction.StageAsync();
        (await RaisedByAsync(async () => await rolledBackStage.RollbackAsync())).ShouldBeTrue("rollback of the stage");

        var other = h.Begin();
        await RepoTransactionTestHarness.AddAsync(other);
        (await RaisedByAsync(async () => await other.RollbackAsync())).ShouldBeTrue("rollback");

        var disposed = h.Begin();
        await RepoTransactionTestHarness.AddAsync(disposed);
        (await RaisedByAsync(async () => await disposed.DisposeAsync())).ShouldBeTrue("dispose");

        h.Owner.NoticeCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Queued_SubscriberThatThrows_DoesNotFailTheOperation_NorKeepTheOthersFromIt_AndIsListedInTheNextRunsResultOnce()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var run = new RepoHousekeeping(h.Owner, h.Repo.Time);
        var thrown = new InvalidOperationException("The handler failed.");
        var called = new List<string>();

        // Each subscriber is called on its own: the one that throws does not keep the event from the one after it, and is listed once.
        h.Owner.Events.SessionRestarted = _ => called.Add("first");
        h.Owner.Events.SessionRestarted += _ => throw thrown;
        h.Owner.Events.SessionRestarted += _ => called.Add("last");

        h.EndSession();
        var (transaction, file) = await h.OpenTransactionAsync();
        var result = await transaction.CommitAsync(_ => Task.CompletedTask);

        (result.Outcome, h.HasGroup(file), h.Owner.Events.WaitingExceptionCount).ShouldBe((JournalCommitOutcome.Committed, true, 1));
        called.ShouldBe(["first", "last"]);

        var first = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);
        var second = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        first.EventHandlerExceptions.ShouldBe([thrown]);
        second.EventHandlerExceptions.ShouldBeEmpty();
        h.Owner.Events.WaitingExceptionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Queued_CallRefusedWhileTheDatabaseCommitRuns_RaisesNothing_AndTheCommitRaisesItOnceItHasReleasedItsLock()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var raisedInDatabaseCommit = new List<bool>();
        bool inDatabaseCommit = false;
        int queuedAfterTheRefusedCalls = 0;

        h.Owner.Events.CorruptionDetected = _ => raisedInDatabaseCommit.Add(inDatabaseCommit);

        var result = await transaction.CommitAsync(async _ =>
        {
            inDatabaseCommit = true;
            h.Owner.ReportDamagedLostFile(NewLostName(h.Repo.Time));

            // Refused, and raising nothing: the commit holds the transaction's lock. A dispose is made by the commit, once the delegate is done.
            await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.RollbackAsync());
            await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.StageAsync());
            await Should.ThrowAsync<InvalidOperationException>(async () => await RepoTransactionTestHarness.AddAsync(transaction, "refused"));
            await transaction.DisposeAsync();

            queuedAfterTheRefusedCalls = h.Owner.NoticeCount;
            inDatabaseCommit = false;
        });

        (result.Outcome, queuedAfterTheRefusedCalls).ShouldBe((JournalCommitOutcome.Committed, 1));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Disposed);
        raisedInDatabaseCommit.ShouldBe([false]);
    }

    // The completion of a commit that failed: the commit's own event

    [TestMethod]
    [DataRow(DatabaseCommit)]
    [DataRow(NoDatabaseCommit)]
    [DataRow(Stage)]
    public async Task CompletionFailed_IsRaisedOnceByTheCommitsOwnCall_AfterWhatIsQueued_OnceItsLockIsReleased(string form)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: _shortWait);
        var (transaction, file) = await h.OpenTransactionAsync();
        var id = transaction.Journal!.TransactionId;
        var raised = new List<string>();
        Exception? error = null;
        bool rolledBack = false;
        IDisposable? away = null;

        h.Owner.Events.CorruptionDetected = _ => raised.Add("queued");
        h.Owner.Events.TransactionCompletionFailed = info =>
        {
            raised.Add(info.TransactionId == id.ToString() ? "completion failed" : $"completion failed for {info.TransactionId}");
            info.TransactionId.ShouldMatch("^[0-9a-f]{16}$");
            error = info.Exception;

            // The transaction is free for its next batch, and a call on it does not wait for the commit that raised this.
            rolledBack = transaction.RollbackAsync().AsTask().Wait(Timeout);
        };

        var result = await CommitAsync(h, transaction, form, () => away = GoAway(h));

        (result.Outcome, result.CompletionFailed).ShouldBe((JournalCommitOutcome.LateCommitFailed, true));
        raised.ShouldBe(["queued", "completion failed"]);
        error.ShouldNotBeNull().ShouldBeSameAs(result.Error);
        (rolledBack, transaction.EndReason).ShouldBe((true, RepoTransactionEndReason.RolledBack));

        // The commit stands: the file is kept for the lost transaction, and no run raises the event again.
        away!.Dispose();
        (await h.Owner.TryEnsureLockAsync(Timeout)).Status.ShouldBe(RepoLockStatus.Held);
        await new RepoHousekeeping(h.Owner, h.Repo.Time).RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (raised.Count, h.HasGroup(file)).ShouldBe((2, true));
    }

    [TestMethod]
    [DataRow(DatabaseCommit)]
    [DataRow(NoDatabaseCommit)]
    [DataRow(Stage)]
    public async Task CompletionFailed_HandlerThatThrows_ThrowsOutOfTheCommit_WhichStandsAllTheSame(string form)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: _shortWait);
        var (transaction, file) = await h.OpenTransactionAsync();
        var thrown = new InvalidOperationException("The handler failed.");
        int calls = 0;
        IDisposable? away = null;

        h.Owner.Events.TransactionCompletionFailed = _ =>
        {
            calls++;
            throw thrown;
        };

        var caught = await Should.ThrowAsync<InvalidOperationException>(async () => await CommitAsync(h, transaction, form, () => away = GoAway(h)));

        // It undoes nothing: the batch is committed for its caller, the transaction is free for its next batch, and the exception is the
        // call's own, so no run lists it.
        caught.ShouldBeSameAs(thrown);
        (calls, transaction.EndReason, transaction.Journal, h.Owner.Events.WaitingExceptionCount).ShouldBe((1, null, null, 0));

        await transaction.DisposeAsync();
        away!.Dispose();
        (await h.Owner.TryEnsureLockAsync(Timeout)).Status.ShouldBe(RepoLockStatus.Held);

        // The dispose that follows does not raise it again.
        (calls, h.HasGroup(file)).ShouldBe((1, true));
    }

    [TestMethod]
    public async Task CompletionFailed_SubscribersThatThrow_AreEachCalled_AndWhatTheyThrowComesOutOfTheCommitAsOneAggregate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(accessWait: _shortWait);
        var (transaction, _) = await h.OpenTransactionAsync();
        var (first, second) = (new InvalidOperationException("first"), new InvalidOperationException("second"));
        var called = new List<string>();
        IDisposable? away = null;

        h.Owner.Events.TransactionCompletionFailed = _ => throw first;
        h.Owner.Events.TransactionCompletionFailed += _ => called.Add("between");
        h.Owner.Events.TransactionCompletionFailed += _ => throw second;
        h.Owner.Events.TransactionCompletionFailed += _ => called.Add("last");

        var caught = await Should.ThrowAsync<AggregateException>(async () => await CommitAsync(h, transaction, NoDatabaseCommit, () => away = GoAway(h)));

        caught.InnerExceptions.ShouldBe([first, second]);
        called.ShouldBe(["between", "last"]);
        h.Owner.Events.WaitingExceptionCount.ShouldBe(0);

        await transaction.DisposeAsync();
        away!.Dispose();
        (await h.Owner.TryEnsureLockAsync(Timeout)).Status.ShouldBe(RepoLockStatus.Held);
    }

    [TestMethod]
    public async Task CompletionFailed_IsNotRaisedForALateCommitThatSucceeded_WhoseSessionStartIsRaisedAsQueued()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var raised = new List<string>();

        h.Owner.Events.SessionRestarted = _ => raised.Add($"restarted {h.Owner.SessionCount}");
        h.Owner.Events.TransactionCompletionFailed = _ => raised.Add("completion failed");

        var result = await transaction.CommitAsync(_ =>
        {
            h.EndSession();
            return Task.CompletedTask;
        });

        result.Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        raised.ShouldBe(["restarted 2"]);
    }

    // A dispose

    [TestMethod]
    public async Task Dispose_OfATransaction_RaisesWhatIsQueued_AndNeverThrowsAHandlersException_WhichIsListedInTheNextRunsResult()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var run = new RepoHousekeeping(h.Owner, h.Repo.Time);
        var (transaction, file) = await h.OpenTransactionAsync();
        var thrown = new InvalidOperationException("The handler failed.");

        h.Owner.Events.CorruptionDetected = _ => throw thrown;
        h.Owner.ReportDamagedLostFile(NewLostName(h.Repo.Time));

        await transaction.DisposeAsync();

        (transaction.EndReason, h.HasGroup(file), h.Owner.NoticeCount).ShouldBe((RepoTransactionEndReason.Disposed, false, 0));

        var result = await run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        result.EventHandlerExceptions.ShouldBe([thrown]);
    }

    [TestMethod]
    public async Task Dispose_OfTheOwner_RaisesWhatIsQueuedOnceNothingIsHeld_AndNeverThrowsAHandlersException()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var seen = new List<(bool IsDisposed, bool IsLockHeld, bool DisposedAgain)>();

        h.Owner.Events.CorruptionDetected = _ =>
        {
            seen.Add((h.Owner.IsDisposed, h.Owner.IsLockHeld, h.Owner.DisposeAsync().AsTask().Wait(Timeout)));
            throw new InvalidOperationException("The handler failed.");
        };

        h.Owner.ReportDamagedLostFile(NewLostName(h.Repo.Time));

        await h.Owner.DisposeAsync();

        // A disposed instance makes no run, so what waits is never listed.
        seen.ShouldBe([(true, false, true)]);
        (h.Owner.NoticeCount, h.Owner.Events.WaitingExceptionCount).ShouldBe((0, 1));
    }

    // A run

    [TestMethod]
    public async Task Run_RaisesNothingWhileItRuns_ThenWhatIsQueued_WithWhatThoseHandlersThrowInItsOwnResult_ThenTheReport()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var before = NewLostName(h.Time);
        var during = NewLostName(h.Time);
        var raised = new List<(string? File, RepoRunEntry Entry)>();
        var thrown = new List<Exception>();
        int raisedWhileRunning = -1;
        (IReadOnlyList<Exception> Listed, int Raised)? report = null;

        h.Owner.Events.CorruptionDetected = notice =>
        {
            // The run has given up its exclusion.
            var entry = h.Owner.TryEnterRun(out var entered);
            entered?.Dispose();

            raised.Add((notice.JournalFilePath, entry));

            var ex = new InvalidOperationException($"The handler failed for {notice.JournalFilePath}.");
            thrown.Add(ex);
            throw ex;
        };

        h.Owner.Events.HousekeepingRunCompleted = result => report = (result.EventHandlerExceptions, raised.Count);

        // One report is queued before the run, and one while it runs, which it does not raise there.
        h.Owner.ReportDamagedLostFile(before);

        h.At(RepoHousekeepingStep.CheckedAndFinished, () =>
        {
            h.Owner.ReportDamagedLostFile(during);
            raisedWhileRunning = raised.Count;
        });

        var result = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        (result.Outcome, raisedWhileRunning).ShouldBe((FileRepoRunOutcome.Completed, 0));
        raised.ShouldBe(
            [(JournalDirectory.GetRelativePath(before), RepoRunEntry.Entered), (JournalDirectory.GetRelativePath(during), RepoRunEntry.Entered)],
            ignoreOrder: true);
        result.EventHandlerExceptions.ShouldBe(thrown, ignoreOrder: true);

        // The report came after the handlers of what was queued, with the result's list filled.
        report.ShouldNotBeNull().Listed.ShouldBeSameAs(result.EventHandlerExceptions);
        report.Value.Raised.ShouldBe(2);
        h.Owner.Events.WaitingExceptionCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task Run_ReportHandlerThatThrows_NeverReachesTheCallOrTheScheduledRun_AndIsListedInTheNextRunsResult()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var fromReports = new List<Exception>();
        var fromQueued = new InvalidOperationException("The handler of a queued event failed.");

        h.Owner.Events.HousekeepingRunCompleted = _ =>
        {
            var ex = new InvalidOperationException($"The handler of report {fromReports.Count + 1} failed.");
            fromReports.Add(ex);
            throw ex;
        };

        var first = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);
        var second = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        // A scheduled run, which nobody waits for, lists what waited first and then what its own raising caught.
        h.Owner.Events.CorruptionDetected = _ => throw fromQueued;
        h.Owner.ReportDamagedLostFile(NewLostName(h.Time));

        var scheduled = await h.Run.TryRunScheduledAsync().WaitAsync(Timeout);

        first.EventHandlerExceptions.ShouldBeEmpty();
        second.EventHandlerExceptions.ShouldBe([fromReports[0]]);
        scheduled.ShouldNotBeNull().EventHandlerExceptions.ShouldBe([fromReports[1], fromQueued]);
        (fromReports.Count, h.Owner.Events.WaitingExceptionCount).ShouldBe((3, 1));
    }

    [TestMethod]
    public async Task Reports_ThatOverlap_ListEachExceptionThatWaitsInExactlyOneResult_TheFirstToFillItsListAfterItWasCaught()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var factory = new RepoTransactionFactory(h.Owner);
        var firstReport = new RepoOwnerTestHarness.Gate();
        var fromFirstReport = new InvalidOperationException("The handler of the first report failed.");
        var fromQueued = new InvalidOperationException("The handler of a queued event failed.");
        int reports = 0;

        h.Owner.Events.CorruptionDetected = _ => throw fromQueued;
        h.Owner.Events.HousekeepingRunCompleted = _ =>
        {
            if (Interlocked.Increment(ref reports) is not 1)
                return;

            firstReport.Enter();
            throw fromFirstReport;
        };

        // The report of the first run is held in its handler. The run has filled its list, and its caller does not have the result yet.
        var first = h.Run.RunAsync(RepoRunCutOff.None);
        firstReport.WaitUntilReached();

        // Meanwhile an operation raises a queued event, whose handler throws: the exception waits.
        h.Owner.ReportDamagedLostFile(NewLostName(h.Time));
        await factory.Begin().DisposeAsync();

        h.Owner.Events.WaitingExceptionCount.ShouldBe(1);

        // A second run is over and reported while the first report goes on, and takes the exception that waited.
        var second = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        second.EventHandlerExceptions.ShouldBe([fromQueued]);
        first.IsCompleted.ShouldBeFalse();

        // The handler of the first report throws after the second run filled its list: the next run to fill its list takes the exception.
        firstReport.Open();
        var firstResult = await first.WaitAsync(Timeout);
        var third = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        firstResult.EventHandlerExceptions.ShouldBeEmpty();
        third.EventHandlerExceptions.ShouldBe([fromFirstReport]);
        h.Run.LastRun.ShouldBeSameAs(third);
        h.Owner.Events.WaitingExceptionCount.ShouldBe(0);
    }

    // The warning about indeterminate files

    [TestMethod]
    public async Task Warning_IsRaisedAtTheFirstCountAtOrOverTheThreshold_AndAgainOnlyAfterACountUnderIt_HandlerOrNot()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();

        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false);

        var warnings = new List<long>();
        void Warned(RepoUnresolvedFilesInfo warning) => warnings.Add(warning.LostFileCount);

        // A new process: its first session start is the instance's first count.
        await using var next = await h.RestartAsync(owner => owner.Events.IndeterminateFilesUnresolved = Warned);
        var factory = new RepoTransactionFactory(next.Owner);

        // A session start of the same instance, raised by an operation after it; the warnings it raised.
        async Task<List<long>> RestartedAsync()
        {
            await next.LoseAndRetakeLockAsync();
            await factory.Begin().DisposeAsync();

            var seen = warnings.ToList();
            warnings.Clear();

            return seen;
        }

        await factory.Begin().DisposeAsync();
        warnings.ShouldBe([RepoEvents.IndeterminateFilesThreshold]);
        warnings.Clear();

        // Still at the threshold: no crossing.
        (await RestartedAsync()).ShouldBeEmpty();

        // Under it, and then at it again: a crossing.
        DeleteLostFile(next);
        (await RestartedAsync()).ShouldBeEmpty();

        next.WriteLost(JournalTransactionId.Create(), next.UtcNow, isReported: false);
        (await RestartedAsync()).ShouldBe([RepoEvents.IndeterminateFilesThreshold]);

        // Without a handler the count is noted all the same: a crossing that nobody was told of is not raised again later.
        next.Owner.Events.IndeterminateFilesUnresolved = null;
        DeleteLostFile(next);
        (await RestartedAsync()).ShouldBeEmpty();

        next.WriteLost(JournalTransactionId.Create(), next.UtcNow, isReported: false);
        (await RestartedAsync()).ShouldBeEmpty();

        next.Owner.Events.IndeterminateFilesUnresolved = Warned;
        (await RestartedAsync()).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Warning_GoesByTheOrderOfTheCounts_NotByTheOrderInWhichSessionStartsAreRaised()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();

        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold - 1; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false);

        var warnings = new List<long>();

        await using var next = await h.RestartAsync(owner => owner.Events.IndeterminateFilesUnresolved = warning => warnings.Add(warning.LostFileCount));
        var factory = new RepoTransactionFactory(next.Owner);

        // A handler of a restart that makes an operation of its own, which raises what is still queued before the raise it was called from goes
        // on: the session start that was queued later is raised first.
        next.Owner.Events.SessionRestarted = _ => factory.Begin().DisposeAsync().AsTask().Wait(Timeout).ShouldBeTrue();

        // The first count is under the threshold.
        await factory.Begin().DisposeAsync();
        warnings.ShouldBeEmpty();

        // Two session starts with only calls of the owner between them, so both are queued: the first counts the threshold, and the second
        // is under it again. The warning that the first made due is taken back, since nothing had raised it.
        next.WriteLost(JournalTransactionId.Create(), next.UtcNow, isReported: false);
        await next.LoseAndRetakeLockAsync();

        DeleteLostFile(next);
        await next.LoseAndRetakeLockAsync();

        next.Owner.NoticeCount.ShouldBe(2);

        await factory.Begin().DisposeAsync();
        warnings.ShouldBeEmpty();

        // The last count was under the threshold, whichever start was raised last. So a count at it is a crossing.
        next.WriteLost(JournalTransactionId.Create(), next.UtcNow, isReported: false);
        await next.LoseAndRetakeLockAsync();
        await factory.Begin().DisposeAsync();

        warnings.ShouldBe([RepoEvents.IndeterminateFilesThreshold]);
    }

    [TestMethod]
    public async Task Warning_FromARunsCount_IsRaisedByTheRun_AfterWhatIsQueued_WithTheLastFailureOfTheResolver()
    {
        var failure = new InvalidOperationException("The database is not there.");
        var resolver = new TestFileResolver { SizeFailure = failure };
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: resolver);
        var raised = new List<string>();
        var warnings = new List<RepoUnresolvedFilesInfo>();

        // The session start counted none. The lost files come afterwards, and are old enough, so a run with a resolver lists them.
        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow - TimeSpan.FromDays(1), isReported: false);

        h.Owner.Events.IndeterminateFilesUnresolved = warning =>
        {
            warnings.Add(warning);
            raised.Add("warning");
        };

        h.Owner.Events.CorruptionDetected = _ => raised.Add("queued");
        h.Owner.Events.HousekeepingRunCompleted = _ => raised.Add("run");
        h.Owner.ReportDamagedLostFile(NewLostName(h.Time));

        var result = await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        raised.ShouldBe(["queued", "warning", "run"]);
        (warnings[^1].LostFileCount, warnings[^1].OldestLostFileAge, warnings[^1].HasResolver, warnings[^1].LastResolverFailure)
            .ShouldBe((RepoEvents.IndeterminateFilesThreshold, TimeSpan.FromDays(1), true, failure));
        (result.LostFileCount, result.ResolverFailure, result.ResolutionSkipped)
            .ShouldBe((RepoEvents.IndeterminateFilesThreshold, failure, ResolutionSkipReason.ResolverFailed));

        // A run that answers says so in the warning that a later count makes due: the last run that asked the resolver found no failure.
        resolver.SizeFailure = null;
        raised.Clear();

        (await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout)).LostFileCount.ShouldBe(0);

        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false);

        await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout);

        raised.ShouldBe(["run", "warning", "run"]);
        (warnings[^1].LostFileCount, warnings[^1].HasResolver, warnings[^1].LastResolverFailure).ShouldBe((RepoEvents.IndeterminateFilesThreshold, true, null));
    }

    [TestMethod]
    public async Task Warning_FromASessionStart_OfAnInstanceWithAResolver_SaysThatOneIsSet_BeforeAnyRun()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync(resolver: new TestFileResolver());

        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false);

        var warnings = new List<RepoUnresolvedFilesInfo>();

        // A new process: the count of its session start is raised by its first operation, and no run has been made by then.
        await using var next = await h.RestartAsync(owner => owner.Events.IndeterminateFilesUnresolved = warnings.Add);
        await new RepoTransactionFactory(next.Owner).Begin().DisposeAsync();

        var warning = warnings.ShouldHaveSingleItem();
        (warning.LostFileCount, warning.HasResolver, warning.LastResolverFailure).ShouldBe((RepoEvents.IndeterminateFilesThreshold, true, null));
    }

    [TestMethod]
    public async Task Warning_FromARunsCount_WithoutAResolver_SaysThatNoneIsSet_AndARunThatCountsNothingRaisesNone()
    {
        await using var h = await RepoHousekeepingTestHarness.CreateAsync();
        var deleted = h.CreateFile();
        var listed = h.CreateFile();
        var warnings = new List<RepoUnresolvedFilesInfo>();

        // Each lists a file that is there: a lost file none of whose files is left is tidied away by the run that builds the map.
        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(listed));

        h.Owner.Events.IndeterminateFilesUnresolved = warnings.Add;

        // Without a resolver a run lists the lost files only when it has a deletion to carry out, for the map of unresolved files.
        (await h.Run.RunAsync(RepoRunCutOff.None).WaitAsync(Timeout)).Steps!.HasCountedLostFiles.ShouldBeFalse();
        warnings.ShouldBeEmpty();

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(TimeSpan.FromSeconds(2));

        var result = await h.Run.RunAsync(h.Due).WaitAsync(Timeout);

        (result.ResolutionSkipped, result.LostFileCount, result.Steps!.LostFilesMapped)
            .ShouldBe((ResolutionSkipReason.NoResolver, RepoEvents.IndeterminateFilesThreshold, RepoEvents.IndeterminateFilesThreshold));
        var warning = warnings.ShouldHaveSingleItem();
        (warning.LostFileCount, warning.HasResolver, warning.LastResolverFailure).ShouldBe((RepoEvents.IndeterminateFilesThreshold, false, null));
    }

    // Helpers

    // The name of a lost file that nothing wrote, for a report of damage.
    private static JournalLostFileName NewLostName(TimeProvider time) => new(JournalTransactionId.Create(), time.GetUtcNow().UtcDateTime);

    private static void DeleteLostFile(RepoHousekeepingTestHarness h)
    {
        h.Directory.LostDirectory.CombineFile(h.LostFiles()[0], PathOptions.None).Delete();
    }

    // The volume goes away once the database commit has returned: the append of the commit's line fails, which ends the session, and the take
    // that the late commit asks for fails for the whole access wait. A report of damage is queued meanwhile.
    private static IDisposable GoAway(RepoTransactionTestHarness h)
    {
        RepoOwnerTestHarness.FailJournalAppends(h.Owner);
        var away = h.FailTakes();
        h.Owner.ReportDamagedLostFile(NewLostName(h.Repo.Time));

        return away;
    }

    // Commits in one of the three forms, with something done once the database commit has returned.
    private static ValueTask<JournalCommitResult> CommitAsync(
        RepoTransactionTestHarness h, RepoTransaction transaction, string form, Action afterDatabaseCommit)
    {
        switch (form)
        {
            case DatabaseCommit:
                return transaction.CommitAsync(_ =>
                {
                    afterDatabaseCommit();
                    return Task.CompletedTask;
                });
            case NoDatabaseCommit:
                h.Factory.StepHook = (step, _) =>
                {
                    if (step is RepoTransactionStep.DatabaseCommitReturned)
                        afterDatabaseCommit();
                };

                return transaction.CommitWithoutDatabaseAsync();
            default:
                return CommitStageAsync(transaction, afterDatabaseCommit);
        }

        static async ValueTask<JournalCommitResult> CommitStageAsync(RepoTransaction transaction, Action afterDatabaseCommit)
        {
            var stage = await transaction.StageAsync();
            afterDatabaseCommit();

            return await stage.CommitAsync();
        }
    }
}
