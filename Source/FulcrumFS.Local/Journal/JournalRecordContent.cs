using System.Buffers;

namespace FulcrumFS.Journal;

/// <summary>
/// The content of a record, which is a lost file or a waiting file, read whole from disk into a buffer rented from the shared array pool. It must be
/// disposed, which gives the buffer back, and must not be copied or used after that. A run reads these files in pieces instead (see
/// <see cref="JournalRecordLineReader"/>); this is for a caller that knows a record to be small.
/// </summary>
internal struct JournalRecordContent : IDisposable
{
    private byte[]? _buffer;
    private readonly int _length;

    private JournalRecordContent(byte[] buffer, int length)
    {
        _buffer = buffer;
        _length = length;
    }

    /// <summary>
    /// Gets the bytes of the record.
    /// </summary>
    public readonly ReadOnlySpan<byte> Span => _buffer.AsSpan(0, _length);

    /// <summary>
    /// Reads a record. The record is opened with sharing that blocks no move and no deletion of it; an I/O failure is thrown.
    /// </summary>
    /// <remarks>
    /// The record is read through a file handle and not a stream, so that reading it allocates nothing but the handle.
    /// </remarks>
    public static JournalRecordContent Read(IAbsoluteFilePath record)
    {
        using var handle = record.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = RandomAccess.GetLength(handle);

        if (length > Array.MaxLength)
            throw new IOException($"The journal record '{record.PathDisplay}' is too large to read.");

        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)length);

        try
        {
            int read = 0;

            // The record can be appended to or cut back while it is read, so the length that was read is what counts.
            while (read < length)
            {
                int count = RandomAccess.Read(handle, buffer.AsSpan(read, (int)length - read), read);

                if (count is 0)
                    break;

                read += count;
            }

            return new JournalRecordContent(buffer, read);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    /// <summary>
    /// Creates a reader over the content, which inspects it.
    /// </summary>
    public readonly JournalRecordReader CreateReader() => new(Span);

    /// <summary>
    /// Gives the buffer back to the pool.
    /// </summary>
    public void Dispose()
    {
        if (_buffer is { } buffer)
        {
            _buffer = null;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
