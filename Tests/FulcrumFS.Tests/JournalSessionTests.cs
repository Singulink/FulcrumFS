using FulcrumFS.Journal;

namespace FulcrumFS;

// The writer of the journal: the append under the journal lock, the confirmed flush and how it is shared, and the end of a session, which is
// the one response to every fault. Every failure is made by a hook or by closing a handle, and every order of events by a gate: nothing here waits
// for time to pass.
[PrefixTestClass]
public sealed class JournalSessionTests
{
    private const char A = 'A';

    // The append

    [TestMethod]
    public void Append_LandsInOrder_AtTheLengthTheSessionKeeps()
    {
        var h = new JournalSessionTestHarness();
        int header = JournalSegment.Header.Length;

        h.First.Length.ShouldBe(header);

        h.TryAppend(JournalSessionTestHarness.Line(A, 1), out var first).ShouldBeTrue();
        h.First.Length.ShouldBe(header + JournalSessionTestHarness.LineLength);

        // Several lines in one append: the deletions that a staging still holds in memory, and its state line.
        byte[] three = [.. JournalSessionTestHarness.Line('D', 2), .. JournalSessionTestHarness.Line('D', 3), .. JournalSessionTestHarness.Line('S', 4)];
        h.TryAppend(three, out var second).ShouldBeTrue();
        h.First.Length.ShouldBe(header + (4 * JournalSessionTestHarness.LineLength));

        h.TryAppend(JournalSessionTestHarness.Line('C', 5), out var third).ShouldBeTrue();

        // Each append has its place in the order of the session's appends.
        (first.Sequence, second.Sequence, third.Sequence).ShouldBe((1, 2, 3));

        h.Read(1).ShouldBe(
            "FULCRUMFS JOURNAL 1\n" + JournalSessionTestHarness.Text(A, 1) + JournalSessionTestHarness.Text('D', 2) +
            JournalSessionTestHarness.Text('D', 3) + JournalSessionTestHarness.Text('S', 4) + JournalSessionTestHarness.Text('C', 5));

        // Nothing was flushed and nothing was checked: an append is a write and nothing else.
        (h.FlushCount, h.Hold.Checks, h.Session.IsEnded).ShouldBe((0, 0, false));
    }

