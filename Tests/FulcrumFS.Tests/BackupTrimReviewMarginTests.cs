using System.Collections.Concurrent;
using FulcrumFS.Backup;
using static FulcrumFS.BackupTrimReviewModel;

namespace FulcrumFS;

// The second round of the review of slice C3: the margins of a trim, which were decided after the first. The rule is stated here once more from the plan and
// the decision of the owner, on lists and with nothing of the code under test, and a second world in true time plays it with a service's limits, closes, records,
// merges and trims that are interrupted, and policies that change both ways.
[PrefixTestClass]
public sealed class BackupTrimReviewMarginTests
{
    private const long Hour = 3600;
    private const long Day = 24 * Hour;

    // The review ran all of it. Set to 1 to do so.
    private const int Share = 20;

    public TestContext TestContext { get; set; } = null!;

    // The rule. Every time has a margin: an hour if a reference source validated it or if nothing says who did, and none if the system clock did. The current time
    // has the offset that is allowed now if a reference source validated it. A run goes by the first time at or after it that counts, and has expired if that and
    // every validated time of a run before it are as old as the retention and the margins. None expires above the as-of run, after a damaged manifest, or after
    // one that a service received too late.
    private static long GetExpired(
        BackupChainInfoFile chain, List<ManifestHeader> manifests, DateTime now, BackupTimeValidation validatedBy, BackupTrimLimits limits,
        Func<ManifestHeader, DateTime?> getLowest)
    {
        bool isSystem = chain.TimeValidation is Sys;
        long trimmed = Math.Min(chain.TrimmedThrough?.Run ?? 0, limits.TrimmedThroughRun ?? long.MaxValue);
        var retention = chain.Retention > limits.MinimumRetention ? chain.Retention : limits.MinimumRetention;
        var offset = validatedBy is Ref ? chain.AllowedClockOffset : TimeSpan.Zero;
        var newest = chain.TrimmedThrough?.Time ?? DateTime.MinValue;

        if (!isSystem && newest > now + (2 * chain.AllowedClockOffset))
            newest = DateTime.MinValue;

        // Every point in order: the run, whether it counts, and whether it is old enough.
        var points = new List<(double Run, bool Counts, bool IsOld)>();
        var all = manifests.Where(m => m.LastRun > trimmed && (m.Times.ValidatedBy is Ref || (isSystem && m.Times.ValidatedBy is Sys)))
            .Select(m => (Run: (double)m.LastRun, m.Times.ReadTo, m.Times.SealedAt, Margin: m.Times.ValidatedBy is Ref ? 1 : 0)).ToList();

        if (chain.SealedBefore is { } record && record.Run > trimmed)
            all.Add((record.Run + 0.5, record.Time, record.Time, 1));

        foreach (var (run, readTo, sealedAt, margin) in all.OrderBy(a => a.Run))
        {
            bool isRecord = run != Math.Floor(run);
            bool counts = readTo >= newest && !(isRecord && points.Any(p => p.Counts && p.Run >= Math.Floor(run)));

            // A record that does not count says nothing at all.
            if (counts || !isRecord)
                points.Add((run, counts, IsOld(sealedAt, margin)));

            if (counts)
                newest = sealedAt;
        }

        long expired = trimmed;

        foreach (var manifest in manifests.Where(m => m.LastRun > trimmed))
        {
            int point = points.FindIndex(p => p.Counts && p.Run >= manifest.LastRun);

            if (manifest.LastRun > (chain.AsOf?.Run ?? 0) || point < 0 || points.Take(point + 1).Any(p => !p.IsOld) ||
                (getLowest(manifest) is { } lowest && !IsOld(lowest, 1)))
            {
                break;
            }

            expired = manifest.LastRun;
        }

        return expired;

        bool IsOld(DateTime time, int hours)
        {
            decimal age = (decimal)now.Ticks - time.Ticks;
            return age >= (decimal)retention.Ticks + (hours * TimeSpan.TicksPerHour) + offset.Ticks;
        }
    }

