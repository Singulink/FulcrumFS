namespace FulcrumFS.Journal;

/// <summary>
/// A point in the work of a <see cref="JournalSession"/> at which a test may observe progress, hold the work up, or throw from
/// <see cref="JournalSession.StepHook"/> to leave what a failure at that point leaves. The hook is never set in production use.
/// </summary>
internal enum JournalSessionStep
{
    /// <summary>
    /// An append is about to write to the active segment. Raised with the journal lock held, so the hook must not call into the session or the
    /// journal. An exception thrown from the hook is taken for a failure of the write.
    /// </summary>
    Appending,

    /// <summary>
    /// A shared flush is about to flush a segment through its handle. Raised without the journal lock. An exception thrown from the hook is taken
    /// for a failure of the flush.
    /// </summary>
    Flushing,

    /// <summary>
    /// A shared flush has flushed a segment that a cut closed, if it had a byte to flush, and is about to close its handle. Raised without the
    /// journal lock. An exception thrown from the hook is taken for a failure of the flush.
    /// </summary>
    Closing,

    /// <summary>
    /// A shared flush has flushed every segment it had to, and its ownership check has not begun. Raised without the journal lock, with the segment
    /// that was the active one when the flush began.
    /// </summary>
    Flushed,

    /// <summary>
    /// The ownership check of a shared flush has returned, and nobody has been answered yet. Raised without the journal lock, with the segment that
    /// was the active one when the flush began.
    /// </summary>
    OwnershipChecked,
}

/// <summary>
/// Why a session of the journal ended (see <see cref="JournalSession.EndReason"/>).
/// </summary>
internal enum JournalSessionEndReason : byte
{
    /// <summary>
    /// The session has not ended.
    /// </summary>
    None,

    /// <summary>
    /// An append to the active segment failed.
    /// </summary>
    AppendFailed,

    /// <summary>
    /// A flush of a segment failed.
    /// </summary>
    FlushFailed,

    /// <summary>
    /// The hold of the repository lock that the session was started under was given up: an ownership check failed, wherever it was made, or the
    /// instance was disposed.
    /// </summary>
    LockGivenUp,

    /// <summary>
    /// A run found damage in its input.
    /// </summary>
    DamageFound,
}

/// <summary>
/// What a confirmed flush came to for a caller that waited for it (see <see cref="JournalSession.AppendTicket.FlushAsync"/>).
/// </summary>
internal enum JournalFlushResult : byte
{
    /// <summary>
    /// The caller's line is on disk, and the instance was confirmed to be the owner, by the hold that the session was started under, with a check
    /// that began after the flush had returned.
    /// </summary>
    Confirmed,

    /// <summary>
    /// The session has ended because the hold of the repository lock that it was started under was given up. The line does not count.
    /// </summary>
    NotOwner,

    /// <summary>
    /// The session has ended for another reason: an append or a flush failed, or a run found damage. The line does not count.
    /// </summary>
    Failed,
}

