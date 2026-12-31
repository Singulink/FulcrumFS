using System.Globalization;
using System.Text.Unicode;

namespace FulcrumFS.Backup;

/// <summary>
/// The on-disk format of a change set, <c>backup/changes/{seq}.changes</c>: the merged result of one housekeeping run under a backup policy (the plan's
/// 9.2). <see cref="ChangeSetWriter"/> writes one and <see cref="ChangeSetReader"/> reads it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BackupLineFormat"/> says what this format has in common with that of a manifest. The lines:</para>
/// <code>
/// FULCRUMFS CHANGE SET 1
/// id 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// seq 0000000042
/// previous 0000000041 5b0d93c4-8e17-4f2a-b6d3-90c1e7a2f458     or: previous none
/// read-from 2026-11-11T01:59:51Z
/// read-to 2026-11-11T01:59:58Z
/// sealed-at 2026-11-11T02:00:00Z
/// time-validated yes reference-source                          or: yes system-clock, or: no
/// T {file ID}                 the group was added
/// I {file ID}                 it is indeterminate
/// R {file ID}                 it was resolved and kept
/// D {file ID}                 it was deleted
/// V {file ID} {variant ID}    this variant changed
/// END {count} {crc32c}
/// </code>
/// <para>
/// A file has at most one line that is not a <c>V</c>, which comes first, and any number of <c>V</c> lines, one for each variant (see
/// <see cref="ChangeSetLine"/> for the order).</para>
/// </remarks>
internal static class ChangeSetFormat
{
    /// <summary>
    /// The first line without the version of the format.
    /// </summary>
    public const string Title = "FULCRUMFS CHANGE SET";

    private const int FileLineLength = 2 + BackupText.IdLength;

    /// <summary>
    /// Returns the title and the header of a change set.
    /// </summary>
    public static string GetHeader(ChangeSetHeader header)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{Title} {BackupLineFormat.Version}\nid {header.Reference.Id:D}\nseq {header.Reference.Run:D10}\n") +
            BackupLineFormat.GetPreviousLine(header.Previous) + BackupLineFormat.GetTimesLines(header.Times);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the character is the kind of a line.
    /// </summary>
    public static bool IsKind(char value)
    {
        return value is (char)ChangeSetLineKind.Added or (char)ChangeSetLineKind.Indeterminate or (char)ChangeSetLineKind.Resolved or
            (char)ChangeSetLineKind.Deleted or (char)ChangeSetLineKind.VariantChanged;
    }

    /// <summary>
    /// Writes a line with its line feed and returns the number of bytes.
    /// </summary>
    public static int WriteLine(Span<byte> destination, in ChangeSetLine line)
    {
        int length;

        bool isWritten = line.VariantId is null
            ? Utf8.TryWrite(destination, CultureInfo.InvariantCulture, $"{(char)line.Kind} {line.FileGuid:D}\n", out length)
            : Utf8.TryWrite(destination, CultureInfo.InvariantCulture, $"{(char)line.Kind} {line.FileGuid:D} {line.VariantId}\n", out length);

        return isWritten ? length : throw new ArgumentException("The destination is too short for the line.", nameof(destination));
    }

    /// <summary>
    /// Parses a line, which is given without its line feed, strictly.
    /// </summary>
    public static bool TryParseLine(ReadOnlySpan<char> s, out ChangeSetLine line)
    {
        line = default;

        if (s.Length < FileLineLength || !IsKind(s[0]) || s[1] is not ' ' || !BackupText.TryParseFileId(s[2..FileLineLength], out var fileGuid))
            return false;

        var kind = (ChangeSetLineKind)s[0];
        var rest = s[FileLineLength..];

        if (kind is ChangeSetLineKind.VariantChanged)
        {
            if (rest.IsEmpty || rest[0] is not ' ' || !ChangeSetLine.IsVariantId(rest[1..]))
                return false;

            line = ChangeSetLine.VariantChanged(fileGuid, rest[1..].ToString());
            return true;
        }

        if (!rest.IsEmpty)
            return false;

        line = kind switch
        {
            ChangeSetLineKind.Added => ChangeSetLine.Added(fileGuid),
            ChangeSetLineKind.Indeterminate => ChangeSetLine.Indeterminate(fileGuid),
            ChangeSetLineKind.Resolved => ChangeSetLine.Resolved(fileGuid),
            _ => ChangeSetLine.Deleted(fileGuid),
        };

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> if a line can come straight after another: it is later in the order, and a file has no second line that is not a
    /// <c>V</c>.
    /// </summary>
    public static bool CanFollow(in ChangeSetLine previous, in ChangeSetLine line)
    {
        return line.CompareTo(previous) > 0 && (line.VariantId is not null || line.FileGuid != previous.FileGuid);
    }
}
