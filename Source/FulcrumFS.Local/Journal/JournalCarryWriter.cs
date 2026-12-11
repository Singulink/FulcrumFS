using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Journal;

/// <summary>
/// Writes a carry of the journal: what was still pending in the input that a session start or a run read. The carry is written to a
/// temporary file in the journal directory and flushed, and moving it into place under its number is a call of its own.
/// </summary>
/// <remarks>
/// <para>
/// <b>A carry is written from a reading, and only from one that finished.</b> The writer is created from the <see cref="JournalReader"/> whose
/// input it carries, once that reader has made its first pass. It takes its number from the reader's listing, so a caller hands it none.
/// <see cref="Complete"/> refuses while the reader's second pass has not given its last line, and for a reader whose pass failed. Nothing is
/// decided from a reading that did not finish, and a carry is a decision: it is what makes the input left over. The order that follows cannot be
/// got wrong without an exception: the reader finishes, the carry is completed, the carry is moved, and only then does the listing delete its
/// input (<see cref="JournalListing.DeleteInput"/>, which takes the writer and refuses one that was not moved into place).</para>
/// <para>
/// <b>Two steps, with the caller's ownership check between them.</b> <see cref="Complete"/> ends the writing: everything is on disk in the
/// temporary file. <see cref="TryMoveIntoPlace"/> gives the carry its name. A carry is moved into place only after an ownership check that began
/// after its input was read, by a run and by a session start alike, and that check is the caller's: nothing here confirms ownership. Until the
/// move, nothing in the repository has changed but for a temporary file under a name that is never used twice, which the next session start or run
/// removes if it is left behind.</para>
/// <para>
/// <b>What it writes.</b> A carry has the format of a segment: the header, then the lines the caller gives it, in the order they are given. The
/// writer does not look at what a line says: the lines of unfinished transactions as they were read, the state lines the caller decided, the
/// <c>P</c> and <c>Q</c> lines of a run, and the <c>C</c> of a late commit are all the caller's choice.</para>
/// <para>
/// <b>A failure fails the caller.</b> A write or a flush that fails throws, and the writer writes nothing more: the temporary file is not a carry
/// and is never moved. Nothing is tried again.</para>
/// <para>
/// The lines are gathered in a buffer that is rented once, so a carry of any length is written with a bounded amount of memory, and writing a line
/// allocates nothing. The type is not thread-safe.</para>
/// </remarks>
internal sealed class JournalCarryWriter : IDisposable
{
    /// <summary>
    /// The size of the buffer unless another is asked for: 64 KB.
    /// </summary>
    public const int DefaultBufferSize = 64 * 1024;

    /// <summary>
    /// The smallest buffer the writer works with, which holds the header or the longest line.
    /// </summary>
    public const int MinBufferSize = 64;

    private readonly JournalReader _reader;
    private readonly IAbsoluteDirectoryPath _directory;
    private readonly int _bufferSize;

    private SafeFileHandle? _handle;
    private byte[]? _buffer;
    private int _buffered;
    private long _written;

    private JournalCarryWriter(JournalReader reader, long number, IAbsoluteFilePath temporaryFile, SafeFileHandle handle, int bufferSize)
    {
        _reader = reader;
        _directory = reader.Listing.Directory;
        _handle = handle;

        Number = number;
        TemporaryFile = temporaryFile;

        // The pool may hand out a larger array. Only the size that was asked for is used, so that the bound is the one the caller set.
        _bufferSize = bufferSize;
        _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        JournalSegmentFormat.Header.CopyTo(_buffer);
        _buffered = JournalSegmentFormat.Header.Length;
    }

    /// <summary>
    /// Gets the listing whose input the carry is written from.
    /// </summary>
    public JournalListing Listing => _reader.Listing;

    /// <summary>
    /// Gets the number that the carry takes when it is moved into place: the highest number of the files it is written from
    /// (<see cref="JournalListing.NextCarryNumber"/>).
    /// </summary>
    public long Number { get; }

