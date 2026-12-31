using System.Runtime.CompilerServices;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The validation of the system clock that the repositories of a process share (the plan's 10.5 and decision 77): when a source is asked, which answers count, and
// what a source that misbehaves costs. The clock and the time that a question takes move only when a test moves them.
[PrefixTestClass]
public sealed class ReferenceTimeValidationTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _allowed = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    private readonly ManualTimeProvider _time = new(RepoOwnerTestHarness.StartTime);
    private readonly ReferenceTimeValidation _validation;

    public ReferenceTimeValidationTests() => _validation = new ReferenceTimeValidation(_time, _time.ManualTimers);

    public required TestContext TestContext { get; set; }

    // The look that never waits

    [TestMethod]
    [DataRow("hangs")]
    [DataRow("blocks its thread")]
    [DataRow("throws")]
    [DataRow("throws later")]
    public async Task Look_AnswersFromWhatIsKnown_WhateverTheSourceDoes(string what)
    {
        using var isOver = new ManualResetEventSlim();
        var never = new TaskCompletionSource<TimeSpan?>();

        var source = new ScriptedTimeSource
        {
            Script = what switch
            {
                "hangs" => _ => new(never.Task),
                "blocks its thread" => _ =>
                {
                    isOver.Wait(_timeout, CancellationToken.None);
                    return new((TimeSpan?)null);
                },
                "throws" => _ => throw new InvalidOperationException("The source is broken."),
                _ => async _ =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("The source is broken.");
                },
            },
        };

        try
        {
            // On a thread of its own, so that a look that waited for the source would fail the test and not hang it.
            await Task.Run(() => Look(source).IsValidated.ShouldBeFalse()).WaitAsync(_timeout, TestContext.CancellationToken);
            await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
            await Task.Run(() => Look(source).IsValidated.ShouldBeFalse()).WaitAsync(_timeout, TestContext.CancellationToken);
        }
        finally
        {
            isOver.Set();
        }
    }

    [TestMethod]
    public async Task Look_WhileARenewalHangs_GoesByTheAnswerBefore()
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);
        source.Hold();

        _time.Advance(SourceTimeValidation.RenewalAge);
        Look(source).IsValidated.ShouldBeTrue();
        await WaitForCallsAsync(source, 2);
        Look(source).IsValidated.ShouldBeTrue();
        (await LookAsync(source)).IsValidated.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Look_GivesTheTimeOfTheSystemClockAsItIs()
    {
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(2) };
        await ValidateAsync(source);

        _time.Advance(TimeSpan.FromMinutes(1));
        Look(source).ShouldBe(new CheckedTime(_time.UtcNow.UtcDateTime, _time.GetTimestamp(), BackupTimeValidation.ReferenceSource));
        (await LookAsync(source)).ShouldBe(Look(source));
    }

    [TestMethod]
    public async Task Look_WithoutAReference_ValidatesOnlyUnderTheSystemClock_AndAsksNothing()
    {
        var source = new ScriptedTimeSource();

        _validation.Look(BackupTimeValidation.SystemClock, _allowed, source)
            .ShouldBe(new(_time.UtcNow.UtcDateTime, _time.GetTimestamp(), BackupTimeValidation.SystemClock));
        _validation.Look(BackupTimeValidation.ReferenceSource, _allowed, null).NotValidated.ShouldBe(new TimeNotValidated(TimeNotValidatedReason.NoSource));
        (await _validation.LookAsync(BackupTimeValidation.SystemClock, _allowed, source, TimeSpan.Zero, TestContext.CancellationToken))
            .ValidatedBy.ShouldBe(BackupTimeValidation.SystemClock);
        (await _validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, null, SourceTimeValidation.MaxAge, TestContext.CancellationToken))
            .IsValidated.ShouldBeFalse();

        (source.Calls, _time.ManualTimersSet).ShouldBe((0, 0));
    }

    // Sources that share a validation

    [TestMethod]
    public async Task ManyLooks_AtTheSameTime_AskOnce()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();

        var looks = Enumerable.Range(0, 50).Select(_ => Task.Run(() => LookAsync(source))).ToList();
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        held.SetResult(TimeSpan.Zero);

        (await Task.WhenAll(looks)).ShouldAllBe(t => t.IsValidated);
        source.Calls.ShouldBe(1);
    }

    [TestMethod]
    public async Task Sources_ShareAValidation_IfTheyAreEqual_AndOnlyThen()
    {
        var first = new ScriptedTimeSourceWithKey("a,b");
        var same = new ScriptedTimeSourceWithKey(string.Concat("a,", "b"));
        var other = new ScriptedTimeSourceWithKey("a,c");
        var plain = new ScriptedTimeSource();
        var otherPlain = new ScriptedTimeSource();

        await ValidateAsync(first);
        Look(same).IsValidated.ShouldBeTrue();

        foreach (var source in (ScriptedTimeSource[])[other, plain, otherPlain])
        {
            Look(source).IsValidated.ShouldBeFalse();
            await ValidateAsync(source);
        }

        new[] { first.Calls, same.Calls, other.Calls, plain.Calls, otherPlain.Calls }.ShouldBe([1, 0, 1, 1, 1]);
    }

    [TestMethod]
    public async Task Look_WithOtherAllowedOffsets_AnswersEachByItsOwn()
    {
        var source = new ScriptedTimeSource { Offset = -TimeSpan.FromSeconds(30) };
        await ValidateAsync(source);

        Look(source, TimeSpan.FromSeconds(30)).IsValidated.ShouldBeTrue();
        Look(source, TimeSpan.FromSeconds(30) - _tick).IsValidated.ShouldBeFalse();
        (await LookAsync(source, _second)).IsValidated.ShouldBeFalse();
        Look(source).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(1);
    }

    // Steps of the clock

    [TestMethod]
    [DataRow(3600)]
    [DataRow(-3600)]
    [DataRow(1.001)]
    [DataRow(-1.001)]
    public async Task Step_EndsTheValidationAtOnce_AndTheSourceIsAskedAgain(double seconds)
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);
        source.Hold();

        _time.Advance(TimeSpan.FromHours(1));
        _time.UtcNow += TimeSpan.FromSeconds(seconds);
        Look(source).IsValidated.ShouldBeFalse();
        await WaitForCallsAsync(source, 2);

        // Not brought back by a clock that is set to where it was.
        _time.UtcNow -= TimeSpan.FromSeconds(seconds);
        Look(source).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    public async Task Step_OfASecond_EndsNothing_ButCountsAsAnOffset(int seconds)
    {
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMilliseconds(500 * seconds) };
        await ValidateAsync(source);
        source.Hold();

        _time.UtcNow += TimeSpan.FromSeconds(seconds);
        Look(source).IsValidated.ShouldBeTrue();
        Look(source, TimeSpan.FromMilliseconds(1500)).IsValidated.ShouldBeTrue();
        Look(source, TimeSpan.FromMilliseconds(1500) - _tick).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task SmallSteps_AddUp()
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);
        source.Hold();

        _time.UtcNow += _second * 0.6;
        Look(source).IsValidated.ShouldBeTrue();
        _time.UtcNow += _second * 0.6;
        Look(source).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(3600)]
    [DataRow(-3600)]
    public async Task Answer_ThatWasAskedForBeforeAStep_DoesNotCountAfterIt(int seconds)
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        var look = LookAsync(source);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);

        // The look that waits asks again, since no question has failed.
        _time.UtcNow += TimeSpan.FromSeconds(seconds);
        var second = source.Hold();
        held.SetResult(TimeSpan.Zero);
        await WaitForCallsAsync(source, 2);
        Look(source).IsValidated.ShouldBeFalse();
        look.IsCompleted.ShouldBeFalse();

        second.SetResult(TimeSpan.Zero);
        (await look.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBe(Look(source));
        Look(source).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(2);
    }

    [TestMethod]
    public async Task Answer_ThatWasAskedForBeforeAStepThatALookHasSeen_DoesNotCount_ThoughTheClockWasSetBack()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        var look = LookAsync(source);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);

        _time.UtcNow += TimeSpan.FromHours(1);
        Look(source).IsValidated.ShouldBeFalse();
        _time.UtcNow -= TimeSpan.FromHours(1);

        source.Offset = null;
        source.Script = null;
        held.SetResult(TimeSpan.Zero);
        (await look.WaitAsync(_timeout, TestContext.CancellationToken)).IsValidated.ShouldBeFalse();
        source.Calls.ShouldBe(2);
    }

    [TestMethod]
    public async Task Answer_ThatComesWhileTheClockIsSetWrong_DoesNotCount_ThoughTheClockWasSetBack()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        Look(source).IsValidated.ShouldBeFalse();
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);

        _time.UtcNow += TimeSpan.FromHours(1);
        held.SetResult(TimeSpan.Zero);
        await WaitUntilNothingIsAskedAsync();
        source.Hold();

        _time.UtcNow -= TimeSpan.FromHours(1);
        Look(source).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task LookThatWaits_WhileTheClockIsSetAgainAndAgain_GivesUpAfterTheSecondQuestion()
    {
        var source = new ScriptedTimeSource();

        source.Script = _ =>
        {
            _time.UtcNow += TimeSpan.FromHours(1);
            return new(TimeSpan.Zero);
        };

        // There is no third call within a minute of the first, for this look or for any other.
        var time = await LookAsync(source);
        (time.NotValidated!.Reason, time.NotValidated.NextTryAt).ShouldBe((TimeNotValidatedReason.ClockStepped, time.UtcNow + SourceTimeValidation.RetryDelay));
        _time.Advance(SourceTimeValidation.RetryDelay - _tick);
        (await LookAsync(source)).IsValidated.ShouldBeFalse();
        Look(source);
        _time.ManualTimersSet.ShouldBe(0);
        source.Calls.ShouldBe(2);

        source.Script = null;
        _time.Advance(_tick);
        (await LookAsync(source)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(3);
    }

    // The same with calls that are a minute apart, where the third is made. It is for whoever looks next: this look does not wait for it.
    [TestMethod]
    public async Task LookThatWaits_WhileTheClockIsSetAgainAndAgain_WaitsForNoThirdQuestion()
    {
        // The time of a question does not run out when the test moves the clock.
        var validation = new ReferenceTimeValidation(_time, TimeProvider.System);
        var source = new ScriptedTimeSource();
        var third = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);

        source.Script = _ =>
        {
            if (source.Calls is 3)
                return new(third.Task);

            _time.Advance(SourceTimeValidation.RetryDelay);
            _time.UtcNow += TimeSpan.FromHours(1);
            return new(TimeSpan.Zero);
        };

        var look = await validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, source, SourceTimeValidation.MaxAge, TestContext.CancellationToken);
        look.NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.ClockStepped);
        await WaitForCallsAsync(source, 3);
        validation.Look(BackupTimeValidation.ReferenceSource, _allowed, source).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.ClockStepped);
        third.SetResult(null);
    }

    [TestMethod]
    [DataRow(4, true)]
    [DataRow(5, false)]
    public void Clocks_AreReadUpToFiveTimes_ToReadThemTogether(int pauses, bool isTogether)
    {
        var clock = new PausingClock(_time) { Pause = _second, PausesLeft = pauses };
        var reading = ClockReading.Read(clock);
        (reading.IsTogether, clock.PausesLeft).ShouldBe((isTogether, 0));
        reading.UtcNow.ShouldBe(RepoOwnerTestHarness.StartTime.UtcDateTime + TimeSpan.FromTicks(reading.Timestamp));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    public async Task Movement_OfHalfTheLimit_HasTheAnswerRenewed_WhileItCounts(int sign)
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);

        _time.UtcNow += (TimeSpan.FromMilliseconds(500) - _tick) * sign;
        Look(source).IsValidated.ShouldBeTrue();
        _time.ManualTimersSet.ShouldBe(0);

        _time.UtcNow += _tick * sign;
        Look(source).IsValidated.ShouldBeTrue();
        await WaitForCallsAsync(source, 2);
        await WaitUntilNothingIsAskedAsync();

        // The new answer goes by the clock as it was when it was asked for.
        source.Hold();
        _time.UtcNow += SourceTimeValidation.MaxClockStep * sign;
        Look(source).IsValidated.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Clocks_ThatCannotBeReadTogether_ValidateNothing()
    {
        var clock = new PausingClock(_time);
        var validation = new ReferenceTimeValidation(clock, _time.ManualTimers);
        var source = new ScriptedTimeSource();
        (await validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, source, SourceTimeValidation.MaxAge, TestContext.CancellationToken))
            .IsValidated.ShouldBeTrue();

        // The monotonic reading is the one from before the pause, so that no time that a caller works out from it is early.
        clock.Pause = ClockReading.MaxGap;
        long before = _time.GetTimestamp();
        validation.Look(BackupTimeValidation.ReferenceSource, _allowed, source)
            .ShouldBe(new(_time.UtcNow.UtcDateTime - clock.Pause, before, BackupTimeValidation.ReferenceSource));

        clock.Pause = ClockReading.MaxGap + _tick;
        validation.Look(BackupTimeValidation.ReferenceSource, _allowed, source).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.ClockStepped);
        validation.Look(BackupTimeValidation.SystemClock, _allowed, null).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.ClockStepped);
    }

    // What does not validate

    [TestMethod]
    [DataRow("null")]
    [DataRow("throws")]
    [DataRow("throws later")]
    [DataRow("cancels")]
    [DataRow("too far ahead")]
    [DataRow("too far behind")]
    public async Task Answer_ThatIsNone_OrFurtherThanAllowed_DoesNotValidate(string what)
    {
        var source = new ScriptedTimeSource
        {
            Offset = what switch
            {
                "too far ahead" => _allowed + _tick,
                "too far behind" => -_allowed - _tick,
                _ => null,
            },
            Script = what switch
            {
                "throws" => _ => throw new IOException("The network is away."),
                "throws later" => async _ =>
                {
                    await Task.Yield();
                    throw new IOException("The network is away.");
                },
                "cancels" => _ => new(Task.FromCanceled<TimeSpan?>(new CancellationToken(true))),
                _ => null,
            },
        };

        (await LookAsync(source)).IsValidated.ShouldBeFalse();
        Look(source).IsValidated.ShouldBeFalse();

        // Not asked again within a minute, by either look, and then it is.
        _time.Advance(SourceTimeValidation.RetryDelay - _tick);
        (await LookAsync(source)).IsValidated.ShouldBeFalse();
        source.Calls.ShouldBe(1);

        source.Offset = _allowed;
        source.Script = null;
        _time.Advance(_tick);
        (await LookAsync(source)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(2);
    }

    [TestMethod]
    [DataRow(long.MaxValue)]
    [DataRow(long.MinValue)]
    public async Task Answer_WithTheLargestOffsetThereIs_DoesNotValidate_HoweverTheClockMoves(long ticks)
    {
        var source = new ScriptedTimeSource { Offset = new TimeSpan(ticks) };
        (await LookAsync(source)).IsValidated.ShouldBeFalse();

        _time.UtcNow += _second * 0.5;
        Look(source).IsValidated.ShouldBeFalse();
        _time.UtcNow -= _second;
        Look(source).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Source_ThatDoesNotReturn_IsCalledOnce_UntilItHas()
    {
        var source = new ScriptedTimeSource();
        CancellationToken token = default;
        var held = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);

        source.Script = cancellationToken =>
        {
            token = cancellationToken;
            return new(held.Task);
        };

        var look = LookAsync(source);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);

        _time.Advance(SourceTimeValidation.QuestionLimit - _tick);
        (look.IsCompleted, token.IsCancellationRequested).ShouldBe((false, false));
        _time.Advance(_tick);
        (await look.WaitAsync(_timeout, TestContext.CancellationToken)).IsValidated.ShouldBeFalse();
        await RepoOwnerTestHarness.WaitUntilAsync(() => token.IsCancellationRequested);

        // However long it hangs, there is no other call, and nothing waits for this one.
        for (int i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromHours(7));
            Look(source).IsValidated.ShouldBeFalse();
            (await LookAsync(source)).IsValidated.ShouldBeFalse();
        }

        source.Calls.ShouldBe(1);

        held.SetResult(TimeSpan.Zero);
        await RepoOwnerTestHarness.WaitUntilAsync(() => Look(source) is { } && source.Calls is 2);
    }

    [TestMethod]
    public async Task Answer_ThatComesAfterTheTimeOfItsQuestion_IsDropped()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        var look = LookAsync(source);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        _time.Advance(SourceTimeValidation.QuestionLimit);
        await look.WaitAsync(_timeout, TestContext.CancellationToken);

        source.Hold();
        held.SetResult(TimeSpan.Zero);
        _time.Advance(SourceTimeValidation.RetryDelay);

        // Until its call has returned each look finds it under way, and then one asks again.
        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            Look(source).IsValidated.ShouldBeFalse();
            return source.Calls is 2;
        });
    }

    [TestMethod]
    public async Task Source_ThatTimedOut_IsNotAskedAgainWithinAMinuteOfThat()
    {
        var source = new ScriptedTimeSource();

        // It observes its token, as a source should.
        source.Script = async cancellationToken =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        };

        var look = LookAsync(source);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        _time.Advance(SourceTimeValidation.QuestionLimit);
        await look.WaitAsync(_timeout, TestContext.CancellationToken);

        source.Script = null;
        _time.Advance(SourceTimeValidation.RetryDelay - _tick);
        (await LookAsync(source)).IsValidated.ShouldBeFalse();
        source.Calls.ShouldBe(1);

        _time.Advance(_tick);

        await RepoOwnerTestHarness.WaitUntilAsync(() => Look(source).IsValidated);
        source.Calls.ShouldBe(2);
    }

    // The time between questions

    // The other tests go by the constants, whatever they are.
    [TestMethod]
    public void Times_AreThoseOfThePlan()
    {
        SourceTimeValidation.MaxAge.ShouldBe(TimeSpan.FromHours(24));
        SourceTimeValidation.RenewalAge.ShouldBe(TimeSpan.FromHours(20));
        SourceTimeValidation.QuestionLimit.ShouldBe(TimeSpan.FromSeconds(10));
        SourceTimeValidation.MaxClockStep.ShouldBe(_second);
        ClockReading.MaxGap.ShouldBe(TimeSpan.FromMilliseconds(10));
        Enumerable.Range(1, 7).Select(n => SourceTimeValidation.GetRetryDelay(n).TotalMinutes).ShouldBe([1, 2, 4, 8, 14, 14, 14]);
        Enumerable.Range(5, 100).ShouldAllBe(n => SourceTimeValidation.GetRetryDelay(n) == TimeSpan.FromMinutes(14));
    }

    [TestMethod]
    [DataRow("fails")]
    [DataRow("is not allowed")]
    public async Task Source_ThatDoesNotHelp_IsAskedAfterTwiceTheTimeEachTime_UpTo14Minutes(string what)
    {
        TimeSpan? bad = what is "fails" ? null : TimeSpan.FromHours(1);
        var source = new ScriptedTimeSource { Offset = bad };
        (await LookAsync(source)).IsValidated.ShouldBeFalse();

        foreach (int minutes in (int[])[1, 2, 4, 8, 14, 14])
            await ShouldBeAskedAfterAsync(minutes);

        // An answer that helps ends it, and it begins anew with the next question that does not.
        source.Offset = TimeSpan.Zero;
        await ShouldBeAskedAfterAsync(14);
        source.Offset = bad;
        await ShouldBeAskedAfterAsync((int)SourceTimeValidation.RenewalAge.TotalMinutes);
        await ShouldBeAskedAfterAsync(1);
        await ShouldBeAskedAfterAsync(2);

        // Asked at the time that a look says, and not a moment before.
        async Task ShouldBeAskedAfterAsync(int minutes)
        {
            int calls = source.Calls;
            _time.Advance(TimeSpan.FromMinutes(minutes) - _tick);

            if ((await LookAsync(source)).NotValidated is { } notValidated)
                notValidated.NextTryAt.ShouldBe(_time.UtcNow.UtcDateTime + _tick);

            _time.ManualTimersSet.ShouldBe(0);
            _time.Advance(_tick);
            Look(source);
            await WaitForCallsAsync(source, calls + 1);
            await WaitUntilNothingIsAskedAsync();
        }
    }

    [TestMethod]
    [DataRow("fails")]
    [DataRow("is not allowed")]
    public async Task Step_EndsTheTimeBetweenQuestionsThatGrew(string what)
    {
        var source = new ScriptedTimeSource { Offset = what is "fails" ? null : TimeSpan.FromHours(1) };

        for (int calls = 1; calls <= 5; calls++)
        {
            if (calls > 1)
                _time.Advance(SourceTimeValidation.GetRetryDelay(calls - 1));

            (await LookAsync(source)).IsValidated.ShouldBeFalse();
            source.Calls.ShouldBe(calls);
        }

        // A clock that was too far off may be right now, which is worth a question at once. A source that failed has its minute, and no more.
        source.Offset = TimeSpan.Zero;
        _time.Advance(SourceTimeValidation.RetryDelay - _tick);
        _time.UtcNow -= TimeSpan.FromHours(1);
        (await LookAsync(source)).IsValidated.ShouldBe(what is not "fails");
        _time.Advance(_tick);
        (await LookAsync(source)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(6);
    }

    // Whether each question in a row failed (F), was refused (R) or was answered but dropped for a step (D), and the minutes until the next one.
    [TestMethod]
    [DataRow("RRF", 4)]
    [DataRow("FFR", 4)]
    [DataRow("FFDF", 1)]
    [DataRow("RRDR", 1)]
    public async Task QuestionsThatDoNotHelp_AreCountedTogether_AndAnAnswerThatIsDroppedEndsTheCount(string questions, int minutes)
    {
        var source = new ScriptedTimeSource();

        for (int i = 0; i < questions.Length; i++)
        {
            char question = questions[i];

            source.Script = _ =>
            {
                if (question is 'D')
                    _time.UtcNow += TimeSpan.FromHours(1);

                return new(question is 'F' ? null : question is 'R' ? TimeSpan.FromHours(5) : TimeSpan.Zero);
            };

            Look(source).IsValidated.ShouldBeFalse();
            await WaitForCallsAsync(source, i + 1);
            await WaitUntilNothingIsAskedAsync();

            // The one after a step is asked at once.
            if (i < questions.Length - 1 && question is not 'D')
                _time.Advance(SourceTimeValidation.GetRetryDelay(i + 1));
        }

        Look(source).NotValidated!.NextTryAt.ShouldBe(_time.UtcNow.UtcDateTime + TimeSpan.FromMinutes(minutes));
    }

    // Why a time is not validated

    [TestMethod]
    public async Task Look_SaysWhyTheTimeIsNotValidated()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        var first = _time.UtcNow.UtcDateTime;
        Look(source).NotValidated.ShouldBe(new TimeNotValidated(TimeNotValidatedReason.NoAnswerYet));
        await WaitForCallsAsync(source, 1);
        _time.Advance(_second);

        // An answer that is further off than one caller allows, and says nothing to another.
        held.SetResult(TimeSpan.FromMinutes(2));
        await WaitUntilNothingIsAskedAsync();
        Look(source).NotValidated.ShouldBeNull();
        var expected = new TimeNotValidated(TimeNotValidatedReason.OffsetNotAllowed) { LastOffset = TimeSpan.FromMinutes(2), LastOffsetAskedAt = first };
        Look(source, _second).NotValidated.ShouldBe(expected with { NextTryAt = first + SourceTimeValidation.RetryDelay });

        // A step, and then a source that throws. What it measured last is still known.
        held = source.Hold();
        _time.UtcNow += TimeSpan.FromHours(1);
        Look(source).NotValidated.ShouldBe(expected with { Reason = TimeNotValidatedReason.ClockStepped });
        await WaitForCallsAsync(source, 2);
        var failure = new IOException("The network is away.");
        held.SetException(failure);
        await WaitUntilNothingIsAskedAsync();
        expected = expected with { Reason = TimeNotValidatedReason.Failed, LastException = failure };
        Look(source).NotValidated.ShouldBe(expected with { NextTryAt = _time.UtcNow.UtcDateTime + SourceTimeValidation.RetryDelay });

        // A question that runs out of time, whose call has not returned, and then has.
        held = source.Hold();
        _time.Advance(SourceTimeValidation.RetryDelay);
        Look(source).NotValidated.ShouldBe(expected);
        await WaitForCallsAsync(source, 3);
        _time.Advance(SourceTimeValidation.QuestionLimit);
        expected = expected with { Reason = TimeNotValidatedReason.CallNotReturned, LastException = null };
        Look(source).NotValidated.ShouldBe(expected);
        held.SetResult(TimeSpan.Zero);
        await RepoOwnerTestHarness.WaitUntilAsync(() => Look(source).NotValidated!.Reason is not TimeNotValidatedReason.CallNotReturned);
        expected = expected with { Reason = TimeNotValidatedReason.TimedOut, NextTryAt = _time.UtcNow.UtcDateTime + SourceTimeValidation.GetRetryDelay(2) };
        Look(source).NotValidated.ShouldBe(expected);
    }

    // The age of an answer

    [TestMethod]
    public async Task Answer_IsRenewedAfter20Hours_AndHoldsFor24()
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);
        source.Offset = null;

        _time.Advance(SourceTimeValidation.RenewalAge - _tick);
        Look(source).IsValidated.ShouldBeTrue();
        _time.ManualTimersSet.ShouldBe(0);

        // From here it is asked, once a minute at most, and the answer before holds while it says nothing.
        _time.Advance(_tick);
        Look(source).IsValidated.ShouldBeTrue();
        await WaitForCallsAsync(source, 2);
        await WaitUntilNothingIsAskedAsync();

        _time.Advance(TimeSpan.FromHours(4) - _tick);
        Look(source).IsValidated.ShouldBeTrue();
        await WaitForCallsAsync(source, 3);
        await WaitUntilNothingIsAskedAsync();

        _time.Advance(_tick);
        Look(source).IsValidated.ShouldBeFalse();
        (await LookAsync(source)).IsValidated.ShouldBeFalse();
        source.Calls.ShouldBe(3);
    }

    [TestMethod]
    public async Task Renewal_ThatIsAnswered_HoldsForADayOfItsOwn_CountedFromWhenItWasAskedFor()
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);
        _time.Advance(SourceTimeValidation.RenewalAge);

        var held = source.Hold();
        Look(source).IsValidated.ShouldBeTrue();
        await WaitForCallsAsync(source, 2);
        _time.Advance(TimeSpan.FromSeconds(5));
        held.SetResult(TimeSpan.Zero);
        await WaitUntilNothingIsAskedAsync();
        source.Hold();

        _time.Advance(SourceTimeValidation.MaxAge - TimeSpan.FromSeconds(5) - _tick);
        Look(source).IsValidated.ShouldBeTrue();
        _time.Advance(_tick);
        Look(source).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task LookThatWaits_WithAnAnswerThatIsTooOldForIt_AsksAndWaits()
    {
        var hour = TimeSpan.FromHours(1);
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);

        _time.Advance(hour);
        (await LookAsync(source, greatestAge: hour)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(1);

        // The clock turns out to be wrong, though it has not moved against the monotonic clock. The look that never waits goes by the answer that it has.
        _time.Advance(_tick);
        var held = source.Hold();
        var look = LookAsync(source, greatestAge: hour);
        await WaitForCallsAsync(source, 2);
        Look(source).IsValidated.ShouldBeTrue();
        look.IsCompleted.ShouldBeFalse();
        held.SetResult(-_allowed - _second);
        (await look).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.OffsetNotAllowed);
        Look(source).IsValidated.ShouldBeFalse();
    }

    [TestMethod]
    public async Task LookThatWaits_WithAnAnswerThatIsTooOldForIt_IsNotValidated_IfTheSourceFails()
    {
        var source = new ScriptedTimeSource();
        await ValidateAsync(source);

        // An answer of a minute is new enough for anyone.
        _time.Advance(SourceTimeValidation.RetryDelay);
        (await LookAsync(source, greatestAge: TimeSpan.Zero)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(1);

        source.Offset = null;
        _time.Advance(_tick);
        (await LookAsync(source, greatestAge: TimeSpan.Zero)).NotValidated!.Reason.ShouldBe(TimeNotValidatedReason.Failed);
        (await LookAsync(source, greatestAge: TimeSpan.Zero)).IsValidated.ShouldBeFalse();
        Look(source).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(2);
    }

    // The look that waits

    [TestMethod]
    public async Task LookThatWaits_WhoseCallerGoesOnAndBlocks_HoldsUpNoOtherLook()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        using var goesOn = new ManualResetEventSlim();
        using var isOver = new ManualResetEventSlim();
        var caller = WaitAndBlockAsync();
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);

        try
        {
            held.SetResult(TimeSpan.Zero);
            (await Task.Run(() => goesOn.Wait(_timeout, CancellationToken.None))).ShouldBeTrue();
            await Task.Run(() => Look(source)).WaitAsync(_timeout / 2, TestContext.CancellationToken);
        }
        finally
        {
            isOver.Set();
            await caller;
        }

        // Without a context of its own, as the callers in the library are, so that it goes on wherever the wait is ended.
        async Task WaitAndBlockAsync()
        {
            await _validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, source, SourceTimeValidation.MaxAge, CancellationToken.None)
                .ConfigureAwait(false);
            goesOn.Set();
            isOver.Wait(_timeout, CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task LookThatWaits_AndIsCancelled_LeavesTheQuestionAlone()
    {
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        using var cancellation = new CancellationTokenSource();

        var cancelled = _validation.LookAsync(BackupTimeValidation.ReferenceSource, _allowed, source, SourceTimeValidation.MaxAge, cancellation.Token).AsTask();
        var other = LookAsync(source);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);

        held.SetResult(TimeSpan.Zero);
        (await other.WaitAsync(_timeout, TestContext.CancellationToken)).IsValidated.ShouldBeTrue();
        source.Calls.ShouldBe(1);
    }

    // The source as code of the host

    [TestMethod]
    public async Task Source_WhoseQuestionIsOverBeforeThePoolGetsToIt_IsNotCalled()
    {
        // The question runs out of time where its timer is made, before its call is given to the pool.
        var validation = new ReferenceTimeValidation(_time, new RunOutClock(_time));
        var source = new ScriptedTimeSource();
        validation.Look(BackupTimeValidation.ReferenceSource, _allowed, source).IsValidated.ShouldBeFalse();

        await RepoOwnerTestHarness.WaitUntilAsync(
            () => validation.Look(BackupTimeValidation.ReferenceSource, _allowed, source).NotValidated!.Reason is TimeNotValidatedReason.TimedOut);
        source.Calls.ShouldBe(0);
    }

    [TestMethod]
    public async Task Look_FromInsideTheSource_DoesNotWaitForItself()
    {
        var source = new ScriptedTimeSourceWithKey("a");
        var equal = new ScriptedTimeSourceWithKey("a");
        var other = new ScriptedTimeSource();
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? after = null;

        source.Script = async _ =>
        {
            after = IsInsideLaterAsync();
            (_validation.IsInsideQuestion(source), _validation.IsInsideQuestion(equal), _validation.IsInsideQuestion(other)).ShouldBe((true, true, false));
            (await LookAsync(source)).IsValidated.ShouldBeFalse();

            return TimeSpan.Zero;
        };

        (await LookAsync(source)).IsValidated.ShouldBeTrue();
        _validation.IsInsideQuestion(source).ShouldBeFalse();

        // What the call has started and what goes on after it is no longer inside it.
        goOn.SetResult();
        (await after!.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBeFalse();

        async Task<bool> IsInsideLaterAsync()
        {
            await goOn.Task;
            return _validation.IsInsideQuestion(source);
        }
    }

    [TestMethod]
    public async Task Source_IsCalledInNoFlowOfExecutionOfTheLook()
    {
        var ambient = new AsyncLocal<string?> { Value = "of the look" };
        string? seen = "not asked";
        var source = new ScriptedTimeSource();

        source.Script = _ =>
        {
            seen = ambient.Value;
            return new(TimeSpan.Zero);
        };

        await ValidateAsync(source);
        seen.ShouldBeNull();
    }

    // Collects until the source is gone, and does not go by the timing of one collection: what a thread of the pool still has on its stack goes with its next work.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Source_ThatNobodyHolds_IsCollected(bool hasKey)
    {
        var source = await AskSourceOfItsOwnAsync(hasKey);

        await RepoOwnerTestHarness.WaitUntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !IsAlive(source);
        });

        // Another one with the same key starts from nothing.
        var next = new ScriptedTimeSourceWithKey("key");
        Look(next).IsValidated.ShouldBeFalse();
        (await LookAsync(next)).IsValidated.ShouldBeTrue();
    }

    // A clock on which some time passes after each reading of the system clock.
    private sealed class PausingClock(ManualTimeProvider time) : TimeProvider
    {
        public TimeSpan Pause { get; set; }

        public int PausesLeft { get; set; } = int.MaxValue;

        public override long TimestampFrequency => time.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            var now = time.GetUtcNow();

            if (PausesLeft > 0)
            {
                PausesLeft--;
                time.Advance(Pause);
            }

            return now;
        }

        public override long GetTimestamp() => time.GetTimestamp();
    }

    // Timers that fire where they are made.
    private sealed class RunOutClock(ManualTimeProvider time) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            return time.ManualTimers.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<ScriptedTimeSource> reference) => reference.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference<ScriptedTimeSource>> AskSourceOfItsOwnAsync(bool hasKey)
    {
        var source = hasKey ? new ScriptedTimeSourceWithKey("key") : new ScriptedTimeSource();
        await ValidateAsync(source);

        return new(source);
    }

    private CheckedTime Look(ScriptedTimeSource source, TimeSpan? allowed = null)
    {
        return _validation.Look(BackupTimeValidation.ReferenceSource, allowed ?? _allowed, source);
    }

    private Task<CheckedTime> LookAsync(ScriptedTimeSource source, TimeSpan? allowed = null, TimeSpan? greatestAge = null)
    {
        var age = greatestAge ?? SourceTimeValidation.MaxAge;
        return _validation.LookAsync(BackupTimeValidation.ReferenceSource, allowed ?? _allowed, source, age, TestContext.CancellationToken).AsTask()
            .WaitAsync(_timeout, TestContext.CancellationToken);
    }

    // Has the source asked, which has to answer with an offset that is allowed.
    private async Task ValidateAsync(ScriptedTimeSource source) => (await LookAsync(source)).IsValidated.ShouldBeTrue();

    private static Task WaitForCallsAsync(ScriptedTimeSource source, int calls) => RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls == calls);

    // A question has a timer for as long as it is not over.
    private Task WaitUntilNothingIsAskedAsync() => RepoOwnerTestHarness.WaitUntilAsync(() => _time.ManualTimersSet is 0);
}
