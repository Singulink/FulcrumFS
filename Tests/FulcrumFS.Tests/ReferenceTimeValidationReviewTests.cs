using System.Runtime.CompilerServices;
using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// From the independent review of the validation of the system clock (the plan's 10.5). Here the reference is a clock of its own, the monotonic one, so a test knows
// how far off the system clock really is at each look.
[PrefixTestClass]
public sealed class ReferenceTimeValidationReviewTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _allowed = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private readonly ManualTimeProvider _time = new(RepoOwnerTestHarness.StartTime);
    private readonly HookedClock _clock;
    private readonly ReferenceTimeValidation _validation;

    public ReferenceTimeValidationReviewTests()
    {
        _clock = new HookedClock(_time);
        _validation = new ReferenceTimeValidation(_clock, _clock);
    }

    public required TestContext TestContext { get; set; }

    // How far the system clock is ahead of the reference at this moment.
    private TimeSpan RealOffset => _time.UtcNow - RepoOwnerTestHarness.StartTime - TimeSpan.FromTicks(_time.GetTimestamp());

    // What the review found

    // The other way around: the source has read the clock when it moves, so the offset that it gives lacks the movement.
    [TestMethod]
    public async Task SmallMovement_AfterTheSourceReadsTheClock_IsAddedToTheOffset()
    {
        _time.UtcNow += _second * 0.9;

        var source = new ScriptedTimeSource
        {
            Script = _ =>
            {
                var offset = RealOffset;
                _time.UtcNow += _second * 0.5;
                return new(offset);
            },
        };

        (await LookAsync(source, _second)).IsValidated.ShouldBeFalse();
        Look(source, _second * 1.4).IsValidated.ShouldBeTrue();
    }

    [TestMethod]
    public async Task SmallMovement_BeforeTheSourceReadsTheClock_IsNotAddedToAnOffsetThatHasItAlready()
    {
        _time.UtcNow -= _second * 2.85;

        var source = new ScriptedTimeSource
        {
            Script = _ =>
            {
                _time.UtcNow += _second * 0.95;
                return new(RealOffset);
            },
        };

        var look = await LookAsync(source, _second);
        RealOffset.ShouldBe(_second * -1.9);
        look.IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Step_BetweenTheReadingAndTheCall_ThatIsUndoneBeforeTheAnswer_IsSeen()
    {
        _time.UtcNow -= TimeSpan.FromHours(1);

        // The pool takes its time to begin the call, and the clock is right for just as long as the source measures.
        _clock.OnceTimerIsMade = () => _time.UtcNow += TimeSpan.FromHours(1);
        bool isUndone = false;

        var source = new ScriptedTimeSource
        {
            Script = _ =>
            {
                var offset = RealOffset;

                if (!isUndone)
                    _time.UtcNow -= TimeSpan.FromHours(1);

                isUndone = true;
                return new(offset);
            },
        };

        var look = await LookAsync(source, _allowed);
        RealOffset.ShouldBe(TimeSpan.FromHours(-1));
        look.IsValidated.ShouldBeFalse();
    }

    // A pause right after the system clock is read hides a step forward, for whoever reads the monotonic clock only after it; and one right before it hides a step
    // back, for whoever reads that only before it.
    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    public async Task Step_IsNotHidden_ByAPauseBetweenTheTwoReadingsOfALook(int sign)
    {
        _clock.IsPauseAfterReading = sign > 0;
        var source = MeasuringSource();
        (await LookAsync(source, _second)).IsValidated.ShouldBeTrue();

        _time.UtcNow += _second * 3 * sign;
        _clock.OnceBetweenReadings = () => _time.Advance(_second * 3);
        Look(source, _second).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    public async Task Step_IsNotHidden_ByAPauseBetweenTheTwoReadingsOfAQuestion(int sign)
    {
        _clock.IsPauseAfterReading = sign > 0;
        var source = MeasuringSource();

        // In the reading that the question goes by, which is made right before the source is called: the look has made its own by then.
        _clock.OnceTimerIsMade = () => _clock.OnceBetweenReadings = () => _time.Advance(_second * 3);
        bool isSet = false;

        source.Script = _ =>
        {
            var offset = RealOffset;

            if (!isSet)
                _time.UtcNow -= _second * 3 * sign;

            isSet = true;
            return new(offset);
        };

        var look = await LookAsync(source, _second);
        RealOffset.ShouldBe(_second * -3 * sign);
        look.IsValidated.ShouldBeFalse();
        _time.Advance(TimeSpan.FromHours(19));
        Look(source, _second).IsValidated.ShouldBeFalse();
    }

    // The numbers of the reviewer of the time source, under the allowed offset of 5 minutes.
    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    public async Task Step_IsNotHidden_ByAPauseOfAsLong_UnderTheDefaultAllowedOffset(int sign)
    {
        _clock.IsPauseAfterReading = sign > 0;
        _time.UtcNow += TimeSpan.FromMinutes(3) * sign;
        var source = MeasuringSource();
        (await LookAsync(source, _allowed)).IsValidated.ShouldBeTrue();

        _time.UtcNow += TimeSpan.FromMinutes(4) * sign;
        _clock.OnceBetweenReadings = () => _time.Advance(TimeSpan.FromMinutes(4));
        var hidden = Look(source, _allowed);
        RealOffset.ShouldBe(TimeSpan.FromMinutes(7) * sign);
        Look(source, _allowed).IsValidated.ShouldBeFalse();
        hidden.IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Callback_OfTheToken_ThatThrows_LeavesNoUnobservedException()
    {
        string message = Guid.NewGuid().ToString();
        bool isSeen = false;

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.Flatten().InnerExceptions.Any(x => x.ToString().Contains(message)))
                Volatile.Write(ref isSeen, true);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            await TimeOutAsync(message);

            for (int i = 0; i < 50 && !Volatile.Read(ref isSeen); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20, TestContext.CancellationToken);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        isSeen.ShouldBeFalse();
    }

    // What holds, and what it costs

    // A run once a day under the author's rule that only a look renews an answer: every seal finds the answer of the day before just ended.
    [TestMethod]
    public async Task OneLookADay_IsNeverValidated_ThoughTheSourceAlwaysAnswers()
    {
        var source = MeasuringSource();
        var seen = new List<bool>();

        for (int day = 0; day < 10; day++)
        {
            seen.Add(Look(source, _allowed).IsValidated);
            await WaitUntilNothingIsAskedAsync();
            _time.Advance(TimeSpan.FromDays(1));
        }

        seen.ShouldAllBe(v => !v);

        // A look at the start of the run, whose answer is not used, is all that it takes.
        Look(source, _allowed);
        await WaitUntilNothingIsAskedAsync();
        _time.Advance(TimeSpan.FromMinutes(1));
        Look(source, _allowed).IsValidated.ShouldBeTrue();
    }

    // A look every 15 minutes for ten days, with a system clock that is kept right and a monotonic clock that is off by an ordinary amount.
    [TestMethod]
    [DataRow(5)]
    [DataRow(50)]
    public async Task OrdinaryDrift_HasAnswersRenewed_BeforeItEndsThem(int partsPerMillion)
    {
        var source = new ScriptedTimeSource();
        var interval = TimeSpan.FromMinutes(15);
        await LookAsync(source, _allowed);
        int refused = 0;

        for (int i = 0; i < 960; i++)
        {
            _time.Advance(interval);
            _time.UtcNow += interval * (partsPerMillion / 1e6);

            if (!Look(source, _allowed).IsValidated)
                refused++;

            await WaitUntilNothingIsAskedAsync();
        }

        TestContext.WriteLine($"{refused} of 960 looks were not validated, with {source.Calls} questions.");
        refused.ShouldBe(0);
    }

    // The clock is right or wrong by a number of hours that it never has twice, so that every step shows in it. The monotonic clock moves only by whole minutes, so
    // that the source can be asked again, and a look gives its reading with the time, which says by itself whether that was right.
    [TestMethod]
    public async Task ManyLooks_WhileTheClockIsSetAllTheTime_NeverValidateAWrongTime()
    {
        var start = _time.UtcNow;
        var source = new ScriptedTimeSource();
        bool isOver = false;
        int validated = 0;
        int wrong = 0;

        source.Script = async _ =>
        {
            var offset = RealOffset;
            await Task.Yield();
            return offset;
        };

        var looks = Enumerable.Range(0, 6).Select(n => Task.Run(async () =>
        {
            while (!Volatile.Read(ref isOver))
            {
                var time = n < 4 ? Look(source, _allowed) : await LookAsync(source, _allowed);

                if (time.IsValidated)
                {
                    Interlocked.Increment(ref validated);

                    if ((time.UtcNow - TimeSpan.FromTicks(time.Timestamp) - start.UtcDateTime).Duration() > _allowed)
                        Interlocked.Increment(ref wrong);
                }
            }
        })).ToList();

        await Task.Run(() =>
        {
            for (int hours = 1; hours <= 20_000; hours++)
            {
                if (hours % 50 is 0)
                    _time.Advance(SourceTimeValidation.RetryDelay);

                _time.UtcNow += TimeSpan.FromHours(hours % 2 is 0 ? hours : -hours);
                Thread.SpinWait(200);
                _time.UtcNow -= TimeSpan.FromHours(hours % 2 is 0 ? hours : -hours);
                Thread.SpinWait(hours % 50 is 0 ? 100_000 : 2_000);
            }
        });

        Volatile.Write(ref isOver, true);
        await Task.WhenAll(looks).WaitAsync(_timeout, TestContext.CancellationToken);

        TestContext.WriteLine($"{validated} looks were validated, with {source.Calls} questions.");
        wrong.ShouldBe(0);
        validated.ShouldBeGreaterThan(0);
    }

    // Random days of a clock that drifts, jumps and is set right, of answers that come late or not at all, and of looks. Whatever happens, a validated clock is off
    // by no more than what is allowed and the largest movement that is not a step, since a movement can be made and undone inside one call of the source.
    [TestMethod]
    public async Task RandomClocks_NeverValidateAClockThatIsFurtherOffThanAllowedAndASecond()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            var random = new Random(seed);
            var time = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
            var validation = new ReferenceTimeValidation(time, time.ManualTimers);
            var source = new ScriptedTimeSource();
            var allowed = _second * random.Next(1, 10);
            TaskCompletionSource<TimeSpan?>? held = null;
            TimeSpan? measured = null;
            int answered = 0;

            TimeSpan GetOffset() => time.UtcNow - RepoOwnerTestHarness.StartTime - TimeSpan.FromTicks(time.GetTimestamp());

            for (int i = 0; i < 300; i++)
            {
                switch (random.Next(7))
                {
                    case 0:
                        time.UtcNow += _second * ((random.NextDouble() * 40) - 20);
                        break;
                    case 1 or 2:
                        time.UtcNow += _second * (random.NextDouble() - 0.5);
                        break;
                    case 3:
                        time.UtcNow -= GetOffset();
                        break;
                    case 4:
                        time.Advance(random.Next(3) is 0 ? TimeSpan.FromHours(random.NextDouble() * 15) : _second * (random.NextDouble() * 12));
                        break;
                    case 5 when held is not null && measured is null:
                        measured = GetOffset();
                        break;
                    case 6 when measured is not null:
                        held!.SetResult(random.Next(8) is 0 ? null : measured);
                        (held, measured) = (null, null);
                        answered++;
                        await RepoOwnerTestHarness.WaitUntilAsync(() => time.ManualTimersSet is 0);
                        break;
                }

                if (held is null)
                {
                    int calls = source.Calls;
                    held = source.Hold();

                    if (!TryLook())
                        break;

                    // The question of a look is sent by a thread of the pool. A timer is there for as long as it is under way.
                    if (time.ManualTimersSet is 0)
                        held = null;
                    else
                        await RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls == calls + 1);
                }
                else
                {
                    TryLook();
                }
            }

            answered.ShouldBeGreaterThan(0);

            bool TryLook()
            {
                if (validation.Look(BackupTimeValidation.ReferenceSource, allowed, source).IsValidated)
                    GetOffset().Duration().ShouldBeLessThanOrEqualTo(allowed + SourceTimeValidation.MaxClockStep, $"seed {seed}");

                return true;
            }
        }
    }

    // Without a step a pause between the two readings changes nothing.
    [TestMethod]
    [DataRow(4)]
    [DataRow(8)]
    public async Task Pause_BetweenTheTwoReadings_WithoutAStep_ValidatesNothingThatIsOff(int minutesAhead)
    {
        _time.UtcNow += TimeSpan.FromMinutes(minutesAhead);
        var source = MeasuringSource();
        _clock.OnceBetweenReadings = () => _time.Advance(TimeSpan.FromMinutes(4));
        (await LookAsync(source, _allowed)).IsValidated.ShouldBe(minutesAhead is 4);

        _clock.OnceBetweenReadings = () => _time.Advance(TimeSpan.FromMinutes(4));

        // Nor does it cost a question: the reading is made again.
        Look(source, _allowed).IsValidated.ShouldBe(minutesAhead is 4);
        source.Calls.ShouldBe(1);
    }

    // An hour in which the source never helps, with a look of each repository every 15 minutes.
    [TestMethod]
    [DataRow("fails at once", 1, 4)]
    [DataRow("fails at once", 1000, 8)]
    [DataRow("times out", 1000, 8)]
    [DataRow("disagrees", 1000, 8)]
    public async Task Source_ThatFailsForAnHour_IsAskedLessAndLessOften_HoweverManyRepositoriesLook(string how, int repositories, int expected)
    {
        int returned = 0;
        var source = new ScriptedTimeSource { Offset = how is "disagrees" ? TimeSpan.FromHours(1) : null };

        if (how is "times out")
        {
            source.Script = async token =>
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Interlocked.Increment(ref returned);
                return null;
            };
        }

        var interval = TimeSpan.FromMinutes(15) / repositories;

        for (int i = 0; i < repositories * 4; i++)
        {
            int calls = source.Calls;
            bool isDue = _time.ManualTimersSet is 0;
            Look(source, _allowed).IsValidated.ShouldBeFalse();

            if (how is not "times out")
                await WaitUntilNothingIsAskedAsync();
            else if (isDue && _time.ManualTimersSet is 1)
                await RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls == calls + 1);

            _time.Advance(interval);

            // The call returns on the pool once its token is cancelled, and a moment later the validation knows of it.
            if (how is "times out" && _time.ManualTimersSet is 0 && Volatile.Read(ref returned) < source.Calls)
            {
                await RepoOwnerTestHarness.WaitUntilAsync(() => Volatile.Read(ref returned) == source.Calls);
                await Task.Delay(20, TestContext.CancellationToken);
            }
        }

        TestContext.WriteLine($"{source.Calls} questions in the hour for {repositories} repositories.");
        source.Calls.ShouldBe(expected);
    }

    [TestMethod]
    public async Task Callback_OfTheToken_ThatBlocks_HoldsUpNeitherTheTimerNorALook()
    {
        using var isOver = new ManualResetEventSlim();
        var source = new ScriptedTimeSource();
        source.Script = token =>
        {
            token.Register(() => isOver.Wait(_timeout));
            return new(new TaskCompletionSource<TimeSpan?>().Task);
        };

        try
        {
            var look = LookAsync(source, _allowed);
            await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
            await Task.Run(() => _time.Advance(SourceTimeValidation.QuestionLimit)).WaitAsync(_timeout / 2, TestContext.CancellationToken);
            (await look).IsValidated.ShouldBeFalse();
            await Task.Run(() => Look(source, _allowed)).WaitAsync(_timeout / 2, TestContext.CancellationToken);
        }
        finally
        {
            isOver.Set();
        }
    }

    [TestMethod]
    public async Task Keys_OfCollectedSources_GoWithTheNextOneThatIsAdded()
    {
        var key = AskWithKeyOfItsOwn();
        await WaitUntilNothingIsAskedAsync();

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Look(new ScriptedTimeSourceWithKey(new object()), _allowed);
            return !IsAlive(key);
        });
    }

    [TestMethod]
    public async Task Owners_OnTheSystemClock_ShareTheValidationOfTheProcess()
    {
        var source = new ScriptedTimeSource();
        var policy = new BackupPolicy(Month, "local");
        var options = new RepoOwnerOptions
        {
            RemovalRule = DeletedFileRemoval.Manual,
            Schedule = HousekeepingSchedule.Manual,
            BackupServices = new RecordingProvider().ToServices(source),
        };
        await using var first = new RepoOwner(new RepoOwnerTestHarness().BaseDirectory, TimeProvider.System, options);
        await using var second = new RepoOwner(new RepoOwnerTestHarness().BaseDirectory, TimeProvider.System, options);

        (await first.LookAtTimeAsync(policy.TimeValidation, policy.AllowedClockOffset, SourceTimeValidation.MaxAge, TestContext.CancellationToken)).IsValidated.ShouldBeTrue();
        second.LookAtTime(policy).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(1);
    }

    [TestMethod]
    public void Key_ThatThrows_MakesALookThrow_AndIsOnlyEverTheLibrarysOwn()
    {
        Should.Throw<InvalidOperationException>(() => Look(new ScriptedTimeSourceWithKey(new ThrowingKey()), _allowed));

        // Nothing stays locked.
        Look(new ScriptedTimeSource(), _allowed).IsValidated.ShouldBeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference AskWithKeyOfItsOwn()
    {
        object key = new();
        Look(new ScriptedTimeSourceWithKey(key), _allowed);

        return new(key);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference reference) => reference.Target is not null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task TimeOutAsync(string message)
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedTimeSource();
        source.Script = token =>
        {
            token.Register(() =>
            {
                called.SetResult();
                throw new InvalidOperationException(message);
            });
            return new(new TaskCompletionSource<TimeSpan?>().Task);
        };

        var look = LookAsync(source, _allowed);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        await Task.Delay(100, TestContext.CancellationToken);
        _time.Advance(SourceTimeValidation.QuestionLimit);
        (await look).IsValidated.ShouldBeFalse();
        await called.Task.WaitAsync(_timeout, TestContext.CancellationToken);
    }

    private ScriptedTimeSource MeasuringSource()
    {
        var source = new ScriptedTimeSource();
        source.Script = _ => new(RealOffset);
        return source;
    }

    private CheckedTime Look(ScriptedTimeSource source, TimeSpan allowed) => _validation.Look(BackupTimeValidation.ReferenceSource, allowed, source);

    private Task<CheckedTime> LookAsync(ScriptedTimeSource source, TimeSpan allowed)
    {
        return _validation.LookAsync(BackupTimeValidation.ReferenceSource, allowed, source, SourceTimeValidation.MaxAge, TestContext.CancellationToken).AsTask()
            .WaitAsync(_timeout, TestContext.CancellationToken);
    }

    private Task WaitUntilNothingIsAskedAsync() => RepoOwnerTestHarness.WaitUntilAsync(() => _time.ManualTimersSet is 0);

    private sealed class ThrowingKey
    {
        public override bool Equals(object? obj) => throw new InvalidOperationException("The key is broken.");

        public override int GetHashCode() => throw new InvalidOperationException("The key is broken.");
    }

    // The clock of the tests with manual timers, and places in which a test can move it: between the two readings that a look makes, and after them and before the
    // source is called, which is when the timer of the question is made.
    private sealed class HookedClock(ManualTimeProvider time) : TimeProvider
    {
        public Action? OnceBetweenReadings { get; set; }

        // Whether that place is after the system clock was read, or else right before it.
        public bool IsPauseAfterReading { get; set; } = true;

        public Action? OnceTimerIsMade { get; set; }

        public override long TimestampFrequency => time.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            var hook = OnceBetweenReadings;
            OnceBetweenReadings = null;

            if (!IsPauseAfterReading)
                hook?.Invoke();

            var now = time.GetUtcNow();

            if (IsPauseAfterReading)
                hook?.Invoke();

            return now;
        }

        public override long GetTimestamp() => time.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = time.ManualTimers.CreateTimer(callback, state, dueTime, period);
            var hook = OnceTimerIsMade;
            OnceTimerIsMade = null;
            hook?.Invoke();

            return timer;
        }
    }
}
