namespace FulcrumFS.Backup;

/// <summary>
/// The validation of the system clock against one reference time source, or against several that are equal (see <see cref="ReferenceTimeValidation"/>): the last
/// answer of the source, whether it still counts, and the question that is under way.
/// </summary>
/// <remarks>
/// <para>
/// <b>When the source is asked.</b> Only a look asks it: if there is no answer that counts, if the answer does not serve the caller, because it is too old for it or
/// the clock is further from the reference than it allows, and while the answer still serves, if that is <see cref="RenewalAge"/> old or the clock has moved by
/// <see cref="RenewalStep"/>. Ordinary clocks drift apart by seconds in a day, and an answer would otherwise end before it is renewed: at 50 parts in a million that
/// left 41 of 960 looks in ten days without one. There is one call of the source at a time, whoever looks.</para>
/// <para>
/// <b>After a question that did not help</b> the source is not asked for <see cref="RetryDelay"/>, and twice as long after each further one, up to
/// <see cref="MaxRetryDelay"/>. It did not help if it failed or if its offset is not allowed for whoever asked. An answer that helps ends this. So does a step of the
/// clock, after which a source that had answered is asked at once and one that had failed after <see cref="RetryDelay"/>. <see cref="Ask"/> goes by
/// <see cref="RetryDelay"/> alone.</para>
/// <para>
/// <b>The source is called twice in any minute at most,</b> whatever the reason and whoever looks: no third call is made within <see cref="RetryDelay"/> of the first of
/// the two before it. A clock that is set or moves again and again, or that cannot be read, would have it asked at every look otherwise. Two, so that a look
/// that waits can ask again after a step. Until the minute is over a look says what it knows, and one that waits has nothing to wait for.</para>
/// <para>
/// <b>What an answer is.</b> The offset that the source measured, kept for every caller, whose own allowed offset decides what it means. It holds for
/// <see cref="MaxAge"/> from when the source was called. The system clock moves away from the reference by as much as it moves against the monotonic clock, so
/// that difference is added to the offset. <b>Once it is more than <see cref="MaxClockStep"/> the answer has ended:</b> the clock was set, or the machine slept and
/// its monotonic clock did not count that. An answer that was asked for before that does not count either. When the source read the clock during its call is not
/// known, so what the clock moved by during the call may be in the offset already or not, and the offset has to be allowed both ways.</para>
/// <para>
/// <b>What is not seen:</b> a step and its undoing that are both inside one call of the source, and what moves both clocks alike (see
/// <see cref="ReferenceTimeValidation.LookAsync"/>).</para>
/// <para>
/// <b>The source is code of the host.</b> It is called on the thread pool, with no lock held and in no caller's flow of execution. A question ends after
/// <see cref="QuestionLimit"/>, whatever the source does. The call is cancelled then, and what it still answers is dropped, but the source is not called again before
/// it has returned: a source that never returns costs one call. Nothing waits for a call, and only <see cref="LookAsync"/> waits for a question.</para>
/// <para>
/// <b>It does not hold the source,</b> which would then never be collected: every look brings it. Only a call that is under way does.</para>
/// </remarks>
internal sealed class SourceTimeValidation(TimeProvider clock, TimeProvider timers)
{
    /// <summary>
    /// How long an answer holds.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>
    /// The age of an answer from which the source is asked again, while the answer still holds.
    /// </summary>
    public static readonly TimeSpan RenewalAge = TimeSpan.FromHours(20);

    /// <summary>
    /// The time after a question that did not help in which the source is not asked again. It doubles with each further one (see <see cref="GetRetryDelay"/>). It is
    /// also the time in which the source is not called more than twice.
    /// </summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest time after a question that did not help in which the source is not asked again. It is shorter than the 15 minutes at which a repository looks
    /// by default, which would otherwise just miss it, and find only at every other look that the source has recovered.
    /// </summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(14);

    /// <summary>
    /// The longest time that a question takes.
    /// </summary>
    public static readonly TimeSpan QuestionLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The most that the system clock may move against the monotonic clock, forward or back, before an answer ends.
    /// </summary>
    public static readonly TimeSpan MaxClockStep = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The movement of the system clock against the monotonic clock from which the source is asked again, while the answer still holds.
    /// </summary>
    public static readonly TimeSpan RenewalStep = MaxClockStep / 2;

