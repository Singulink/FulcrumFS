namespace FulcrumFS.Backup;

/// <summary>
/// Decides what a trim removes from a chain and what it records there (the plan's 10.5). It reads and writes nothing, and has no clock.
/// </summary>
/// <remarks>
/// <para>
/// <b>Use.</b> The headers of the chain's manifests are added in the order of their runs, each once the whole manifest was found to be undamaged
/// (<see cref="Add"/>), and one that is damaged is named (<see cref="AddDamaged"/>). <see cref="Complete"/> gives the rest. Nothing of the manifests is kept,
/// so a chain of any length can be gone through.</para>
/// <para>
/// <b>The effective time of a run</b> is when the first run at or after it was sealed whose times count (<see cref="BackupCountedTimes"/>), or the time of the
/// record "sealed before" of the chain if that comes first. A run without one does not expire.</para>
/// <para>
/// <b>A run has expired</b> once its effective time is as old as the retention and its margin, which <see cref="BackupTimeCutoff"/> states. The record "sealed
/// before" and the time of a close do not say which clock they are from. The current time adds the offset that is allowed now if a reference source validated
/// it. All of it is subtracted from the current time, so the longest retention that can be written expires nothing and overflows nothing.</para>
/// <para>
/// <b>Runs expire from the oldest on,</b> and none expires while one before it has not, or while one up to it has a validated time that is not old enough,
/// whether that counts or not. A manifest after the run that the chain is as of never expires, though its time counts for those before it.</para>
/// </remarks>
internal sealed class BackupTrimDecision
{
    // The latest time that can be written.
    private static readonly DateTime _lastSecond = BackupTime.RoundDown(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc));

    private readonly BackupChainInfoFile _chain;
    private readonly BackupTrimLimits _limits;
    private readonly DateTime _now;
    private readonly BackupCountedTimes _times;

    // The times that are old enough. Empty if the current time is not validated.
    private readonly BackupTimeCutoff _cutoff;

    private long _previousRun;

    // The last run that can expire as soon as its effective time is known, and whether a later manifest was found that cannot.
    private long _lastFreeRun;
    private bool _isBlocked;

    // The first manifest after the run that the chain is as of, if nothing but that keeps it from expiring, or 0. And whether it is old enough.
    private long _firstUnfinishedRun;
    private bool _isUnfinishedRunOld;

    // The run that everything up to has expired, and whether a time was found that is not old enough. Nothing after it expires then.
    private long _expiredThrough;
    private bool _isTooLate;

    // Whether a manifest was found that is damaged, of those that were not trimmed.
    private bool _hasDamaged;

    // The last manifest that the record of the chain gives an effective time, or 0.
    private long _lastRunOfRecord;

    // The newest time that a run has, of those that are validated as the chain asks for, whether they count or not, and those that were given as the lowest.
    private DateTime _newestRunTime;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTrimDecision"/> class.
    /// </summary>
    /// <param name="chain">The content of the chain's <c>chain.info</c>. Its three values of the policy have to be those that are in force now, and not only
    /// those that the chain had when it was read: a run writes them there first (<see cref="BackupChainInfoFile.WithPolicyValues"/>).</param>
    /// <param name="now">The current time, in UTC. <b>It has to be read after the lease of the chain was taken.</b> A run that was applied between the two
    /// would otherwise be recorded as sealed before a time that is earlier than its seal. <b>And it has to have been validated by the values of
    /// <paramref name="chain"/>,</b> its time validation and its allowed clock offset, and not by others that the caller has. Its margin is that offset, and
    /// nothing here can tell if it was allowed to be wrong by more.</param>
    /// <param name="validatedBy">What the current time was validated against, or <see langword="null"/> if it was not. For a chain that goes by the system
    /// clock that is <see cref="BackupTimeValidation.SystemClock"/>.</param>
    /// <param name="limits">What a service adds. A trim by a run or for a chain-level call has <see cref="BackupTrimLimits.None"/>.</param>
    /// <exception cref="ArgumentException">The current time is not in UTC, or the time at which the close was received is missing
    /// (<see cref="BackupTrimLimits.RequiresTimesOfReceiving"/>).</exception>
    public BackupTrimDecision(BackupChainInfoFile chain, DateTime now, BackupTimeValidation? validatedBy, BackupTrimLimits limits)
    {
        if (now.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The time must be in UTC.", nameof(now));

        if (limits is { RequiresTimesOfReceiving: true, LowestCloseTime: null } && chain is { Closing: not null, IsBeingDeleted: false })
            throw new ArgumentException("The time at which the close of the chain was received is missing.", nameof(limits));

        bool goesBySystemClock = chain.TimeValidation is BackupTimeValidation.SystemClock;

        _chain = chain;
        _limits = limits;
        _now = now;
        IsTimeValidated = goesBySystemClock ? validatedBy is not null : validatedBy is BackupTimeValidation.ReferenceSource;

        if (IsTimeValidated)
        {
            var offset = validatedBy is BackupTimeValidation.ReferenceSource ? chain.AllowedClockOffset : TimeSpan.Zero;
            var retention = chain.Retention > limits.MinimumRetention ? chain.Retention : limits.MinimumRetention;
            _cutoff = new BackupTimeCutoff(now, retention > TimeSpan.MaxValue - offset ? TimeSpan.MaxValue : retention + offset);
        }

        TrimmedThroughRun = chain.TrimmedThrough?.Run ?? 0;

        if (limits.TrimmedThroughRun is { } trimmedThroughRun)
            TrimmedThroughRun = Math.Min(TrimmedThroughRun, trimmedThroughRun);

        _lastFreeRun = _expiredThrough = TrimmedThroughRun;

        var trimmedTime = chain.TrimmedThrough?.Time ?? default;

        // A run that was trimmed was old, so a time that is still to come is from a system clock that was wrong. It would keep every later run from counting.
        // It is ignored only until it has come. If no trim has replaced it by then, since the retention is longer than that, it counts again: the runs that
        // were sealed before it have no time of their own any more and go by the first one after it, which only delays them.
        if (!goesBySystemClock && trimmedTime - now > 2 * chain.AllowedClockOffset)
            trimmedTime = default;

        _times = new BackupCountedTimes(TrimmedThroughRun, trimmedTime, chain.SealedBefore, countsSystemClock: goesBySystemClock);
    }

    /// <summary>
    /// Gets a value indicating whether the current time is validated as the chain asks for. If it is not, nothing expires and nothing is recorded, and the trim
    /// is to be reported as skipped.
    /// </summary>
    public bool IsTimeValidated { get; }

    /// <summary>
    /// Gets the run that the chain was trimmed through before, or 0. Manifests up to it are what an interrupted trim left: their files are deleted whatever
    /// their age, and adding them changes nothing.
    /// </summary>
    public long TrimmedThroughRun { get; }

    /// <summary>
    /// Gets a value indicating whether nothing more expires, whatever the manifests are that were not added yet. They still matter for what
    /// <see cref="Complete"/> returns.
    /// </summary>
    public bool IsDecided => _cutoff.IsEmpty || _chain.IsBeingDeleted || _isTooLate || (_isBlocked && _lastFreeRun <= _expiredThrough);

    /// <summary>
    /// Adds the next manifest.
    /// </summary>
    /// <param name="manifest">The header of the manifest, which is committed and undamaged.</param>
    /// <param name="lowestTime">The time that the runs of the manifest count as no older than, in UTC, or <see langword="null"/> if there is none. A service
    /// gives the latest time at which it received one of them (see <see cref="BackupTrimLimits"/> for the clock that it is from).</param>
    /// <returns>The last run that has expired, if there are more than before, and otherwise <see langword="null"/>. Every manifest up to it has: those that
    /// were added earlier and had to wait for this one too. <b>The time is the one to record</b> with each of them when the chain is trimmed through it
    /// (<see cref="BackupChainInfoFile.TrimmedThrough"/>). It is one by which all of them had certainly finished reading.</returns>
    /// <exception cref="ArgumentException">The manifest is of another chain or not after the one before it, or the time is not in UTC, or is missing where it
    /// is required (<see cref="BackupTrimLimits.RequiresTimesOfReceiving"/>).</exception>
    public BackupRunBound? Add(ManifestHeader manifest, DateTime? lowestTime)
    {
        if (lowestTime is { Kind: not DateTimeKind.Utc })
            throw new ArgumentException("The time must be in UTC.", nameof(lowestTime));

        if (manifest.ChainId != _chain.ChainId)
            throw new ArgumentException($"The manifest is of the chain '{manifest.ChainId}' and not of '{_chain.ChainId}'.", nameof(manifest));

        var expired = Begin(manifest.LastRun);

        if (manifest.LastRun <= TrimmedThroughRun)
            return null;

        if (lowestTime is null && _limits.RequiresTimesOfReceiving)
            throw new ArgumentException($"The time at which the run {manifest.LastRun} was received is missing.", nameof(lowestTime));

        if (lowestTime > _newestRunTime)
            _newestRunTime = lowestTime.Value;

        if (lowestTime is { } lowest && !_cutoff.IncludesOfUnknownClock(lowest))
        {
            _isBlocked = true;
        }
        else if (manifest.LastRun > (_chain.AsOf?.Run ?? 0))
        {
            // Before the base has completed there is only its own manifest, which names no file.
            if (!_isBlocked && _chain.AsOf is not null)
                _firstUnfinishedRun = manifest.LastRun;

            _isBlocked = true;
        }

        if (!_isBlocked)
            _lastFreeRun = manifest.LastRun;

        var problem = _times.Add(manifest);
        var times = manifest.Times;

        // That includes a time that the system clock validated, where the chain goes by a reference source.
        if (problem is RestoreStepOverReason.NotValidated || times.ValidatedBy is not { } timesValidatedBy)
            return expired;

        if (times.SealedAt > _newestRunTime)
            _newestRunTime = times.SealedAt;

        // Also one that does not count. The runs before it go by a later one, which can say that it was sealed earlier, or have the smaller margin.
        if (!_cutoff.Includes(times.SealedAt, timesValidatedBy))
            _isTooLate = true;

        return problem is null ? UseTime(times.ReadTo) ?? expired : expired;
    }

    /// <summary>
    /// Adds the next manifest where that is damaged. It has no time that can be used, and neither it nor any manifest after it expires, nor the chain if it is closed.
    /// </summary>
    /// <param name="run">The last run of the manifest, which is its name.</param>
    /// <returns>As <see cref="Add"/>, for the manifests before it.</returns>
    /// <exception cref="ArgumentException">The manifest is not after the one before it.</exception>
    public BackupRunBound? AddDamaged(long run)
    {
        var expired = Begin(run);

        if (run > TrimmedThroughRun)
            _isBlocked = _hasDamaged = true;

        return expired;
    }

    /// <summary>
    /// Says what remains to be done once every manifest was added. For a chain whose removal has begun, none has to be.
    /// </summary>
    public BackupTrimEnd Complete()
    {
        if (_chain.IsBeingDeleted)
            return new() { IsChainExpired = true };

        var expired = UseRecordBefore(long.MaxValue);

        if (!IsTimeValidated)
            return new();

        // The times in chain.info are rounded up, which the last second that can be written has no room for.
        bool canRecord = _now <= _lastSecond;
        bool isCloseExpired = IsCloseExpired();

        // That of the runs whose times are known. A damaged manifest has none that can count, and nothing shows then that every run is old enough.
        bool isNewestRunExpired = _cutoff.IncludesOfUnknownClock(_newestRunTime);

        return new()
        {
            Expired = expired,
            UnfinishedRun = _isUnfinishedRunOld ? _firstUnfinishedRun : null,
            NewSealedBefore = canRecord && NeedsRecord(out long newestRun) ? new BackupRunBound(newestRun, _now) : null,
            NewCloseTime = canRecord && _chain.Closing is { Time: null } ? BackupTime.RoundUp(_now) : null,
            IsChainExpired = isCloseExpired && isNewestRunExpired && !_hasDamaged,
            TimeThatKeepsChain = isCloseExpired && !isNewestRunExpired ? _newestRunTime : null,
            IsTimeBeforeNewestRun = _now < _times.Newest || _now < _chain.TrimmedThrough?.Time,
        };
    }

    private BackupRunBound? Begin(long run)
    {
        if (run <= _previousRun)
            throw new ArgumentException("The manifests are not in the order of their runs.", nameof(run));

        var expired = UseRecordBefore(run);
        _previousRun = run;

        return expired;
    }

    private BackupRunBound? UseRecordBefore(long run)
    {
        if (!_times.TryUseRecordBefore(run, out var record))
            return null;

        _lastRunOfRecord = _previousRun;

        if (!_cutoff.IncludesOfUnknownClock(record.Time))
            _isTooLate = true;

        return UseTime(record.Time);
    }

    // Uses a time that counts, for every run that was added so far, unless a time that is not old enough was found.
    private BackupRunBound? UseTime(DateTime readTo)
    {
        if (_firstUnfinishedRun > 0 && !_isTooLate)
            _isUnfinishedRunOld = true;

        if (IsDecided || _lastFreeRun <= _expiredThrough)
            return null;

        _expiredThrough = _lastFreeRun;
        return new BackupRunBound(_lastFreeRun, readTo);
    }

    // Whether the newest run has no effective time, so that nothing would ever let it expire if no run came after it.
    private bool NeedsRecord(out long newestRun)
    {
        newestRun = 0;

        if (_chain.AsOf is not { } asOf)
            return false;

        // The newest manifest is one ahead of chain.info after an interruption.
        newestRun = Math.Max(asOf.Run, _previousRun);

        // A record is kept until the runs that it is about were trimmed. With one that is replaced at every trim they would always look new, and never expire.
        // And a time before one that counts would not count itself.
        return newestRun > _times.LastRun && _lastRunOfRecord <= _expiredThrough && _now >= _times.Newest;
    }

    // By its own time. The close came after every run, so the chain has expired only if the newest time of a run is old enough too.
    private bool IsCloseExpired()
    {
        return _chain.Closing is { Time: { } time } && _cutoff.IncludesOfUnknownClock(time)
            && _cutoff.IncludesOfUnknownClock(_limits.LowestCloseTime ?? default);
    }
}
