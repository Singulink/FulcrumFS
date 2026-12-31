using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// Review of slice R2: the span finder and the span check against definitions of their own, made from the text of the plan's sections 10.5, 11 and 11.1.
[PrefixTestClass]
public sealed class RestoreSpanReviewTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;
    private const int Runs = 4;

    public required TestContext TestContext { get; set; }

    // Four runs, each with a right time, none, one that is too early and one that is too late; every way to merge them; every trim that a trim can make; the
    // record of sealed runs at every run and at three times; chain.info at the newest manifest, one behind it, and one ahead; points at and just before
    // every time that there is, and an hour later. The system clock validated the times of the runs 2 and 3, which therefore have no margin.
    [TestMethod]
    public void Find_InEveryChain_IsWhatTheDefinitionSays_AndPassesTheCheck()
    {
        double?[] shifts = [0, null, -2.5, 2.5];
        long count = 0;
        var seen = new Dictionary<string, long>();

        for (int arrangement = 0; arrangement < 1 << (2 * Runs); arrangement++)
        {
            var times = Enumerable.Range(1, Runs).Select(r => shifts[(arrangement >> (2 * (r - 1))) & 3] is { } s
                ? Times(r + s, r is 2 or 3 ? SystemClock : BackupTimeValidation.ReferenceSource)
                : Times(r, null)).ToList();

            for (int cuts = 0; cuts < 1 << (Runs - 1); cuts++)
            {
                var all = new List<ManifestHeader>();
                int first = 1;

                for (int run = 1; run <= Runs; run++)
                {
                    if (run < Runs && (cuts & (1 << (run - 1))) is 0)
                        continue;

                    all.Add(Header(first, run, times[run - 1]));
                    first = run + 1;
                }

                foreach (var record in GetRecords())
                {
                    // A trim makes the record only for a newest run that has no time that counts (10.5).
                    if (record is { } made && Counted(all, null, null).Any(c => c.Run == made.Run))
                        continue;

                    foreach (int asOf in (int[])[Runs - 1, Runs, Runs + 1])
                    {
                        foreach (var trimmed in all.Select(m => (ManifestHeader?)m).Prepend(null))
                        {
                            if (trimmed?.LastRun > asOf)
                                continue;

                            // A run that was trimmed had a time by which it had finished reading.
                            var bound = trimmed is null ? (DateTime?)null : GetLatest(Counted(all, null, record), trimmed.LastRun);

                            if (trimmed is not null && bound is null)
                                continue;

                            var chain = Chain(asOf, firstRestorableRun: 2, SystemClock) with
                            {
                                SealedBefore = record,
                                TrimmedThrough = trimmed is null ? null : new BackupRunBound(trimmed.LastRun, bound!.Value),
                            };

                            var left = all.Where(m => m.LastRun > (trimmed?.LastRun ?? 0)).ToList();
                            var points = all.SelectMany(m => (DateTime[])[m.Times.ReadTo, m.Times.SealedAt])
                                .Concat(record is { } r ? [r.Time] : []).Concat(bound is { } b ? [b] : [])
                                .SelectMany(p => (DateTime[])[p, p.AddHours(1)]).Distinct()
                                .SelectMany(p => (DateTime[])[p.AddTicks(-1), p]);

                            foreach (var point in points)
                            {
                                var found = RestoreSpanFinder.Find(chain, left, point, TimeSpan.Zero);
                                string expected = FindByDefinition(chain, left, point);
                                string actual = found.Span is { } span ? $"{span.FirstRun}-{span.LastRun}" : $"{found.Problem}";

                                if (actual != expected)
                                {
                                    actual.ShouldBe(
                                        expected, $"arrangement {arrangement}, cuts {cuts}, record {record}, as of {asOf}, trimmed {trimmed?.LastRun}, {point:O}");
                                }

                                // With the manifests that an interrupted trim can leave, whose groups are gone, it is the same.
                                if (trimmed is not null && RestoreSpanFinder.Find(chain, all, point, TimeSpan.Zero) is var other && other != found)
                                    other.ShouldBe(found, $"arrangement {arrangement}, cuts {cuts}, record {record}, trimmed {trimmed.LastRun}, {point:O}");

                                if (found.Problem is not RestoreSpanProblem.Trimmed)
                                {
                                    var stepped = SteppedOverByDefinition(chain, left, point);

                                    if (!found.SteppedOver.SequenceEqual(stepped))
                                        found.SteppedOver.ToList().ShouldBe(stepped, $"arrangement {arrangement}, cuts {cuts}, record {record}, as of {asOf}, {point:O}");
                                }

                                if (found.Span is { } given)
                                {
                                    if (RestoreSpanCheck.Check(chain, left, given.FirstRun, given.LastRun) is var problem and not RestoreSpanProblem.None)
                                        problem.ShouldBe(RestoreSpanProblem.None);
                                }

                                seen[actual] = seen.GetValueOrDefault(actual) + 1;
                                count++;
                            }
                        }
                    }
                }
            }
        }

        TestContext.WriteLine($"{count} cases: {string.Join(", ", seen.OrderBy(s => s.Key).Select(s => $"{s.Key} {s.Value}"))}");

        static IEnumerable<BackupRunBound?> GetRecords()
        {
            yield return null;

            for (int run = 1; run <= Runs; run++)
            {
                foreach (double time in (double[])[run - 0.5, run + 0.5, run + 2])
                    yield return new BackupRunBound(run, Hour(time));
            }
        }
    }

    // What the definition is for: where every validated time is right or too late, each run before the span had truly finished reading by the limit.
    [TestMethod]
    public void Find_NeverLeavesOutARunThatFinishedTooLate_WhateverTheClockSaidLate()
    {
        double?[] shifts = [0, null, 1.5, 3.5];
        const int Many = 6;
        long count = 0;

        for (int arrangement = 0; arrangement < 1 << (2 * Many); arrangement++)
        {
            var manifests = Enumerable.Range(1, Many)
                .Select(r => Header(r, r, shifts[(arrangement >> (2 * (r - 1))) & 3] is { } s ? Times(r + s) : Times(r, null))).ToList();

            for (double point = 1; point <= Many + 4; point += 0.5)
            {
                var found = RestoreSpanFinder.Find(Chain(Many, firstRestorableRun: 1, SystemClock), manifests, Hour(point), TimeSpan.Zero);
                long firstRun = found.Span!.Value.FirstRun;

                // Run n truly finished at the hour n.
                if (firstRun - 1 > point)
                    firstRun.ShouldBeLessThanOrEqualTo((long)point + 1);

                count++;
            }
        }

        TestContext.WriteLine($"{count} cases.");
    }

    // Every pair of runs, in every chain of five runs of which any manifest is missing or merged with the next, against the preconditions of section 11.
    [TestMethod]
    public void Check_InEveryChain_IsWhatThePreconditionsSay()
    {
        const int Many = 5;
        long count = 0;

        for (int present = 0; present < 1 << Many; present++)
        {
            for (int merged = 0; merged < 1 << (Many - 1); merged++)
            {
                var manifests = new List<ManifestHeader>();
                int first = 1;

                for (int run = 1; run <= Many; run++)
                {
                    if (run < Many && (merged & (1 << (run - 1))) is not 0)
                        continue;

                    if ((present & (1 << (run - 1))) is not 0)
                        manifests.Add(Header(first, run));

                    first = run + 1;
                }

                for (int asOf = 1; asOf <= Many; asOf++)
                {
                    for (int restorable = 1; restorable <= Many + 1; restorable++)
                    {
                        for (int trimmed = 0; trimmed <= asOf; trimmed++)
                        {
                            var chain = Chain(asOf, restorable) with { TrimmedThrough = trimmed is 0 ? null : new BackupRunBound(trimmed, Hour(trimmed)) };
                            long newest = Math.Max(asOf, manifests.Select(m => m.LastRun).DefaultIfEmpty(0).Max());

                            for (int last = 0; last <= Many + 1; last++)
                            {
                                bool isHeld = last == newest || (last < newest && manifests.Any(m => last >= m.FirstRun && last <= m.LastRun));

                                for (int f = 0; f <= Many + 2; f++)
                                {
                                    bool isOrdered = f <= last || (last == newest && f == last + 1);
                                    bool expected = isHeld && isOrdered && f >= restorable && f > trimmed;
                                    bool actual = RestoreSpanCheck.Check(chain, manifests, f, last) is RestoreSpanProblem.None;

                                    if (actual != expected)
                                        actual.ShouldBe(expected, $"{f} to {last}, as of {asOf}, restorable {restorable}, trimmed {trimmed}");

                                    count++;
                                }
                            }
                        }
                    }
                }
            }
        }

        TestContext.WriteLine($"{count} cases.");
    }

    // The first precondition of section 11, and 10.5: "A restore and the span helper refuse a chain that has it." Some of its files are gone.
    [TestMethod]
    public void ChainThatIsBeingDeleted_IsRefused_ByTheCheck()
    {
        RestoreSpanCheck.Check(MakeChainBeingDeleted(), [Header(1), Header(2), Header(3)], 2, 3).ShouldBe(RestoreSpanProblem.BeingDeleted);

        // Before anything else.
        RestoreSpanCheck.Check(MakeChainBeingDeleted() with { AsOf = null, FirstRestorableRun = null }, [], 7, 3).ShouldBe(RestoreSpanProblem.BeingDeleted);
    }

    // The same for the helper, also once the manifests are gone, when it answers the empty span.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ChainThatIsBeingDeleted_IsRefused_ByTheFinder(bool hasManifests)
    {
        var chain = MakeChainBeingDeleted() with { TrimmedThrough = hasManifests ? null : new BackupRunBound(3, Hour(3)) };
        var found = RestoreSpanFinder.Find(chain, hasManifests ? [Header(1), Header(2), Header(3)] : [], Hour(100), TimeSpan.Zero);

        found.Span.ShouldBeNull();
        found.Problem.ShouldBe(RestoreSpanProblem.BeingDeleted);

        // Before anything else.
        RestoreSpanFinder.Find(chain with { AsOf = null, FirstRestorableRun = null }, [], Hour(100), TimeSpan.Zero).Problem.ShouldBe(RestoreSpanProblem.BeingDeleted);
    }

    // A manifest of another chain moves the newest run, so that the check refuses the one empty span that is right and takes one that is not.
    [TestMethod]
    public void ManifestOfAnotherChain_IsRefused_ByTheCheckAndTheFinder()
    {
        var chain = Chain(asOf: 3, firstRestorableRun: 2, SystemClock);
        var foreign = new ManifestHeader(Guid.NewGuid(), Reference(4), 4, Reference(3), Times(4));
        ManifestHeader[] manifests = [Header(1), Header(2), Header(3), foreign];

        bool isTaken = RestoreSpanCheck.Check(chain, manifests, 5, 4) is RestoreSpanProblem.None;
        bool isRefused = RestoreSpanCheck.Check(chain, manifests, 4, 3) is not RestoreSpanProblem.None;
        string found = "refused";

        try
        {
            found = $"{RestoreSpanFinder.Find(chain, manifests, Hour(100), TimeSpan.Zero).Span}";
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
        }

        // Both are refused: with a manifest of another chain in it, nothing is known of the one that may have been in its place.
        (isTaken, isRefused, found).ShouldBe((false, true, string.Empty));

        foreach (var order in (ManifestHeader[][])[manifests, [foreign, .. manifests[..3]], [Header(1), foreign]])
        {
            RestoreSpanCheck.Check(chain, order, 2, 3).ShouldBe(RestoreSpanProblem.ManifestOfAnotherChain);
            RestoreSpanFinder.Find(chain, order, Hour(100), TimeSpan.Zero).ShouldBe(new RestoreSpanSuggestion { Problem = RestoreSpanProblem.ManifestOfAnotherChain });
        }
    }

    // A foreign run whose time counted would vouch for the runs of the chain that have none.
    [TestMethod]
    public void TimeOfAnotherChain_VouchesForNoRun()
    {
        var chain = Chain(asOf: 3, firstRestorableRun: 2, SystemClock);
        var foreign = new ManifestHeader(Guid.NewGuid(), Reference(4), 4, Reference(3), Times(4));
        ManifestHeader[] own = [Header(1), Header(2, 2, Times(2, null)), Header(3, 3, Times(3, null))];

        RestoreSpanFinder.Find(chain, own, Hour(100), TimeSpan.Zero).Span.ShouldBe(new RestoreSpan(2, 3));
        RestoreSpanFinder.Find(chain, [.. own, foreign], Hour(100), TimeSpan.Zero).Problem.ShouldBe(RestoreSpanProblem.ManifestOfAnotherChain);
    }

    // A hole in the middle, which the headers show by what they name before them, does not change the span, and is said. By the letter of 11.1 the span would
    // begin at run 3, whose latest time is that of run 5.
    [TestMethod]
    public void Hole_DoesNotChangeTheSpan_AndIsSaid()
    {
        ManifestHeader[] manifests = [Header(1), Header(2), Header(5), Header(6)];
        var found = RestoreSpanFinder.Find(Chain(6, validation: SystemClock), manifests, Hour(3.5), TimeSpan.Zero);

        found.Span.ShouldBe(new RestoreSpan(5, 6));
        found.SteppedOver.ShouldBeEmpty();
        found.Holes.ShouldBe([new RestoreHole(2, 4)]);
    }

    [TestMethod]
    public void Holes_AreThoseThatNoTrimAndNoMergeExplains()
    {
        var chain = Chain(9, validation: SystemClock);
        var trimmed = chain with { TrimmedThrough = new BackupRunBound(4, Hour(4)) };

        Find(chain, [Header(1), Header(2, 8), Header(9)]).ShouldBeEmpty();
        Find(chain, [Header(1), Header(3), Header(5), Header(9)]).ShouldBe([new(1, 2), new(3, 4), new(5, 8)]);

        // The oldest manifest names one that is gone, and none has the run that the chain is as of.
        Find(chain, [Header(3, 8)]).ShouldBe([new(0, 2), new(8, 9)]);
        Find(chain, []).ShouldBe([new(0, 9)]);

        // Trimmed, with and without a manifest that the trim left, and with a hole right after it.
        Find(trimmed, [Header(5, 9)]).ShouldBeEmpty();
        Find(trimmed, [Header(3), Header(5, 9)]).ShouldBeEmpty();
        Find(trimmed, [Header(7, 9)]).ShouldBe([new(4, 6)]);

        // A merge that was interrupted: the member 6 names 5, which is deleted already.
        Find(chain, [Header(1), Header(6), Header(2, 8), Header(9)]).ShouldBeEmpty();

        // The manifest of the run is there, but of another change set with its number.
        var other = new ManifestHeader(ChainId, new ChangeSetReference(8, Guid.NewGuid()), 2, Reference(1), Times(8));
        Find(chain, [Header(1), other, Header(9)]).ShouldBe([new(1, 8)]);

        // With a refusal as well.
        var refused = RestoreSpanFinder.Find(chain with { FirstRestorableRun = 5 }, [Header(1), Header(3, 9)], Hour(2), TimeSpan.Zero);
        refused.Problem.ShouldBe(RestoreSpanProblem.BeforeFirstRestorableRun);
        refused.Holes.ShouldBe([new(1, 2)]);

        static IEnumerable<RestoreHole> Find(BackupChainInfoFile chain, ManifestHeader[] manifests)
        {
            return RestoreSpanFinder.Find(chain, manifests, Hour(100), TimeSpan.Zero).Holes;
        }
    }

    // The offset of the policy of today is not taken for a run that was sealed under a longer one. Run 5 finished reading at 5:00 by the true time and recorded
    // 4:10, which an offset of an hour allowed. A restore to 4:30 must not leave out its deletions.
    [TestMethod]
    public void OffsetThatWasMadeShorter_IsNotTakenForTheRunsBeforeIt()
    {
        var late = Times(4 + (10 / 60.0));
        ManifestHeader[] manifests = [Header(1), Header(2), Header(3), Header(5, 5, late), Header(6)];

        FirstRun(TimeSpan.FromHours(1)).ShouldBe(5);
        FirstRun(TimeSpan.FromMinutes(5)).ShouldBe(5);

        long FirstRun(TimeSpan offset)
        {
            var policy = new BackupPolicy(TimeSpan.FromDays(90), "local") { AllowedClockOffset = offset };
            return RestoreSpanFinder.Find(Chain(6).WithPolicyValues(policy), manifests, Hour(4.5), TimeSpan.Zero).Span!.Value.FirstRun;
        }
    }

    private static BackupChainInfoFile MakeChainBeingDeleted()
    {
        return Chain(asOf: 3, firstRestorableRun: 2, SystemClock) with { Closing = new BackupChainClosing(3, Hour(3)), IsBeingDeleted = true };
    }

    // The times that count, in order: each for its run and those before it.
    private static List<(long Run, DateTime ReadTo)> Counted(List<ManifestHeader> manifests, BackupRunBound? trimmed, BackupRunBound? record)
    {
        var candidates = manifests.Where(m => m.Times.ValidatedBy is not null).Select(m => (m.LastRun, Order: 0, m.Times.ReadTo, m.Times.SealedAt)).ToList();

        if (trimmed is { } t)
            candidates.Add((t.Run, -1, t.Time, t.Time));

        if (record is { } r && !(r.Run <= trimmed?.Run))
            candidates.Add((r.Run, 1, r.Time, r.Time));

        var counted = new List<(long, DateTime)>();
        var newest = DateTime.MinValue;

        foreach (var (run, _, readTo, sealedAt) in candidates.OrderBy(c => c.LastRun).ThenBy(c => c.Order))
        {
            if (readTo < newest)
                continue;

            counted.Add((run, readTo));
            newest = sealedAt;
        }

        return counted;
    }

    private static DateTime? GetLatest(List<(long Run, DateTime ReadTo)> counted, long run)
    {
        foreach (var (r, readTo) in counted)
        {
            if (r >= run)
                return readTo;
        }

        return null;
    }

    // The first run with a validated time that is too late, whether it counts or not, or with a record that counts and is. A time has a margin of an hour unless
    // the system clock validated it.
    private static long GetFirstTooLate(BackupChainInfoFile chain, List<ManifestHeader> manifests, DateTime point)
    {
        var counted = Counted(manifests, chain.TrimmedThrough, chain.SealedBefore);

        return manifests.Where(m => m.LastRun > (chain.TrimmedThrough?.Run ?? 0) && m.Times.ValidatedBy is { } by &&
                m.Times.ReadTo > point.AddHours(by is SystemClock ? 0 : -1)).Select(m => m.LastRun)
            .Concat(counted.Where(c => chain.SealedBefore == new BackupRunBound(c.Run, c.ReadTo) && c.ReadTo > point.AddHours(-1)).Select(c => c.Run))
            .DefaultIfEmpty(long.MaxValue).Min();
    }

    // The runs whose times do not count, after the last that is known to have finished in time and up to the first that is known not to have.
    private static List<RestoreSteppedOverRuns> SteppedOverByDefinition(BackupChainInfoFile chain, List<ManifestHeader> manifests, DateTime point)
    {
        var counted = Counted(manifests, chain.TrimmedThrough, chain.SealedBefore);
        long tooLate = GetFirstTooLate(chain, manifests, point);
        long inTime = counted.Where(c => c.Run < tooLate).Select(c => c.Run).DefaultIfEmpty(0).Max();
        var stepped = new List<RestoreSteppedOverRuns>();

        foreach (var m in manifests.Where(m => m.LastRun > inTime && m.LastRun <= tooLate && !counted.Any(c => c.Run == m.LastRun && c.ReadTo == m.Times.ReadTo)))
        {
            var reason = m.Times.ValidatedBy is null ? RestoreStepOverReason.NotValidated : RestoreStepOverReason.OutOfOrder;
            stepped.Add(new(Math.Max(m.FirstRun, inTime + 1), m.LastRun, reason));
        }

        long asOf = chain.AsOf!.Value.Run;

        if (asOf > manifests.Select(m => m.LastRun).Append(chain.TrimmedThrough?.Run ?? 0).Max() && tooLate is long.MaxValue)
            stepped.Add(new(asOf, asOf, RestoreStepOverReason.NoManifest));

        return stepped;
    }

    private static string FindByDefinition(BackupChainInfoFile chain, List<ManifestHeader> manifests, DateTime point)
    {
        long newest = Math.Max(chain.AsOf!.Value.Run, manifests.Select(m => m.LastRun).DefaultIfEmpty(0).Max());
        long trimmed = chain.TrimmedThrough?.Run ?? 0;
        var counted = Counted(manifests, chain.TrimmedThrough, chain.SealedBefore);
        long firstRun = newest + 1;

        long tooLate = GetFirstTooLate(chain, manifests, point);

        if (chain.TrimmedThrough?.Time > point.AddHours(-1))
            return nameof(RestoreSpanProblem.Trimmed);

        for (long run = trimmed + 1; run <= newest; run++)
        {
            // The run that it goes by is before the first that is too late.
            if (!counted.Any(c => c.Run >= run && c.Run < tooLate))
            {
                firstRun = run;
                break;
            }
        }

        return firstRun < chain.FirstRestorableRun ? nameof(RestoreSpanProblem.BeforeFirstRestorableRun) : $"{firstRun}-{newest}";
    }
}
