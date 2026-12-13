namespace FulcrumFS;

/// <summary>
/// The scheduler of the process (strictly, of the assembly load context): one timer that starts the scheduled housekeeping runs of every instance in
/// the order they fall due, at most <see cref="RepoHousekeepingSchedule.MaxRunsAtOnce"/> of them inside their steps at once (the plan's 7.7).
/// </summary>
/// <remarks>
/// <para>
/// <b>What it knows of an instance</b> is one due time, which the instance sets (see <see cref="Entry.SetDue"/>), and the instance itself, which it
/// holds weakly: an instance that is never disposed is dropped once it has been collected, and the finalizer of its lock handle releases the lock.
/// What makes a run due, and whether one is due when the time comes, is the instance's to work out (see <see cref="RepoHousekeeping"/>). The
/// scheduler calls it outside its own lock: when its time comes, to ask whether a run is due, and to start the run once a place is free.</para>
/// <para>
/// <b>A place</b> covers the steps of one scheduled run in the repository. Called runs take none. A run gives its place up when it ends, or, once it
/// has had its place for as long as its interval or one hour, whichever is shorter, the scheduler takes the place back and the run goes on (see
/// <see cref="Place"/>), so that four runs that hang do not stop the housekeeping of every other repository in the process. A run that falls due
/// while every place is taken waits for one, in the order it fell due.</para>
/// <para>
/// <b>Nothing escapes the timer's callback</b>, and a run that throws does not take the process down: what a run throws is caught where the run is
/// started.</para>
/// <para>
/// <b>The clock</b> is the engine's internal one (decision 75): <see cref="Shared"/> runs on the system clock, which every instance of the library
/// is on. The library's own tests make a scheduler of their own on a clock they move.</para>
/// </remarks>
internal sealed class RepoHousekeepingScheduler
{
    // The longest time the timer is set for at once. A due time further away is reached in steps, each of which finds nothing due yet.
    private static readonly TimeSpan MaxTimerDue = TimeSpan.FromDays(1);
    private static readonly TimeSpan OneMillisecond = TimeSpan.FromMilliseconds(1);

    private static RepoHousekeepingScheduler? _shared;

    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly int _maxRunsAtOnce;

    // Guards everything below. Held for a few instructions, never across a call into an instance.
    private readonly Lock _sync = new();

    // The instances that have a due time, by their due time, and those that have fallen due and wait for a place, in that order.
    private readonly PriorityQueue<Entry, long> _due = new();
    private readonly Queue<Entry> _ready = new();

    // The places that are taken, and the reading of the clock that the timer is set for, or long.MaxValue if it is not set.
    private readonly List<Place> _places = [];
    private long _timerAt = long.MaxValue;

