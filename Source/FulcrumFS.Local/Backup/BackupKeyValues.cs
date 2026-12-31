using System.Collections.Immutable;
using System.Globalization;
using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// The values in the <c>key=value</c> files of the backup: how each is written, and what is accepted for it when it is read, which is any form that can only
/// mean one thing, as in the info file.
/// </summary>
internal static class BackupKeyValues
{
    /// <summary>
    /// The value of a flag that is set. A flag that is not set is not written.
    /// </summary>
    public const string FlagValue = "true";

    /// <summary>
    /// The character between the names of a list.
    /// </summary>
    public const char ListSeparator = ',';

    /// <summary>
    /// What <see cref="TryParseContent"/> accepts, for the problem of a value that it does not.
    /// </summary>
    public const string ExpectedContent = $"'{AllFiles}' or '{DeletedFilesOnly}'";

    // Between the ID of a target and what its chain holds. No ID has the character.
    private const char ContentSeparator = ':';

    private const string AllFiles = "all-files";
    private const string DeletedFilesOnly = "deleted-files-only";
    private const string ReferenceSource = "reference-source";
    private const string SystemClock = "system-clock";

    // The constant format of a time span, [d.]hh:mm:ss[.fffffff], in which hours are less than 24, so that "48:00:00" is refused and not read as 48 days.
    private const string TimeSpanFormat = "c";

    /// <summary>
    /// Returns the text of a whole number.
    /// </summary>
    public static string ToText(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Returns the text of a run number, which has ten digits.
    /// </summary>
    public static string ToRunText(long run) => run.ToString("D10", CultureInfo.InvariantCulture);

    /// <summary>
    /// Returns the text of an ID: a lowercase GUID with hyphens.
    /// </summary>
    public static string ToText(Guid id) => id.ToString("D");

    /// <summary>
    /// Returns the text of a time span, such as <c>90.00:00:00</c> for 90 days and <c>00:05:00</c> for 5 minutes.
    /// </summary>
    public static string ToText(TimeSpan value) => value.ToString(TimeSpanFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Returns the text of what times are validated against.
    /// </summary>
    public static string ToText(BackupTimeValidation value) => value is BackupTimeValidation.ReferenceSource ? ReferenceSource : SystemClock;

    /// <summary>
    /// Returns the text of what the chain of a target holds.
    /// </summary>
    public static string ToText(BackupTargetContent value) => value is BackupTargetContent.AllFiles ? AllFiles : DeletedFilesOnly;

    /// <summary>
    /// Returns the text of a list of targets, separated by commas: the ID of each, with what its chain holds after a colon unless that is all files.
    /// </summary>
    public static string ToText(IReadOnlyList<BackupPolicyTarget> targets)
    {
        return string.Join(
            ListSeparator, targets.Select(t => t.Content is BackupTargetContent.AllFiles ? t.Id : $"{t.Id}{ContentSeparator}{ToText(t.Content)}"));
    }

    /// <summary>
    /// Parses a version: a positive whole number. A plus sign and leading zeros are accepted.
    /// </summary>
    public static bool TryParseVersion(string s, out int version)
    {
        return int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out version) && version > 0;
    }

    /// <summary>
    /// Parses a size in bytes: a whole number that is not negative.
    /// </summary>
    public static bool TryParseBytes(string s, out long bytes)
    {
        return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out bytes) && bytes >= 0;
    }

    /// <summary>
    /// Parses a run number, with any number of leading zeros.
    /// </summary>
    public static bool TryParseRun(string s, out long run) => TryParseRun(s.AsSpan(), out run);

    /// <summary>
    /// Parses an ID in any form that the GUID parser reads, except the empty GUID.
    /// </summary>
    public static bool TryParseId(string s, out Guid id) => TryParseId(s.AsSpan(), out id);

    /// <summary>
    /// Parses a flag, which has no other value than <see cref="FlagValue"/>, in any case.
    /// </summary>
    public static bool TryParseFlag(string s, out bool isSet)
    {
        isSet = string.Equals(s, FlagValue, StringComparison.OrdinalIgnoreCase);
        return isSet;
    }

    /// <summary>
    /// Parses a time in any form that the invariant culture parses, as long as it names its time zone. The time is rounded up to the second, as every time in
    /// these files is one by which something had happened (see <see cref="BackupTime"/>).
    /// </summary>
    public static bool TryParseTime(string s, out DateTime time) => TryParseTime(s.AsSpan(), out time);

    /// <summary>
    /// Parses a run number and the ID of its change set, separated by blanks.
    /// </summary>
    public static bool TryParseReference(string s, out ChangeSetReference reference)
    {
        reference = default;

        if (!TrySplit(s, out var first, out var second) || !TryParseRun(first, out long run) || !TryParseId(second, out var id))
            return false;

        reference = new ChangeSetReference(run, id);
        return true;
    }

