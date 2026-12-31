namespace FulcrumFS.Backup;

/// <summary>
/// A reading of the system clock and of the monotonic clock at the same moment, as nearly as the two can be read: what shows that the system clock was set.
/// </summary>
/// <param name="UtcNow">The time of the system clock, in UTC.</param>
/// <param name="Timestamp">The reading of the monotonic clock, taken right before the system clock was read.</param>
/// <param name="IsTogether">Whether the two belong together. If not, the reading says nothing about whether the clock was set.</param>
internal readonly record struct ClockReading(DateTime UtcNow, long Timestamp, bool IsTogether)
{
    /// <summary>
    /// The longest time between the two readings, up to which they are of the same moment.
    /// </summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMilliseconds(10);

    // The thread was paused in the middle of a reading that is made again. That it is each time does not happen on a machine that works.
    private const int MaxTries = 5;

    /// <summary>
    /// Reads the monotonic clock, the system clock, and the monotonic clock again, and does so again if too much time passed in between. A pause between the two
    /// clocks would look like a step of the system clock, and would hide a real one that is as long.
    /// </summary>
    public static ClockReading Read(TimeProvider clock)
    {
        for (int tries = 1; ; tries++)
        {
            long before = clock.GetTimestamp();
            var utcNow = clock.GetUtcNow().UtcDateTime;
            bool isTogether = clock.GetElapsedTime(before, clock.GetTimestamp()) <= MaxGap;

            if (isTogether || tries is MaxTries)
                return new(utcNow, before, isTogether);
        }
    }
}