/// <summary>
/// One session of the journal: the time from one take of the repository lock to the moment the instance gives the lock up. It is the writer of
/// the journal's segments, with the confirmed flush.
/// </summary>
/// <remarks>
/// <para>
/// <b>A session is one object.</b> It holds the handle of its active segment, the state of its flushes, its ended mark, and the hold of the
/// repository lock that it was started under (<see cref="IJournalLockHold"/>). The mark is never cleared. Everything the session asks of the
/// repository lock it asks of that hold, so nothing it does is confirmed by a later take of the same instance.</para>
/// <para>
/// <b>What it does not know.</b> What a line says. It appends the bytes that its caller gives it, in order, and knows of a segment only its header and
/// its length. It reads nothing, lists nothing and creates no segment: its caller creates each segment (<see cref="JournalSegment.Create"/>) and
/// hands it over.</para>
/// <para>
/// <b>The journal lock</b> is the caller's: one <see cref="LeafLock"/> for the journal, which outlives every session, since it also guards what is in
/// memory about the transactions. An append is one positional write through the handle of the active segment, at the length the session keeps, and
/// it is made under that lock together with the change in memory that belongs to it. So the caller enters the lock through the session
/// (<see cref="EnterLock"/>), makes its change in memory and its append in that hold (<see cref="JournalSessionGuard.TryAppend"/>), and leaves it.
/// The lock is a leaf: it is never held across a flush, a wait or an ownership check, and every member here that makes one of those throws if the
/// calling thread holds it.</para>
/// <para>
/// <b>A confirmed flush</b> (<see cref="AppendTicket.FlushAsync"/>) is what makes a line count. In order: the segment is flushed through its
/// own handle, with the flush in which every error is an error; ownership is confirmed by the session's hold with a check that begins after the
/// flush has returned; and every caller whose line the flush covered is answered. Flushes are shared: one caller makes the flush for all, and a
/// caller whose line was appended after the flush in progress began waits for the next one, which one of the waiting callers makes.</para>
/// <para>
/// <b>One response to every fault: the session ends.</b> A failed append, a failed flush, a failed ownership check and damage that a run finds all
/// end it. The mark is set in one hold of the journal lock, after which every append is refused. Then, outside that hold, every caller that waits
/// for a flush is answered, the handles are closed and the repository lock is given up. Nothing is cut back, written again or kept for later: the
/// segments are left as they are, and the next session reads them as it would after a crash.</para>
/// </remarks>
internal sealed class JournalSession
{
    private readonly LeafLock _lock;
    private readonly IJournalLockHold _hold;

    // The fields below are read and changed under the journal lock, unless a comment says otherwise.

    // The segment that appends go to.
    private JournalSegment _active;

    // The segments that a cut closed and whose flush is still to be made, in the order they were closed. The next shared flush takes them over.
    private List<JournalSegment> _closed = [];

    // The closed segments that the shared flush in progress is flushing. Swapped with the list above and cleared under the journal lock, and read by
    // the one flush in progress outside it.
    private List<JournalSegment> _flushing = [];

    // The number of appends that have succeeded, in every segment, and the number of them that a confirmed flush has covered.
    private long _appended;
    private long _confirmed;

    // Whether a shared flush is in progress, the appends it covers, and the completion that the callers waiting for it share. The completion is made
    // by the first caller that has to wait, so a flush that nobody waits for allocates nothing.
    private bool _isFlushing;
    private long _flushTarget;
    private TaskCompletionSource<JournalFlushResult>? _flushWaiters;

    // The ended mark, which is never cleared. Written under the journal lock, and read without it where a stale reading does no harm.
    private volatile JournalSessionEndReason _endReason;
    private Exception? _endError;
    private bool _isEndCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalSession"/> class, which a session start does once it has created the session's first
    /// segment.
    /// </summary>
    /// <param name="journalLock">The journal lock, which the journal owns and every session of it shares.</param>
    /// <param name="hold">The hold of the repository lock that the session is started under.</param>
    /// <param name="segment">The active segment, newly created. The session owns it from here on and closes its handle.</param>
    public JournalSession(LeafLock journalLock, IJournalLockHold hold, JournalSegment segment)
    {
        _lock = journalLock;
        _hold = hold;
        _active = segment;
    }

    /// <summary>
    /// Gets the hold of the repository lock that the session was started under, which is the one that everything the session asks of the lock
    /// is asked of.
    /// </summary>
    internal IJournalLockHold Hold => _hold;

    /// <summary>
    /// Gets a value indicating whether the session has ended. Once it has, it never goes on: every append is refused and every flush is answered
    /// <see cref="JournalFlushResult.NotOwner"/> or <see cref="JournalFlushResult.Failed"/>.
    /// </summary>
    /// <remarks>
    /// Read without the journal lock, this says only that the session had ended at some moment before. An operation that must change nothing of an
    /// ended session reads it inside its hold of the journal lock (<see cref="JournalSessionGuard.IsEnded"/>).
    /// </remarks>
    public bool IsEnded => _endReason is not JournalSessionEndReason.None;

