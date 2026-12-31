using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// What a seal records of the time (the plan's 9.2 and 10.5): whether the clock was validated, by which kind of clock, and of which moment, and that it waits for
// no reference time source and fails for none. ReferenceTimeValidationTests has when a clock is validated, and RepoHousekeepingSealTests the rest of a seal.
[PrefixTestClass]
public sealed class RepoHousekeepingSealTimeTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;
    private const BackupTimeValidation ReferenceSource = BackupTimeValidation.ReferenceSource;

    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly BackupPolicy _byReference = new(Month, "local");
    private static readonly BackupPolicy _bySystemClock = NewPolicy("local");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(ReferenceSource, "reference-source")]
    [DataRow(SystemClock, "system-clock")]
    public async Task Seal_RecordsWhatValidatedTheClock_AndTheThreeTimesFromThatLook(BackupTimeValidation validation, string word)
    {
        // The clock is off by what the policy allows, and is recorded as it is.
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(4) };
        await using var h = await OpenAsync(validation is ReferenceSource ? _byReference : _bySystemClock, source);
        await WaitForAnswersAsync(h, source, validation is ReferenceSource ? 1 : 0);
        var start = h.UtcNow;

        h.At(RepoHousekeepingStep.StagedAwaited, () => h.Time.Advance(5 * _second));
        h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => h.Time.Advance(7 * _second));
        var times = await SealAsync(h);

        times.ShouldBe(new BackupRunTimes(start, start + (5 * _second), start + (12 * _second), validation));
        File.ReadAllText(h.Layout.Backup.GetChangeSetFile(1).PathExport).ShouldContain($"\ntime-validated yes {word}\n");
    }

    // The clock of the test does not move, so no question runs out: a seal that waited for the source would not come back.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Source_ThatHangs_IsNotWaitedFor_AndTheSealIsRecordedAsNotValidated(bool isBlocking)
    {
        using var isOver = new ManualResetEventSlim();
        var source = new ScriptedTimeSource();
        var held = source.Hold();

        if (isBlocking)
        {
            source.Script = _ =>
            {
                isOver.Wait(CancellationToken.None);
                return new(TimeSpan.Zero);
            };
        }

        await using var h = await OpenAsync(_byReference, source);
        using var release = new Release(Answer);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);

        (await SealAsync(h)).ValidatedBy.ShouldBeNull();
        (source.Calls, h.Time.ManualTimersSet).ShouldBe((1, 1), "the question is still under way");
        File.ReadAllText(h.Layout.Backup.GetChangeSetFile(1).PathExport).ShouldContain("\ntime-validated no\n");

        // The question was asked for the seals that follow as well.
        Answer();
        await WaitForAnswersAsync(h, source, 1);
        (await SealAsync(h)).ValidatedBy.ShouldBe(ReferenceSource);

        void Answer()
        {
            isOver.Set();
            held.TrySetResult(TimeSpan.Zero);
        }
    }

    [TestMethod]
    public async Task Source_ThatFailed_IsNotAskedAgainByASealBeforeItsTime_AndFailsNone()
    {
        var source = new ScriptedTimeSource { Script = _ => throw new InvalidOperationException("No server can be reached.") };
        await using var h = await OpenAsync(_byReference, source);
        await WaitForAnswersAsync(h, source, 1);

        // It would answer from here on.
        source.Script = null;
        (await SealAsync(h)).ValidatedBy.ShouldBeNull();
        h.Time.Advance(SourceTimeValidation.RetryDelay - _second);
        (await SealAsync(h)).ValidatedBy.ShouldBeNull();
        (source.Calls, h.Time.ManualTimersSet).ShouldBe((1, 0));

        h.Time.Advance(_second);
        AwaitAnswersAt(h, RepoHousekeepingStep.CheckedAndFinished, source, 2);
        (await SealAsync(h)).ValidatedBy.ShouldBe(ReferenceSource);
    }

    [TestMethod]
    public async Task Instance_WithoutASource_SealsWithTimesThatAreNotValidated()
    {
        await using var h = await OpenAsync(_byReference, null);
        (await SealAsync(h)).ValidatedBy.ShouldBeNull();
    }

    [TestMethod]
    public async Task Clock_ThatIsFurtherOffThanThePolicyAllows_IsNotValidated()
    {
        var source = new ScriptedTimeSource { Offset = -(_byReference.AllowedClockOffset + _second) };
        await using var h = await OpenAsync(_byReference, source);
        await WaitForAnswersAsync(h, source, 1);
        (await SealAsync(h)).ValidatedBy.ShouldBeNull();
    }

    // Were the source asked by the seal alone, the answer of the day before would have ended each time, and the new one would come too late.
    [TestMethod]
    public async Task RunOnceADay_AsksWhenItStarts_SoThatTheAnswerIsThereByTheSeal()
    {
        var source = new ScriptedTimeSource();
        await using var h = await OpenAsync(_byReference, source);
        await WaitForAnswersAsync(h, source, 1);

        for (int day = 1; day <= 3; day++)
        {
            h.Time.Advance(_day);
            AwaitAnswersAt(h, RepoHousekeepingStep.CheckedAndFinished, source, day + 1);
            (await SealAsync(h)).ValidatedBy.ShouldBe(ReferenceSource, $"day {day}");
        }

        source.Calls.ShouldBe(4);
    }

    // The look at the start of the run finds a clock that is validated, and the one at the seal decides. None of the three times counts then, also not that of a
    // cut before the step.
    [TestMethod]
    [DataRow(nameof(RepoHousekeepingStep.StagedAwaited), 3)]
    [DataRow(nameof(RepoHousekeepingStep.Cut), -3)]
    [DataRow(nameof(RepoHousekeepingStep.Cut), 3)]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetWriting), -3)]
    [DataRow(nameof(RepoHousekeepingStep.ChangeSetWriting), 3)]
    public async Task Clock_ThatIsSteppedBeforeTheLookOfTheSeal_IsNotValidated(string step, int hours)
    {
        var source = new ScriptedTimeSource();
        await using var h = await OpenAsync(_byReference, source);
        await WaitForAnswersAsync(h, source, 1);
        var held = source.Hold();
        using var release = new Release(() => held.TrySetResult(TimeSpan.Zero));

        h.At(Enum.Parse<RepoHousekeepingStep>(step), () =>
        {
            h.Owner.LookAtTime(_byReference).IsValidated.ShouldBeTrue();
            h.Time.UtcNow += TimeSpan.FromHours(hours);
        });

        (await SealAsync(h)).ShouldBe(new BackupRunTimes(h.UtcNow, h.UtcNow, h.UtcNow, null));

        held.SetResult(TimeSpan.Zero);
        await WaitForAnswersAsync(h, source, 2);
        (await SealAsync(h)).ValidatedBy.ShouldBe(ReferenceSource);
    }

    // The clock was wrong at the cut, and is right and validated by the seal. The time of the cut is worked back from the one that was validated.
    [TestMethod]
    public async Task Clock_ThatIsSetRightDuringTheRun_AndValidatedAgain_GivesTheTimeOfTheCutAsWell()
    {
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromHours(-3) };
        await using var h = await OpenAsync(_byReference, source);
        await WaitForAnswersAsync(h, source, 1);

        h.At(RepoHousekeepingStep.Cut, () =>
        {
            h.Time.Advance(4 * _second);
            h.Time.UtcNow += TimeSpan.FromHours(3);
            source.Offset = TimeSpan.Zero;
            h.Owner.LookAtTime(_byReference).IsValidated.ShouldBeFalse();
        });

        AwaitAnswersAt(h, RepoHousekeepingStep.InputRead, source, 2);
        var times = await SealAsync(h);
        times.ShouldBe(new BackupRunTimes(h.UtcNow - (4 * _second), h.UtcNow - (4 * _second), h.UtcNow, ReferenceSource));
    }

    // The answer is due to be renewed, so the look of the seal starts a question after it has read the clocks, and the clock is set right then. A reading that the
    // seal took for itself after the look would be recorded as validated and be wrong by three hours.
    [TestMethod]
    [DataRow(-3)]
    [DataRow(3)]
    public async Task Clock_ThatIsSteppedRightAfterTheLook_ChangesNothingOfWhatWasValidated(int hours)
    {
        var time = new ManualTimeProvider(RepoOwnerTestHarness.StartTime);
        var timers = new ObservedTimers(time);
        var owners = new RepoOwnerTestHarness { Time = time, ReferenceTime = new ReferenceTimeValidation(time, timers) };
        var source = new ScriptedTimeSource();
        await using var h = await OpenAsync(_byReference, source, owners);
        await WaitForAnswersAsync(h, source, 1);
        DateTime validated = default;

        h.At(RepoHousekeepingStep.ChangeSetWriting, () =>
        {
            time.Advance(SourceTimeValidation.RenewalAge);
            validated = h.UtcNow;
            timers.Creating = () => time.UtcNow += TimeSpan.FromHours(hours);
        });

        var times = await SealAsync(h);
        h.UtcNow.ShouldBe(validated + TimeSpan.FromHours(hours));
        times.ShouldBe(new BackupRunTimes(validated - SourceTimeValidation.RenewalAge, validated - SourceTimeValidation.RenewalAge, validated, ReferenceSource));
    }

    // A change of the policy waits until the run has returned, so the policy of a seal is that of the whole run.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangeOfThePolicy_ThatIsAskedForDuringTheRun_IsMadeAfterTheSeal(bool toReference)
    {
        var (before, after) = toReference ? (_bySystemClock, _byReference) : (_byReference, _bySystemClock);
        var source = new ScriptedTimeSource();
        await using var h = await OpenAsync(before, source);
        await WaitForAnswersAsync(h, source, toReference ? 0 : 1);
        Task? change = null;

        h.At(RepoHousekeepingStep.Cut, () => change = Task.Run(
            () => h.Owner.SetBackupPolicyAsync(after, BackupPolicyChanges.None, TestContext.CancellationToken), TestContext.CancellationToken));

        h.At(RepoHousekeepingStep.ChangeSetCommitted, () => (h.Owner.BackupPolicy, change!.IsCompleted).ShouldBe((before, false)));

        (await SealAsync(h)).ValidatedBy.ShouldBe(before.TimeValidation);
        await change!.WaitAsync(_timeout, TestContext.CancellationToken);
        await WaitForAnswersAsync(h, source, 1);
        (await SealAsync(h)).ValidatedBy.ShouldBe(after.TimeValidation);
    }

    // Nothing of the library changes the policy inside a run. If something came to, the kind of clock and the allowed offset are still those of one policy, the one
    // that is in force at the seal.
    [TestMethod]
    [DataRow(SystemClock, 300, SystemClock)]
    [DataRow(ReferenceSource, 300, ReferenceSource)]
    [DataRow(ReferenceSource, 60, null)]
    public async Task Seal_GoesByThePolicyThatIsInForceThen(BackupTimeValidation validation, int allowedSeconds, BackupTimeValidation? expected)
    {
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(2) };
        await using var h = await OpenAsync(validation is SystemClock ? _byReference : _bySystemClock, source);
        var changed = new BackupPolicy(Month, "local") { TimeValidation = validation, AllowedClockOffset = TimeSpan.FromSeconds(allowedSeconds) };

        h.At(RepoHousekeepingStep.Cut, () =>
        {
            using (h.Owner.PolicyLock.TryEnterWriteGuardAsync(_timeout, CancellationToken.None).AsTask().GetAwaiter().GetResult())
                h.Owner.SetLoadedPolicy(new BackupPolicyFile(changed));
        });

        AwaitAnswersAt(h, RepoHousekeepingStep.InputRead, source, 1);
        (await SealAsync(h)).ValidatedBy.ShouldBe(expected);
    }

    // The first run of a process usually comes before the first answer, and what it records is not made up for later.
    [TestMethod]
    public async Task FirstRunOfAProcess_IsNotValidatedBeforeTheSourceHasAnswered_WhateverTheProcessBeforeKnew()
    {
        var before = new ScriptedTimeSource();
        await using var first = await OpenAsync(_byReference, before);
        await WaitForAnswersAsync(first, before, 1);
        (await SealAsync(first)).ValidatedBy.ShouldBe(ReferenceSource);
        await first.DisposeAsync();

        // A process has a source object of its own, for which nothing is known yet.
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        await using var h = RepoHousekeepingTestHarness.Over(first.Owners, await OpenOwnerAsync(first.Owners, source));
        using var release = new Release(() => held.TrySetResult(TimeSpan.Zero));
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        (await SealAsync(h)).ValidatedBy.ShouldBeNull();

        held.SetResult(TimeSpan.Zero);
        await WaitForAnswersAsync(h, source, 1);
        (await SealAsync(h)).ValidatedBy.ShouldBe(ReferenceSource);

        new SealedChangeSets(h).All.Select(c => c.Header.Times.ValidatedBy).ShouldBe([ReferenceSource, null, ReferenceSource]);
    }

    // The answer is the process's and not the session's.
    [TestMethod]
    public async Task FirstRunOfALaterSession_IsValidatedByTheAnswerThatTheProcessHas()
    {
        var source = new ScriptedTimeSource();
        await using var h = await OpenAsync(_byReference, source);
        await WaitForAnswersAsync(h, source, 1);
        await h.LoseAndRetakeLockAsync();
        (await SealAsync(h)).ValidatedBy.ShouldBe(ReferenceSource);

        await using var next = await h.RestartAsync();
        (await SealAsync(next)).ValidatedBy.ShouldBe(ReferenceSource);
        source.Calls.ShouldBe(1);
    }

    // From the seals through the applies to what reads the times. Run 1 is the base, and every run is a little over a day after the one before it. The source does
    // not answer at run 2, which matters only to a policy that goes by it: the run goes by run 3 then.
    [TestMethod]
    [DataRow(ReferenceSource)]
    [DataRow(SystemClock)]
    public async Task ChainOfTheRuns_IsTrimmedAndRestoredByTheTimesThatTheSealsRecorded(BackupTimeValidation validation)
    {
        var token = TestContext.CancellationToken;
        bool byReference = validation is ReferenceSource;
        var policy = byReference ? _byReference : _bySystemClock;
        var owners = new RepoOwnerTestHarness();
        var source = new ScriptedTimeSource();
        var target = new FakeBackupTarget(1);
        await using var repo = FileRepoTestHarness.NewRepo(
            owners, configure: o => o.UseBackupServices(BackupTargetProvider.Create((_, _) => new(target)), source));

        await repo.EnsureCreatedAsync(token);
        await repo.SetBackupPolicyAsync(policy, cancellationToken: token);
        var sealedAt = new DateTime[4];

        for (int run = 1; run <= 3; run++)
        {
            owners.Time.Advance(_day + _second);
            source.Offset = run is 2 ? null : TimeSpan.Zero;
            var look = await repo.Owner.LookAtTimeAsync(validation, policy.AllowedClockOffset, SourceTimeValidation.MaxAge, token);
            look.IsValidated.ShouldBe(run is not 2 || !byReference);

            await FileRepoTestHarness.CommitDeletionAsync(repo);
            sealedAt[run] = owners.Time.UtcNow.UtcDateTime;
            (await repo.RunHousekeepingAsync(token)).SealedRun.ShouldBe(run);
            (await repo.WaitForTargetsAsync(run, cancellationToken: token)).ShouldHaveSingleItem().AppliedThroughRun.ShouldBe(run);
        }

        var address = await target.ListChainsAsync(repo.Owner.RepositoryId, token).SingleAsync(token);
        var chain = await BackupApplyTestHarness.ReadChainAsync(target, address);
        var info = BackupApplyTestHarness.ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]);
        ManifestHeader[] manifests = [.. Enumerable.Range(1, 3).Select(run => BackupApplyTestHarness.ManifestOf(chain, run).Header)];

        manifests.Select(m => m.Times).ShouldBe(Enumerable.Range(1, 3).Select(
            run => new BackupRunTimes(sealedAt[run], sealedAt[run], sealedAt[run], run is 2 && byReference ? null : validation)));

        // The trim: an hour for the time of a run and the allowed offset for the current time, under a reference source alone.
        var margins = byReference ? TimeSpan.FromHours(1) + policy.AllowedClockOffset : TimeSpan.Zero;
        var tick = TimeSpan.FromTicks(1);

        ExpiredAt(sealedAt[1] + Month + margins - tick).ShouldBeNull();
        ExpiredAt(sealedAt[1] + Month + margins).ShouldBe(1);
        ExpiredAt(sealedAt[2] + Month + margins).ShouldBe(byReference ? 1 : 2);
        ExpiredAt(sealedAt[3] + Month + margins - tick).ShouldBe(byReference ? 1 : 2);
        ExpiredAt(sealedAt[3] + Month + margins).ShouldBe(3);

        // The restore: the span begins at the first run that is not known to have finished reading by the restore point.
        var margin = byReference ? TimeSpan.FromHours(1) : TimeSpan.Zero;

        SpanFor(sealedAt[1] + margin).Span.ShouldBe(new RestoreSpan(2, 3));
        SpanFor(sealedAt[2] + margin).Span.ShouldBe(new RestoreSpan(byReference ? 2 : 3, 3));
        SpanFor(sealedAt[3] + margin - tick).Span.ShouldBe(new RestoreSpan(byReference ? 2 : 3, 3));
        SpanFor(sealedAt[3] + margin).Span.ShouldBe(new RestoreSpan(4, 3));

        RestoreSteppedOverRuns[] steppedOver = byReference ? [new(2, 2, RestoreStepOverReason.NotValidated)] : [];
        SpanFor(sealedAt[2] + margin).SteppedOver.ShouldBe(steppedOver);

        RestoreSpanSuggestion SpanFor(DateTime restorePoint) => RestoreSpanFinder.Find(info, manifests, restorePoint, TimeSpan.Zero);

        long? ExpiredAt(DateTime now)
        {
            var decision = new BackupTrimDecision(info, now, validation, BackupTrimLimits.None);
            long? expired = null;

            foreach (var manifest in manifests)
                expired = decision.Add(manifest, null)?.Run ?? expired;

            return decision.Complete().Expired?.Run ?? expired;
        }
    }

    private static async Task<RepoHousekeepingTestHarness> OpenAsync(
        BackupPolicy policy, IReferenceTimeSource? source, RepoOwnerTestHarness? owners = null)
    {
        owners ??= new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();
        owners.AttachPolicyOnDisk(policy);

        return RepoHousekeepingTestHarness.Over(owners, await OpenOwnerAsync(owners, source));
    }

    private static async Task<RepoOwner> OpenOwnerAsync(RepoOwnerTestHarness owners, IReferenceTimeSource? source)
    {
        var owner = owners.NewOwner(backupServices: new RecordingProvider().ToServices(source));
        await owner.OpenAsync(create: false);

        return owner;
    }

    // Makes a run that has something to report, and returns the times of its change set. The run has a thread of its own, so that one which blocks is given up on.
    private async Task<BackupRunTimes> SealAsync(RepoHousekeepingTestHarness h)
    {
        await h.CommittedAsync(adds: 1);
        var result = await Task.Run(() => h.RunToCompletionAsync(RepoRunCutOff.None)).WaitAsync(_timeout, TestContext.CancellationToken);
        var header = new SealedChangeSets(h).LastHeader;
        header.Reference.ShouldBe(result.Sealed.ShouldNotBeNull());

        return header.Times;
    }

    // Until the source has been asked so many times and no question is under way.
    private static Task WaitForAnswersAsync(RepoHousekeepingTestHarness h, ScriptedTimeSource source, int calls)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls == calls && h.Time.ManualTimersSet is 0);
    }

    // The same inside the run, which is as if the step had taken as long as the source.
    private static void AwaitAnswersAt(RepoHousekeepingTestHarness h, RepoHousekeepingStep step, ScriptedTimeSource source, int calls)
    {
        h.At(step, () => WaitForAnswersAsync(h, source, calls).GetAwaiter().GetResult());
    }

    // Lets a source that is held go once a test is over, also one that fails, and before the owner is disposed: that waits for a run which waits for the source.
    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    // The manual timers of a clock, with something that is done once right before one is made.
    private sealed class ObservedTimers(ManualTimeProvider clock) : TimeProvider
    {
        private Action? _creating;

        public Action? Creating
        {
            set => _creating = value;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref _creating, null)?.Invoke();
            return clock.ManualTimers.CreateTimer(callback, state, dueTime, period);
        }
    }
}
