using FulcrumFS.Backup;
using static FulcrumFS.BackupTrimReviewModel;

namespace FulcrumFS;

// A chain in true time (seconds). Every time that is recorded is the true one plus the error of the clock at that moment.
internal sealed class BackupTrimReviewHistory
{
    private const int Hour = 3600;
    private const int Day = 24 * Hour;

    private static readonly int[] _offsets = [1, 300, 1800, 3600];

    private readonly Random _random;
    private readonly ReviewHistoryOptions _options;
    private readonly double _answers;
    private readonly Dictionary<long, long> _seals = [];
    private readonly Dictionary<long, long> _reads = [];
    private readonly HashSet<long> _trimmed = [];

    private BackupPolicy _policy;
    private long _run;
    private long? _closed;
    private long _largestOffset;

    public BackupTrimReviewHistory(int seed, ReviewHistoryOptions options)
    {
        Seed = seed;
        _options = options;
        _random = new Random(seed);
        _answers = Pick(0.0, 0.15, 0.6, 0.95);
        _policy = Policy(TimeSpan.FromDays(_random.Next(1, 4)), options.StartsWithSystem ? Sys : Ref, TimeSpan.FromSeconds(Pick(_offsets)));
        _largestOffset = (long)_policy.AllowedClockOffset.TotalSeconds;
        Chain = NewChain(_policy);
        Now = 400L * Day;
    }

    public int Seed { get; }

    public long Now { get; private set; }

    public BackupChainInfoFile Chain { get; private set; }

    public List<ManifestHeader> Manifests { get; private set; } = [];

    public bool IsGone { get; private set; }

    public List<string> Log { get; } = [];

    public List<string> Problems { get; } = [];

    public long Expiries { get; private set; }

    public long Trims { get; private set; }

    public long MergedGroups { get; private set; }

    public long ChecksOfMerges { get; private set; }

    public long LargestEarly { get; private set; } = long.MinValue;

    public bool HasRuns => Manifests.Any(m => m.LastRun > (Chain.TrimmedThrough?.Run ?? 0));

    public void Play()
    {
        int baseRuns = _random.Next(1, 4);

        for (int i = 0; i < baseRuns; i++)
            AddRun(isApplied: false);

        // The base has completed.
        Chain = Chain with { FirstRestorableRun = _random.Next(1, (int)_run + 1), AsOf = Reference(_run) };
        Log.Add($"first restorable {Chain.FirstRestorableRun}");

        for (int i = 0; i < _options.Steps && !IsGone; i++)
        {
            switch (_random.Next(100))
            {
                case < 50 when _closed is null:
                    AddRun(isApplied: _random.Next(10) > 0);
                    break;
                case < 80:
                    Trim(_random.Next(10) > 0, _options.Interrupts);
                    break;
                case < 90 when _options.Merges:
                    MergeDays(_options.Interrupts);
                    break;
                case < 97 when _closed is null:
                    ChangePolicy();
                    break;
                case < 99 when _options.Closes && _closed is null && i > 5:
                    Close();
                    break;
                default:
                    break;
            }
        }
    }

    // Trims once a day with a source that answers until nothing is left, and returns the days it took.
    public int Clear(int maxDays, bool merges = false)
    {
        if (Chain.AsOf is { } asOf && _run > asOf.Run && _closed is null)
            Chain = Chain with { AsOf = Reference(_run) };

        for (int day = 0; day <= maxDays; day++)
        {
            if (IsGone || (_closed is null && !HasRuns))
                return day;

            Now += Day;
            TrimNow(ValidError(), Chain.TimeValidation, interrupts: false);

            if (merges)
                MergeDays(interrupts: false);
        }

        return int.MaxValue;
    }

    public string Describe() => $"seed {Seed}\n{string.Join('\n', Log)}\nPROBLEMS\n{string.Join('\n', Problems)}";

    private T Pick<T>(params T[] values) => values[_random.Next(values.Length)];

    private void Advance()
    {
        Now += _random.Next(4) switch { 0 => _random.Next(1, 1200), 1 => _random.Next(1, 6 * Hour), 2 => _random.Next(1, Day), _ => _random.Next(1, 3 * Day) };
    }

