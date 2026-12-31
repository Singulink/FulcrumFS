using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The independent review of slice C5 (seals record a validated time). The clock of the harness is what the machine shows, and TrueTime is what the time is: a
// machine whose clocks both stop, as those of a virtual machine that is paused do, falls behind it. The source answers from the true time.
//
// THE TESTS THAT ARE NAMED Finding_ FAIL ON PURPOSE. Each states what should hold and does not.
[PrefixTestClass]
public sealed class RepoHousekeepingSealTimeReviewTests
{
    private const string PausedMachine = "Waits for the decision on a machine that was paused: an answer of the source from before the pause validates a seal after it.";

    private const BackupTimeValidation ReferenceSource = BackupTimeValidation.ReferenceSource;

    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly BackupPolicy _byReference = new(Month, "local");

    public required TestContext TestContext { get; set; }

    // FAILS ON PURPOSE. The machine is paused for three days, goes on with the clock it had, and seals before anything corrects that. The time is recorded as
    // validated, by the answer from before the pause, and is three days too early. The age of the answer at the pause makes no difference.
    [TestMethod]
    [DataRow(0)]
    [DataRow(50)]
    [DataRow(19 * 60)]
    [Ignore(PausedMachine)]
    public async Task Finding_Seal_AfterAPauseOfTheMachine_IsNotRecordedAsValidatedAndTooEarly(int answerAgeMinutes)
    {
        var (times, trueCut) = await SealAfterPauseAsync(TimeSpan.FromMinutes(answerAgeMinutes), 3 * _day);
        (times.ValidatedBy is null || times.ReadTo >= trueCut - _hour).ShouldBeTrue($"validated by {times.ValidatedBy}, {trueCut - times.ReadTo} too early");
    }

    // FAILS ON PURPOSE. What a restore makes of that run: the database is restored to a point a day before the run read its deletions, and the run is left out.
    [TestMethod]
    [Ignore(PausedMachine)]
    public async Task Finding_Restore_ToAPointBeforeTheRunReadItsDeletions_HasTheRunInItsSpan()
    {
        var (times, trueCut) = await SealAfterPauseAsync(TimeSpan.Zero, 3 * _day);
        var (chain, manifests) = ChainOf(times);
        var suggestion = RestoreSpanFinder.Find(chain, manifests, trueCut - _day, RestoreSpanFinder.DefaultMargin);

        suggestion.Span.ShouldNotBeNull().FirstRun.ShouldBe(1);
    }

    // FAILS ON PURPOSE. What a trim makes of it, which has the true time and is validated: the run has expired two days before its retention is over.
    [TestMethod]
    [Ignore(PausedMachine)]
    public async Task Finding_Trim_KeepsTheRunForItsRetention()
    {
        var (times, trueCut) = await SealAfterPauseAsync(TimeSpan.Zero, 3 * _day);
        var (chain, manifests) = ChainOf(times);

        var (bounds, _, _) = BackupTrimReviewModel.Decide(chain, manifests, trueCut + Month - (2 * _day), ReferenceSource);
        bounds.ShouldBeEmpty();
    }

    // PASSES, and shows that the limit of an hour that a trim gives does not see the pause either, if the answer is from the hour before it. A trim that finds a
    // clock that is behind expires less, but the record "sealed before" that it makes is too early by the pause as well.
    [TestMethod]
    public async Task Look_WithTheAgeLimitOfATrim_IsValidatedAfterAPauseAsWell()
    {
        var clock = new ClockModel();
        await using var h = await OpenAsync(clock);
        await WaitForAnswersAsync(h, clock.Source, 1);
        clock.Pause(3 * _day);

        var look = await h.Owner.LookAtTimeAsync(ReferenceSource, _byReference.AllowedClockOffset, _hour, TestContext.CancellationToken);
        (look.IsValidated, clock.TrueNow - look.UtcNow).ShouldBe((true, 3 * _day));

        var (chain, manifests) = ChainOf(new BackupRunTimes(look.UtcNow, look.UtcNow, look.UtcNow, null));
        var (_, end, _) = BackupTrimReviewModel.Decide(chain, manifests, look.UtcNow, look.ValidatedBy);
        end.NewSealedBefore.ShouldNotBeNull().Time.ShouldBe(look.UtcNow);
    }

