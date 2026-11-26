using FulcrumFS.Journal;
using Singulink.Threading;

namespace FulcrumFS;

// The owner's part of the journal: the session of the journal is started under the hold of a take, a check is made against that hold, giving
// the hold up ends the session, and a failed append or flush in the session gives the hold up.
//
// The session is the one that the session start of the journal makes under the hold of each take. These tests are about the owner's part
// and append lines that mean nothing to the journal: those of a rollback that has ended, of which a session start carries nothing.
[PrefixTestClass]
public sealed class RepoOwnerJournalSessionTests
{
    private static readonly JournalSegmentLine[] _rolledBack =
    [
        JournalSegmentLine.RollingBack(new JournalTransactionId(1)),
        JournalSegmentLine.Ended(new JournalTransactionId(1)),
    ];

    private static readonly byte[] _line = JournalReaderTestHarness.Bytes(_rolledBack);
    private static readonly string _lineText = System.Text.Encoding.ASCII.GetString(_line);

    [TestMethod]
    public async Task Take_StartsTheJournalsSessionUnderItsHold_AndTheSessionConfirmsOwnershipByIt()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);
        int probes = 0;

        await owner.OpenAsync(create: true);

        // One hold, which the take made once it had written its ID, and one session under it, which the owner keeps with the hold.
        journal.Holds.Count.ShouldBe(1);
        owner.JournalSession.ShouldBeSameAs(journal.Sessions[0]);
        (owner.SessionCount, owner.JournalSession!.IsEnded).ShouldBe((1, false));

        owner.StepHook = step => probes += step is RepoOwnerStep.Probing ? 1 : 0;

        // A confirmed flush makes its check against that hold: the probe of its lock handle and the read of the session ID by its path.
        JournalSessionTestHarness.TryAppend(owner.JournalSession, _line, out var ticket).ShouldBeTrue();
        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.Confirmed);
        probes.ShouldBe(1);

        owner.JournalSession.ConfirmOwnership().ShouldBeTrue();
        journal.Holds[0].ConfirmOwnership().ShouldBeTrue();
        probes.ShouldBe(3);

        // A check through the session's hold is a confirmation like any other: a run that asks with an age does no I/O while it stands.
        owner.TryGetLastOwnershipConfirmation(out long confirmed).ShouldBeTrue();
        confirmed.ShouldBe(h.Time.GetTimestamp());
        (owner.IsLockHeld, owner.JournalSession.IsEnded).ShouldBe((true, false));
    }

    [TestMethod]
    public async Task EveryTake_StartsANewJournalSession_AndTheOneBeforeHasEndedWithItsLock()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var first = owner.JournalSession.ShouldNotBeNull();
        JournalSessionTestHarness.TryAppend(first, _line, out var ticket).ShouldBeTrue();

        // A health check fails: the session ends, and the lock is given up. Nothing is taken back.
        RepoOwnerTestHarness.FailHealthCheck(owner);

        (first.IsEnded, first.EndReason).ShouldBe((true, JournalSessionEndReason.LockGivenUp));
        owner.JournalSession.ShouldBeNull();
        JournalSessionTestHarness.TryAppend(first, _line, out _).ShouldBeFalse();
        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.NotOwner);
        journal.Segments[0].Handle.IsClosed.ShouldBeTrue();

        // The next operation makes the take, which starts a new session under a new hold, although nobody else owned the repository in between.
        await owner.EnsureLockAsync();

        var second = owner.JournalSession.ShouldNotBeNull();
        second.ShouldNotBeSameAs(first);
        (journal.Holds.Count, journal.Sessions.Count, owner.SessionCount).ShouldBe((2, 2, 2));
        journal.Holds[1].ShouldNotBeSameAs(journal.Holds[0]);

        // The session that ended stays ended: the mark is never cleared, and the new take confirms nothing of it.
        (first.IsEnded, second.IsEnded).ShouldBe((true, false));
        JournalSessionTestHarness.TryAppend(first, _line, out _).ShouldBeFalse();
        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.NotOwner);
        first.ConfirmOwnership().ShouldBeFalse();

        JournalSessionTestHarness.TryAppend(second, _line, out var next).ShouldBeTrue();
        (await next.FlushAsync()).ShouldBe(JournalFlushResult.Confirmed);

        // Each session writes a segment of its own. The second session's start read the first one's, carried what was pending in it, which
        // was nothing, and deleted it.
        (journal.Segments[0].Number, journal.Segments[1].Number).ShouldBe((1, 2));
        JournalSegment.GetFile(h.Layout.Journal.Directory, 1).Exists.ShouldBeFalse();
        journal.Read(2).ShouldBe(JournalSessionTestHarness.HeaderText + _lineText);
    }

    [TestMethod]
    public async Task FailedAppend_InTheJournal_GivesTheLockUp_AndTheNextOperationStartsANewSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        session.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending)
                throw new IOException("The volume is full.");
        };

        using (var hold = session.EnterLock())
        {
            hold.TryAppend(_line, out _).ShouldBeFalse();

            // The session has ended in this hold, and the instance still has the handles: the lock is given up outside the journal lock. It
            // does not count as held any more all the same: there is no session to go on with.
            (hold.IsEnded, owner.IsLockHeld).ShouldBe((true, false));
            Should.Throw<IOException>(() => RepoLockFile.Open(h.Layout.LockFilePath).Dispose());
        }

        // One response to every fault: the session has ended, the run in progress is cancelled, and the lock is given up for anybody to take.
        (session.EndReason, owner.IsLockHeld, owner.IsTakeInProgress).ShouldBe((JournalSessionEndReason.AppendFailed, false, false));
        owner.JournalSession.ShouldBeNull();
        owner.ConfirmOwnership().ShouldBeFalse();
        run!.CancellationToken.IsCancellationRequested.ShouldBeTrue();
        run.Dispose();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // Nothing was taken back. The application's next operation makes the take.
        await owner.EnsureLockAsync();

        (owner.SessionCount, owner.JournalSession.ShouldNotBeNull().IsEnded, session.IsEnded).ShouldBe((2, false, true));
        var start = RepoOwnerTestHarness.DrainNotices(owner).Select(n => n.SessionStart.ShouldNotBeNull()).ToList();
        start.Select(s => s.Number).ShouldBe([1, 2]);
    }

    [TestMethod]
    public async Task FailedFlush_InTheJournal_GivesTheLockUp_WithoutAnOwnershipCheck()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        var steps = new List<RepoOwnerStep>();
        owner.StepHook = steps.Add;

        JournalSessionTestHarness.TryAppend(session, _line, out var ticket).ShouldBeTrue();

        session.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Flushing)
                throw new IOException("The volume has gone.");
        };

        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.Failed);

        // The error ended the session and gave the lock up. No check was made: there is nothing it could add.
        (session.EndReason, owner.IsLockHeld).ShouldBe((JournalSessionEndReason.FlushFailed, false));
        steps.ShouldBe([RepoOwnerStep.LockGivingUp, RepoOwnerStep.LockGivenUp]);
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        owner.StepHook = null;
        await owner.EnsureLockAsync();
        (owner.SessionCount, journal.Sessions.Count).ShouldBe((2, 2));
    }

    [TestMethod]
    public async Task ConfirmedFlush_WhoseOwnershipCheckFails_IsAnsweredNotTheOwner_AndTheSessionEndsWithItsLock()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        JournalSessionTestHarness.TryAppend(session, _line, out var ticket).ShouldBeTrue();

        // The check of the flush finds the lock handle dead.
        RepoOwnerTestHarness.FailNextProbe(owner);

        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.NotOwner);

        (session.IsEnded, session.EndReason, owner.IsLockHeld).ShouldBe((true, JournalSessionEndReason.LockGivenUp, false));
        JournalSessionTestHarness.TryAppend(session, _line, out _).ShouldBeFalse();

        // The line is on disk all the same: the next session reads it, as it would after a crash.
        journal.Read(1).ShouldBe(JournalSessionTestHarness.HeaderText + _lineText);
    }

    [TestMethod]
    public async Task Flush_InProgressWhenItsSessionEndsAndTheNextTakeStartsAnother_IsNeverConfirmedByTheLaterHold()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var first = owner.JournalSession.ShouldNotBeNull();
        JournalSessionTestHarness.TryAppend(first, _line, out var ticket).ShouldBeTrue();

        // A confirmed flush of the first session has flushed its line and has not made its ownership check yet.
        var gate = new RepoOwnerTestHarness.Gate();

        first.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Flushed)
                gate.Enter();
        };

        var flush = Task.Run(() => ticket.FlushAsync().AsTask());
        gate.WaitUntilReached();

        // The session ends, and the application's next operation takes the lock again, which starts another session of the same instance.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        await owner.EnsureLockAsync();

        var second = owner.JournalSession.ShouldNotBeNull();
        (owner.IsLockHeld, owner.SessionCount, second.IsEnded).ShouldBe((true, 2, false));

        // The instance is the owner again, by its new hold: a check against whatever hold it has by now passes.
        owner.ConfirmOwnership().ShouldBeTrue();

        // The old flush goes on to its check. It is made against the hold of its own session, which was given up, and confirms nothing.
        gate.Open();
        (await flush.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalFlushResult.NotOwner);
        journal.Holds[0].ConfirmOwnership().ShouldBeFalse();

        // Nor does the end of the old flush touch the lock as it is held now, or the session that was started under it.
        journal.Holds[0].GiveUp();
        first.End(JournalSessionEndReason.FlushFailed);

        (owner.IsLockHeld, second.IsEnded, owner.JournalSession).ShouldBe((true, false, second));
        owner.ConfirmOwnership().ShouldBeTrue();
        JournalSessionTestHarness.TryAppend(second, _line, out var next).ShouldBeTrue();
        (await next.FlushAsync()).ShouldBe(JournalFlushResult.Confirmed);
        Should.Throw<IOException>(() => RepoLockFile.Open(h.Layout.LockFilePath).Dispose());
    }

    [TestMethod]
    public async Task Dispose_EndsTheJournalsSession()
    {
        var h = new RepoOwnerTestHarness();
        var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        JournalSessionTestHarness.TryAppend(session, _line, out var ticket).ShouldBeTrue();

        await owner.DisposeAsync();

        (session.IsEnded, session.EndReason).ShouldBe((true, JournalSessionEndReason.LockGivenUp));
        JournalSessionTestHarness.TryAppend(session, _line, out _).ShouldBeFalse();
        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.NotOwner);
        journal.Segments[0].Handle.IsClosed.ShouldBeTrue();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    [TestMethod]
    public async Task Take_ThatFailsAfterTheJournalsSessionWasStarted_EndsThatSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeCompleting)
                throw new IOException("The volume went away.");
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync(create: true));

        // The session was started under a hold that never came to be seen as held. It has ended, and its handles are closed.
        var session = journal.Sessions.ShouldHaveSingleItem();
        (session.IsEnded, session.EndReason, owner.IsLockHeld).ShouldBe((true, JournalSessionEndReason.LockGivenUp, false));
        owner.JournalSession.ShouldBeNull();
        journal.Segments[0].Handle.IsClosed.ShouldBeTrue();
        journal.Holds[0].ConfirmOwnership().ShouldBeFalse();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        owner.StepHook = null;
        await owner.EnsureLockAsync();

        (journal.Sessions.Count, owner.JournalSession.ShouldNotBeNull().IsEnded).ShouldBe((2, false));
    }

    [TestMethod]
    public async Task JournalSessionStart_WhoseCreateFindsTheNameTaken_FailsTheTake_AndTheNextOneIsMadeAgain()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        // Another instance creates the segment that this take is about to create, after the take listed the directory. The session that created
        // the repository had the first number, so this take is about to create the second.
        journal.BeforeSegmentIsCreated = () =>
        {
            journal.BeforeSegmentIsCreated = null;
            File.WriteAllText(JournalSegment.GetFile(h.Layout.Journal.Directory, 2).PathExport, JournalSessionTestHarness.HeaderText);
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        (owner.IsLockHeld, owner.IsTakeInProgress, journal.Sessions.Count).ShouldBe((false, false, 0));
        owner.JournalSession.ShouldBeNull();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // The next take lists again and takes the number above.
        await owner.EnsureLockAsync();

        (owner.IsLockHeld, journal.Segments.ShouldHaveSingleItem().Number).ShouldBe((true, 3));
    }

    [TestMethod]
    public async Task JournalSession_ThatEndsWhileItIsBeingStarted_TheTakeDoesNotComeToHoldTheLock()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        // The session ends for a fault once its start has returned and before the take is complete, and gives the hold up.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeCompleting)
                journal.Sessions[^1].End(JournalSessionEndReason.DamageFound);
        };

        var error = await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        error.Message.ShouldContain("given up while the session was being started");
        (owner.IsLockHeld, owner.IsTakeInProgress, owner.SessionCount).ShouldBe((false, false, 1));
        owner.JournalSession.ShouldBeNull();
        journal.Sessions.ShouldHaveSingleItem().EndReason.ShouldBe(JournalSessionEndReason.DamageFound);
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        owner.StepHook = null;
        await owner.EnsureLockAsync();

        (owner.IsLockHeld, owner.JournalSession.ShouldNotBeNull().IsEnded).ShouldBe((true, false));
    }

    [TestMethod]
    public async Task IdleInstance_ResumesOnOneOwnershipCheck_WithNoTake_AndItsJournalSessionGoesOn()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        var sessionId = owner.SessionId;
        JournalSessionTestHarness.TryAppend(session, _line, out var ticket).ShouldBeTrue();

        // The instance has not been used for a health-check interval, so it stops its checks and goes on holding the lock.
        h.Time.Advance(TimeSpan.FromHours(2));
        owner.RunHealthCheck();
        (owner.HealthChecksActive, owner.IsLockHeld, session.IsEnded).ShouldBe((false, true, false));

        var steps = new List<RepoOwnerStep>();
        owner.StepHook = steps.Add;

        // Its next operation waits for one ownership check, which takes the place of a take. It passes: this is not a take, and the session goes on.
        await owner.EnsureLockAsync();

        steps.ShouldBe([RepoOwnerStep.Probing, RepoOwnerStep.SessionIdChecking]);
        (owner.HealthChecksActive, owner.SessionCount, owner.SessionId).ShouldBe((true, 1, sessionId));
        owner.JournalSession.ShouldBeSameAs(session);
        (journal.Holds.Count, journal.Sessions.Count, session.IsEnded).ShouldBe((1, 1, false));

        (await ticket.FlushAsync()).ShouldBe(JournalFlushResult.Confirmed);
    }

    [TestMethod]
    public async Task IdleInstance_WhoseCheckFails_EndsItsJournalSession_AndTheTakeThatFollowsStartsAnother()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();

        h.Time.Advance(TimeSpan.FromHours(2));
        owner.RunHealthCheck();
        owner.HealthChecksActive.ShouldBeFalse();

        RepoOwnerTestHarness.FailNextProbe(owner);
        await owner.EnsureLockAsync();

        (session.IsEnded, session.EndReason).ShouldBe((true, JournalSessionEndReason.LockGivenUp));
        (owner.IsLockHeld, owner.SessionCount, journal.Sessions.Count).ShouldBe((true, 2, 2));
        owner.JournalSession.ShouldBeSameAs(journal.Sessions[1]);
        owner.JournalSession!.IsEnded.ShouldBeFalse();
    }

    [TestMethod]
    public async Task ConfirmedFlush_WhoseOwnershipCheckFailsWithCallersWaiting_AnswersThemAllNotTheOwner_AndGivesTheLockUpOnce()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        JournalSessionTestHarness.TryAppend(session, _line, out var first).ShouldBeTrue();
        JournalSessionTestHarness.TryAppend(session, _line, out var covered).ShouldBeTrue();

        // A flush is between its flush and its check, with one waiter that it covers and one that waits for the next flush.
        var gate = new RepoOwnerTestHarness.Gate();

        session.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Flushed)
                gate.Enter();
        };

        var leader = Task.Run(() => first.FlushAsync().AsTask());
        gate.WaitUntilReached();

        var coveredWaiter = covered.FlushAsync().AsTask();
        JournalSessionTestHarness.TryAppend(session, _line, out var late).ShouldBeTrue();
        var lateWaiter = late.FlushAsync().AsTask();

        // The check finds the lock handle dead. The owner's hold gives itself up inside the check, which ends the session from inside the flush,
        // on the thread that is making it.
        var steps = new List<RepoOwnerStep>();

        owner.StepHook = step =>
        {
            lock (steps)
                steps.Add(step);
        };

        RepoOwnerTestHarness.FailNextProbe(owner);
        gate.Open();

        (await leader.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalFlushResult.NotOwner);
        (await coveredWaiter.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalFlushResult.NotOwner);
        (await lateWaiter.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalFlushResult.NotOwner);

        // The lock was given up once, however many came to make sure of it: the check itself, and the session after it.
        steps.ShouldBe([RepoOwnerStep.LockGivingUp, RepoOwnerStep.LockGivenUp]);
        (session.EndReason, owner.IsLockHeld).ShouldBe((JournalSessionEndReason.LockGivenUp, false));
        journal.Segments[0].Handle.IsClosed.ShouldBeTrue();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    [TestMethod]
    public async Task FailedAppend_WhileAHealthCheckIsInsideItsCheck_BothGiveTheSameHoldUp_AndItIsGivenUpOnce()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        var steps = new List<RepoOwnerStep>();

        owner.StepHook = step =>
        {
            lock (steps)
                steps.Add(step);
        };

        // A health check has probed the lock handle and is about to read the session ID.
        var gate = RepoOwnerTestHarness.HoldAt(owner, RepoOwnerStep.SessionIdChecking);
        var check = Task.Run(owner.ConfirmOwnership);
        gate.WaitUntilReached();

        // An append fails on another thread, which ends the session and gives the hold up without waiting for the check.
        session.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending)
                throw new IOException("The volume is full.");
        };

        JournalSessionTestHarness.TryAppend(session, _line, out _).ShouldBeFalse();

        (session.EndReason, owner.IsLockHeld, check.IsCompleted).ShouldBe((JournalSessionEndReason.AppendFailed, false, false));
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // The check goes on, reads its own ID, and finds its hold given up: it does not confirm, and gives the same hold up again, which does
        // nothing.
        gate.Open();
        (await check.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBeFalse();

        lock (steps)
            steps.Count(s => s is RepoOwnerStep.LockGivenUp).ShouldBe(1);

        (session.EndReason, owner.IsLockHeld, owner.IsTakeInProgress).ShouldBe((JournalSessionEndReason.AppendFailed, false, false));

        // Nothing is left that keeps the next take from being made.
        owner.StepHook = null;
        await owner.EnsureLockAsync();
        (owner.SessionCount, journal.Sessions.Count, owner.JournalSession.ShouldNotBeNull().IsEnded).ShouldBe((2, 2, false));
    }

    [TestMethod]
    public async Task FailedAppend_WhileTheInstanceIsBeingDisposed_BothGiveTheSameHoldUp_AndBothReturn()
    {
        var h = new RepoOwnerTestHarness();
        var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        using var disposing = new ManualResetEventSlim();
        int givenUp = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.DisposeMarked)
                disposing.Set();
            else if (step is RepoOwnerStep.LockGivenUp)
                Interlocked.Increment(ref givenUp);
        };

        session.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Appending)
                throw new IOException("The volume is full.");
        };

        Task dispose;

        using (var hold = session.EnterLock())
        {
            hold.TryAppend(_line, out _).ShouldBeFalse();

            // The session has ended in this hold. A dispose of the instance begins on another thread and goes on to give the lock up, which
            // tells the session first and so waits for the journal lock, if it gets that far before the hold is left.
            dispose = Task.Run(() => owner.DisposeAsync().AsTask());
            disposing.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();
        }

        // Leaving the hold gives the same hold up, at the same time as the dispose. Whichever comes first, both return, the session ended once,
        // for the append, and the lock is free.
        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);

        (session.EndReason, owner.IsLockHeld, owner.IsDisposed).ShouldBe((JournalSessionEndReason.AppendFailed, false, true));
        Volatile.Read(ref givenUp).ShouldBeLessThanOrEqualTo(1);
        journal.Segments[0].Handle.IsClosed.ShouldBeTrue();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
        JournalSessionTestHarness.TryAppend(session, _line, out _).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Dispose_WhileAConfirmedFlushIsBetweenItsFlushAndItsCheck_DoesNotWaitForIt_AndTheFlushConfirmsNothing()
    {
        var h = new RepoOwnerTestHarness();
        var owner = h.NewOwner();
        var journal = new TestJournal(h, owner);

        await owner.OpenAsync(create: true);
        var session = owner.JournalSession.ShouldNotBeNull();
        JournalSessionTestHarness.TryAppend(session, _line, out var ticket).ShouldBeTrue();

        // The flush has put the line on disk and has not made its check yet.
        var gate = new RepoOwnerTestHarness.Gate();

        session.StepHook = (step, _) =>
        {
            if (step is JournalSessionStep.Flushed)
                gate.Enter();
        };

        var flush = Task.Run(() => ticket.FlushAsync().AsTask());
        gate.WaitUntilReached();

        JournalSessionTestHarness.TryAppend(session, _line, out var late).ShouldBeTrue();
        var waiter = late.FlushAsync().AsTask();

        // The dispose ends the session and gives the lock up without waiting for the flush.
        await owner.DisposeAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

        (session.IsEnded, session.EndReason, flush.IsCompleted).ShouldBe((true, JournalSessionEndReason.LockGivenUp, false));
        (await waiter.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalFlushResult.NotOwner);
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // The flush goes on to its check, against the hold that the dispose gave up. The line is on disk and does not count.
        gate.Open();
        (await flush.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBe(JournalFlushResult.NotOwner);

        journal.Holds[0].ConfirmOwnership().ShouldBeFalse();
        journal.Read(1).ShouldBe(
            JournalSessionTestHarness.HeaderText + _lineText + _lineText);
    }

    // Notes what the session start of the journal makes under the hold of each take: the hold, the session and its first segment.
    private sealed class TestJournal
    {
        private readonly IAbsoluteDirectoryPath _directory;

        public TestJournal(RepoOwnerTestHarness h, RepoOwner owner)
        {
            _directory = h.Layout.Journal.Directory;

            owner.Journal.StepHook = (step, _) =>
            {
                if (step is JournalStep.SessionInputDeleted)
                {
                    BeforeSegmentIsCreated?.Invoke();
                }
                else if (step is JournalStep.SessionEntered)
                {
                    var session = owner.Journal.Session.ShouldNotBeNull();

                    Holds.Add(session.Hold);
                    Sessions.Add(session);

                    using var journal = session.EnterLock();
                    Segments.Add(journal.ActiveSegment);
                }
            };
        }

        public List<IJournalLockHold> Holds { get; } = [];

        public List<JournalSegment> Segments { get; } = [];

        public List<JournalSession> Sessions { get; } = [];

        // Called when a session start has listed and read the journal and is about to create its segment.
        public Action? BeforeSegmentIsCreated { get; set; }

        public string Read(long number)
        {
            using var stream = JournalSegment.GetFile(_directory, number).OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            return reader.ReadToEnd();
        }
    }
}