    /// <summary>
    /// Gets why the session ended, or <see cref="JournalSessionEndReason.None"/> while it has not.
    /// </summary>
    public JournalSessionEndReason EndReason => _endReason;

    /// <summary>
    /// Gets the failure that ended the session, if it ended with one: the exception of the append or the flush that failed.
    /// </summary>
    public Exception? EndError => IsEnded ? Volatile.Read(ref _endError) : null;

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="JournalSessionStep"/> with the segment concerned. <see langword="null"/> in all
    /// production use.
    /// </summary>
    internal Action<JournalSessionStep, JournalSegment>? StepHook { get; set; }

    private JournalFlushResult EndedFlushResult
    {
        get => _endReason is JournalSessionEndReason.LockGivenUp ? JournalFlushResult.NotOwner : JournalFlushResult.Failed;
    }

    /// <summary>
    /// Enters the journal lock for a hold in which the session can be appended to, and returns the guard that leaves it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one way to append. The caller makes the change in memory that belongs to a line in the same hold as the append of the line, reads
    /// <see cref="JournalSessionGuard.IsEnded"/> first if it must change nothing of an ended session, and disposes the guard on the thread that
    /// entered. Whatever else the caller guards with the journal lock it can do in this hold: it is the same lock.</para>
    /// <para>
    /// The guard is what gives the repository lock up after an append that failed. The failure sets the ended mark inside the hold, and when the
    /// guard is disposed it leaves the journal lock first and then answers the callers that wait for a flush, closes the handles and gives the
    /// repository lock up. A caller cannot leave that out.</para>
    /// </remarks>
    /// <exception cref="LockRecursionException">The calling thread already holds the journal lock.</exception>
    public JournalSessionGuard EnterLock() => new(this, _lock);

    /// <summary>
    /// Waits for a confirmed flush that covers every line appended before the call, and the flush of every segment that a cut has closed. A run
    /// calls this after its cut when it needs the closed segment flushed and its handle closed. A caller that waits for its own line asks the
    /// ticket of its append (<see cref="AppendTicket.FlushAsync"/>), which says how a flush is made and shared.
    /// </summary>
    /// <returns><see cref="JournalFlushResult.Confirmed"/> if every line appended before the call is on disk, the instance was confirmed to be the
    /// owner after it was, and no segment that a cut had closed before the call has its flush still to be made or its handle open. Any other result means
    /// that the session has ended.</returns>
    /// <exception cref="InvalidOperationException">The calling thread holds the journal lock.</exception>
    public ValueTask<JournalFlushResult> FlushAsync()
    {
        long appended;

        // Before the lock is entered, which would throw another exception for a thread that holds it.
        _lock.EnsureNotHeld();

        using (_lock.EnterGuard())
            appended = _appended;

        return FlushAsync(appended);
    }

    /// <summary>
    /// Confirms, with nothing to flush, that the instance still owns the repository by the hold that the session was started under. This is the
    /// check that precedes every attempt at a database commit after the first.
    /// </summary>
    /// <returns><see langword="true"/> if the session has not ended and its hold confirmed ownership with a check that began in this call;
    /// <see langword="false"/> if the session had ended, or if the check failed, in which case the session has ended.</returns>
    /// <remarks>
    /// A check that fails ends the session, as it does in a confirmed flush, and so does a check that throws: whatever comes out of the hold's
    /// check is a check that did not confirm, and is kept as the session's <see cref="EndError"/>. The check is synchronous I/O and is never made
    /// under the journal lock.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The calling thread holds the journal lock.</exception>
    public bool ConfirmOwnership()
    {
        _lock.EnsureNotHeld();

        if (IsEnded)
            return false;

        Exception? error = null;
        bool isOwner = false;

        try
        {
            isOwner = _hold.ConfirmOwnership();
        }
        catch (Exception ex)
        {
            error = ex;
        }

        if (!isOwner)
            End(JournalSessionEndReason.LockGivenUp, error);

        // A session that something else ended while the check was under way is not confirmed either.
        return !IsEnded;
    }

