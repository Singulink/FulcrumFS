namespace FulcrumFS.Backup;

/// <summary>
/// Finds the first run of a restore from the time that the database is restored to and the times that the runs recorded (the plan's 11.1).
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule.</b> A restore leaves out every file whose deletion was reported before its first run, so each run before that one must have finished
/// reading before the restore point, less a margin for the difference between the clocks. The latest that a run can have finished reading is its own
/// <see cref="BackupRunTimes.ReadTo"/> if its times count, and otherwise that of the first run after it whose times do. A run is left out if that is early
/// enough, and so is every validated time of a run up to that one, whether it counts or not. The span begins at the first run for which that is not so.</para>
/// <para>
/// <b>Which times count, and which are early enough,</b> are the rules that a trim goes by as well (<see cref="BackupCountedTimes"/>,
/// <see cref="BackupTimeCutoff"/>). Here every time that was validated can count, whichever clock validated it. What the policy says now plays no part: neither
/// its time validation nor its allowed clock offset tells what they were when a run was sealed.</para>
/// <para>
/// <b>Every doubt makes the span wider,</b> which is always safe: more files are put to the database. A merged manifest has the times of its newest run only,
/// so its runs are in the span together or not at all. A manifest that cannot be used counts as one without times, for every run that it can have been of:
/// were the restore able to read it, it would leave out what was deleted in a run that the span passed over.</para>
/// </remarks>
internal static class RestoreSpanFinder
{
    /// <summary>
    /// The margin unless the operator gives another.
    /// </summary>
    public static readonly TimeSpan DefaultMargin = TimeSpan.FromHours(1);

    /// <summary>
    /// Finds the span for a restore through the newest run of a chain.
    /// </summary>
    /// <param name="chain">The content of the chain's <c>chain.info</c>.</param>
    /// <param name="manifests">The headers of all committed manifests of the chain, in the order of their runs, which is that of their names. The plan of an
    /// apply is not one.</param>
    /// <param name="restorePoint">The point in time that the database is restored to, in UTC.</param>
    /// <param name="margin">The most that the clocks of the database server and of the repository's host differ by. The margins that the times of the runs have
    /// themselves (<see cref="BackupTimeCutoff"/>) are added to it here.</param>
    /// <param name="damagedRuns">The runs that the chain has a manifest of that cannot be used, by its name, or <see langword="null"/> if there are none.</param>
    /// <exception cref="ArgumentException">The restore point is not in UTC, the margin is negative, or the manifests are not in order.</exception>
    public static RestoreSpanSuggestion Find(
        BackupChainInfoFile chain, IEnumerable<ManifestHeader> manifests, DateTime restorePoint, TimeSpan margin,
        IReadOnlyCollection<long>? damagedRuns = null)
    {
        if (restorePoint.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The time must be in UTC.", nameof(restorePoint));

        ArgumentOutOfRangeException.ThrowIfLessThan(margin, TimeSpan.Zero);

        if (chain.IsBeingDeleted)
            return new() { Problem = RestoreSpanProblem.BeingDeleted };

        if (chain is not { AsOf: { } asOf, FirstRestorableRun: { } firstRestorableRun })
            return new() { Problem = RestoreSpanProblem.BaseNotCompleted };

        var cutoff = new BackupTimeCutoff(restorePoint, margin);

        if (cutoff.IsEmpty)
            return new() { Problem = RestoreSpanProblem.RestorePointTooEarly };

        // The manifests that held the times of the trimmed runs are gone, and nothing can tell which of the runs the span would begin at.
        if (chain.TrimmedThrough is { } trimmedThrough && !cutoff.IncludesOfUnknownClock(trimmedThrough.Time))
            return new() { Problem = RestoreSpanProblem.Trimmed };

        var search = new Search(cutoff, chain.TrimmedThrough, chain.SealedBefore);
        long newestRun = chain.TrimmedThrough?.Run ?? 0;
        long previousRun = 0;
        var added = new List<ManifestHeader>();
        var damaged = new Queue<long>((damagedRuns ?? []).Order());

        foreach (var manifest in manifests)
        {
            if (manifest.ChainId != chain.ChainId)
                return new() { Problem = RestoreSpanProblem.ManifestOfAnotherChain };

            if (manifest.LastRun <= previousRun)
                throw new ArgumentException("The manifests are not in the order of their runs.", nameof(manifests));

            AddDamagedBefore(manifest.FirstRun);

            // What an interrupted merge left beside the merged manifest, which has the run.
            while (damaged.TryPeek(out long damagedRun) && damagedRun <= manifest.LastRun)
                damaged.Dequeue();

            search.Add(manifest);
            added.Add(manifest);
            previousRun = manifest.LastRun;
            newestRun = Math.Max(newestRun, previousRun);
        }

        AddDamagedBefore(long.MaxValue);

        if (newestRun < asOf.Run)
        {
            if (previousRun < asOf.Run)
                search.AddWithoutManifest(asOf.Run, asOf.Run);

            newestRun = asOf.Run;
        }

        search.Complete();
        long firstRun = search.FirstRun ?? newestRun + 1;
        var holes = RestoreHoleFinder.Find(chain, added, damagedRuns ?? []);

        return firstRun < firstRestorableRun
            ? new() { Problem = RestoreSpanProblem.BeforeFirstRestorableRun, SteppedOver = [.. search.SteppedOver], Holes = [.. holes] }
            : new() { Span = new RestoreSpan(firstRun, newestRun), SteppedOver = [.. search.SteppedOver], Holes = [.. holes] };

        // A merged manifest has the name of its last run, so one that cannot be used can have been of every run after the manifest before it.
        void AddDamagedBefore(long run)
        {
            while (damaged.TryPeek(out long damagedRun) && damagedRun < run)
            {
                damaged.Dequeue();
                search.AddWithoutManifest(previousRun + 1, damagedRun);
                previousRun = damagedRun;
            }
        }
    }

    // Goes through the runs of a chain in their order.
    private sealed class Search(BackupTimeCutoff cutoff, BackupRunBound? trimmedThrough, BackupRunBound? sealedBefore)
    {
        // The run up to which every run is known to have finished reading in time.
        private long _runInTime = trimmedThrough?.Run ?? 0;

        private readonly BackupCountedTimes _times = new(trimmedThrough?.Run ?? 0, trimmedThrough?.Time ?? default, sealedBefore, countsSystemClock: true);

        // Set once a time is too late, also one that does not count. No run after it is left out, whatever the later times say.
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

            var problem = _times.Add(manifest);
            Include(manifest.FirstRun, manifest.LastRun, problem);

            if (manifest.Times is { ValidatedBy: { } validatedBy, ReadTo: var readTo } && !cutoff.Includes(readTo, validatedBy))
                _isDecided = true;

            if (problem is null)
                UseTime(manifest.LastRun);
        }

        public void AddWithoutManifest(long firstRun, long lastRun)
        {
            UseRecordBefore(lastRun);

            // One that an interrupted trim left.
            if (lastRun > _runInTime)
                Include(firstRun, lastRun, RestoreStepOverReason.NoManifest);
        }

        public void Complete() => UseRecordBefore(long.MaxValue);

        private void UseRecordBefore(long run)
        {
            if (!_times.TryUseRecordBefore(run, out var record))
                return;

            if (!cutoff.IncludesOfUnknownClock(record.Time))
                _isDecided = true;

            UseTime(record.Run);
        }

        // Uses the time that counts of a run, for that run and those before it, unless a time that is too late was found.
        private void UseTime(long run)
        {
            if (_isDecided)
                return;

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
