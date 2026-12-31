using System.Buffers;
using System.Globalization;
using System.Text;

namespace FulcrumFS.Backup;

/// <summary>
/// Reads a change set or a manifest from a stream, one line at a time, through a buffer of a fixed size, so that a file of any length is read with a bounded
/// amount of memory. <see cref="BackupLineFormat"/> says what the two have in common.
/// </summary>
/// <remarks>
/// <para>
/// <b>Damage can show only at the end.</b> The checksum and the count are in the trailer, so a line is known to be right only once <see cref="TryRead"/> has
/// returned <see langword="false"/>. A caller that does something with a line that it cannot take back calls <see cref="Verify"/> first, which reads the
/// whole file and goes back to the first line.</para>
/// <para>
/// <b>What is refused</b> throws an <see cref="InvalidDataException"/> that names the line: a title or a header that is not as written, a kind of line that
/// this version does not know, a line that is malformed, repeated or out of order, a trailer that does not match the content or is missing, and anything
/// after the trailer. A file of a newer version of the format throws a <see cref="NotSupportedException"/>. After any exception the reader gives nothing
/// more.</para>
/// <para>
/// The reader does not own the stream, which the caller disposes. The type is not thread-safe.</para>
/// </remarks>
internal abstract class BackupLineReader<TLine> : IDisposable where TLine : struct
{
    private const int MaxQuotedLength = 80;
    private const string TrailerStart = "END ";

    private readonly Stream _stream;
    private readonly string _title;
    private readonly string _what;
    private readonly int _bufferSize;
    private readonly long _startPosition;
    private readonly char[] _lineChars = new char[BackupLineFormat.MaxLineLength];

    private byte[]? _buffer;

    // The part of the buffer that has been read from the stream and not handed out.
    private int _start;
    private int _end;
    private bool _isAtEnd;

    // The line that was read last, without its line feed: its length in the array above, its number from 1, and the checksum of everything before it.
    private int _lineLength;
    private long _lineNumber;
    private uint _checksumBeforeLine;
    private Crc32C _checksum;

    private TLine _previous;

    // Set while something is being read, and so left set by whatever ends a read with an exception.
    private bool _isBroken;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupLineReader{TLine}"/> class. Nothing is read before <see cref="Start"/> is called.
    /// </summary>
    /// <param name="stream">The stream to read, from its current position to its end.</param>
    /// <param name="title">The first line of the file without the version of the format.</param>
    /// <param name="what">What the file is, for the messages of exceptions, with its article: "a change set".</param>
    /// <param name="bufferSize">The number of bytes of the file that are held in memory at once.</param>
    protected BackupLineReader(Stream stream, string title, string what, int bufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, BackupLineFormat.MinBufferSize);

        _stream = stream;
        _title = title;
        _what = what;
        _startPosition = stream.CanSeek ? stream.Position : 0;