    // Four runs whose times are any of four, half an hour or two hours long, by either clock or none, with a record, a chain that was trimmed, and a service whose
    // own record is lower: against the rule, and against the same decision without the limits. Runs can expire sooner with them (see below), and a chain cannot.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SmallChains_FollowTheRule_AndLimitsRemoveNoChainSooner(bool comparesWithTheRule)
    {
        long cases = 0, expiries = 0, sooner = 0, chainsSooner = 0;
        string? example = null;
        const long Base = 100 * Day;

        // The kind (3), the time (4) and the length (2) of a run.
        Parallel.For(0, 24 * 24 * 24 * 24, code =>
        {
            if (code % Share is not 0)
                return;

            var random = new Random(code);
            var manifests = new List<ManifestHeader>();

            for (int run = 1, rest = code; run <= 4; run++, rest /= 24)
            {
                int kind = rest % 24;
                long read = Base + ((kind / 6) * Hour);
                manifests.Add(Header(run, run, At(read), At(read + ((kind / 3) % 2 is 0 ? Hour / 2 : 2 * Hour)), (kind % 3) switch { 0 => null, 1 => Ref, _ => Sys }));
            }

            for (int i = 0; i < 24; i++)
            {
                var validation = random.Next(2) is 0 ? Ref : Sys;
                var validatedBy = validation is Sys && random.Next(3) > 0 ? Sys : Ref;
                var offset = TimeSpan.FromMinutes(random.Next(3) switch { 0 => 5, 1 => 30, _ => 60 });
                int trimmed = random.Next(3);

                var chain = NewChain(Policy(TimeSpan.FromDays(1), validation, offset)) with
                {
                    FirstRestorableRun = 1,
                    AsOf = Reference(random.Next(4) is 0 ? 3 : 4),
                    TrimmedThrough = trimmed is 0 ? null : new BackupRunBound(trimmed, At(Base + (random.Next(5) * Hour))),
                    SealedBefore = random.Next(2) is 0 ? null : new BackupRunBound(random.Next(1, 5), At(Base + (random.Next(12) * (Hour / 2)))),
                    Closing = new BackupChainClosing(4, At(Base + (random.Next(8) * Hour))),
                };

                var now = At(Base + Day + (random.Next(30) * (Hour / 2))) + (validatedBy is Ref ? offset : TimeSpan.Zero);
                var received = Enumerable.Range(0, 5).Select(_ => random.Next(3) is 0 ? (DateTime?)At(Base + (random.Next(8) * Hour)) : null).ToArray();
                var limits = random.Next(3) is 0
                    ? BackupTrimLimits.None
                    : new BackupTrimLimits { TrimmedThroughRun = random.Next(trimmed + 1), MinimumRetention = TimeSpan.FromHours(random.Next(20, 28)) };
                DateTime? GetLowest(ManifestHeader m) => limits == BackupTrimLimits.None ? null : received[m.LastRun];

                var limited = Decide(chain, manifests, now, validatedBy, limits, GetLowest);
                long actual = limited.Bounds.Count is 0 ? limited.Decision.TrimmedThroughRun : limited.Bounds[^1].Run;
                Interlocked.Increment(ref cases);

                if (actual > limited.Decision.TrimmedThroughRun)
                    Interlocked.Increment(ref expiries);

                if (comparesWithTheRule)
                {
                    long expected = GetExpired(chain, manifests, now, validatedBy, limits, GetLowest);

                    if (actual != expected)
                        throw new InvalidOperationException($"{Text(manifests)} {chain} {limits} now {now:u} {validatedBy}: {expected}, and not {actual}");

                    continue;
                }

                var plain = Decide(chain, manifests, now, validatedBy);

                if (limited.End.IsChainExpired && !plain.End.IsChainExpired)
                    Interlocked.Increment(ref chainsSooner);

                if (limited.Bounds.Count > 0 && actual > GetLast(plain.Bounds, chain))
                {
                    Interlocked.Increment(ref sooner);
                    string text = $"{Text(manifests)}\ntrimmed {chain.TrimmedThrough}, record {chain.SealedBefore}, as of {chain.AsOf?.Run}, {validation}, offset {offset}, now {now:u}\n" +
                        $"{limits}: through {actual}, and {GetLast(plain.Bounds, chain)} without the limits";
                    lock (manifests)
                        example ??= text;
                }
            }
        });

        string summary = $"{cases} decisions, {expiries} with an expiry, {sooner} sooner under limits, {chainsSooner} chains sooner\n{example}";
        TestContext.WriteLine(summary);
        chainsSooner.ShouldBe(0, summary);
    }

    // The second world. Every time that a reference source validates is wrong by at most the offset that is allowed at that moment, and the system clock is right
    // while the policy goes by it. A service trims by itself in half of the histories.
    [TestMethod]
    public void Histories_WithLimits_Closes_AndEveryChange_ExpireNothingEarly_AndNothingMuchTooLate()
    {
        int histories = 100_000 / Share;
        var slack = new ConcurrentDictionary<string, (long Least, long Most, long Count)>();
        var problems = new ConcurrentBag<string>();

        Parallel.For(0, histories, seed =>
        {
            var world = new World(seed);
            world.Play();

            foreach (var (kind, late) in world.Late)
                slack.AddOrUpdate(kind, (late, late, 1), (_, s) => (Math.Min(s.Least, late), Math.Max(s.Most, late), s.Count + 1));

            foreach (string problem in world.Problems)
                problems.Add($"seed {seed} {problem}\n{string.Join('\n', world.Log)}");
        });

        string text = $"{histories} histories, {problems.Count} problems; seconds after the run or the chain was due: " +
            string.Join("; ", slack.OrderBy(s => s.Key).Select(s => $"{s.Key} {s.Value.Count} from {s.Value.Least} to {s.Value.Most}"));

        TestContext.WriteLine(text);
        problems.Count.ShouldBe(0, text + "\n" + problems.MinBy(p => p.Length));
        slack.Values.Min(s => s.Least).ShouldBeInRange(0, 600, text);
    }

    // A validated time that does not count, but is not old enough, holds back what goes by a later one. For no longer than the length of its run and the hour that
    // the two margins can differ by.
    [TestMethod]
    public void TimeThatDoesNotCount_HoldsRunsBackForItsLengthAndAnHourAtMost()
    {
        const long Base = 100 * Day;
        var longest = TimeSpan.Zero;
        string? example = null;
        long runs = 0;

        for (int code = 0; code < 24 * 24 * 24; code++)
        {
            var manifests = new List<ManifestHeader>();
            var length = TimeSpan.Zero;

            for (int run = 1, rest = code; run <= 3; run++, rest /= 24)
            {
                int kind = rest % 24;
                long read = Base + ((kind / 6) * Hour);
                manifests.Add(Header(run, run, At(read), At(read + ((kind / 3) % 2 is 0 ? Hour / 2 : 5 * Hour)), (kind % 3) switch { 0 => null, 1 => Ref, _ => Sys }));

                if (manifests[^1].Times is var t && t.SealedAt - t.ReadTo > length)
                    length = t.SealedAt - t.ReadTo;
            }

            foreach (var validation in new[] { Ref, Sys })
            {
                var chain = NewChain(Policy(TimeSpan.FromDays(1), validation, TimeSpan.FromMinutes(5))) with { FirstRestorableRun = 1, AsOf = Reference(3) };
                var points = GetEffectiveTimes(chain, manifests, At(Base));
                long[] firsts = new long[4];

                for (long now = Base + Day; now <= Base + Day + (14 * Hour); now += Hour / 2)
                {
                    long expired = GetLast(Decide(chain, manifests, At(now + (validation is Ref ? 300 : 0)), validation).Bounds, chain);

                    for (long run = 1; run <= expired; run++)
                        firsts[run] = firsts[run] is 0 ? now : firsts[run];
                }

                for (int run = 1; run <= 3; run++)
                {
                    // Without a time that counts it never expires, and with one it does.
                    (firsts[run] is 0).ShouldBe(points[run - 1] is null);

                    if (points[run - 1] is not { } point)
                        continue;

                    runs++;
                    var held = At(firsts[run]) - point.Time - TimeSpan.FromDays(1) - point.Margin;
                    held.ShouldBeLessThanOrEqualTo(length + TimeSpan.FromHours(1));

                    if (held > longest)
                    {
                        longest = held;
                        example = $"run {run} under {validation}, held for {held}: {Text(manifests)}";
                    }
                }
            }
        }

        TestContext.WriteLine($"{runs} runs, {example}");
        longest.ShouldBeGreaterThan(TimeSpan.FromHours(1));
    }