    // The questions that one look waits for: a second one only if the clock was set during the first.
    private const int MaxQuestionsPerLook = 2;

    // The question whose call the flow of execution is inside. One for the process, since a question is asked for every repository.
    private static readonly AsyncLocal<Question?> _inside = new();

    // Guards everything below, and the state of a question. A leaf, held for a few instructions and never across a call of the source.
    private readonly Lock _sync = new();

    private Answer? _answer;

    // The question whose call has not returned, which may have ended.
    private Question? _question;

    // The monotonic readings at the last call of the source and at the one before it, or null if there was none.
    private long? _lastCallAt;
    private long? _callBeforeLastAt;

    // The questions in a row that did not help, or null if the last one did.
    private Fruitless? _fruitless;

    // For the reason that a look gives: why there is no answer, or null if there is no other reason than that none has come, and the last that the source said.
    private TimeNotValidatedReason? _problem;
    private TimeSpan? _lastOffset;
    private DateTime? _lastOffsetAskedAt;
    private Exception? _lastException;

    /// <summary>
    /// Gets a value indicating whether the caller is inside a call that asks a source of this validation.
    /// </summary>
    public bool IsInsideQuestion => _inside.Value is { HasReturned: false } question && question.Validation == this;

    /// <summary>
    /// Returns the time after a question that did not help in which only <see cref="Ask"/> has the source asked again.
    /// </summary>
    /// <param name="count">The number of questions in a row that did not help, that one included.</param>
    public static TimeSpan GetRetryDelay(int count)
    {
        // Doubled no more often than it takes to reach the longest time, so that no count overflows.
        var delay = RetryDelay * (1 << Math.Min(count - 1, 4));
        return delay < MaxRetryDelay ? delay : MaxRetryDelay;
    }

    /// <summary>
    /// See <see cref="ReferenceTimeValidation.Look"/>.
    /// </summary>
    public CheckedTime Look(IReferenceTimeSource source, TimeSpan allowedClockOffset) => Look(source, allowedClockOffset, MaxAge, isStart: false, out _);

    /// <summary>
    /// See <see cref="ReferenceTimeValidation.Ask"/>.
    /// </summary>
    public void Ask(IReferenceTimeSource source, TimeSpan allowedClockOffset) => Look(source, allowedClockOffset, MaxAge, isStart: true, out _);

