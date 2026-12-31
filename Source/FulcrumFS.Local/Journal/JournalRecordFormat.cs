using System.Text;

namespace FulcrumFS.Journal;

/// <summary>
/// The on-disk format of a record, which is the format of a lost file and of a waiting file: what a record's bytes are, and how lines are written and
/// recognised. <see cref="JournalRecordReader"/> reads a record's content with it. A segment and a carry of the journal have a format of their own
/// (see <see cref="JournalSegmentFormat"/>).
/// </summary>
/// <remarks>
/// <para>
/// A record is a text file (ASCII, LF line endings). Its lines hold no transaction ID: a lost file is one transaction's, and a waiting file holds
/// only finished deletions.</para>
/// <code>
/// FULCRUMFS RECORD 1
/// A {file ID, 36 characters, lowercase D format}
/// D {file ID}
/// K {file ID}
/// </code>
/// <para>
/// Lines carry no checksum. Every line has the same length, so a line is complete when it has its full length and its line feed, and nothing else is needed to
/// tell a line that was written from one that a crash cut short.</para>
/// <para>
/// Nothing here allocates: lines are written into a buffer of the caller's and parsed from a span.</para>
/// </remarks>
internal static class JournalRecordFormat
{
    /// <summary>
    /// The number of bytes of a line of any kind: the kind, a space, the ID and the line feed.
    /// </summary>
    public const int LineLength = 2 + FileIdLength + 1;

    internal const byte LineFeed = (byte)'\n';

    private const int FileIdLength = 36;

    /// <summary>
    /// Gets the first line of every record, with its line feed.
    /// </summary>
    public static ReadOnlySpan<byte> Header => "FULCRUMFS RECORD 1\n"u8;

    /// <summary>
    /// Returns <see langword="true"/> if the byte is the first character of a line.
    /// </summary>
    public static bool IsKind(byte value)
    {
        return value is (byte)JournalLineKind.Add or (byte)JournalLineKind.Delete or (byte)JournalLineKind.Keep;
    }

    /// <summary>
    /// Gets the number of bytes the lines take, with the header if the record is being created.
    /// </summary>
    public static int GetLength(ReadOnlySpan<JournalLine> lines, bool includeHeader)
    {
        return (includeHeader ? Header.Length : 0) + (lines.Length * LineLength);
    }

    /// <summary>
    /// Writes lines as the bytes to put into a record, preceded by the header if the record is being created.
    /// </summary>
    /// <param name="destination">The buffer to write to, which must have at least <see cref="GetLength"/> bytes.</param>
    /// <param name="lines">The lines to write.</param>
    /// <param name="includeHeader"><see langword="true"/> to write the header first.</param>
    /// <returns>The number of bytes written.</returns>
    public static int Write(Span<byte> destination, ReadOnlySpan<JournalLine> lines, bool includeHeader)
    {
        int position = 0;

        if (includeHeader)
        {
            Header.CopyTo(destination);
            position = Header.Length;
        }

        foreach (var line in lines)
        {
            WriteLine(destination.Slice(position, LineLength), line);
            position += LineLength;
        }

        return position;
    }

    /// <summary>
    /// Parses a line, with its line feed. Bytes of any other length than <see cref="LineLength"/> are not one.
    /// </summary>
    public static bool TryParseLine(ReadOnlySpan<byte> line, out JournalLine result)
    {
        result = default;

        if (line.Length is not LineLength || !IsKind(line[0]) || line[1] is not (byte)' ' || line[^1] is not LineFeed)
            return false;

        var idBytes = line.Slice(2, FileIdLength);

        // The GUID parser accepts upper case, which a record the repository wrote never has.
        if (idBytes.ContainsAnyExcept("0123456789abcdef-"u8))
            return false;

        Span<char> idChars = stackalloc char[FileIdLength];
        Encoding.ASCII.GetChars(idBytes, idChars);

        if (!Guid.TryParseExact(idChars, "D", out var fileGuid) || !FileId.IsValidGuid(fileGuid))
            return false;

        result = (JournalLineKind)line[0] switch
        {
            JournalLineKind.Add => JournalLine.Add(fileGuid),
            JournalLineKind.Delete => JournalLine.Delete(fileGuid),
            _ => JournalLine.Keep(fileGuid),
        };

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the bytes are what a write cut short by a crash leaves: a start of the expected content, or of a line if no content
    /// is specified, that has no line feed, followed by nothing but zero bytes (which a file system can leave for an append that was not flushed).
    /// </summary>
    public static bool IsTornTail(ReadOnlySpan<byte> tail, ReadOnlySpan<byte> expected)
    {
        int zeroIndex = tail.IndexOf((byte)0);
        var written = zeroIndex < 0 ? tail : tail[..zeroIndex];

        if (zeroIndex >= 0 && tail[zeroIndex..].ContainsAnyExcept((byte)0))
            return false;

        if (written.Contains(LineFeed))
            return false;

        if (!expected.IsEmpty)
            return expected.StartsWith(written);

        // The start of a line: a kind, then nothing that a line cannot hold. Something as long as a line, or longer, without a line feed is not the
        // start of one.
        if (written.IsEmpty)
            return true;

        if (!IsKind(written[0]) || written.Length >= LineLength)
            return false;

        return !written[1..].ContainsAnyExcept("0123456789abcdef- "u8);
    }

    private static void WriteLine(Span<byte> destination, JournalLine line)
    {
        if (!IsKind((byte)line.Kind))
            throw new ArgumentException("The journal line has no valid kind.", nameof(line));

        destination[0] = (byte)line.Kind;
        destination[1] = (byte)' ';

        if (!line.FileGuid.TryFormat(destination.Slice(2, FileIdLength), out int written, "D") || written is not FileIdLength)
            throw new ArgumentException("The file ID of the journal line could not be written.", nameof(line));

        destination[LineLength - 1] = LineFeed;
    }
}
