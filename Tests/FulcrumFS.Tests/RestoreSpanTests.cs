using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// The runs of a restore: whether a chain can serve them, and which ones the times of the runs suggest. A run finishes reading at the hour that is its number
// unless a test says otherwise, by a reference source, so that its time can be wrong by an hour: it counts as over an hour after what it says.
[PrefixTestClass]
public sealed class RestoreSpanTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;

    [TestMethod]
    public void Span_HoldsItsRuns()
    {
        var span = new RestoreSpan(10, 12);
        span.IsEmpty.ShouldBeFalse();
        Enumerable.Range(8, 7).Where(r => span.Contains(r)).ShouldBe([10, 11, 12]);

        var empty = new RestoreSpan(13, 12);
        empty.IsEmpty.ShouldBeTrue();
        Enumerable.Range(8, 7).ShouldAllBe(r => !empty.Contains(r));

        new RestoreSpan(BackupText.MaxRun + 1, BackupText.MaxRun).IsEmpty.ShouldBeTrue();

        Should.Throw<ArgumentException>(() => new RestoreSpan(14, 12));
        Should.Throw<ArgumentException>(() => new RestoreSpan(0, 12));
        Should.Throw<ArgumentException>(() => new RestoreSpan(1, 0));
        Should.Throw<ArgumentException>(() => new RestoreSpan(1, BackupText.MaxRun + 1));
    }

    // A chain that can be restored from run 4 on and has the runs 1 to 7, 9, and 10 to 12 in a merged manifest. It is as of 12.
    [TestMethod]
    [DataRow(4, 12, nameof(RestoreSpanProblem.None))]
    [DataRow(12, 12, nameof(RestoreSpanProblem.None))]
    [DataRow(5, 5, nameof(RestoreSpanProblem.None))]
    [DataRow(3, 12, nameof(RestoreSpanProblem.BeforeFirstRestorableRun))]
    [DataRow(1, 1, nameof(RestoreSpanProblem.BeforeFirstRestorableRun))]

    // A first run in a gap, and a last one.
    [DataRow(8, 12, nameof(RestoreSpanProblem.None))]
    [DataRow(5, 8, nameof(RestoreSpanProblem.LastRunNotInChain))]

    // The merged manifest covers one end of the span or both.
    [DataRow(11, 12, nameof(RestoreSpanProblem.None))]
    [DataRow(5, 11, nameof(RestoreSpanProblem.None))]
    [DataRow(11, 11, nameof(RestoreSpanProblem.None))]

    // The empty span is only at the end.
    [DataRow(13, 12, nameof(RestoreSpanProblem.None))]
    [DataRow(14, 12, nameof(RestoreSpanProblem.FirstRunAfterLast))]
    [DataRow(12, 11, nameof(RestoreSpanProblem.FirstRunAfterLast))]
    [DataRow(8, 7, nameof(RestoreSpanProblem.FirstRunAfterLast))]
    [DataRow(5, 13, nameof(RestoreSpanProblem.LastRunAfterNewest))]
    [DataRow(14, 13, nameof(RestoreSpanProblem.LastRunAfterNewest))]
    public void Check_FindsWhatTheChainCannotServe(long firstRun, long lastRun, string expected)
    {
        ManifestHeader[] manifests = [.. Enumerable.Range(1, 7).Select(r => Header(r)), Header(9), Header(10, 12)];

        RestoreSpanCheck.Check(Chain(asOf: 12, firstRestorableRun: 4), manifests, firstRun, lastRun).ToString().ShouldBe(expected);
        RestoreSpanCheck.Check(Chain(asOf: 12, firstRestorableRun: 4), manifests.Reverse(), firstRun, lastRun).ToString().ShouldBe(expected);

        // An apply that was interrupted after its commit: the newest manifest is ahead of chain.info.
        RestoreSpanCheck.Check(Chain(asOf: 9, firstRestorableRun: 4), manifests, firstRun, lastRun).ToString().ShouldBe(expected);
    }

    [TestMethod]
    public void Check_OfAChainThatWasTrimmed()
    {
        var chain = Chain(asOf: 12, firstRestorableRun: 4) with { TrimmedThrough = new BackupRunBound(6, Hour(6)) };
        ManifestHeader[] manifests = [.. Enumerable.Range(7, 6).Select(r => Header(r))];

        RestoreSpanCheck.Check(chain, manifests, 7, 12).ShouldBe(RestoreSpanProblem.None);
        RestoreSpanCheck.Check(chain, manifests, 6, 12).ShouldBe(RestoreSpanProblem.Trimmed);

        // Its last manifest was still there when the trim was interrupted.
        RestoreSpanCheck.Check(chain, [Header(6), .. manifests], 6, 12).ShouldBe(RestoreSpanProblem.Trimmed);

        // Trimmed through its newest run, it has no manifest and serves the empty span alone.
        chain = chain with { TrimmedThrough = new BackupRunBound(12, Hour(12)) };
        RestoreSpanCheck.Check(chain, [], 13, 12).ShouldBe(RestoreSpanProblem.None);
        RestoreSpanCheck.Check(chain, [], 12, 12).ShouldBe(RestoreSpanProblem.Trimmed);
    }

    [TestMethod]
    public void Check_OfAChainWhoseBaseHasNotCompleted_OrHasNothingAfterIt()
    {
        var chain = Chain(asOf: 1) with { AsOf = null, FirstRestorableRun = null };

        RestoreSpanCheck.Check(chain, [], 1, 1).ShouldBe(RestoreSpanProblem.BaseNotCompleted);
        RestoreSpanCheck.Check(chain, [Header(1)], 2, 1).ShouldBe(RestoreSpanProblem.BaseNotCompleted);

        // Nothing has happened since the base, and run 2 sealed while its walk ran and has not been applied.
        RestoreSpanCheck.Check(Chain(asOf: 1), [Header(1)], 2, 1).ShouldBe(RestoreSpanProblem.None);
        RestoreSpanCheck.Check(Chain(asOf: 1, firstRestorableRun: 3), [Header(1)], 2, 1).ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);
    }

    // Validated runs 1 to 10, and no margin but that of their times.
    [TestMethod]
    [DataRow(5.0, 5)]
    [DataRow(4.99, 4)]
    [DataRow(5.01, 5)]
    [DataRow(9.99, 9)]
    [DataRow(10.0, 10)]
    [DataRow(10.99, 10)]
    [DataRow(11.0, 11)]
    [DataRow(1000.0, 11)]
    public void Find_BeginsAtTheFirstRunThatFinishedReadingTooLate(double restorePoint, long expected)
    {
        var suggestion = Find(Chain(10, validation: SystemClock), Validated(1, 10), restorePoint);

        suggestion.Problem.ShouldBe(RestoreSpanProblem.None);
        suggestion.Span.ShouldBe(new RestoreSpan(expected, 10));
        suggestion.Span!.Value.IsEmpty.ShouldBe(expected is 11);
        suggestion.SteppedOver.ShouldBeEmpty();
    }

    [TestMethod]
    public void Find_TakesTheMargin_AndAnHourUnlessTheSystemClockValidatedTheRun_WhateverThePolicySays()
    {
        RestoreSpanFinder.DefaultMargin.ShouldBe(TimeSpan.FromHours(1));

        // The offset that the chains record is five minutes.
        foreach (var policy in (BackupTimeValidation[])[SystemClock, BackupTimeValidation.ReferenceSource])
        {
            FirstRun(policy, SystemClock, Hour(6)).ShouldBe(6);
            FirstRun(policy, SystemClock, Hour(6).AddTicks(-1)).ShouldBe(5);
            FirstRun(policy, BackupTimeValidation.ReferenceSource, Hour(7)).ShouldBe(6);
            FirstRun(policy, BackupTimeValidation.ReferenceSource, Hour(7).AddTicks(-1)).ShouldBe(5);
        }

        static long FirstRun(BackupTimeValidation policy, BackupTimeValidation validatedBy, DateTime restorePoint)
        {
            var manifests = Enumerable.Range(1, 10).Select(r => Header(r, r, Times(r, validatedBy)));
            return RestoreSpanFinder.Find(Chain(10, validation: policy), manifests, restorePoint, TimeSpan.FromHours(1)).Span!.Value.FirstRun;
        }
    }

    // Run 2 is too late by its hour, and run 3, which the system clock validated, is not. What holds run 2 holds run 3 as well, and also where the time of run
    // 2 does not count.
    [TestMethod]
    [DataRow(2.0)]
    [DataRow(1.9)]
    public void Find_RunThatIsTooLate_HoldsThoseAfterIt_WhetherItsTimeCountsOrNot(double secondRun)
    {
        ManifestHeader[] manifests = [Header(1, 1, Times(1.95, SystemClock)), Header(2, 2, Times(secondRun)), Header(3, 3, Times(2.1, SystemClock))];
        var chain = Chain(3, firstRestorableRun: 1);

        Find(chain, manifests, 2.5).Span.ShouldBe(new RestoreSpan(2, 3));
        Find(chain, manifests, 3.1).Span.ShouldBe(new RestoreSpan(4, 3));
    }

    [TestMethod]
    public void Find_RestorePointAndMarginAtTheirLimits()
    {
        var chain = Chain(10);

        var first = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        RestoreSpanFinder.Find(chain, Validated(1, 10), first, TimeSpan.Zero).Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);

        var last = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        RestoreSpanFinder.Find(chain, Validated(1, 10), last, TimeSpan.Zero).Span.ShouldBe(new RestoreSpan(11, 10));

        // Less the margin they are before every time that there is. That is no span from run 1, and not the empty one of a chain without manifests.
        var trimmed = Chain(10) with { TrimmedThrough = new BackupRunBound(10, Hour(10)) };

        foreach (var (point, margin) in ((DateTime, TimeSpan)[])[(first, TimeSpan.FromTicks(1)), (first, TimeSpan.MaxValue), (last, TimeSpan.MaxValue)])
        {
            var tooEarly = new RestoreSpanSuggestion { Problem = RestoreSpanProblem.RestorePointTooEarly };
            RestoreSpanFinder.Find(chain, Validated(1, 10), point, margin).ShouldBe(tooEarly);
            RestoreSpanFinder.Find(Chain(10, firstRestorableRun: 1), Validated(1, 10), point, margin).ShouldBe(tooEarly);
            RestoreSpanFinder.Find(trimmed, [], point, margin).ShouldBe(tooEarly);
        }

        // There is a time that the system clock could have validated, and none of another clock.
        RestoreSpanFinder.Find(trimmed, [], first.AddMinutes(59), TimeSpan.Zero).Problem.ShouldBe(RestoreSpanProblem.Trimmed);

        Should.Throw<ArgumentException>(() => RestoreSpanFinder.Find(chain, [], DateTime.SpecifyKind(last, DateTimeKind.Local), TimeSpan.Zero));
        Should.Throw<ArgumentException>(() => RestoreSpanFinder.Find(chain, [], last, TimeSpan.FromTicks(-1)));
        Should.Throw<ArgumentException>(() => RestoreSpanFinder.Find(chain, [Header(2), Header(1)], last, TimeSpan.Zero));
        Should.Throw<ArgumentException>(() => RestoreSpanFinder.Find(chain, [Header(2), Header(1, 2)], last, TimeSpan.Zero));
    }

    [TestMethod]
    public void Find_StepsOverRunsWhoseTimesDoNotCount_AndSaysWhich()
    {
        // 3 is too early for its number, 4 and 5 are not validated, and neither is 7, which no longer matters.
        ManifestHeader[] manifests =
        [
            Header(1), Header(2), Header(3, 3, Times(0.5)), Header(4, 4, Times(4, null)), Header(5, 5, Times(5, null)), Header(6), Header(7, 7, Times(7, null)),
        ];

        var suggestion = Find(Chain(7, validation: SystemClock), manifests, 5.5);

        suggestion.Span.ShouldBe(new RestoreSpan(3, 7));
        suggestion.SteppedOver.ShouldBe(
        [
            new(3, 3, RestoreStepOverReason.OutOfOrder),
            new(4, 4, RestoreStepOverReason.NotValidated),
            new(5, 5, RestoreStepOverReason.NotValidated),
        ]);

        // The time of run 6 vouches for them, and only 7 is left without one after it.
        suggestion = Find(Chain(7, validation: SystemClock), manifests, 7);
        suggestion.Span.ShouldBe(new RestoreSpan(7, 7));
        suggestion.SteppedOver.ShouldBe([new(7, 7, RestoreStepOverReason.NotValidated)]);
    }

    // Runs do not overlap, so a run that says that it finished reading before the seal of the one before it has a wrong time, though its own seal is later.
    [TestMethod]
    public void Find_RunThatFinishedReadingBeforeTheSealOfTheOneBefore_IsOutOfOrder()
    {
        var overlapping = new BackupRunTimes(Hour(3), Hour(3).AddSeconds(59), Hour(5), SystemClock);
        var adjacent = new BackupRunTimes(Hour(3), Hour(3).AddMinutes(1), Hour(5), SystemClock);

        Find(Chain(4, validation: SystemClock), [Header(3), Header(4, 4, overlapping)], 10).SteppedOver.ShouldBe([new(4, 4, RestoreStepOverReason.OutOfOrder)]);
        Find(Chain(4, validation: SystemClock), [Header(3), Header(4, 4, adjacent)], 10).Span.ShouldBe(new RestoreSpan(5, 4));
    }

    [TestMethod]
    public void Find_RecordOfTheNewestRuns_CountsLikeTheTimeOfALaterRun()
    {
        ManifestHeader[] manifests = [Header(1), Header(2), Header(3, 3, Times(3, null)), Header(4, 4, Times(4, null))];
        var chain = Chain(4, validation: SystemClock);

        // Without it nothing says when 3 and 4 finished.
        Find(chain, manifests, 1000).Span.ShouldBe(new RestoreSpan(3, 4));

        chain = chain with { SealedBefore = new BackupRunBound(4, Hour(8)) };
        Find(chain, manifests, 8.9).Span.ShouldBe(new RestoreSpan(3, 4));
        Find(chain, manifests, 9).Span.ShouldBe(new RestoreSpan(5, 4));

        // A run after those that it is about does not get its time from it, and one that says it is earlier does not count.
        Find(chain with { AsOf = Reference(5) }, [.. manifests, Header(5, 5, Times(9, null))], 1000).Span.ShouldBe(new RestoreSpan(5, 5));
        Find(chain with { AsOf = Reference(5) }, [.. manifests, Header(5, 5, Times(7))], 1000).Span.ShouldBe(new RestoreSpan(5, 5));
        Find(chain with { AsOf = Reference(5) }, [.. manifests, Header(5, 5, Times(9))], 1000).Span.ShouldBe(new RestoreSpan(6, 5));

        // Neither does the record, where it is earlier than a time before it.
        Find(chain with { SealedBefore = new BackupRunBound(4, Hour(1.5)) }, manifests, 1000).Span.ShouldBe(new RestoreSpan(3, 4));
    }

    [TestMethod]
    public void Find_InAChainThatWasTrimmed_GoesByTheTimeOfTheRunItIsTrimmedThrough()
    {
        var chain = Chain(10, validation: SystemClock) with { TrimmedThrough = new BackupRunBound(5, Hour(5)) };

        foreach (var manifests in (ManifestHeader[][])[Validated(6, 10), Validated(4, 10)])
        {
            // The second has two manifests that an interrupted trim left, which do not change what is gone.
            Find(chain, manifests, 5.99).Problem.ShouldBe(RestoreSpanProblem.Trimmed);
            Find(chain, manifests, 5.99).Span.ShouldBeNull();
            Find(chain, manifests, 6).Span.ShouldBe(new RestoreSpan(6, 10));
            Find(chain, manifests, 8.5).Span.ShouldBe(new RestoreSpan(8, 10));
        }

        // The time counts for those after it as well.
        Find(chain, [Header(6, 6, Times(4.5)), .. Validated(7, 10)], 7.5).ShouldBe(new RestoreSpanSuggestion
        {
            Span = new RestoreSpan(6, 10),
            SteppedOver = [new(6, 6, RestoreStepOverReason.OutOfOrder)],
        });

        // A repository that was idle for longer than its retention.
        chain = chain with { TrimmedThrough = new BackupRunBound(10, Hour(12)), SealedBefore = new BackupRunBound(10, Hour(12)) };
        Find(chain, [], 13).Span.ShouldBe(new RestoreSpan(11, 10));
        Find(chain, [], 12.99).Problem.ShouldBe(RestoreSpanProblem.Trimmed);
    }

    [TestMethod]
    public void Find_RefusesAPointBeforeTheFirstRestorableRun()
    {
        var chain = Chain(10, firstRestorableRun: 4, SystemClock);

        Find(chain, Validated(1, 10), 4).Span.ShouldBe(new RestoreSpan(4, 10));
        Find(chain, Validated(1, 10), 3.99).Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);
        Find(chain, Validated(1, 10), 3.99).Span.ShouldBeNull();

        // Because of a run without a validated time, which the refusal names.
        var refused = Find(chain, [Header(1), Header(2), Header(3, 3, Times(3, null)), .. Validated(4, 10)], 4.5);
        refused.Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);
        refused.SteppedOver.ShouldBe([new(3, 3, RestoreStepOverReason.NotValidated)]);

        // Runs 2 and 3 sealed while the base walked and have not been applied, so even the empty span is refused.
        Find(Chain(1, firstRestorableRun: 4, SystemClock), [Header(1)], 1000).Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);
        Find(Chain(1, firstRestorableRun: 2, SystemClock), [Header(1)], 1000).Span.ShouldBe(new RestoreSpan(2, 1));

        Find(chain with { AsOf = null, FirstRestorableRun = null }, [], 1000).Problem.ShouldBe(RestoreSpanProblem.BaseNotCompleted);
    }

    [TestMethod]
    public void Find_MergedManifest_IsInTheSpanAsAWhole_OrNotAtAll()
    {
        var chain = Chain(12, validation: SystemClock);
        ManifestHeader[] manifests = [Header(1), Header(2, 6), Header(7, 11), Header(12)];

        Find(chain, manifests, 12).Span.ShouldBe(new RestoreSpan(12, 12));
        Find(chain, manifests, 11.9).Span.ShouldBe(new RestoreSpan(7, 12));
        Find(chain, manifests, 6.9).Span.ShouldBe(new RestoreSpan(2, 12));

        // One that has no validated time is stepped over with all its runs.
        var suggestion = Find(chain, [Header(1), Header(2, 6), Header(7, 11, Times(11, null)), Header(12)], 12.5);
        suggestion.Span.ShouldBe(new RestoreSpan(7, 12));
        suggestion.SteppedOver.ShouldBe([new(7, 11, RestoreStepOverReason.NotValidated)]);

        // One that covers the first restorable run and runs before it takes the points inside it with it.
        Find(Chain(12, firstRestorableRun: 4, SystemClock), [Header(1, 6), .. Validated(7, 12)], 6)
            .Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);
    }

    // The merged manifest is there and some of its members are too, whose own times still count.
    [TestMethod]
    [DataRow(7.5, 7)]
    [DataRow(6.5, 6)]
    [DataRow(5.5, 2)]
    [DataRow(9.0, 9)]
    public void Find_BesideTheMembersOfAMergeThatWasInterrupted(double restorePoint, long expected)
    {
        ManifestHeader[] manifests = [Header(1), Header(5), Header(6), Header(2, 8), Header(9)];
        Find(Chain(9, validation: SystemClock), manifests, restorePoint).Span.ShouldBe(new RestoreSpan(expected, 9));
    }

    [TestMethod]
    public void Find_NewestRun_IsTheHigherOfTheNewestManifestAndTheRunTheChainIsAsOf()
    {
        // An apply that was interrupted after its commit.
        Find(Chain(9, validation: SystemClock), Validated(1, 10), 1000).Span.ShouldBe(new RestoreSpan(11, 10));

        // A manifest that should be there and is not: nothing says when its run finished.
        var suggestion = Find(Chain(11, validation: SystemClock), Validated(1, 10), 1000);
        suggestion.Span.ShouldBe(new RestoreSpan(11, 11));
        suggestion.SteppedOver.ShouldBe([new(11, 11, RestoreStepOverReason.NoManifest)]);
    }

    // Five runs, each with a right time, with none, or with one that is too early or too late, with and without the record of the newest runs, against the
    // definition: the latest that a run can have finished reading is the first time that counts at or after it, and none up to that one is too late.
    [TestMethod]
    public void Find_InEveryArrangementOfTimes_IsWhatTheDefinitionSays()
    {
        const int Runs = 5;

        double?[] shifts = [0, null, -2.5, 2.5];
        double?[] records = [null, 5.5, 2.5];
        int count = 0;
        var firstRuns = new HashSet<long>();

        for (int arrangement = 0; arrangement < 1 << (2 * Runs); arrangement++)
        {
            var manifests = new List<ManifestHeader>();

            for (int run = 1; run <= Runs; run++)
            {
                double? shift = shifts[(arrangement >> (2 * (run - 1))) & 3];
                manifests.Add(Header(run, run, shift is { } s ? Times(run + s) : Times(run, null)));
            }

            foreach (double? record in records)
            {
                var chain = Chain(Runs, firstRestorableRun: 1, SystemClock) with
                {
                    SealedBefore = record is { } time ? new BackupRunBound(Runs, Hour(time)) : null,
                };

                for (double restorePoint = -2; restorePoint <= 8; restorePoint += 0.5)
                {
                    long firstRun = Find(chain, manifests, restorePoint).Span!.Value.FirstRun;
                    long expected = FirstRunByDefinition(manifests, chain.SealedBefore, Hour(restorePoint - 1));

                    if (firstRun != expected)
                        firstRun.ShouldBe(expected, $"arrangement {arrangement}, record {record}, restore point {restorePoint}");

                    firstRuns.Add(firstRun);
                    count++;
                }
            }
        }

        count.ShouldBe(1024 * 3 * 21);
        firstRuns.Order().ShouldBe([1, 2, 3, 4, 5, 6]);
    }

    private static long FirstRunByDefinition(List<ManifestHeader> manifests, BackupRunBound? record, DateTime limit)
    {
        // The times that count, each for its run and those before it.
        var times = new List<(long Run, DateTime ReadTo)>();
        var newest = DateTime.MinValue;

        foreach (var manifest in manifests.Where(m => m.Times.ValidatedBy is not null))
        {
            if (manifest.Times.ReadTo < newest)
                continue;

            times.Add((manifest.LastRun, manifest.Times.ReadTo));
            newest = manifest.Times.SealedAt;
        }

        if (record is { } bound && bound.Time >= newest)
            times.Add((bound.Run, bound.Time));

        foreach (var manifest in manifests)
        {
            var (run, latest) = times.Where(t => t.Run >= manifest.LastRun).DefaultIfEmpty((0, DateTime.MaxValue)).First();

            if (latest > limit || manifests.Any(m => m.LastRun <= run && m.Times.ValidatedBy is not null && m.Times.ReadTo > limit))
                return manifest.LastRun;
        }

        return manifests[^1].LastRun + 1;
    }

    private static ManifestHeader[] Validated(int firstRun, int lastRun) => [.. Enumerable.Range(firstRun, lastRun - firstRun + 1).Select(r => Header(r))];

    private static RestoreSpanSuggestion Find(BackupChainInfoFile chain, IEnumerable<ManifestHeader> manifests, double restorePoint)
    {
        return RestoreSpanFinder.Find(chain, manifests, Hour(restorePoint), TimeSpan.Zero);
    }
}