    /// <summary>
    /// See <see cref="ReferenceTimeValidation.LookAsync"/>.
    /// </summary>
    public async ValueTask<CheckedTime> LookAsync(
        IReferenceTimeSource source, TimeSpan allowedClockOffset, TimeSpan greatestAge, CancellationToken cancellationToken)
    {
        for (int waits = 0; ; waits++)
        {
            var time = Look(source, allowedClockOffset, greatestAge, isStart: false, out var question);

            if (time.IsValidated || question is null || waits is MaxQuestionsPerLook || IsInsideQuestion)
                return time;

            await question.Ended.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // One look. Gives the question that is not over yet, if there is one.
    private CheckedTime Look(IReferenceTimeSource source, TimeSpan allowedClockOffset, TimeSpan greatestAge, bool isStart, out Question? question)
    {
        lock (_sync)
        {
            var now = ClockReading.Read(clock);
            EndWhatIsOverLocked(now);

            bool isAllowed = _answer is { } answer && IsAllowed(answer, now, allowedClockOffset);
            bool isValidated = isAllowed && (GetAge(_answer!.Value, now) <= greatestAge || GetAge(_answer.Value, now) <= RetryDelay);

            if (_question is null && GetTimeToNextQuestionLocked(now, isValidated, isStart) <= TimeSpan.Zero)
                AskLocked(source, allowedClockOffset);

            question = _question is { IsOver: false } ? _question : null;

            if (!isValidated)
                return new(now, GetNotValidatedLocked(now, isAllowed));

            return new(now.UtcNow, now.Timestamp, BackupTimeValidation.ReferenceSource);
        }
    }

    // Ends what a step of the clock or its age has ended. It stays ended, also if the clock is set back to where it was.
    private void EndWhatIsOverLocked(ClockReading now)
    {
        if (_answer is { } answer)
        {
            if (HasStepped(answer.AskedAt, now))
            {
                _answer = null;
                _problem = TimeNotValidatedReason.ClockStepped;
            }
            else if (GetAge(answer, now) >= MaxAge)
            {
                _answer = null;
            }
        }

        if (_question is { AskedAt: { } askedAt } question && HasStepped(askedAt, now))
            question.IsOutdated = true;

        // A clock that was too far off may be right now. A source that failed may still fail.
        if (_fruitless is { } fruitless && HasStepped(fruitless.EndedAt, now))
            _fruitless = fruitless.IsFailure ? fruitless with { Count = 1 } : null;
    }

    // The time until a look asks the source, or zero or less if it is time to. An answer that does not serve one caller may just have been given to another.
    private TimeSpan GetTimeToNextQuestionLocked(ClockReading now, bool isValidated, bool isStart)
    {
        var time = TimeSpan.Zero;

        if (_fruitless is { } fruitless)
            time = (isStart ? RetryDelay : GetRetryDelay(fruitless.Count)) - clock.GetElapsedTime(fruitless.EndedAt.Timestamp, now.Timestamp);

        if (_answer is { } answer && !(isValidated && GetStep(answer.AskedAt, now).Duration() >= RenewalStep))
        {
            var toRenewal = (isValidated ? RenewalAge : RetryDelay) - GetAge(answer, now);
            time = toRenewal > time ? toRenewal : time;
        }

        if (_callBeforeLastAt is { } callAt)
        {
            var toThirdCall = RetryDelay - clock.GetElapsedTime(callAt, now.Timestamp);
            time = toThirdCall > time ? toThirdCall : time;
        }

        return time;
    }

    private TimeNotValidated GetNotValidatedLocked(ClockReading now, bool isAllowed)
    {
        var reason = _problem ?? TimeNotValidatedReason.NoAnswerYet;

        if (_answer is not null && !isAllowed)
            reason = TimeNotValidatedReason.OffsetNotAllowed;
        else if (_question is { IsOver: true })
            reason = TimeNotValidatedReason.CallNotReturned;

        return new TimeNotValidated(reason)
        {
            LastOffset = _lastOffset,
            LastOffsetAskedAt = _lastOffsetAskedAt,
            LastException = _lastException,
            NextTryAt = _question is null ? now.UtcNow + GetTimeToNextQuestionLocked(now, isValidated: false, isStart: false) : null,
        };
    }

    private void AskLocked(IReferenceTimeSource source, TimeSpan allowedClockOffset)
    {
        var question = new Question(this, allowedClockOffset);

        _question = question;
        question.Timer = timers.CreateTimer(
            static state => ((Question)state!).Validation.OnTimeout((Question)state), question, QuestionLimit, Timeout.InfiniteTimeSpan);

        // With no flow of execution, so that the source does not look as if it were called from inside whatever the look was made in.
        ThreadPool.UnsafeQueueUserWorkItem(static s => _ = s.question.Validation.CallAsync(s.question, s.source), (question, source), preferLocal: false);
    }

    // One call of the source, up to its return. It never throws.
    private async Task CallAsync(Question question, IReferenceTimeSource source)
    {
        lock (_sync)
        {
            // The pool had no thread for as long as the question had time. Nobody waits for the answer.
            if (question.IsOver)
            {
                _question = null;
                return;
            }

            // Read here and not in the look: the pool can take its time, and only what the clock does from here on matters to what the source measures.
            var now = ClockReading.Read(clock);

            question.AskedAt = now;
            (_callBeforeLastAt, _lastCallAt) = (_lastCallAt, now.Timestamp);
        }

        // Noted in the flow of this method, which the source is called in and which ends with it.
        _inside.Value = question;
        TimeSpan? offset = null;
        Exception? exception = null;

        try
        {
            offset = await source.GetSystemClockOffsetAsync(question.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Whatever the source throws, it has not answered.
            exception = ex;
        }

        lock (_sync)
        {
            question.HasReturned = true;
            _question = null;

            // What comes after the time of the question is dropped.
            if (question.IsOver)
                return;

            if (offset is { } value)
                EndWithAnswerLocked(question, value);
            else
                EndWithFailureLocked(question, TimeNotValidatedReason.Failed, exception);
        }
    }

    private void OnTimeout(Question question)
    {
        lock (_sync)
        {
            if (question.IsOver)
                return;

            EndWithFailureLocked(question, TimeNotValidatedReason.TimedOut, null);
        }

        question.Cancel();
    }

    private void EndWithAnswerLocked(Question question, TimeSpan offset)
    {
        var now = ClockReading.Read(clock);
        var askedAt = question.AskedAt!.Value;

        (_lastOffset, _lastOffsetAskedAt, _lastException) = (offset, askedAt.UtcNow, null);

        if (question.IsOutdated || HasStepped(askedAt, now))
        {
            _problem = TimeNotValidatedReason.ClockStepped;
            _fruitless = null;
        }
        else
        {
            var answer = new Answer(offset, askedAt, GetStep(askedAt, now));

            _answer = answer;
            _problem = null;
            _fruitless = IsAllowed(answer, now, question.AllowedClockOffset) ? null : new(now, GetFruitlessCountLocked() + 1, IsFailure: false);
        }

        question.End();
    }

    private void EndWithFailureLocked(Question question, TimeNotValidatedReason reason, Exception? exception)
    {
        _problem = reason;
        _lastException = exception;
        _fruitless = new(ClockReading.Read(clock), GetFruitlessCountLocked() + 1, IsFailure: true);

        question.End();
    }

    private int GetFruitlessCountLocked() => _fruitless?.Count ?? 0;

    // How far the system clock has moved against the monotonic clock between two readings.
    private TimeSpan GetStep(ClockReading from, ClockReading to) => to.UtcNow - from.UtcNow - clock.GetElapsedTime(from.Timestamp, to.Timestamp);

    // A reading that shows nothing counts as one that shows a step.
    private bool HasStepped(ClockReading from, ClockReading to) => !from.IsTogether || !to.IsTogether || GetStep(from, to).Duration() > MaxClockStep;

    private TimeSpan GetAge(Answer answer, ClockReading now) => clock.GetElapsedTime(answer.AskedAt.Timestamp, now.Timestamp);

    // Whether the clock is within the allowed offset, whether the source read it before or after it moved during the call.
    private bool IsAllowed(Answer answer, ClockReading now, TimeSpan allowedClockOffset)
    {
        var step = GetStep(answer.AskedAt, now);
        return IsWithin(step) && IsWithin(step - answer.StepDuringCall);

        // Written so that no offset of a source, however large, overflows.
        bool IsWithin(TimeSpan moved) => answer.Offset <= allowedClockOffset - moved && answer.Offset >= -allowedClockOffset - moved;
    }

    // What a source answered: how far the system clock was ahead of the reference, the clocks right before it was called, and what the system clock moved by against
    // the monotonic clock until the answer came.
    private readonly record struct Answer(TimeSpan Offset, ClockReading AskedAt, TimeSpan StepDuringCall);

    // The questions in a row that did not help: when the last of them ended, how many there are, and whether that one failed or gave an offset that is not allowed.
    private readonly record struct Fruitless(ClockReading EndedAt, int Count, bool IsFailure);

    // One question. It ends with the return of its call or with its time, whichever is first. Its state is changed under the lock.
    private sealed class Question(SourceTimeValidation validation, TimeSpan allowedClockOffset)
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _hasReturned;

        public SourceTimeValidation Validation { get; } = validation;

        // That of the look that asked, which says whether the answer helps.
        public TimeSpan AllowedClockOffset { get; } = allowedClockOffset;

        // The clocks right before the source was called, or null if it has not been yet.
        public ClockReading? AskedAt { get; set; }

        public CancellationToken CancellationToken => _cancellation.Token;

        public ITimer? Timer { get; set; }

        // Completes once the question is over. What came of it is read by another look.
        public Task Ended => _ended.Task;

        public bool IsOver => _ended.Task.IsCompleted;

        // Whether the call has returned. What the source started in it and that goes on is no longer inside it.
        public bool HasReturned
        {
            get => _hasReturned;
            set => _hasReturned = value;
        }

        // Whether a look has found that the clock was set since the source was called.
        public bool IsOutdated { get; set; }

        public void End()
        {
            Timer?.Dispose();
            _ended.TrySetResult();
        }

        // On the thread pool: the callbacks of the token are code of the host. What they throw is nobody's to handle, and is observed so that it does not come up as
        // an unobserved exception of the process.
        public void Cancel()
        {
            _cancellation.CancelAsync().ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }
}