    // Four runs of one day with every kind of time, and every set of members that an interrupted merge can leave.
    [TestMethod]
    public void EveryMergeOfASmallDay_WithEveryLeftover_ChangesNoAnswer()
    {
        long merges = 0, seconds = 0;
        var failures = new ConcurrentBag<string>();

        Parallel.For(0, 18 * 18 * 18 * 18, code =>
        {
            if (code % (Share * 2) > 1)
                return;

            var random = new Random(code);
            var manifests = new List<ManifestHeader>();

            for (int run = 1, rest = code; run <= 4; run++, rest /= 18)
            {
                int kind = rest % 18;
                long read = (kind / 6) * Hour;
                manifests.Add(Header(run, run, At(read), At(read + ((kind / 3) % 2 is 0 ? 60 : 90 * 60)), (kind % 3) switch { 0 => null, 1 => Ref, _ => Sys }));
            }

            manifests.Add(Header(5, 5, At(20 * Day), At(20 * Day), random.Next(2) is 0 ? null : Ref));

            var chain = NewChain(Policy(TimeSpan.FromDays(1), Ref, TimeSpan.FromSeconds(1))) with
            {
                FirstRestorableRun = random.Next(1, 6),
                AsOf = Reference(random.Next(4, 6)),
                TrimmedThrough = random.Next(4) is 0 ? new BackupRunBound(1, At(random.Next(6) * Hour / 2)) : null,
                SealedBefore = random.Next(2) is 0 ? new BackupRunBound(random.Next(1, 6), At(random.Next(10) * Hour / 2)) : null,
            };

            var groups = GetGroups(chain, manifests);

            if (groups.Count is 2)
                Interlocked.Increment(ref seconds);

            foreach (var group in groups)
            {
                for (int left = 0; left < 8; left++)
                {
                    var after = Merge(manifests, group, r => ((left >> (int)(r - 1)) & 1) is 1);
                    Interlocked.Increment(ref merges);

                    // The rule that the report proposes for the helper as well.
                    if ((BackupTrimReviewHistory.CompareMerge(chain, manifests, after) ?? CompareSpans(chain, manifests, after)) is { } problem)
                        failures.Add($"{group} left {left}: {problem}\nfirst restorable {chain.FirstRestorableRun} trimmed {chain.TrimmedThrough} record {chain.SealedBefore}\n{Text(manifests)}");
                }
            }
        });

        string text = $"{merges} merges with their leftovers, {seconds} days with two groups, {failures.Count} with another answer";
        TestContext.WriteLine(text);
        failures.Count.ShouldBe(0, text + "\n" + failures.MinBy(f => f.Length));
    }

    // The same runs in two chains, which are trimmed at the same times while the policy changes. One is merged as well, with any leftovers, and never ahead.
    [TestMethod]
    public void ChainThatIsMergedWithLeftovers_IsNeverAheadOfItsTwin()
    {
        long trims = 0, merges = 0, behind = 0;

        Parallel.For(0, 200_000 / Share, seed =>
        {
            var random = new Random(seed);
            var manifests = new List<ManifestHeader>();
            long time = 0;

            for (int run = 1; run <= 9; run++)
            {
                time += random.Next(1, 12) * (Hour / 2);
                long read = Math.Max(0, time + (random.Next(4) is 0 ? random.Next(-8, 8) * (Hour / 2) : 0));
                manifests.Add(Header(run, run, At(read), At(read + (random.Next(3) * (Hour / 2))), random.Next(3) switch { 0 => null, 1 => Ref, _ => Sys }));
            }

            manifests.Add(Header(10, 10, At(20 * Day), At(20 * Day), random.Next(2) is 0 ? null : Ref));
            var start = NewChain(Policy(TimeSpan.FromDays(9), random.Next(2) is 0 ? Ref : Sys, TimeSpan.FromSeconds(1))) with { FirstRestorableRun = random.Next(1, 5), AsOf = Reference(10) };
            var chains = new[] { start, start };
            var lists = new[] { manifests, manifests };
            long now = 20 * Day;

            for (int i = 0; i < 30; i++)
            {
                now += random.Next(1, 30) * (Hour / 2);
                var policy = Policy(TimeSpan.FromDays(random.Next(16, 26)), random.Next(4) is 0 ? Sys : Ref, TimeSpan.FromMinutes(random.Next(1, 61)));

                for (int c = 0; c < 2; c++)
                {
                    chains[c] = chains[c].WithPolicyValues(policy);
                    var (bounds, end, _) = Decide(chains[c], lists[c], At(now), policy.TimeValidation);

                    if (bounds.Count > 0)
                    {
                        chains[c] = chains[c] with { TrimmedThrough = bounds[^1] };
                        lists[c] = [.. lists[c].Where(m => m.LastRun > bounds[^1].Run)];
                    }

                    chains[c] = chains[c] with { SealedBefore = end.NewSealedBefore ?? chains[c].SealedBefore };
                }

                Interlocked.Increment(ref trims);
                long plain = chains[0].TrimmedThrough?.Run ?? 0, merged = chains[1].TrimmedThrough?.Run ?? 0;

                if (merged > plain)
                {
                    throw new InvalidOperationException($"seed {seed}, trim {i} at {At(now):u} {policy.TimeValidation}: merged through {merged}, its twin through {plain}\n{Text(manifests)}\n" +
                        $"{chains[0].TrimmedThrough} {chains[0].SealedBefore} {Text(lists[0])}\n{chains[1].TrimmedThrough} {chains[1].SealedBefore} {Text(lists[1])}");
                }

                if (merged < plain)
                    Interlocked.Increment(ref behind);

                foreach (var group in random.Next(2) is 0 ? GetGroups(chains[1], lists[1]) : [])
                {
                    bool isInterrupted = random.Next(2) is 0;
                    lists[1] = Merge(lists[1], group, _ => isInterrupted && random.Next(2) is 0);
                    Interlocked.Increment(ref merges);
                }
            }
        });

        TestContext.WriteLine($"{trims} trims of two chains, {merges} merges, {behind} trims after which the merged chain was behind");
    }

