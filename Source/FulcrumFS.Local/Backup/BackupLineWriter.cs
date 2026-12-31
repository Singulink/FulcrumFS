using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace FulcrumFS.Backup;

/// <summary>
/// Writes a change set or a manifest to a stream, one line at a time, through a buffer of a fixed size. <see cref="BackupLineFormat"/> says what the two
/// have in common.
/// </summary>
/// <remarks>
/// <para>
/// The file is complete once <c>Complete</c> has returned. A writer that is disposed before that leaves a file without a trailer, which every reader
/// refuses. Nothing is flushed to disk: a caller that writes to a file does that itself after <c>Complete</c>, before it gives the file its name.</para>
/// <para>
/// The lines have to be given in the order of the file, which the writer checks, so that it never writes a file that a reader refuses.</para>
/// <para>
/// The writer does not own the stream, which the caller disposes. The type is not thread-safe.</para>
/// </remarks>
internal abstract class BackupLineWriter<TLine> : IDisposable where TLine : struct
{
    private readonly Stream _stream;
    private readonly int _bufferSize;

    private byte[]? _buffer;
    private int _buffered;
    private Crc32C _checksum;
    private TLine _previous;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupLineWriter{TLine}"/> class.
    /// </summary>
    /// <param name="stream">The stream to write to, from its current position on.</param>
    /// <param name="header">The title and the header, each line with its line feed.</param>
    /// <param name="bufferSize">The number of bytes that are gathered before they are written to the stream.</param>
    protected BackupLineWriter(Stream stream, string header, int bufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, BackupLineFormat.MinBufferSize);

        _stream = stream;
        _bufferSize = bufferSize;
        _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        _buffered = Encoding.ASCII.GetBytes(header, _buffer);
    }

    /// <summary>
    /// Gets the number of lines that were written so far, without the title, the header and what ends the file.
    /// </summary>
    public long LineCount { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the file was written to its end.
    /// </summary>
    public bool IsCompleted { get; private set; }

    /// <summary>
    /// Writes a line.
    /// </summary>
    /// <exception cref="ArgumentException">The line is the default value, does not come after the line before it in the order of the file, or does not
    /// belong in this file. Nothing was written, and the writer can go on.</exception>
    /// <exception cref="IOException">The stream could not be written. The writer writes nothing more.</exception>
    /// <exception cref="InvalidOperationException">The file has been completed, or an earlier write failed.</exception>
    public void Write(in TLine line)
    {
        EnsureWriting();

        if (GetProblem(line) is { } problem)
            throw new ArgumentException($"The line '{line}' {problem}.", nameof(line));

        if (LineCount > 0 && !CanFollow(_previous, line))
            throw new ArgumentException($"The line '{line}' does not come after '{_previous}' in the order of the file.", nameof(line));

        if (_buffered + BackupLineFormat.MaxLineLength > _bufferSize)
            WriteBuffer(isTrailer: false);

        _buffered += WriteLine(_buffer.AsSpan(_buffered, BackupLineFormat.MaxLineLength), line);
        _previous = line;
        LineCount++;
    }

    /// <summary>
    /// Gives the buffer back to the pool. The stream is left open, and what was still held back is not written to it.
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
    /// Writes what the format has after the last line, the trailer and everything that was still held back to the stream.
    /// </summary>
    /// <param name="beforeTrailer">What stands between the last line and the trailer, with its line feed. Empty if the format has nothing there.</param>
    /// <exception cref="IOException">The stream could not be written. The writer writes nothing more.</exception>
    /// <exception cref="InvalidOperationException">The file has been completed already, or an earlier write failed.</exception>
    protected void WriteEnd(string beforeTrailer)
    {
        EnsureWriting();

        if (_buffered + beforeTrailer.Length > _bufferSize)
            WriteBuffer(isTrailer: false);

        _buffered += Encoding.ASCII.GetBytes(beforeTrailer, _buffer.AsSpan(_buffered));
        WriteBuffer(isTrailer: false);

        Utf8.TryWrite(_buffer, CultureInfo.InvariantCulture, $"END {LineCount} {_checksum.Value:x8}\n", out _buffered);
        WriteBuffer(isTrailer: true);

        IsCompleted = true;
        Dispose();
    }

    /// <summary>
    /// Writes a line with its line feed into a span that is long enough for any line, and returns the number of bytes.
    /// </summary>
    protected abstract int WriteLine(Span<byte> destination, in TLine line);

    /// <summary>
    /// Returns <see langword="true"/> if a line can come straight after another in the order of the file.
    /// </summary>
    protected abstract bool CanFollow(in TLine previous, in TLine line);

    /// <summary>
    /// Returns why a line cannot be written to this file, worded to follow the line in a message, or <see langword="null"/> if it can.
    /// </summary>
    protected abstract string? GetProblem(in TLine line);

    private void WriteBuffer(bool isTrailer)
    {
        try
        {
            _stream.Write(_buffer!, 0, _buffered);
        }
        catch
        {
            // What the stream holds is not known, and nothing follows it.
            Dispose();
            throw;
        }

        if (!isTrailer)
            _checksum.Append(_buffer.AsSpan(0, _buffered));

        _buffered = 0;
    }

    private void EnsureWriting()
    {
        if (_buffer is null)
            throw new InvalidOperationException(IsCompleted ? "The file has been completed." : "The writer is closed, and nothing more is written.");
    }
}
