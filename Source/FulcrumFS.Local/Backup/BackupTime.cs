using System.Globalization;

namespace FulcrumFS.Backup;

/// <summary>
/// The UTC times in the files of the backup, which are written to the second: <c>2026-11-11T02:00:00Z</c>.
/// </summary>
/// <remarks>
/// What is cut off by writing a time to the second must never make it say more than is true. A time by which something had certainly happened is
/// rounded up (<see cref="RoundUp"/>): one that was earlier than the truth would let a trim remove a backup too early or let a restore leave out a run it
/// needs. A time from which on something is certain is rounded down (<see cref="RoundDown"/>). The types that hold a time round it when they are created, so
/// that what is read back is equal to what was written.
/// </remarks>
internal static class BackupTime
{
    /// <summary>
    /// The number of characters of a time.
    /// </summary>
    public const int Length = 20;

    /// <summary>
    /// The format of a time, for the invariant culture.
    /// </summary>
    public const string Format = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";

    // The last whole second a DateTime can hold.
    private const long MaxTicks = 3155378975990000000;

    /// <summary>
    /// Returns a UTC time rounded down to the second.
    /// </summary>
    /// <exception cref="ArgumentException">The time is not in UTC.</exception>
    public static DateTime RoundDown(DateTime time)
    {
        ThrowIfNotUtc(time);
        return time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond));
    }

    /// <summary>
    /// Returns a UTC time rounded up to the second.
    /// </summary>
    /// <exception cref="ArgumentException">The time is not in UTC.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The time is in the last second a <see cref="DateTime"/> can hold.</exception>
    public static DateTime RoundUp(DateTime time)
    {
        ThrowIfNotUtc(time);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(time.Ticks, MaxTicks, nameof(time));

        long rest = time.Ticks % TimeSpan.TicksPerSecond;
        return rest is 0 ? time : time.AddTicks(TimeSpan.TicksPerSecond - rest);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <see cref="RoundUp"/> can round the UTC time.
    /// </summary>
    public static bool CanRoundUp(DateTime time) => time.Ticks <= MaxTicks;

    /// <summary>
    /// Returns the text of a time that is a whole second.
    /// </summary>
    public static string ToText(DateTime time) => time.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses the text of a time strictly: exactly what <see cref="ToText"/> returns.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> s, out DateTime time)
    {
        const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        return DateTime.TryParseExact(s, Format, CultureInfo.InvariantCulture, Styles, out time) && s.Length is Length;
    }

    private static void ThrowIfNotUtc(DateTime time)
    {
        if (time.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The time must be in UTC.", nameof(time));
    }
}
