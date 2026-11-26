using System.Buffers.Text;
using System.Text;

namespace FulcrumFS.Journal;

/// <summary>
/// The on-disk format of a segment and a carry of the journal: what their bytes are, and how a line is written and recognised.
/// <see cref="JournalReader"/> reads the journal with it, and <see cref="JournalCarryWriter"/> writes a carry with it.
/// </summary>
/// <remarks>
/// <para>
/// A segment and a carry are text (ASCII, LF line endings):</para>
/// <code>
/// FULCRUMFS JOURNAL 1
/// A {tx} {file ID}      the transaction added this file
/// D {tx} {file ID}      the transaction deleted this file
/// S {tx}                staged
/// C {tx} {time}         committed, at this time
/// U {tx}                being rolled back
/// B {tx} {time}         rolled back after a run had reported it
/// E {tx}                ended
/// L {tx} {time}         lost, at this time
/// P {file ID}           carry only: a deletion that was released and is not finished
/// Q {file ID} {run}     carry only: reported in this run, only remove
/// </code>
/// <para>
/// <c>{tx}</c> is sixteen lowercase hex digits, <c>{file ID}</c> the 36 characters of the lowercase D format, <c>{time}</c> a UTC time to the second as
/// <c>yyyyMMddTHHmmssZ</c>, and <c>{run}</c> ten decimal digits.</para>
/// <para>
/// Lines carry no checksum. Every kind of line has a fixed length, so a line is complete when it has its full length and its line feed, and nothing
/// else is needed to tell a line that was written from one that was cut short.</para>
/// <para>
/// Nothing here allocates: a line is written into a buffer of the caller's and parsed from a span. This is the format of the journal only.
/// A lost file and a waiting file keep the record format (<see cref="JournalRecordFormat"/>).</para>
/// </remarks>
internal static class JournalSegmentFormat
{
    /// <summary>
    /// The largest run number a <see cref="JournalSegmentLineKind.ReportedDeletion"/> line can hold.
    /// </summary>
    public const long MaxRun = 9_999_999_999;

    /// <summary>
    /// The number of bytes of an <see cref="JournalSegmentLineKind.Add"/> and a <see cref="JournalSegmentLineKind.Delete"/> line: the kind, the
    /// transaction, the file and the line feed, with a space between two parts.
    /// </summary>
    public const int FileLineLength = 2 + JournalTransactionId.Length + 1 + FileIdLength + 1;

    /// <summary>
    /// The number of bytes of a state line that has no time: the kind, a space, the transaction and the line feed.
    /// </summary>
    public const int StateLineLength = 2 + JournalTransactionId.Length + 1;

    /// <summary>
    /// The number of bytes of a state line that has a time: the kind, the transaction, the time and the line feed, with a space between two parts.
    /// </summary>
    public const int TimedStateLineLength = 2 + JournalTransactionId.Length + 1 + JournalTime.SecondsLength + 1;

    /// <summary>
    /// The number of bytes of a <see cref="JournalSegmentLineKind.ReleasedDeletion"/> line: the kind, a space, the file and the line feed.
    /// </summary>
    public const int ReleasedDeletionLineLength = 2 + FileIdLength + 1;

    /// <summary>
    /// The number of bytes of a <see cref="JournalSegmentLineKind.ReportedDeletion"/> line: the kind, the file, the run number and the line feed,
    /// with a space between two parts.
    /// </summary>
    public const int ReportedDeletionLineLength = 2 + FileIdLength + 1 + RunLength + 1;

    /// <summary>
    /// The number of bytes of the longest line.
    /// </summary>
    public const int MaxLineLength = FileLineLength;

    internal const byte LineFeed = (byte)'\n';

    private const int FileIdLength = 36;
    private const int RunLength = 10;

    /// <summary>
    /// Gets the first line of every segment and every carry, with its line feed.
    /// </summary>
    public static ReadOnlySpan<byte> Header => JournalSegment.Header;

