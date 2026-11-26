using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Journal;

/// <summary>
/// Reads the lines of a record, which is a lost file or a waiting file, from its file through a buffer of a fixed size, so that a record of any
/// length is read with a bounded amount of memory. It gives the lines that <see cref="JournalRecordReader"/> gives for the same content, and says the
/// same about it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="JournalRecordContent"/> reads a record whole into one buffer, which for the waiting file of a deletion of a million files is about 39 MB.
/// The steps of a run that go through lost files and waiting files read them with this type instead: the buffer is rented once, when the reader is
/// created, and is used for every record the reader is opened on.</para>
/// <para>
/// <b>A record is inspected in full before any of its lines is handed out,</b> as <see cref="JournalRecordReader"/> inspects it: <see cref="Open"/> goes
/// through the whole file once, so that <see cref="IsDamaged"/>, <see cref="HasTornTail"/>, <see cref="CompleteLength"/> and <see cref="LineCount"/> are
/// known first. A caller must know that a record is damaged before it acts on a line of it, because the lines of a damaged record are not acted on as
/// they stand. The lines are then read with <see cref="TryRead"/>, which goes through the file a second time. A record that fits the buffer is read
/// from disk once, and both passes are made over the buffer.</para>
/// <para>
/// The record is opened sharing reads, writes and deletion, so the reader blocks no move and no deletion of it. It must not be appended to or cut
/// back while it is read. Nothing appends to a lost file or a waiting file once it has been moved into place, and the reader is for those, and for
/// a temporary file that its own caller has finished writing. What a record that changes
/// under it comes to depends on when it changes. One that got shorter between the two passes is reported as an I/O failure by
/// <see cref="TryRead"/>, and is never read short of what the inspection found. One that gets shorter while it is being inspected is inspected as
/// it then is: what is left past its last complete line counts as a torn tail, and the lines up to there are handed out. One that grows is read as
/// long as it was when it was opened.</para>
/// <para>
/// Opening a record allocates the file handle and nothing else, and reading a line allocates nothing. The type is not thread-safe.</para>
/// </remarks>
internal sealed class JournalRecordLineReader : IDisposable
{
    /// <summary>
    /// The size of the buffer unless another is asked for: 64 KB, which holds about 1,600 lines.
    /// </summary>
    public const int DefaultBufferSize = 64 * 1024;

    /// <summary>
    /// The smallest buffer the reader works with: enough for the header or the longest line together with what is looked at to tell a torn tail.
    /// </summary>
    public const int MinBufferSize = TailHeadLength;

    // How many bytes of what follows the last complete line decide, with "the rest is zero bytes", whether it is a torn tail. A torn tail is the start
    // of a header or of a line, which is shorter than either, followed by nothing but zero bytes. So if no zero byte is among this many bytes, which is
    // more than the longest line and the header have, the tail is not a torn one, whatever follows.
    private const int TailHeadLength = 64;

    private const int MaxLineLength = JournalRecordFormat.StuckLineLength;

    private readonly int _bufferSize;
    private byte[]? _buffer;
    private SafeFileHandle? _handle;

    // The length of the record, and the part of it that the buffer holds.
    private long _length;
    private long _windowStart;
    private int _windowCount;

    // Where the next line is read from, and whether the salvaging of a damaged record is inside a stretch that is too long to be a line.
    private long _position;
    private bool _skipping;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalRecordLineReader"/> class and rents its buffer from the shared array pool.
    /// </summary>
    /// <param name="bufferSize">The number of bytes of a record that are held in memory at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is less than <see cref="MinBufferSize"/>.</exception>
    public JournalRecordLineReader(int bufferSize = DefaultBufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, MinBufferSize);

