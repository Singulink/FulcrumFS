namespace FulcrumFS.Backup;

/// <summary>
/// The outcome of reading one of the <c>key=value</c> files of the backup: its content, or why it is refused.
/// </summary>
internal readonly struct BackupFileReadResult<T> where T : class
{
    private BackupFileReadResult(BackupFileReadStatus status, T? file, string? problem)
    {
        Status = status;
        File = file;
        Problem = problem;
    }

    /// <summary>
    /// Gets what reading the file came to.
    /// </summary>
    public BackupFileReadStatus Status { get; }

    /// <summary>
    /// Gets the content of the file, for the status <see cref="BackupFileReadStatus.Valid"/>; <see langword="null"/> otherwise.
    /// </summary>
    public T? File { get; }

    /// <summary>
    /// Gets a description of what is wrong; <see langword="null"/> for the status <see cref="BackupFileReadStatus.Valid"/>. It names the line and the key
    /// where there is one, and not the file, whose path the caller adds.
    /// </summary>
    public string? Problem { get; }

    /// <summary>
    /// Creates the result of a file that was read.
    /// </summary>
    public static BackupFileReadResult<T> Valid(T file) => new(BackupFileReadStatus.Valid, file, null);

    /// <summary>
    /// Creates the result of a file that is refused.
    /// </summary>
    public static BackupFileReadResult<T> Refused(BackupFileReadStatus status, string problem) => new(status, null, problem);
}

/// <summary>
/// What reading one of the <c>key=value</c> files of the backup came to.
/// </summary>
internal enum BackupFileReadStatus : byte
{
    /// <summary>
    /// Not a result: the default value.
    /// </summary>
    None,

    /// <summary>
    /// The file was read. <see cref="BackupFileReadResult{T}.File"/> holds its content.
    /// </summary>
    Valid,

    /// <summary>
    /// The file is empty or too large, is not valid UTF-8, has a line that cannot be read or a value that cannot be right, or lacks a key it must have.
    /// </summary>
    Malformed,

    /// <summary>
    /// The file is of a newer version of its format, or its <c>requires</c> key lists a key that this library does not know. Nothing else in it is
    /// interpreted. A newer version of FulcrumFS reads it.
    /// </summary>
    NotSupported,
}
