using FulcrumFS.Backup;

namespace FulcrumFS;

// The independent model of the review of slice C3. It was written from the plan (10.4, 10.5, 11.1 and item 38 of section 19) before the bodies of the decisions
// and the author's model were read. It has two parts: the plan's rules said again as plainly as possible on lists (what a decision must return), and a chain in
// true time with a clock that is wrong (what must be true of whatever is returned). The margins and what follows from the findings were added with their fix.
internal static class BackupTrimReviewModel
{
    public const BackupTimeValidation Ref = BackupTimeValidation.ReferenceSource;
    public const BackupTimeValidation Sys = BackupTimeValidation.SystemClock;

    public static readonly Guid ChainId = new("2f6a1d08-94c7-4b3e-8a15-c0d7e95b6f21");
    public static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Guid _repositoryId = Guid.NewGuid();

    public static DateTime At(long seconds) => Start.AddSeconds(seconds);

    public static ChangeSetReference Reference(long run) => new(run, new Guid((int)run, 1, 1, new byte[8]));

    public static ManifestHeader Header(long first, long last, DateTime readTo, DateTime sealedAt, BackupTimeValidation? validatedBy)
    {
        return new ManifestHeader(ChainId, Reference(last), first, first > 1 ? Reference(first - 1) : null, new BackupRunTimes(readTo, readTo, sealedAt, validatedBy));
    }

    public static BackupPolicy Policy(TimeSpan retention, BackupTimeValidation validation, TimeSpan offset)
    {
        return new BackupPolicy(retention, "local") { TimeValidation = validation, AllowedClockOffset = offset };
    }

    public static BackupChainInfoFile NewChain(BackupPolicy policy) => new(ChainId, _repositoryId, BackupTargetContent.AllFiles, policy);

    // The last run that has expired, by the plan: 10.5 step 2, with item 38, oldest first and stopping at the first run that is not due.
    public static long GetExpiredThrough(BackupChainInfoFile chain, IReadOnlyList<ManifestHeader> manifests, DateTime now)
    {
        long trimmed = chain.TrimmedThrough?.Run ?? 0;
        var effective = GetEffectiveTimes(chain, manifests, now);
        long expired = trimmed;

        for (int i = 0; i < manifests.Count; i++)
        {
            long run = manifests[i].LastRun;

            if (run <= trimmed)
                continue;

            if (run > (chain.AsOf?.Run ?? 0) || effective[i] is not { } point || !IsDue(point.Time, point.Margin))
                break;

            // Nor is any validated time up to that point still too new, also one that does not count (decided in the fix of the review's findings).
            if (manifests.Any(m => m.LastRun > trimmed && m.LastRun <= point.Run && IsValidated(m) && !IsDue(m.Times.SealedAt, GetMargin(m))))
                break;

            expired = run;
        }

        return expired;

        bool IsValidated(ManifestHeader manifest) => manifest.Times.ValidatedBy is Ref || (manifest.Times.ValidatedBy is Sys && chain.TimeValidation is Sys);

        // The margin of the time, that of the current time and the retention, one after the other.
        bool IsDue(DateTime time, TimeSpan margin)
        {
            long left = now.Ticks - time.Ticks;

            foreach (var part in new[] { chain.Retention, margin, chain.TimeValidation is Ref ? chain.AllowedClockOffset : TimeSpan.Zero })
            {
                if (left < part.Ticks)
                    return false;

                left -= part.Ticks;
            }

            return true;
        }
    }

    // A reference source has allowed an hour at most, and the system clock is taken as it is.
    private static TimeSpan GetMargin(ManifestHeader manifest) => manifest.Times.ValidatedBy is Sys ? TimeSpan.Zero : TimeSpan.FromHours(1);

