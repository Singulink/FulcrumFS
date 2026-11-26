using Microsoft.Win32.SafeHandles;

namespace FulcrumFS.Utilities;

/// <summary>
/// Flushes files and directories to disk so that the state a returned call relies on survives a power loss or operating system crash, not only a process
/// crash.
/// </summary>
/// <remarks>
/// <para>
/// Journalled file systems (ext4, XFS, NTFS, APFS) apply metadata operations atomically and in order but commit their journal lazily, so after a power loss
/// the file system is at an earlier consistent point in time: operations may be missing, but never a later one without the earlier ones. Flushing a file
/// forces the journal up to and including that file's metadata, so everything done before it is committed too. The repository relies on that order and
/// flushes only what a returned call depends on: the data files of an add, a promoted survivor before its rename, the in-group delete markers of a variant
/// retirement, the markers a committed deletion of a main file depends on, a staged transaction's delete journal when it is staged and again when it is
/// committed, the delete journal an ordinary transaction's commit writes (before and after its rename), and the repository info file when it is created or
/// upgraded.</para>
/// <para>
/// Deliberately not flushed: temporary work files, pre-commit cleanup hints (a hint without its delete marker is swept and the variant stays live), rebase
/// markers (recovery recomputes the survivor deterministically), the lock files, the indeterminate marker of an add (it is created before the add's data, so
/// flushing the data commits it too), and any deletion. A deletion undone by a power loss comes back only together with everything after it, including the
/// marker that drives it, so the cleaner finishes it.</para>
/// <para>
/// The flushes are those of the path library: by path (<see cref="IAbsoluteFilePath.FlushToDisk(bool)"/> and <see
/// cref="IAbsoluteDirectoryPath.FlushToDisk(bool)"/>) and through an open stream or handle (<see cref="FilePath.FlushToDisk(SafeFileHandle)"/>). This class
/// adds the length an add keeps and an observer for the tests.</para>
/// <para>
/// Every error of a file flush throws. The runtime's own flushes (<see cref="RandomAccess.FlushToDisk(SafeFileHandle)"/> and <see
/// cref="FileStream.Flush(bool)"/>) are not used: on Unix they ignore <c>EROFS</c>, <c>EINVAL</c> and <c>ENOTSUP</c> from <c>fsync</c> and return as if the
/// file was flushed, which is what ext4 reports after it has turned its volume read-only on an error, with the data that was not yet flushed lost. Only a
/// directory flush tolerates errors: those of a file system that does not support flushing directories (see <see
/// cref="FlushDirectory(IAbsoluteDirectoryPath)"/>).</para>
/// </remarks>
internal static class DurableIO
{
    /// <summary>
    /// Gets or sets a test-only observer invoked with the path (as <see cref="IAbsolutePath.PathExport"/> or <see cref="FileStream.Name"/>) of every file or
    /// directory flushed, including directory flushes that flush nothing on Windows. <see langword="null"/> in all production use.
    /// </summary>
    internal static Action<string>? Observer { get; set; }

    /// <summary>
    /// Flushes an existing file's data and metadata to disk and returns its length.
    /// </summary>
    /// <returns>The length of the file in bytes, read from the path after the flush. An add keeps it, so that the files it returns know their sizes without
    /// reading them from storage again.</returns>
    /// <remarks>
    /// The file is opened for writing only, because <c>FlushFileBuffers</c> requires write access on Windows, so this fails with a sharing violation there if
    /// another handle on the file does not share writing.
    /// </remarks>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="IOException">The file could not be opened for writing (including <see cref="UnauthorizedIOAccessException"/>) or flushed.
    /// </exception>
    public static long FlushFile(IAbsoluteFilePath file)
    {
        file.FlushToDisk();
        long length = file.Length;

        Observer?.Invoke(file.PathExport);
        return length;
    }

    /// <summary>
    /// Flushes the buffered data of a stream and then the file's data and metadata to disk.
    /// </summary>
    /// <param name="stream">The stream, which must have write access, as <c>FlushFileBuffers</c> requires on Windows.</param>
    /// <exception cref="IOException">The buffered data could not be written or the file could not be flushed.</exception>
    public static void FlushFile(FileStream stream)
    {
        stream.Flush();
        FilePath.FlushToDisk(stream.SafeFileHandle);
        Observer?.Invoke(stream.Name);
    }

    /// <summary>
    /// Flushes the data and metadata of a file to disk through a handle that is open on it for writing.
    /// </summary>
    /// <param name="handle">The handle, which must have write access, as <c>FlushFileBuffers</c> requires on Windows.</param>
    /// <param name="file">The path the handle was opened by, for the test observer.</param>
    /// <exception cref="IOException">The file could not be flushed.</exception>
    public static void FlushFile(SafeFileHandle handle, IAbsoluteFilePath file)
    {
        FilePath.FlushToDisk(handle);
        Observer?.Invoke(file.PathExport);
    }

    /// <summary>
    /// Flushes a directory's entries to disk, so that files created in, renamed into or removed from it are durable.
    /// </summary>
    /// <remarks>
    /// On Windows nothing is flushed and only the existence of the directory is checked: NTFS records directory changes in its metadata log, which flushing
    /// any file of the volume forces to disk, so the file flush each call site performs covers them. On Unix the directory is opened and passed to
    /// <c>fsync</c>.
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <exception cref="IOException">The directory could not be opened or flushed. A file system that does not support flushing directories (<c>EINVAL</c>,
    /// <c>EBADF</c> or <c>ENOTSUP</c> from <c>fsync</c>) is tolerated and the call returns normally.</exception>
    public static void FlushDirectory(IAbsoluteDirectoryPath directory)
    {
        directory.FlushToDisk();
        Observer?.Invoke(directory.PathExport);
    }

    /// <summary>
    /// Flushes a newly created file and the directory containing it, for markers whose existence must be durable.
    /// </summary>
    public static void FlushNewFile(IAbsoluteFilePath file)
    {
        // Not through FlushFile(file), which also reads the length.
        file.FlushToDisk();
        Observer?.Invoke(file.PathExport);

        FlushDirectory(file.ParentDirectory);
    }
}
