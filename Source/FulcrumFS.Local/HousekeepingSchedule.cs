namespace FulcrumFS;

/// <summary>
/// Says when a repository instance runs its housekeeping.
/// </summary>
/// <remarks>
/// <para>
/// A housekeeping run keeps the repository in order: it consumes the records that transactions leave, removes deleted files as the
/// <see cref="DeletedFileRemoval"/> setting says, and resolves indeterminate files through the resolver. Every repository needs runs, also one that
/// only adds files: the records of every transaction stay until a run consumes them, and opening the repository reads what no run has consumed.</para>
/// <para>
/// Under <see cref="Every(TimeSpan)"/> the instance makes its own runs, which is the default with an interval of 15 minutes. Under
/// <see cref="Manual"/> the application runs housekeeping itself, through <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/>. A process
/// that lives for less than a minute never reaches a scheduled run: it runs housekeeping itself before it exits, or leaves housekeeping to a
/// longer-lived owner of the repository.</para>
/// </remarks>
public sealed class HousekeepingSchedule
{
    /// <summary>
    /// The part of an interval by which each due time that is counted in intervals is lengthened at most: a tenth. It is never shortened, so that
    /// many instances do not fall due together and the spread brings no two runs closer than the interval.
    /// </summary>
    internal const int SpreadDivisor = 10;

    /// <summary>
    /// The most scheduled runs that are inside their steps at once in a process: four. Called runs take no place.
    /// </summary>
    internal const int MaxRunsAtOnce = 4;

    /// <summary>
    /// The length of the lines that no run has consumed past which a run is due after the settling time, and under <see cref="Manual"/> the
    /// housekeeping is reported as overdue: 16 MB, the size of the plan's 5.1.
    /// </summary>
    internal const long OverdueJournalLength = 16L * 1024 * 1024;

    /// <summary>
    /// The shortest interval that <see cref="Every"/> takes: one minute.
    /// </summary>
    internal static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest interval that <see cref="Every"/> takes: seven days.
    /// </summary>
    internal static readonly TimeSpan MaxInterval = TimeSpan.FromDays(7);

    /// <summary>
    /// The interval of the default schedule of the public option: 15 minutes, the cadence the plan is sized for under a policy.
    /// </summary>
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The settling time: one minute. A run that something made due "soon" waits this long, so that what comes in a burst is served by one run:
    /// after a session start, after a take that found a run due, after a commit under <see cref="DeletedFileRemoval.AtCommit"/> that left something,
    /// and when the lines that no run has consumed pass <see cref="OverdueJournalLength"/>. No scheduled run is due sooner than this after the last
    /// run ended.
    /// </summary>
    internal static readonly TimeSpan SettlingTime = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest backoff after runs in a row that did not complete: one hour, or the interval if that is longer.
    /// </summary>
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    /// <summary>
    /// The longest time to the next scheduled run while a backup policy is attached: one day, since the backups on the targets are trimmed once a day.
    /// </summary>
    internal static readonly TimeSpan TrimInterval = TimeSpan.FromDays(1);

    /// <summary>
    /// The longest time a scheduled run keeps its place: one hour, or the interval if that is shorter. The run goes on after it gives its place
    /// up, and its result says that it overran.
    /// </summary>
    internal static readonly TimeSpan MaxPlaceTime = TimeSpan.FromHours(1);

    /// <summary>
    /// How old the last completed run may be before a session start reports the housekeeping as overdue: one week (decision 128).
    /// </summary>
    internal static readonly TimeSpan OverdueAge = TimeSpan.FromDays(7);

    // The constants of the schedule are those above, together: the settling time, the spread of a due time, the number of scheduled runs at once
    // in a process, the longest backoff, the longest time a run keeps its place, and when the housekeeping counts as overdue. The exceptions to
    // the interval as the shortest time between two scheduled runs are a commit under DeletedFileRemoval.AtCommit that left something it could not
    // remove, the lines that no run has consumed passing OverdueJournalLength, and a session start that left work: each makes a run due sooner,
    // with a floor of its own (SettlingTime).
    private HousekeepingSchedule(TimeSpan? interval) => Interval = interval;

    /// <summary>
    /// Gets the schedule under which the instance makes no housekeeping runs of its own: they are made only when the application runs housekeeping
    /// (see <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/>).
    /// </summary>
    /// <remarks>
    /// Choose it for a host with many repositories or with its own cleaning job, and for a test that asserts on what is on disk. The repository
    /// still reports when housekeeping is overdue.
    /// </remarks>
    public static HousekeepingSchedule Manual { get; } = new(null);

    /// <summary>
    /// Gets the usual shortest time between two scheduled runs (see <see cref="Every"/>), or <see langword="null"/> for <see cref="Manual"/>.
    /// </summary>
    public TimeSpan? Interval { get; }

    /// <summary>
    /// Gets a value indicating whether the schedule is <see cref="Manual"/>.
    /// </summary>
    internal bool IsManual => Interval is null;

    /// <summary>
    /// Returns the schedule under which the instance runs its housekeeping by itself when something is due, and as a rule not more often than the
    /// specified interval.
    /// </summary>
    /// <param name="interval">The usual shortest time between two scheduled runs. Must be between 1 minute and 7 days.</param>
    /// <remarks>
    /// <para>
    /// The interval is not a period. Each run works out when the next one is due from what it found, and with nothing due the instance does no I/O.
    /// A due time is lengthened by up to a tenth of the interval at random, so that many repositories do not fall due together.</para>
    /// <para>
    /// Three things make a run due sooner than the interval, though never sooner than a minute after the last run:</para>
    /// <list type="bullet">
    /// <item>a commit under <see cref="DeletedFileRemoval.AtCommit"/> that leaves a deleted file it could not remove;</item>
    /// <item>the records of transactions that no run has consumed growing past 16 MB;</item>
    /// <item>the instance starting to use the repository, or taking its lock again after losing it, and finding work that was left behind.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval"/> is less than 1 minute or more than 7 days.</exception>
    public static HousekeepingSchedule Every(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, MinInterval);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval, MaxInterval);

        return new(interval);
    }

    /// <summary>
    /// Returns a short text that names the schedule, such as <c>Every(00:15:00)</c> or <c>Manual</c>.
    /// </summary>
    public override string ToString() => Interval is { } interval ? $"Every({interval})" : nameof(Manual);
}
