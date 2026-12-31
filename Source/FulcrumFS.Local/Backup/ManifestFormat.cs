using System.Globalization;
using System.Text.Unicode;

namespace FulcrumFS.Backup;

/// <summary>
/// The format of a manifest of a chain, <c>backups/{run}.manifest</c>, which records what one run brought to the chain, or several where it is a merged one
/// (the plan's 10.2 and 10.4). The plan of an apply that is under way, <c>backups/{run}.plan</c>, has the same format but for one line.
/// <see cref="ManifestWriter"/> writes one and <see cref="ManifestReader"/> reads it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BackupLineFormat"/> says what this format has in common with that of a change set. The lines:</para>
/// <code>
/// FULCRUMFS MANIFEST 1
/// chain 2f6a1d08-94c7-4b3e-8a15-c0d7e95b6f21                    the chain that the manifest is of
/// id 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// runs 0000000042 0000000042
/// previous 0000000041 5b0d93c4-8e17-4f2a-b6d3-90c1e7a2f458     or: previous none
/// read-from 2026-11-11T01:59:51Z
/// read-to 2026-11-11T01:59:58Z
/// sealed-at 2026-11-11T02:00:00Z
/// time-validated yes reference-source                          or: yes system-clock, or: no
/// A 0000000042 {file ID} {bytes}    the chain got this group with this run
/// D 0000000042 {file ID} {bytes}    it was deleted in this run; the size of the group in the chain
/// R 0000000042 {file ID}            it was indeterminate and was resolved in this run
/// bytes 1834211
/// END {count} {crc32c}
/// </code>
/// <para>
/// <c>bytes</c> is by how many bytes the manifest changed the chain's byte total, before any trim, and is negative if the chain got smaller, as when a run
/// brings smaller variants than those they replace. It comes after the lines, as it is known only once they are, so that a plan is written in one pass. The
/// count of the trailer leaves it out, and the checksum covers it.</para>
/// <para>
/// <b>A plan has <c>bytes-before</c> in its place:</b> the size that the groups of the change set had in the chain before the apply, all of them, those without
/// a line included. The <c>bytes</c> of the manifest are worked out from it at the end, however often the apply was interrupted. Neither file is taken for the
/// other.</para>
/// <para>
/// Every line has the number of its run, which is one of those the header names, so a merged manifest and one that never was are read alike. A file has at most
/// one line of a kind for each run (see <see cref="ManifestLine"/> for the order).</para>
/// </remarks>
internal static class ManifestFormat
{
    /// <summary>
    /// The first line without the version of the format.
    /// </summary>
    public const string Title = "FULCRUMFS MANIFEST";

    /// <summary>
    /// The name of the header line with the ID of the chain.
    /// </summary>
    public const string ChainName = "chain";

    /// <summary>
    /// The name of the line before the trailer of a manifest.
    /// </summary>
    public const string BytesName = "bytes";

    /// <summary>
    /// The name of the line before the trailer of a plan.
    /// </summary>
    public const string BytesBeforeName = "bytes-before";

    private const int FileIdStart = 2 + BackupText.RunLength + 1;
    private const int ResolvedLineLength = FileIdStart + BackupText.IdLength;

    /// <summary>
    /// Returns the title and the header of a manifest.
    /// </summary>
    public static string GetHeader(ManifestHeader header)
    {
        string start = string.Create(CultureInfo.InvariantCulture, $"{Title} {BackupLineFormat.Version}\n{ChainName} {header.ChainId:D}\n");
        string runs = string.Create(CultureInfo.InvariantCulture, $"id {header.Newest.Id:D}\nruns {header.FirstRun:D10} {header.LastRun:D10}\n");

        return start + runs + BackupLineFormat.GetPreviousLine(header.Previous) + BackupLineFormat.GetTimesLines(header.Times);
    }

    /// <summary>
    /// Returns the line between the last line about a file and the trailer, with its line feed.
    /// </summary>
    public static string GetBytesLine(long bytes, bool isPlan)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{(isPlan ? BytesBeforeName : BytesName)} {bytes}\n");
    }

    /// <summary>
    /// Parses the value of the header line that names the first and the last run.
    /// </summary>
    public static bool TryParseRuns(ReadOnlySpan<char> s, out (long First, long Last) runs)
    {
        runs = default;

        return s.Length is (2 * BackupText.RunLength) + 1 && s[BackupText.RunLength] is ' ' &&
            BackupText.TryParseRun(s[..BackupText.RunLength], out runs.First) && BackupText.TryParseRun(s[(BackupText.RunLength + 1)..], out runs.Last) &&
            runs.First <= runs.Last;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the character is the kind of a line.
    /// </summary>
    public static bool IsKind(char value) => value is (char)ManifestLineKind.Added or (char)ManifestLineKind.Deleted or (char)ManifestLineKind.Resolved;

    /// <summary>
    /// Writes a line with its line feed and returns the number of bytes.
    /// </summary>
    public static int WriteLine(Span<byte> destination, in ManifestLine line)
    {
        int length;

        bool isWritten = line.Kind is ManifestLineKind.Resolved
            ? Utf8.TryWrite(destination, CultureInfo.InvariantCulture, $"{(char)line.Kind} {line.Run:D10} {line.FileGuid:D}\n", out length)
            : Utf8.TryWrite(destination, CultureInfo.InvariantCulture, $"{(char)line.Kind} {line.Run:D10} {line.FileGuid:D} {line.Bytes}\n", out length);

        return isWritten ? length : throw new ArgumentException("The destination is too short for the line.", nameof(destination));
    }

    /// <summary>
    /// Parses a line, which is given without its line feed, strictly.
    /// </summary>
    public static bool TryParseLine(ReadOnlySpan<char> s, out ManifestLine line)
    {
        line = default;

        if (s.Length < ResolvedLineLength || !IsKind(s[0]) || s[1] is not ' ' || !BackupText.TryParseRun(s.Slice(2, BackupText.RunLength), out long run) ||
            s[FileIdStart - 1] is not ' ' || !BackupText.TryParseFileId(s.Slice(FileIdStart, BackupText.IdLength), out var fileGuid))
        {
            return false;
        }

        var kind = (ManifestLineKind)s[0];
        var rest = s[ResolvedLineLength..];

        if (kind is ManifestLineKind.Resolved)
        {
            if (!rest.IsEmpty)
                return false;

            line = ManifestLine.Resolved(run, fileGuid);
            return true;
        }

        if (rest.IsEmpty || rest[0] is not ' ' || !BackupText.TryParseNumber(rest[1..], out long bytes) || bytes < 0)
            return false;

        line = kind is ManifestLineKind.Added ? ManifestLine.Added(run, fileGuid, bytes) : ManifestLine.Deleted(run, fileGuid, bytes);
        return true;
    }

    /// <summary>
    /// Returns why a line does not belong in a manifest with the header, worded to follow the line in a message, or <see langword="null"/> if it does.
    /// </summary>
    public static string? GetProblem(ManifestHeader header, in ManifestLine line)
    {
        return line.Run < header.FirstRun || line.Run > header.LastRun ? "has a run that the manifest does not cover" : null;
    }
}
