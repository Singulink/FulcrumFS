namespace FulcrumFS;

/// <summary>
/// The housekeeping schedule of an instance: whether the instance makes its own housekeeping runs, and the shortest time between two of them (the
/// plan's 7.7, decision 69). It is required and has no default here. The public option <c>Housekeeping</c> takes these members, with these names
/// and arguments, at the change-over of the public types, with <c>Every(15 minutes)</c> for its default (<see cref="DefaultInterval"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>The interval is the shortest time between two scheduled runs, not a period.</b> Each run works out when the next is due, and the instance
/// sleeps until then; with nothing due it does no I/O (see <see cref="RepoHousekeeping"/>). The one exception is a commit under
/// <see cref="RepoRemovalRule.AtCommit"/> that left something it could not remove, which makes a run due sooner, with a floor of its own
/// (<see cref="SettlingTime"/>).</para>
/// <para>
/// <b>The constants</b> of the schedule are here, together, as the plan proposes them (section 19, item 7): the settling time, the spread of a
/// due time, the number of scheduled runs at once in a process, the longest backoff, the longest time a run keeps its place, and when the
/// housekeeping counts as overdue.</para>
/// </remarks>
internal sealed class RepoHousekeepingSchedule
{
    /// <summary>
    /// The part of an interval by which each due time that is counted in intervals is lengthened at most: a tenth. It is never shortened, so that
    /// many instances do not fall due together and no two runs are closer than the interval.
    /// </summary>
    public const int SpreadDivisor = 10;

    /// <summary>
    /// The most scheduled runs that are inside their steps at once in a process: four. Called runs take no place.
    /// </summary>
    public const int MaxRunsAtOnce = 4;

    /// <summary>
    /// The length of the lines that no run has consumed past which a run is due after the settling time, and under <see cref="Manual"/> the
    /// housekeeping is reported as overdue: 16 MB, the size of the plan's 5.1.
    /// </summary>
    public const long OverdueJournalLength = 16L * 1024 * 1024;

    /// <summary>
    /// The shortest interval that <see cref="Every"/> takes: one minute.
    /// </summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest interval that <see cref="Every"/> takes: seven days.
    /// </summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(7);

    /// <summary>
    /// The interval of the default schedule of the public option: 15 minutes, the cadence the plan is sized for under a policy.
    /// </summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The settling time: one minute. A run that something made due "soon" waits this long, so that what comes in a burst is served by one run:
    /// after a session start, after a take that found a run due, after a commit under <see cref="RepoRemovalRule.AtCommit"/> that left something,
    /// and when the lines that no run has consumed pass <see cref="OverdueJournalLength"/>. No scheduled run is due sooner than this after the last
    /// run ended.
    /// </summary>
    public static readonly TimeSpan SettlingTime = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest backoff after runs in a row that did not complete: one hour, or the interval if that is longer.
    /// </summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    /// <summary>
    /// The longest time a scheduled run keeps its place: one hour, or the interval if that is shorter. The run goes on after it gives its place
    /// up, and its result says that it overran.
    /// </summary>
    public static readonly TimeSpan MaxPlaceTime = TimeSpan.FromHours(1);

    /// <summary>
    /// How old the last completed run may be before a session start reports the housekeeping as overdue: one week (decision 128).
    /// </summary>
    public static readonly TimeSpan OverdueAge = TimeSpan.FromDays(7);

    private RepoHousekeepingSchedule(TimeSpan? interval) => Interval = interval;

    /// <summary>
    /// Gets the schedule under which the instance makes no runs of its own: housekeeping is made by calls only. The lines that no run has consumed
    /// are still watched, and their passing <see cref="OverdueJournalLength"/> is reported as overdue.
    /// </summary>
    public static RepoHousekeepingSchedule Manual { get; } = new(null);

    /// <summary>
    /// Gets the shortest time between two scheduled runs, or <see langword="null"/> under <see cref="Manual"/>.
    /// </summary>
    public TimeSpan? Interval { get; }

    /// <summary>
    /// Gets a value indicating whether the schedule is <see cref="Manual"/>.
    /// </summary>
    public bool IsManual => Interval is null;

    /// <summary>
    /// Gets the schedule under which the instance makes its own runs, no two of them closer than an interval.
    /// </summary>
    /// <param name="interval">The shortest time between two scheduled runs: from <see cref="MinInterval"/> to <see cref="MaxInterval"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">The interval is out of range.</exception>
    public static RepoHousekeepingSchedule Every(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, MinInterval);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval, MaxInterval);

        return new(interval);
    }

    /// <inheritdoc/>
    public override string ToString() => Interval is { } interval ? $"Every({interval})" : nameof(Manual);
}