    // The runs that were started and have not returned, their events included. Changed with interlocked operations.
    private int _activeRuns;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoHousekeepingScheduler"/> class.
    /// </summary>
    /// <param name="clock">The clock that the due times are readings of: the one that the instances it serves are on.</param>
    /// <param name="timers">What creates the timer, or <see langword="null"/> for <paramref name="clock"/>. Its readings must be those of the clock.
    /// </param>
    /// <param name="maxRunsAtOnce">The most scheduled runs inside their steps at once.</param>
    public RepoHousekeepingScheduler(TimeProvider clock, TimeProvider? timers = null, int maxRunsAtOnce = RepoHousekeepingSchedule.MaxRunsAtOnce)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRunsAtOnce, 1);

        _clock = clock;
        _maxRunsAtOnce = maxRunsAtOnce;

        // A timer keeps the execution context of whoever creates it, and every scheduled run of every repository of the process would then
        // run under what was ambient where the first repository happened to be made: a request's scope, an activity. So it is created with
        // none, and the runs that it starts have none.
        bool isFlowSuppressed = ExecutionContext.IsFlowSuppressed();
        var flow = isFlowSuppressed ? default : ExecutionContext.SuppressFlow();

        try
        {
            _timer = (timers ?? clock).CreateTimer(
                static state => ((RepoHousekeepingScheduler)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        finally
        {
            if (!isFlowSuppressed)
                flow.Undo();
        }
    }

    /// <summary>
    /// Gets the scheduler of the process, on the system clock.
    /// </summary>
    public static RepoHousekeepingScheduler Shared => LazyInitializer.EnsureInitialized(ref _shared, static () => new(TimeProvider.System));

    /// <summary>
    /// Gets the clock that the due times are readings of.
    /// </summary>
    public TimeProvider Clock => _clock;

    /// <summary>
    /// Gets the number of places that are taken.
    /// </summary>
    internal int RunningCount
    {
        get {
            lock (_sync)
                return _places.Count;
        }
    }

    /// <summary>
    /// Gets the number of instances whose run has fallen due and waits for a place.
    /// </summary>
    internal int WaitingCount
    {
        get {
            lock (_sync)
                return _ready.Count;
        }
    }

    /// <summary>
    /// Gets the number of instances that have a due time.
    /// </summary>
    internal int DueCount
    {
        get {
            lock (_sync)
                return _due.Count;
        }
    }

    /// <summary>
    /// Gets the number of runs that the scheduler started and that have not returned, the raising of their events included.
    /// </summary>
    internal int ActiveRunCount => Volatile.Read(ref _activeRuns);

    /// <summary>
    /// Registers an instance, which has no due time until it sets one.
    /// </summary>
    public Entry Register(RepoHousekeeping instance) => new(this, instance);

    private void OnTimer()
    {
        try
        {
            Pump();
        }
        catch
        {
            // Nothing escapes the timer's callback. What failed is tried again at the next due time that is set.
        }
    }

    // Takes back the places of runs that have had theirs too long, asks each instance whose time has come whether a run is due, starts the runs
    // that have a place, and sets the timer for what comes next.
    private void Pump()
    {
        List<Entry>? fell = null;

        lock (_sync)
        {
            _timerAt = long.MaxValue;
            long now = _clock.GetTimestamp();

            for (int i = _places.Count - 1; i >= 0; i--)
            {
                if (_places[i].Deadline <= now)
                {
                    _places[i].IsOverrun = true;
                    _places.RemoveAt(i);
                }
            }

            while (_due.TryPeek(out var entry, out long at) && at <= now)
            {
                _due.Dequeue();
                entry.DueAt = long.MaxValue;
                (fell ??= []).Add(entry);
            }
        }

        if (fell is not null)
        {
            foreach (var entry in fell)
            {
                // An instance that has been collected is dropped; one that has a run due waits for a place. The instance has set its next due
                // time itself otherwise.
                if (entry.Target.TryGetTarget(out var instance) && instance.OnFellDue())
                    Enqueue(entry);
            }
        }

        StartReady();
        Arm();
    }

    private void Enqueue(Entry entry)
    {
        lock (_sync)
        {
            if (entry.IsReady)
                return;

            entry.IsReady = true;
            _ready.Enqueue(entry);
        }
    }

    // Starts the runs that wait, as places come free, in the order they fell due.
    private void StartReady()
    {
        while (true)
        {
            RepoHousekeeping? instance = null;
            Place? place = null;

            lock (_sync)
            {
                while (_places.Count < _maxRunsAtOnce && _ready.TryDequeue(out var entry))
                {
                    entry.IsReady = false;

                    if (entry.Target.TryGetTarget(out instance))
                    {
                        place = new Place(this, _clock.GetTimestamp() + ToReadings(_clock, instance.PlaceTime));
                        _places.Add(place);
                        break;
                    }
                }
            }

            if (place is null)
                return;

            // The run goes on by itself: nothing of it runs on the timer's thread.
            var run = instance!;
            var taken = place;

            Interlocked.Increment(ref _activeRuns);
            _ = Task.Run(() => RunAsync(run, taken));
        }
    }

    private async Task RunAsync(RepoHousekeeping instance, Place place)
    {
        try
        {
            await instance.RunScheduledAsync(place).ConfigureAwait(false);
        }
        catch
        {
            // A scheduled run does not throw by design, and nothing waits for it. Whatever it did throw must not take the process down.
        }
        finally
        {
            place.Release();
            Interlocked.Decrement(ref _activeRuns);
        }
    }

    // Sets the timer for the earliest due time or the earliest end of a place, if that is not what it is set for.
    private void Arm()
    {
        lock (_sync)
        {
            long next = _due.TryPeek(out _, out long at) ? at : long.MaxValue;

            foreach (var place in _places)
                next = Math.Min(next, place.Deadline);

            if (next == _timerAt)
                return;

            _timerAt = next;

            if (next is long.MaxValue)
            {
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                return;
            }

            long now = _clock.GetTimestamp();
            var due = next <= now ? TimeSpan.Zero : _clock.GetElapsedTime(now, next);

            if (due > MaxTimerDue)
                due = MaxTimerDue;

            // A due time less than a millisecond away is still in the future, and a timer of the system counts in whole milliseconds: one that
            // is set for less fires at once, finds nothing due and is set again, until the time has come. So it is set for a whole one.
            if (due < OneMillisecond && next > now)
                due = OneMillisecond;

            _timer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Returns a time as a length in the readings of a clock, rounded up, and never more than a quarter of what a reading holds, so that a reading
    /// plus a length never overflows.
    /// </summary>
    internal static long ToReadings(TimeProvider clock, TimeSpan time)
    {
        double readings = Math.Ceiling(time.Ticks * (double)clock.TimestampFrequency / TimeSpan.TicksPerSecond);
        return readings >= long.MaxValue / 4 ? long.MaxValue / 4 : (long)readings;
    }

    /// <summary>
    /// What the scheduler knows of one instance: the instance, held weakly, and its due time. The instance holds it.
    /// </summary>
    public sealed class Entry
    {
        private readonly RepoHousekeepingScheduler _scheduler;

        internal Entry(RepoHousekeepingScheduler scheduler, RepoHousekeeping instance)
        {
            _scheduler = scheduler;
            Target = new(instance);
        }

        /// <summary>
        /// Gets the scheduler.
        /// </summary>
        public RepoHousekeepingScheduler Scheduler => _scheduler;

        internal WeakReference<RepoHousekeeping> Target { get; }

        // The due time that the entry is in the queue under, or long.MaxValue if it is not in it. Under the scheduler's lock.
        internal long DueAt { get; set; } = long.MaxValue;

        // Whether the entry waits for a place. Under the scheduler's lock.
        internal bool IsReady { get; set; }

        /// <summary>
        /// Sets the time at which the scheduler asks the instance whether a run is due (see <see cref="RepoHousekeeping.OnFellDue"/>), as a reading of
        /// the scheduler's clock, or <see cref="long.MaxValue"/> for none. A time that has come is asked about at once.
        /// </summary>
        /// <remarks>
        /// It takes the scheduler's lock, and never calls the instance: the instance calls it from inside its own lock.
        /// </remarks>
        public void SetDue(long dueAt)
        {
            var scheduler = _scheduler;

            lock (scheduler._sync)
            {
                if (dueAt == DueAt)
                    return;

                if (DueAt is not long.MaxValue)
                    scheduler._due.Remove(this, out _, out _);

                DueAt = dueAt;

                if (dueAt is not long.MaxValue)
                    scheduler._due.Enqueue(this, dueAt);

                if (dueAt >= scheduler._timerAt)
                    return;
            }

            scheduler.Arm();
        }
    }

    /// <summary>
    /// The place of one scheduled run (see the remarks of <see cref="RepoHousekeepingScheduler"/>).
    /// </summary>
    public sealed class Place
    {
        private readonly RepoHousekeepingScheduler _scheduler;

        internal Place(RepoHousekeepingScheduler scheduler, long deadline)
        {
            _scheduler = scheduler;
            Deadline = deadline;
        }

        // The reading of the clock at which the scheduler takes the place back.
        internal long Deadline { get; }

        // Whether the scheduler took the place back. Under the scheduler's lock.
        internal bool IsOverrun { get; set; }

        // Whether the run gave the place up. Under the scheduler's lock.
        internal bool IsReleased { get; private set; }

        /// <summary>
        /// Gives the place up, if the run has not already, and starts the run that waits for one, if any does.
        /// </summary>
        /// <returns>Whether the run overran: the scheduler took the place back before the run gave it up.</returns>
        public bool Release()
        {
            var scheduler = _scheduler;
            bool isOverrun;

            lock (scheduler._sync)
            {
                isOverrun = IsOverrun;

                if (IsReleased)
                    return isOverrun;

                IsReleased = true;

                if (isOverrun)
                    return true;

                scheduler._places.Remove(this);
            }

            scheduler.StartReady();
            scheduler.Arm();

            return false;
        }
    }
}
