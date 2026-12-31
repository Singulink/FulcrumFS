using System.Globalization;
using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// The strict text forms that the change sets, the manifests and the names of the backup share. Parsing accepts exactly what the repository writes and nothing
/// else, so that a line or a name it did not write is never taken for one of its own. Nothing here allocates.
/// </summary>
internal static class BackupText
{
    /// <summary>
    /// The number of digits of a run number.
    /// </summary>
    public const int RunLength = 10;

    /// <summary>
    /// The largest run number. The smallest is 1.
    /// </summary>
    public const long MaxRun = 9_999_999_999;

    /// <summary>
    /// The number of characters of an ID: a lowercase GUID with hyphens, as file IDs are written.
    /// </summary>
    public const int IdLength = 36;

    // The digits of the longest number, with its sign.
    private const int MaxNumberLength = 20;

    /// <summary>
    /// Throws if the number is not one that a run can have.
    /// </summary>
    public static void ThrowIfNotRun(long run, [CallerArgumentExpression(nameof(run))] string? paramName = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(run, 1, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(run, MaxRun, paramName);
    }

    /// <summary>
    /// Parses a run number: ten ASCII digits that are not all zero.
    /// </summary>
    public static bool TryParseRun(ReadOnlySpan<char> s, out long run)
    {
        run = 0;

        // Other digit characters are not what the repository writes.
        return s.Length is RunLength && !s.ContainsAnyExceptInRange('0', '9') &&
            long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out run) && run > 0;
    }

    /// <summary>
    /// Parses the ID of a repository, a chain or a change set, which is any GUID but the empty one.
    /// </summary>
    public static bool TryParseId(ReadOnlySpan<char> s, out Guid id)
    {
        id = default;

        // The GUID parser accepts upper case, which the repository never writes.
        return s.Length is IdLength && !s.ContainsAnyExcept("0123456789abcdef-") && Guid.TryParseExact(s, "D", out id) && id != Guid.Empty;
    }

    /// <summary>
    /// Parses the ID of a file.
    /// </summary>
    public static bool TryParseFileId(ReadOnlySpan<char> s, out Guid fileGuid) => TryParseId(s, out fileGuid) && FileId.IsValidGuid(fileGuid);

    /// <summary>
    /// Parses a whole number in its one spelling: a minus sign if it is negative, and its digits without leading zeros.
    /// </summary>
    public static bool TryParseNumber(ReadOnlySpan<char> s, out long number)
    {
        if (!long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number))
            return false;

        Span<char> spelling = stackalloc char[MaxNumberLength];
        number.TryFormat(spelling, out int length, default, CultureInfo.InvariantCulture);

        return s.SequenceEqual(spelling[..length]);
    }
}
