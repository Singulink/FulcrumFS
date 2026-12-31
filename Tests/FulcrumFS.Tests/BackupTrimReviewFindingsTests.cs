using FulcrumFS.Backup;
using static FulcrumFS.BackupTrimReviewModel;

namespace FulcrumFS;

// What the independent review of slice C3 found, each with the smallest history that shows it. One whose name begins with "Fact" holds down what the report
// says about a gap or a caller. Hours count from the beginning of a day.
[PrefixTestClass]
public sealed class BackupTrimReviewFindingsTests
{
    private const int Day = 24;

    private static readonly TimeSpan _oneDay = TimeSpan.FromDays(1);
    private static readonly TimeSpan _oneHour = TimeSpan.FromHours(1);

    // The clock is right at run 1 (10:00), three hours behind at run 2 (13:00, which it calls 10:00 less a minute) and right again at run 3 (17:00). Run 2 has
    // no time that counts, so it goes by run 3. If the day were merged, and the merge ended after it had deleted member 1 only, the time of run 2 would count.
    [TestMethod]
    [DataRow(Sys)]
    [DataRow(Ref)]
    public void RunWhoseTimeDoesNotCount_IsNotMerged(BackupTimeValidation validation)
    {
        var manifests = new List<ManifestHeader> { Run(1, 10, validation), Run(2, 9.9, validation), Run(3, 17, validation), Run(4, 9 * Day, validation) };
        var chain = NewChain(Policy(TimeSpan.FromDays(9), validation, _oneHour)) with { FirstRestorableRun = 1, AsOf = Reference(4) };
        GetGroups(chain, manifests).ShouldBeEmpty();

        var after = Merge(manifests, new BackupMergeGroup(1, 3, 3), run => run is 2);
        after.Select(m => (m.FirstRun, m.LastRun)).ShouldBe([(2, 2), (1, 3), (4, 4)]);

        // Between the time that run 2 claims and that of run 3.
        var now = At(12 * 3600) + chain.Retention + (validation is Ref ? 2 * _oneHour : TimeSpan.Zero);
        GetLast(Decide(chain, manifests, now, validation).Bounds, chain).ShouldBe(1);
        GetLast(Decide(chain, after, now, validation).Bounds, chain).ShouldBe(2);

        // The span would be narrower as well: run 2 would be left out of it.
        var point = At(12 * 3600) + (validation is Ref ? _oneHour : TimeSpan.Zero);
        RestoreSpanFinder.Find(chain, manifests, point, TimeSpan.Zero).Span!.Value.FirstRun.ShouldBe(2);
        RestoreSpanFinder.Find(chain, after, point, TimeSpan.Zero).Span!.Value.FirstRun.ShouldBe(3);
    }

    // Every manifest carries the ID of its chain, for the case that one was copied to another.
    [TestMethod]
    public void ManifestOfAnotherChain_IsRefused()
    {
        var chain = NewChain(Policy(_oneDay, Ref, TimeSpan.FromMinutes(5))) with { FirstRestorableRun = 1, AsOf = Reference(2) };
        var time = At(0);
        var foreign = new ManifestHeader(Guid.NewGuid(), Reference(2), 2, Reference(1), new BackupRunTimes(time, time, time, Ref));
        var decision = new BackupTrimDecision(chain, At(30 * 3600), Ref, BackupTrimLimits.None);
        decision.Add(Header(1, 1, At(29 * 3600), At(29 * 3600), null), null);

        Should.Throw<ArgumentException>(() => decision.Add(foreign, null));
        Should.Throw<ArgumentException>(() => new BackupMergeDecision(chain, foreign));
        Should.Throw<ArgumentException>(() => new BackupMergeDecision(chain, Run(2, 1, Ref)).Add(foreign));
    }