    /// <summary>
    /// Ends the session for a fault that its caller found, which is what a run does when it finds damage in its input: sets the ended mark, answers
    /// every caller that waits for a flush, closes the handles and gives the repository lock up. Does nothing but make sure of the last three if the
    /// session has ended already, in which case the reason and the error of the first end stand.
    /// </summary>
    /// <param name="reason">Why the session ends.</param>
    /// <param name="error">The failure that ends it, if there is one.</param>
    /// <remarks>
    /// The mark is set in one hold of the journal lock. Everything else is done after that hold, so the journal lock is never held while the
    /// repository lock is given up.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The calling thread holds the journal lock.</exception>
    public void End(JournalSessionEndReason reason, Exception? error = null)
    {
        if (reason is JournalSessionEndReason.None)
            throw new ArgumentOutOfRangeException(nameof(reason));

        _lock.EnsureNotHeld();

        using (_lock.EnterGuard())
            MarkEndedLocked(reason, error);

        CompleteEnd(giveUpLock: true);
    }

    /// <summary>
    /// Ends the session because the hold of the repository lock that it was started under is being given up: after an ownership check that failed,
    /// wherever it was made, or by a dispose of the instance. Whoever gives the hold up calls this first, so that every append is refused before the
    /// lock is free.
    /// </summary>
    /// <remarks>
    /// It does what <see cref="End"/> does but for giving the lock up, which its caller is doing.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The calling thread holds the journal lock.</exception>
    public void NoteLockGivenUp()
    {
        _lock.EnsureNotHeld();

        using (_lock.EnterGuard())
            MarkEndedLocked(JournalSessionEndReason.LockGivenUp, null);

        CompleteEnd(giveUpLock: false);
    }

    // MUST BE CALLED WITHIN THE JOURNAL LOCK, which the guard that calls it holds. One positional write at the length the session keeps. It opens
    // nothing and allocates nothing. A write that fails ends the session in this hold; the guard does the rest when it leaves the lock.
    internal bool TryAppend(ReadOnlySpan<byte> lines, out AppendTicket ticket)
    {
        // The ticket of an append that is refused is still this session's: asked for its flush, it answers what the session ended with.
        ticket = new AppendTicket(this, 0);

        if (IsEnded)
            return false;

        var segment = _active;

        try
        {
            StepHook?.Invoke(JournalSessionStep.Appending, segment);
            RandomAccess.Write(segment.Handle, lines, segment.Length);
        }
        catch (Exception ex)
        {
            // Whatever the write failed with, what the segment holds beyond its last good append is not known. Nothing follows it.
            MarkEndedLocked(JournalSessionEndReason.AppendFailed, ex);
            return false;
        }

        segment.Length += lines.Length;
        ticket = new AppendTicket(this, ++_appended);

        return true;
    }

    // MUST BE CALLED WITHIN THE JOURNAL LOCK, which the guard that calls it holds.
    internal bool TrySwitchSegment(JournalSegment next)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(next.Number, _active.Number, nameof(next));

        if (IsEnded)
            return false;

        _closed.Add(_active);
        _active = next;