    /// <summary>
    /// Returns <see langword="true"/> if the byte is the first character of a line.
    /// </summary>
    public static bool IsKind(byte value)
    {
        return value is (byte)JournalSegmentLineKind.Add or (byte)JournalSegmentLineKind.Delete or (byte)JournalSegmentLineKind.Staged or
            (byte)JournalSegmentLineKind.Committed or (byte)JournalSegmentLineKind.RollingBack or (byte)JournalSegmentLineKind.RolledBackAfterReport or
            (byte)JournalSegmentLineKind.Ended or (byte)JournalSegmentLineKind.Lost or (byte)JournalSegmentLineKind.ReleasedDeletion or
            (byte)JournalSegmentLineKind.ReportedDeletion;
    }

    /// <summary>
    /// Gets the number of bytes a line of the specified kind takes, with its line feed.
    /// </summary>
    public static int GetLineLength(JournalSegmentLineKind kind) => kind switch
    {
        JournalSegmentLineKind.Add or JournalSegmentLineKind.Delete => FileLineLength,
        JournalSegmentLineKind.Staged or JournalSegmentLineKind.RollingBack or JournalSegmentLineKind.Ended => StateLineLength,
        JournalSegmentLineKind.Committed or JournalSegmentLineKind.RolledBackAfterReport or JournalSegmentLineKind.Lost => TimedStateLineLength,
        JournalSegmentLineKind.ReleasedDeletion => ReleasedDeletionLineLength,
        JournalSegmentLineKind.ReportedDeletion => ReportedDeletionLineLength,
        _ => throw new ArgumentException("The journal line has no valid kind.", nameof(kind)),
    };

    /// <summary>
    /// Gets the number of bytes the lines take.
    /// </summary>
    public static int GetLength(ReadOnlySpan<JournalSegmentLine> lines)
    {
        int length = 0;

        foreach (var line in lines)
            length += GetLineLength(line.Kind);

        return length;
    }

    /// <summary>
    /// Writes a line as the bytes to append to a segment or to put into a carry, with its line feed.
    /// </summary>
    /// <param name="destination">The buffer to write to, which must have at least <see cref="GetLineLength"/> bytes; <see cref="MaxLineLength"/>
    /// bytes hold any line.</param>
    /// <param name="line">The line to write.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException">The line is the default value, which is no line, or the buffer is too short.</exception>
    public static int Write(Span<byte> destination, in JournalSegmentLine line)
    {
        int length = GetLineLength(line.Kind);

        if (destination.Length < length)
            throw new ArgumentException("The destination is too short for the journal line.", nameof(destination));

        destination[0] = (byte)line.Kind;
        int position = 1;

        if (!line.Transaction.IsDefault)
        {
            destination[position++] = (byte)' ';
            line.Transaction.TryFormat(destination.Slice(position, JournalTransactionId.Length), out _);
            position += JournalTransactionId.Length;
        }

        if (line.HasFile)
        {
            destination[position++] = (byte)' ';
            line.FileGuid.TryFormat(destination.Slice(position, FileIdLength), out _, "D");
            position += FileIdLength;
        }

        if (JournalSegmentLine.HasTime(line.Kind))
        {
            Span<char> time = stackalloc char[JournalTime.SecondsLength];
            JournalTime.Format(line.Time, time);

            destination[position++] = (byte)' ';
            Encoding.ASCII.GetBytes(time, destination.Slice(position, JournalTime.SecondsLength));
            position += JournalTime.SecondsLength;
        }
        else if (line.Kind is JournalSegmentLineKind.ReportedDeletion)
        {
            destination[position++] = (byte)' ';
            Utf8Formatter.TryFormat(line.Run, destination.Slice(position, RunLength), out _, new('D', RunLength));
            position += RunLength;
        }

        destination[position++] = LineFeed;
        return position;
    }

    /// <summary>
    /// Writes lines as the bytes to append to a segment in one append.
    /// </summary>
    /// <param name="destination">The buffer to write to, which must have at least <see cref="GetLength"/> bytes.</param>
    /// <param name="lines">The lines to write.</param>
    /// <returns>The number of bytes written.</returns>
    public static int Write(Span<byte> destination, ReadOnlySpan<JournalSegmentLine> lines)
    {
        int position = 0;

        foreach (ref readonly var line in lines)
            position += Write(destination[position..], line);

        return position;
    }

