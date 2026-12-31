using System.Diagnostics;
using FulcrumFS.Backup;
using static FulcrumFS.BackupTrimReviewModel;

namespace FulcrumFS;

// The checks of the independent review of slice C3.
[PrefixTestClass]
public sealed class BackupTrimReviewTests
{
    // The review ran all of it, which takes several minutes. Set to 1 to do so.
    private const int Share = 20;

    public TestContext TestContext { get; set; } = null!;

    private static readonly ReviewHistoryOptions _reference = new() { SwitchesToSystem = false };

    [TestMethod]
    public void Histories_UnderAReferenceSource() => Play(40_000, _reference, "a reference source");

    // The system clock is wrong by up to 20 hours while the policy goes by it. Only what expires under the reference source is held against the truth.
    [TestMethod]
    public void Histories_FromTheSystemClockToAReferenceSource() => Play(
        40_000,
        _reference with { StartsWithSystem = true, SystemClockError = 72_000, ChecksOnlyUnderReference = true },
        "from a system clock that is wrong to a reference source");

    [TestMethod]
    public void Histories_UnderAnExactSystemClock() => Play(
        20_000, new() { StartsWithSystem = true, SwitchesToReference = false, SwitchesToSystem = false }, "a system clock that is right");

    // Back and forth between the clocks, with offsets that become shorter and longer: gap 2.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Histories_WithEveryChange(bool startsWithSystem) => Play(
        40_000, new() { StartsWithSystem = startsWithSystem, LeavesAnyMember = true }, "every change, the system clock right");

    // Gap 1: back and forth as well, with a system clock that is wrong.
    [TestMethod]
    public void Histories_WithEveryChange_AndASystemClockThatIsWrong() => Play(
        40_000,
        new() { StartsWithSystem = true, SystemClockError = 72_000, ChecksOnlyUnderReference = true, LeavesAnyMember = true },
        "every change, the system clock wrong");

    [TestMethod]
    public void Histories_WithAnyLeftoverOfAMerge() => Play(40_000, _reference with { LeavesAnyMember = true, Steps = 60 }, "any leftover of a merge");

    // The same runs in two chains that are trimmed at the same times. One is merged as well, and its runs never expire before those of the other.
    [TestMethod]
    public void ChainThatIsMerged_ExpiresNoEarlierThanItsTwin()
    {
        long trims = 0, merges = 0, later = 0;

        Parallel.For(0, 40_000 / Share, seed =>
        {
            var random = new Random(seed);
            var (start, runs) = RandomDays(random);
            var chains = new[] { start, start };
            var lists = new[] { runs, runs };
            long hour = 24 * 12;

            for (int i = 0; i < 40; i++)
            {
                hour += random.Next(1, 30);
                var now = At(hour * 3600);
                var validation = random.Next(8) is 0 ? Sys : Ref;
                var retention = TimeSpan.FromDays(random.Next(1, 30));

                for (int c = 0; c < 2; c++)
                {
                    var chain = chains[c].WithPolicyValues(Policy(retention, validation, TimeSpan.FromSeconds(1)));
                    var (bounds, end, _) = Decide(chain, lists[c], now, validation);

                    if (bounds.Count > 0)
                    {
                        chain = chain with { TrimmedThrough = bounds[^1] };
                        lists[c] = [.. lists[c].Where(m => m.LastRun > bounds[^1].Run)];
                    }

                    chains[c] = chain with { SealedBefore = end.NewSealedBefore ?? chain.SealedBefore };
                }

                Interlocked.Increment(ref trims);
                long plain = chains[0].TrimmedThrough?.Run ?? 0, merged = chains[1].TrimmedThrough?.Run ?? 0;

                if (merged > plain)
                    throw new InvalidOperationException($"seed {seed}, trim {i} at {now:u}: the merged chain is trimmed through {merged}, its twin through {plain}");

                if (merged < plain)
                    Interlocked.Increment(ref later);

                foreach (var group in random.Next(2) is 0 ? GetGroups(chains[1], lists[1]) : [])
                {
                    lists[1] = Merge(lists[1], group);
                    Interlocked.Increment(ref merges);
                }
            }
        });

        TestContext.WriteLine($"{trims} trims of two chains, {merges} merges, {later} trims after which the merged chain was behind");
    }

    private void Play(int count, ReviewHistoryOptions options, string name)
    {
        long expiries = 0, trims = 0, merges = 0, early = long.MinValue;
        var bad = new List<BackupTrimReviewHistory>();
        var days = new SortedDictionary<int, int>();

        count /= Share;

        for (int seed = 0; seed < count; seed++)
        {
            var history = new BackupTrimReviewHistory(seed, options);
            history.Play();
            int retention = (int)history.Chain.Retention.TotalDays;
            int taken = history.Clear(60);
            int over = taken is int.MaxValue ? taken : taken - (2 * retention);
            days[Math.Max(over, -3)] = days.GetValueOrDefault(Math.Max(over, -3)) + 1;

            expiries += history.Expiries;
            trims += history.Trims;
            merges += history.MergedGroups;
            early = Math.Max(early, history.LargestEarly);

            if (taken is int.MaxValue)
                history.Problems.Add("NEVER cleared");

            if (history.Problems.Count > 0)
                bad.Add(history);
        }

        string text = $"{name}: {count} histories, {trims} trims, {expiries} expiries, {merges} merges, the earliest expiry {-early} s after it was due, " +
            $"bad {bad.Count} (seeds {string.Join(" ", bad.Take(5).Select(b => b.Seed))}), days over twice the retention {string.Join(" ", days.Select(d => $"{d.Key}:{d.Value}"))}";

        TestContext.WriteLine(text);

        bad.Count.ShouldBe(0, text + "\n" + (bad.Count is 0 ? null : bad.MinBy(b => b.Log.Count)!.Describe()));
    }

    // Every chain of up to four runs: each not validated, validated by the reference source or by the system clock, with one of four times; every record, every
    // run trimmed through, a run that is ahead of chain.info, every current time and both policies. What the decision says is what the plan's rules say.
    [TestMethod]
    public void EverySmallChain_IsDecidedByThePlansRules()
    {
        const int Times = 4;
        BackupTimeValidation?[] validations = [null, Ref, Sys];
        long cases = 0, expiries = 0, records = 0;

        for (int count = 0; count <= 4; count++)
        {
            int kinds = validations.Length * Times;
            int lists = (int)Math.Pow(kinds, count);

            Parallel.For(0, lists, code =>
            {
                if (count is 4 && code % (Share + 1) is not 0 && Share > 1)
                    return;

                var manifests = new List<ManifestHeader>();

                for (int run = 1, rest = code; run <= count; run++, rest /= kinds)
                {
                    var time = At((((rest % kinds) / validations.Length) * 2 * 3600) + (100 * 24 * 3600));
                    manifests.Add(Header(run, run, time, time.AddMinutes(30), validations[(rest % kinds) % validations.Length]));
                }

                long localCases = 0, localExpiries = 0, localRecords = 0;

                foreach (var validation in new[] { Ref, Sys })
                {
                    var policy = Policy(TimeSpan.FromDays(1), validation, TimeSpan.FromMinutes(15));
                    for (int trimmed = 0; trimmed <= Math.Min(count, 2); trimmed++)
                    {
                        for (int record = 0; record <= (count + 1) * 2; record++)
                        {
                            foreach (int ahead in count > 1 ? new[] { 0, 1 } : [0])
                            {
                                var chain = NewChain(policy) with
                                {
                                    FirstRestorableRun = 1,
                                    AsOf = Reference(Math.Max(1, count - ahead)),
                                    TrimmedThrough = trimmed is 0 || trimmed > count - ahead ? null : new BackupRunBound(trimmed, At((100 * 24 * 3600) + 3600)),
                                    SealedBefore = record is 0 ? null : new BackupRunBound(((record - 1) / 2) + 1, At((100 * 24 * 3600) + ((record % 2) * 3 * 3600) + 1800)),
                                };

                                // The times at which a time of the runs is due: with the margin of a reference source, and with none, which only the system
                                // clock has.
                                for (int now = 0; now <= (Times * 2) + 1; now++)
                                {
                                    var margin = TimeSpan.FromHours(now % 2) + (validation is Ref ? policy.AllowedClockOffset : TimeSpan.Zero);
                                    var time = At((100 * 24 * 3600) + ((now / 2) * 2 * 3600)).AddMinutes(30).AddDays(1) + margin;
                                    var (bounds, end, _) = Decide(chain, manifests, time, validation);
                                    long expected = GetExpiredThrough(chain, manifests, time);
                                    localCases++;

                                    if (GetLast(bounds, chain) != expected)
                                        throw new InvalidOperationException($"{string.Join(" | ", manifests.Select(m => m.Times))} {chain} now {time:u}: {expected}, and not {GetLast(bounds, chain)}");

                                    if (expected > (chain.TrimmedThrough?.Run ?? 0))
                                        localExpiries++;

                                    // Item 38: a record is written only if the newest run has no effective time, and never over one that a run still needs.
                                    var effective = GetEffectiveTimes(chain, manifests, time);

                                    if (end.NewSealedBefore is { } written)
                                    {
                                        localRecords++;
                                        (count is 0 ? null : effective[^1]).ShouldBeNull();
                                        written.Run.ShouldBe(Math.Max(count, 1));
                                        written.Time.ShouldBe(time);

                                        if (chain.SealedBefore is { } old)
                                        {
                                            // The runs that lose the old record had expired already, or got nothing from it.
                                            var without = GetEffectiveTimes(chain with { SealedBefore = null }, manifests, time);
                                            for (int i = 0; i < count; i++)
                                                (manifests[i].LastRun <= expected || manifests[i].LastRun > old.Run || effective[i] == without[i]).ShouldBeTrue();
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                Interlocked.Add(ref cases, localCases);
                Interlocked.Add(ref expiries, localExpiries);
                Interlocked.Add(ref records, localRecords);
            });
        }

        TestContext.WriteLine($"{cases} decisions, {expiries} with an expiry, {records} with a new record");
    }

    [TestMethod]
    public void SpanFinder_IsAsBeforeTheMove()
    {
        long cases = 0, spans = 0, stepped = 0;

        Parallel.For(0, 1_500_000 / Share, seed =>
        {
            var random = new Random(seed);
            var (chain, manifests) = RandomChain(random, random.Next(2) is 0 ? 3 : 40);

            for (int i = 0; i < 3; i++)
            {
                var point = At(random.Next(0, 45) * 1800);
                var margin = TimeSpan.FromMinutes(random.Next(3) * 30);
                var expected = BackupTrimReviewOldSpanFinder.Find(chain, manifests, point, margin);
                var actual = RestoreSpanFinder.Find(chain, manifests, point, margin);

                // The old helper did not report holes, so those are left out of the comparison.
                if (actual with { Holes = expected.Holes } != expected)
                    throw new InvalidOperationException($"seed {seed}: {expected} and now {actual}");

                Interlocked.Increment(ref cases);

                if (actual.Span is not null)
                    Interlocked.Increment(ref spans);

                if (actual.SteppedOver.Length > 0)
                    Interlocked.Increment(ref stepped);
            }
        });

        TestContext.WriteLine($"{cases} calls, {spans} with a span, {stepped} with runs that were stepped over");
    }

    // A decision with limits expires nothing that the same one without them keeps, unless the trimmed-through run is lower with them, which can change the times
    // that count (see Fact_LimitsCanMakeARunExpireSooner). A closed chain never expires sooner.
    [TestMethod]
    public void Limits_OnlyDelay()
    {
        long cases = 0, expiries = 0, delayed = 0, chains = 0;
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();

        Parallel.For(0, 1_500_000 / Share, seed =>
        {
            var random = new Random(seed);
            var (chain, manifests) = RandomChain(random, 40);

            if (random.Next(3) is 0)
                chain = chain with { Closing = new BackupChainClosing(chain.AsOf?.Run, random.Next(4) is 0 ? null : At(random.Next(0, 45) * 1800)) };

            var now = At((24 * 3600) + (random.Next(0, 60) * 1800));
            var limits = new BackupTrimLimits
            {
                MinimumRetention = TimeSpan.FromHours(random.Next(20, 30)),
                TrimmedThroughRun = random.Next(2) is 0 ? null : random.Next(0, 9),
                LowestCloseTime = random.Next(2) is 0 ? null : At(random.Next(0, 45) * 1800),
            };

            bool hasLowest = random.Next(2) is 0;
            var lowest = manifests.ToDictionary(m => m.LastRun, _ => random.Next(3) is 0 ? (DateTime?)null : At(random.Next(0, 45) * 1800));
            bool IsDamaged(long run) => (seed + run) % 23 is 0;

            var plain = Decide(chain, manifests, now, chain.TimeValidation, isDamaged: IsDamaged);
            var limited = Decide(chain, manifests, now, chain.TimeValidation, limits, m => hasLowest ? lowest[m.LastRun] : null, IsDamaged);

            Interlocked.Increment(ref cases);
            long plainRun = GetLast(plain.Bounds, chain), limitedRun = limited.Bounds.Count is 0 ? 0 : limited.Bounds[^1].Run;

            if ((limitedRun > plainRun && limited.Decision.TrimmedThroughRun == plain.Decision.TrimmedThroughRun) || (limited.End.IsChainExpired && !plain.End.IsChainExpired))
                failures[seed] = $"seed {seed}: without limits {plainRun}, {plain.End}; with {limits} {limitedRun}, {limited.End}; now {now:u} {chain} " +
                    string.Join(" | ", manifests.Select(m => $"{m.FirstRun}-{m.LastRun} {m.Times.ReadTo:u} {m.Times.SealedAt:u} {m.Times.ValidatedBy}"));

            // Nothing goes before its own time of receiving and the minimum are over.
            var cutoff = now - limits.MinimumRetention;

            if (hasLowest && manifests.Any(m => m.LastRun > limited.Decision.TrimmedThroughRun && m.LastRun <= limitedRun && lowest[m.LastRun] > cutoff))
                throw new InvalidOperationException($"seed {seed}: a run expired that was received too late");

            if (limitedRun > 0)
                Interlocked.Increment(ref expiries);

            if (limitedRun < plainRun)
                Interlocked.Increment(ref delayed);

            if (plain.End.IsChainExpired)
                Interlocked.Increment(ref chains);
        });

        string text = $"{cases} pairs, {expiries} with an expiry under limits, {delayed} delayed, {chains} closed chains that had aged out, {failures.Count} sooner";
        TestContext.WriteLine(text);
        failures.Count.ShouldBe(0, text + "\n" + failures.Values.MinBy(f => f.Length));
    }

    // Chains of several runs a day for two weeks, with every kind of time. Each merge that the decision makes is compared with the chain before it, for both
    // policies, runs that follow, and restore points and current times at each time of the chain.
    [TestMethod]
    [DataRow(nameof(LeftoverMode.None))]
    [DataRow(nameof(LeftoverMode.Oldest))]
    [DataRow(nameof(LeftoverMode.Any))]
    public void Merges_ChangeNoAnswer(string leftoverMode)
    {
        var mode = Enum.Parse<LeftoverMode>(leftoverMode);
        long merges = 0, leftovers = 0;
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();

        Parallel.For(0, 15_000 / Share, seed =>
        {
            var random = new Random(seed);
            var (chain, manifests) = RandomDays(random);

            for (int round = 0; round < 2; round++)
            {
                var groups = GetGroups(chain, manifests);

                foreach (var group in groups)
                {
                    // None: the merge was completed. Oldest: it was interrupted while it deleted its members from the newest to the oldest. Any: in any order.
                    bool keeps = mode is not LeftoverMode.None && random.Next(3) is 0;
                    long keptThrough = random.NextInt64(group.FirstManifest, group.LastManifest);
                    var after = Merge(manifests, group, r => keeps && (mode is LeftoverMode.Oldest ? r <= keptThrough : random.Next(2) is 0));

                    if (BackupTrimReviewHistory.CompareMerge(chain, manifests, after) is { } problem)
                    {
                        failures[seed] = $"seed {seed} {group}: {problem}\nleft: {string.Join(' ', after.Select(m => $"{m.FirstRun}-{m.LastRun}"))}\n{chain}\n" +
                            string.Join('\n', manifests.Select(m => $"{m.FirstRun}-{m.LastRun} {m.Times.ReadTo:u} {m.Times.SealedAt:u} {m.Times.ValidatedBy}"));

                        return;
                    }

                    if (after.Count > manifests.Count - group.Count + 1)
                        Interlocked.Increment(ref leftovers);

                    manifests = after;
                    Interlocked.Increment(ref merges);
                }
            }

            if (mode is LeftoverMode.Any)
                return;

            // What was left of an interrupted merge is merged with it, and then there is nothing more to do.
            // A second pass can join two merged manifests, since the last member alone says which clock the times of one are from.
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var group in GetGroups(chain, manifests))
                    manifests = Merge(manifests, group);
            }

            if (GetGroups(chain, manifests).Count > 0 || manifests.Any(m => manifests.Any(o => o != m && o.FirstRun <= m.FirstRun && o.LastRun >= m.LastRun)))
                throw new InvalidOperationException($"seed {seed}: something is left to merge, or a leftover stays");
        });

        string text = $"{mode}: {merges} merges, {leftovers} interrupted, {failures.Count} chains with another answer";
        TestContext.WriteLine(text);
        failures.Count.ShouldBe(0, text + "\n" + failures.Values.MinBy(f => f.Length));
    }

    private enum LeftoverMode
    {
        None,
        Oldest,
        Any,
    }

    private static (BackupChainInfoFile Chain, List<ManifestHeader> Manifests) RandomChain(Random random, int times)
    {
        var manifests = new List<ManifestHeader>();
        long run = 0;

        for (int count = random.Next(0, 8), i = 0; i < count; i++)
        {
            long first = run + random.Next(1, 3), last = first + (random.Next(5) is 0 ? 2 : 0);

            // One in a few is what an interrupted merge left: the next covers its runs as well.
            if (i > 0 && random.Next(6) is 0)
                first = Math.Max(1, run - 1);

            long read = random.Next(4) is 0 ? random.Next(0, times) : Math.Min(times, i * times / 8);
            manifests.Add(Header(first, last, At(read * 1800), At((read + random.Next(0, 3)) * 1800), random.Next(4) switch { 0 => null, 1 => Sys, _ => Ref }));
            run = last;
        }

        var policy = Policy(TimeSpan.FromDays(1), random.Next(2) is 0 ? Ref : Sys, TimeSpan.FromMinutes(random.Next(1, 3) * 15));
        long asOf = Math.Max(1, run - random.Next(0, 2) + random.Next(0, 2));

        var chain = NewChain(policy) with
        {
            FirstRestorableRun = random.Next(1, 4),
            AsOf = Reference(asOf),
            TrimmedThrough = random.Next(3) is 0 ? new BackupRunBound(random.Next(1, (int)asOf + 1), At(random.Next(0, times) * 1800)) : null,
            SealedBefore = random.Next(2) is 0 ? new BackupRunBound(random.Next(1, (int)run + 3), At(random.Next(0, times + 5) * 1800)) : null,
        };

        return (random.Next(30) is 0 ? chain with { AsOf = null, FirstRestorableRun = null, TrimmedThrough = null } : chain, manifests);
    }

    private static (BackupChainInfoFile Chain, List<ManifestHeader> Manifests) RandomDays(Random random)
    {
        var manifests = new List<ManifestHeader>();
        int count = random.Next(3, 14);
        int style = random.Next(4);
        long time = 0;

        for (int run = 1; run <= count; run++)
        {
            time += random.Next(1, 14) * 3600;
            long error = random.Next(5) is 0 ? random.Next(-20, 20) * 3600 : 0;
            BackupTimeValidation? validatedBy = style switch
            {
                0 => random.Next(2) is 0 ? null : Ref,
                1 => random.Next(2) is 0 ? Sys : Ref,
                _ => random.Next(3) switch { 0 => null, 1 => Sys, _ => Ref },
            };

            long read = Math.Max(0, time + error);
            manifests.Add(Header(run, run, At(read), At(read + random.Next(0, 2 * 3600)), validatedBy));
        }

        manifests.Add(Header(count + 1, count + 1, At(time + (20 * 24 * 3600)), At(time + (20 * 24 * 3600)), random.Next(2) is 0 ? null : Ref));
        var policy = Policy(TimeSpan.FromDays(1), Ref, TimeSpan.FromSeconds(1));

        var chain = NewChain(policy) with
        {
            FirstRestorableRun = random.Next(1, 7),
            AsOf = Reference(count + random.Next(0, 2)),
            TrimmedThrough = random.Next(3) is 0 ? new BackupRunBound(random.Next(1, 3), At(random.Next(0, 24) * 3600)) : null,
            SealedBefore = random.Next(2) is 0 ? new BackupRunBound(random.Next(1, count + 2), At(random.Next(0, 24 * 25) * 3600)) : null,
        };

        return (chain, manifests);
    }
}