    /// <summary>
    /// Gets the path of the temporary file that the carry is written to. Once the carry has been moved into place, nothing is there.
    /// </summary>
    public IAbsoluteFilePath TemporaryFile { get; }

    /// <summary>
    /// Gets the number of lines that have been written.
    /// </summary>
    public long LineCount { get; private set; }

    /// <summary>
    /// Gets the number of bytes of the carry so far: its header and its lines.
    /// </summary>
    public long Length => _written + _buffered;

    /// <summary>
    /// Gets a value indicating whether <see cref="Complete"/> has returned: the whole carry is on disk in the temporary file.
    /// </summary>
    public bool IsCompleted { get; private set; }

    /// <summary>
    /// Gets the path of the carry once <see cref="TryMoveIntoPlace"/> has moved it into place; <see langword="null"/> before.
    /// </summary>
    public IAbsoluteFilePath? File { get; private set; }

    /// <summary>
    /// Creates the temporary file of the carry that is written from the input of a reader, in the journal directory of the reader's listing and
    /// under a random name that has never been used, and rents the buffer from the shared array pool.
    /// </summary>
    /// <param name="reader">The reader of the input that the carry is written from, which has made its first pass. The carry can be completed
    /// once the reader's second pass has given its last line.</param>
    /// <param name="bufferSize">The number of bytes of the carry that are held in memory at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is less than <see cref="MinBufferSize"/>.</exception>
    /// <exception cref="InvalidOperationException">The reader has not made its first pass, or its reading did not finish; or no carry is written
    /// from the reader's listing, because it is empty or its input is one carry with nothing above it. Nothing was created.</exception>
    /// <exception cref="IOException">The temporary file could not be created.</exception>
    public static JournalCarryWriter Create(JournalReader reader, int bufferSize = DefaultBufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, MinBufferSize);

        if (!reader.HasReadStates)
            throw new InvalidOperationException("A carry is written from a reader that has made its first pass and whose reading has not failed.");

        // Before anything is created: this throws for a listing that no carry is written from.
        long number = reader.Listing.NextCarryNumber;

        var file = JournalTemporaryFile.GetNewFile(reader.Listing.Directory);
        var handle = file.OpenHandle(FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);