        return true;
    }

    // MUST BE CALLED WITHIN THE JOURNAL LOCK, which the guard that calls it holds.
    internal JournalSegment GetActiveSegment() => _active;

    // Does what follows the ended mark, outside the hold of the journal lock that set it: answers the callers that wait for a flush, closes the
    // handles, and gives the repository lock up unless the caller is doing that. Whoever comes here second finds the first two done, and gives the
    // lock up all the same, which does nothing if it has been given up: so a caller that returns from here never leaves the lock held.
    internal void CompleteEnd(bool giveUpLock)
    {
        TaskCompletionSource<JournalFlushResult>? waiters = null;
        JournalSegment[]? segments = null;

        using (_lock.EnterGuard())
        {
            if (!_isEndCompleted)
            {
                _isEndCompleted = true;

                waiters = _flushWaiters;
                _flushWaiters = null;

                // A flush that is in progress on another thread has the handle it is using kept open by the runtime until its call returns, and
                // finds every other handle closed: it then fails, in a session that has ended already.
                segments = [_active, .. _closed, .. _flushing];
            }
        }

        waiters?.TrySetResult(EndedFlushResult);

        if (segments is not null)
        {
            foreach (var segment in segments)
                segment.Dispose();
        }

        if (giveUpLock)
            _hold.GiveUp();
    }

    private void MarkEndedLocked(JournalSessionEndReason reason, Exception? error)
    {
        if (IsEnded)
            return;

        _endError = error;
        _endReason = reason;
    }

    // The confirmed flush for the append with the specified place. Private, so that nothing asks one session for the flush of another session's
    // append: a caller goes through the ticket, which names its session.
    private ValueTask<JournalFlushResult> FlushAsync(long sequence)
    {
        return TryFlush(sequence, out var result, out var wait, out bool isCovered) ? new(result) : AwaitFlushAsync(sequence, wait!, isCovered);
    }

    // Answers at once, makes the flush, or says what to wait for. Returns false with the completion of the flush in progress and whether that flush
    // covers the caller's line.
    private bool TryFlush(long sequence, out JournalFlushResult result, out Task<JournalFlushResult>? wait, out bool isCovered)
    {
        JournalSegment active;
        long activeLength;
        long target;

        wait = null;
        isCovered = false;

        // A flush and its ownership check are never made under the journal lock.
        _lock.EnsureNotHeld();

        using (_lock.EnterGuard())
        {
            if (IsEnded)
            {
                result = EndedFlushResult;
                return true;
            }

            // Answered at once only while no segment that a cut closed has its flush still to be made or under way: until the flush that took such a segment
            // over has answered, its handle may be open, and a run that asks after its cut must not be told that it is closed.
            if (sequence <= _confirmed && _closed.Count is 0 && _flushing.Count is 0)
            {
                result = JournalFlushResult.Confirmed;
                return true;
            }

            if (_isFlushing)
            {
                // Continuations run on the thread pool, so that the caller that made the flush does not go on to run every waiter's work.
                wait = (_flushWaiters ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

                // The flush in progress does not cover a caller that comes after a cut which that flush did not take over, whatever its line: the
                // flush of the closed segment is still to be made and its handle open. That caller waits, and then makes the flush, or finds it made.
                isCovered = sequence <= _flushTarget && _closed.Count is 0;
                result = default;

                return false;
            }

            // This caller makes the flush, for every line appended up to here.
            _isFlushing = true;
            _flushTarget = target = _appended;

            (_closed, _flushing) = (_flushing, _closed);
            active = _active;
            activeLength = active.Length;
        }

        result = Flush(active, activeLength, target);
        return true;
    }

    private async ValueTask<JournalFlushResult> AwaitFlushAsync(long sequence, Task<JournalFlushResult> wait, bool isCovered)
    {
        while (true)
        {
            var result = await wait.ConfigureAwait(false);

            if (isCovered)
                return result;

            // The flush that has completed began before this caller's line was appended. One of the callers it left makes the next.
            if (TryFlush(sequence, out result, out var next, out isCovered))
                return result;

            wait = next!;
        }
    }

    // The shared flush, made by the one caller that began it, outside the journal lock.
    private JournalFlushResult Flush(JournalSegment active, long activeLength, long target)
    {
        var fault = JournalSessionEndReason.FlushFailed;
        Exception? error = null;
        bool isOwner = false;

        try
        {
            // The segments that a cut closed come first, and each is closed once its flush has returned.
            foreach (var closed in _flushing)
            {
                FlushSegment(closed, closed.Length);
                StepHook?.Invoke(JournalSessionStep.Closing, closed);
                closed.Dispose();
            }

            FlushSegment(active, activeLength);
            StepHook?.Invoke(JournalSessionStep.Flushed, active);

            // The check begins after the flush has returned, and is made against the hold that the session was started under.
            fault = JournalSessionEndReason.LockGivenUp;
            isOwner = _hold.ConfirmOwnership();
            StepHook?.Invoke(JournalSessionStep.OwnershipChecked, active);
        }
        catch (Exception ex)
        {
            // Never dropped: a file system can report a failed write to a handle once and then report success.
            error = ex;
            isOwner = false;
        }

        if (!isOwner)
            End(fault, error);

        TaskCompletionSource<JournalFlushResult>? waiters;
        JournalFlushResult result;

        using (_lock.EnterGuard())
        {
            _flushing.Clear();
            _isFlushing = false;

            waiters = _flushWaiters;
            _flushWaiters = null;

            // A session that ended while the flush or its check was under way confirms nothing, whatever they came to.
            if (IsEnded)
            {
                result = EndedFlushResult;
            }
            else
            {
                _confirmed = target;
                result = JournalFlushResult.Confirmed;
            }
        }

        waiters?.TrySetResult(result);
        return result;
    }

    private void FlushSegment(JournalSegment segment, long length)
    {
        if (length <= segment.FlushedLength)
            return;

        StepHook?.Invoke(JournalSessionStep.Flushing, segment);
        DurableIO.FlushFile(segment.Handle, segment.File);

        segment.FlushedLength = length;
    }

    /// <summary>
    /// The place of an append in the order of its session's appends, and the session: what a caller that needs its line to count asks for the
    /// confirmed flush that covers the line. The default value belongs to no session.
    /// </summary>
    /// <remarks>
    /// A ticket names the session that made the append, and the flush is asked of the ticket and of nothing else. So a line is never answered by
    /// another session, whose appends are counted on their own: an instance has a new session after every take, and a place in one says nothing in
    /// the next.
    /// </remarks>
    internal readonly struct AppendTicket
    {
        private readonly JournalSession? _session;

        internal AppendTicket(JournalSession session, long sequence)
        {
            _session = session;
            Sequence = sequence;
        }

        /// <summary>
        /// Gets the number of appends the session had made once this one was made, or zero for the ticket of an append that was refused.
        /// </summary>
        public long Sequence { get; }

        /// <summary>
        /// Waits for the confirmed flush that covers the append: the line is on disk, and the instance was confirmed to be the owner, by the hold
        /// that the session of the append was started under, after it was.
        /// </summary>
        /// <returns><see cref="JournalFlushResult.Confirmed"/> if the line counts. Any other result means that the session of the append has
        /// ended, by this flush or by something else, and that the line does not count. The ticket of an append that was refused answers what
        /// its session ended with.</returns>
        /// <remarks>
        /// <para>
        /// <b>The flush is shared.</b> If no flush is in progress, the caller makes one, for every line appended so far, on its own thread: the
        /// flush and the ownership check are synchronous I/O, and the call returns completed. If one is in progress, the caller awaits the
        /// completion that the waiters of that flush share and holds no thread meanwhile. A caller whose line was appended after that flush began
        /// is not answered by it: when it completes, one such caller makes the next flush and the others wait for that one. So any number of
        /// concurrent callers cost one or two flushes and one or two ownership checks.</para>
        /// <para>
        /// <b>What a flush does,</b> in order. It flushes the segments that a cut closed and whose flush is still to be made, oldest first, and closes the
        /// handle of each; then it flushes the active segment. A segment that has no byte beyond what an earlier flush covered is not flushed
        /// again. Then it makes the ownership check, which begins after the last flush has returned. Then it answers. No flush of a segment is
        /// answered before the flush of every segment closed before it has succeeded, so a confirmed line implies that every line appended
        /// before it, in any segment, is on disk.</para>
        /// <para>
        /// <b>An error from a flush is never dropped:</b> it ends the session, and so does a check that fails. Every waiter of the flush is then
        /// answered <see cref="JournalFlushResult.Failed"/> or <see cref="JournalFlushResult.NotOwner"/>, the caller that made the flush
        /// included. A session that is ended by something else while a flush is in progress answers the same, whatever the flush and its check
        /// come to.</para>
        /// <para>
        /// A line that a confirmed flush has covered already is answered at once, without a flush and without an allocation, unless a cut has
        /// closed a segment whose handle the writer has not closed yet. The first flush that is asked for after a cut is always made, whoever
        /// asks, also when a flush that began before the cut is still in progress, and nobody who asks after a cut is answered before the
        /// flush that closes the segment has answered. A flush that somebody waits for allocates the completion that its waiters share, and
        /// each waiter its own continuation.</para>
        /// <para>
        /// The call takes no cancellation token: a caller that has appended its line waits for what becomes of it.</para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">The calling thread holds the journal lock, or the ticket is the default value.</exception>
        public ValueTask<JournalFlushResult> FlushAsync()
        {
            if (_session is null)
                throw new InvalidOperationException("The ticket belongs to no session.");

            return _session.FlushAsync(Sequence);
        }
    }
}

