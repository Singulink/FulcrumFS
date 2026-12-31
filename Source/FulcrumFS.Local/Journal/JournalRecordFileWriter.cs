using System.Buffers;

namespace FulcrumFS.Journal;

/// <summary>
/// Writes a lost file or a waiting file: to a temporary file in the journal directory, in the record format, which is then
/// flushed and moved to where it belongs with a move that does not overwrite.
/// </summary>
/// <remarks>
/// <para>
/// A run writes one lost file for each lost transaction of its input and one waiting file for each commit date among the deletions it does not
/// release, while it streams its input, so many of these are being written at once. The writer therefore keeps no handle: each append opens the
/// temporary file, writes and closes. Nothing is created before the first line is written.</para>
/// <para>
/// <b>Three steps, as for a carry.</b> The lines are appended, unflushed. <see cref="Flush"/> puts them on disk. <see cref="TryMoveTo"/> gives the
/// file its name, and flushes the folder that it is moved into, which is what makes the move durable on Unix. Until the move nothing in the
/// repository has changed but for a temporary file under a name that is never used twice, which the next session start or run removes if it is
/// left behind.</para>
/// <para>
/// <b>A failure fails the caller.</b> An append or a flush that fails throws, and nothing is cut back or tried again: the temporary file is
/// then not a file to move, and the run that was writing it ends with nothing consumed.</para>
/// <para>
/// Nothing here confirms ownership: the check that covers the move is the caller's. The type is not thread-safe.</para>
/// </remarks>
internal sealed class JournalRecordFileWriter
{
    private const int MaxStackLength = 512;

    private long _length;
    private bool _isMoved;

    // Whether an append has gone to create the file: one that then fails can leave it there with nothing in it. It is set also if the name was taken, by a file
    // that is not this writer's, which cannot happen in practice: a name is 64 random bits and is never used again.
    private bool _canExist;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalRecordFileWriter"/> class for a file that is written under a new temporary name in a
    /// journal directory. Nothing is created yet.
    /// </summary>
    public JournalRecordFileWriter(IAbsoluteDirectoryPath journalDirectory)
    {
        TemporaryFile = JournalTemporaryFile.GetNewFile(journalDirectory);
    }

    /// <summary>
    /// Gets the path of the temporary file. Nothing is there before the first line is written, or once the file has been moved.
    /// </summary>
    public IAbsoluteFilePath TemporaryFile { get; }

    /// <summary>
    /// Gets or sets the test hook that is called with the path of the temporary file before each write to it, once it is open. An <see cref="IOException"/>
    /// thrown from it is taken for a failure of the write. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<IAbsoluteFilePath>? WritingHook { get; set; }

    /// <summary>
    /// Gets a value indicating whether lines have been written to the temporary file.
    /// </summary>
    public bool IsCreated => _length > 0;

    /// <summary>
    /// Gets the number of lines that have been written.
    /// </summary>
    public long LineCount { get; private set; }

    /// <summary>
    /// Appends lines to the temporary file, without a flush. The first append creates the file and writes the header before the lines.
    /// </summary>
    /// <exception cref="IOException">The lines could not be written. Nothing more is to be written to the file.</exception>
    public void Append(ReadOnlySpan<JournalLine> lines)
    {
        if (lines.IsEmpty)
            return;

        bool includeHeader = _length is 0;
        int contentLength = JournalRecordFormat.GetLength(lines, includeHeader);

        byte[]? rented = null;
        Span<byte> content = contentLength <= MaxStackLength ? stackalloc byte[MaxStackLength] : (rented = ArrayPool<byte>.Shared.Rent(contentLength));

        try
        {
            content = content[..JournalRecordFormat.Write(content, lines, includeHeader)];

            _canExist = true;

            // The name has never been used, so the first write creates the file and every later one opens the file that the first created.
            using var handle = TemporaryFile.OpenHandle(includeHeader ? FileMode.CreateNew : FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);

            WritingHook?.Invoke(TemporaryFile);
            RandomAccess.Write(handle, content, _length);
            _length += content.Length;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        LineCount += lines.Length;
    }

    /// <summary>
    /// Flushes the temporary file to disk, which a caller does before it moves the file into place.
    /// </summary>
    /// <exception cref="InvalidOperationException">Nothing was written.</exception>
    /// <exception cref="IOException">The file could not be flushed, or is no longer there.</exception>
    public void Flush()
    {
        if (!IsCreated)
            throw new InvalidOperationException("Nothing was written to the file.");

        using var handle = TemporaryFile.OpenHandle(FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);
        DurableIO.FlushFile(handle, TemporaryFile);
    }

    /// <summary>
    /// Moves the flushed temporary file to where it belongs, with a move that does not overwrite, and then flushes the folder that it was moved
    /// into.
    /// </summary>
    /// <param name="destination">The path that the file gets.</param>
    /// <returns>The outcome of the move. Its status is <see cref="FileMoveStatus.Moved"/> if the file is in place, and <see
    /// cref="FileMoveStatus.DestinationExists"/> if the name is taken, in which case nothing was replaced and the temporary file is still there.
    /// Any other status means that the file could not be moved.</returns>
    /// <remarks>
    /// This changes the repository by path, and the ownership check that covers it is the caller's.
    /// </remarks>
    /// <exception cref="IOException">The move failed in a way that none of the statuses stands for, or the folder could not be flushed after the
    /// move.</exception>
    public FileMoveResult TryMoveTo(IAbsoluteFilePath destination)
    {
        var result = TemporaryFile.TryMoveToExclusive(destination);

        if (result.Status is FileMoveStatus.Moved)
        {
            _isMoved = true;
            DurableIO.FlushDirectory(destination.ParentDirectory);
        }

        return result;
    }

    /// <summary>
    /// Deletes the temporary file, if one was created and has not been moved: a caller that gives up while it is the owner does this. That includes the
    /// file of an append that created it and then failed. A file that is left is removed by the next session start or run.
    /// </summary>
    public void DeleteTemporaryFile()
    {
        if (!_canExist || _isMoved)
            return;

        try
        {
            TemporaryFile.TryDelete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
