namespace FulcrumFS;

// A clock that only moves when a test sets or advances it. It has two readings, as a real clock does: the system time, which a test can set to anything,
// and the monotonic time, which only Advance moves. Setting UtcNow alone is a system clock that jumps.
//
// Its own timers are real ones, which the owners' health checks run on. ManualTimers is a clock with the same readings whose timers are manual: each
// fires on the thread that calls Advance, once the monotonic time has reached its due time, so a test of the schedule decides when anything fires.
internal sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    // Past this many firings in one call to Advance a timer that keeps setting itself for now is a fault of the test.
    private const int MaxFiringsAtOnce = 10_000;

    private readonly Lock _timerSync = new();
    private readonly List<ManualTimer> _timers = [];
    private long _utcTicks = utcNow.UtcTicks;
    private long _timestamp;

    public DateTimeOffset UtcNow
    {
        get => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);
        set => Volatile.Write(ref _utcTicks, value.UtcTicks);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    // A clock with this one's readings whose timers fire only when Advance reaches their due time.
    public TimeProvider ManualTimers => field ??= new ManualTimerClock(this);

    // The number of manual timers that are set.
    public int ManualTimersSet
    {
        get {
            lock (_timerSync)
                return _timers.Count(t => t.DueAt is not long.MaxValue);
        }
    }

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public override long GetTimestamp() => Volatile.Read(ref _timestamp);

    // Moves both readings on, and fires the manual timers whose due time has come, in the order of their due times, on this thread. A delta of zero
    // fires those that are due now.
    public void Advance(TimeSpan delta)
    {
        Interlocked.Add(ref _utcTicks, delta.Ticks);
        Interlocked.Add(ref _timestamp, delta.Ticks);

        FireDueTimers();
    }

    private void FireDueTimers()
    {
        for (int fired = 0; fired < MaxFiringsAtOnce; fired++)
        {
            ManualTimer? due = null;

            lock (_timerSync)
            {
                long now = GetTimestamp();

                foreach (var timer in _timers)
                {
                    if (timer.DueAt <= now && (due is null || timer.DueAt < due.DueAt))
                        due = timer;
                }

                if (due is null)
                    return;

                due.DueAt = due.Period > 0 ? now + due.Period : long.MaxValue;
            }

            due.Fire();
        }

        throw new InvalidOperationException("A manual timer keeps setting itself for now.");
    }

    private sealed class ManualTimerClock(ManualTimeProvider clock) : TimeProvider
    {
        public override long TimestampFrequency => clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(clock, callback, state);

            lock (clock._timerSync)
                clock._timers.Add(timer);

            timer.Change(dueTime, period);
            return timer;
        }
    }

    private sealed class ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        // The monotonic reading at which it fires, or long.MaxValue; and its period in ticks, or zero. Under the clock's lock of the timers.
        public long DueAt { get; set; } = long.MaxValue;

        public long Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._timerSync)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.GetTimestamp() + Math.Max(dueTime.Ticks, 0);
                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;

                return clock._timers.Contains(this);
            }
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._timerSync)
                clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