        // The pool may hand out a larger array. Only the size that was asked for is used, so that the bound is the one the caller set.
        _bufferSize = bufferSize;
        _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
    }

    /// <summary>
    /// A parser of the value of a header line.
    /// </summary>
    protected delegate bool TryParseValue<T>(ReadOnlySpan<char> s, out T value);

    /// <summary>
    /// Gets the number of lines that were read so far, without the title, the header and what ends the file.
    /// </summary>
    public long LineCount { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the file was read to its end and found to be complete and undamaged.
    /// </summary>
    public bool IsCompleted { get; private set; }

    private ReadOnlySpan<char> Line => _lineChars.AsSpan(0, _lineLength);

    /// <summary>
    /// Reads the next line.
    /// </summary>
    /// <returns><see langword="false"/> when there are no more lines, which is also when the trailer has been checked against them.</returns>
    /// <exception cref="InvalidDataException">The file is damaged, or is not one that this version writes (see the remarks of the type).</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    /// <exception cref="InvalidOperationException">An earlier read failed.</exception>
    public bool TryRead(out TLine line)
    {
        line = default;

        if (IsCompleted)
            return false;

        BeginRead();
        ReadLine();

        if (IsEnd(Line))
        {
            ReadBeforeTrailer();
            CheckTrailer();
            IsCompleted = true;
        }
        else
        {
            if (!TryParseLine(Line, out line))
                throw Refuse(IsUnknownKind() ? "is of a kind that this version of FulcrumFS does not know" : $"is not a line of {_what}");

            if (LineCount > 0 && !CanFollow(_previous, line))
                throw Refuse("does not come after the line before it in the order of the file");

            if (GetProblem(line) is { } problem)
                throw Refuse(problem);

            _previous = line;
            LineCount++;
        }

        _isBroken = false;
        return !IsCompleted;
    }

    /// <summary>
    /// Reads the whole file, which finds any damage in it, and goes back to the first line. Called before the first line is read, on a stream that can seek.
    /// </summary>
    /// <remarks>
    /// The lines are checked again as they are read afterwards, so a file that changes in between is still not taken for a good one at its end.
    /// </remarks>
    /// <exception cref="InvalidDataException">The file is damaged, or is not one that this version writes (see the remarks of the type).</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    /// <exception cref="InvalidOperationException">A line was read already, an earlier read failed, or the stream cannot seek.</exception>
    public void Verify()
    {
        if (LineCount > 0 || IsCompleted)
            throw new InvalidOperationException("The file is verified before its first line is read.");

        if (!_stream.CanSeek)
            throw new InvalidOperationException("Only a file whose stream can seek is verified before its lines are read.");

        while (TryRead(out _))
        {
        }

        _stream.Position = _startPosition;
        _start = _end = 0;
        _isAtEnd = false;
        _lineNumber = 0;
        _checksum = default;
        LineCount = 0;
        IsCompleted = false;

        Start();
    }

    /// <summary>
    /// Gives the buffer back to the pool. The stream is left open.
    /// </summary>
    public void Dispose()
    {
        if (_buffer is { } buffer)
        {
            _buffer = null;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads the title and the header.
    /// </summary>
    protected void Start()
    {
        BeginRead();
        ReadLine();

        var version = Line.StartsWith(_title) && Line.Length > _title.Length && Line[_title.Length] is ' ' ? Line[(_title.Length + 1)..] : default;

        if (!BackupText.TryParseNumber(version, out long number) || number < 1)
            throw new InvalidDataException($"The file is not {_what}.");

        if (number > BackupLineFormat.Version)
        {
            throw new NotSupportedException(
                $"The file is {_what} of format version {number}, which is newer than this version of FulcrumFS supports ({BackupLineFormat.Version}).");
        }

        ReadHeader();
        _isBroken = false;
    }

    /// <summary>
    /// Reads the lines of the header with <see cref="ReadValue"/> and <see cref="ReadTimes"/>, in their order.
    /// </summary>
    protected abstract void ReadHeader();

    /// <summary>
    /// Returns <see langword="true"/> if a line starts what comes after the last line about a file: the trailer, or what the format has before it.
    /// </summary>
    protected virtual bool IsEnd(ReadOnlySpan<char> s) => s.StartsWith(TrailerStart);

    /// <summary>
    /// Reads what the format has between the last line about a file and the trailer. Called when the first line for which <see cref="IsEnd"/> returns
    /// <see langword="true"/> has been read, and returns when the line that must be the trailer has been.
    /// </summary>
    protected virtual void ReadBeforeTrailer()
    {
    }

    /// <summary>
    /// Returns <see langword="true"/> if the character is the kind of a line.
    /// </summary>
    protected abstract bool IsKind(char kind);

    /// <summary>
    /// Parses a line, which is given without its line feed, strictly.
    /// </summary>
    protected abstract bool TryParseLine(ReadOnlySpan<char> s, out TLine line);

    /// <summary>
    /// Returns <see langword="true"/> if a line can come straight after another in the order of the file.
    /// </summary>
    protected abstract bool CanFollow(in TLine previous, in TLine line);

    /// <summary>
    /// Returns what is wrong with a well-formed line in this file, worded to follow the line in a message, or <see langword="null"/> if nothing is.
    /// </summary>
    protected virtual string? GetProblem(in TLine line) => null;

    /// <summary>
    /// Reads the next line, without its line feed. Bytes that are not ASCII become characters that no line has.
    /// </summary>
    protected void ReadLine()
    {
        int length;

        while ((length = _buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n')) < 0)
        {
            if (_end - _start >= BackupLineFormat.MaxLineLength)
                break;

            if (!Fill())
                throw new InvalidDataException($"The file ends in line {_lineNumber + 1}, before its trailer.");
        }

        if (length is < 0 or >= BackupLineFormat.MaxLineLength)
            throw new InvalidDataException($"Line {_lineNumber + 1} is longer than any line of {_what}.");

        var bytes = _buffer.AsSpan(_start, length + 1);

        _checksumBeforeLine = _checksum.Value;
        _checksum.Append(bytes);
        _lineLength = Encoding.Latin1.GetChars(bytes[..^1], _lineChars);
        _lineNumber++;
        _start += bytes.Length;
    }

    /// <summary>
    /// Reads the next line of the header, which must have the specified name, and returns its value.
    /// </summary>
    protected T ReadValue<T>(string name, TryParseValue<T> parse)
    {
        ReadLine();
        return GetValue(name, parse);
    }

    /// <summary>
    /// Returns the value of the line that was read last, which must have the specified name.
    /// </summary>
    protected T GetValue<T>(string name, TryParseValue<T> parse)
    {
        if (!Line.StartsWith(name) || Line.Length <= name.Length || Line[name.Length] is not ' ')
            throw Refuse($"is not the '{name}' line that {_what} has here");

        return parse(Line[(name.Length + 1)..], out var value) ? value : throw Refuse($"does not have a valid value for '{name}'");
    }

    /// <summary>
    /// Reads the four header lines of the times of a run.
    /// </summary>
    protected BackupRunTimes ReadTimes()
    {
        var readFrom = ReadValue<DateTime>("read-from", BackupTime.TryParse);
        var readTo = ReadValue<DateTime>("read-to", BackupTime.TryParse);

        if (readFrom > readTo)
            throw Refuse("has a time that is earlier than the one before it");

        var sealedAt = ReadValue<DateTime>("sealed-at", BackupTime.TryParse);

        if (readTo > sealedAt)
            throw Refuse("has a time that is earlier than the one before it");

        var validatedBy = ReadValue<BackupTimeValidation?>("time-validated", BackupLineFormat.TryParseValidatedBy);
        return new BackupRunTimes(readFrom, readTo, sealedAt, validatedBy);
    }

    /// <summary>
    /// Creates the exception that refuses the file because of the line that was read last.
    /// </summary>
    /// <param name="problem">What is wrong, worded to follow the line in the message.</param>
    protected InvalidDataException Refuse(string problem)
    {
        var text = Line;
        string quoted = text.Length <= MaxQuotedLength ? text.ToString() : string.Concat(text[..MaxQuotedLength], "...");

        return new InvalidDataException($"Line {_lineNumber} ('{quoted}') {problem}.");
    }

    private void BeginRead()
    {
        ObjectDisposedException.ThrowIf(_buffer is null, this);

        if (_isBroken)
            throw new InvalidOperationException("An earlier read of the file failed, and nothing more is read from it.");

        _isBroken = true;
    }

    private bool IsUnknownKind() => _lineLength >= 2 && _lineChars[1] is ' ' && char.IsAsciiLetterUpper(_lineChars[0]) && !IsKind(_lineChars[0]);

    private void CheckTrailer()
    {
        if (!Line.StartsWith(TrailerStart))
            throw Refuse($"is not the trailer that {_what} has here");

        Span<char> expected = stackalloc char[64];
        expected.TryWrite(CultureInfo.InvariantCulture, $"{TrailerStart}{LineCount} {_checksumBeforeLine:x8}", out int length);

        if (!Line.SequenceEqual(expected[..length]))
            throw Refuse($"does not match the file, which has {LineCount} lines and the checksum {_checksumBeforeLine:x8} up to there");

        if (_start < _end || Fill())
            throw new InvalidDataException("The file goes on after its trailer.");
    }

    // Reads more of the stream behind what the buffer holds, which is moved to its start. Returns false at the end of the stream.
    private bool Fill()
    {
        if (_isAtEnd)
            return false;

        _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
        _end -= _start;
        _start = 0;

        int read = _stream.Read(_buffer!, _end, _bufferSize - _end);
        _end += read;
        _isAtEnd = read is 0;

        return !_isAtEnd;
    }
}