    // For each manifest the first point at or after it that counts, with the margin of its time.
    public static (long Run, DateTime Time, TimeSpan Margin)?[] GetEffectiveTimes(BackupChainInfoFile chain, IReadOnlyList<ManifestHeader> manifests, DateTime now)
    {
        bool countsSystem = chain.TimeValidation is Sys;
        long trimmed = chain.TrimmedThrough?.Run ?? 0;
        var points = new List<(long Run, DateTime Time, TimeSpan Margin)>();
        var newest = chain.TrimmedThrough?.Time ?? DateTime.MinValue;

        // From a system clock that was wrong.
        if (!countsSystem && newest - now > 2 * chain.AllowedClockOffset)
            newest = DateTime.MinValue;

        var record = chain.SealedBefore is { } r && r.Run > trimmed ? r : (BackupRunBound?)null;

        void UseRecord()
        {
            // The plan does not say what a record does whose run has a time of its own that counts. As built (also before this slice) it does nothing.
            if (record is { } value && value.Time >= newest && !points.Any(p => p.Run >= value.Run))
            {
                points.Add((value.Run, value.Time, TimeSpan.FromHours(1)));
                newest = value.Time;
            }

            record = null;
        }

        foreach (var manifest in manifests.Where(m => m.LastRun > trimmed))
        {
            if (record is { } value && value.Run < manifest.LastRun)
                UseRecord();

            var times = manifest.Times;

            if (times.ValidatedBy is null || (times.ValidatedBy is Sys && !countsSystem) || times.ReadTo < newest)
                continue;

            points.Add((manifest.LastRun, times.SealedAt, GetMargin(manifest)));
            newest = times.SealedAt;
        }

        if (record is not null)
            UseRecord();

        return [.. manifests.Select(m => points.Where(p => p.Run >= m.LastRun).Select(p => ((long, DateTime, TimeSpan)?)p).FirstOrDefault())];
    }

    // What a caller gets from a decision when it goes by its documentation: every bound that was returned, and the end.
    public static (List<BackupRunBound> Bounds, BackupTrimEnd End, BackupTrimDecision Decision) Decide(
        BackupChainInfoFile chain,
        IEnumerable<ManifestHeader> manifests,
        DateTime now,
        BackupTimeValidation? validatedBy,
        BackupTrimLimits? limits = null,
        Func<ManifestHeader, DateTime?>? getLowest = null,
        Func<long, bool>? isDamaged = null)
    {
        var decision = new BackupTrimDecision(chain, now, validatedBy, limits ?? BackupTrimLimits.None);
        var bounds = new List<BackupRunBound>();

        foreach (var manifest in manifests)
        {
            var bound = isDamaged?.Invoke(manifest.LastRun) is true ? decision.AddDamaged(manifest.LastRun) : decision.Add(manifest, getLowest?.Invoke(manifest));

            if (bound is { } value)
                bounds.Add(value);
        }

        var end = decision.Complete();

        if (end.Expired is { } last)
            bounds.Add(last);

        return (bounds, end, decision);
    }

    public static long GetLast(List<BackupRunBound> bounds, BackupChainInfoFile chain) => bounds.Count is 0 ? chain.TrimmedThrough?.Run ?? 0 : bounds[^1].Run;

    public static List<BackupMergeGroup> GetGroups(BackupChainInfoFile chain, IReadOnlyList<ManifestHeader> manifests, Func<long, bool>? isDamaged = null)
    {
        var groups = new List<BackupMergeGroup>();

        if (manifests.Count is 0)
            return groups;

        var decision = new BackupMergeDecision(chain, manifests[^1]);

        foreach (var manifest in manifests)
        {
            groups.AddRange(isDamaged?.Invoke(manifest.LastRun) is true ? decision.AddDamaged(manifest.LastRun) : decision.Add(manifest));
        }

        groups.AddRange(decision.Complete());
        return groups;
    }

    // The manifests after a merge. A member for which "keep" is true is a leftover of a merge that was interrupted.
    public static List<ManifestHeader> Merge(IReadOnlyList<ManifestHeader> manifests, BackupMergeGroup group, Func<long, bool>? keep = null)
    {
        var members = manifests.Where(m => m.LastRun >= group.FirstManifest && m.LastRun <= group.LastManifest).ToList();
        members.Count.ShouldBe(group.Count);

        var oldest = members.MinBy(m => m.FirstRun)!;
        var newest = members[^1];
        var merged = new ManifestHeader(ChainId, newest.Newest, oldest.FirstRun, oldest.Previous, newest.Times);

        return [.. manifests.Where(m => m.LastRun != group.LastManifest && (!members.Contains(m) || keep?.Invoke(m.LastRun) is true)).Append(merged).OrderBy(m => m.LastRun)];
    }
}
