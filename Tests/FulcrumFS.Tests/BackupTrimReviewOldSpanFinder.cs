using FulcrumFS.Backup;

namespace FulcrumFS;

// RestoreSpanFinder as it was before slice C3 (commit 18ff8a7), word for word but for its name and its documentation.
internal static class BackupTrimReviewOldSpanFinder
{
    public static readonly TimeSpan DefaultMargin = TimeSpan.FromHours(1);

    public static RestoreSpanSuggestion Find(BackupChainInfoFile chain, IEnumerable<ManifestHeader> manifests, DateTime restorePoint, TimeSpan margin)
    {
        if (restorePoint.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The time must be in UTC.", nameof(restorePoint));

        ArgumentOutOfRangeException.ThrowIfLessThan(margin, TimeSpan.Zero);

        if (chain is not { AsOf: { } asOf, FirstRestorableRun: { } firstRestorableRun })
            return new() { Problem = RestoreSpanProblem.BaseNotCompleted };

        var limit = GetLimit(chain, restorePoint, margin);

        // The manifests that held the times of the trimmed runs are gone, and nothing can tell which of the runs the span would begin at.
        if (chain.TrimmedThrough?.Time > limit)
            return new() { Problem = RestoreSpanProblem.Trimmed };

        var search = new Search(limit, chain.TrimmedThrough, chain.SealedBefore);
        long newestRun = chain.TrimmedThrough?.Run ?? 0;
        long previousRun = 0;

        foreach (var manifest in manifests)
        {
            if (manifest.LastRun <= previousRun)
                throw new ArgumentException("The manifests are not in the order of their runs.", nameof(manifests));

            search.Add(manifest);
            previousRun = manifest.LastRun;
            newestRun = Math.Max(newestRun, previousRun);
        }

        if (newestRun < asOf.Run)
        {
            search.AddWithoutManifest(asOf.Run);
            newestRun = asOf.Run;
        }

        search.Complete();
        long firstRun = search.FirstRun ?? newestRun + 1;

        return firstRun < firstRestorableRun
            ? new() { Problem = RestoreSpanProblem.BeforeFirstRestorableRun, SteppedOver = [.. search.SteppedOver] }
            : new() { Span = new RestoreSpan(firstRun, newestRun), SteppedOver = [.. search.SteppedOver] };
    }

    // The time by which a run must have finished reading to be left out of the span.
    private static DateTime GetLimit(BackupChainInfoFile chain, DateTime restorePoint, TimeSpan margin)
    {
        // A time that was validated by a reference source can be wrong by the offset that was allowed.
        var offset = chain.TimeValidation is BackupTimeValidation.ReferenceSource ? chain.AllowedClockOffset : TimeSpan.Zero;
        long ticks = Math.Max(0, restorePoint.Ticks - offset.Ticks);

        return new DateTime(ticks - Math.Min(ticks, margin.Ticks), DateTimeKind.Utc);
    }

    // Goes through the runs of a chain in their order.
    private sealed class Search(DateTime limit, BackupRunBound? trimmedThrough, BackupRunBound? sealedBefore)
    {
        // The run up to which every run is known to have finished reading in time, and the newest time that has counted so far.
        private long _runInTime = trimmedThrough?.Run ?? 0;
        private DateTime _newestTime = trimmedThrough?.Time ?? default;

        // The record of the chain until the runs that it is about have been gone through.
        private BackupRunBound? _sealedBefore = sealedBefore;

        // Set once a time that counts is too late. The times that count are in order, so none after it can be early enough.
        private bool _isDecided;

        // The first run that is not known to have finished reading in time, of those that were gone through.
        public long? FirstRun { get; private set; }

        public List<RestoreSteppedOverRuns> SteppedOver { get; } = [];

        public void Add(ManifestHeader manifest)
        {
            UseRecordBefore(manifest.LastRun);

            // A manifest that an interrupted trim left.
            if (manifest.LastRun <= _runInTime)
                return;

            var times = manifest.Times;
            RestoreStepOverReason? problem = times switch
            {
                { ValidatedBy: null } => RestoreStepOverReason.NotValidated,
                _ when times.ReadTo < _newestTime => RestoreStepOverReason.OutOfOrder,
                _ => null,
            };

            Include(manifest.FirstRun, manifest.LastRun, problem);

            if (problem is null)
                UseTime(manifest.LastRun, times.ReadTo, times.SealedAt);
        }

        public void AddWithoutManifest(long run)
        {
            UseRecordBefore(run);
            Include(run, run, RestoreStepOverReason.NoManifest);
        }

        public void Complete() => UseRecordBefore(long.MaxValue);

        // The record stands for a later run whose time counts, so it comes after the last run that it is about and before the next one.
        private void UseRecordBefore(long run)
        {
            if (_sealedBefore is not { } record || record.Run >= run)
                return;

            _sealedBefore = null;

            if (record.Run > _runInTime && record.Time >= _newestTime)
                UseTime(record.Run, record.Time, record.Time);
        }

        private void UseTime(long run, DateTime readTo, DateTime newestTime)
        {
            if (_isDecided)
                return;

            _newestTime = newestTime;

            if (readTo > limit)
            {
                _isDecided = true;
                return;
            }

            _runInTime = run;
            FirstRun = null;
            SteppedOver.Clear();
        }

        private void Include(long firstRun, long lastRun, RestoreStepOverReason? problem)
        {
            // A merge that was interrupted leaves a merged manifest that covers the runs of others before it.
            firstRun = Math.Max(firstRun, _runInTime + 1);
            FirstRun = Math.Min(FirstRun ?? firstRun, firstRun);

            if (problem is { } reason && !_isDecided)
                SteppedOver.Add(new RestoreSteppedOverRuns(firstRun, lastRun, reason));
        }
    }
}