    // Item 38: times validated by the system clock do not count for a trim once the policy goes by a reference source. Nothing says which clock the one of
    // "trimmed-through" is from, so it does not count if it is still to come. It would keep every later run from counting and every record from being written.
    [TestMethod]
    public void TrimmedThroughTimeFarAhead_DoesNotKeepTheChain()
    {
        var chain = NewChain(Policy(_oneDay, Ref, TimeSpan.FromMinutes(5))) with
        {
            FirstRestorableRun = 1,
            AsOf = Reference(9),
            TrimmedThrough = new BackupRunBound(5, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
        };

        var manifests = new List<ManifestHeader> { Run(6, 1, Ref), Run(7, 2, Ref), Run(8, 3, Ref), Run(9, 4, Ref) };
        var (bounds, end, _) = Decide(chain, manifests, At(365L * Day * 3600), Ref);

        // Runs that a reference source validated a year ago, with a retention of a day.
        (GetLast(bounds, chain), end.NewSealedBefore).ShouldBe((9, null));

        // It is ignored only from twice the offset on, and never where the system clock is accepted as it is.
        var now = At(365L * Day * 3600);
        var near = chain with { TrimmedThrough = new BackupRunBound(5, now.AddMinutes(10)) };
        GetLast(Decide(near, manifests, now, Ref).Bounds, chain).ShouldBe(5);
        GetLast(Decide(near, manifests, now.AddSeconds(-1), Ref).Bounds, chain).ShouldBe(9);
        var system = chain.WithPolicyValues(Policy(_oneDay, Sys, TimeSpan.FromMinutes(5)));
        GetLast(Decide(system, manifests, now, Sys).Bounds, chain).ShouldBe(5);
    }

    // The plan deletes a closed chain once the time of its close is a retention old. A run whose clock was far ahead holds it for as long as that clock said.
    [TestMethod]
    public void Fact_ClosedChainWithARunFarAhead_IsKeptForDecades()
    {
        var chain = NewChain(Policy(_oneDay, Sys, TimeSpan.FromMinutes(5))) with
        {
            FirstRestorableRun = 1,
            AsOf = Reference(2),
            Closing = new BackupChainClosing(2, At(3 * 3600)),
        };

        var manifests = new List<ManifestHeader> { Run(1, 1, Sys), Run(2, 70 * 365 * Day, Sys) };
        var end = Decide(chain, manifests, At(20 * 365L * Day * 3600), Sys).End;
        (end.IsChainExpired, end.TimeThatKeepsChain).ShouldBe((false, manifests[1].Times.SealedAt));

        end = Decide(chain, [manifests[0]], At(3 * Day * 3600), Sys).End;
        (end.IsChainExpired, end.TimeThatKeepsChain).ShouldBe((true, null));

        // Not before the time of the close is old enough itself.
        end = Decide(chain, manifests, At(20 * 3600), Sys).End;
        (end.IsChainExpired, end.TimeThatKeepsChain).ShouldBe((false, null));
    }

    // Gap 1. The clock is 20 hours behind while the policy goes by it: the record says that runs were sealed before a time 20 hours before the truth.
    [TestMethod]
    public void RecordOfTheSystemClock_IsDroppedByAChangeToAReferenceSource()
    {
        // Run 1, not validated, at hour 100. The policy is changed to the system clock, and a trim at hour 101 is told hour 81.
        var manifests = new List<ManifestHeader> { Run(1, 100, null) };
        var chain = NewChain(Policy(_oneDay, Sys, TimeSpan.FromMinutes(5))) with { FirstRestorableRun = 1, AsOf = Reference(1) };
        chain = chain with { SealedBefore = Decide(chain, manifests, At(81 * 3600), Sys).End.NewSealedBefore };
        chain.SealedBefore.ShouldNotBeNull();

        // The clock is right again, and a source says so, 10 hours after the seal.
        var changed = chain.WithPolicyValues(Policy(_oneDay, Ref, TimeSpan.FromMinutes(5)));
        changed.SealedBefore.ShouldBeNull();
        GetLast(Decide(changed, manifests, At(110 * 3600), Ref).Bounds, chain).ShouldBe(0);
        GetLast(Decide(changed with { SealedBefore = chain.SealedBefore }, manifests, At(110 * 3600), Ref).Bounds, chain).ShouldBe(1);

        // No other change of the policy drops it.
        chain.WithPolicyValues(Policy(TimeSpan.FromDays(2), Sys, _oneHour)).SealedBefore.ShouldBe(chain.SealedBefore);
        var reference = changed with { SealedBefore = chain.SealedBefore };
        reference.WithPolicyValues(Policy(_oneDay, Sys, _oneHour)).SealedBefore.ShouldBe(chain.SealedBefore);
        reference.WithPolicyValues(Policy(_oneDay, Ref, _oneHour)).SealedBefore.ShouldBe(chain.SealedBefore);
    }

    // Gap 2. A run is sealed at hour 10 with a clock that is behind by the hour that is allowed.
    [TestMethod]
    [DataRow(Ref)]
    [DataRow(Sys)]
    public void ShortenedOffset_AndAChangeToTheSystemClock_LetNoRunExpireEarly(BackupTimeValidation newValidation)
    {
        const long Sealed = 10 * 3600;
        var manifests = new List<ManifestHeader> { Header(1, 1, At(Sealed - 3600), At(Sealed - 3600), Ref) };
        var chain = NewChain(Policy(_oneDay, Ref, _oneHour)) with { FirstRestorableRun = 1, AsOf = Reference(1) };
        long due = Sealed + (Day * 3600);

        // The clock at the trim is ahead by all that is allowed then: a second, or nothing.
        long error = newValidation is Ref ? 1 : 0;
        GetLast(Decide(chain, manifests, At(due + 3600), Ref).Bounds, chain).ShouldBe(1);
        GetLast(Decide(chain, manifests, At(due + 3599), Ref).Bounds, chain).ShouldBe(0);

        chain = chain.WithPolicyValues(Policy(_oneDay, newValidation, TimeSpan.FromSeconds(1)));
        GetLast(Decide(chain, manifests, At(due + error), newValidation).Bounds, chain).ShouldBe(1);
        GetLast(Decide(chain, manifests, At(due + error - 1), newValidation).Bounds, chain).ShouldBe(0);

        // The record and the time of a close can be from before the change as well.
        manifests = [Header(1, 1, At(Sealed), At(Sealed), null)];
        chain = chain with { SealedBefore = new BackupRunBound(1, At(Sealed - 3600)), Closing = new BackupChainClosing(1, At(Sealed - 3600)) };

        foreach (long early in new[] { 0, 1 })
        {
            var (bounds, end, _) = Decide(chain, manifests, At(due + error - early), newValidation);
            (GetLast(bounds, chain), end.IsChainExpired).ShouldBe(early is 0 ? (1, true) : (0, false));
        }
    }

    // For the callers. The current time is read, the caller then waits for the lease while an apply commits run 2, and the listing has it: the record says that
    // run 2 was sealed before a time that is earlier than its seal.
    [TestMethod]
    public void Fact_CurrentTimeFromBeforeTheListing_RecordsATimeBeforeTheSeal()
    {
        var chain = NewChain(Policy(_oneDay, Ref, TimeSpan.FromSeconds(1))) with { FirstRestorableRun = 1, AsOf = Reference(2) };
        var record = Decide(chain, [Run(1, 1, null), Run(2, 5, null)], At(3 * 3600), Ref).End.NewSealedBefore;
        record.ShouldBe(new BackupRunBound(2, At(3 * 3600)));
    }

    // For the service. A manifest whose time of receiving is not known, or is forgotten, expires by the claim of the client alone unless it says that it needs
    // one.
    [TestMethod]
    public void NoTimeOfReceiving_IsRefusedWhereItIsRequired()
    {
        var chain = NewChain(Policy(_oneDay, Ref, TimeSpan.FromSeconds(1))) with { FirstRestorableRun = 1, AsOf = Reference(1) };
        var limits = new BackupTrimLimits { MinimumRetention = TimeSpan.FromDays(30), TrimmedThroughRun = 0 };
        var now = At(60L * Day * 3600);
        var received = now.AddHours(-1);

        GetLast(Decide(chain, [Run(1, 1, Ref)], now, Ref, limits, _ => received).Bounds, chain).ShouldBe(0);
        GetLast(Decide(chain, [Run(1, 1, Ref)], now, Ref, limits).Bounds, chain).ShouldBe(1);

        limits = limits with { RequiresTimesOfReceiving = true };
        GetLast(Decide(chain, [Run(1, 1, Ref)], now, Ref, limits, _ => received).Bounds, chain).ShouldBe(0);
        Should.Throw<ArgumentException>(() => Decide(chain, [Run(1, 1, Ref)], now, Ref, limits)).Message.ShouldContain("run 1 was received");

        // Not for what an interrupted trim left, which is deleted whatever its age.
        var trimmed = chain with { TrimmedThrough = new BackupRunBound(1, At(3600)) };
        Decide(trimmed, [Run(1, 1, Ref)], now, Ref, limits with { TrimmedThroughRun = 1 }).Bounds.ShouldBeEmpty();

        // And the time of the close, unless the removal has begun.
        var closed = chain with { Closing = new BackupChainClosing(1, At(2 * 3600)) };
        Should.Throw<ArgumentException>(() => Decide(closed, [], now, Ref, limits)).Message.ShouldContain("close");
        Decide(closed, [], now, Ref, limits with { LowestCloseTime = received }).End.IsChainExpired.ShouldBeFalse();
        Decide(closed with { IsBeingDeleted = true }, [], now, Ref, limits).End.IsChainExpired.ShouldBeTrue();
    }

    // A day that begins with a validated run and goes on with others that are not: those are a group of their own.
    [TestMethod]
    public void RunsAfterTheOneThatCounts_AreMergedByThemselves()
    {
        var manifests = Enumerable.Range(1, 90).Select(r => Run(r, r / 4.0, r is 1 ? Ref : null)).Append(Run(91, 30 * Day, Ref)).ToList();
        var chain = NewChain(Policy(TimeSpan.FromDays(90), Ref, _oneHour)) with { FirstRestorableRun = 1, AsOf = Reference(91) };
        GetGroups(chain, manifests).ShouldBe([new(2, 90, 89)]);
        GetGroups(chain, manifests[1..]).ShouldBe([new(2, 90, 89)]);

        // Both groups of a day, and nothing is left to do after them.
        manifests[1] = Run(2, 0.5, Ref);
        var groups = GetGroups(chain, manifests);
        groups.ShouldBe([new(1, 2, 2), new(3, 90, 88)]);
        GetGroups(chain, Merge(Merge(manifests, groups[0]), groups[1])).ShouldBeEmpty();
    }

    // The extremes of what the formats hold: no exception, and nothing that has not aged.
    [TestMethod]
    public void Fact_ExtremesOverflowNothing()
    {
        var first = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        var last = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var lastSecond = BackupTime.RoundDown(last);
        DateTime[] times = [first, first.AddSeconds(1), first.AddDays(1), At(0), lastSecond.AddDays(-1), lastSecond];
        int decisions = 0;

        foreach (var retention in new[] { _oneDay, TimeSpan.FromDays(3_000_000), last - first, TimeSpan.MaxValue })
        foreach (var offset in new[] { TimeSpan.FromSeconds(1), _oneHour })
        foreach (var validation in new[] { Ref, Sys })
        foreach (var now in times.Append(last))
        foreach (var sealedAt in times)
        foreach (var other in times)
        foreach (var minimum in new[] { TimeSpan.Zero, TimeSpan.MaxValue })
        {
            var manifests = new List<ManifestHeader> { Header(1, 1, sealedAt, sealedAt, validation), Header(BackupText.MaxRun, BackupText.MaxRun, other, other, validation) };

            var chain = NewChain(Policy(retention, validation, offset)) with
            {
                FirstRestorableRun = 1,
                AsOf = Reference(BackupText.MaxRun),
                SealedBefore = new BackupRunBound(BackupText.MaxRun, other),
                Closing = new BackupChainClosing(BackupText.MaxRun, sealedAt),
            };

            var limits = new BackupTrimLimits { MinimumRetention = minimum, LowestCloseTime = other, TrimmedThroughRun = long.MaxValue };
            var (bounds, end, _) = Decide(chain, manifests, now, validation, limits);
            GetGroups(chain, manifests);
            decisions++;

            bool IsOld(DateTime time) => minimum == TimeSpan.Zero && now - time >= retention;

            if (bounds.Count > 0)
                IsOld(sealedAt).ShouldBeTrue();

            if (end.IsChainExpired)
                (IsOld(sealedAt) && IsOld(other)).ShouldBeTrue();
        }

        decisions.ShouldBe(4 * 2 * 2 * 7 * 6 * 6 * 2);
    }

    // A run that finished reading and sealed at an hour of the clock.
    private static ManifestHeader Run(long run, double hour, BackupTimeValidation? validatedBy)
    {
        var time = At((long)(hour * 3600));
        return Header(run, run, time, time, validatedBy);
    }
}
