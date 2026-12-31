using FulcrumFS.Backup;

namespace FulcrumFS;

// From the second round of the review of the validation of the system clock (the plan's 10.5): random histories against a model that knows the true time, and what
// could make the source be asked more often than twice a minute.
[PrefixTestClass]
public sealed class ReferenceTimeValidationHistoryTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _allowed = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    public required TestContext TestContext { get; set; }

    // How often a source is asked

    // What the clock does each time is less than a step, so every look is validated, and would have the answer renewed.
    [TestMethod]
    public async Task SmallMovements_ThatGoOn_HaveTheSourceAskedTwiceAMinuteAtMost()
    {
        int calls = await CountCallsInAnHourAsync(TimeSpan.FromSeconds(2), (clock, i) => clock.Utc += _second * (i % 2 is 0 ? 0.5 : -0.5));
        calls.ShouldBeLessThanOrEqualTo(122);
    }

    // Two services that set the clock against each other. A step is worth a question at once, and one more for the look that waits, but not one each time.
    [TestMethod]
    public async Task Steps_ThatGoOn_HaveTheSourceAskedTwiceAMinuteAtMost()
    {
        int calls = await CountCallsInAnHourAsync(TimeSpan.FromSeconds(5), (clock, i) => clock.Utc += TimeSpan.FromMinutes(i % 2 is 0 ? 1 : -1));
        calls.ShouldBeLessThanOrEqualTo(122);
    }

    [TestMethod]
    public async Task Clocks_ThatCannotBeReadTogether_HaveTheSourceAskedTwiceAMinuteAtMost()
    {
        int calls = await CountCallsInAnHourAsync(_second, (clock, _) => clock.PauseAtEachReading = TimeSpan.FromMilliseconds(11));
        calls.ShouldBeLessThanOrEqualTo(122);
    }

    // What holds

    // The two clocks run apart by an ordinary amount during a long run, whose answers are renewed all the while. What is worked out from the
    // validated time of its end is early then, by more than the 10 ms of a reading.
    [TestMethod]
    public async Task EarlierMoment_OfALongRun_WorkedOutFromAValidatedTime_IsOffByWhatTheClocksDriftedApart()
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock);
        long then = clock.GetTimestamp();
        var trueThen = clock.Utc;

        // The monotonic clock is fast by 50 parts in a million and the system clock is right.
        for (int i = 0; i < 40; i++)
        {
            clock.Move(TimeSpan.FromMinutes(15), monotonicPartsPerMillion: 50);
            Look(validation, source, _allowed);
            await source.AnswerAsync();
        }

        var time = Look(validation, source, _allowed);
        time.IsValidated.ShouldBeTrue();
        var workedOut = time.UtcNow - clock.GetElapsedTime(then, time.Timestamp);
        TestContext.WriteLine($"The moment came out {(trueThen.UtcDateTime - workedOut).TotalSeconds:0.00} s early.");
        workedOut.ShouldBe(trueThen.UtcDateTime - TimeSpan.FromSeconds(1.8), TimeSpan.FromMilliseconds(20));
    }

    // The longest time between questions is shorter than the time between two looks, so that no look just misses its end.
    [TestMethod]
    public async Task Recovery_OfASourceThatFailed_IsFoundByTheNextLook_OfARepositoryThatLooksEvery15Minutes()
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock) { IsFailing = true };
        var asked = new List<int>();

        for (int quarter = 0; quarter < 12; quarter++)
        {
            int calls = source.Calls;
            Look(validation, source, _allowed);

            if (clock.TimersSet > 0)
            {
                await source.AnswerAsync();
                asked.Add(quarter);
            }

            (source.Calls - calls).ShouldBeLessThanOrEqualTo(1);
            clock.Move(TimeSpan.FromMinutes(15));
        }

        asked.ShouldBe(Enumerable.Range(0, 12));
    }

    // A trim whose clock is stepped right after the source was called twice: it does not wait, and the source is asked again a minute after the first of the two calls.
    [TestMethod]
    public async Task LookThatWaits_AfterAStepRightAfterTwoCalls_IsHeldUpForAMinuteAtMost()
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock);
        Look(validation, source, _allowed);
        await source.AnswerAsync();
        clock.Move(_second * 20);
        clock.Utc += TimeSpan.FromMinutes(1);
        Look(validation, source, _allowed);
        await source.AnswerAsync();
        clock.Utc -= TimeSpan.FromMinutes(1);

        var look = LookForATrim();
        look.IsCompleted.ShouldBeTrue();
        var time = await look;
        (time.NotValidated!.Reason, time.NotValidated.NextTryAt).ShouldBe((TimeNotValidatedReason.ClockStepped, time.UtcNow + (_second * 40)));

        // Nor does a session that starts have it asked sooner.
        clock.Move((_second * 40) - TimeSpan.FromTicks(1));
        validation.Ask(BackupTimeValidation.ReferenceSource, _allowed, source);
        clock.TimersSet.ShouldBe(0);

        clock.Move(TimeSpan.FromTicks(1));
        look = LookForATrim();
        look.IsCompleted.ShouldBeFalse();
        await source.AnswerAsync();
        (await look.WaitAsync(_timeout, TestContext.CancellationToken)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(3);

        Task<CheckedTime> LookForATrim() => validation.LookAsync(
            BackupTimeValidation.ReferenceSource, _allowed, source, TimeSpan.FromHours(1), TestContext.CancellationToken).AsTask();
    }

    // The clocks could not be read together right before the source was called, and the clock is then set by as much as they were apart: the two cancel out.
    [TestMethod]
    public async Task Question_ThatBeginsWithClocksThatCannotBeReadTogether_ValidatesNothing()
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock);
        clock.OnTimerMade = () => clock.PauseBeforeEachReading = _second * 3;
        Look(validation, source, _second).IsValidated.ShouldBeFalse();
        await source.EnteredAsync();

        clock.OnTimerMade = null;
        clock.PauseBeforeEachReading = TimeSpan.Zero;
        source.Measure().ShouldBe(TimeSpan.Zero);
        clock.Utc += _second * 3;
        source.Answer(hasAnswer: true);
        Look(validation, source, _second).IsValidated.ShouldBeFalse();
    }

    // The clock has moved enough for the answer to be renewed, and the source fails: the answer goes on counting, and the source has its time between questions.
    [TestMethod]
    public async Task Renewal_AfterAMovement_ThatFails_IsTriedLessAndLessOften()
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock);
        Look(validation, source, _allowed);
        await source.AnswerAsync();
        source.IsFailing = true;
        clock.Utc += _second * 0.6;

        for (int minute = 0; minute < 60; minute++)
        {
            Look(validation, source, _allowed).IsValidated.ShouldBeTrue();
            await source.AnswerAsync();
            clock.Move(TimeSpan.FromMinutes(1));
        }

        // The first answer, and then after 1, 2, 4, 8 and 14 minutes, and 14 again.
        source.Calls.ShouldBe(1 + 8);
    }

    // During the time between questions a look that waits does not wait: it says at once that the time is not validated, and when the next question is due.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LookThatWaits_BetweenQuestions_AnswersAtOnce_AndSaysWhenTheNextOneIs(bool isRefusedByAnother)
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock) { IsFailing = !isRefusedByAnother };
        clock.Utc += TimeSpan.FromSeconds(3);

        // Five questions that did not help, of a repository that allows a second.
        for (int count = 1; count <= 5; count++)
        {
            Look(validation, source, _second).IsValidated.ShouldBeFalse();
            await source.AnswerAsync();
            clock.Move(count is 5 ? TimeSpan.FromMinutes(2) : SourceTimeValidation.GetRetryDelay(count));
        }

        source.Calls.ShouldBe(5);
        var look = validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, source, TimeSpan.FromMinutes(1), CancellationToken.None);
        look.IsCompleted.ShouldBeTrue();
        var time = await look;

        // Another repository, whose own look would be served, is held back by the refusals of the first if it wants an answer of the last minutes.
        time.NotValidated!.NextTryAt.ShouldBe(time.UtcNow + TimeSpan.FromMinutes(12));
        source.Calls.ShouldBe(5);

        // One that takes an answer of an hour is not.
        var hour = validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, source, TimeSpan.FromHours(1), CancellationToken.None);
        (await hour).IsValidated.ShouldBe(isRefusedByAnother);
    }

    // Several repositories with allowed offsets and greatest ages of their own share a source. The clock drifts, jumps, is set right and sleeps, threads pause on either
    // side of each reading, the clock moves between a look and the call, and answers come late, fail or never come. The model knows the true time at every reading.
    [TestMethod]
    public async Task RandomHistories_AgreeWithAModelThatKnowsTheTrueTime()
    {
        int histories = int.TryParse(Environment.GetEnvironmentVariable("HISTORIES"), out int count) ? count : 300;
        int looks = 0;
        int validated = 0;
        int questions = 0;
        int lateReturns = 0;

        for (int seed = 0; seed < histories; seed++)
        {
            var history = new History(seed);
            await history.RunAsync(250);
            looks += history.Looks;
            validated += history.Validated;
            questions += history.Questions;
            lateReturns += history.LateReturns;
        }

        TestContext.WriteLine($"{histories} histories, {looks} looks, {validated} validated, {questions} questions, {lateReturns} calls that returned late.");
        validated.ShouldBeGreaterThan(looks / 10);
    }

    // One hour of looks at an interval, with something done to the clock before each, and a source that answers at once with what is true.
    private async Task<int> CountCallsInAnHourAsync(TimeSpan interval, Action<ModelClock, int> act)
    {
        var clock = new ModelClock();
        var validation = new ReferenceTimeValidation(clock, clock);
        var source = new ModelSource(clock);
        Look(validation, source, _allowed);
        await source.AnswerAsync();

        long start = clock.GetTimestamp();

        for (int i = 0; clock.GetElapsedTime(start) < TimeSpan.FromHours(1); i++)
        {
            clock.Move(interval);
            act(clock, i);
            Look(validation, source, _allowed);

            if (clock.TimersSet > 0)
                await source.AnswerAsync();
        }

        TestContext.WriteLine($"{source.Calls} questions in the hour.");
        return source.Calls;
    }

    private static CheckedTime Look(ReferenceTimeValidation validation, IReferenceTimeSource source, TimeSpan allowed)
    {
        return validation.Look(BackupTimeValidation.ReferenceSource, allowed, source);
    }

    private sealed class History(int seed)
    {
        private readonly Random _random = new(seed);
        private readonly ModelClock _clock = new();
        private readonly List<Task<CheckedTime>> _waiting = [];
        private readonly List<(TimeSpan Allowed, TimeSpan Age)> _repositories = [];

        // The last answer that was given in time and with no step in its call, which is the only one that may count, and how far the offset that it gave can be from
        // all that the validation can know: what the clock did and undid during the call.
        private (long AskedAt, TimeSpan Unknown)? _accepted;
        private long _lastEnd;
        private bool _isInCall;
        private bool _isTimedOut;

        public int Looks { get; private set; }

        public int Validated { get; private set; }

        public int Questions { get; private set; }

        public int LateReturns { get; private set; }

        public async Task RunAsync(int events)
        {
            var validation = new ReferenceTimeValidation(_clock, _clock);
            var source = new ModelSource(_clock);
            double drift = (_random.NextDouble() - 0.5) * 200;

            for (int i = 0; i < 3; i++)
                _repositories.Add((_second * _random.Next(1, i is 0 ? 3 : 30), TimeSpan.FromMinutes(_random.Next(3) is 0 ? 0 : _random.Next(1, 300))));

            // Right before the source is called, and after the look has read the clocks.
            _clock.OnTimerMade = () =>
            {
                Questions++;

                if (_random.Next(8) is 0)
                    _clock.Utc += _second * ((_random.NextDouble() * 20) - 10);
            };

            for (int i = 0; i < events; i++)
            {
                switch (_random.Next(18))
                {
                    case 0 when _random.Next(5) is 0:
                        _clock.Utc += _second * ((_random.NextDouble() * 40) - 20);
                        break;
                    case 1:
                        _clock.Utc += _second * (_random.NextDouble() - 0.5);
                        break;
                    case 2:
                        _clock.Utc -= _clock.Offset;
                        break;
                    case 3 or 4:
                        _clock.Move(_second * (_random.NextDouble() * 6), drift);
                        break;
                    case 5:
                        _clock.Move(TimeSpan.FromMinutes(_random.NextDouble() * 40), drift);
                        break;
                    case 6 when _random.Next(4) is 0:
                        _clock.Move(TimeSpan.FromHours(_random.NextDouble() * 26), drift);
                        break;
                    case 6 when _random.Next(4) is 0:
                        // A sleep that the monotonic clock does not count.
                        _clock.Sleep(TimeSpan.FromMinutes(_random.NextDouble() * 60));
                        break;
                    case 7 or 12 when _isInCall:
                        source.Measure();
                        break;
                    case 16:
                        await StartSessionAsync(validation, source);
                        break;
                    case 17:
                        await LookWhenTheNextTryIsDueAsync(validation, source);
                        break;
                    case 8 or 13 when _isInCall:
                        await EndCallAsync(source);
                        break;
                    default:
                        await LookAsync(validation, source);
                        break;
                }

                if (_isInCall && !_isTimedOut && _clock.FireTimers())
                {
                    _isTimedOut = true;
                    _lastEnd = _clock.GetTimestamp();
                    await SettleWaitingAsync(source);
                }
            }
        }

        // A repository is opened: the source is asked unless there is a reason of a minute at most not to, or an answer that serves.
        private async Task StartSessionAsync(ReferenceTimeValidation validation, ModelSource source)
        {
            var (allowed, _) = _repositories[_random.Next(_repositories.Count)];
            validation.Ask(BackupTimeValidation.ReferenceSource, allowed, source);
            await EnterCallAsync(source);

            if (_isInCall)
                return;

            var calls = source.CallTimes;
            bool isTooSoon = IsWithinAMinute(_lastEnd) || (calls.Count > 1 && IsWithinAMinute(calls[^2])) || (_accepted is { } last && IsWithinAMinute(last.AskedAt));

            if (isTooSoon || Look(validation, source, allowed) is not { NotValidated: { } notValidated })
                return;

            // What is left is a call that ran out of time and was answered a moment ago, which the validation hears of on a thread of the pool. A time that has to
            // pass would be said, and the source is asked as soon as the call has returned.
            notValidated.NextTryAt.ShouldBeNull($"seed {seed}");
            LateReturns++;

            SpinWait.SpinUntil(
                () =>
                {
                    validation.Ask(BackupTimeValidation.ReferenceSource, allowed, source);
                    return _clock.TimersSet is 1;
                },
                _timeout).ShouldBeTrue($"seed {seed}");
            await EnterCallAsync(source);

            bool IsWithinAMinute(long timestamp) => _clock.GetElapsedTime(timestamp) < SourceTimeValidation.RetryDelay;
        }

        // What a look says of the next try is true to the tick, whatever keeps the source from being asked: none before it, and one then.
        private async Task LookWhenTheNextTryIsDueAsync(ReferenceTimeValidation validation, ModelSource source)
        {
            var (allowed, _) = _repositories[_random.Next(_repositories.Count)];
            var time = Look(validation, source, allowed);

            if (time.NotValidated?.NextTryAt is not { } next)
            {
                await EnterCallAsync(source);
                return;
            }

            _clock.Move(next - time.UtcNow - TimeSpan.FromTicks(1));
            Look(validation, source, allowed);
            _clock.TimersSet.ShouldBe(0, $"seed {seed}");
            _clock.Move(TimeSpan.FromTicks(1));
            Look(validation, source, allowed);
            _clock.TimersSet.ShouldBe(1, $"seed {seed}");
            await EnterCallAsync(source);
        }

        private async Task LookAsync(ReferenceTimeValidation validation, ModelSource source)
        {
            var (allowed, age) = _repositories[_random.Next(_repositories.Count)];
            _clock.PauseBeforeReading = GetPause();
            _clock.PauseAfterReading = GetPause();

            // One at a time waits, so that it is known when nothing goes on any more.
            if (_waiting.Count is 0 && _random.Next(3) is 0)
            {
                var look = validation.LookAsync(BackupTimeValidation.ReferenceSource, allowed, source, age, CancellationToken.None).AsTask();
                await EnterCallAsync(source);

                if (look.IsCompleted)
                    Check(await look, allowed, age, source);
                else
                    _waiting.Add(CheckLaterAsync(look, allowed, age, source));
            }
            else
            {
                var time = Look(validation, source, allowed);
                await EnterCallAsync(source);
                Check(time, allowed, SourceTimeValidation.MaxAge, source);
            }
        }

        private async Task<CheckedTime> CheckLaterAsync(Task<CheckedTime> look, TimeSpan allowed, TimeSpan age, ModelSource source)
        {
            var time = await look;
            Check(time, allowed, age, source);
            return time;
        }

        // A thread that is paused in the middle of a reading: not at all, for less than is noticed, for longer, or for as long as a step.
        private TimeSpan GetPause() => _random.Next(12) switch
        {
            0 => TimeSpan.FromMilliseconds(_random.NextDouble() * 9),
            1 => _second * (_random.NextDouble() * 20),
            _ => TimeSpan.Zero,
        };

        // If a question was started, waits until the source was called.
        private async Task EnterCallAsync(ModelSource source)
        {
            if (_isInCall || _clock.TimersSet is 0)
                return;

            await source.EnteredAsync();

            if (source.CallTimes is [.., var first, _, var third])
                _clock.GetElapsedTime(first, third).ShouldBeGreaterThanOrEqualTo(SourceTimeValidation.RetryDelay, $"seed {seed}");

            _isInCall = true;
            _isTimedOut = false;
        }

        private async Task EndCallAsync(ModelSource source)
        {
            bool hasAnswer = _random.Next(6) is not 0;
            var (askedAt, atStart, measured) = (source.AskedAt, source.OffsetAtStart, source.Measure());
            var moved = _clock.Offset - atStart;

            if (hasAnswer && !_isTimedOut && moved.Duration() <= SourceTimeValidation.MaxClockStep)
            {
                var atMeasure = measured - atStart;
                var (least, most) = moved < TimeSpan.Zero ? (moved, TimeSpan.Zero) : (TimeSpan.Zero, moved);
                var unknown = atMeasure < least ? least - atMeasure : atMeasure > most ? atMeasure - most : TimeSpan.Zero;

                // If a look found a step during the call, the answer does not count, and an earlier one that still does is stricter than this.
                _accepted = (askedAt, unknown > (_accepted?.Unknown ?? TimeSpan.Zero) ? unknown : _accepted?.Unknown ?? TimeSpan.Zero);
            }

            if (!_isTimedOut)
                _lastEnd = _clock.GetTimestamp();

            _isInCall = false;
            source.Answer(hasAnswer);
            await SettleWaitingAsync(source);
        }

        // The looks that waited for the question look again. Nothing moves until they have all come back or wait for another question, which is then called.
        private async Task SettleWaitingAsync(ModelSource source)
        {
            if (_waiting.Count is 0)
                return;

            SpinWait.SpinUntil(() => _waiting.All(t => t.IsCompleted) || (!_isInCall && _clock.TimersSet > 0), _timeout).ShouldBeTrue();
            await EnterCallAsync(source);

            foreach (var look in _waiting.Where(t => t.IsCompleted).ToList())
            {
                await look;
                _waiting.Remove(look);
            }
        }

        private void Check(CheckedTime time, TimeSpan allowed, TimeSpan age, ModelSource source)
        {
            Looks++;

            if (time.IsValidated)
            {
                Validated++;
                var accepted = _accepted.ShouldNotBeNull($"seed {seed}");
                var realAge = _clock.GetElapsedTime(accepted.AskedAt, time.Timestamp);
                var atLeast = age > SourceTimeValidation.RetryDelay ? age : SourceTimeValidation.RetryDelay;

                // Each of the readings can be 10 ms apart.
                var limit = allowed + accepted.Unknown + (ClockReading.MaxGap * 3);
                _clock.GetOffsetOfReading(time.UtcNow).Duration().ShouldBeLessThanOrEqualTo(limit, $"seed {seed}");
                realAge.ShouldBeLessThanOrEqualTo(atLeast, $"seed {seed}");
                realAge.ShouldBeLessThan(SourceTimeValidation.MaxAge, $"seed {seed}");
                time.NotValidated.ShouldBeNull();
            }
            else if (time.NotValidated!.NextTryAt is { } next)
            {
                // No question is under way, so one was over less than 14 minutes ago, and the next is no later than that.
                next.ShouldBeGreaterThan(time.UtcNow, $"seed {seed}");
                next.ShouldBeLessThanOrEqualTo(time.UtcNow + SourceTimeValidation.GetRetryDelay(9), $"seed {seed}");
                _clock.GetElapsedTime(_lastEnd, time.Timestamp).ShouldBeLessThan(SourceTimeValidation.GetRetryDelay(9), $"seed {seed}");
            }
        }
    }

    // Answers with the true offset of the clock when it measures, and only when the test says so.
    private sealed class ModelSource(ModelClock clock) : IReferenceTimeSource
    {
        private readonly SemaphoreSlim _entered = new(0);
        private TaskCompletionSource<TimeSpan?>? _held;
        private TimeSpan? _measured;
        private object? _timer;
        private int _calls;

        public bool IsFailing { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public long AskedAt { get; private set; }

        // Read by the test only while no call begins.
        public List<long> CallTimes { get; } = [];

        public TimeSpan OffsetAtStart { get; private set; }

        public ValueTask<TimeSpan?> GetSystemClockOffsetAsync(CancellationToken cancellationToken)
        {
            var held = new TaskCompletionSource<TimeSpan?>();
            (_held, _measured, AskedAt, OffsetAtStart) = (held, null, clock.GetTimestamp(), clock.Offset);
            _timer = clock.LastTimer;
            CallTimes.Add(AskedAt);
            Interlocked.Increment(ref _calls);
            _entered.Release();

            return new(held.Task);
        }

        public async Task EnteredAsync() => (await _entered.WaitAsync(_timeout)).ShouldBeTrue();

        public TimeSpan Measure() => _measured ??= clock.Offset;

        // The question is over once its timer is gone, whether or not somebody asks another one at once.
        public void Answer(bool hasAnswer)
        {
            object timer = _timer!;
            _held!.SetResult(hasAnswer ? Measure() : null);
            SpinWait.SpinUntil(() => !clock.IsSet(timer), _timeout).ShouldBeTrue();
        }

        public async Task AnswerAsync()
        {
            if (clock.TimersSet is 0)
                return;

            await EnteredAsync();
            Answer(!IsFailing);
        }
    }

    // The system clock, the monotonic clock and the true time, each moved by itself, with pauses on either side of a reading of the system clock. A timer fires only when
    // the test says so, and not in the middle of a reading.
    private sealed class ModelClock : TimeProvider
    {
        private readonly Lock _sync = new();
        private readonly List<ModelTimer> _timers = [];
        private readonly Dictionary<DateTime, TimeSpan> _offsets = [];
        private DateTimeOffset _utc = RepoOwnerTestHarness.StartTime;
        private DateTimeOffset _true = RepoOwnerTestHarness.StartTime;
        private long _timestamp;

        public DateTimeOffset Utc
        {
            get {
                lock (_sync)
                    return _utc;
            }
            set {
                lock (_sync)
                    _utc = value;
            }
        }

        public TimeSpan Offset
        {
            get {
                lock (_sync)
                    return _utc - _true;
            }
        }

        public TimeSpan PauseBeforeReading { get; set; }

        public TimeSpan PauseAfterReading { get; set; }

        public TimeSpan PauseAtEachReading { get; set; }

        public TimeSpan PauseBeforeEachReading { get; set; }

        public Action? OnTimerMade { get; set; }

        public object? LastTimer { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int TimersSet
        {
            get {
                lock (_sync)
                    return _timers.Count;
            }
        }

        public void Move(TimeSpan time, double systemPartsPerMillion = 0, double monotonicPartsPerMillion = 0)
        {
            lock (_sync)
            {
                _true += time;
                _utc += time + (time * (systemPartsPerMillion / 1e6));
                _timestamp += (time + (time * (monotonicPartsPerMillion / 1e6))).Ticks;
            }
        }

        public void Sleep(TimeSpan time)
        {
            lock (_sync)
            {
                _true += time;
                _utc += time;
            }
        }

        public TimeSpan GetOffsetOfReading(DateTime utcNow)
        {
            lock (_sync)
                return _offsets[utcNow];
        }

        public bool IsSet(object timer)
        {
            lock (_sync)
                return _timers.Contains(timer);
        }

        public bool FireTimers()
        {
            List<ModelTimer> due;

            lock (_sync)
                due = [.. _timers.Where(t => t.DueAt <= _timestamp)];

            due.ForEach(t => t.Fire());
            return due.Count > 0;
        }

        public override long GetTimestamp()
        {
            lock (_sync)
                return _timestamp;
        }

        public override DateTimeOffset GetUtcNow()
        {
            Move(PauseBeforeReading + PauseBeforeEachReading);
            PauseBeforeReading = TimeSpan.Zero;
            DateTimeOffset now;

            lock (_sync)
            {
                now = _utc;
                _offsets[now.UtcDateTime] = _utc - _true;
            }

            Move(PauseAfterReading + PauseAtEachReading);
            PauseAfterReading = TimeSpan.Zero;
            return now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ModelTimer(this, callback, state, GetTimestamp() + dueTime.Ticks);

            lock (_sync)
            {
                _timers.Add(timer);
                LastTimer = timer;
            }

            OnTimerMade?.Invoke();
            return timer;
        }

        private sealed class ModelTimer(ModelClock clock, TimerCallback callback, object? state, long dueAt) : ITimer
        {
            public long DueAt => dueAt;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose()
            {
                lock (clock._sync)
                    clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