    private static string? CompareSpans(BackupChainInfoFile chain, List<ManifestHeader> before, List<ManifestHeader> after)
    {
        for (long point = 0; point < 10 * Hour; point += Hour / 2)
        {
            long? old = FindFirstRun(chain, before, At(point + 60), TimeSpan.Zero);
            long? now = FindFirstRun(chain, after, At(point + 60), TimeSpan.Zero);

            if (old is { } o ? now is not { } n || n > o : now is not null)
                return $"the proposed rule, point {At(point + 60):u}: span from {old} before the merge and {now} after it";
        }

        return null;
    }

    // The rule for the span helper that agrees with the trim. A time that a reference source validated, the record and the time of "trimmed-through" have to be an
    // hour and the restore margin before the point, whatever the policy says now, and one that the system clock validated the margin alone. A run is left out if
    // the first time at or after it that counts is, and every validated time up to that one. Null if the helper refuses.
    private static long? FindFirstRun(BackupChainInfoFile chain, List<ManifestHeader> manifests, DateTime point, TimeSpan margin)
    {
        var systemLimit = point - margin;
        var limit = systemLimit - BackupPolicy.MaxAllowedClockOffset;

        if (chain.TrimmedThrough?.Time > limit)
            return null;

        long trimmed = chain.TrimmedThrough?.Run ?? 0;
        long newestRun = Math.Max(Math.Max(trimmed, chain.AsOf!.Value.Run), manifests.Count is 0 ? 0 : manifests[^1].LastRun);
        var times = new BackupCountedTimes(trimmed, chain.TrimmedThrough?.Time ?? default, chain.SealedBefore, countsSystemClock: true);
        long inTime = trimmed;
        bool isDecided = false;

        foreach (var manifest in manifests.Where(m => m.LastRun > trimmed))
        {
            UseRecord(manifest.LastRun);

            bool counts = times.Add(manifest) is null;
            isDecided |= manifest.Times.ValidatedBy is { } by && manifest.Times.ReadTo > (by is Sys ? systemLimit : limit);

            if (counts && !isDecided)
                inTime = manifest.LastRun;
        }

        UseRecord(long.MaxValue);

        // A merged manifest is in the span as a whole.
        long? next = manifests.Where(m => m.LastRun > inTime).Select(m => (long?)Math.Max(m.FirstRun, inTime + 1)).Min();
        long first = next ?? (inTime < newestRun ? newestRun : newestRun + 1);
        return first < chain.FirstRestorableRun ? null : first;

        void UseRecord(long run)
        {
            if (!times.TryUseRecordBefore(run, out var record))
                return;

            isDecided |= record.Time > limit;

            if (!isDecided)
                inTime = record.Run;
        }
    }

