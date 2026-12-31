using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// The decisions of a trim and of a merge against a world in which the true times are known: a repository seals runs with a clock that is wrong by an error that
// changes, validated or not, and a chain of it is trimmed and merged by the same clock. Nothing in the world is taken from the code under test but its answers.
[PrefixTestClass]
public sealed class BackupTrimModelTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;
    private const BackupTimeValidation ReferenceSource = BackupTimeValidation.ReferenceSource;

    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    // Four runs, each an hour or thirty after the one before it, and each with a clock that is right, behind or ahead by all that is allowed, or not validated
    // and far behind. The chain is trimmed half an hour after every run and every seven hours after the last, by clocks of the same kinds, until nothing is
    // left.
    [TestMethod]
    public void EveryHistoryOfFourRuns_ExpiresNothingTooEarly_AndEverythingInTheEnd()
    {
        const int Runs = 4;

        double?[] errors = [0, -1, 1, null];
        double?[][] trimErrors = [[-1], [1], [1, -1], [null, 1], [0]];
        int histories = 0;
        int trims = 0;

        for (int arrangement = 0; arrangement < 1 << (3 * Runs); arrangement++)
        {
            foreach (double?[] pattern in trimErrors)
            {
                var world = new World(ReferenceSource, _day, _hour);
                int trim = 0;

                for (int run = 0; run < Runs; run++)
                {
                    int choice = (arrangement >> (3 * run)) & 7;
                    double? error = errors[choice & 3];

                    world.Advance(choice > 3 ? TimeSpan.FromHours(30) : _hour);
                    world.Seal(TimeSpan.FromHours(error ?? -100), error is null ? null : ReferenceSource);
                    world.Advance(_hour / 2);
                    TrimNext();
                }

                for (int i = 0; i < 14; i++)
                {
                    world.Advance(7 * _hour);
                    TrimNext();
                }

                world.Manifests.Count.ShouldBe(0, $"arrangement {arrangement}, trims {string.Join(",", pattern)}");
                histories++;

                void TrimNext()
                {
                    double? error = pattern[trim++ % pattern.Length];
                    world.Trim(TimeSpan.FromHours(error ?? 100), error is null ? null : ReferenceSource);
                    trims++;
                }
            }
        }

        (histories, trims).ShouldBe((4096 * 5, 4096 * 5 * 18));
    }

    // Longer histories: clocks that wander, sources that answer seldom or never, trims that are interrupted, manifests that are merged, a base that completed
    // late, manifests ahead of chain.info, merges that are interrupted, and policies that change: the retention, the allowed offset and what the times are
    // validated against, with a system clock that is right or wrong while the policy goes by it.
    [TestMethod]
    public void RandomHistories_ExpireNothingTooEarly_AndNothingMuchTooLate()
    {
        const int Histories = 300;

        int runs = 0;
        int trims = 0;
        int merges = 0;
        int records = 0;
        int inTruth = 0;

        for (int seed = 0; seed < Histories; seed++)
        {
            var random = new Random(seed);
            bool isChanging = seed % 5 is 3 or 4;
            bool isWrong = seed % 5 is 4;
            bool isHonest = seed % 5 is 2;
            var world = new World(isHonest ? SystemClock : ReferenceSource, random.Next(1, 14) * _day, random.Next(1, 60) * TimeSpan.FromMinutes(1))
            {
                Name = $"seed {seed}",
                Random = random,
                IsClockTrusted = !isWrong,
            };

            double answers = random.Next(4) switch { 0 => 1, 1 => 0.8, 2 => 0.1, _ => 0 };
            int count = random.Next(20, 140);

            for (int run = 0; run < count; run++)
            {
                world.Advance(TimeSpan.FromMinutes(random.Next(15, random.Next(16, 900))));
                Seal(world, random, isWrong, answers);

                if (random.Next(5) is 0)
                    MaintainChain();

                if (isChanging && random.Next(20) is 0)
                    world.SetPolicy(random.Next(2) is 0 ? SystemClock : ReferenceSource, random.Next(1, 14) * _day, TimeSpan.FromSeconds(random.Next(1, 3601)));
            }

            runs += count;

            // The repository is idle from here on. Whatever is left expires within two retentions, by the times of the runs or by the record.
            if (!isWrong)
            {
                world.CompleteApply();
                var end = world.Now + (2 * world.Retention) + (4 * _day);

                while (world.Now < end)
                {
                    world.Advance(_day);
                    Trim(world, random, isWrong, 1);
                }

                world.Manifests.Count.ShouldBe(0, world.Name);
            }

            trims += world.Trims;
            merges += world.Merges;
            records += world.Records;
            inTruth += world.RunsCheckedAgainstTheTruth;

            void MaintainChain()
            {
                if (random.Next(2) is 0)
                    world.CompleteApply();

                Trim(world, random, isWrong, 0.9);

                if (random.Next(2) is 0)
                    world.Merge();
            }
        }

        Console.WriteLine($"{Histories} histories, {runs} runs, {trims} trims, {merges} merges, {records} records, {inTruth} runs expired against the truth");
        Math.Min(merges, records).ShouldBeGreaterThan(200);
        inTruth.ShouldBeGreaterThan(10_000);

        static void Seal(World world, Random random, bool isWrong, double answers)
        {
            if (world.Chain.TimeValidation is SystemClock)
            {
                world.Seal(isWrong ? TimeSpan.FromHours(random.Next(-200, 200)) : TimeSpan.Zero, SystemClock);
                return;
            }

            bool isValidated = random.NextDouble() < answers;
            world.Seal(isValidated ? RandomError(world, random) : TimeSpan.FromHours(random.Next(-1000, 1000)), isValidated ? ReferenceSource : null);
        }

        static void Trim(World world, Random random, bool isWrong, double answers)
        {
            bool isValidated = random.NextDouble() < answers;

            if (world.Chain.TimeValidation is SystemClock)
                world.Trim(isWrong ? TimeSpan.FromHours(random.Next(-200, 200)) : TimeSpan.Zero, SystemClock);
            else
                world.Trim(isValidated ? RandomError(world, random) : TimeSpan.FromDays(random.Next(1000)), isValidated ? ReferenceSource : null);
        }

        // The whole of what is allowed, half of the time.
        static TimeSpan RandomError(World world, Random random)
        {
            return random.Next(4) switch { 0 => -world.Offset, 1 => world.Offset, _ => ((random.NextDouble() * 2) - 1) * world.Offset };
        }
    }

    // A process that lives for one run seals before the source has answered, so no run ever has a validated time. The record alone lets the runs expire, and
    // must not be a new one at every trim.
    [TestMethod]
    [DataRow(1)]
    [DataRow(30)]
    public void RunsThatAreNeverValidated_ExpireAllTheSame(int retentionInDays)
    {
        var world = new World(ReferenceSource, retentionInDays * _day, TimeSpan.FromMinutes(5));
        var longest = TimeSpan.Zero;

        for (int i = 0; i < 600; i++)
        {
            world.Advance(8 * _hour);
            world.Seal(TimeSpan.Zero, null);
            world.Trim(TimeSpan.Zero, ReferenceSource);
            world.Merge();

            if (world.Now - world.OldestSeal is var age && age > longest)
                longest = age;
        }

        // One retention for the runs that the record names, and one more for those that came after it was written, with a trim and a merged day of delay.
        longest.ShouldBeGreaterThan(world.Retention);
        longest.ShouldBeLessThan((2 * world.Retention) + (2 * _day));
    }

    // The world and the chain in it.
    private sealed class World
    {
        // The true times of the runs, and the chain as its files would say it.
        private readonly Dictionary<long, (DateTime ReadTo, DateTime SealedAt)> _truth = [];
        private long _newestRun;

        public World(BackupTimeValidation validation, TimeSpan retention, TimeSpan offset)
        {
            Offset = offset;
            Chain = Chain(1).WithPolicyValues(Policy(validation, retention));
            Chain = Chain with { AsOf = null, FirstRestorableRun = null };
        }

        public string Name { get; init; } = "the world";

        public Random? Random { get; init; }

        // Whether a clock is right to within the offset whenever it is validated, also as the system clock.
        public bool IsClockTrusted { get; init; } = true;

        public DateTime Now { get; private set; } = Hour(0);

        public TimeSpan Offset { get; private set; }

        public TimeSpan Retention => Chain.Retention;

        public BackupChainInfoFile Chain { get; private set; }

        public List<ManifestHeader> Manifests { get; private set; } = [];

        public DateTime OldestSeal => Manifests.Count is 0 ? Now : _truth[Manifests[0].FirstRun].SealedAt;

        public int Trims { get; private set; }

        public int Merges { get; private set; }

        public int Records { get; private set; }

        public int RunsCheckedAgainstTheTruth { get; private set; }

        public void Advance(TimeSpan time) => Now += time;

        // A run that has read for ten minutes and seals five minutes after that.
        public void Seal(TimeSpan error, BackupTimeValidation? validatedBy)
        {
            CompleteApply();

            var readTo = Now.AddMinutes(-5);
            var previous = _newestRun is 0 ? (ChangeSetReference?)null : Reference(_newestRun);
            _newestRun += Random?.Next(8) is 0 ? 2 : 1;
            _truth.Add(_newestRun, (readTo, Now));

            var times = new BackupRunTimes(readTo.AddMinutes(-10) + error, readTo + error, Now + error, validatedBy);
            Manifests.Add(new ManifestHeader(ChainId, Reference(_newestRun), _newestRun, previous, times));

            // Now and then an apply ends between its manifest and chain.info. The base completes at the first run, and more runs may have sealed meanwhile.
            if (Chain.AsOf is null || Random?.Next(4) is not 0)
                CompleteApply();
        }

        public void CompleteApply()
        {
            if (_newestRun is not 0)
                Chain = Chain with { AsOf = Reference(_newestRun), FirstRestorableRun = Chain.FirstRestorableRun ?? 2 + (Random?.Next(12) ?? 0) };
        }

        public void SetPolicy(BackupTimeValidation validation, TimeSpan retention, TimeSpan offset)
        {
            Offset = offset;
            Chain = Chain.WithPolicyValues(Policy(validation, retention));
        }

        public void Trim(TimeSpan error, BackupTimeValidation? validatedBy)
        {
            Trims++;
            var clock = Now + error;
            var decision = new BackupTrimDecision(Chain, clock, validatedBy, BackupTrimLimits.None);
            var expired = new List<(ManifestHeader Manifest, DateTime Time)>();
            int waiting = 0;

            foreach (var manifest in Manifests)
            {
                bool wasDecided = decision.IsDecided;
                var bound = decision.Add(manifest, null);
                waiting++;
                Use(bound);
                (wasDecided && bound is not null).ShouldBeFalse(Name);
            }

            var end = decision.Complete();
            Use(end.Expired);

            var (expectedCount, expectedRecord) = TrimByDefinition(clock, validatedBy);
            expired.Count.ShouldBe(expectedCount, Name);
            (end.NewSealedBefore is not null).ShouldBe(expectedRecord, Name);

            foreach (var (manifest, time) in expired)
                CheckAgainstTheTruth(manifest, time);

            CheckLimits(clock, validatedBy, expired.Count is 0 ? 0 : expired[^1].Manifest.LastRun);

            // The chain says for each manifest that it was trimmed, and a trim can end after any of them.
            bool isInterrupted = Random?.Next(5) is 0;

            foreach (var (manifest, time) in expired.Take(isInterrupted ? Random!.Next(expired.Count + 1) : expired.Count))
            {
                Chain = Chain with { TrimmedThrough = new BackupRunBound(manifest.LastRun, time) };
                Manifests.Remove(manifest);
            }

            if (!isInterrupted && end.NewSealedBefore is { } record)
            {
                Records++;
                Chain = Chain with { SealedBefore = record };
            }

            void Use(BackupRunBound? bound)
            {
                if (bound is not { } b)
                    return;

                foreach (var manifest in Manifests.Take(waiting).Skip(expired.Count).TakeWhile(m => m.LastRun <= b.Run).ToList())
                    expired.Add((manifest, b.Time));

                expired[^1].Manifest.LastRun.ShouldBe(b.Run, Name);
            }
        }

        public void Merge()
        {
            if (Manifests.Count is 0)
                return;

            var decision = new BackupMergeDecision(Chain, Manifests[^1]);
            var groups = Manifests.SelectMany(m => decision.Add(m)).ToList();
            groups.AddRange(decision.Complete());

            var before = Manifests;

            foreach (var group in groups)
            {
                Merges++;
                int first = Manifests.FindIndex(m => m.LastRun == group.FirstManifest);
                int last = Manifests.FindIndex(m => m.LastRun == group.LastManifest);
                var members = Manifests[first..(last + 1)];

                members.Count.ShouldBe(group.Count, Name);
                members.Select(m => m.Times.SealedAt.Date).Distinct().Count().ShouldBe(1, Name);
                members[^1].LastRun.ShouldBeLessThanOrEqualTo(Chain.AsOf!.Value.Run, Name);
                (before[^1].Times.SealedAt - members[^1].Times.SealedAt).ShouldBeGreaterThan(7 * _day, Name);
                (members.Min(m => m.FirstRun) < Chain.FirstRestorableRun && members[^1].LastRun >= Chain.FirstRestorableRun).ShouldBeFalse(Name);

                // A merge that is interrupted leaves some of the members beside the merged manifest, whichever they are.
                bool isInterrupted = Random?.Next(3) is 0;
                var left = members[..^1].Where(_ => isInterrupted && Random!.Next(2) is 0);

                var oldest = members.MinBy(m => m.FirstRun)!;
                var merged = new ManifestHeader(ChainId, members[^1].Newest, oldest.FirstRun, oldest.Previous, members[^1].Times);
                Manifests = [.. Manifests[..first], .. left, merged, .. Manifests[(last + 1)..]];
            }

            if (groups.Count is 0)
                return;

            // The times that count are among those that counted, by either rule.
            foreach (bool countsSystemClock in (bool[])[false, true])
                TimesByDefinition(Manifests, countsSystemClock).Except(TimesByDefinition(before, countsSystemClock)).ShouldBeEmpty(Name);

            // Nothing expires earlier, under either policy, at any time that makes a difference. The members are of one day, so nothing expires more than a day
            // later, or an hour more under the system clock, where the times of a reference source alone have a margin.
            foreach (var validation in (BackupTimeValidation[])[SystemClock, ReferenceSource])
            {
                var chain = Chain.WithPolicyValues(Policy(validation, Retention));

                foreach (var (manifest, margin) in before.SelectMany(m => new[] { (m, TimeSpan.Zero), (m, _hour) }))
                {
                    var time = manifest.Times.SealedAt + Retention + margin + (validation is SystemClock ? TimeSpan.Zero : Offset);
                    long expired = GetExpiredRun(chain, before, time);
                    GetExpiredRun(chain, Manifests, time).ShouldBeLessThanOrEqualTo(expired, Name);

                    // Unless a time that a wrong clock left in the future comes to count meanwhile.
                    if (!(Chain.TrimmedThrough?.Time > time))
                        GetExpiredRun(chain, Manifests, time + _day + _hour).ShouldBeGreaterThanOrEqualTo(expired, Name);
                }
            }

            // And no span of a restore is narrower, nor wider than for a restore point a day before, and the hour that a time can have as its margin.
            foreach (var restorePoint in before.SelectMany(m => new[] { m.Times.ReadTo, m.Times.ReadTo + _hour }))
            {
                var old = RestoreSpanFinder.Find(Chain, before, restorePoint, TimeSpan.Zero);
                var now = RestoreSpanFinder.Find(Chain, Manifests, restorePoint, TimeSpan.Zero);

                now.Problem.ShouldBe(old.Problem, Name);

                if (old.Span is not { } span)
                    continue;

                now.Span!.Value.LastRun.ShouldBe(span.LastRun, Name);
                now.Span.Value.FirstRun.ShouldBeLessThanOrEqualTo(span.FirstRun, Name);

                if (RestoreSpanFinder.Find(Chain, before, restorePoint - _day - _hour, TimeSpan.Zero).Span is { } widest)
                    now.Span.Value.FirstRun.ShouldBeGreaterThanOrEqualTo(widest.FirstRun, Name);
            }
        }

        private static long GetExpiredRun(BackupChainInfoFile chain, List<ManifestHeader> manifests, DateTime clock)
        {
            var decision = new BackupTrimDecision(chain, clock, chain.TimeValidation, BackupTrimLimits.None);
            long run = 0;

            foreach (var manifest in manifests)
                run = decision.Add(manifest, null)?.Run ?? run;

            return decision.Complete().Expired?.Run ?? run;
        }

        private BackupPolicy Policy(BackupTimeValidation validation, TimeSpan retention)
        {
            return new BackupPolicy(retention, "local") { TimeValidation = validation, AllowedClockOffset = Offset };
        }

        // Every run was really sealed a retention ago, and had really finished reading by the time that is recorded.
        private void CheckAgainstTheTruth(ManifestHeader manifest, DateTime time)
        {
            bool goesBySystemClock = Chain.TimeValidation is SystemClock;

            if (goesBySystemClock && !IsClockTrusted)
                return;

            foreach (var (_, truth) in _truth.Where(t => t.Key >= manifest.FirstRun && t.Key <= manifest.LastRun))
            {
                RunsCheckedAgainstTheTruth++;

                (truth.SealedAt + Retention).ShouldBeLessThanOrEqualTo(Now, Name);

                // The time can be from any policy that there was.
                truth.ReadTo.ShouldBeLessThanOrEqualTo(time + _hour, Name);
            }
        }

        // What a service adds can only take runs away from those that expire, but for a lower trimmed-through run, which can change the times that count.
        private void CheckLimits(DateTime clock, BackupTimeValidation? validatedBy, long expiredRun)
        {
            if (Random is null)
                return;

            var limits = new BackupTrimLimits
            {
                MinimumRetention = Random.Next(20) * _day,
                TrimmedThroughRun = Random.Next(2) is 0 ? null : Random.NextInt64(_newestRun + 2),
                LowestCloseTime = Random.Next(2) is 0 ? null : clock.AddDays(-Random.Next(20)),
            };

            var chain = Chain with { Closing = new BackupChainClosing(_newestRun, clock.AddDays(-Random.Next(20))) };
            var without = new BackupTrimDecision(chain, clock, validatedBy, BackupTrimLimits.None);
            var with = new BackupTrimDecision(chain, clock, validatedBy, limits);
            long run = with.TrimmedThroughRun;

            foreach (var manifest in Manifests)
            {
                without.Add(manifest, null);
                run = with.Add(manifest, Random.Next(2) is 0 ? null : clock.AddDays(-Random.Next(20)))?.Run ?? run;
            }

            var end = with.Complete();
            run = end.Expired?.Run ?? run;

            if (with.TrimmedThroughRun == without.TrimmedThroughRun)
                run.ShouldBeLessThanOrEqualTo(Math.Max(expiredRun, with.TrimmedThroughRun), Name);

            (end.IsChainExpired && !without.Complete().IsChainExpired).ShouldBeFalse(Name);
        }

        // How many manifests have expired, and whether the chain needs a record, from the words of the plan: the effective time of a run is the first time that
        // counts at or after it.
        private (int Expired, bool NeedsRecord) TrimByDefinition(DateTime clock, BackupTimeValidation? validatedBy)
        {
            bool goesBySystemClock = Chain.TimeValidation is SystemClock;

            if (validatedBy is null || (validatedBy is SystemClock && !goesBySystemClock) || Chain.AsOf is not { } asOf)
                return (0, false);

            var times = TimesByDefinition(Manifests, goesBySystemClock, clock);
            int count = 0;

            while (count < Manifests.Count && Manifests[count].LastRun is var run && run <= asOf.Run && times.Any(t => t.Run >= run))
            {
                // No validated time up to the one that the run goes by is too new.
                long by = times.First(t => t.Run >= run).Run;
                bool isRecordOld = Chain.SealedBefore is not { } r || r.Run > by || !times.Contains((r.Run, r.Time)) || IsOldEnough(r.Time, _hour);

                if (!isRecordOld || Manifests.Any(m => m.LastRun <= by && !IsOldEnough(m.Times.SealedAt, m.Times.ValidatedBy switch
                {
                    ReferenceSource => _hour,
                    SystemClock when goesBySystemClock => TimeSpan.Zero,
                    _ => null,
                })))
                {
                    break;
                }

                count++;
            }

            if (Manifests.Count is 0 || EffectiveTime(Manifests[^1].LastRun) is not null)
                return (count, false);

            bool isRecordInUse = Chain.SealedBefore is { } record && times.Contains((record.Run, record.Time)) &&
                Manifests.Skip(count).Any(m => m.LastRun <= record.Run);

            var newest = times.Select(t => t.SealedAt).Append(TrimmedTime(goesBySystemClock, clock)).Max();
            return (count, !isRecordInUse && clock >= newest);

            // A reference source can have allowed an hour at the time, and allows the offset of the policy now. A time without a margin is not validated.
            bool IsOldEnough(DateTime time, TimeSpan? margin)
            {
                return margin is not { } m || clock - time >= Retention + m + (goesBySystemClock ? TimeSpan.Zero : Offset);
            }

            DateTime? EffectiveTime(long run) => times.Where(t => t.Run >= run).Select(t => (DateTime?)t.SealedAt).FirstOrDefault();
        }

        // What a system clock that was wrong has left in the future counts for no trim by a reference source.
        private DateTime TrimmedTime(bool countsSystemClock, DateTime? clock)
        {
            var time = Chain.TrimmedThrough?.Time ?? default;
            return !countsSystemClock && time - clock > 2 * Offset ? default : time;
        }

        // The times that count, each for its run and those before it.
        private List<(long Run, DateTime SealedAt)> TimesByDefinition(List<ManifestHeader> manifests, bool countsSystemClock, DateTime? clock = null)
        {
            var all = manifests
                .Where(m => m.Times.ValidatedBy is ReferenceSource || (countsSystemClock && m.Times.ValidatedBy is SystemClock))
                .Select(m => (Run: (double)m.LastRun, m.Times.ReadTo, m.Times.SealedAt))
                .ToList();

            // The record comes right after its run.
            if (Chain.SealedBefore is { } record && record.Run > (Chain.TrimmedThrough?.Run ?? 0))
                all.Add((record.Run + 0.5, record.Time, record.Time));

            var counted = new List<(long Run, DateTime SealedAt)>();
            var newest = TrimmedTime(countsSystemClock, clock);

            foreach (var time in all.OrderBy(t => t.Run))
            {
                // A record of a run that has a time of its own says nothing.
                if (time.ReadTo < newest || (counted.Count > 0 && counted[^1].Run == (long)time.Run))
                    continue;

                counted.Add(((long)time.Run, time.SealedAt));
                newest = time.SealedAt;
            }

            return counted;
        }
    }
}