    private long ValidError()
    {
        int limit = Chain.TimeValidation is Sys ? _options.SystemClockError : (int)Chain.AllowedClockOffset.TotalSeconds;
        return Pick(-limit, limit, 0, _random.Next(-limit, limit + 1));
    }

    private (long Error, BackupTimeValidation? ValidatedBy) ReadClock(double answers)
    {
        if (_policy.TimeValidation is Sys || (_closed is not null && Chain.TimeValidation is Sys))
            return (ValidError(), Sys);

        if (_random.NextDouble() < answers)
            return (ValidError(), Ref);

        return (Pick(0, _random.Next(-Hour, Hour), _random.Next(-30 * Day, 30 * Day), _random.Next(-300, 300) * Day), null);
    }

    private void AddRun(bool isApplied)
    {
        Advance();
        _run++;

        // An apply writes the values of the policy before it goes on.
        WritePolicy();

        var (error, validatedBy) = ReadClock(_answers);

        // Runs do not overlap.
        long reading = Math.Min(Pick(0, 5, 300, 7200), Now - _seals.GetValueOrDefault(_run - 1));
        _seals[_run] = Now;
        _reads[_run] = Now - reading;
        Manifests.Add(Header(_run, _run, At(Now + error - reading), At(Now + error), validatedBy));

        if (isApplied && Chain.AsOf is not null)
            Chain = Chain with { AsOf = Reference(_run) };

        Log.Add($"{Now,10} run {_run} error {error} {validatedBy?.ToString() ?? "not validated"} applied {isApplied}");
    }

    private void WritePolicy()
    {
        if (_closed is not null)
            return;

        Chain = Chain.WithPolicyValues(_policy);
    }

    private void ChangePolicy()
    {
        var retention = _options.ChangesRetention ? TimeSpan.FromDays(_random.Next(1, 5)) : _policy.Retention;
        var offset = TimeSpan.FromSeconds(Pick(_offsets));

        if ((offset < _policy.AllowedClockOffset && !_options.ShortensOffset) || (offset > _policy.AllowedClockOffset && !_options.LengthensOffset))
            offset = _policy.AllowedClockOffset;

        var validation = _policy.TimeValidation;

        if (_random.Next(2) is 0 && (validation is Ref ? _options.SwitchesToSystem : _options.SwitchesToReference))
            validation = validation is Ref ? Sys : Ref;

        _policy = Policy(retention, validation, offset);
        _largestOffset = Math.Max(_largestOffset, (long)offset.TotalSeconds);
        Log.Add($"{Now,10} policy {retention} {validation} {offset}");
    }

    private void Close()
    {
        Advance();
        var (error, validatedBy) = ReadClock(_answers);
        _closed = Now;
        Chain = Chain with { Closing = new BackupChainClosing(Chain.AsOf?.Run, validatedBy is null ? null : At(Now + error)) };
        Log.Add($"{Now,10} close error {error} {validatedBy?.ToString() ?? "not validated"}");
    }

    private void Trim(bool answers, bool interrupts)
    {
        WritePolicy();

        // Half of the trims are made about when a run is due, by its own times or that of the run after it.
        var waiting = _seals.Where(s => !_trimmed.Contains(s.Key)).Select(s => s.Value).ToList();

        if (_closed is { } closed)
            waiting.Add(closed);

        long due = waiting.Count is 0 ? 0 : Pick(waiting.ToArray()) + (long)Chain.Retention.TotalSeconds + _random.Next(-2 * Hour, 3 * Hour);

        if (_random.Next(2) is 0 && due > Now)
            Now = due;
        else
            Advance();

        // A trim waits for an answer, so it has one more often than a seal.
        var (error, validatedBy) = Chain.TimeValidation is Sys ? (ValidError(), Sys) : answers ? (ValidError(), (BackupTimeValidation?)Ref) : (Pick(0, 300 * Day), null);
        TrimNow(error, validatedBy, interrupts);
    }