    // PASSES. A pause that comes after the cut does no harm: what the run read is dated by the clock from before the pause.
    [TestMethod]
    public async Task Pause_BetweenTheCutAndTheSeal_LeavesTheTimeOfTheCutRight()
    {
        var clock = new ClockModel();
        await using var h = await OpenAsync(clock);
        await WaitForAnswersAsync(h, clock.Source, 1);
        DateTime trueCut = default;

        h.At(RepoHousekeepingStep.Cut, () =>
        {
            trueCut = clock.TrueNow;
            clock.Pause(3 * _day);
        });

        var times = await SealAsync(h);
        (times.ReadTo, times.ValidatedBy).ShouldBe((trueCut, ReferenceSource));
    }

    // PASSES. Whatever happens to the clocks but a pause, in any order, at any of the steps, with answers that arrive or do not: times that are validated are not
    // earlier than the truth by more than the allowed offset, are later only by what the machine slept, and the run comes after the one before it. Pauses
    // are among the events after the cut, where they do no harm to the time of the cut.
    [TestMethod]
    public async Task Clocks_ThatAreSetSleepAndAreValidatedInAnyOrder_NeverGiveAValidatedTimeThatIsTooEarly()
    {
        RepoHousekeepingStep[] steps =
        [
            RepoHousekeepingStep.CheckedAndFinished, RepoHousekeepingStep.StagedAwaited, RepoHousekeepingStep.JournalListed, RepoHousekeepingStep.Cut,
            RepoHousekeepingStep.InputRead, RepoHousekeepingStep.DeletionsCarriedOut, RepoHousekeepingStep.ChangeSetWriting,
        ];

        int validated = 0, validatedAfterEvents = 0, notValidated = 0;

        for (int seed = 0; seed < 12; seed++)
        {
            var random = new Random(seed);
            var clock = new ClockModel();
            await using var h = await OpenAsync(clock);
            await WaitForAnswersAsync(h, clock.Source, 1);

            for (int run = 0; run < 25; run++)
            {
                DateTime trueCut = default;
                var sleptSinceCut = TimeSpan.Zero;
                int events = 0;
                var log = new List<string>();

                // Hours pass between runs, so that answers age and end.
                clock.Advance(TimeSpan.FromMinutes(random.Next(1, 900)));

                foreach (var step in steps)
                {
                    h.At(step, () =>
                    {
                        if (step is RepoHousekeepingStep.Cut)
                            trueCut = clock.TrueNow;

                        for (int i = random.Next(3); i > 0; i--)
                        {
                            events++;
                            int kind = random.Next(10);
                            var size = TimeSpan.FromSeconds(random.Next(4) switch { 0 => random.Next(1, 5), 1 => random.Next(60, 400), _ => random.Next(3600, 90_000) });

                            if (kind < 3)
                                clock.Advance(size);
                            else if (kind < 6)
                                clock.Set(random.Next(3) is 0 ? -clock.Error : random.Next(2) is 0 ? size : -size);
                            else if (kind is 6)
                                clock.Sleep(size);
                            else if (kind is 7 && trueCut != default)
                                clock.Pause(size);
                            else if (kind > 7)
                                h.Owner.LookAtTime(_byReference);

                            if (kind is 6 or 7 && trueCut != default)
                                sleptSinceCut += size;

                            log.Add($"{step}: {kind} {size}, error {clock.Error}");

                            if (random.Next(2) is 0)
                                WaitUntilIdle(h);
                        }
                    });
                }

                var times = await SealAsync(h);
                WaitUntilIdle(h);

                // A pause is over once the clock was set right, so that the next run does not begin with one.
                clock.Set(-clock.Error);

                if (times.ValidatedBy is null)
                {
                    notValidated++;
                    continue;
                }

                validated++;
                validatedAfterEvents += events > 0 ? 1 : 0;
                string history = $"seed {seed}, run {run}: {string.Join("; ", log)}";
                var allowed = _byReference.AllowedClockOffset + SourceTimeValidation.MaxClockStep;

                times.ReadTo.ShouldBeGreaterThanOrEqualTo(trueCut - allowed, history);
                times.ReadTo.ShouldBeLessThanOrEqualTo(trueCut + allowed + sleptSinceCut + _second, history);
            }
        }

        TestContext.WriteLine($"validated {validated}, of which after events {validatedAfterEvents}; not validated {notValidated}");
        validatedAfterEvents.ShouldBeGreaterThan(20);
        notValidated.ShouldBeGreaterThan(20);
    }

