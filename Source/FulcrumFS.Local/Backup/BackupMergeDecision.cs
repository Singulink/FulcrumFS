namespace FulcrumFS.Backup;

/// <summary>
/// Decides which manifests of a chain are merged into one: those of a UTC day, a week later (the plan's 10.4). It reads and writes nothing.
/// </summary>
/// <remarks>
/// <para>
/// <b>Use.</b> As <see cref="BackupTrimDecision"/>: the headers are added in the order of their runs, and groups are returned once it is known where they end.
/// Only what was added decides about a group, so the caller can stop at any manifest and call <see cref="Complete"/>.</para>
/// <para>
/// <b>A merged manifest has the times of its newest member only.</b> So that a merge never lets a time count that did not, which could let backups expire
/// earlier and make the span of a restore narrower, a group ends at a member whose times count, or has no member with a validated time. After the last member
/// that a group can end at, two or more that are not validated are a group of their own.</para>
/// <para>
/// <b>A merge that is interrupted can leave any of its members</b> beside the merged manifest, and their times must mean the same without those that are gone.
/// So a manifest with a validated time that does not count is in no group: without the one whose time kept it from counting, it would count. And one that the
/// system clock validated is in no group after one that a reference source validated. That one has a margin and the other has none (see
/// <see cref="BackupTrimDecision"/>), so it would expire earlier alone. All of it holds both where the times that were validated by the system clock count and
/// where they do not (<see cref="BackupCountedTimes"/>), since the policy can change.</para>
/// <para>
/// <b>No group reaches across</b> the first run that the chain can be restored to, since a restore could then begin at no run of the merged manifest; the last
/// run that the record "sealed before" is about, since the runs up to it would lose the time that it gives them; or a manifest that is damaged or missing,
/// since the merged one would hide that. A group also ends at the manifest that gives runs before the first restorable one their time. With a later time the
/// span of a restore would begin at those runs, and restore points that the chain can serve would be refused. Manifests that the chain is trimmed through, or
/// that are after the run that it is as of, are in none.</para>
/// </remarks>
internal sealed class BackupMergeDecision
{
    // A day is merged as a whole, so once this many days lie between it and the day of the chain's newest manifest.
    private const int MinDays = 7;

    private readonly BackupChainInfoFile _chain;
    private readonly long _newestDay;
    private readonly BackupCountedTimes _times;
    private readonly BackupCountedTimes _referenceTimes;

    private long _previousRun;

    // The last manifest with a run before the first restorable one, or 0.
    private long _lastBeforeRestorable;

    // The group that is being gathered, with its first and its last member. The last is null if there is none.
    private ManifestHeader? _last;
    private long _firstManifest;
    private int _count;
    private bool _isComplete;
    private bool _hasValidatedTime;
    private bool _hasReferenceTime;

    // The longest beginning of it that can be merged.
    private long _lastMergeable;
    private int _mergeableCount;

    // The members after that, as long as none of them has a validated time.
    private long _firstOfRest;
    private int _restCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupMergeDecision"/> class.
    /// </summary>
    /// <param name="chain">The content of the chain's <c>chain.info</c>.</param>
    /// <param name="newest">The header of the chain's newest manifest, whose time, validated or not, says which days are old enough.</param>
    /// <exception cref="ArgumentException">The manifest is of another chain.</exception>
    public BackupMergeDecision(BackupChainInfoFile chain, ManifestHeader newest)
    {
        _chain = chain;
        ThrowIfOfAnotherChain(newest);
        _newestDay = GetDay(newest);

        long trimmedThrough = chain.TrimmedThrough?.Run ?? 0;
        var trimmedTime = chain.TrimmedThrough?.Time ?? default;

        _times = new BackupCountedTimes(trimmedThrough, trimmedTime, chain.SealedBefore, countsSystemClock: true);
        _referenceTimes = new BackupCountedTimes(trimmedThrough, trimmedTime, chain.SealedBefore, countsSystemClock: false);
    }