    private void TrimNow(long error, BackupTimeValidation? validatedBy, bool interrupts)
    {
        Trims++;
        var now = At(Now + error);
        var (bounds, end, decision) = Decide(Chain, Manifests, now, validatedBy);
        long trimmedBefore = Chain.TrimmedThrough?.Run ?? 0;

        long expected = validatedBy == Chain.TimeValidation && !Chain.IsBeingDeleted ? GetExpiredThrough(Chain, Manifests, now) : trimmedBefore;

        if (GetLast(bounds, Chain) != expected)
            Problems.Add($"{Now} the plan's rules expire through {expected}, the decision through {GetLast(bounds, Chain)}");

        Log.Add($"{Now,10} trim error {error} {validatedBy?.ToString() ?? "not validated"} trimmed {trimmedBefore} bounds [{string.Join(", ", bounds)}] record {Chain.SealedBefore} -> {end.NewSealedBefore} close {end.NewCloseTime} chain {end.IsChainExpired}");

        // What an interrupted trim left is deleted first.
        Manifests.RemoveAll(m => m.LastRun <= trimmedBefore);

        foreach (var bound in bounds)
        {
            foreach (var manifest in Manifests.Where(m => m.LastRun <= bound.Run).ToList())
            {
                for (long run = (Chain.TrimmedThrough?.Run ?? 0) + 1; run <= manifest.LastRun; run++)
                    CheckExpired(run, bound.Time);

                Chain = Chain with { TrimmedThrough = new BackupRunBound(manifest.LastRun, bound.Time) };

                if (interrupts && _random.Next(12) is 0)
                {
                    Log.Add($"{Now,10} interrupted at {manifest.LastRun}");
                    return;
                }

                Manifests.Remove(manifest);
            }
        }

        if (interrupts && _random.Next(12) is 0)
        {
            Log.Add($"{Now,10} interrupted before the record");
            return;
        }

        if (end.NewSealedBefore is { } record)
        {
            Chain = Chain with { SealedBefore = record };

            if (record.Run > 0 && _seals.Any(s => s.Key <= record.Run && s.Value > Now))
                Problems.Add($"{Now} the record {record} is about a run that was sealed later");
        }

        if (end.NewCloseTime is { } time)
            Chain = Chain with { Closing = new BackupChainClosing(Chain.Closing!.Value.Run, time) };

        if (end.IsChainExpired)
        {
            Expiries++;
            CheckEarly(_closed!.Value, "the closed chain");
            IsGone = true;
        }
    }

    private void CheckExpired(long run, DateTime recorded)
    {
        if (!_seals.ContainsKey(run))
            return;

        Expiries++;

        if (!_trimmed.Add(run))
            Problems.Add($"{Now} run {run} expires twice");

        CheckEarly(_seals[run], $"run {run}");

        if (!(_options.ChecksOnlyUnderReference && Chain.TimeValidation is Sys) && recorded < At(_reads[run] - _largestOffset))
            Problems.Add($"{Now} the time {recorded:u} recorded with run {run} is before {At(_reads[run]):u}, when it had finished reading");
    }

    private void CheckEarly(long since, string what)
    {
        if (_options.ChecksOnlyUnderReference && Chain.TimeValidation is Sys)
            return;

        long early = since + (long)Chain.Retention.TotalSeconds - Now;
        LargestEarly = Math.Max(LargestEarly, early);

        if (early > 0)
            Problems.Add($"{Now} EARLY {what} by {early} s");
    }

    private void MergeDays(bool interrupts)
    {
        // A trim made whole what an interrupted one left before the merge.
        var groups = GetGroups(Chain, Manifests);

        foreach (var group in groups)
        {
            var before = Manifests;
            bool isInterrupted = interrupts && _random.Next(4) is 0;
            long keptThrough = _random.NextInt64(group.FirstManifest, group.LastManifest);
            var after = Merge(before, group, r => isInterrupted && (_options.LeavesAnyMember ? _random.Next(2) is 0 : r <= keptThrough));

            MergedGroups++;
            ChecksOfMerges++;
            Log.Add($"{Now,10} merge {group} interrupted {isInterrupted}");

            if (CompareMerge(Chain, before, after) is { } problem)
                Problems.Add($"{Now} merge {group}: {problem}");

            Manifests = after;

            if (isInterrupted)
                return;
        }
    }

