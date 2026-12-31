using System.Runtime.InteropServices;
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
/// flushes only what a returned call depends on: the data files of an add, the in-group delete markers of a variant retirement, the files of the
/// repository's journal, the session file, the backup policy, a change set and the file that names the last one, and the repository info file when it is
/// created, upgraded or given a policy, with the directories that these are created or renamed in.</para>
/// <para>
/// Deliberately not flushed: temporary work files, the lock file, the touch that a variant operation writes, the delete marker that a housekeeping
/// run writes into a group it could not move out, the time of the last run, and any deletion. A deletion undone by a power loss comes back only
/// together with everything after it, including the record or the marker that drives it, so the deletion is made again.</para>
/// <para>
/// A backup target in a directory flushes more than a repository does, its deletions included, because its contract promises it (see
/// <see cref="FileSystemBackupWriter"/>).</para>
/// <para>
/// The flushes are those of the path library: by path (<see cref="IAbsoluteFilePath.FlushToDisk(bool)"/> and <see
/// cref="IAbsoluteDirectoryPath.FlushToDisk(bool)"/>) and through an open stream or handle (<see cref="FilePath.FlushToDisk(SafeFileHandle)"/>). This class
/// adds the length an add keeps and an observer for the tests.</para>
/// <para>
/// <b>The directories on Windows.</b> The flush of a directory (see <see cref="FlushDirectory"/>) is needed wherever a rename or a creation comes last, with no
/// flush of a file after it: for the variants of an add to a file that is there, the backup policy, the repository info file, the cursor of a target and
/// every other file that is written beside its place and then renamed, the lost and the waiting files of the journal, a change set that is sealed, and what a
/// backup target places and deletes. All of these flush their directories. The add of a file is the one caller that does not (<see cref="RepoFileAdd"/>): it
/// flushes each data file at its destination, after it has moved all files of the group in, and NTFS writes its log in order, so the entries of the
/// directories go to the disk with that. It is what a repository does most, and would otherwise flush four directories or more each time.</para>
/// <para>
/// Every error of a file flush throws. The runtime's own flushes (<see cref="RandomAccess.FlushToDisk(SafeFileHandle)"/> and <see
/// cref="FileStream.Flush(bool)"/>) are not used: on Unix they ignore <c>EROFS</c>, <c>EINVAL</c> and <c>ENOTSUP</c> from <c>fsync</c> and return as if the
/// file was flushed, which is what ext4 reports after it has turned its volume read-only on an error, with the data that was not yet flushed lost. Only a
/// directory flush tolerates errors: those of a file system that does not support flushing directories (see <see
/// cref="FlushDirectory"/>).</para>
/// </remarks>
internal static class DurableIO
{
    /// <summary>
    /// Gets or sets a test-only observer invoked with the path (as <see cref="IAbsolutePath.PathExport"/> or <see cref="FileStream.Name"/>) of every file or
    /// directory flushed, including directory flushes that flush nothing where they are not supported. <see langword="null"/> in all production use.
    /// </summary>
    internal static Action<string>? Observer { get; set; }

    /// <summary>
    /// Gets or sets a test-only observer invoked with the path of every directory that Windows was asked to flush and did, which <see cref="Observer"/> does not
    /// tell. <see langword="null"/> in all production use.
    /// </summary>
    internal static Action<string>? WindowsDirectoryObserver { get; set; }

    // What an open or a flush of a directory on Windows fails with.
    private const int WindowsFileNotFound = 2;
    private const int WindowsPathNotFound = 3;
    private const int WindowsAccessDenied = 5;
    private const int WindowsSharingViolation = 32;
    private const int WindowsInvalidFunction = 1;
    private const int WindowsInvalidHandle = 6;
    private const int WindowsNotSupported = 50;
    private const int WindowsInvalidParameter = 87;

    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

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
    /// <param name="directory">The directory.</param>
    /// <param name="isCoveredByFileFlush">Whether the caller has flushed a file after the last change of the directory. On Windows this then only makes sure
    /// that the directory exists (see the remarks of the type). Elsewhere it makes no difference.</param>
    /// <remarks>
    /// <para>
    /// On Unix the directory is opened and passed to <c>fsync</c>.</para>
    /// <para>
    /// On Windows it is opened for writing and passed to <c>FlushFileBuffers</c>, which flushes the metadata of a directory and then the disk ([MS-FSA], server
    /// requests flushing cached data). By that document only NTFS does so, and other file systems return success and do nothing. A directory that cannot be
    /// opened for writing or flushed, because access to it is denied, somebody has it open without sharing it, or its file system does not support that, is
    /// left at that: its changes are durable once a file is flushed after them.</para>
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <exception cref="IOException">The directory could not be opened or flushed. A file system that does not support flushing directories (<c>EINVAL</c>,
    /// <c>EBADF</c> or <c>ENOTSUP</c> from <c>fsync</c>) is tolerated and the call returns normally.</exception>
    public static void FlushDirectory(IAbsoluteDirectoryPath directory, bool isCoveredByFileFlush = false)
    {
        directory.FlushToDisk();

        // The path library only checks there that the directory exists.
        if (OperatingSystem.IsWindows() && !isCoveredByFileFlush)
            TryFlushWindowsDirectory(directory);

        Observer?.Invoke(directory.PathExport);
    }

    /// <summary>
    /// Flushes a directory on Windows, and returns <see langword="false"/> if that cannot be done for this directory (see <see cref="FlushDirectory"/>).
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <exception cref="IOException">The flush failed.</exception>
    internal static bool TryFlushWindowsDirectory(IAbsoluteDirectoryPath directory)
    {
        using var handle = CreateFile(
            directory.PathExport, GenericWrite, FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, BackupSemantics, 0);

        if (!handle.IsInvalid && FlushFileBuffers(handle))
        {
            WindowsDirectoryObserver?.Invoke(directory.PathExport);
            return true;
        }

        int error = Marshal.GetLastPInvokeError();
        string message = $"The directory '{directory.PathDisplay}' could not be flushed: error {error} ({Marshal.GetPInvokeErrorMessage(error)}).";

        return error switch
        {
            WindowsAccessDenied or WindowsSharingViolation or WindowsInvalidFunction or WindowsInvalidHandle or WindowsNotSupported or WindowsInvalidParameter =>
                false,
            WindowsFileNotFound or WindowsPathNotFound => throw new DirectoryNotFoundException(message),
            _ => throw new IOException(message, unchecked((int)0x80070000) | error),
        };
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path, uint access, FileShare share, nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);
}