    /// <summary>
    /// Parses a run number and a time, separated by blanks.
    /// </summary>
    public static bool TryParseBound(string s, out BackupRunBound bound)
    {
        bound = default;

        if (!TrySplit(s, out var first, out var second) || !TryParseRun(first, out long run) || !TryParseTime(second, out var time))
            return false;

        bound = new BackupRunBound(run, time);
        return true;
    }

    /// <summary>
    /// Parses a retention, which is at least one day.
    /// </summary>
    public static bool TryParseRetention(string s, out TimeSpan retention) => TryParseTimeSpan(s, out retention) && retention >= BackupPolicy.MinRetention;

    /// <summary>
    /// Parses an allowed clock offset, which is between one second and one hour.
    /// </summary>
    public static bool TryParseAllowedClockOffset(string s, out TimeSpan offset)
    {
        return TryParseTimeSpan(s, out offset) && offset >= BackupPolicy.MinAllowedClockOffset && offset <= BackupPolicy.MaxAllowedClockOffset;
    }

    /// <summary>
    /// Parses what times are validated against, in any case.
    /// </summary>
    public static bool TryParseTimeValidation(string s, out BackupTimeValidation value)
    {
        value = string.Equals(s, SystemClock, StringComparison.OrdinalIgnoreCase) ? BackupTimeValidation.SystemClock : BackupTimeValidation.ReferenceSource;
        return value is BackupTimeValidation.SystemClock || string.Equals(s, ReferenceSource, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses what the chain of a target holds, in any case.
    /// </summary>
    public static bool TryParseContent(string s, out BackupTargetContent value)
    {
        value = string.Equals(s, DeletedFilesOnly, StringComparison.OrdinalIgnoreCase) ? BackupTargetContent.DeletedFilesOnly : BackupTargetContent.AllFiles;
        return value is BackupTargetContent.DeletedFilesOnly || string.Equals(s, AllFiles, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a list of names separated by commas, with blanks around them trimmed, in lower case and in the order of the list. There is at least one and none
    /// is empty.
    /// </summary>
    public static bool TryParseNames(string s, out EquatableArray<string> names)
    {
        ImmutableArray<string> parsed = [.. s.Split(ListSeparator, StringSplitOptions.TrimEntries).Select(n => n.ToLowerInvariant())];
        names = EquatableArray.Create(parsed);

        return !parsed.Contains(string.Empty);
    }

    /// <summary>
    /// Parses a list of targets separated by commas, in any case and any order: the ID of each, alone or with what its chain holds after a colon. No two have
    /// the same ID. The result is ordered by ID.
    /// </summary>
    public static bool TryParseTargets(string s, out EquatableArray<BackupPolicyTarget> targets)
    {
        targets = [];

        if (!TryParseNames(s, out var names))
            return false;

        var parsed = new List<BackupPolicyTarget>(names.Length);

        foreach (string name in names)
        {
            int separator = name.IndexOf(ContentSeparator);
            string id = separator < 0 ? name : name[..separator].TrimEnd();
            var content = BackupTargetContent.AllFiles;

            if (!BackupTargetId.IsValidAndNormalized(id) || (separator >= 0 && !TryParseContent(name[(separator + 1)..].TrimStart(), out content)))
                return false;

            parsed.Add(new BackupPolicyTarget(id) { Content = content });
        }

        if (parsed.DistinctBy(t => t.Id).Count() != parsed.Count)
            return false;

        targets = [.. parsed.OrderBy(t => t.Id, StringComparer.Ordinal)];
        return true;
    }

    private static bool TryParseRun(ReadOnlySpan<char> s, out long run)
    {
        return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out run) && run is > 0 and <= BackupText.MaxRun;
    }

    private static bool TryParseId(ReadOnlySpan<char> s, out Guid id) => Guid.TryParse(s, CultureInfo.InvariantCulture, out id) && id != Guid.Empty;

    private static bool TryParseTime(ReadOnlySpan<char> s, out DateTime time)
    {
        time = default;

        // A time without a zone could be any of 24 hours, and is refused.
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) || parsed.Kind is DateTimeKind.Unspecified ||
            !DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant) || !BackupTime.CanRoundUp(instant.UtcDateTime))
        {
            return false;
        }

        time = BackupTime.RoundUp(instant.UtcDateTime);
        return true;
    }

    private static bool TryParseTimeSpan(string s, out TimeSpan value) => TimeSpan.TryParseExact(s, TimeSpanFormat, CultureInfo.InvariantCulture, out value);

    // Splits a value at its first blank. What follows it can hold blanks, as a time can.
    private static bool TrySplit(ReadOnlySpan<char> s, out ReadOnlySpan<char> first, out ReadOnlySpan<char> second)
    {
        int blank = s.IndexOfAny(' ', '\t');

        first = blank < 0 ? s : s[..blank];
        second = blank < 0 ? default : s[blank..].TrimStart(" \t");

        return blank >= 0;
    }
}
