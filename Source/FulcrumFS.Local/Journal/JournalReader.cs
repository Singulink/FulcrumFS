using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Journal;

/// <summary>
/// Reads the input of a session start or a run from the journal: the carry that counts and every segment above it, as one stream of lines,
/// in two passes and through a buffer of a fixed size.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two passes.</b> The first (<see cref="ReadStates"/>) takes each transaction's state from its state lines, in the order they appear across the
/// whole input, by the legal changes that <see cref="JournalReadStatus"/> applies. It keeps one small entry per transaction and nothing per
/// line. The second (<see cref="TryReadLine"/>) gives every line of the input in order, each with the state that the first pass gave its
/// transaction, so that the caller can act on a line knowing how its transaction came out, wherever in the input that was decided. The second pass
/// gives the state lines too: a caller that copies a transaction into a carry as it is copies every line, and one that acts on files passes over
/// the state lines (<see cref="JournalSegmentLine.IsStateLine"/>). A caller that decides something for each transaction between the two passes notes it in
/// the entry of the transaction (<see cref="SetNote"/>), and gets it back with each of its lines.</para>
/// <para>
/// <b>The length of each file is fixed when it is first read,</b> and the second pass reads no further. A segment that something still appends to
/// is read as long as it was then, in both passes.</para>
/// <para>
/// <b>Where a file ends.</b> A last line that is cut short, and a run of zero bytes that reaches the end of the file, are the end of the file and
/// not damage: nothing depended on what was written there. A segment with an incomplete header and no complete line is empty.</para>
/// <para>
/// <b>Damage</b> is anything else that is not a well-formed line: a stretch that ends with a line feed and is no line, zero bytes followed by other
/// content, and a header that is not the journal's. Two things are damage because of the file they are in. A <c>P</c> or a <c>Q</c> line in a
/// segment, whole or cut short at its end, is damage: neither is ever appended to a segment, so not even the start of one is what an append left
/// there. And a carry whose header is incomplete is damage, where such a segment is empty: a carry is flushed before it is moved into place, so no
/// interruption leaves one in that state, and reading it as empty would silently drop everything it held. The reader says that the input holds
/// damage (<see cref="IsDamaged"/>), passes over it, and goes on with the well-formed lines around it. What follows from damage is the caller's:
/// this type decides nothing about the repository.</para>
/// <para>
/// <b>A reading that did not finish decides nothing.</b> A file of the input that is gone when it is read, or that cannot be opened or read to the
/// length that was fixed for it, fails the reading with the exception of the failure. So does a file that the second pass finds changed, by what
/// it compares: the file is shorter than it was, it gives another number of lines than it gave, it shows damage where it showed none or none
/// where it showed some, or it holds a line of a transaction of which the first pass saw no line. The bytes themselves are not compared, so a
/// file of the same length that holds other well-formed lines of the same transactions is read as it then is. That is enough, because nothing
/// rewrites a journal file in place and no name is used twice: the file under a name of the input is the file that the first pass read, and
/// below the length that was fixed for it nothing changes.</para>
/// <para>
/// <b>The reader says whether it finished, and answers nothing if it did not.</b> <see cref="IsCompleted"/> is true once the second pass has
/// given its last line, which is when every file has been compared. A reader whose pass failed, and one that was disposed before its second pass
/// had given its last line, refuses from then on: every member that answers from the reading throws. A carry is written from a reader and is
/// completed only once that reader has finished (<see cref="JournalCarryWriter.Complete"/>), so a caller that stops the second pass early cannot
/// put a carry in place.</para>
/// <para>
/// Every file is opened sharing reads, writes and deletion, so the reader never makes an append, a flush, a move or a deletion fail. One file is
/// open at a time. A reading allocates its buffer, which is rented once, the entries of the transactions, and a file handle for each file in each
/// pass; reading a line allocates nothing. The type is not thread-safe.</para>
/// </remarks>
internal sealed class JournalReader : IDisposable
{
    /// <summary>
    /// The size of the buffer unless another is asked for: 64 KB, which holds about 1,100 of the longest lines.
    /// </summary>
    public const int DefaultBufferSize = 64 * 1024;

