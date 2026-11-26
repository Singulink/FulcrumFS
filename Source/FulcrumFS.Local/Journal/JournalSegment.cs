using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Journal;

/// <summary>
/// A segment of the journal that this instance created and writes: the file <c>journal/{n}.log</c> and the one handle through which it is
/// appended to and flushed.
/// </summary>
/// <remarks>
/// <para>
/// A segment is text: the header line, then the lines of many transactions in the order they were appended. This type knows the header and the length
/// of the file and nothing of what a line says.</para>
/// <para>
/// A segment is written through one handle, by the instance that created it, for as long as that instance's session lasts. The handle shares reads
/// and deletion, so that another instance, or a later session of the same process, can read the segment and remove it.</para>
/// <para>
/// A segment is not thread-safe by itself. The <see cref="JournalSession"/> that it is given to appends to it under the journal lock and flushes it
/// from one shared flush at a time.</para>
/// </remarks>
internal sealed class JournalSegment : IDisposable
{
    /// <summary>
    /// The largest number a segment can have: ten decimal digits.
    /// </summary>
    public const long MaxNumber = 9_999_999_999;

    /// <summary>
    /// The number of characters of the name of a segment: the ten digits of its number and its extension.
    /// </summary>
    public const int FileNameLength = NumberLength + 4;

    private const int NumberLength = 10;
    private const string Extension = ".log";

    private JournalSegment(long number, IAbsoluteFilePath file, SafeFileHandle handle)
    {
        Number = number;
        File = file;
        Handle = handle;
        Length = Header.Length;
        FlushedLength = Header.Length;
    }

    /// <summary>
    /// Gets the first line of every segment and every carry, with its line feed.
    /// </summary>
    public static ReadOnlySpan<byte> Header => "FULCRUMFS JOURNAL 1\n"u8;

    /// <summary>
    /// Gets the number of the segment.
    /// </summary>
    public long Number { get; }

    /// <summary>
    /// Gets the path of the segment.
    /// </summary>
    public IAbsoluteFilePath File { get; }

    /// <summary>
    /// Gets or sets the length of the segment as its writer keeps it: the header and every append that succeeded. It is where the next append goes.
    /// Read and changed under the journal lock.
    /// </summary>
    public long Length { get; internal set; }

    // The handle that the segment is appended to and flushed through. Closed by the shared flush that follows the cut that closed the segment, or
    // when the session ends.
    internal SafeFileHandle Handle { get; }

    // The length that a flush which returned has covered. Read and changed by the one shared flush that is under way only.
    internal long FlushedLength { get; set; }

    /// <summary>
    /// Gets the path of the segment with the specified number in a journal directory.
    /// </summary>
    public static IAbsoluteFilePath GetFile(IAbsoluteDirectoryPath journalDirectory, long number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, MaxNumber);

        Span<char> name = stackalloc char[FileNameLength];

        number.TryFormat(name, out _, "D10", CultureInfo.InvariantCulture);
        Extension.CopyTo(name[NumberLength..]);

        return journalDirectory.CombineFile(name, PathOptions.None);
    }

    /// <summary>
    /// Creates the segment with the specified number: creates the file with a create that fails if the name exists, writes the header, flushes the
    /// file and, which is what makes the creation durable on Unix, the journal directory.
    /// </summary>
    /// <param name="journalDirectory">The journal directory, which must exist.</param>
    /// <param name="number">The number of the segment: the number above the highest of the segments and carries in the caller's listing.</param>
    /// <remarks>
    /// <para>
    /// <b>This changes the repository by path, and the ownership check that covers it is the caller's.</b> A segment is created in two places only. A
    /// session start creates one after the check that precedes the move of its carry (the plan's 5.5, step 5), and a run's cut creates one after the
    /// check that precedes the step (7.1). No check is made here. The create also arbitrates by itself: it fails if the name exists, so of two
    /// instances that take the same number one fails, and it fails its take or its run and lists again.</para>
    /// <para>
    /// A creation that fails after the file was created leaves the file: nothing is deleted or tried again. Such a segment holds its header, a part
    /// of it or nothing, and is read like any other closed segment, as one that holds no line. Its number is not used again, because the next listing
    /// holds it.</para>
    /// </remarks>
    /// <exception cref="IOException">The name is taken, or the segment could not be created, written or flushed. The caller's take or run fails.
    /// </exception>
    public static JournalSegment Create(IAbsoluteDirectoryPath journalDirectory, long number)
    {
        var file = GetFile(journalDirectory, number);
        var handle = file.OpenHandle(FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);

        try
        {
            RandomAccess.Write(handle, Header, 0);

            DurableIO.FlushFile(handle, file);
            DurableIO.FlushDirectory(journalDirectory);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        return new JournalSegment(number, file, handle);
    }

    /// <summary>
    /// Closes the handle. The file stays.
    /// </summary>
    public void Dispose() => Handle.Dispose();

    /// <inheritdoc/>
    public override string ToString() => File.Name;
}