    /// <summary>
    /// Parses a line of exactly the length of its kind, with its line feed.
    /// </summary>
    /// <returns><see langword="true"/> if the bytes are a well-formed line: exactly what <see cref="Write(Span{byte}, in JournalSegmentLine)"/> writes
    /// for some line.</returns>
    public static bool TryParseLine(ReadOnlySpan<byte> line, out JournalSegmentLine result)
    {
        result = default;

        if (line.Length < StateLineLength || !IsKind(line[0]) || line[1] is not (byte)' ' || line[^1] is not LineFeed)
            return false;

        var kind = (JournalSegmentLineKind)line[0];

        if (line.Length != GetLineLength(kind))
            return false;

        var rest = line[2..^1];

        if (kind is JournalSegmentLineKind.ReleasedDeletion)
        {
            if (!TryParseFile(rest, out var released))
                return false;

            result = JournalSegmentLine.ReleasedDeletion(released);
            return true;
        }

        if (kind is JournalSegmentLineKind.ReportedDeletion)
        {
            var runBytes = rest[(FileIdLength + 1)..];

            if (!TryParseFile(rest[..FileIdLength], out var reported) || rest[FileIdLength] is not (byte)' ' ||
                runBytes.ContainsAnyExceptInRange((byte)'0', (byte)'9') || !Utf8Parser.TryParse(runBytes, out long run, out int consumed) ||
                consumed is not RunLength)
            {
                return false;
            }

            result = JournalSegmentLine.ReportedDeletion(reported, run);
            return true;
        }

        if (!JournalTransactionId.TryParse(rest[..JournalTransactionId.Length], out var transaction))
            return false;

        rest = rest[JournalTransactionId.Length..];

        switch (kind)
        {
            case JournalSegmentLineKind.Staged:
                result = JournalSegmentLine.Staged(transaction);
                return true;

            case JournalSegmentLineKind.RollingBack:
                result = JournalSegmentLine.RollingBack(transaction);
                return true;

            case JournalSegmentLineKind.Ended:
                result = JournalSegmentLine.Ended(transaction);
                return true;
        }

        if (rest[0] is not (byte)' ')
            return false;

        rest = rest[1..];

        if (kind is JournalSegmentLineKind.Add or JournalSegmentLineKind.Delete)
        {
            if (!TryParseFile(rest, out var file))
                return false;

            result = kind is JournalSegmentLineKind.Add ? JournalSegmentLine.Add(transaction, file) : JournalSegmentLine.Delete(transaction, file);
            return true;
        }

        Span<char> timeChars = stackalloc char[JournalTime.SecondsLength];
        Encoding.ASCII.GetChars(rest, timeChars);

        if (!JournalTime.TryParse(timeChars, out var time))
            return false;

        result = kind switch
        {
            JournalSegmentLineKind.Committed => JournalSegmentLine.Committed(transaction, time),
            JournalSegmentLineKind.RolledBackAfterReport => JournalSegmentLine.RolledBackAfterReport(transaction, time),
            _ => JournalSegmentLine.Lost(transaction, time),
        };

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the bytes are what a line that was cut short leaves: the start of a line, shorter than a line of its kind and
    /// with no line feed. At the end of a file, such bytes are the end of its content and not damage.
    /// </summary>
    /// <param name="written">The bytes, which hold no line feed and no zero byte.</param>
    public static bool IsCutShortLine(ReadOnlySpan<byte> written)
    {
        if (written.IsEmpty || !IsKind(written[0]) || written.Length >= GetLineLength((JournalSegmentLineKind)written[0]))
            return false;

        // Nothing that a line cannot hold after its kind: the digits of an ID or a number, the dashes of a file ID, the letters of a time, and spaces.
        return !written[1..].ContainsAnyExcept("0123456789abcdef- TZ"u8);
    }

    private static bool TryParseFile(ReadOnlySpan<byte> idBytes, out Guid fileGuid)
    {
        fileGuid = default;

        // The GUID parser accepts upper case, which a line the repository wrote never has.
        if (idBytes.ContainsAnyExcept("0123456789abcdef-"u8))
            return false;

        Span<char> idChars = stackalloc char[FileIdLength];
        Encoding.ASCII.GetChars(idBytes, idChars);

        return Guid.TryParseExact(idChars, "D", out fileGuid) && FileId.IsValidGuid(fileGuid);
    }
}