    // Whether a merge changes an answer: a trim that expires more, or a span that is narrower or refused, whichever clock counts and whatever run follows.
    public static string? CompareMerge(BackupChainInfoFile chain, List<ManifestHeader> before, List<ManifestHeader> after)
    {
        var times = before.SelectMany(m => new[] { m.Times.SealedAt, m.Times.ReadTo })
            .Append(chain.SealedBefore?.Time ?? Start.AddDays(1)).Append(chain.TrimmedThrough?.Time ?? Start.AddDays(1)).Distinct().Order().ToList();

        long nextRun = Math.Max(before[^1].LastRun, chain.SealedBefore?.Run ?? 0) + 1;
        var later = times[^1].AddHours(1);
        ManifestHeader?[] followers = [null, Header(nextRun, nextRun, later, later, Ref), Header(nextRun, nextRun, later, later, Sys), Header(nextRun, nextRun, times[0], times[0], Ref)];

        foreach (var validation in new[] { Ref, Sys })
        {
            foreach (var follower in followers)
            {
                var policy = Policy(TimeSpan.FromDays(1), validation, TimeSpan.FromSeconds(1));
                var state = chain.WithPolicyValues(policy) with { AsOf = follower is null ? chain.AsOf : Reference(nextRun) };
                List<ManifestHeader> oldList = follower is null ? before : [.. before, follower];
                List<ManifestHeader> newList = follower is null ? after : [.. after, follower];

                foreach (var (time, margin) in times.Append(later).SelectMany(t => new[] { (t, 0), (t, 3600) }))
                {
                    // The margin that the time can have, and the second that is allowed for the current time.
                    var now = time.AddDays(1).AddSeconds(margin + (validation is Ref ? 1 : 0));
                    long oldRun = GetLast(Decide(state, oldList, now, validation).Bounds, state);
                    long newRun = GetLast(Decide(state, newList, now, validation).Bounds, state);

                    if (newRun > oldRun)
                        return $"{validation}, now {now:u}, follower {follower?.Times}: expired through {oldRun} before the merge and {newRun} after it";

                    foreach (int shift in new[] { 0, 1 })
                    {
                        var point = time.AddSeconds(shift + (validation is Ref ? 1 : 0));
                        var oldSpan = RestoreSpanFinder.Find(state, oldList, point, TimeSpan.Zero);
                        var newSpan = RestoreSpanFinder.Find(state, newList, point, TimeSpan.Zero);

                        if (oldSpan.Span is { } o ? newSpan.Span is not { } n || n.FirstRun > o.FirstRun || n.LastRun != o.LastRun : newSpan.Span is not null)
                        {
                            return $"{validation}, point {point:u}, follower {follower?.Times}: span {oldSpan.Problem} {oldSpan.Span} before the merge and " +
                                $"{newSpan.Problem} {newSpan.Span} after it";
                        }
                    }
                }
            }
        }

        return null;
    }
}

internal sealed record ReviewHistoryOptions
{
    public bool ChangesRetention { get; init; } = true;

    public bool LengthensOffset { get; init; } = true;

    public bool ShortensOffset { get; init; } = true;

    public bool SwitchesToReference { get; init; } = true;

    public bool SwitchesToSystem { get; init; } = true;

    public bool StartsWithSystem { get; init; }

    // The most seconds the clock is wrong by while the policy goes by the system clock, for which the plan adds no margin.
    public int SystemClockError { get; init; }

    // Whether only what expires while the chain goes by a reference source is checked against the truth.
    public bool ChecksOnlyUnderReference { get; init; }

    // Whether an interrupted merge can have deleted any of its members, and not only the newest ones.
    public bool LeavesAnyMember { get; init; }

    public bool Merges { get; init; } = true;

    public bool Interrupts { get; init; } = true;

    public bool Closes { get; init; } = true;

    public int Steps { get; init; } = 30;
}