    [TestMethod]
    public async Task Append_ByManyCallersAtOnce_EveryLineIsWhole_AndEachCallersLinesAreInItsOrder()
    {
        const int Callers = 8;
        const int LinesEach = 200;

        var h = new JournalSessionTestHarness();

        await Task.WhenAll(Enumerable.Range(0, Callers).Select(caller => Task.Run(() =>
        {
            for (int i = 0; i < LinesEach; i++)
                h.Append((char)('a' + caller), i);
        })));

        string content = h.Read(1);
        content.ShouldStartWith(JournalSessionTestHarness.HeaderText);

        string[] lines = content[JournalSessionTestHarness.HeaderText.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(Callers * LinesEach);
        h.First.Length.ShouldBe(JournalSegment.Header.Length + (Callers * LinesEach * JournalSessionTestHarness.LineLength));

        for (int caller = 0; caller < Callers; caller++)
        {
            char kind = (char)('a' + caller);

            lines.Where(l => l[0] == kind).ShouldBe(
                Enumerable.Range(0, LinesEach).Select(i => JournalSessionTestHarness.Text(kind, i).TrimEnd('\n')));
        }
    }

    [TestMethod]
    public async Task Append_AndTheChangeInMemoryThatBelongsToIt_AreOneHoldOfTheJournalLock()
    {
        var h = new JournalSessionTestHarness();
        int header = JournalSegment.Header.Length;
        int inMemory = 0;
        bool agreed = true;
        using var stop = new CancellationTokenSource();

        // What the journal holds in memory changes in the same hold as the line is appended, so whoever reads both under the journal lock, entered in
        // the plain way, never sees one without the other.
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using (h.Lock.EnterGuard())
                    agreed &= h.First.Length == header + (inMemory * JournalSessionTestHarness.LineLength);
            }
        });

        await Task.WhenAll(Enumerable.Range(0, 4).Select(caller => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                using var journal = h.Session.EnterLock();

                journal.IsEnded.ShouldBeFalse();
                inMemory++;
                journal.TryAppend(JournalSessionTestHarness.Line(A, i), out _).ShouldBeTrue();
            }
        })));

        stop.Cancel();
        await reader;

        agreed.ShouldBeTrue();
        inMemory.ShouldBe(2000);
    }

    [TestMethod]
    public void JournalLock_IsALeaf_NothingThatFlushesChecksOrEndsIsDoneUnderIt()
    {
        var h = new JournalSessionTestHarness();
        var ticket = h.Append(A, 1);

        using (var journal = h.Session.EnterLock())
        {
            // Not entered twice.
            Should.Throw<LockRecursionException>(() => h.Session.EnterLock().Dispose());

            Should.Throw<InvalidOperationException>(() => ticket.FlushAsync().AsTask());
            Should.Throw<InvalidOperationException>(() => h.Session.FlushAsync().AsTask());
            Should.Throw<InvalidOperationException>(() => h.Session.ConfirmOwnership());
            Should.Throw<InvalidOperationException>(() => h.Session.End(JournalSessionEndReason.DamageFound));
            Should.Throw<InvalidOperationException>(h.Session.NoteLockGivenUp);

            journal.IsEnded.ShouldBeFalse();
        }

        (h.FlushCount, h.Hold.Checks, h.Hold.GiveUps, h.Session.IsEnded).ShouldBe((0, 0, 0, false));
    }

    // The confirmed flush

    [TestMethod]
    public async Task Flush_Confirms_WithAFlushOfTheSegmentAndAnOwnershipCheckThatBeginsAfterIt()
    {
        var h = new JournalSessionTestHarness();
        var ticket = h.Append(A, 1);
        h.ClearEvents();

        (await JournalSessionTestHarness.ResultAsync(ticket.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        // The flush through the segment's own handle, then the check, then the answer.
        h.Events.ShouldBe(["flush 1", "flushed", "check", "checked"]);
        (h.Session.IsEnded, h.Hold.GiveUps).ShouldBe((false, 0));
    }

    [TestMethod]
    public async Task Flush_OfALineThatAConfirmedFlushHasCovered_IsAnsweredAtOnce()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        var second = h.Append(A, 2);

        (await JournalSessionTestHarness.ResultAsync(second.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);
        h.ClearEvents();

        // Both lines were on disk, and the instance was the owner after they were.
        var again = first.FlushAsync();
        again.IsCompletedSuccessfully.ShouldBeTrue();
        again.Result.ShouldBe(JournalFlushResult.Confirmed);
        second.FlushAsync().Result.ShouldBe(JournalFlushResult.Confirmed);

        // So is a flush of everything, with nothing appended since.
        h.Session.FlushAsync().Result.ShouldBe(JournalFlushResult.Confirmed);

        h.Events.ShouldBeEmpty();

        // A line that came after is not.
        var third = h.Append(A, 3);
        h.ClearEvents();
        (await JournalSessionTestHarness.ResultAsync(third.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);
        h.Events.ShouldBe(["flush 1", "flushed", "check", "checked"]);
    }

    [TestMethod]
    public async Task Flush_ManyConcurrentCallers_ShareTwoFlushesAndTwoChecks()
    {
        const int Waiters = 40;

        var h = new JournalSessionTestHarness();
        var leaderTicket = h.Append(A, 0);
        h.ClearEvents();

        // One caller is inside its flush.
        var gate = h.HoldAt(JournalSessionStep.Flushing);
        var leader = h.FlushOnAnotherThread(leaderTicket);
        gate.WaitUntilReached();

        // Meanwhile many others append and ask for their flush. None of them is covered by the flush in progress, which began before their lines
        // were appended, and none of them holds a thread: each call returns at once with a flush that is not complete.
        var waiters = new List<Task<JournalFlushResult>>();

        for (int i = 1; i <= Waiters; i++)
        {
            var flush = h.Append(A, i).FlushAsync();
            flush.IsCompleted.ShouldBeFalse();
            waiters.Add(flush.AsTask());
        }

        h.FlushCount.ShouldBe(1);
        gate.Open();

        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);

        foreach (var waiter in waiters)
            (await JournalSessionTestHarness.ResultAsync(waiter)).ShouldBe(JournalFlushResult.Confirmed);

        // One flush for the first caller, and one that one of the waiters made for all of them.
        (h.FlushCount, h.Hold.Checks).ShouldBe((2, 2));
        h.Events.Where(e => e != "append 1").ShouldBe(["flush 1", "flushed", "check", "checked", "flush 1", "flushed", "check", "checked"]);
    }

    [TestMethod]
    public async Task Flush_CallersWhoseLinesWereAppendedBeforeItBegan_AreAnsweredByIt()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        var second = h.Append(A, 2);
        var third = h.Append(A, 3);
        h.ClearEvents();

        var gate = h.HoldAt(JournalSessionStep.Flushing);
        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        // The flush in progress began after all three lines were appended, so it covers them all.
        var others = new[] { third.FlushAsync().AsTask(), second.FlushAsync().AsTask() };
        others.ShouldAllBe(t => !t.IsCompleted);

        gate.Open();

        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(others[0])).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(others[1])).ShouldBe(JournalFlushResult.Confirmed);

        (h.FlushCount, h.Hold.Checks).ShouldBe((1, 1));
    }

    [TestMethod]
    [DataRow(nameof(JournalSessionStep.Flushing))]
    [DataRow(nameof(JournalSessionStep.Flushed))]
    [DataRow(nameof(JournalSessionStep.OwnershipChecked))]
    public async Task Flush_LineAppendedAfterItBegan_IsNotAnsweredByIt_AndWaitsForTheNext(string appendedAt)
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        h.ClearEvents();

        // The flush for the first line is under way: before the segment is flushed, after it, or after the ownership check.
        var gate = h.HoldAt(Enum.Parse<JournalSessionStep>(appendedAt));
        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        // A second line is appended now. Even where the flush has not reached the disk yet and will carry the line with it, the line is not
        // covered: the flush began before it was appended, and that is the one thing the session goes by.
        var late = h.Append(A, 2).FlushAsync().AsTask();
        late.IsCompleted.ShouldBeFalse();

        // The next flush is held up before it flushes anything. The flush in progress is past its hook already, or inside it.
        var next = h.HoldAt(JournalSessionStep.Flushing);

        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);

        // The first flush has answered its caller and not the second line, whose caller is now making the next flush.
        next.WaitUntilReached();
        late.IsCompleted.ShouldBeFalse();
        (h.Count("flushed"), h.Hold.Checks).ShouldBe((1, 1));

        next.Open();
        (await JournalSessionTestHarness.ResultAsync(late)).ShouldBe(JournalFlushResult.Confirmed);
        (h.FlushCount, h.Hold.Checks).ShouldBe((2, 2));
    }

    [TestMethod]
    public void ConfirmOwnership_IsMadeAgainstTheSessionsHold_AndAFailedCheckEndsTheSession()
    {
        var h = new JournalSessionTestHarness();

        // The check before an attempt at a database commit after the first: nothing is flushed.
        h.Session.ConfirmOwnership().ShouldBeTrue();
        (h.Hold.Checks, h.FlushCount, h.Session.IsEnded).ShouldBe((1, 0, false));

        h.Hold.IsOwner = _ => false;

        h.Session.ConfirmOwnership().ShouldBeFalse();
        (h.Hold.Checks, h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((2, JournalSessionEndReason.LockGivenUp, true));

        // An ended session is not the owner, and asks nobody.
        h.Hold.IsOwner = _ => true;
        h.Session.ConfirmOwnership().ShouldBeFalse();
        h.Hold.Checks.ShouldBe(2);
        h.TryAppend(JournalSessionTestHarness.Line(A, 1), out _).ShouldBeFalse();
    }

    // The end of a session: a failed append

    [TestMethod]
    public async Task Append_ThatFails_EndsTheSession_AndTheLockIsGivenUpOutsideTheHoldOfTheJournalLock()
    {
        var h = new JournalSessionTestHarness();
        var before = h.Append(A, 1);
        var failure = h.FailAt(JournalSessionStep.Appending);
        JournalSession.AppendTicket refused;

        using (var journal = h.Session.EnterLock())
        {
            journal.TryAppend(JournalSessionTestHarness.Line(A, 2), out refused).ShouldBeFalse();
            refused.Sequence.ShouldBe(0);

            // The mark is set in this hold: every append is refused from here.
            journal.IsEnded.ShouldBeTrue();
            journal.TryAppend(JournalSessionTestHarness.Line(A, 3), out _).ShouldBeFalse();

            // The repository lock is not given up under the journal lock, which is a leaf.
            (h.Hold.GiveUps, h.Hold.IsGivenUp).ShouldBe((0, false));
        }

        // Leaving the hold gave it up.
        h.Hold.IsGivenUp.ShouldBeTrue();
        (h.Session.IsEnded, h.Session.EndReason).ShouldBe((true, JournalSessionEndReason.AppendFailed));
        h.Session.EndError.ShouldBeSameAs(failure);

        // Nothing is cut back, tried again or kept for later: the segment is as the failed write left it, and no line follows.
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out _).ShouldBeFalse();
        h.Read(1).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1));

        // A line that was appended before the failure is not confirmed any more either: nothing of an ended session is.
        (await JournalSessionTestHarness.ResultAsync(before.FlushAsync())).ShouldBe(JournalFlushResult.Failed);

        // And the ticket of the append that failed answers what its session ended with.
        (await JournalSessionTestHarness.ResultAsync(refused.FlushAsync())).ShouldBe(JournalFlushResult.Failed);
        (h.FlushCount, h.Hold.Checks).ShouldBe((0, 0));
    }

    [TestMethod]
    public void Append_ThatFailsHalfway_EndsTheSession_AndNoLineFollowsTheOneThatWasCutShort()
    {
        var h = new JournalSessionTestHarness();
        h.Append(A, 1);

        // The write puts half of its line into the segment and fails.
        byte[] half = JournalSessionTestHarness.Line(A, 2)[..5];

        h.At = (step, segment) =>
        {
            if (step is JournalSessionStep.Appending)
            {
                RandomAccess.Write(segment.Handle, half, segment.Length);
                throw new IOException("The volume is full.");
            }
        };

        h.TryAppend(JournalSessionTestHarness.Line(A, 2), out _).ShouldBeFalse();

        h.Session.EndReason.ShouldBe(JournalSessionEndReason.AppendFailed);
        h.At = null;

        // Every later append is refused, so the line that was cut short is the end of the file, which is how the next session reads it.
        h.TryAppend(JournalSessionTestHarness.Line(A, 3), out _).ShouldBeFalse();
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out _).ShouldBeFalse();

        h.Read(1).ShouldBe(
            JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1) + JournalSessionTestHarness.Text(A, 2)[..5]);
    }

    [TestMethod]
    public void Append_ThroughAHandleThatHasDied_EndsTheSession()
    {
        var h = new JournalSessionTestHarness();
        h.Append(A, 1);

        // Not a hook: the write itself fails.
        h.First.Handle.Dispose();

        h.TryAppend(JournalSessionTestHarness.Line(A, 2), out _).ShouldBeFalse();

        (h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((JournalSessionEndReason.AppendFailed, true));
        h.Session.EndError.ShouldBeOfType<ObjectDisposedException>();
        h.Read(1).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1));
    }

    [TestMethod]
    public async Task Append_ThatFailsWhileAFlushIsInProgress_AnswersEveryWaiterFailed_TheCallerInsideTheFlushIncluded()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        var covered = h.Append(A, 2);

        // A flush is inside its ownership check, having flushed the segment.
        var gate = new RepoOwnerTestHarness.Gate();
        h.Hold.Checking = gate.Enter;

        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        var coveredWaiter = covered.FlushAsync().AsTask();
        var lateWaiter = h.Append(A, 3).FlushAsync().AsTask();

        // An append of another operation fails.
        h.FailAt(JournalSessionStep.Appending);
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out _).ShouldBeFalse();

        // Every waiter is answered at once, without waiting for the check that is under way: the one whose line the flush has put on disk as well
        // as the one that waited for the next flush.
        (await JournalSessionTestHarness.ResultAsync(coveredWaiter)).ShouldBe(JournalFlushResult.Failed);
        (await JournalSessionTestHarness.ResultAsync(lateWaiter)).ShouldBe(JournalFlushResult.Failed);
        leader.IsCompleted.ShouldBeFalse();
        h.Hold.IsGivenUp.ShouldBeTrue();

        // And so is the caller inside the flush, whatever its own flush and check came to.
        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Failed);

        h.Session.EndReason.ShouldBe(JournalSessionEndReason.AppendFailed);
        (h.FlushCount, h.Hold.Checks).ShouldBe((1, 1));
    }

    // The end of a session: a failed flush

    [TestMethod]
    public async Task Flush_ThatFails_EndsTheSession_AnswersEveryWaiter_AndGivesTheLockUp()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        var covered = h.Append(A, 2);

        // The flush is held up just before it flushes, and fails when it goes on.
        var gate = h.HoldAt(JournalSessionStep.Flushing);
        var failure = h.FailAt(JournalSessionStep.Flushing);

        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        var coveredWaiter = covered.FlushAsync().AsTask();
        var lateWaiter = h.Append(A, 3).FlushAsync().AsTask();
        (coveredWaiter.IsCompleted, lateWaiter.IsCompleted).ShouldBe((false, false));

        gate.Open();

        // The error is not dropped for anybody: the caller that made the flush, the waiter it covered, and the waiter that was waiting for the
        // next flush, which is never made.
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Failed);
        (await JournalSessionTestHarness.ResultAsync(coveredWaiter)).ShouldBe(JournalFlushResult.Failed);
        (await JournalSessionTestHarness.ResultAsync(lateWaiter)).ShouldBe(JournalFlushResult.Failed);

        (h.Session.IsEnded, h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((true, JournalSessionEndReason.FlushFailed, true));
        h.Session.EndError.ShouldBeSameAs(failure);

        // No ownership check was made for a flush that failed, and nothing is tried again.
        (h.FlushCount, h.Hold.Checks).ShouldBe((1, 0));

        // Every later append is refused, and every later flush is answered the same.
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out _).ShouldBeFalse();
        (await JournalSessionTestHarness.ResultAsync(first.FlushAsync())).ShouldBe(JournalFlushResult.Failed);
        (await JournalSessionTestHarness.ResultAsync(h.Session.FlushAsync())).ShouldBe(JournalFlushResult.Failed);
        (h.FlushCount, h.Hold.Checks).ShouldBe((1, 0));

        h.Read(1).ShouldBe(
            JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1) + JournalSessionTestHarness.Text(A, 2) +
            JournalSessionTestHarness.Text(A, 3));
    }

    [TestMethod]
    public async Task Flush_ThroughAHandleThatHasDied_Fails_AndEndsTheSession()
    {
        var h = new JournalSessionTestHarness();
        var ticket = h.Append(A, 1);

        // Not a hook: the flush itself fails.
        h.First.Handle.Dispose();

        (await JournalSessionTestHarness.ResultAsync(ticket.FlushAsync())).ShouldBe(JournalFlushResult.Failed);

        (h.Session.EndReason, h.Hold.IsGivenUp, h.Hold.Checks).ShouldBe((JournalSessionEndReason.FlushFailed, true, 0));
        h.Session.EndError.ShouldBeOfType<ObjectDisposedException>();
    }

    // The end of a session: a failed ownership check

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OwnershipCheck_ThatFails_EndsTheSession_AnswersEveryWaiterNotTheOwner_AndGivesTheLockUp(bool holdGivesItselfUp)
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        var covered = h.Append(A, 2);

        // The owner's hold gives itself up inside a check that fails, which ends the session from inside the flush, on the thread that is making
        // it and with its waiters waiting. The session ends itself all the same after a check that only says no.
        var gate = h.HoldAt(JournalSessionStep.Flushed);
        h.Hold.GivesItselfUp = holdGivesItselfUp;
        h.Hold.IsOwner = _ => false;

        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        var coveredWaiter = covered.FlushAsync().AsTask();
        var lateWaiter = h.Append(A, 3).FlushAsync().AsTask();

        gate.Open();

        // The lines are on disk, and none of them counts.
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.NotOwner);
        (await JournalSessionTestHarness.ResultAsync(coveredWaiter)).ShouldBe(JournalFlushResult.NotOwner);
        (await JournalSessionTestHarness.ResultAsync(lateWaiter)).ShouldBe(JournalFlushResult.NotOwner);

        (h.Session.IsEnded, h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((true, JournalSessionEndReason.LockGivenUp, true));
        h.Session.EndError.ShouldBeNull();
        (h.FlushCount, h.Hold.Checks).ShouldBe((1, 1));

        // Nothing is taken back, and nothing goes on: a later check that would pass confirms nothing of this session.
        h.Hold.IsOwner = _ => true;
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out _).ShouldBeFalse();
        (await JournalSessionTestHarness.ResultAsync(first.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);
        (h.FlushCount, h.Hold.Checks).ShouldBe((1, 1));
    }

    [TestMethod]
    [DataRow(nameof(JournalSessionStep.Flushing))]
    [DataRow(nameof(JournalSessionStep.Flushed))]
    [DataRow(nameof(JournalSessionStep.OwnershipChecked))]
    public async Task LockGivenUp_WhileAFlushIsInProgress_TheFlushConfirmsNothing_WhateverItAndItsCheckCameTo(string givenUpAt)
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);

        // The hold is one whose handles would still answer: only the end of the session keeps the flush from confirming.
        var hold = new FakeJournalLockHold();
        var segment = JournalSegment.Create(h.Directory, 2);
        var session = new JournalSession(h.Lock, hold, segment);
        JournalSessionTestHarness.TryAppend(session, JournalSessionTestHarness.Line(A, 1), out var ticket).ShouldBeTrue();
        JournalSessionTestHarness.TryAppend(session, JournalSessionTestHarness.Line(A, 2), out var covered).ShouldBeTrue();

        var gate = new RepoOwnerTestHarness.Gate();
        var where = Enum.Parse<JournalSessionStep>(givenUpAt);

        session.StepHook = (step, _) =>
        {
            if (step == where)
                gate.Enter();
        };

        var leader = Task.Run(() => ticket.FlushAsync().AsTask());
        gate.WaitUntilReached();

        var waiter = covered.FlushAsync().AsTask();

        // A health check on another thread fails and gives the lock up, which ends the session first. The waiter is answered at once.
        session.NoteLockGivenUp();

        (await JournalSessionTestHarness.ResultAsync(waiter)).ShouldBe(JournalFlushResult.NotOwner);
        leader.IsCompleted.ShouldBeFalse();

        // The flush goes on, on a handle that the end of the session has closed, or to a check that passes, or to its answer. It confirms nothing.
        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.NotOwner);

        (session.IsEnded, session.EndReason).ShouldBe((true, JournalSessionEndReason.LockGivenUp));
        JournalSessionTestHarness.TryAppend(session, JournalSessionTestHarness.Line(A, 3), out _).ShouldBeFalse();

        // The other session of the test, under another hold, is not touched by any of it.
        (await JournalSessionTestHarness.ResultAsync(first.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);
    }

    // The end of a session: damage, and what an end leaves

    [TestMethod]
    public async Task End_ForDamageThatARunFound_EndsTheSession_AndGivesTheLockUp()
    {
        var h = new JournalSessionTestHarness();
        var ticket = h.Append(A, 1);
        var waiterGate = h.HoldAt(JournalSessionStep.Flushed);
        var leader = h.FlushOnAnotherThread(ticket);
        waiterGate.WaitUntilReached();
        var waiter = h.Append(A, 2).FlushAsync().AsTask();

        var damage = new InvalidDataException("The carry holds something that is not a line.");
        h.Session.End(JournalSessionEndReason.DamageFound, damage);

        (h.Session.IsEnded, h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((true, JournalSessionEndReason.DamageFound, true));
        h.Session.EndError.ShouldBeSameAs(damage);
        (await JournalSessionTestHarness.ResultAsync(waiter)).ShouldBe(JournalFlushResult.Failed);

        waiterGate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Failed);

        h.TryAppend(JournalSessionTestHarness.Line(A, 3), out _).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => h.Session.End(JournalSessionEndReason.None));
    }

    [TestMethod]
    public void End_Again_ChangesNothing_AndTheFirstReasonStands()
    {
        var h = new JournalSessionTestHarness();
        var failure = h.FailAt(JournalSessionStep.Appending);

        h.TryAppend(JournalSessionTestHarness.Line(A, 1), out _).ShouldBeFalse();
        h.Session.EndReason.ShouldBe(JournalSessionEndReason.AppendFailed);

        // The mark is never cleared, and nothing replaces it.
        h.Session.End(JournalSessionEndReason.DamageFound, new InvalidDataException());
        h.Session.NoteLockGivenUp();
        h.Session.End(JournalSessionEndReason.FlushFailed);

        (h.Session.IsEnded, h.Session.EndReason).ShouldBe((true, JournalSessionEndReason.AppendFailed));
        h.Session.EndError.ShouldBeSameAs(failure);
        h.Session.FlushAsync().Result.ShouldBe(JournalFlushResult.Failed);
    }

    [TestMethod]
    public void End_ClosesTheHandles_AndLeavesTheSegmentsAsTheyAre()
    {
        var h = new JournalSessionTestHarness();
        h.Append(A, 1);
        var second = h.Cut();
        h.Append(A, 2);

        // While the session lives it has both segments open: the one that the cut closed until its flush, and the active one.
        Should.Throw<IOException>(() => h.First.File.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None).Dispose());
        Should.Throw<IOException>(() => second.File.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None).Dispose());

        h.Session.NoteLockGivenUp();

        (h.First.Handle.IsClosed, second.Handle.IsClosed).ShouldBe((true, true));
        h.First.File.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
        second.File.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None).Dispose();

        // Nothing was flushed, cut back or removed.
        h.FlushCount.ShouldBe(0);
        h.Read(1).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1));
        h.Read(2).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 2));

        // The owner gave the lock up itself, so the session did not ask it to.
        h.Hold.GiveUps.ShouldBe(0);
    }

    // The cut: the switch, and the flush of the segment it closed

    [TestMethod]
    public void Switch_LinesAppendedJustBeforeItAndJustAfter_AreInTheSegmentThatWasActive()
    {
        var h = new JournalSessionTestHarness();
        JournalSegment second;
        JournalSession.AppendTicket before;
        JournalSession.AppendTicket after;

        h.Append(A, 1);
        second = JournalSegment.Create(h.Directory, 2);

        // The switch is made under the journal lock, like an append, so every line is on one side of it.
        using (var journal = h.Session.EnterLock())
        {
            journal.ActiveSegment.ShouldBeSameAs(h.First);
            journal.TryAppend(JournalSessionTestHarness.Line(A, 2), out before).ShouldBeTrue();

            journal.TrySwitchSegment(second).ShouldBeTrue();

            journal.ActiveSegment.ShouldBeSameAs(second);
            journal.TryAppend(JournalSessionTestHarness.Line(A, 3), out after).ShouldBeTrue();
        }

        h.Append(A, 4);

        // The order of the appends goes on across the segments.
        (before.Sequence, after.Sequence).ShouldBe((2, 3));

        h.Read(1).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1) + JournalSessionTestHarness.Text(A, 2));
        h.Read(2).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 3) + JournalSessionTestHarness.Text(A, 4));
        h.First.Length.ShouldBe(JournalSegment.Header.Length + (2 * JournalSessionTestHarness.LineLength));

        // The switch flushes nothing: that is the next shared flush's to do.
        (h.FlushCount, h.First.Handle.IsClosed).ShouldBe((0, false));
    }

    [TestMethod]
    public async Task Switch_TheNextFlushMakesTheClosedSegmentsFlushFirst_AndThenClosesItsHandle_WhoeverAsks()
    {
        var h = new JournalSessionTestHarness();
        var inClosed = h.Append(A, 1);
        var second = h.Cut();
        var inSuccessor = h.Append(A, 2);
        h.ClearEvents();

        // The caller whose line is in the new segment asks. The flush of the closed segment is not its business, and is made first all the same.
        (await JournalSessionTestHarness.ResultAsync(inSuccessor.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        h.Events.ShouldBe(["flush 1", "flush 2", "flushed", "check", "checked"]);
        (h.First.Handle.IsClosed, second.Handle.IsClosed).ShouldBe((true, false));

        // A waiter whose line is in the closed segment is confirmed by the same flush.
        h.ClearEvents();
        inClosed.FlushAsync().Result.ShouldBe(JournalFlushResult.Confirmed);
        h.Events.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Switch_NoFlushOfTheSuccessorIsAnsweredBeforeTheFlushOfTheClosedSegmentHasSucceeded()
    {
        var h = new JournalSessionTestHarness();
        var inClosed = h.Append(A, 1);
        var second = h.Cut();
        var inSuccessor = h.Append(A, 2);
        h.ClearEvents();

        // The flush of the closed segment is under way.
        var gate = h.HoldAt(JournalSessionStep.Flushing, h.First);
        var leader = h.FlushOnAnotherThread(inSuccessor);
        gate.WaitUntilReached();

        var closedWaiter = inClosed.FlushAsync().AsTask();

        // Nothing has been flushed of the successor, and nobody has been answered.
        h.Events.ShouldBe(["flush 1"]);
        (leader.IsCompleted, closedWaiter.IsCompleted).ShouldBe((false, false));

        gate.Open();

        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(closedWaiter)).ShouldBe(JournalFlushResult.Confirmed);
        h.Events.ShouldBe(["flush 1", "flush 2", "flushed", "check", "checked"]);
        second.Handle.IsClosed.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Switch_FlushOfTheClosedSegmentFails_NothingOfTheSuccessorIsConfirmed_AndTheSessionEnds()
    {
        var h = new JournalSessionTestHarness();
        var inClosed = h.Append(A, 1);
        var second = h.Cut();
        var inSuccessor = h.Append(A, 2);
        h.ClearEvents();

        var gate = h.HoldAt(JournalSessionStep.Flushing, h.First);
        var failure = h.FailAt(JournalSessionStep.Flushing, h.First);

        var leader = h.FlushOnAnotherThread(inSuccessor);
        gate.WaitUntilReached();
        var closedWaiter = inClosed.FlushAsync().AsTask();
        gate.Open();

        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Failed);
        (await JournalSessionTestHarness.ResultAsync(closedWaiter)).ShouldBe(JournalFlushResult.Failed);

        // The successor was never flushed and ownership never checked: a confirmed line implies that every line before it is on disk, and the lines
        // of the closed segment are not known to be.
        h.Events.ShouldBe(["flush 1"]);
        (h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((JournalSessionEndReason.FlushFailed, true));
        h.Session.EndError.ShouldBeSameAs(failure);

        // The end of the session closed both handles.
        (h.First.Handle.IsClosed, second.Handle.IsClosed).ShouldBe((true, true));
        h.TryAppend(JournalSessionTestHarness.Line(A, 3), out _).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Switch_ByARunThatWasCancelledAfterIt_TheNextFlushIsMadeWhoeverAsks_EvenForALineThatWasConfirmedBefore()
    {
        var h = new JournalSessionTestHarness();
        var early = h.Append(A, 1);
        (await JournalSessionTestHarness.ResultAsync(early.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        // A line that is not waited for, and then the cut. The run is cancelled before it does anything else.
        h.Append('E', 2);
        h.Cut();
        h.ClearEvents();

        // The first flush that is asked for after a cut is made, although the line it is asked for was confirmed long ago: the flush of the
        // closed segment belongs to the writer and is left undone by nobody.
        (await JournalSessionTestHarness.ResultAsync(early.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        // The new segment holds nothing but its header, which its creation flushed.
        h.Events.ShouldBe(["flush 1", "flushed", "check", "checked"]);
        h.First.Handle.IsClosed.ShouldBeTrue();

        // And then nothing is left to do.
        h.ClearEvents();
        early.FlushAsync().Result.ShouldBe(JournalFlushResult.Confirmed);
        h.Session.FlushAsync().Result.ShouldBe(JournalFlushResult.Confirmed);
        h.Events.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Switch_ClosedSegmentWhoseLinesAreAllOnDisk_IsNotFlushedAgain_AndItsHandleIsClosedByTheNextFlush()
    {
        var h = new JournalSessionTestHarness();
        (await JournalSessionTestHarness.ResultAsync(h.Append(A, 1).FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        h.Cut();
        h.ClearEvents();

        // What a run asks for after its cut: everything closed flushed, and the handle closed, so that it can delete the segment once its carry
        // is in place.
        (await JournalSessionTestHarness.ResultAsync(h.Session.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        h.Events.ShouldBe(["flushed", "check", "checked"]);
        h.First.Handle.IsClosed.ShouldBeTrue();
        h.First.File.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
    }

    [TestMethod]
    public async Task Switch_TwoCutsBeforeAFlush_BothClosedSegmentsAreFlushedInTheOrderTheyWereClosed()
    {
        var h = new JournalSessionTestHarness();
        h.Append(A, 1);
        var second = h.Cut();
        h.Append(A, 2);
        var third = h.Cut();
        var ticket = h.Append(A, 3);
        h.ClearEvents();

        (await JournalSessionTestHarness.ResultAsync(ticket.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        h.Events.ShouldBe(["flush 1", "flush 2", "flush 3", "flushed", "check", "checked"]);
        (h.First.Handle.IsClosed, second.Handle.IsClosed, third.Handle.IsClosed).ShouldBe((true, true, false));
    }

    [TestMethod]
    public async Task Switch_WhileAFlushIsInProgress_TheLinesAppendedSinceItBeganWaitForTheNext_WhichFlushesTheClosedSegmentFirst()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        h.ClearEvents();

        // A flush of the first segment is under way when a run makes its cut.
        var gate = h.HoldAt(JournalSessionStep.Flushing);
        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        var justBefore = h.Append(A, 2);
        var second = h.Cut();
        var justAfter = h.Append(A, 3);

        var waiters = new[] { justBefore.FlushAsync().AsTask(), justAfter.FlushAsync().AsTask() };
        waiters.ShouldAllBe(t => !t.IsCompleted);

        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(waiters[0])).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(waiters[1])).ShouldBe(JournalFlushResult.Confirmed);

        // The flush in progress was of the first segment as the active one. The next one finds it closed, with a line that no flush has covered.
        h.Events.Where(e => e != "append 1" && e != "append 2").ShouldBe(
            ["flush 1", "flushed", "check", "checked", "flush 1", "flush 2", "flushed", "check", "checked"]);

        (h.First.Handle.IsClosed, second.Handle.IsClosed).ShouldBe((true, false));
    }

    [TestMethod]
    public void Switch_OfAnEndedSession_IsRefused_AndTheSegmentStaysTheCallers()
    {
        var h = new JournalSessionTestHarness();
        var second = JournalSegment.Create(h.Directory, 2);

        h.Session.End(JournalSessionEndReason.DamageFound);

        using (var journal = h.Session.EnterLock())
        {
            journal.TrySwitchSegment(second).ShouldBeFalse();
            journal.ActiveSegment.ShouldBeSameAs(h.First);
        }

        // An operation of an ended session changes nothing. The segment that was created is left with its header, as a cut that stopped before
        // its switch leaves it, and its handle is the caller's to close.
        second.Handle.IsClosed.ShouldBeFalse();
        second.Dispose();
        h.Read(2).ShouldBe(JournalSessionTestHarness.HeaderText);
    }

    [TestMethod]
    public void Switch_ToASegmentThatIsNotNumberedAboveTheActiveOne_Throws()
    {
        var h = new JournalSessionTestHarness();
        h.Cut();
        h.Cut();

        // A cut takes the number above the highest in its listing, so a number at or below the active segment's is a segment of another journal.
        var elsewhere = h.Directory.CombineDirectory("elsewhere", PathOptions.None);
        elsewhere.Create();

        using var below = JournalSegment.Create(elsewhere, 2);
        using var same = JournalSegment.Create(elsewhere, 3);

        using var journal = h.Session.EnterLock();

        Should.Throw<ArgumentOutOfRangeException>(() => h.Session.TrySwitchSegment(below));
        Should.Throw<ArgumentOutOfRangeException>(() => h.Session.TrySwitchSegment(same));
        journal.ActiveSegment.Number.ShouldBe(3);
    }

    [TestMethod]
    public async Task Switch_WhileAFlushThatBeganBeforeItIsInProgress_WhoeverAsksAfterItIsNotAnsweredByThatFlush_AndTheNextClosesTheHandle()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        h.ClearEvents();

        // A flush of the first segment, as the active one, is under way when a run makes its cut. Nothing is appended in between, so that flush
        // covers every line there is.
        var gate = h.HoldAt(JournalSessionStep.Flushing);
        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();

        var second = h.Cut();

        // The run asks for the closed segment to be flushed and its handle closed, and an operation asks again for a line that the flush in
        // progress covers. That flush does not answer either: it took over no closed segment, so it leaves the handle open.
        var run = h.Session.FlushAsync().AsTask();
        var again = first.FlushAsync().AsTask();
        (run.IsCompleted, again.IsCompleted).ShouldBe((false, false));

        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(run)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(again)).ShouldBe(JournalFlushResult.Confirmed);

        // The flush that is always made after a cut was made: it had no byte to flush, closed the handle and made its check. The run can now
        // delete the segment.
        h.Events.ShouldBe(["flush 1", "flushed", "check", "checked", "flushed", "check", "checked"]);
        (h.First.Handle.IsClosed, second.Handle.IsClosed).ShouldBe((true, false));
        h.First.File.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
    }

    [TestMethod]
    public async Task Switch_WhileTheFlushThatTookTheClosedSegmentOverIsInProgress_NobodyIsAnsweredBeforeItHasClosedTheHandle()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);
        (await JournalSessionTestHarness.ResultAsync(first.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        h.Cut();
        h.ClearEvents();

        // An operation asks first, for a line that was confirmed long ago, and so makes the flush that follows the cut. It has flushed nothing,
        // since nothing was left to flush, and has not closed the handle yet.
        var gate = h.HoldAt(JournalSessionStep.Closing, h.First);
        var leader = h.FlushOnAnotherThread(first);
        gate.WaitUntilReached();
        h.First.Handle.IsClosed.ShouldBeFalse();

        // The run asks now. Every line there is has been confirmed, and it is not answered at once all the same: the handle is still open.
        var run = h.Session.FlushAsync().AsTask();
        var again = first.FlushAsync().AsTask();
        (run.IsCompleted, again.IsCompleted).ShouldBe((false, false));

        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(run)).ShouldBe(JournalFlushResult.Confirmed);
        (await JournalSessionTestHarness.ResultAsync(again)).ShouldBe(JournalFlushResult.Confirmed);

        // One flush for all three, which closed the handle before it answered anybody.
        h.Events.ShouldBe(["flushed", "check", "checked"]);
        h.First.Handle.IsClosed.ShouldBeTrue();

        // From here a confirmed line is answered at once again.
        first.FlushAsync().IsCompletedSuccessfully.ShouldBeTrue();
        h.Events.ShouldBe(["flushed", "check", "checked"]);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task End_WhileAFlushIsFlushingTheSegmentsThatCutsClosed_ClosesThemUnderIt_AndTheFlushConfirmsNothing(int flushingSegment)
    {
        var h = new JournalSessionTestHarness();
        h.Append(A, 1);
        var second = h.Cut();
        h.Append(A, 2);
        var third = h.Cut();
        var ticket = h.Append(A, 3);
        h.ClearEvents();

        // A flush has taken both closed segments over and is about to flush the first of them, or has flushed and closed the first and is about
        // to flush the second.
        var gate = h.HoldAt(JournalSessionStep.Flushing, flushingSegment is 1 ? h.First : second);
        var leader = h.FlushOnAnotherThread(ticket);
        gate.WaitUntilReached();

        var waiter = ticket.FlushAsync().AsTask();
        waiter.IsCompleted.ShouldBeFalse();

        // The session ends on another thread: a health check failed, and the owner gives the lock up.
        h.Session.NoteLockGivenUp();

        // The waiter is answered at once, and every handle is closed, also those of the segments that the flush in progress holds.
        (await JournalSessionTestHarness.ResultAsync(waiter)).ShouldBe(JournalFlushResult.NotOwner);
        (h.First.Handle.IsClosed, second.Handle.IsClosed, third.Handle.IsClosed).ShouldBe((true, true, true));
        leader.IsCompleted.ShouldBeFalse();

        // The flush goes on to a handle that is closed, which fails it, in a session that has ended already. It answers what the session ended
        // with, flushes nothing more and makes no check, and the first reason stands.
        gate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.NotOwner);

        h.Events.ShouldBe(flushingSegment is 1 ? ["flush 1"] : ["flush 1", "flush 2"]);
        (h.Session.EndReason, h.Hold.Checks).ShouldBe((JournalSessionEndReason.LockGivenUp, 0));
        h.Session.EndError.ShouldBeNull();

        // Nothing is left behind for a later caller: the session answers, and its lock is free to be entered.
        (await JournalSessionTestHarness.ResultAsync(h.Session.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out _).ShouldBeFalse();
    }

    // The ticket of an append

    [TestMethod]
    public async Task Ticket_IsAnsweredByTheSessionOfItsAppend_AndNeverByALaterSessionThatHasConfirmedMoreLines()
    {
        var h = new JournalSessionTestHarness();
        var early = h.Append(A, 1);
        var late = h.Append(A, 2);

        // Another session of the same journal, under another hold, as the next take of the instance starts one. It has confirmed more lines than
        // the first session ever appended, so the places of the first session's tickets are all "confirmed" by its count.
        var laterHold = new FakeJournalLockHold();
        var later = new JournalSession(h.Lock, laterHold, JournalSegment.Create(h.Directory, 2));
        laterHold.Session = later;
        JournalSession.AppendTicket last = default;

        for (int i = 1; i <= 5; i++)
            JournalSessionTestHarness.TryAppend(later, JournalSessionTestHarness.Line(A, i), out last).ShouldBeTrue();

        (await JournalSessionTestHarness.ResultAsync(last.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);
        (last.Sequence, laterHold.Checks, h.Hold.Checks).ShouldBe((5, 1, 0));

        // A ticket is asked for its flush and names its own session: there is nothing to hand it to. The first session makes the flush, of its
        // own segment, and its own hold confirms.
        h.ClearEvents();
        (await JournalSessionTestHarness.ResultAsync(early.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);
        h.Events.ShouldBe(["flush 1", "flushed", "check", "checked"]);
        (laterHold.Checks, h.Hold.Checks).ShouldBe((1, 1));

        // The first session ends with a line that no flush of it has confirmed. Its ticket is never answered as confirmed, whatever the later
        // session has confirmed since.
        var unconfirmed = h.Append(A, 3);
        h.Session.NoteLockGivenUp();

        (await JournalSessionTestHarness.ResultAsync(unconfirmed.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);
        (await JournalSessionTestHarness.ResultAsync(late.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);
        (await JournalSessionTestHarness.ResultAsync(early.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);

        // Nor is the ticket of an append that the ended session refused.
        h.TryAppend(JournalSessionTestHarness.Line(A, 4), out var refused).ShouldBeFalse();
        (await JournalSessionTestHarness.ResultAsync(refused.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);

        // The later session was asked nothing and is as it was.
        (later.IsEnded, laterHold.Checks, laterHold.GiveUps).ShouldBe((false, 1, 0));
        last.FlushAsync().Result.ShouldBe(JournalFlushResult.Confirmed);
    }

    [TestMethod]
    public void Ticket_ThatNoAppendMade_BelongsToNoSession_AndCannotBeFlushed()
    {
        JournalSession.AppendTicket ticket = default;

        ticket.Sequence.ShouldBe(0);
        Should.Throw<InvalidOperationException>(() => ticket.FlushAsync().AsTask());
    }

    // An ownership check that throws, the guard when its caller throws, and two that give the lock up at once

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OwnershipCheck_ThatThrows_IsACheckThatFailed_EndsTheSession_AndGivesTheLockUp(bool inAFlush)
    {
        var h = new JournalSessionTestHarness();
        var ticket = h.Append(A, 1);
        var failure = new InvalidOperationException("Something the check was never expected to throw.");

        h.Hold.Checking = () => throw failure;

        if (inAFlush)
            (await JournalSessionTestHarness.ResultAsync(ticket.FlushAsync())).ShouldBe(JournalFlushResult.NotOwner);
        else
            h.Session.ConfirmOwnership().ShouldBeFalse();

        // Nothing escaped, and nothing was left half done: the session has ended and the hold is given up.
        (h.Session.IsEnded, h.Session.EndReason, h.Hold.IsGivenUp).ShouldBe((true, JournalSessionEndReason.LockGivenUp, true));
        h.Session.EndError.ShouldBeSameAs(failure);
        (h.Hold.Checks, h.Hold.GiveUps).ShouldBe((1, 1));
        h.TryAppend(JournalSessionTestHarness.Line(A, 2), out _).ShouldBeFalse();

        h.Hold.Checking = null;
        h.Session.ConfirmOwnership().ShouldBeFalse();
        h.Hold.Checks.ShouldBe(1);
    }

    [TestMethod]
    public void Guard_WhenTheCallersOwnCodeThrowsInsideTheHold_LeavesTheLock_AndGivesTheRepositoryLockUpOnlyAfterAFailedAppend()
    {
        var h = new JournalSessionTestHarness();

        // With no failure of the journal: the hold is left, and nothing else happens.
        Action appendAndThrow = () =>
        {
            using var journal = h.Session.EnterLock();

            journal.TryAppend(JournalSessionTestHarness.Line(A, 1), out _).ShouldBeTrue();
            throw new FormatException("The caller's own failure.");
        };

        Should.Throw<FormatException>(appendAndThrow);

        (h.Lock.IsHeldByCurrentThread, h.Session.IsEnded, h.Hold.GiveUps).ShouldBe((false, false, 0));
        h.Append(A, 2);

        // After an append that failed in the same hold: the hold is left, and then the repository lock is given up, once, although the caller
        // never got to say anything.
        var failure = h.FailAt(JournalSessionStep.Appending);

        Action failToAppendAndThrow = () =>
        {
            using var journal = h.Session.EnterLock();

            journal.TryAppend(JournalSessionTestHarness.Line(A, 3), out _).ShouldBeFalse();
            throw new FormatException("The caller's own failure.");
        };

        Should.Throw<FormatException>(failToAppendAndThrow);

        (h.Lock.IsHeldByCurrentThread, h.Session.EndReason, h.Hold.GiveUps).ShouldBe((false, JournalSessionEndReason.AppendFailed, 1));
        h.Session.EndError.ShouldBeSameAs(failure);
        h.First.Handle.IsClosed.ShouldBeTrue();
        h.Read(1).ShouldBe(JournalSessionTestHarness.HeaderText + JournalSessionTestHarness.Text(A, 1) + JournalSessionTestHarness.Text(A, 2));

        // The journal lock is free for whoever else uses it.
        using (h.Lock.EnterGuard())
        {
        }
    }

    [TestMethod]
    public async Task GiveUp_ByTheSessionAfterAFailedAppendAndByTheOwnerAtOnce_EndsTheSessionOnce_AndBothReturn()
    {
        var h = new JournalSessionTestHarness();
        var first = h.Append(A, 1);

        // A flush is between its flush and its check, with a waiter.
        var flushGate = h.HoldAt(JournalSessionStep.Flushed);
        var leader = h.FlushOnAnotherThread(first);
        flushGate.WaitUntilReached();
        var waiter = h.Append(A, 2).FlushAsync().AsTask();

        // An append fails on one thread. Its guard has left the journal lock, answered the waiter and closed the handles, and is inside its give-up
        // of the hold.
        var giveUpGate = new RepoOwnerTestHarness.Gate();
        int giveUps = 0;

        h.Hold.GivingUp = () =>
        {
            if (Interlocked.Increment(ref giveUps) is 1)
                giveUpGate.Enter();
        };

        var failure = h.FailAt(JournalSessionStep.Appending);
        var append = Task.Run(() => h.TryAppend(JournalSessionTestHarness.Line(A, 3), out _));
        giveUpGate.WaitUntilReached();

        // The owner gives the same hold up at that moment, for a health check that failed, which tells the session first. It returns without
        // waiting for the other give-up, and changes nothing of how the session ended.
        h.Hold.GiveUp();

        (h.Hold.IsGivenUp, h.Session.EndReason, append.IsCompleted).ShouldBe((true, JournalSessionEndReason.AppendFailed, false));
        (await JournalSessionTestHarness.ResultAsync(waiter)).ShouldBe(JournalFlushResult.Failed);

        giveUpGate.Open();
        (await append.WaitAsync(RepoOwnerTestHarness.Timeout)).ShouldBeFalse();

        flushGate.Open();
        (await JournalSessionTestHarness.ResultAsync(leader)).ShouldBe(JournalFlushResult.Failed);

        // One end, with the reason and the error of the first, however many came to give the lock up.
        (h.Session.EndReason, h.First.Handle.IsClosed).ShouldBe((JournalSessionEndReason.AppendFailed, true));
        h.Session.EndError.ShouldBeSameAs(failure);
        h.Hold.GiveUps.ShouldBeGreaterThanOrEqualTo(2);
    }
}