    // A database is restored to a moment. Every run that is left out had finished reading before it, or a deletion that came after the moment is left out too. The
    // clock of the database is wrong by at most the restore margin.
    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(true, 60)]
    [DataRow(false, 0)]
    [DataRow(false, 60)]
    public void SpanHelper_LeavesOutNoRunThatReadAfterTheRestorePoint(bool isProposed, int marginMinutes)
    {
        int histories = 40_000 / Share;
        long spans = 0, bad = 0, worst = 0, refused = 0;
        string? example = null;

        Parallel.For(0, histories, seed =>
        {
            var world = new World(seed);
            world.Play();
            var random = new Random(~seed);

            for (int i = 0; i < 20; i++)
            {
                if (world.Ask(random, isProposed, TimeSpan.FromMinutes(marginMinutes)) is not { } answer)
                {
                    Interlocked.Increment(ref refused);
                    continue;
                }

                Interlocked.Increment(ref spans);

                if (answer.TooLate <= 0)
                    continue;

                Interlocked.Increment(ref bad);

                lock (world.Problems)
                    example ??= $"seed {seed}: {answer.Text}";

                for (long old = worst; answer.TooLate > old; old = worst)
                    Interlocked.CompareExchange(ref worst, answer.TooLate, old);
            }
        });

        string text = $"{histories} histories, proposed {isProposed}, margin {marginMinutes}: {spans} spans, {refused} refused, {bad} that leave out a run which read after the point, by up to {worst} s\n{example}";
        TestContext.WriteLine(text);
        bad.ShouldBe(0, text);
    }

    // The helper follows the rule above on every kind of chain: with records, trimmed runs, runs that are merged or without a manifest, and either policy.
    [TestMethod]
    public void SpanHelper_FollowsTheRule()
    {
        long spans = 0;

        for (int seed = 0; seed < 1_000_000 / Share; seed++)
        {
            var random = new Random(seed);
            var manifests = new List<ManifestHeader>();
            long run = 0;

            for (int i = random.Next(0, 7); i > 0; i--)
            {
                long first = run + random.Next(1, 3);
                run = first + (random.Next(5) is 0 ? 2 : 0);
                long read = random.Next(12) * (Hour / 2);
                manifests.Add(Header(first, run, At(read), At(read + (random.Next(4) * (Hour / 2))), random.Next(3) switch { 0 => null, 1 => Ref, _ => Sys }));
            }

            long asOf = Math.Max(1, run + random.Next(-1, 2));
            var policy = Policy(TimeSpan.FromDays(1), random.Next(2) is 0 ? Ref : Sys, TimeSpan.FromMinutes(random.Next(1, 61)));
            var chain = NewChain(policy) with
            {
                FirstRestorableRun = random.Next(1, 4),
                AsOf = Reference(asOf),
                TrimmedThrough = random.Next(3) is 0 ? new BackupRunBound(random.Next(1, (int)asOf + 1), At(random.Next(8) * (Hour / 2))) : null,
                SealedBefore = random.Next(2) is 0 ? new BackupRunBound(random.Next(1, (int)run + 3), At(random.Next(14) * (Hour / 2))) : null,
            };

            for (int half = 0; half < 22; half++)
            {
                var margin = TimeSpan.FromMinutes(random.Next(3) * 30);
                long? expected = FindFirstRun(chain, manifests, At(half * (Hour / 2)), margin);
                long? actual = RestoreSpanFinder.Find(chain, manifests, At(half * (Hour / 2)), margin).Span?.FirstRun;
                actual.ShouldBe(expected, $"seed {seed}, point {At(half * (Hour / 2)):u}, margin {margin}, trimmed {chain.TrimmedThrough}, record {chain.SealedBefore}, as of {asOf}: {Text(manifests)}");
                spans += actual is null ? 0 : 1;
            }
        }

        spans.ShouldBeGreaterThan(100_000);
    }

    // Whatever the finder suggests, the check and the evaluator accept, and neither of the two takes a run that was trimmed. An interrupted trim can have left
    // manifests of trimmed runs, and an interrupted merge one that covers them as well.
    [TestMethod]
    public void SpanHelper_SuggestsNoRunThatTheEvaluatorRefuses()
    {
        long spans = 0, empty = 0, trimmedChains = 0;
        var harness = new RestoreTestHarness();

        for (int seed = 0; seed < 400_000 / Share; seed++)
        {
            var random = new Random(seed);
            var manifests = new List<ManifestHeader>();
            long run = 0;

            for (int i = random.Next(0, 7); i > 0; i--)
            {
                long first = run + random.Next(1, 3);
                run = first + (random.Next(5) is 0 ? 2 : 0);
                long read = random.Next(12) * (Hour / 2);
                manifests.Add(Header(random.Next(5) is 0 ? 1 : first, run, At(read), At(read + (random.Next(4) * (Hour / 2))), random.Next(3) switch { 0 => null, 1 => Ref, _ => Sys }));
            }

            long asOf = Math.Max(1, run + random.Next(-1, 2));
            var chain = NewChain(Policy(TimeSpan.FromDays(1), random.Next(2) is 0 ? Ref : Sys, TimeSpan.FromMinutes(5))) with
            {
                FirstRestorableRun = random.Next(1, 4),
                AsOf = Reference(asOf),
                TrimmedThrough = random.Next(3) > 0 ? new BackupRunBound(random.NextInt64(1, asOf + 1), At(random.Next(8) * (Hour / 2))) : null,
                SealedBefore = random.Next(2) is 0 ? new BackupRunBound(random.NextInt64(1, run + 3), At(random.Next(14) * (Hour / 2))) : null,
            };

            for (int half = 0; half < 22; half++)
            {
                if (RestoreSpanFinder.Find(chain, manifests, At(half * (Hour / 2)), TimeSpan.Zero).Span is not { } span)
                    continue;

                RestoreSpanCheck.Check(chain, manifests, span.FirstRun, span.LastRun).ShouldBe(RestoreSpanProblem.None, $"seed {seed}, {span}");
                NewEvaluator(span, chain.TrimmedThrough?.Run).Dispose();
                spans++;
                empty += span.IsEmpty ? 1 : 0;

                if (chain.TrimmedThrough is not { } trimmed)
                    continue;

                trimmedChains++;
                var refused = new RestoreSpan(trimmed.Run, span.LastRun);
                RestoreSpanCheck.Check(chain with { FirstRestorableRun = 1 }, manifests, refused.FirstRun, refused.LastRun).ShouldBe(RestoreSpanProblem.Trimmed);
                Should.Throw<ArgumentException>(() => NewEvaluator(refused, trimmed.Run));
            }
        }

        Math.Min(empty, trimmedChains).ShouldBeGreaterThan(1000);
        spans.ShouldBeGreaterThan(10_000);

        RestoreEvaluator NewEvaluator(RestoreSpan span, long? trimmedThrough) =>
            new(ChainId, span, trimmedThrough, [], harness.Directory, new RestoreEvaluatorOptions(), CancellationToken.None);
    }

    // The smallest cases of it: a run finished reading at 10:00 with a clock that was an hour behind, which was allowed. A file was deleted at 09:55, and the run
    // reported it. The database is restored to 09:50.
    [TestMethod]
    [DataRow(Ref, 30, 0)]
    [DataRow(Sys, 30, 0)]

    // The default margin is for the difference between the clocks of the database and the host. It covers the hour only if the first is right: here it is half an
    // hour ahead, and the restore point that it calls 10:20 is 09:50.
    [DataRow(Ref, 60, 30)]
    [DataRow(Sys, 60, 30)]
    public void SpanHelper_GoesByTheLargestOffset_WhateverThePolicySaysNow(BackupTimeValidation newValidation, int marginMinutes, int databaseAheadMinutes)
    {
        var chain = NewChain(Policy(TimeSpan.FromDays(9), Ref, TimeSpan.FromHours(1))) with { FirstRestorableRun = 1, AsOf = Reference(2) };
        var claimed = At(9 * Hour);
        var manifests = new List<ManifestHeader> { Header(1, 1, claimed, claimed, Ref), Header(2, 2, At(20 * Hour), At(20 * Hour), Ref) };
        var point = At((9 * Hour) + (50 * 60)).AddMinutes(databaseAheadMinutes);
        var margin = TimeSpan.FromMinutes(marginMinutes);

        RestoreSpanFinder.Find(chain, manifests, point, margin).Span!.Value.FirstRun.ShouldBe(1);

        chain = chain.WithPolicyValues(Policy(TimeSpan.FromDays(9), newValidation, TimeSpan.FromSeconds(1)));
        FindFirstRun(chain, manifests, point, margin).ShouldBe(1);
        RestoreSpanFinder.Find(chain, manifests, point, margin).Span!.Value.FirstRun.ShouldBe(1);
    }

    // The hour is the whole of it, without a restore margin: a run whose time is an hour before the point is left out.
    [TestMethod]
    [DataRow(Ref)]
    [DataRow(Sys)]
    public void SpanHelper_TakesNoMoreThanTheHour(BackupTimeValidation newValidation)
    {
        var chain = NewChain(Policy(TimeSpan.FromDays(9), newValidation, TimeSpan.FromSeconds(1))) with { FirstRestorableRun = 1, AsOf = Reference(2) };
        var claimed = At(9 * Hour);
        var manifests = new List<ManifestHeader> { Header(1, 1, claimed, claimed, Ref), Header(2, 2, At(20 * Hour), At(20 * Hour), Ref) };
        RestoreSpanFinder.Find(chain, manifests, At((10 * Hour) - 1), TimeSpan.Zero).Span!.Value.FirstRun.ShouldBe(1);
        RestoreSpanFinder.Find(chain, manifests, At(10 * Hour), TimeSpan.Zero).Span!.Value.FirstRun.ShouldBe(2);
    }

    // D4. The time of "trimmed-through" is a hundred days ahead and ignored, and the runs of today have their own times. A hundred days later it is no longer to
    // come, and the runs that were sealed in between lose their times again: they wait for the first run after it, or as here for the record of that day.
    [TestMethod]
    public void Fact_TrimmedThroughTimeThatWasAhead_CountsAgainOnceItHasCome()
    {
        var chain = NewChain(Policy(TimeSpan.FromDays(120), Ref, TimeSpan.FromMinutes(5))) with
        {
            FirstRestorableRun = 1,
            AsOf = Reference(4),
            TrimmedThrough = new BackupRunBound(1, At(100 * Day)),
        };

        var manifests = new List<ManifestHeader> { OnDay(2, 1), OnDay(3, 50), OnDay(4, 99) };

        // A trim a day. By its own time run 2 would be due on day 121.
        long firstDay = 0;

        for (int day = 100; day <= 260 && firstDay is 0; day++)
        {
            var (bounds, end, _) = Decide(chain, manifests, At(day * Day), Ref);
            chain = chain with { SealedBefore = end.NewSealedBefore ?? chain.SealedBefore };

            if (bounds.Count > 0)
                firstDay = day;
        }

        (firstDay, chain.SealedBefore).ShouldBe((221, new BackupRunBound(4, At(100 * Day))));

        static ManifestHeader OnDay(long run, int day) => Header(run, run, At(day * Day), At(day * Day), Ref);
    }

    // D4. The warning is meant for a wrong clock, and so also for the time that is ignored because a clock was.
    [TestMethod]
    public void TrimmedThroughTimeThatIsIgnored_IsReported()
    {
        var chain = NewChain(Policy(TimeSpan.FromDays(1), Ref, TimeSpan.FromMinutes(5))) with
        {
            FirstRestorableRun = 1, AsOf = Reference(2), TrimmedThrough = new BackupRunBound(1, At(10_000 * Day)),
        };

        Decide(chain, [Header(2, 2, At(Day), At(Day), Ref)], At(2 * Day), Ref).End.IsTimeBeforeNewestRun.ShouldBeTrue();
    }

    // D2, for a chain that is closed. Nothing says which clock the time of the close is from either. The chain was closed at hour 100 by a system clock that was
    // 20 hours behind, and would be removed whole at hour 106 with a retention of a day.
    [TestMethod]
    public void CloseTimeOfTheSystemClock_IsDroppedByAChangeToAReferenceSource()
    {
        var chain = NewChain(Policy(TimeSpan.FromDays(1), Sys, TimeSpan.FromMinutes(5))) with
        {
            FirstRestorableRun = 1, AsOf = Reference(1), Closing = new BackupChainClosing(1, At(80 * Hour)),
        };

        var manifests = new List<ManifestHeader> { Header(1, 1, At(79 * Hour), At(79 * Hour), Sys) };
        chain = chain.WithPolicyValues(Policy(TimeSpan.FromDays(1), Ref, TimeSpan.FromMinutes(5)));
        chain.Closing.ShouldBe(new BackupChainClosing(1, null));

        // The trim records a new one, and the retention counts from that.
        var end = Decide(chain, manifests, At(106 * Hour), Ref).End;
        (end.IsChainExpired, end.NewCloseTime).ShouldBe((false, At(106 * Hour)));
    }

    // The documentation of the limits says that each can only make a backup expire later than it would without it. Not every run: run 1 was trimmed by the chain
    // and not by the service, so with the limits its time counts, that of run 2 does not, and that of run 4 does. Without them it is the other way round, and run
    // 3 waits for a run after 4. No validated time is less than a retention and the margins old, so nothing expires early in truth.
    [TestMethod]
    public void Fact_LimitsCanMakeARunExpireSooner()
    {
        static ManifestHeader NewRun(long run, double readTo, double sealedAt, BackupTimeValidation? by) => Header(run, run, At((long)(readTo * Hour)), At((long)(sealedAt * Hour)), by);

        var manifests = new List<ManifestHeader> { NewRun(1, 0, 0.5, Ref), NewRun(2, 0, 2, Ref), NewRun(3, 2, 2.5, null), NewRun(4, 1, 1.5, Ref) };
        var chain = NewChain(Policy(TimeSpan.FromDays(1), Ref, TimeSpan.FromHours(1))) with
        {
            FirstRestorableRun = 1, AsOf = Reference(3), TrimmedThrough = new BackupRunBound(1, At(0)),
        };

        var now = At((24 + 12) * Hour);
        GetLast(Decide(chain, manifests, now, Ref).Bounds, chain).ShouldBe(2);
        GetLast(Decide(chain, manifests, now, Ref, new BackupTrimLimits { TrimmedThroughRun = 0 }).Bounds, chain).ShouldBe(3);
    }

    // The tests of the slice pass without this: the time of a run is required for a closed chain as well.
    [TestMethod]
    public void MissingTimeOfReceivingARun_IsRefusedForAClosedChainToo()
    {
        var chain = NewChain(Policy(TimeSpan.FromDays(1), Ref, TimeSpan.FromMinutes(5))) with
        {
            FirstRestorableRun = 1, AsOf = Reference(1), Closing = new BackupChainClosing(1, At(Hour)),
        };

        var limits = new BackupTrimLimits { RequiresTimesOfReceiving = true, LowestCloseTime = At(Hour) };
        var decision = new BackupTrimDecision(chain, At(90 * Day), Ref, limits);
        Should.Throw<ArgumentException>(() => decision.Add(Header(1, 1, At(0), At(0), Ref), null));
    }

    private static string Text(IEnumerable<ManifestHeader> manifests) =>
        string.Join(" | ", manifests.Select(m => $"{m.FirstRun}-{m.LastRun} {m.Times.ReadTo:dd HH:mm:ss} {m.Times.SealedAt:dd HH:mm:ss} {m.Times.ValidatedBy?.ToString() ?? "none"}"));

    private sealed class World
    {
        private readonly Random _random;
        private readonly bool _isService;
        private readonly Dictionary<long, long> _seals = [];
        private readonly Dictionary<long, long> _reads = [];
        private readonly Dictionary<long, long> _received = [];
        private readonly HashSet<long> _gone = [];
        private BackupPolicy _policy;
        private BackupChainInfoFile _chain;
        private List<ManifestHeader> _manifests = [];
        private long _now = 100 * Day;
        private long _run;
        private long _ownTrimmed;
        private long _closed;
        private long _closeReceived;

        public World(int seed)
        {
            _random = new Random(seed);
            _isService = seed % 2 is 1;
            _policy = NextPolicy();
            _chain = NewChain(_policy);
        }

        public List<(string Kind, long Late)> Late { get; } = [];

        public List<string> Problems { get; } = [];

        public List<string> Log { get; } = [];

        public void Play()
        {
            double answers = _random.Next(4) switch { 0 => 0.1, 1 => 0.5, 2 => 0.9, _ => 1 };

            for (int step = 0; step < 60 && _run >= 0; step++)
            {
                _now += _random.Next(4) switch { 0 => _random.Next(1, 600), 1 => _random.Next(1, 7200), 2 => _random.Next(1, (int)Day), _ => _random.Next(1, 3 * (int)Day) };

                switch (_random.Next(20))
                {
                    case < 8 when _closed is 0:
                        Seal(answers);
                        break;
                    case < 10 when _closed is 0:
                        _policy = NextPolicy();
                        Log.Add($"{_now} policy {_policy.Retention} {_policy.TimeValidation} {_policy.AllowedClockOffset}");
                        break;
                    case 10 when _closed is 0 && step > 25:
                        Close(answers);
                        break;
                    case < 13:
                        Merge();
                        break;
                    default:
                        if (_chain.AsOf is not null)
                            Trim();
                        break;
                }
            }
        }

        // Asks for the span of a restore to a moment near the end of a run, by a clock of the database that is wrong by at most the margin. Gives how long after the
        // moment the last run that is left out finished reading, or null if the helper refuses.
        public (long TooLate, string Text)? Ask(Random random, bool isProposed, TimeSpan margin)
        {
            if (_chain.AsOf is null || _reads.Count is 0)
                return null;

            long moment = _reads[random.Next(1, _reads.Count + 1)] + random.Next(-7200, 3600);
            int most = (int)margin.TotalSeconds;
            long error = random.Next(3) switch { 0 => most, 1 => -most, _ => random.Next(-most, most + 1) };
            long? first = isProposed
                ? FindFirstRun(_chain, _manifests, At(moment + error), margin)
                : RestoreSpanFinder.Find(_chain, _manifests, At(moment + error), margin).Span?.FirstRun;

            if (first is null)
                return null;

            long latest = _reads.Where(r => r.Key < first).Select(r => r.Value).DefaultIfEmpty(0).Max();
            return (latest - moment, $"moment {moment}, clock of the database {error}, span from {first}, {_chain.TimeValidation} {_chain.AllowedClockOffset}, runs {string.Join(" | ", _reads.Where(r => r.Key < first && r.Value > moment).Select(r => $"{r.Key} read until {r.Value}"))}");
        }

        private BackupPolicy NextPolicy() => Policy(
            TimeSpan.FromDays(_random.Next(1, 12)), _random.Next(2) is 0 ? Ref : Sys, TimeSpan.FromSeconds(_random.Next(4) switch { 0 => 1, 1 => 300, 2 => 1800, _ => 3600 }));

        private long Error(bool isReference)
        {
            int offset = isReference ? (int)_chain.AllowedClockOffset.TotalSeconds : 0;
            return _random.Next(3) switch { 0 => -offset, 1 => offset, _ => _random.Next(-offset, offset + 1) };
        }

        private void WritePolicy()
        {
            if (_closed is 0)
                _chain = _chain.WithPolicyValues(_policy);
        }

        private void Seal(double answers)
        {
            WritePolicy();
            long previous = _seals.GetValueOrDefault(_run, _now - 100);
            _run++;
            _seals[_run] = _now;
            _received[_run] = _now + _random.Next(0, 30);
            long read = _now - Math.Min(_random.Next(3) switch { 0 => 0, 1 => 60, _ => 5000 }, _now - previous);
            _reads[_run] = read;
            bool isReference = _chain.TimeValidation is Ref;
            bool isValidated = !isReference || _random.NextDouble() < answers;
            long error = isValidated ? Error(isReference) : _random.Next(-100 * (int)Day, 100 * (int)Day);
            _manifests.Add(Header(_run, _run, At(read + error), At(_now + error), isValidated ? _chain.TimeValidation : null));
            Log.Add($"{_now} run {_run} read {_now - read} error {error} {(isValidated ? _chain.TimeValidation : null)}");

            if (_run > 3 && _random.Next(6) > 0)
                _chain = _chain with { AsOf = Reference(_run), FirstRestorableRun = _chain.FirstRestorableRun ?? _random.Next(1, 4) };
        }

        private void Close(double answers)
        {
            WritePolicy();
            bool isReference = _chain.TimeValidation is Ref;
            bool isValidated = !isReference || _random.NextDouble() < answers;
            long error = isValidated ? Error(isReference) : 0;
            _closed = _now;
            _closeReceived = _now + 5;
            _chain = _chain with { Closing = new BackupChainClosing(_chain.AsOf?.Run, isValidated ? At(_now + error) : null) };
            Log.Add($"{_now} close error {error} validated {isValidated}");
        }

        private void Merge()
        {
            foreach (var group in GetGroups(_chain, _manifests))
            {
                bool isInterrupted = _random.Next(3) is 0;
                _manifests = BackupTrimReviewModel.Merge(_manifests, group, _ => isInterrupted && _random.Next(2) is 0);
                Log.Add($"{_now} merge {group.FirstManifest}-{group.LastManifest} interrupted {isInterrupted}");
            }
        }

        private void Trim()
        {
            WritePolicy();
            var waiting = _seals.Where(s => !_gone.Contains(s.Key)).Select(s => s.Value).Append(_closed).Where(s => s > 0).ToList();

            // Often about when a run is due, with every sum of the margins.
            if (waiting.Count > 0 && _random.Next(4) > 0)
            {
                long offset = (long)_chain.AllowedClockOffset.TotalSeconds;
                long due = waiting[_random.Next(waiting.Count)] + (long)_chain.Retention.TotalSeconds + _random.Next(6) switch
                {
                    0 => 0,
                    1 => Hour,
                    2 => 2 * offset,
                    3 => Hour + offset,
                    4 => _random.Next((int)(4 * Hour)),
                    _ => -_random.Next((int)Hour),
                };

                _now = Math.Max(_now, due);
            }

            bool isReference = _chain.TimeValidation is Ref || _random.Next(3) is 0;
            long error = Error(isReference);
            var validatedBy = isReference ? Ref : Sys;
            var limits = BackupTrimLimits.None;

            if (_isService)
            {
                limits = new BackupTrimLimits
                {
                    TrimmedThroughRun = _ownTrimmed,
                    MinimumRetention = TimeSpan.FromDays(3),
                    RequiresTimesOfReceiving = true,
                    LowestCloseTime = _closed is 0 ? null : At(_closeReceived),
                };
            }

            var (bounds, end, _) = Decide(
                _chain, _manifests, At(_now + error), validatedBy, limits, m => !_isService ? null : At(_received.Where(r => r.Key <= m.LastRun).Max(r => r.Value)));

            Log.Add($"{_now} trim error {error} {validatedBy} by {_chain.TimeValidation}: {string.Join(", ", bounds)}; record {_chain.SealedBefore} -> {end.NewSealedBefore}; chain {end.IsChainExpired}");
            long retention = (long)_chain.Retention.TotalSeconds;

            if (_isService)
                retention = Math.Max(retention, 3 * Day);

            _manifests.RemoveAll(m => m.LastRun <= Math.Min(_chain.TrimmedThrough?.Run ?? 0, _isService ? _ownTrimmed : long.MaxValue));

            foreach (var manifest in bounds.Count is 0 ? [] : _manifests.Where(m => m.LastRun <= bounds[^1].Run).ToList())
            {
                foreach (long run in _seals.Keys.Where(r => r <= manifest.LastRun && _gone.Add(r)).ToList())
                    Check(_seals[run], $"run by {_manifests.First(m => m.LastRun >= manifest.LastRun).Times.ValidatedBy?.ToString() ?? "none"} under {_chain.TimeValidation}");

                if (manifest.LastRun > (_chain.TrimmedThrough?.Run ?? 0))
                    _chain = _chain with { TrimmedThrough = new BackupRunBound(manifest.LastRun, bounds.First(b => b.Run >= manifest.LastRun).Time) };

                // Between the two records of a service, and between them and the deletion.
                if (_random.Next(15) is 0)
                    return;

                _ownTrimmed = manifest.LastRun;

                if (_random.Next(15) is 0)
                    return;

                _manifests.Remove(manifest);
            }

            if (_random.Next(15) is 0)
                return;

            _chain = _chain with { SealedBefore = end.NewSealedBefore ?? _chain.SealedBefore };

            if (end.NewCloseTime is { } time)
                _chain = _chain with { Closing = new BackupChainClosing(_chain.Closing!.Value.Run, time) };

            if (end.IsChainExpired)
            {
                Check(_closed, $"chain under {_chain.TimeValidation}");
                _run = -1;
            }

            void Check(long since, string kind)
            {
                long late = _now - since - retention;
                Late.Add((kind, late));

                if (late < 0)
                    Problems.Add($"{_now} {kind} expires {-late} s early");
            }
        }
    }
}
