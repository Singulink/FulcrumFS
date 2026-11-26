namespace FulcrumFS;

/// <summary>
/// What reading an info file came to (see <see cref="InfoFile.Read(IAbsoluteDirectoryPath)"/>).
/// </summary>
internal enum InfoFileReadStatus
{
    /// <summary>
    /// The file is an info file of format version 1, 2 or 3 and every key this library knows has a valid value. <see cref="InfoFileReadResult.File"/>
    /// holds its content.
    /// </summary>
    Valid,

    /// <summary>
    /// The file is not a FulcrumFS info file: it is empty, larger than any info file, or has no <c>version</c> key.
    /// </summary>
    NotAnInfoFile,

    /// <summary>
    /// The file has a <c>version</c> key, so it is meant to be an info file, but a line in it cannot be read, a known key has a value that cannot be right,
    /// or the file is not valid UTF-8. <see cref="InfoFileReadResult.Problem"/> says what, with the line number and the text of the line where there is one.
    /// </summary>
    Malformed,

    /// <summary>
    /// The file is a well-formed info file of a format version newer than this library supports. <see cref="InfoFileReadResult.Versions"/> holds its
    /// versions, so that the caller can tell whether the repository can still be read or cleaned; nothing else in it is interpreted.
    /// </summary>
    NewerFormat,
}

/// <summary>
/// The outcome of reading an info file: a status, the versions where they could be read, the content where it is valid, and a description of what is
/// wrong where it is not.
/// </summary>
internal readonly struct InfoFileReadResult
{
    private InfoFileReadResult(InfoFileReadStatus status, InfoFileVersions versions, InfoFile? file, string? problem)
    {
        Status = status;
        Versions = versions;
        File = file;
        Problem = problem;
    }

    /// <summary>
    /// Gets what reading the file came to.
    /// </summary>
    public InfoFileReadStatus Status { get; }

    /// <summary>
    /// Gets the versions of the repository, for the statuses <see cref="InfoFileReadStatus.Valid"/> and <see cref="InfoFileReadStatus.NewerFormat"/>;
    /// <see langword="default"/> otherwise.
    /// </summary>
    public InfoFileVersions Versions { get; }

    /// <summary>
    /// Gets the content of the file, for the status <see cref="InfoFileReadStatus.Valid"/>; <see langword="null"/> otherwise.
    /// </summary>
    public InfoFile? File { get; }

    /// <summary>
    /// Gets a description of what is wrong, for the statuses <see cref="InfoFileReadStatus.NotAnInfoFile"/> and <see cref="InfoFileReadStatus.Malformed"/>;
    /// <see langword="null"/> otherwise. It names the line and the key where there is one, and not the file, whose path the caller adds.
    /// </summary>
    public string? Problem { get; }

    internal static InfoFileReadResult Valid(InfoFile file) => new(InfoFileReadStatus.Valid, file.Versions, file, null);

    internal static InfoFileReadResult NewerFormat(InfoFileVersions versions) => new(InfoFileReadStatus.NewerFormat, versions, null, null);

    internal static InfoFileReadResult NotAnInfoFile(string problem) => new(InfoFileReadStatus.NotAnInfoFile, default, null, problem);

    internal static InfoFileReadResult Malformed(string problem) => new(InfoFileReadStatus.Malformed, default, null, problem);
}