        return new JournalCarryWriter(reader, number, file, handle, bufferSize);
    }

    /// <summary>
    /// Writes a line to the carry.
    /// </summary>
    /// <exception cref="IOException">The carry could not be written. The writer writes nothing more.</exception>
    /// <exception cref="InvalidOperationException">The carry has been completed, or an earlier write failed.</exception>
    public void Write(in JournalSegmentLine line)
    {
        EnsureWriting();

        if (_buffered + JournalSegmentFormat.MaxLineLength > _bufferSize)
            WriteBuffer();

        _buffered += JournalSegmentFormat.Write(_buffer.AsSpan(_buffered, _bufferSize - _buffered), line);
        LineCount++;
    }

    /// <summary>
    /// Ends the writing: writes what the buffer holds, flushes the temporary file to disk and closes it. Nothing is moved.
    /// </summary>
    /// <exception cref="IOException">The carry could not be written or flushed. The temporary file is not a carry and is never moved.</exception>
    /// <exception cref="InvalidOperationException">The reading that the carry is written from has not finished: the second pass of its reader
    /// has not given its last line, or a pass failed. Or the carry has been completed already, or an earlier write failed. Nothing was done.
    /// </exception>
    public void Complete()
    {
        EnsureWriting();

        // Nothing is decided from a reading that did not finish, and until the second pass has given its last line, the files it has not gone
        // through have not been compared with what the first pass found of them.
        if (!_reader.IsCompleted)
            throw new InvalidOperationException("The reading that the carry is written from has not finished, so the carry is not completed.");

        WriteBuffer();

        try
        {
            DurableIO.FlushFile(_handle!, TemporaryFile);
        }
        finally
        {
            Close();
        }

        IsCompleted = true;
    }

    /// <summary>
    /// Moves the completed carry into place under its <see cref="Number"/>, with a move that does not overwrite, and then flushes the journal
    /// directory, which is what makes the move durable on Unix.
    /// </summary>
    /// <returns>The outcome of the move. Its status is <see cref="FileMoveStatus.Moved"/> if the carry is in place. Any other status means that it
    /// is not, that nothing was replaced and that the caller's take or run has failed:
    /// <list type="bullet">
    /// <item><see cref="FileMoveStatus.DestinationExists"/>: a carry of that number is there already, which another instance wrote. It is left as
    /// it is.</item>
    /// <item><see cref="FileMoveStatus.SourceNotFound"/> or <see cref="FileMoveStatus.SourceDeletePending"/>: the temporary file is gone, which
    /// means that the session start or the run of another instance removed it.</item>
    /// <item>Any other status: the journal directory cannot be reached, or something holds the temporary file.</item>
    /// </list>
    /// <see cref="FileMoveResult.ThrowIfFailed"/> throws the exception for a status other than <see cref="FileMoveStatus.Moved"/>.
    /// </returns>
    /// <remarks>
    /// <b>This changes the repository by path, and the ownership check that covers it is the caller's:</b> a check that began after the input of
    /// the carry was read. The move also arbitrates by itself, since it replaces nothing.
    /// </remarks>
    /// <exception cref="IOException">The move failed in a way that none of the statuses stands for, or the journal directory could not be flushed
    /// after the move, in which case the carry is in place and may not be durable.</exception>
    /// <exception cref="InvalidOperationException">The carry has not been completed, or has been moved already.</exception>
    public FileMoveResult TryMoveIntoPlace()
    {
        if (!IsCompleted)
            throw new InvalidOperationException("The carry has not been completed.");

        if (File is not null)
            throw new InvalidOperationException("The carry has been moved into place already.");

        var file = JournalFileName.Carry(Number).GetFile(_directory);
        var result = TemporaryFile.TryMoveToExclusive(file);

        if (result.Status is FileMoveStatus.Moved)
        {
            File = file;
            DurableIO.FlushDirectory(_directory);
        }

        return result;
    }

    /// <summary>
    /// Deletes the temporary file of a carry that is not going to be moved into place, which a caller that gives up while it is the owner does. A
    /// temporary file that is left is removed by the next session start or run.
    /// </summary>
    /// <returns>What the deletion came to. Does nothing, and returns <see cref="FileDeleteStatus.NotFound"/>, once the carry has been moved into
    /// place.</returns>
    /// <exception cref="IOException">The deletion failed in a way that none of the statuses stands for.</exception>
    public FileDeleteStatus DeleteTemporaryFile()
    {
        Close();
        return File is null ? TemporaryFile.TryDelete().Status : FileDeleteStatus.NotFound;
    }

    /// <summary>
    /// Closes the temporary file, if it is open, and gives the buffer back to the pool. Nothing is deleted: a temporary file that was not moved
    /// into place stays where it is.
    /// </summary>
    public void Dispose() => Close();

    private void WriteBuffer()
    {
        try
        {
            RandomAccess.Write(_handle!, _buffer.AsSpan(0, _buffered), _written);
        }
        catch
        {
            // What the file holds beyond its last good write is not known, and nothing follows it.
            Close();
            throw;
        }

        _written += _buffered;
        _buffered = 0;
    }

    private void Close()
    {
        _handle?.Dispose();
        _handle = null;

        if (_buffer is { } buffer)
        {
            _buffer = null;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void EnsureWriting()
    {
        if (_handle is null)
            throw new InvalidOperationException(IsCompleted ? "The carry has been completed." : "The carry is closed, and nothing more is written to it.");
    }
}
