namespace FulcrumFS.Journal;

/// <summary>
/// Formats and parses the UTC times in the names and the lines of the journal without allocating: <c>yyyyMMdd</c>, then optionally <c>THHmmssZ</c>.
/// Parsing is strict: ASCII digits only, exactly the width of the form, and a time that exists.
/// </summary>
internal static class JournalTime
{
    /// <summary>
    /// The number of characters of a date: <c>yyyyMMdd</c>.
    /// </summary>
    public const int DateLength = 8;

    /// <summary>
    /// The number of characters of a time to the second: <c>yyyyMMddTHHmmssZ</c>.
    /// </summary>
    public const int SecondsLength = 16;

    /// <summary>
    /// Writes a time in the form whose length the destination has: <see cref="DateLength"/> or <see cref="SecondsLength"/> characters.
    /// </summary>
    public static void Format(DateTime utcTime, Span<char> destination)
    {
        WriteDigits(destination[..4], utcTime.Year);
        WriteDigits(destination.Slice(4, 2), utcTime.Month);
        WriteDigits(destination.Slice(6, 2), utcTime.Day);

        if (destination.Length is DateLength)
            return;

        if (destination.Length is not SecondsLength)
            throw new ArgumentException("The destination does not have the length of a journal time.", nameof(destination));

        destination[8] = 'T';
        WriteDigits(destination.Slice(9, 2), utcTime.Hour);
        WriteDigits(destination.Slice(11, 2), utcTime.Minute);
        WriteDigits(destination.Slice(13, 2), utcTime.Second);
        destination[^1] = 'Z';
    }

    /// <summary>
    /// Parses a time in the form whose length the text has.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> s, out DateTime utcTime)
    {
        utcTime = default;

        if (s.Length is not (DateLength or SecondsLength))
            return false;

        if (!TryReadDigits(s[..4], out int year) || !TryReadDigits(s.Slice(4, 2), out int month) || !TryReadDigits(s.Slice(6, 2), out int day))
            return false;

        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            return false;

        int hour = 0;
        int minute = 0;
        int second = 0;

        if (s.Length is not DateLength)
        {
            if (s[8] is not 'T' || s[^1] is not 'Z')
                return false;

            if (!TryReadDigits(s.Slice(9, 2), out hour) || !TryReadDigits(s.Slice(11, 2), out minute) || !TryReadDigits(s.Slice(13, 2), out second))
                return false;

            if (hour > 23 || minute > 59 || second > 59)
                return false;
        }

        utcTime = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);
        return true;
    }

    /// <summary>
    /// Returns the time as a UTC time: a time of unspecified kind is taken to be UTC already.
    /// </summary>
    public static DateTime ToUtc(DateTime time) => time.Kind is DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime();

    private static void WriteDigits(Span<char> destination, int value)
    {
        for (int i = destination.Length - 1; i >= 0; i--)
        {
            destination[i] = (char)('0' + (value % 10));
            value /= 10;
        }
    }

    private static bool TryReadDigits(ReadOnlySpan<char> s, out int value)
    {
        value = 0;

        foreach (char c in s)
        {
            // Other digit characters, which the framework's parsers accept, are not what the repository writes.
            if (c is < '0' or > '9')
                return false;

            value = (value * 10) + (c - '0');
        }

        return true;
    }
}