    // PASSES, and shows the doubt of the author: a run a day that is quicker than the source is validated on no day.
    [TestMethod]
    public async Task RunOnceADay_ThatIsQuickerThanTheSource_IsValidatedOnNoDay()
    {
        var clock = new ClockModel();
        await using var h = await OpenAsync(clock);
        await WaitForAnswersAsync(h, clock.Source, 1);

        for (int day = 1; day <= 5; day++)
        {
            clock.Advance(_day);
            var answer = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
            clock.Source.Script = _ => new(answer.Task);

            try
            {
                (await SealAsync(h)).ValidatedBy.ShouldBeNull($"day {day}");
            }
            finally
            {
                answer.TrySetResult(TimeSpan.Zero);
            }

            await WaitForAnswersAsync(h, clock.Source, day + 1);
        }
    }

    // PASSES. What becomes of such a chain, by the decision of the trim: its runs do expire, by the record "sealed before", and are kept for up to about twice the
    // retention. No run expires before its retention is over.
    [TestMethod]
    public void Chain_WithoutAnyValidatedSeal_ExpiresWithinTwiceTheRetention()
    {
        var chain = ChainOf(TimesAt(0)).Chain;
        var manifests = new List<ManifestHeader>();
        long trimmed = 0, longest = 0, shortest = long.MaxValue;

        for (int day = 1; day <= 200; day++)
        {
            manifests.Add(BackupTrimReviewModel.Header(day, day, TimesAt(day).ReadTo, TimesAt(day).SealedAt, null));
            chain = chain with { AsOf = BackupTrimReviewModel.Reference(day) };
            var now = TimesAt(day).SealedAt.AddMinutes(1);
            var (bounds, end, _) = BackupTrimReviewModel.Decide(chain, manifests, now, ReferenceSource);

            if (end.NewSealedBefore is { } record)
                chain = chain with { SealedBefore = record };

            if (bounds.Count is 0)
                continue;

            for (long run = trimmed + 1; run <= bounds[^1].Run; run++)
                (longest, shortest) = (Math.Max(longest, day - run), Math.Min(shortest, day - run));

            trimmed = bounds[^1].Run;
            manifests.RemoveAll(m => m.LastRun <= trimmed);
            chain = chain with { TrimmedThrough = bounds[^1] };
        }

        TestContext.WriteLine($"kept for {shortest} to {longest} days with a retention of {Month.TotalDays}");
        shortest.ShouldBeGreaterThanOrEqualTo((long)Month.TotalDays);
        longest.ShouldBeLessThanOrEqualTo((2 * (long)Month.TotalDays) + 3);
        trimmed.ShouldBeGreaterThan(100);

        static BackupRunTimes TimesAt(int day)
        {
            var time = BackupTrimReviewModel.At(day * 86400L);
            return new(time, time, time, null);
        }
    }

    // PASSES. The looks of the runs under a policy that goes by the system clock ask no source, also where the instance has one, and those of an instance
    // without one only read the clock. A source whose clock disagrees is asked by the rule of the validation, however many runs there are.
    [TestMethod]
    public async Task Runs_AskTheSourceOnlyIfThePolicyGoesByIt_AndNoOftenerThanTheLimit()
    {
        var clock = new ClockModel();
        await using var h = await OpenAsync(clock, NewPolicy("local"));

        for (int i = 0; i < 5; i++)
            (await SealAsync(h)).ValidatedBy.ShouldBe(BackupTimeValidation.SystemClock);

        clock.Source.Calls.ShouldBe(0);

        var wrong = new ClockModel();
        await using var strict = await OpenAsync(wrong);
        await WaitForAnswersAsync(strict, wrong.Source, 1);
        wrong.Set(3 * _hour);

        // Twenty runs in 200 seconds, whose clock is set again before each.
        for (int i = 0; i < 20; i++)
        {
            wrong.Set(_hour);
            (await SealAsync(strict)).ValidatedBy.ShouldBeNull();
            WaitUntilIdle(strict);
            wrong.Advance(10 * _second);
        }

        wrong.Source.Calls.ShouldBeInRange(2, 9);
    }

