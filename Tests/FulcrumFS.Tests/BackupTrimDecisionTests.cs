using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// What a trim removes and records. A run finishes reading at the hour that is its number and seals a minute later unless a test says otherwise. The retention
// is 10 days, and the allowed offset 5 minutes. A time that a reference source validated can be wrong by an hour, and the current time by the 5 minutes.
[PrefixTestClass]
public sealed class BackupTrimDecisionTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;
    private const BackupTimeValidation ReferenceSource = BackupTimeValidation.ReferenceSource;

    private const double Retention = 240;

    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    [TestMethod]
    [DataRow(ReferenceSource, ReferenceSource, ReferenceSource, 66)]
    [DataRow(SystemClock, SystemClock, SystemClock, 1)]
    [DataRow(SystemClock, ReferenceSource, SystemClock, 61)]
    [DataRow(SystemClock, SystemClock, ReferenceSource, 6)]
    [DataRow(SystemClock, ReferenceSource, ReferenceSource, 66)]
    public void Run_ExpiresWhenItsSealIsAsOldAsTheRetention_AndTheMargins(
        BackupTimeValidation validation, BackupTimeValidation runs, BackupTimeValidation current, int minutes)
    {
        var chain = NewChain(3, validation);
        ManifestHeader[] manifests = [Header(1, 1, Times(1, runs)), Header(2, 2, Times(2, runs)), Header(3, 3, Times(3.5, runs))];
        var due = Hour(2 + Retention).AddMinutes(minutes);

        GetExpired(due).ShouldBe(new BackupRunBound(2, Hour(2)));
        GetExpired(due.AddTicks(-1)).ShouldBe(new BackupRunBound(1, Hour(1)));
        GetExpired(Hour(200)).ShouldBeNull();
        GetExpired(Hour(1000)).ShouldBe(new BackupRunBound(3, Hour(3.5)));

        BackupRunBound? GetExpired(DateTime now) => Trim(chain, manifests, now, validatedBy: current).Expired;
    }

    // The offset that is allowed now has been another when the runs were sealed. Only the margin of the current time goes by it.
    [TestMethod]
    [DataRow(1)]
    [DataRow(3600)]
    public void AllowedOffset_IsAddedOnce_ForTheCurrentTime(int seconds)
    {
        var chain = NewChain(1).WithPolicyValues(
            new BackupPolicy(TimeSpan.FromHours(Retention), "local") { AllowedClockOffset = TimeSpan.FromSeconds(seconds) });

        var due = Times(1).SealedAt.AddHours(Retention + 1).AddSeconds(seconds);
        Trim(chain, [Header(1)], due).Expired!.Value.Run.ShouldBe(1);
        Trim(chain, [Header(1)], due.AddTicks(-1)).Expired.ShouldBeNull();
    }

    // Under the system clock, whose times have no margin. Run 2 does not count and is less than its hour older than the retention. Run 3 is old enough, and
    // does not let run 2 expire before its time.
    [TestMethod]
    public void RunThatDoesNotCount_HoldsWhatComesAfterIt_AsLongAsItsOwnTimeIsNotOldEnough()
    {
        ManifestHeader[] manifests = [Header(1, 1, Times(1, SystemClock)), Header(2, 2, Times(1, ReferenceSource)), Header(3, 3, Times(1.1, SystemClock))];
        var chain = NewChain(3, SystemClock);
        var due = Times(1).SealedAt.AddHours(Retention + 1);

        Trim(chain, manifests, due.AddTicks(-1)).Expired!.Value.Run.ShouldBe(1);
        Trim(chain, manifests, due).Expired!.Value.Run.ShouldBe(3);
    }

    [TestMethod]
    [DataRow(ReferenceSource, null, false)]
    [DataRow(ReferenceSource, SystemClock, false)]
    [DataRow(ReferenceSource, ReferenceSource, true)]
    [DataRow(SystemClock, null, false)]
    [DataRow(SystemClock, SystemClock, true)]
    [DataRow(SystemClock, ReferenceSource, true)]
    public void CurrentTime_ThatIsNotValidatedAsTheChainAsks_ExpiresAndRecordsNothing(
        BackupTimeValidation validation, BackupTimeValidation? validatedBy, bool expected)
    {
        var chain = NewChain(2, validation) with { Closing = new BackupChainClosing(2, null) };
        var decision = new BackupTrimDecision(chain, Hour(1000), validatedBy, BackupTrimLimits.None);

        decision.IsTimeValidated.ShouldBe(expected);
        decision.IsDecided.ShouldBe(!expected);
        (decision.Add(Header(1), null) is not null).ShouldBe(expected);
        decision.Add(Header(2, 2, Times(2, null)), null).ShouldBeNull();

        var end = decision.Complete();
        (end != new BackupTrimEnd()).ShouldBe(expected);

        chain = chain with { Closing = new BackupChainClosing(2, Hour(3)) };
        new BackupTrimDecision(chain, Hour(1000), validatedBy, BackupTrimLimits.None).Complete().IsChainExpired.ShouldBe(expected);
    }

    [TestMethod]
    public void RunWithoutAValidatedTime_GoesByTheNextThatCounts_AndNeverExpiresWithoutOne()
    {
        var chain = NewChain(4);
        ManifestHeader[] manifests = [Header(1), Unvalidated(2), Unvalidated(3), Header(50)];
        chain = chain with { AsOf = Reference(50) };

        Trim(chain, manifests, Hour(49.9 + Retention)).Expired.ShouldBe(new BackupRunBound(1, Hour(1)));
        Trim(chain, manifests, Hour(51.5 + Retention)).Expired.ShouldBe(new BackupRunBound(50, Hour(50)));

        // The manifests that waited for a later one get its time, also where that one cannot be trimmed itself.
        var decision = NewDecision(chain with { AsOf = Reference(3) }, Hour(1000));
        decision.Add(manifests[0], null).ShouldBe(new BackupRunBound(1, Hour(1)));
        decision.Add(manifests[1], null).ShouldBeNull();
        decision.Add(manifests[2], null).ShouldBeNull();
        decision.IsDecided.ShouldBeFalse();
        decision.Add(manifests[3], null).ShouldBe(new BackupRunBound(3, Hour(50)));
        decision.IsDecided.ShouldBeTrue();

        Trim(chain, manifests[..3], Last).Expired.ShouldBe(new BackupRunBound(1, Hour(1)));
    }

    [TestMethod]
    public void TimeEarlierThanOneBeforeIt_DoesNotCount()
    {
        // Run 3 says that it finished reading before the seal of run 2, which can be wrong too. Both go by what counts after them.
        ManifestHeader[] manifests = [Header(1), Header(2, 2, Times(100)), Header(3), Header(200)];
        var chain = NewChain(200);

        Trim(chain, manifests, Hour(99 + Retention)).Expired!.Value.Run.ShouldBe(1);
        Trim(chain, manifests, Hour(102 + Retention)).Expired.ShouldBe(new BackupRunBound(2, Hour(100)));
        Trim(chain, manifests, Hour(202 + Retention)).Expired.ShouldBe(new BackupRunBound(200, Hour(200)));

        // The time of the runs that were trimmed is one before it as well.
        chain = chain with { TrimmedThrough = new BackupRunBound(2, Hour(100)) };
        Trim(chain, manifests, Hour(199 + Retention)).Expired.ShouldBeNull();
    }

    [TestMethod]
    public void TimeValidatedByTheSystemClock_AfterAChangeToAReferenceSource_CountsForARestoreAndNotForATrim()
    {
        ManifestHeader[] manifests = [Header(1, 1, Times(1, SystemClock)), Header(2, 2, Times(500, SystemClock)), Header(100)];
        var chain = NewChain(100);

        // One that is far ahead does not keep the later times from counting either.
        Trim(chain, manifests, Hour(99 + Retention)).Expired.ShouldBeNull();
        Trim(chain, manifests, Hour(102 + Retention)).Expired.ShouldBe(new BackupRunBound(100, Hour(100)));

        Trim(NewChain(100, SystemClock), manifests, Hour(99 + Retention)).Expired.ShouldBe(new BackupRunBound(1, Hour(1)));
        RestoreSpanFinder.Find(chain, manifests, Hour(50), TimeSpan.Zero).Span.ShouldBe(new RestoreSpan(2, 100));

        // An idle repository whose newest run is from before the change gets the record, and expires by it.
        var end = Trim(chain with { AsOf = Reference(1) }, manifests[..1], Hour(1000));
        end.Expired.ShouldBeNull();
        end.NewSealedBefore.ShouldBe(new BackupRunBound(1, Hour(1000)));
    }

    [TestMethod]
    public void ManifestAfterTheRunThatTheChainIsAsOf_IsNeverTrimmed()
    {
        Trim(NewChain(2), [Header(1), Header(2), Header(3)], Last).Expired!.Value.Run.ShouldBe(2);

        // Not in a merged one that covers the run either.
        Trim(NewChain(3), [Header(1), Header(2, 4)], Last).Expired!.Value.Run.ShouldBe(1);

        // It is named from the moment at which it would have expired.
        Trim(NewChain(2), [Header(1), Header(2), Header(50)], Hour(49 + Retention)).UnfinishedRun.ShouldBeNull();
        Trim(NewChain(2), [Header(1), Header(2), Header(50)], Hour(51.5 + Retention)).UnfinishedRun.ShouldBe(50);
        Trim(NewChain(2), [Header(1), Header(2), Header(3), Header(4)], Last).UnfinishedRun.ShouldBe(3);
        Trim(NewChain(2), [Header(1), Header(2), Unvalidated(3)], Last).UnfinishedRun.ShouldBeNull();

        // By the record as well. And not where something else keeps it: a later time, or a damaged manifest before it.
        var recorded = NewChain(2) with { SealedBefore = new BackupRunBound(3, Hour(50)) };
        Trim(recorded, [Header(1), Header(2), Unvalidated(3)], Hour(49 + Retention)).UnfinishedRun.ShouldBeNull();
        Trim(recorded, [Header(1), Header(2), Unvalidated(3)], Hour(51.5 + Retention)).UnfinishedRun.ShouldBe(3);
        Trim(NewChain(2), [Header(1), Header(2, 2, Times(50)), Header(3)], Hour(20 + Retention)).UnfinishedRun.ShouldBeNull();
        var damaged = NewDecision(NewChain(2), Last);
        damaged.AddDamaged(2);
        damaged.Add(Header(3), null);
        damaged.Complete().UnfinishedRun.ShouldBeNull();

        // Nor where a service has received it later.
        var received = NewDecision(NewChain(2), Hour(1000));
        received.Add(Header(2), null);
        received.Add(Header(3), Hour(999));
        received.Complete().UnfinishedRun.ShouldBeNull();

        // Before the base has completed there is no such run.
        var chain = NewChain(1) with { AsOf = null, FirstRestorableRun = null };
        Trim(chain, [Header(1), Unvalidated(2)], Last).ShouldBe(new BackupTrimEnd());

        // It can have a record all the same, after an interruption between its manifest and chain.info. That holds for its runs later on.
        chain = chain with { SealedBefore = new BackupRunBound(1, Hour(2)) };
        Trim(chain, [Unvalidated(1)], Hour(1000)).ShouldBe(new BackupTrimEnd());
        Trim(chain with { AsOf = Reference(1), FirstRestorableRun = 2 }, [Unvalidated(1)], Hour(1000)).Expired.ShouldBe(new BackupRunBound(1, Hour(2)));
    }

    [TestMethod]
    public void DamagedManifest_EndsTheTrimBeforeIt()
    {
        var decision = NewDecision(NewChain(4), Hour(1000));

        decision.Add(Header(1), null)!.Value.Run.ShouldBe(1);
        decision.Add(Unvalidated(2), null).ShouldBeNull();
        decision.AddDamaged(3).ShouldBeNull();
        decision.IsDecided.ShouldBeFalse();
        decision.Add(Header(4), null).ShouldBe(new BackupRunBound(2, Hour(4)));
        decision.IsDecided.ShouldBeTrue();
        decision.Complete().Expired.ShouldBeNull();

        // One that an interrupted trim left is no obstacle: it was trimmed.
        decision = NewDecision(NewChain(4) with { TrimmedThrough = new BackupRunBound(3, Hour(3)) }, Hour(1000));
        decision.AddDamaged(3).ShouldBeNull();
        decision.Add(Header(4), null)!.Value.Run.ShouldBe(4);

        // A closed chain is not removed either, since nothing says how old the run is, unless an interrupted trim left the manifest.
        var closed = NewChain(4) with { Closing = new BackupChainClosing(4, Hour(5)) };
        GetEnd(closed).IsChainExpired.ShouldBeFalse();
        GetEnd(closed with { TrimmedThrough = new BackupRunBound(3, Hour(3)) }).IsChainExpired.ShouldBeTrue();

        // Where the record gives those before it their time.
        decision = NewDecision(NewChain(4) with { SealedBefore = new BackupRunBound(2, Hour(5)) }, Hour(1000));
        decision.Add(Unvalidated(2), null).ShouldBeNull();
        decision.AddDamaged(3).ShouldBe(new BackupRunBound(2, Hour(5)));

        static BackupTrimEnd GetEnd(BackupChainInfoFile chain)
        {
            var closedDecision = NewDecision(chain, Hour(1000));
            closedDecision.AddDamaged(3);
            closedDecision.Add(Header(4), null);
            return closedDecision.Complete();
        }
    }

    [TestMethod]
    public void Record_IsWrittenOnlyWhereTheNewestRunHasNoEffectiveTime()
    {
        var chain = NewChain(3);
        var now = Hour(20).AddMilliseconds(1);
        var record = new BackupRunBound(3, Hour(20) + _second);

        Trim(chain, [Header(1), Header(2), Unvalidated(3)], now).NewSealedBefore.ShouldBe(record);
        Trim(chain, [Header(1), Header(2), Header(3, 3, Times(1.5))], now).NewSealedBefore.ShouldBe(record);

        // The newest manifest is one ahead of chain.info, or is missing.
        Trim(chain with { AsOf = Reference(2) }, [Header(1), Header(2), Unvalidated(3)], now).NewSealedBefore.ShouldBe(record);
        Trim(chain, [Header(1), Header(2)], now).NewSealedBefore.ShouldBe(record);

        Trim(chain, [Header(1), Unvalidated(2), Header(3)], now).NewSealedBefore.ShouldBeNull();
        Trim(chain with { TrimmedThrough = new BackupRunBound(3, Hour(3)) }, [], now).NewSealedBefore.ShouldBeNull();
        Trim(chain with { SealedBefore = new BackupRunBound(3, Hour(4)) }, [Unvalidated(3)], now).NewSealedBefore.ShouldBeNull();

        // A time before one that counts would not count.
        var end = Trim(chain, [Header(1), Header(2, 2, Times(30)), Unvalidated(3)], now);
        end.NewSealedBefore.ShouldBeNull();
        end.IsTimeBeforeNewestRun.ShouldBeTrue();
        Trim(chain, [Header(1), Header(2), Unvalidated(3)], now).IsTimeBeforeNewestRun.ShouldBeFalse();

        // The times of chain.info are such times too.
        foreach (int second in (int[])[0, 1])
        {
            var time = Hour(20) + (second * _second);
            var trimmed = chain with { TrimmedThrough = new BackupRunBound(2, time) };
            var recorded = chain with { SealedBefore = new BackupRunBound(3, time) };
            Trim(trimmed, [], Hour(20)).IsTimeBeforeNewestRun.ShouldBe(second is 1);
            Trim(recorded, [Unvalidated(3)], Hour(20)).IsTimeBeforeNewestRun.ShouldBe(second is 1);
        }
    }

    [TestMethod]
    public void Record_IsKeptUntilTheRunThatItNamesWasTrimmed()
    {
        ManifestHeader[] manifests = [Unvalidated(1), Unvalidated(2), Unvalidated(3)];
        var chain = NewChain(3) with { SealedBefore = new BackupRunBound(2, Hour(2.5)) };

        Trim(chain, manifests, Hour(200)).ShouldBe(new BackupTrimEnd());

        var end = Trim(chain, manifests, Hour(4 + Retention));
        end.Expired.ShouldBe(new BackupRunBound(2, Hour(2.5)));
        end.NewSealedBefore.ShouldBe(new BackupRunBound(3, Hour(4 + Retention)));

        // One that does not count helps nobody, and neither does one that has no manifest left that it is about.
        Trim(chain, [Header(1, 1, Times(5)), Unvalidated(2), Unvalidated(3)], Hour(200)).NewSealedBefore.ShouldBe(new BackupRunBound(3, Hour(200)));
        Trim(chain, manifests[2..], Hour(200)).NewSealedBefore.ShouldBe(new BackupRunBound(3, Hour(200)));

        // The record of the newest runs gives them their time when the last manifest was added.
        chain = chain with { SealedBefore = new BackupRunBound(3, Hour(4)) };
        Trim(chain, manifests, Hour(6 + Retention)).ShouldBe(new BackupTrimEnd { Expired = new BackupRunBound(3, Hour(4)) });
    }

    // After a change of the time validation the run that the record names can have a time that counts itself.
    [TestMethod]
    public void Record_OfARunWithATimeOfItsOwn_SaysNothing()
    {
        ManifestHeader[] manifests = [Header(1), Header(2), Header(4)];
        var chain = NewChain(4) with { SealedBefore = new BackupRunBound(2, Hour(5)) };

        Trim(chain, manifests, Hour(5.2 + Retention)).Expired.ShouldBe(new BackupRunBound(4, Hour(4)));
        RestoreSpanFinder.Find(chain, manifests, Hour(5), TimeSpan.Zero).Span.ShouldBe(new RestoreSpan(5, 4));

        // It does not stand in the way of a new one either.
        Trim(chain with { AsOf = Reference(6) }, [.. manifests, Unvalidated(6)], Hour(20)).NewSealedBefore.ShouldBe(new BackupRunBound(6, Hour(20)));
    }

    [TestMethod]
    public void ManifestsThatAnInterruptedTrimLeft_ChangeNothing()
    {
        var chain = NewChain(5) with { TrimmedThrough = new BackupRunBound(3, Hour(3)) };
        var decision = NewDecision(chain, Hour(1000));

        decision.TrimmedThroughRun.ShouldBe(3);
        decision.Add(Header(2, 2, Times(999)), null).ShouldBeNull();
        decision.Add(Header(3), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)).ShouldBeNull();
        decision.Add(Header(4), null).ShouldBe(new BackupRunBound(4, Hour(4)));
        decision.Add(Header(5), null).ShouldBe(new BackupRunBound(5, Hour(5)));
    }

    [TestMethod]
    public void ClosedChain_AgesOutByTheTimeOfItsClose()
    {
        var chain = NewChain(2);
        ManifestHeader[] manifests = [Header(1), Header(2)];
        Trim(chain, manifests, Last).IsChainExpired.ShouldBeFalse();

        chain = chain with { Closing = new BackupChainClosing(2, Hour(20)) };
        var due = Hour(20 + Retention).AddMinutes(65);
        Trim(chain, manifests, due).IsChainExpired.ShouldBeTrue();
        Trim(chain, manifests, due.AddTicks(-1)).IsChainExpired.ShouldBeFalse();
        Trim(chain, manifests, due).NewCloseTime.ShouldBeNull();

        // Without a time it gets one first, also if its base never completed, and counts from then on.
        foreach (var open in (BackupChainInfoFile[])[chain, chain with { AsOf = null, FirstRestorableRun = null }])
        {
            var end = Trim(open with { Closing = new BackupChainClosing(null, null) }, [], Hour(5000));
            (end.IsChainExpired, end.NewCloseTime).ShouldBe((false, Hour(5000)));

            Trim(open with { Closing = new BackupChainClosing(null, end.NewCloseTime) }, [], Hour(5001 + Retention)).IsChainExpired.ShouldBeFalse();
            Trim(open with { Closing = new BackupChainClosing(null, end.NewCloseTime) }, [], Hour(5002 + Retention)).IsChainExpired.ShouldBeTrue();
        }

        // A close that says that it came before a run counts as that run does.
        Trim(chain, [Header(1), Header(2, 2, Times(100))], Hour(99 + Retention)).IsChainExpired.ShouldBeFalse();
        Trim(chain, [Header(1), Header(2, 2, Times(100))], Hour(99 + Retention)).TimeThatKeepsChain.ShouldBe(Times(100).SealedAt);
        Trim(chain, [Header(1), Header(2, 2, Times(100))], Hour(102 + Retention)).IsChainExpired.ShouldBeTrue();

        // A run without a time does not hold it up, and neither does the record that was written for it after the close. That says how late the run can have
        // been sealed, and not that it was.
        Trim(chain, [Header(1), Unvalidated(2)], due).IsChainExpired.ShouldBeTrue();
        Trim(chain with { SealedBefore = new BackupRunBound(2, Hour(200)) }, [Header(1), Unvalidated(2)], due).IsChainExpired.ShouldBeTrue();
    }

    [TestMethod]
    public void RemovalThatHasBegun_GoesOnWhateverTheTime()
    {
        var chain = NewChain(2) with { Closing = new BackupChainClosing(2, Hour(20)), IsBeingDeleted = true };
        var decision = new BackupTrimDecision(chain, Hour(1), null, BackupTrimLimits.None);

        decision.IsDecided.ShouldBeTrue();
        decision.Complete().ShouldBe(new BackupTrimEnd { IsChainExpired = true });
        Trim(chain, [Header(1), Unvalidated(2)], Last).ShouldBe(new BackupTrimEnd { IsChainExpired = true });
    }

    [TestMethod]
    public void LongestRetention_AndTheLimitsOfTime_OverflowNothing()
    {
        var first = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        var lastSecond = BackupTime.RoundDown(Last);

        foreach (var validation in (BackupTimeValidation[])[SystemClock, ReferenceSource])
        {
            ManifestHeader[] manifests =
            [
                Header(1, 1, new BackupRunTimes(first, first, first, validation)),
                Header(BackupText.MaxRun, BackupText.MaxRun, new BackupRunTimes(lastSecond, lastSecond, lastSecond, validation)),
            ];

            foreach (var retention in (TimeSpan[])[TimeSpan.MaxValue, Last - first + TimeSpan.FromTicks(1)])
            {
                var chain = NewChain(BackupText.MaxRun, validation, retention) with { Closing = new BackupChainClosing(1, first) };

                foreach (var now in (DateTime[])[first, Hour(0), lastSecond, Last])
                    Trim(chain, manifests, now).ShouldBe(new BackupTrimEnd { IsTimeBeforeNewestRun = now < lastSecond });
            }

            // The longest retention with which something can expire, to the tick.
            var margin = validation is SystemClock ? TimeSpan.Zero : TimeSpan.FromMinutes(65);
            var longest = NewChain(BackupText.MaxRun, validation, Last - first - margin);
            Trim(longest, manifests, Last).Expired.ShouldBe(new BackupRunBound(1, first));
            Trim(longest, manifests, Last.AddTicks(-1)).Expired.ShouldBeNull();

            // What the last second has no room for is not recorded.
            var open = NewChain(1, validation) with { Closing = new BackupChainClosing(1, null) };
            Trim(open, [Unvalidated(1)], Last).ShouldBe(new BackupTrimEnd());
            Trim(open, [Unvalidated(1)], lastSecond).ShouldBe(
                new BackupTrimEnd { NewSealedBefore = new BackupRunBound(1, lastSecond), NewCloseTime = lastSecond });
        }
    }

    [TestMethod]
    public void LimitsOfAService_DelayAndDoNoMore()
    {
        ManifestHeader[] manifests = [Header(1), Header(2), Header(3)];
        var chain = NewChain(3) with { Closing = new BackupChainClosing(3, Hour(4)) };
        var now = Hour(6 + Retention);

        // The longer retention.
        Trim(chain, manifests, now, new() { MinimumRetention = TimeSpan.FromDays(1) }).Expired!.Value.Run.ShouldBe(3);
        Trim(chain, manifests, now, new() { MinimumRetention = TimeSpan.FromHours(Retention + 2) }).Expired!.Value.Run.ShouldBe(2);
        Trim(chain, manifests, now, new() { MinimumRetention = TimeSpan.MaxValue }).ShouldBe(new BackupTrimEnd());

        // The time at which the close was received.
        Trim(chain, manifests, now).IsChainExpired.ShouldBeTrue();
        Trim(chain, manifests, now, new() { LowestCloseTime = Hour(1) }).IsChainExpired.ShouldBeTrue();
        Trim(chain, manifests, now, new() { LowestCloseTime = Hour(5) }).IsChainExpired.ShouldBeFalse();

        // That of a run holds those after it as well, whatever is given for them, and the whole chain.
        var decision = NewDecision(chain, now);
        decision.Add(manifests[0], Hour(3))!.Value.Run.ShouldBe(1);
        decision.Add(manifests[1], Hour(5)).ShouldBeNull();
        decision.IsDecided.ShouldBeTrue();
        decision.Add(manifests[2], Hour(1)).ShouldBeNull();
        decision.Complete().IsChainExpired.ShouldBeFalse();

        // And those before it that waited for a time are not held.
        decision = NewDecision(chain, now);
        decision.Add(Unvalidated(1), null).ShouldBeNull();
        decision.Add(manifests[1], Hour(5)).ShouldBe(new BackupRunBound(1, Hour(2)));

        // The run that the service has trimmed through: the chain can say that more was trimmed, and then the age decides.
        chain = NewChain(3) with { TrimmedThrough = new BackupRunBound(2, Hour(2)) };
        NewDecision(chain, now).TrimmedThroughRun.ShouldBe(2);
        NewDecision(chain, now, new() { TrimmedThroughRun = 3 }).TrimmedThroughRun.ShouldBe(2);
        NewDecision(NewChain(3), now, new() { TrimmedThroughRun = 3 }).TrimmedThroughRun.ShouldBe(0);
        NewDecision(chain, now, new() { TrimmedThroughRun = 0 }).TrimmedThroughRun.ShouldBe(0);
        Trim(chain, manifests, Hour(100), new() { TrimmedThroughRun = 0 }).Expired.ShouldBeNull();
    }

    // The chain says that it is trimmed through run 1, and the service has not. So the record of run 1 counts for it, and keeps run 2, which finished reading
    // before that, from counting. Run 2 was sealed long after that, and still holds the chain.
    [TestMethod]
    public void RunThatNoLongerCountsUnderLimits_KeepsAClosedChain()
    {
        var chain = NewChain(2, SystemClock) with
        {
            TrimmedThrough = new BackupRunBound(1, Hour(1)),
            SealedBefore = new BackupRunBound(1, Hour(3)),
            Closing = new BackupChainClosing(2, Hour(3)),
        };

        ManifestHeader[] manifests = [Unvalidated(1), Header(2, 2, new BackupRunTimes(Hour(2), Hour(2), Hour(9), SystemClock))];

        foreach (var limits in (BackupTrimLimits[])[BackupTrimLimits.None, new() { TrimmedThroughRun = 0 }])
        {
            Trim(chain, manifests, Hour(8 + Retention), limits).IsChainExpired.ShouldBeFalse();
            Trim(chain, manifests, Hour(8 + Retention), limits).TimeThatKeepsChain.ShouldBe(Hour(9));
            Trim(chain, manifests, Hour(10 + Retention), limits).IsChainExpired.ShouldBeTrue();
        }
    }

    [TestMethod]
    public void Arguments_AreChecked()
    {
        var local = DateTime.SpecifyKind(Hour(1), DateTimeKind.Local);
        var decision = NewDecision(NewChain(5), Hour(1));

        Should.Throw<ArgumentException>(() => NewDecision(NewChain(5), local));
        Should.Throw<ArgumentException>(() => decision.Add(Header(1), local));
        decision.Add(Header(2), null);
        Should.Throw<ArgumentException>(() => decision.Add(Header(2), null));
        Should.Throw<ArgumentException>(() => decision.AddDamaged(1));

        Should.Throw<ArgumentException>(() => new BackupTrimLimits { LowestCloseTime = local });
        Should.Throw<ArgumentException>(() => new BackupTrimLimits { TrimmedThroughRun = -1 });
        Should.Throw<ArgumentException>(() => new BackupTrimLimits { MinimumRetention = TimeSpan.FromTicks(-1) });
    }

    private static DateTime Last => DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

    private static ManifestHeader Unvalidated(long run) => Header(run, run, Times(3, null));

    private static BackupChainInfoFile NewChain(long asOf, BackupTimeValidation validation = ReferenceSource, TimeSpan? retention = null)
    {
        return Chain(asOf).WithPolicyValues(new BackupPolicy(retention ?? TimeSpan.FromHours(Retention), "local") { TimeValidation = validation });
    }

    private static BackupTrimDecision NewDecision(
        BackupChainInfoFile chain, DateTime now, BackupTrimLimits? limits = null, BackupTimeValidation? validatedBy = null)
    {
        return new BackupTrimDecision(chain, now, validatedBy ?? chain.TimeValidation, limits ?? BackupTrimLimits.None);
    }

    // The end of a trim, with the last run that has expired, whenever that was said.
    private static BackupTrimEnd Trim(
        BackupChainInfoFile chain,
        IEnumerable<ManifestHeader> manifests,
        DateTime now,
        BackupTrimLimits? limits = null,
        BackupTimeValidation? validatedBy = null)
    {
        var decision = NewDecision(chain, now, limits, validatedBy);
        BackupRunBound? expired = null;

        foreach (var manifest in manifests)
            expired = decision.Add(manifest, null) ?? expired;

        var end = decision.Complete();
        return end with { Expired = end.Expired ?? expired };
    }
}