    /// <summary>
    /// Adds the next manifest, which is committed and undamaged. Returns the groups to merge that ended before it, in their order: none, one or two.
    /// </summary>
    /// <exception cref="ArgumentException">The manifest is of another chain, or is not after the one before it.</exception>
    public BackupMergeGroup[] Add(ManifestHeader manifest)
    {
        ThrowIfOfAnotherChain(manifest);
        ThrowIfNotNext(manifest.LastRun);

        if (manifest.LastRun <= _chain.TrimmedThrough?.Run)
            return [];

        _times.TryUseRecordBefore(manifest.LastRun, out _);
        _referenceTimes.TryUseRecordBefore(manifest.LastRun, out _);

        bool isWaitedFor = _lastBeforeRestorable > _times.LastRun;
        bool counts = _times.Add(manifest) is null;
        bool countsAsReference = _referenceTimes.Add(manifest) is null;

        var validatedBy = manifest.Times.ValidatedBy;

        bool canBeMerged = CanBeMerged(manifest)
            && (counts || validatedBy is null)
            && (countsAsReference || validatedBy is not BackupTimeValidation.ReferenceSource);

        BackupMergeGroup[] groups = canBeMerged && _last is not null && IsNextOf(_last, manifest) ? [] : End();

        if (manifest.FirstRun < _chain.FirstRestorableRun)
            _lastBeforeRestorable = manifest.LastRun;

        if (!canBeMerged)
            return groups;

        if (_last is null)
            _firstManifest = manifest.LastRun;

        _last = manifest;
        _count++;
        _isComplete = isWaitedFor && counts && manifest.FirstRun >= _chain.FirstRestorableRun;
        _hasValidatedTime |= validatedBy is not null;
        _hasReferenceTime |= validatedBy is BackupTimeValidation.ReferenceSource;

        if (validatedBy is not null || !_hasValidatedTime)
        {
            _lastMergeable = manifest.LastRun;
            _mergeableCount = _count;
            _restCount = 0;
        }
        else if (_restCount++ is 0)
        {
            _firstOfRest = manifest.LastRun;
        }

        return groups;
    }

    /// <summary>
    /// Adds the next manifest where that is damaged. Returns the groups to merge that ended before it, as <see cref="Add"/>.
    /// </summary>
    /// <param name="run">The last run of the manifest, which is its name.</param>
    /// <exception cref="ArgumentException">The manifest is not after the one before it.</exception>
    public BackupMergeGroup[] AddDamaged(long run)
    {
        ThrowIfNotNext(run);
        return End();
    }

    /// <summary>
    /// Returns the groups to merge that the last manifests make, as <see cref="Add"/>.
    /// </summary>
    public BackupMergeGroup[] Complete() => End();

    private static long GetDay(ManifestHeader manifest) => manifest.Times.SealedAt.Ticks / TimeSpan.TicksPerDay;

    private bool CanBeMerged(ManifestHeader manifest)
    {
        return manifest.LastRun <= _chain.AsOf?.Run
            && _newestDay - GetDay(manifest) > MinDays
            && (manifest.FirstRun >= _chain.FirstRestorableRun || manifest.LastRun < _chain.FirstRestorableRun);
    }

    // Whether a manifest can be in one group with the one before it, of those that can be merged at all.
    private bool IsNextOf(ManifestHeader last, ManifestHeader manifest)
    {
        // A merge that was interrupted leaves a merged manifest that covers the runs of others before it.
        bool isAdjacent = manifest.Previous == last.Newest || manifest.FirstRun <= last.LastRun;

        return !_isComplete
            && isAdjacent
            && GetDay(manifest) == GetDay(last)
            && !(_hasReferenceTime && manifest.Times.ValidatedBy is BackupTimeValidation.SystemClock)
            && !IsBetween(_chain.FirstRestorableRun - 1)
            && !IsBetween(_chain.SealedBefore?.Run);

        bool IsBetween(long? run) => run >= last.LastRun && run < manifest.LastRun;
    }

    private BackupMergeGroup[] End()
    {
        BackupMergeGroup? group = _mergeableCount > 1 ? new BackupMergeGroup(_firstManifest, _lastMergeable, _mergeableCount) : null;
        BackupMergeGroup? rest = _restCount > 1 ? new BackupMergeGroup(_firstOfRest, _last!.LastRun, _restCount) : null;

        _last = null;
        _count = _mergeableCount = _restCount = 0;
        _hasValidatedTime = _hasReferenceTime = false;

        return (group, rest) switch
        {
            ({ } first, { } second) => [first, second],
            ({ } first, null) => [first],
            (null, { } second) => [second],
            _ => [],
        };
    }

    private void ThrowIfOfAnotherChain(ManifestHeader manifest)
    {
        if (manifest.ChainId != _chain.ChainId)
            throw new ArgumentException($"The manifest is of the chain '{manifest.ChainId}' and not of '{_chain.ChainId}'.", nameof(manifest));
    }

    private void ThrowIfNotNext(long run)
    {
        if (run <= _previousRun)
            throw new ArgumentException("The manifests are not in the order of their runs.", nameof(run));

        _previousRun = run;
    }
}

/// <summary>
/// Manifests that are to be merged into one: all that the chain has from the first through the last.
/// </summary>
/// <param name="FirstManifest">The last run of the first manifest, which is its name.</param>
/// <param name="LastManifest">The last run of the last manifest, which is its name and that of the merged one.</param>
/// <param name="Count">The number of the manifests, at least 2.</param>
internal readonly record struct BackupMergeGroup(long FirstManifest, long LastManifest, int Count);