    /// <summary>
    /// The smallest buffer the reader works with, which holds the header or the longest line.
    /// </summary>
    public const int MinBufferSize = 64;

    private const int MaxLineLength = JournalSegmentFormat.MaxLineLength;

    // The values of the pass. A reading that did not finish is one whose pass failed, or whose reader was disposed before its second pass had
    // given its last line.
    private const int NotRead = 0;
    private const int StatesRead = 1;
    private const int Completed = 2;
    private const int NotFinished = -1;

    private readonly IAbsoluteDirectoryPath _directory;
    private readonly JournalFileName[] _input;
    private readonly FileState[] _files;
    private readonly Dictionary<JournalTransactionId, JournalReadStatus> _transactions = [];

    private readonly int _bufferSize;
    private byte[]? _buffer;

    private int _pass = NotRead;

    // The file that is open, where the next line of it is read from, and what the pass has found in it so far.
    private int _fileIndex;
    private SafeFileHandle? _handle;
    private long _length;
    private long _position;
    private bool _isHeaderRead;
    private long _fileLineCount;
    private bool _isFileDamaged;

    // The part of the open file that the buffer holds.
    private long _windowStart;
    private int _windowCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalReader"/> class for the input of a listing, and rents its buffer from the shared array
    /// pool. Nothing is read yet.
    /// </summary>
    /// <param name="listing">The listing whose input is read.</param>
    /// <param name="bufferSize">The number of bytes of the input that are held in memory at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is less than <see cref="MinBufferSize"/>.</exception>
    public JournalReader(JournalListing listing, int bufferSize = DefaultBufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, MinBufferSize);

        Listing = listing;

        _directory = listing.Directory;
        _input = [.. listing.Input];
        _files = new FileState[_input.Length];