/// <summary>
/// A hold of the journal lock in which a <see cref="JournalSession"/> can be appended to (see <see cref="JournalSession.EnterLock"/>). Disposing the
/// instance leaves the lock, on the thread that entered it.
/// </summary>
[NonCopyable]
internal ref struct JournalSessionGuard
{
    private readonly JournalSession _session;
    private LeafLockGuard _guard;

    internal JournalSessionGuard(JournalSession session, LeafLock journalLock)
    {
        _session = session;
        _guard = journalLock.EnterGuard();
    }

    /// <summary>
    /// Gets a value indicating whether the session has ended, read inside this hold: if it has not, it does not end before the hold is left, but by
    /// an append of this hold that fails.
    /// </summary>
    public readonly bool IsEnded => _session.IsEnded;

    /// <summary>
    /// Gets the active segment: the one that appends go to.
    /// </summary>
    public readonly JournalSegment ActiveSegment => _session.GetActiveSegment();

    /// <summary>
    /// Appends lines to the active segment: one positional write through its handle, at the length the session keeps.
    /// </summary>
    /// <param name="lines">The bytes of one or more complete lines, each with its line ending. The session does not look at them.</param>
    /// <param name="ticket">The ticket of the append, which a caller that waits for the confirmed flush that covers it asks for that flush.</param>
    /// <returns><see langword="true"/> if the lines were written; <see langword="false"/> if the session had ended, in which case nothing was
    /// written, or if the write failed, in which case the session has ended in this hold and what the write left in the segment is its end. Either
    /// way the caller's operation has failed, and nothing is to be tried again.</returns>
    /// <remarks>
    /// The write opens nothing and allocates nothing. A line that is appended is not on disk and does not count until a confirmed flush has covered
    /// it (<see cref="JournalSession.AppendTicket.FlushAsync"/>); a line that is safe to lose is simply not waited for.
    /// </remarks>
    public readonly bool TryAppend(ReadOnlySpan<byte> lines, out JournalSession.AppendTicket ticket) => _session.TryAppend(lines, out ticket);

    /// <summary>
    /// Makes a newly created segment the active one, which is the switch of a run's cut. The segment that was active is closed: nothing is appended
    /// to it again, its flush is still to be made, and the next shared flush makes that flush first and then closes its handle, whoever asks for it.
    /// </summary>
    /// <param name="next">The new segment, whose number is above the active one's. The session owns it once the switch is made.</param>
    /// <returns><see langword="true"/> if the switch was made; <see langword="false"/> if the session has ended, in which case nothing has changed
    /// and the segment is still the caller's to close.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The number of the segment is not above the active one's.</exception>
    public readonly bool TrySwitchSegment(JournalSegment next) => _session.TrySwitchSegment(next);

    /// <summary>
    /// Leaves the journal lock. If the session has ended, it then makes sure, outside the lock, that the callers waiting for a flush are answered,
    /// that the handles are closed and that the repository lock is given up.
    /// </summary>
    public void Dispose()
    {
        bool isEnded = _session.IsEnded;

        _guard.Dispose();

        if (isEnded)
            _session.CompleteEnd(giveUpLock: true);
    }
}