        // The pool may hand out a larger array. Only the size that was asked for is used, so that the bound is the one the caller set.
        _bufferSize = bufferSize;
        _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
    }

    /// <summary>
    /// Gets a value indicating whether the reader is open on a record.
    /// </summary>
    public bool IsOpen => _handle is not null;

    /// <summary>
    /// Gets a value indicating whether the record holds malformed content that a write cut short by a crash cannot explain (see
    /// <see cref="JournalRecordReader.IsDamaged"/>). The lines that <see cref="TryRead"/> then gives are those that can be salvaged.
    /// </summary>
    public bool IsDamaged { get; private set; }

    /// <summary>
    /// Gets a value indicating whether bytes follow the last complete line: an incomplete header or line, or zero bytes. They are ignored.
    /// </summary>
    public bool HasTornTail { get; private set; }

    /// <summary>
    /// Gets the length of the record up to and including its last complete line, or zero if the header is not complete. Zero for a damaged record.
    /// </summary>
    public long CompleteLength { get; private set; }

    /// <summary>
    /// Gets the number of lines the reader gives: the complete lines, or for a damaged record the lines that can be salvaged.
    /// </summary>
    public long LineCount { get; private set; }

    /// <summary>
    /// Opens a record and inspects all of it. A record that was open is closed first.
    /// </summary>
    /// <param name="record">The path of the record.</param>
    /// <exception cref="FileNotFoundException">The record is not there.</exception>
    /// <exception cref="FileDeletePendingException">The record has been deleted and only its name is left until something else closes the handle it
    /// has on it, which happens on Windows.</exception>
    /// <exception cref="IOException">The record could not be opened or read. The reader is then closed.</exception>
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    public void Open(IAbsoluteFilePath record)
    {
        ObjectDisposedException.ThrowIf(_buffer is null, this);
        Close();

        _handle = record.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        try
        {
            _length = RandomAccess.GetLength(_handle);
            _windowStart = 0;
            _windowCount = 0;

            Inspect();
        }
        catch
        {
            Close();
            throw;
        }
    }

    /// <summary>
    /// Reads the next line of the record that is open.
    /// </summary>
    /// <returns><see langword="false"/> when the record has no more lines.</returns>
    /// <exception cref="IOException">The record could not be read, or it has changed since it was inspected.</exception>
    /// <exception cref="InvalidOperationException">No record is open.</exception>
    public bool TryRead(out JournalLine line)
    {
        if (_handle is null)
            throw new InvalidOperationException("No journal record is open.");

        if (IsDamaged)
            return TryReadSalvaged(out line);

        line = default;

        if (_position >= CompleteLength)
            return false;

        var remaining = Peek(_position, MaxLineLength);
        int lineLength = remaining.IsEmpty ? MaxLineLength : GetLineLength(remaining[0]);

        // The inspection found every line up to the complete length well formed, so anything else was written since.
        if (remaining.Length < lineLength || !JournalRecordFormat.TryParseLine(remaining[..lineLength], out line))
            throw new IOException("The journal record changed while it was being read.");

        _position += lineLength;
        return true;
    }

    /// <summary>
    /// Closes the record that is open, if one is. The reader can be opened on another record afterwards.
    /// </summary>
    public void Close()
    {
        _handle?.Dispose();
        _handle = null;
    }

    /// <summary>
    /// Closes the record that is open and gives the buffer back to the pool.
    /// </summary>
    public void Dispose()
    {
        Close();

        if (_buffer is { } buffer)
        {
            _buffer = null;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int GetLineLength(byte kind)
    {
        return JournalRecordFormat.IsKind(kind) ? JournalRecordFormat.GetLineLength((JournalLineKind)kind) : JournalRecordFormat.ShortLineLength;
    }

    // Goes through the whole record once and says what JournalRecordReader says of the same content when it is created.
    private void Inspect()
    {
        IsDamaged = false;
        HasTornTail = false;
        CompleteLength = 0;
        LineCount = 0;
        _skipping = false;

        var header = JournalRecordFormat.Header;

        if (!Peek(0, header.Length).StartsWith(header))
        {
            // A record with an incomplete header and no complete line is empty.
            if (IsTornTail(0, header))
                HasTornTail = _length > 0;
            else
                IsDamaged = true;
        }
        else
        {
            long offset = header.Length;

            while (offset < _length)
            {
                var remaining = Peek(offset, MaxLineLength);
                int lineLength = remaining.IsEmpty ? MaxLineLength : GetLineLength(remaining[0]);

                if (remaining.Length >= lineLength && JournalRecordFormat.TryParseLine(remaining[..lineLength], out _))
                {
                    LineCount++;
                    offset += lineLength;
                    continue;
                }

                if (IsTornTail(offset, default))
                    HasTornTail = true;
                else
                    IsDamaged = true;

                break;
            }

            CompleteLength = offset;
        }

        if (IsDamaged)
        {
            // The framing cannot be trusted, so the lines are whatever is well formed between two line feeds.
            HasTornTail = false;
            CompleteLength = 0;
            LineCount = 0;
            _position = 0;

            while (TryReadSalvaged(out _))
                LineCount++;
        }

        _position = IsDamaged ? 0 : Math.Min(header.Length, _length);
        _skipping = false;
    }

    // Returns true if what the record holds from an offset on is what a write cut short by a crash leaves (see JournalRecordFormat.IsTornTail), without
    // holding more of it than the buffer: the first bytes decide together with whether everything after them is zero bytes.
    private bool IsTornTail(long offset, ReadOnlySpan<byte> expected)
    {
        var head = Peek(offset, TailHeadLength);

        if (head.Length > TailHeadLength)
            head = head[..TailHeadLength];

        if (!JournalRecordFormat.IsTornTail(head, expected))
            return false;

        for (long position = offset + head.Length; position < _length;)
        {
            var rest = Peek(position, 1);

            if (rest.IsEmpty)
                break;

            if (rest.ContainsAnyExcept((byte)0))
                return false;

            position += rest.Length;
        }

        return true;
    }

    // Reads the next line of a damaged record: the next stretch between two line feeds that is a well-formed line. A stretch that is longer than a line
    // can be is passed over without being held.
    private bool TryReadSalvaged(out JournalLine line)
    {
        line = default;

        while (_position < _length)
        {
            var remaining = Peek(_position, _skipping ? 1 : MaxLineLength);

            if (remaining.IsEmpty)
                break;

            int lineFeedIndex = remaining.IndexOf(JournalRecordFormat.LineFeed);

            if (lineFeedIndex < 0)
            {
                // No line feed in what the buffer holds from here: either the record ends without one, or the stretch is longer than a line.
                _position += remaining.Length;
                _skipping = true;
                continue;
            }

            _position += lineFeedIndex + 1;

            if (_skipping)
            {
                // The end of a stretch that began before what the buffer holds, and that was therefore too long to be a line.
                _skipping = false;
                continue;
            }

            if (JournalRecordFormat.TryParseLine(remaining[..(lineFeedIndex + 1)], out line))
                return true;
        }

        _position = _length;
        return false;
    }

    // Returns what the record holds from an offset on, as far as the buffer has it: at least the number of bytes asked for, or everything up to the end
    // of the record if that is less. The buffer is filled again from the offset when it does not hold that much.
    private ReadOnlySpan<byte> Peek(long offset, int minCount)
    {
        if (offset >= _length)
            return default;

        long windowEnd = _windowStart + _windowCount;

        if (offset < _windowStart || offset + minCount > windowEnd)
        {
            // Everything the buffer does not hold from here to the end of the record is read, unless the buffer already reaches the end.
            if (offset < _windowStart || offset >= windowEnd || windowEnd < _length)
                Fill(offset);
        }

        // A record that got shorter since it was opened gives nothing past its end, and nothing past the length that was read at the opening is handed
        // out either: a record that grew is read as it was then.
        int start = (int)(offset - _windowStart);
        int count = (int)Math.Min(_windowCount - start, _length - offset);

        return _buffer.AsSpan(start, count);
    }

    private void Fill(long offset)
    {
        var buffer = _buffer.AsSpan(0, _bufferSize);
        int count = 0;

        while (count < buffer.Length)
        {
            int read = RandomAccess.Read(_handle!, buffer[count..], offset + count);

            if (read is 0)
                break;

            count += read;
        }

        _windowStart = offset;
        _windowCount = count;
    }
}
