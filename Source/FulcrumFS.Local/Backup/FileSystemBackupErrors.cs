namespace FulcrumFS.Backup;

/// <summary>
/// Says what a failure of the file system means to a caller of a file-system target: the kind of the <see cref="BackupTargetException"/> that it becomes.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A full disk or quota is <see cref="BackupTargetErrorKind.OutOfSpace"/>.</item>
/// <item>Access that is denied is <see cref="BackupTargetErrorKind.AccessDenied"/>.</item>
/// <item>A name or a path that is too long for the file system is <see cref="BackupTargetErrorKind.Unsupported"/>.</item>
/// <item>Everything else is <see cref="BackupTargetErrorKind.Unreachable"/>: a volume that has gone, one that has become read-only or has errors, and a file
/// that somebody held open for longer than the access wait.</item>
/// </list>
/// <para>
/// That is so for a failure before the call has changed anything that can be seen. Of a call that has, it is not known what it did, and its failure is
/// <see cref="BackupTargetErrorKind.Unreachable"/> whatever it was (see <see cref="CreateAfterChange"/>).</para>
/// </remarks>
internal static class FileSystemBackupErrors
{
    // The codes of Windows, as the HResult of an exception has them.
    private const int WindowsSharingViolation = unchecked((int)0x80070020);
    private const int WindowsLockViolation = unchecked((int)0x80070021);
    private const int WindowsHandleDiskFull = unchecked((int)0x80070027);
    private const int WindowsDiskFull = unchecked((int)0x80070070);
    private const int WindowsInvalidName = unchecked((int)0x8007007B);
    private const int WindowsNotEnoughQuota = unchecked((int)0x8007050F);

    // On Unix the HResult is the error number.
    private const int NoSpace = 28;
    private const int LinuxWouldBlock = 11;
    private const int LinuxQuotaExceeded = 122;
    private const int MacWouldBlock = 35;
    private const int MacQuotaExceeded = 69;

    /// <summary>
    /// Returns <see langword="true"/> if the exception is one that a call to the file system fails with, and not an error of the code.
    /// </summary>
    public static bool IsFileSystemError(Exception exception) => exception is IOException or UnauthorizedAccessException;

    /// <summary>
    /// Returns <see langword="true"/> if the disk or the quota is full.
    /// </summary>
    public static bool IsOutOfSpace(Exception exception)
    {
        if (exception is not IOException)
            return false;

        if (OperatingSystem.IsWindows())
            return exception.HResult is WindowsDiskFull or WindowsHandleDiskFull or WindowsNotEnoughQuota;

        return exception.HResult == NoSpace || exception.HResult == (OperatingSystem.IsMacOS() ? MacQuotaExceeded : LinuxQuotaExceeded);
    }

    /// <summary>
    /// Returns <see langword="true"/> if a file could not be opened because somebody holds it open, or, on Windows, because it was deleted while somebody did.
    /// </summary>
    public static bool IsInUse(Exception exception)
    {
        if (exception is not IOException)
            return false;

        if (OperatingSystem.IsWindows())
            return exception.HResult is WindowsSharingViolation or WindowsLockViolation;

        return exception.HResult == (OperatingSystem.IsMacOS() ? MacWouldBlock : LinuxWouldBlock);
    }

    /// <summary>
    /// Creates the exception for a failure of the file system.
    /// </summary>
    /// <param name="message">What could not be done.</param>
    /// <param name="exception">The failure.</param>
    public static BackupTargetException Create(string message, Exception exception)
    {
        var kind = exception switch
        {
            UnauthorizedAccessException or UnauthorizedIOAccessException => BackupTargetErrorKind.AccessDenied,
            PathTooLongException => BackupTargetErrorKind.Unsupported,

            // A name in a path that is longer than the file system has room for. No name that is given to it is invalid in another way.
            IOException when OperatingSystem.IsWindows() && exception.HResult is WindowsInvalidName => BackupTargetErrorKind.Unsupported,
            _ when IsOutOfSpace(exception) => BackupTargetErrorKind.OutOfSpace,
            _ => BackupTargetErrorKind.Unreachable,
        };

        return new BackupTargetException(kind, $"{message} {exception.Message}", exception);
    }

    /// <summary>
    /// Creates the exception for a failure that came after the call had changed something that can be seen by now: whatever it was, it is
    /// <see cref="BackupTargetErrorKind.Unreachable"/>, since every other kind says that nothing was done.
    /// </summary>
    /// <param name="message">What could not be done.</param>
    /// <param name="exception">The failure.</param>
    public static BackupTargetException CreateAfterChange(string message, Exception exception)
    {
        return new BackupTargetException(BackupTargetErrorKind.Unreachable, $"{message} {exception.Message}", exception);
    }

    /// <summary>
    /// Throws if the directory of a target is not there, so that a volume that is away never looks like a target that holds nothing.
    /// </summary>
    /// <exception cref="BackupTargetException">The directory does not exist, is a file or cannot be looked at.</exception>
    public static void ThrowIfTargetIsMissing(IAbsoluteDirectoryPath directory)
    {
        EntryState state;

        try
        {
            state = directory.State;
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Create($"The directory '{directory.PathDisplay}' of the backup target could not be looked at.", ex);
        }

        if (state is EntryState.Exists)
            return;

        string problem = state is EntryState.WrongType ? "is a file" : "does not exist. It is never created, since the volume may just not be there";
        throw new BackupTargetException(BackupTargetErrorKind.Unreachable, $"The directory '{directory.PathDisplay}' of the backup target {problem}.");
    }
}
