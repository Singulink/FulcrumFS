using System.Diagnostics;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The take as something that belongs to the instance: callers that wait for it with a bound of their own and give up without stopping it, the run that a
// session start waits for, the checks of an idle instance, and a dispose in the middle of it all.
[PrefixTestClass]
public sealed class RepoOwnerTakeTests
{
    // A wait that is meant to run out. Nothing is asserted about what a take has got done within it, which depends on how busy the machine is: the
    // tests wait for the take to reach a step instead.
    private static readonly TimeSpan _short = TimeSpan.FromMilliseconds(200);

    // The bound of a caller

    [TestMethod]
    public async Task Take_CallerGivesUp_TheSessionStartCompletesWithoutIt_AndItsFindingsAreKept()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(stopped);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(stopped);
        RepoOwnerTestHarness.FailHealthCheck(stopped);

        await using var owner = h.NewOwner(accessWait: _short);
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.SessionIdWritten);

        // The operation that causes the take waits no longer than its bound, the usual access wait, which covers the session start too.
        var stopwatch = Stopwatch.StartNew();
        var result = await owner.TryEnsureLockAsync();

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        (result.Status, result.IsHeld, result.Error).ShouldBe((RepoLockStatus.TimedOut, false, null));

        // The take is still under way, and it is the instance's: nothing was stopped by the caller that gave up. A caller that gives up now is told
        // that a take which has the lock file goes on.
        gate.WaitUntilReached();
        (owner.IsTakeInProgress, owner.IsLockHeld, owner.SessionCount).ShouldBe((true, false, 0));
        (await owner.TryEnsureLockAsync(TimeSpan.Zero)).IsTakeInProgress.ShouldBeTrue();
        h.StateInJournal(open).ShouldBe(JournalReadState.NotStaged);

        // An operation that needs the lock meanwhile waits for that take and starts no other. One that cannot go on without the lock throws.
        var timeout = await Should.ThrowAsync<TimeoutException>(async () => await owner.EnsureLockAsync());

        timeout.InnerException.ShouldBeNull();
        var patient = owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout).AsTask();
        patient.IsCompleted.ShouldBeFalse();

        gate.Open();

        // The start goes on to completion by itself.
        (await patient.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
        (owner.IsTakeInProgress, owner.IsLockHeld, owner.SessionCount).ShouldBe((false, true, 1));
        h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
        h.HasGroup(openFile).ShouldBeFalse();
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);

        // What it found is kept by the instance for the next operation that finishes its work, whichever that is.
        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Journal.TransactionsRolledBack, start.Journal.TransactionsMadeLost).ShouldBe((1, 1));
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);

        // The caller that gave up finds the lock held when it comes back.
        (await owner.TryEnsureLockAsync(TimeSpan.Zero)).Status.ShouldBe(RepoLockStatus.Held);
    }

    [TestMethod]
    public async Task Take_NobodyWaitsForIt_StillCompletes()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.JournalSessionStarted);

        // A bound of zero looks at what is there and waits for nothing, but the take it caused has begun.
        (await owner.TryEnsureLockAsync(TimeSpan.Zero)).Status.ShouldBe(RepoLockStatus.TimedOut);

        gate.WaitUntilReached();
        (await owner.TryEnsureLockAsync(TimeSpan.Zero)).IsTakeInProgress.ShouldBeTrue();
        gate.Open();

        // The lock is held a moment before the take is over.
        await WaitUntilAsync(() => owner.IsLockHeld && !owner.IsTakeInProgress);
        owner.SessionCount.ShouldBe(1);
        RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().Kind.ShouldBe(RepoOwnerNoticeKind.SessionStarted);
    }

    [TestMethod]
    public async Task Take_SeveralCallers_OneTake_EachWithItsOwnBoundAndCancellation()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();
        int takes = 0;
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.SessionIdWritten);
        var counting = owner.StepHook!;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);

            counting(step);
        };

        using var cancellation = new CancellationTokenSource();

        var impatient = owner.TryEnsureLockAsync(_short).AsTask();
        var cancelled = owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout, cancellation.Token).AsTask();
        var throwing = owner.EnsureLockAsync(cancellation.Token).AsTask();
        var patient = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await owner.TryEnsureLockAsync())).ToList();
        var opening = owner.OpenAsync(create: false);

        gate.WaitUntilReached();

        // One gives up because its bound ran out, and two because their caller cancelled. None of that stops the take.
        (await impatient.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.TimedOut);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled.WaitAsync(RepoOwnerTestHarness.Timeout));
        await Should.ThrowAsync<OperationCanceledException>(() => throwing.WaitAsync(RepoOwnerTestHarness.Timeout));

        owner.IsTakeInProgress.ShouldBeTrue();
        patient.ShouldAllBe(task => !task.IsCompleted);
        opening.IsCompleted.ShouldBeFalse();

        gate.Open();

        foreach (var task in patient)
            (await task.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);

        await opening.WaitAsync(RepoOwnerTestHarness.Timeout);

        // Everybody waited for the same take, and one session was started.
        (takes, owner.SessionCount).ShouldBe((1, 1));
        RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem();
    }

    [TestMethod]
    public async Task Take_AlreadyCancelledToken_ThrowsBeforeAnythingIsStarted()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var cancelled = new CancellationToken(canceled: true);

        await Should.ThrowAsync<OperationCanceledException>(async () => await owner.EnsureLockAsync(cancelled));
        await Should.ThrowAsync<OperationCanceledException>(async () => await owner.TryEnsureLockAsync(cancelled));
        await Should.ThrowAsync<OperationCanceledException>(() => owner.OpenAsync(create: true, cancelled));

        (owner.IsTakeInProgress, owner.IsLockHeld).ShouldBe((false, false));
        h.BaseDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Take_ThatFails_IsMadeAgainWithinTheBound_AndByTheNextOperationAfterIt()
    {
        var h = new RepoOwnerTestHarness();

        await h.CreateRepositoryAsync();
        await using var owner = h.NewRealTimeOwner(accessWait: RepoOwnerTestHarness.Timeout);
        int takes = 0;

        // The volume is away for the first three takes.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted && Interlocked.Increment(ref takes) <= 3)
                throw new IOException("The volume is away.");
        };

        await owner.EnsureLockAsync();

        (takes, owner.IsLockHeld, owner.SessionCount).ShouldBe((4, true, 1));

        // And once the bound has run out, the next operation makes the take: no instance is ever left faulted.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        takes = 0;

        var result = await owner.TryEnsureLockAsync(TimeSpan.FromMilliseconds(1));
        result.Status.ShouldBe(RepoLockStatus.TimedOut);

        // That take starts a new session, as every take does.
        await owner.EnsureLockAsync();
        (owner.IsLockHeld, owner.SessionCount).ShouldBe((true, 2));
    }

    // An open: what the first operation would do, at a time the caller chooses

    [TestMethod]
    public async Task Open_WhileAnotherInstanceHoldsTheLock_SucceedsOnceThatInstanceLetsGoWithinTheBound()
    {
        var h = new RepoOwnerTestHarness();
        var first = await h.OpenNewOwnerAsync();
        await using var second = h.NewOwner();
        int takes = 0;

        second.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);
        };

        // The open's takes fail against the lock and are made again, as an operation's are.
        var opening = second.OpenAsync(create: false);

        await WaitUntilAsync(() => Volatile.Read(ref takes) >= 3);
        (opening.IsCompleted, second.IsLockHeld).ShouldBe((false, false));

        await first.DisposeAsync();
        await opening.WaitAsync(RepoOwnerTestHarness.Timeout);

        (second.IsLockHeld, second.SessionCount).ShouldBe((true, 1));
    }

    [TestMethod]
    public async Task Open_TakeThatHangs_ThrowsATimeoutWhenItsBoundRunsOut_AndTheTakeCompletesByItself()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner(accessWait: _short);
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.LockOpened);

        // The take is held up, as by a volume that does not answer, so none finishes within the bound and there is no failure to throw. That
        // alone is a timeout, with nothing inside it, and it reads as an operation's does.
        var stopwatch = Stopwatch.StartNew();
        var timeout = await Should.ThrowAsync<TimeoutException>(() => owner.OpenAsync(create: true));

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        timeout.InnerException.ShouldBeNull();
        timeout.Message.ShouldBe((await Should.ThrowAsync<TimeoutException>(async () => await owner.EnsureLockAsync())).Message);

        // The take is the instance's and goes on by itself.
        gate.WaitUntilReached();
        (owner.IsTakeInProgress, owner.IsLockHeld, owner.SessionCount).ShouldBe((true, false, 0));

        gate.Open();
        await WaitUntilAsync(() => owner.IsLockHeld && !owner.IsTakeInProgress);

        // It was the open's own take, so it created the repository, and the next open finds the lock held.
        owner.SessionCount.ShouldBe(1);
        h.Layout.IsRepository.ShouldBeTrue();
        await owner.OpenAsync(create: true);
    }

    [TestMethod]
    public async Task Open_Create_BehindATakeUnderWayThatWasNotAskedToCreate_MakesItsOwnTakeAtOnce_AndCreates()
    {
        var h = new RepoOwnerTestHarness();

        // A delay between two takes that no test waits out: whatever is made again after it is not made in this test.
        var owner = h.NewOwner(takeRetryDelay: RepoOwnerTestHarness.Timeout);
        int takes = 0;
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.TakeStarted);
        var holding = owner.StepHook!;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);

            holding(step);
        };

        // An operation's take is under way in a directory that holds no repository. It creates nothing.
        var operation = owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout).AsTask();
        gate.WaitUntilReached();

        var stopwatch = Stopwatch.StartNew();
        var opening = owner.OpenAsync(create: true);
        opening.IsCompleted.ShouldBeFalse();

        // That take fails. It was not the open's own, so the open neither throws what it failed with nor waits before it tries again: it makes
        // its own take, which creates.
        gate.Open();
        await opening.WaitAsync(RepoOwnerTestHarness.Timeout);

        stopwatch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout / 2);
        (takes, owner.IsLockHeld, owner.SessionCount).ShouldBe((2, true, 1));
        h.Layout.IsRepository.ShouldBeTrue();

        // The operation is still waiting to make its take again. A dispose ends that wait at once too.
        operation.IsCompleted.ShouldBeFalse();
        await owner.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        (await operation.WaitAsync(RepoOwnerTestHarness.Timeout / 2)).Status.ShouldBe(RepoLockStatus.Disposed);
        takes.ShouldBe(2);
    }

    [TestMethod]
    public async Task Open_Create_BehindATakeUnderWayThatHangs_IsBoundedAsAWhole()
    {
        var h = new RepoOwnerTestHarness();
        var owner = h.NewOwner(accessWait: _short);
        int takes = 0;
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.TakeStarted);
        var holding = owner.StepHook!;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);

            holding(step);
        };

        // An operation's take, which creates nothing, is under way and is held up.
        var operation = owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout).AsTask();
        gate.WaitUntilReached();

        // The open's bound is counted from its call and covers the wait for that take as well as its own, which it never gets to make.
        var stopwatch = Stopwatch.StartNew();
        var timeout = await Should.ThrowAsync<TimeoutException>(() => owner.OpenAsync(create: true));

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        timeout.InnerException.ShouldBeNull();
        h.BaseDirectory.GetChildEntries().ShouldBeEmpty();

        // The open that gave up left no take of its own behind: the takes that the operation goes on making create nothing.
        gate.Open();
        await WaitUntilAsync(() => Volatile.Read(ref takes) >= 3);
        await owner.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        (await operation.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Disposed);
        h.BaseDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Open_CancelledWhileItWaitsForATake_ThrowsAtOnce_AndTheTakeGoesOn()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.LockOpened);
        using var cancellation = new CancellationTokenSource();

        var opening = owner.OpenAsync(create: false, cancellation.Token);
        gate.WaitUntilReached();
        opening.IsCompleted.ShouldBeFalse();

        // The token cancels the caller's wait and never a take.
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => opening.WaitAsync(RepoOwnerTestHarness.Timeout));
        (owner.IsTakeInProgress, owner.IsLockHeld).ShouldBe((true, false));

        gate.Open();
        await WaitUntilAsync(() => owner.IsLockHeld);
        owner.SessionCount.ShouldBe(1);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_CancelledOrDisposedBetweenTwoTakes_EndsItsWaitAtOnce(bool dispose)
    {
        var h = new RepoOwnerTestHarness();
        await using var first = await h.OpenNewOwnerAsync();

        // A delay between two takes that no test waits out.
        await using var second = h.NewOwner(takeRetryDelay: RepoOwnerTestHarness.Timeout);
        int takes = 0;

        second.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);
        };

        using var cancellation = new CancellationTokenSource();

        // The first take fails against the lock of the other instance, and the open waits to make the take again.
        var opening = second.OpenAsync(create: false, cancellation.Token);
        await WaitUntilAsync(() => Volatile.Read(ref takes) is 1 && !second.IsTakeInProgress);
        opening.IsCompleted.ShouldBeFalse();

        var stopwatch = Stopwatch.StartNew();

        if (dispose)
        {
            await second.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);
            await Should.ThrowAsync<ObjectDisposedException>(() => opening.WaitAsync(RepoOwnerTestHarness.Timeout));
        }
        else
        {
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => opening.WaitAsync(RepoOwnerTestHarness.Timeout));
        }

        // Well within the delay, and no other take was made for it.
        stopwatch.Elapsed.ShouldBeLessThan(RepoOwnerTestHarness.Timeout / 2);
        (takes, second.IsTakeInProgress, second.IsLockHeld).ShouldBe((1, false, false));
        first.ConfirmOwnership().ShouldBeTrue();
    }

    [TestMethod]
    public async Task Open_DisposedWhileItWaitsForATake_ThrowsAtOnce()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        // The dispose waits as long for the take as an open does, so the bound is one that does not run out before the dispose is made.
        var owner = h.NewOwner(accessWait: TimeSpan.FromSeconds(5));
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.LockOpened);

        var opening = owner.OpenAsync(create: false);
        gate.WaitUntilReached();

        // The dispose ends the wait of the open before it waits for the take itself.
        var disposing = owner.DisposeAsync().AsTask();
        await Should.ThrowAsync<ObjectDisposedException>(() => opening.WaitAsync(RepoOwnerTestHarness.Timeout));

        gate.Open();
        await disposing.WaitAsync(RepoOwnerTestHarness.Timeout);

        (owner.IsLockHeld, owner.SessionCount).ShouldBe((false, 0));
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    // The run that a session start waits for

    [TestMethod]
    public async Task Run_IsCancelledByAFailedCheck_AndASessionStartWaitsForItToReturn()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);

        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);
        run.ShouldNotBeNull();
        owner.TryEnterRun(out var second).ShouldBe(RepoRunEntry.RunInProgress);
        second.ShouldBeNull();
        run.CancellationToken.IsCancellationRequested.ShouldBeFalse();

        // A check that fails, wherever it is made, cancels the run in progress.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        run.CancellationToken.IsCancellationRequested.ShouldBeTrue();

        // A run never takes the lock: one that finds it not held does not start.
        owner.TryEnterRun(out _).ShouldBe(RepoRunEntry.NotOwner);

        // The next take starts a session, as every take does. The run has not returned yet, and the start waits for it before it writes its ID:
        // the journal's part of a start and the first step of a run must not overlap.
        using var lockOpened = new ManualResetEventSlim();
        int idsWritten = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockOpened)
                lockOpened.Set();

            if (step is RepoOwnerStep.SessionIdWriting)
                Interlocked.Increment(ref idsWritten);
        };

        // This is the wait that the bound exists for: an operation gives up after its access wait, however long the run takes to return.
        (await owner.TryEnsureLockAsync(_short)).Status.ShouldBe(RepoLockStatus.TimedOut);

        // The take has the lock file and is waiting for the run, and goes on by itself.
        lockOpened.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        var result = await owner.TryEnsureLockAsync(TimeSpan.Zero);

        (result.Status, result.IsTakeInProgress).ShouldBe((RepoLockStatus.TimedOut, true));
        (owner.SessionCount, open.State, Volatile.Read(ref idsWritten)).ShouldBe((1, JournalTransactionState.Open, 0));

        var waiting = owner.TryEnsureLockAsync().AsTask();
        await Task.Delay(50);
        waiting.IsCompleted.ShouldBeFalse();

        run.Dispose();

        (await waiting.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
        (owner.SessionCount, open.State).ShouldBe((2, JournalTransactionState.Abandoned));

        // The next run starts from the state on disk.
        owner.TryEnterRun(out var next).ShouldBe(RepoRunEntry.Entered);
        next!.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        next.Dispose();
    }

    [TestMethod]
    public async Task Run_FirstStepThroughTheOwner_FinishesWhatASessionStartLeft()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(stopped);
        RepoOwnerTestHarness.FailHealthCheck(stopped);

        await using var owner = h.NewOwner();

        // The group cannot be moved while the session start goes through it, so the start leaves the rollback for a run.
        owner.Groups.MovingHook = _ => throw new IOException("A reader has a file of the group open.");
        await owner.EnsureLockAsync();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Journal.RollbacksUnfinished, start.LeftUnfinishedWork).ShouldBe((1, true));
        owner.TakeRunDue().ShouldBe(RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork);
        h.StateInJournal(open).ShouldBe(JournalReadState.RollingBack);
        owner.Groups.GetState(openFile).ShouldBe(RepoGroupState.PendingDeletion);
        owner.Journal.TryGetFileStatus(openFile, out _).ShouldBeTrue();

        owner.Groups.MovingHook = null;
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        {
            var check = await owner.Journal.FinishRollbacksAsync(run!.CancellationToken);
            (check.IsOwner, check.Finished).ShouldBe((true, 1));
        }

        h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
        owner.Groups.GetState(openFile).ShouldBe(RepoGroupState.NotFound);
        owner.Journal.TransactionCount.ShouldBe(0);
    }

    // The checks of an idle instance

    [TestMethod]
    public async Task IdleInstance_StopsChecking_AndTheNextOperationChecksBeforeItGoesOn()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        int probes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                probes++;
        };

        // While the instance is being used, a health check probes.
        h.Time.Advance(TimeSpan.FromMinutes(59));
        owner.RunHealthCheck();
        (probes, owner.HealthChecksActive, owner.IsLockHeld).ShouldBe((1, true, true));

        // Once it has not been used for the interval, the checks stop without a probe, so that an idle repository costs no I/O. The lock stays held.
        h.Time.Advance(TimeSpan.FromMinutes(61));
        owner.RunHealthCheck();
        (probes, owner.HealthChecksActive, owner.IsLockHeld).ShouldBe((1, false, true));

        // The next operation checks before it goes on, and the checks start again. No take is made and no session is started.
        await owner.EnsureLockAsync();

        (probes, owner.HealthChecksActive, owner.IsLockHeld, owner.SessionCount).ShouldBe((2, true, true, 1));
        open.State.ShouldBe(JournalTransactionState.Open);

        // Operations that follow look no further.
        await owner.EnsureLockAsync();
        probes.ShouldBe(2);
    }

    [TestMethod]
    public async Task IdleInstance_TheLockDiedMeanwhile_TheNextOperationTakesItAgain()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var sessionId = owner.SessionId;

        h.Time.Advance(TimeSpan.FromHours(2));
        owner.RunHealthCheck();
        owner.HealthChecksActive.ShouldBeFalse();

        RepoOwnerTestHarness.FailNextProbe(owner);
        await owner.EnsureLockAsync();

        // The check failed, which ended the session and gave the lock up, and the same call went on to make the take, which starts a new session
        // although nobody else had the lock.
        (owner.IsLockHeld, owner.SessionCount, open.State).ShouldBe((true, 2, JournalTransactionState.Abandoned));
        owner.SessionId.ShouldNotBe(sessionId);
    }

    [TestMethod]
    public async Task HealthCheckTimer_FailedCheck_GivesTheLockUp_AndTheNextOperationTakesItBack()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewRealTimeOwner(RepoOwnerTestHarness.Timeout, healthCheckInterval: TimeSpan.FromMilliseconds(40));
        await owner.OpenAsync(create: true);
        int probes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                Interlocked.Increment(ref probes);
        };

        // The timer checks for as long as the instance is being used.
        for (int i = 0; i < 1000 && Volatile.Read(ref probes) < 3; i++)
        {
            await owner.EnsureLockAsync();
            await Task.Delay(20);
        }

        Volatile.Read(ref probes).ShouldBeGreaterThanOrEqualTo(3);
        owner.IsLockHeld.ShouldBeTrue();

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                throw new IOException("The volume has gone.");
        };

        for (int i = 0; i < 1000 && owner.IsLockHeld; i++)
        {
            await owner.TryEnsureLockAsync(TimeSpan.Zero);
            await Task.Delay(20);
        }

        owner.IsLockHeld.ShouldBeFalse();

        // The next operation takes the lock back, with a new session. How many sessions there were before it depends on timing: a
        // call of the loop above that lands between two failed checks takes the lock, and the timer's next check gives it up again.
        int sessionsBefore = owner.SessionCount;
        owner.StepHook = null;
        await owner.EnsureLockAsync();
        (owner.IsLockHeld, owner.SessionCount).ShouldBe((true, sessionsBefore + 1));
    }

    // Disposing

    [TestMethod]
    public async Task Dispose_WhileATakeIsUnderWay_StopsItAndWaitsNoLongerThanTheAccessWait()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        // A take that the dispose can stop: it is between two steps and observes the cancellation at the next.
        var owner = h.NewOwner();
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.SessionIdWritten);
        var waiting = owner.TryEnsureLockAsync().AsTask();
        gate.WaitUntilReached();

        var disposing = owner.DisposeAsync().AsTask();
        gate.Open();
        await disposing.WaitAsync(RepoOwnerTestHarness.Timeout);

        (await waiting.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Disposed);
        owner.IsLockHeld.ShouldBeFalse();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // A take that hangs, as on a volume that has stopped answering: the dispose returns after the access wait, and the take gives up what it
        // holds when it ends.
        var hanging = h.NewOwner(accessWait: _short);
        var hang = RepoOwnerTestHarness.HoldAt(hanging, RepoOwnerStep.TakeCompleting);
        _ = hanging.TryEnsureLockAsync(TimeSpan.Zero);
        hang.WaitUntilReached();

        var stopwatch = Stopwatch.StartNew();
        await hanging.DisposeAsync();
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        Should.Throw<IOException>(() => RepoLockFile.Open(h.Layout.LockFilePath).Dispose());

        hang.Open();
        await WaitUntilAsync(() => !hanging.IsTakeInProgress);

        hanging.IsLockHeld.ShouldBeFalse();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    [TestMethod]
    public async Task Dispose_CancelsTheRunInProgress_AndWaitsForItToReturn()
    {
        var h = new RepoOwnerTestHarness();
        var owner = await h.OpenNewOwnerAsync();
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        var disposing = owner.DisposeAsync().AsTask();
        await WaitUntilAsync(() => run!.CancellationToken.IsCancellationRequested);
        await Task.Delay(50);

        // The lock is given up only when the run has returned: only the owner changes a repository.
        disposing.IsCompleted.ShouldBeFalse();
        Should.Throw<IOException>(() => RepoLockFile.Open(h.Layout.LockFilePath).Dispose());

        run!.Dispose();
        await disposing.WaitAsync(RepoOwnerTestHarness.Timeout);

        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    [TestMethod]
    [DataRow("TakeStarted")]
    [DataRow("LockOpened")]
    [DataRow("SessionIdWritten")]
    public async Task Dispose_TakeHeldUpForLongerThanTheAccessWait_ChangesNothingMoreWhenItGoesOn(string heldAt)
    {
        var step = Enum.Parse<RepoOwnerStep>(heldAt);
        var h = new RepoOwnerTestHarness();

        // An instance with an open and a staged transaction loses the lock to a volume that goes away for a moment, and has not taken it back yet.
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        RepoOwnerTestHarness.FailHealthCheck(owner);
        var sessionId = h.ReadSessionIdOnDisk();

        // Another instance starts a take, which is held up, as by a volume that does not answer, for longer than its dispose waits for it.
        var disposed = h.NewOwner(accessWait: TimeSpan.FromMilliseconds(100));
        var steps = new List<RepoOwnerStep>();
        disposed.StepHook = steps.Add;
        var gate = RepoOwnerTestHarness.HoldAt(disposed, step);

        var waiting = disposed.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout).AsTask();
        gate.WaitUntilReached();
        var idWhenHeld = h.ReadSessionIdOnDisk();

        await disposed.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);
        (await waiting.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Disposed);

        // The take goes on after the instance was disposed. Only an operation of the application takes the lock, and the application has let this
        // instance go, so it must change nothing more.
        gate.Open();
        await WaitUntilAsync(() => !disposed.IsTakeInProgress);

        // It went no further than where it was held up: it opened no lock file after that, wrote no session ID and started no session.
        steps.FindLast(s => s is not RepoOwnerStep.DisposeMarked).ShouldBe(step);
        h.ReadSessionIdOnDisk().ShouldBe(idWhenHeld);
        (disposed.IsLockHeld, disposed.SessionCount, disposed.NoticeCount, disposed.RunDue).ShouldBe((false, 0, 0, RepoRunDue.None));

        // In particular the journal's part of a session start, which goes on to put its carry in place whatever its token says once it has made
        // its first change, was not begun: the transactions of the first instance are in the journal as they were.
        h.StateInJournal(open).ShouldBe(JournalReadState.NotStaged);
        h.StateInJournal(staged).ShouldBe(JournalReadState.Staged);
        h.HasGroup(openFile).ShouldBeTrue();

        // And it closed what it had opened.
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // Only a take that had got as far as its write before the dispose has written an ID.
        if (step is RepoOwnerStep.SessionIdWritten)
            idWhenHeld.ShouldNotBe(sessionId);
        else
            idWhenHeld.ShouldBe(sessionId);

        // The first instance takes the lock again, which starts a new session whatever the file holds.
        await owner.EnsureLockAsync();

        (owner.SessionCount, open.State, staged.State).ShouldBe((2, JournalTransactionState.Abandoned, JournalTransactionState.Lost));
    }

    [TestMethod]
    public async Task Dispose_WhileTheCheckOfAnIdleInstanceIsHeldUp_TheTakeDoesNotGoOnToTakeTheLock()
    {
        var h = new RepoOwnerTestHarness();
        var owner = h.NewOwner(accessWait: TimeSpan.FromMilliseconds(100));

        // One take without a bound: the access wait is short for the dispose below, and an open is bounded by it.
        await owner.TakeOnceAsync(create: true);
        var sessionId = h.ReadSessionIdOnDisk();

        // The instance has not been used for a while, so its next operation checks the lock in place of a take.
        h.Time.Advance(TimeSpan.FromHours(2));
        owner.RunHealthCheck();
        owner.HealthChecksActive.ShouldBeFalse();

        var steps = new List<RepoOwnerStep>();
        owner.StepHook = steps.Add;
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.Probing);

        var waiting = owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout).AsTask();
        gate.WaitUntilReached();

        await owner.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);
        (await waiting.WaitAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Disposed);

        // The dispose gave the lock up without waiting for the check.
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        gate.Open();
        await WaitUntilAsync(() => !owner.IsTakeInProgress);

        // The check finds its lock given up, and the take does not go on to take the lock for an instance that was disposed.
        steps.ShouldNotContain(RepoOwnerStep.LockOpened);
        steps.ShouldNotContain(RepoOwnerStep.SessionIdWriting);
        owner.IsLockHeld.ShouldBeFalse();
        h.ReadSessionIdOnDisk().ShouldBe(sessionId);
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    [TestMethod]
    [DataRow("Probing")]
    [DataRow("SessionIdChecking")]
    public async Task Dispose_WhileAnOwnershipCheckIsHeldUp_DoesNotWaitForIt_AndTheCheckDoesNotConfirm(string heldAt)
    {
        var h = new RepoOwnerTestHarness();
        var owner = await h.OpenNewOwnerAsync();
        var gate = RepoOwnerTestHarness.HoldAt(owner, Enum.Parse<RepoOwnerStep>(heldAt));

        // A health check, or a check that the journal asks for, is inside its probe or its read on a volume that does not answer. The hook stands
        // for that: no lock is held where it is called, as none is held across the write and the read themselves.
        var check = Task.Run(owner.ConfirmOwnership);
        gate.WaitUntilReached();

        var stopwatch = Stopwatch.StartNew();
        await owner.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        // The dispose did not wait for the check, and the lock is free for another instance.
        check.IsCompleted.ShouldBeFalse();
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        gate.Open();

        // The check comes back to a lock that was given up under it. Its session ID is still on disk, and it does not confirm for that.
        (await check.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBeFalse();
        owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public async Task GiveUp_WhileAnotherCheckIsHeldUp_DoesNotWaitForIt()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int checks = 0;

        // The first check is held up after its probe; the second finds the lock handle dead.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdChecking && Interlocked.Increment(ref checks) is 1)
            {
                held.Set();
                release.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
            }
            else if (step is RepoOwnerStep.Probing && Volatile.Read(ref checks) is 1)
            {
                throw new IOException("The volume has gone.");
            }
        };

        var first = Task.Run(owner.ConfirmOwnership);
        held.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();

        // The second check gives the lock up at once, although the first is still inside its own.
        var second = Task.Run(owner.ConfirmOwnership);

        (await second.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBeFalse();
        owner.IsLockHeld.ShouldBeFalse();
        first.IsCompleted.ShouldBeFalse();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        release.Set();
        (await first.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBeFalse();

        // The next operation takes the lock again, which starts a new session: the transaction ended with the one before.
        owner.StepHook = null;
        await owner.EnsureLockAsync();
        (owner.SessionCount, open.State).ShouldBe((2, JournalTransactionState.Abandoned));
    }

    [TestMethod]
    public async Task Dispose_SeenByATakeBeforeItsLifetimeIsCancelled_IsStillADispose()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        var owner = h.NewOwner(accessWait: TimeSpan.FromMilliseconds(100));
        var take = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.TakeCompleting);
        var dispose = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.DisposeMarked);

        var opening = owner.TakeOnceAsync();
        take.WaitUntilReached();

        // The dispose has marked the instance and has not cancelled its lifetime yet when the take goes on to say that the lock is held.
        var disposing = Task.Run(async () => await owner.DisposeAsync());
        dispose.WaitUntilReached();
        take.Open();

        // The take sees the mark, and that is a dispose whatever the token says at that moment: the caller is told that the instance is disposed,
        // and not that something was cancelled.
        await Should.ThrowAsync<ObjectDisposedException>(() => opening.WaitAsync(RepoOwnerTestHarness.Timeout));

        dispose.Open();
        await disposing.WaitAsync(RepoOwnerTestHarness.Timeout);

        owner.IsLockHeld.ShouldBeFalse();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    [TestMethod]
    public async Task Take_ThatKeepsFailing_OnAnOwnerWhoseClockDoesNotMove_StillGivesUpWhenTheCallersWaitRunsOut()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        // The harness's clock only moves when a test moves it. A caller's wait is counted in real time all the same.
        await using var owner = h.NewOwner();
        int takes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
            {
                Interlocked.Increment(ref takes);
                throw new IOException("The volume is away.");
            }
        };

        var stopwatch = Stopwatch.StartNew();
        var result = await owner.TryEnsureLockAsync(TimeSpan.FromMilliseconds(300)).AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        (result.Status, result.IsTakeInProgress).ShouldBe((RepoLockStatus.TimedOut, false));
        result.Error.ShouldBeAssignableTo<IOException>();
        stopwatch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(200));
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        Volatile.Read(ref takes).ShouldBeGreaterThan(1);

        // And the take is made again by the next operation, as ever.
        owner.StepHook = null;
        await owner.EnsureLockAsync();
        owner.IsLockHeld.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Take_CancellationThatIsNotTheInstancesOwn_IsNotTakenForADispose()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        // A wait of a second: long enough for a take to have failed at least once on a machine that is busy.
        await using var owner = h.NewRealTimeOwner(accessWait: TimeSpan.FromSeconds(1));

        // Nothing that a take calls is expected to throw a cancellation by itself. If something does, the instance is not disposed for it.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockOpened)
                throw new OperationCanceledException("Something else was cancelled.");
        };

        var result = await owner.TryEnsureLockAsync();

        result.Status.ShouldBe(RepoLockStatus.TimedOut);
        result.Error.ShouldBeAssignableTo<OperationCanceledException>();
        (await Should.ThrowAsync<TimeoutException>(async () => await owner.EnsureLockAsync())).InnerException.ShouldBeAssignableTo<OperationCanceledException>();

        // The take closed the lock file it had opened, and the next operation makes the take again. It has the usual wait, since this take succeeds and can be
        // slower than the short one on a loaded machine.
        owner.StepHook = null;
        (await owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
        (owner.IsLockHeld, owner.SessionCount).ShouldBe((true, 1));
    }

    private static Task WaitUntilAsync(Func<bool> condition) => RepoOwnerTestHarness.WaitUntilAsync(condition);
}
