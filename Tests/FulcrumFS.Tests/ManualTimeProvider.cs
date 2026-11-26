namespace FulcrumFS;

// A clock that only moves when a test sets or advances it. It has two readings, as a real clock does: the system time, which a test can set to anything,
// and the monotonic time, which only Advance moves. Setting UtcNow alone is a system clock that jumps.
internal sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    private long _utcTicks = utcNow.UtcTicks;
    private long _timestamp;

    public DateTimeOffset UtcNow
    {
        get => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);
        set => Volatile.Write(ref _utcTicks, value.UtcTicks);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public override long GetTimestamp() => Volatile.Read(ref _timestamp);

    public void Advance(TimeSpan delta)
    {
        Interlocked.Add(ref _utcTicks, delta.Ticks);
        Interlocked.Add(ref _timestamp, delta.Ticks);
    }
}