    // The machine had an answer of the given age when it was paused, and the clock is not corrected before the seal. The times of the change set, and when the
    // run really made its cut.
    private async Task<(BackupRunTimes Times, DateTime TrueCut)> SealAfterPauseAsync(TimeSpan answerAge, TimeSpan pause)
    {
        var clock = new ClockModel();
        await using var h = await OpenAsync(clock);
        await WaitForAnswersAsync(h, clock.Source, 1);
        clock.Advance(answerAge);
        clock.Pause(pause);

        DateTime trueCut = default;
        h.At(RepoHousekeepingStep.Cut, () => trueCut = clock.TrueNow);
        var times = await SealAsync(h);

        return (times, trueCut);
    }

    // A chain whose only run has the given times.
    private static (BackupChainInfoFile Chain, List<ManifestHeader> Manifests) ChainOf(BackupRunTimes times)
    {
        var chain = BackupTrimReviewModel.NewChain(_byReference) with { FirstRestorableRun = 1, AsOf = BackupTrimReviewModel.Reference(1) };
        return (chain, [BackupTrimReviewModel.Header(1, 1, times.ReadTo, times.SealedAt, times.ValidatedBy)]);
    }

    private static async Task<RepoHousekeepingTestHarness> OpenAsync(ClockModel clock, BackupPolicy? policy = null)
    {
        await clock.Owners.CreateRepositoryAsync();
        clock.Owners.AttachPolicyOnDisk(policy ?? _byReference);
        var owner = clock.Owners.NewOwner(backupServices: new RecordingProvider().ToServices(clock.Source));
        await owner.OpenAsync(create: false);

        return RepoHousekeepingTestHarness.Over(clock.Owners, owner);
    }

    private async Task<BackupRunTimes> SealAsync(RepoHousekeepingTestHarness h)
    {
        await h.CommittedAsync(adds: 1);
        var result = await Task.Run(() => h.RunToCompletionAsync(RepoRunCutOff.None)).WaitAsync(_timeout, TestContext.CancellationToken);
        h.Run.StepHook = null;
        var header = new SealedChangeSets(h).LastHeader;
        header.Reference.ShouldBe(result.Sealed.ShouldNotBeNull());

        return header.Times;
    }

    private static Task WaitForAnswersAsync(RepoHousekeepingTestHarness h, ScriptedTimeSource source, int calls)
    {
        return RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls == calls && h.Time.ManualTimersSet is 0);
    }

    private static void WaitUntilIdle(RepoHousekeepingTestHarness h)
    {
        RepoOwnerTestHarness.WaitUntilAsync(() => h.Time.ManualTimersSet is 0).GetAwaiter().GetResult();
    }

    // The clocks of a machine, and how far its system clock is ahead of the true time.
    private sealed class ClockModel
    {
        public ClockModel()
        {
            Source = new ScriptedTimeSource { Script = _ => new(Error) };
        }

        public RepoOwnerTestHarness Owners { get; } = new();

        public ScriptedTimeSource Source { get; }

        public TimeSpan Error { get; private set; }

        public DateTime TrueNow => Owners.Time.UtcNow.UtcDateTime - Error;

        public void Advance(TimeSpan time) => Owners.Time.Advance(time);

        // The system clock alone is set.
        public void Set(TimeSpan by)
        {
            Owners.Time.UtcNow += by;
            Error += by;
        }

        // The machine sleeps, which its monotonic clock does not count, as on Linux.
        public void Sleep(TimeSpan time) => Owners.Time.UtcNow += time;

        // Both clocks stop.
        public void Pause(TimeSpan time) => Error -= time;
    }
}