        // The pool may hand out a larger array. Only the size that was asked for is used, so that the bound is the one the caller set.
        _bufferSize = bufferSize;
        _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
    }

    /// <summary>
    /// Gets the listing whose input is read.
    /// </summary>
    public JournalListing Listing { get; }

    /// <summary>
    /// Gets a value indicating whether the first pass has read the whole input, and the reading has not failed or been given up since.
    /// </summary>
    public bool HasReadStates => _pass is StatesRead or Completed;

    /// <summary>
    /// Gets a value indicating whether both passes have finished: the second pass has given its last line, and so has compared every file of the
    /// input with what the first pass found of it. Only then is the reading one to decide from.
    /// </summary>
    public bool IsCompleted => _pass is Completed;

    /// <summary>
    /// Gets a value indicating whether the input holds damage: something that is not a well-formed line and is not the end of a file. The
    /// well-formed lines of a damaged input are read all the same.
    /// </summary>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public bool IsDamaged
    {
        get {
            EnsureStatesRead();

            foreach (var file in _files)
            {
                if (file.IsDamaged)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Gets the number of well-formed lines in the input, which is the number of lines that the second pass gives.
    /// </summary>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public long LineCount
    {
        get {
            EnsureStatesRead();
            long count = 0;

            foreach (var file in _files)
                count += file.LineCount;

            return count;
        }
    }

    /// <summary>
    /// Gets the number of bytes of the input: the lengths of its files as they were fixed when each was first read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public long Length
    {
        get {
            EnsureStatesRead();
            long length = 0;

            foreach (var file in _files)
                length += file.Length;

            return length;
        }
    }

    /// <summary>
    /// Gets the file of the input that a pass was reading when it failed: one that was gone, could not be opened or read to its end, or was found
    /// changed. <see langword="null"/> while no pass has failed. It answers after the reading has failed, unlike the members that answer from the
    /// reading.
    /// </summary>
    public JournalFileName? FailedFile { get; private set; }

    /// <summary>
    /// Gets the transactions that have a line in the input, each with the status that its state lines give it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public IReadOnlyDictionary<JournalTransactionId, JournalReadStatus> Transactions
    {
        get {
            EnsureStatesRead();
            return _transactions;
        }
    }

    private bool IsCarry => _input[_fileIndex].Kind is JournalFileKind.Carry;

    /// <summary>
    /// Makes the first pass: reads the whole input, fixes the length of each of its files, and takes each transaction's state from its state lines.
    /// </summary>
    /// <exception cref="FileNotFoundException">A file of the input is gone.</exception>
    /// <exception cref="IOException">A file of the input could not be opened or read to its end. Nothing is to be decided from the reading, and
    /// the reader answers nothing from then on.</exception>
    /// <exception cref="InvalidOperationException">The first pass has been made already, or the reader was disposed before it was made.</exception>
    public void ReadStates()
    {
        EnsureFinishing();

        if (_pass is not NotRead)
            throw new InvalidOperationException("The first pass over the journal has been made already.");

        try
        {
            for (_fileIndex = 0; _fileIndex < _input.Length; _fileIndex++)
            {
                Open(isFirstPass: true);

                while (TryReadNext(out var line))
                {
                    if (line.Transaction.IsDefault)
                        continue;

                    ref var status = ref CollectionsMarshal.GetValueRefOrAddDefault(_transactions, line.Transaction, out bool exists);
                    status = exists ? status.Apply(line) : JournalReadStatus.Start(line);
                }

                _files[_fileIndex] = new FileState(_length, _fileLineCount, _isFileDamaged);
                Close();
            }
        }
        catch
        {
            // What was read is not to be used, and the reader does not go on to a second pass over it.
            NoteFailedFile();
            Dispose();
            throw;
        }

        _fileIndex = -1;
        _pass = StatesRead;
    }

    /// <summary>
    /// Notes a number for a transaction, which its status gives from then on (<see cref="JournalReadStatus.Note"/>): in <see cref="Transactions"/>, and with
    /// each of its lines that the second pass gives afterwards. The number means nothing to the reader. It can be noted while <see cref="Transactions"/> is
    /// enumerated.
    /// </summary>
    /// <param name="transaction">The ID of a transaction that has a line in the input.</param>
    /// <param name="note">The number, which takes the place of one that was noted before.</param>
    /// <exception cref="ArgumentException">The transaction has no line in the input.</exception>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public void SetNote(JournalTransactionId transaction, byte note)
    {
        EnsureStatesRead();

        // The entry is changed where it is, which leaves the table as an enumeration of it knows it.
        ref var status = ref CollectionsMarshal.GetValueRefOrNullRef(_transactions, transaction);

        if (Unsafe.IsNullRef(ref status))
            throw new ArgumentException("The transaction has no line in the input.", nameof(transaction));

        status = status.WithNote(note);
    }

    /// <summary>
    /// Gets the files of the input that hold damage, for the caller's report.
    /// </summary>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public List<JournalFileName> GetDamagedFiles()
    {
        EnsureStatesRead();
        var damaged = new List<JournalFileName>();

        for (int i = 0; i < _files.Length; i++)
        {
            if (_files[i].IsDamaged)
                damaged.Add(_input[i]);
        }

        return damaged;
    }

    /// <summary>
    /// Reads the next line of the second pass, which gives every well-formed line of the input in order, as far as the first pass read.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <param name="status">The status that the first pass gave the transaction of the line, from all of the input. The default value for a
    /// <c>P</c> or a <c>Q</c> line, which belongs to no transaction.</param>
    /// <returns><see langword="false"/> when the input has no more lines. The reading is then complete (<see cref="IsCompleted"/>): until this
    /// has been returned, the files that the second pass has not gone through have not been compared with what the first pass found.</returns>
    /// <exception cref="FileNotFoundException">A file of the input is gone.</exception>
    /// <exception cref="IOException">A file of the input could not be opened or read as far as the first pass read it, or the second pass found
    /// it changed (see the remarks of the class for what is compared). Nothing is to be decided from the reading, the lines that were given
    /// included, and the reader answers nothing from then on.</exception>
    /// <exception cref="InvalidOperationException">The first pass has not been made, or the reading did not finish.</exception>
    public bool TryReadLine(out JournalSegmentLine line, out JournalReadStatus status)
    {
        EnsureStatesRead();

        line = default;
        status = default;

        if (_pass is Completed)
            return false;

        try
        {
            while (true)
            {
                if (_handle is null)
                {
                    if (++_fileIndex == _input.Length)
                    {
                        _pass = Completed;
                        return false;
                    }

                    Open(isFirstPass: false);
                }

                if (TryReadNext(out line))
                {
                    if (!line.Transaction.IsDefault && !_transactions.TryGetValue(line.Transaction, out status))
                        throw GetChangedException();

                    return true;
                }

                var first = _files[_fileIndex];

                if (_fileLineCount != first.LineCount || _isFileDamaged != first.IsDamaged)
                    throw GetChangedException();

                Close();
            }
        }
        catch
        {
            NoteFailedFile();
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Closes the file that is open, if one is, and gives the buffer back to the pool. A reader that is disposed before its second pass has given
    /// its last line has not finished its reading, and answers nothing afterwards. One that has finished goes on answering.
    /// </summary>
    public void Dispose()
    {
        if (_pass is not Completed)
            _pass = NotFinished;

        Close();

        if (_buffer is { } buffer)
        {
            _buffer = null;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Notes the file that a pass was reading when it failed, for the caller's report.
    private void NoteFailedFile()
    {
        if ((uint)_fileIndex < (uint)_input.Length)
            FailedFile = _input[_fileIndex];
    }

    // Opens the file at the current index. The first pass fixes its length, and the second reads it to that length and no further, however much
    // the file has grown since.
    private void Open(bool isFirstPass)
    {
        _handle = _input[_fileIndex].GetFile(_directory).OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        _length = RandomAccess.GetLength(_handle);

        if (!isFirstPass)
        {
            long fixedLength = _files[_fileIndex].Length;

            if (_length < fixedLength)
                throw GetChangedException();

            _length = fixedLength;
        }

        _position = 0;
        _isHeaderRead = false;
        _fileLineCount = 0;
        _isFileDamaged = false;
        _windowStart = 0;
        _windowCount = 0;
    }

    private void Close()
    {
        _handle?.Dispose();
        _handle = null;
    }

    // Reads the next well-formed line of the open file, and notes damage that it passes over on the way. Both passes read with this, so both find
    // the same lines in the same bytes.
    private bool TryReadNext(out JournalSegmentLine line)
    {
        line = default;

        while (_position < _length)
        {
            var remaining = Peek(_position, MaxLineLength);

            if (!_isHeaderRead)
            {
                var header = JournalSegmentFormat.Header;
                _isHeaderRead = true;

                if (remaining.StartsWith(header))
                {
                    _position = header.Length;
                    continue;
                }

                // A segment with an incomplete header and no complete line is empty. A carry is flushed before it is moved into place, so no
                // interruption leaves a carry in that state: it is damage, and what it held is not known.
                if (IsEnd(header, out _))
                {
                    _isFileDamaged = IsCarry;
                    _position = _length;
                    break;
                }

                // Not the header of the journal. What the file holds is read for its lines from its start.
                _isFileDamaged = true;
                continue;
            }

            if (JournalSegmentFormat.IsKind(remaining[0]))
            {
                var kind = (JournalSegmentLineKind)remaining[0];
                int lineLength = JournalSegmentFormat.GetLineLength(kind);

                if (remaining.Length >= lineLength && IsWrittenToFile(kind) && JournalSegmentFormat.TryParseLine(remaining[..lineLength], out line))
                {
                    _position += lineLength;
                    _fileLineCount++;

                    return true;
                }
            }

            if (IsEnd(default, out long resume))
            {
                _position = _length;
                break;
            }

            _isFileDamaged = true;
            _position = resume;
        }

        // A file of no bytes has an incomplete header as well.
        if (!_isHeaderRead)
        {
            _isHeaderRead = true;
            _isFileDamaged = IsCarry;
        }

        return false;
    }

    // A line that belongs to no transaction is written by a run into a carry, and never appended to a segment.
    private bool IsWrittenToFile(JournalSegmentLineKind kind)
    {
        return IsCarry || kind is not (JournalSegmentLineKind.ReleasedDeletion or JournalSegmentLineKind.ReportedDeletion);
    }

    // Looks at what the open file holds from the current position on, which is not a well-formed line there (or, if a header is expected, not the
    // header), and returns true if it is the end of the file's content: a line or a header that was cut short, a run of zero bytes, or the one
    // followed by the other, up to the end of the file. If it is not, it is damage, and the reading goes on from the position that is handed out:
    // after the line feed that ends the malformed stretch, or at whatever follows its zero bytes. No more of the file is held than the buffer.
    private bool IsEnd(ReadOnlySpan<byte> expectedHeader, out long resume)
    {
        // The start of the stretch, which decides whether it was cut short. A stretch that does not fit is longer than any line.
        Span<byte> start = stackalloc byte[MaxLineLength];
        long stretchLength = 0;
        long position = _position;

        while (position < _length)
        {
            var chunk = Peek(position, 1);
            int endIndex = chunk.IndexOfAny(JournalSegmentFormat.LineFeed, (byte)0);
            var part = endIndex < 0 ? chunk : chunk[..endIndex];

            if (stretchLength < start.Length)
                part[..(int)Math.Min(part.Length, start.Length - stretchLength)].CopyTo(start[(int)stretchLength..]);

            stretchLength += part.Length;
            position += part.Length;

            if (endIndex < 0)
                continue;

            if (chunk[endIndex] is JournalSegmentFormat.LineFeed)
            {
                // Complete, and not a line.
                resume = position + 1;
                return false;
            }

            break;
        }

        // The zero bytes that follow, if any do.
        while (position < _length)
        {
            var chunk = Peek(position, 1);
            int contentIndex = chunk.IndexOfAnyExcept((byte)0);

            if (contentIndex >= 0)
            {
                // Zero bytes followed by other content.
                resume = position + contentIndex;
                return false;
            }

            position += chunk.Length;
        }

        resume = _length;

        if (stretchLength is 0)
            return true;

        if (stretchLength >= start.Length)
            return false;

        var written = start[..(int)stretchLength];

        // The start of a line that is never written to this file is not what an append to it left.
        if (expectedHeader.IsEmpty)
            return JournalSegmentFormat.IsCutShortLine(written) && IsWrittenToFile((JournalSegmentLineKind)written[0]);

        return written.Length < expectedHeader.Length && expectedHeader.StartsWith(written);
    }

    // Returns what the open file holds from an offset on, as far as the buffer has it: at least the number of bytes asked for, or everything up to
    // the fixed length of the file if that is less. The buffer is filled again from the offset when it does not hold that much.
    private ReadOnlySpan<byte> Peek(long offset, int minCount)
    {
        long windowEnd = _windowStart + _windowCount;

        if (offset < _windowStart || offset >= windowEnd || (offset + minCount > windowEnd && windowEnd < _length))
            Fill(offset);

        int start = (int)(offset - _windowStart);
        return _buffer.AsSpan(start, _windowCount - start);
    }

    // Fills the buffer from an offset, and never past the fixed length of the file.
    private void Fill(long offset)
    {
        int wanted = (int)Math.Min(_bufferSize, _length - offset);
        int count = 0;

        while (count < wanted)
        {
            int read = RandomAccess.Read(_handle!, _buffer.AsSpan(count, wanted - count), offset + count);

            // The file is shorter than it was when its length was fixed, so it cannot be read to its end.
            if (read is 0)
                throw GetChangedException();

            count += read;
        }

        _windowStart = offset;
        _windowCount = count;
    }

    private IOException GetChangedException()
    {
        return new IOException($"The journal file '{_input[_fileIndex].GetFile(_directory).PathDisplay}' changed while it was being read.");
    }

    private void EnsureStatesRead()
    {
        EnsureFinishing();

        if (_pass is NotRead)
            throw new InvalidOperationException("The first pass over the journal has not been made.");
    }

    private void EnsureFinishing()
    {
        if (_pass is NotFinished)
            throw new InvalidOperationException("The reading of the journal did not finish, and nothing is decided from it.");
    }

    // What the first pass found of one file of the input: the length it was read to, and what the second pass has to find again.
    private readonly record struct FileState(long Length, long LineCount, bool IsDamaged);
}
