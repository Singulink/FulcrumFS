namespace FulcrumFS.Backup;

/// <summary>
/// Says which of the times that a chain records were certainly not after a moment: the one rule for the margins of recorded times, by which a trim and the
/// choice of the runs of a restore go (the plan's 10.5 and 11.1).
/// </summary>
/// <remarks>
/// <para>
/// <b>A time that a reference source validated</b> can be wrong by the offset that was allowed at that moment, which nothing records. It was at most the
/// largest that a policy can have (<see cref="BackupPolicy.MaxAllowedClockOffset"/>), so that is its margin, whatever the policy says now.</para>
/// <para>
/// <b>A time that the system clock validated</b> has none, since a policy that goes by that clock accepts it as it is.</para>
/// <para>
/// <b>A time whose clock is not known</b> has the margin of a reference source. Those are the times of <c>chain.info</c>, and those at which a service received
/// something. It is not the same as a time that was not validated, which says nothing and is never asked about: so the two have members of their own, and
/// neither takes <see langword="null"/>.</para>
/// <para>
/// The default value includes no time.</para>
/// </remarks>
internal readonly struct BackupTimeCutoff
{
    // The latest time that is included, of the system clock and of the others, or null if there is none that could be written.
    private readonly DateTime? _latestOfSystemClock;
    private readonly DateTime? _latest;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupTimeCutoff"/> struct.
    /// </summary>
    /// <param name="time">The time that the moment is counted back from, in UTC.</param>
    /// <param name="distance">How long before that the moment is. It is not negative, and can be longer than any time can be counted back.</param>
    public BackupTimeCutoff(DateTime time, TimeSpan distance)
    {
        // It is subtracted from the time, and never added to one that is recorded, so nothing overflows.
        long ticks = time.Ticks - distance.Ticks;
        long margin = BackupPolicy.MaxAllowedClockOffset.Ticks;

        _latestOfSystemClock = ticks < 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        _latest = ticks < margin ? null : new DateTime(ticks - margin, DateTimeKind.Utc);
    }

    /// <summary>
    /// Gets a value indicating whether no time at all is included, whichever clock it is from.
    /// </summary>
    public bool IsEmpty => _latestOfSystemClock is null;

    /// <summary>
    /// Returns <see langword="true"/> if a time that was validated was certainly not after the moment.
    /// </summary>
    public bool Includes(DateTime time, BackupTimeValidation validatedBy)
    {
        return time <= (validatedBy is BackupTimeValidation.SystemClock ? _latestOfSystemClock : _latest);
    }

    /// <summary>
    /// Returns <see langword="true"/> if a time of a clock that is not known was certainly not after the moment.
    /// </summary>
    public bool IncludesOfUnknownClock(DateTime time) => time <= _latest;
}
