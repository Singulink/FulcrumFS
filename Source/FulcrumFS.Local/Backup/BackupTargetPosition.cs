namespace FulcrumFS.Backup;

/// <summary>
/// How far one target is, as the repository has it on disk: its cursor, and the base that is under way.
/// </summary>
internal sealed record BackupTargetPosition
{
    /// <summary>
    /// The position of a target that has no chain yet.
    /// </summary>
    public static readonly BackupTargetPosition None = new();

    /// <summary>
    /// Gets the cursor, or <see langword="null"/> if the target has none: its base has not completed.
    /// </summary>
    public BackupCursorFile? Cursor { get; init; }

    /// <summary>
    /// Gets the base that is under way, or <see langword="null"/> if none is. One beside a cursor is left to be removed.
    /// </summary>
    public BackupBaseFile? Base { get; init; }

    /// <summary>
    /// Gets why the files could not be read, or <see langword="null"/>. The other values mean nothing then: such a target is not one without a chain, and gets
    /// no new base.
    /// </summary>
    public Exception? Problem { get; init; }

    /// <summary>
    /// Gets a value indicating whether the target has no chain: no cursor and no base file.
    /// </summary>
    public bool HasNoChain => Problem is null && Cursor is null && Base is null;

    /// <summary>
    /// Reads the position of a target. It never throws for the files (see <see cref="Problem"/>). A file that records another content kind than the policy
    /// gives the target is a leftover of the target that had the ID before, and says nothing about this one.
    /// </summary>
    public static BackupTargetPosition Read(BackupDirectory directory, BackupPolicyTarget target)
    {
        try
        {
            var cursor = ReadFile(directory.GetCursorFile(target.Id), BackupCursorFile.Parse);
            var begun = ReadFile(directory.GetBaseFile(target.Id), BackupBaseFile.Parse);

            return new()
            {
                Cursor = cursor?.Content == target.Content ? cursor : null,
                Base = begun?.Content == target.Content ? begun : null,
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
            return new() { Problem = ex };
        }
    }

    private static T? ReadFile<T>(IAbsoluteFilePath file, ParseContent<T> parse) where T : class
    {
        byte[] content;

        try
        {
            content = BackupKeyFile.Read(file);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        var result = parse(content);

        if (result.File is { } value)
            return value;

        string message = $"The state of a backup target cannot be read from '{file.PathDisplay}': {result.Problem}";
        throw result.Status is BackupFileReadStatus.NotSupported ? new NotSupportedException(message) : new InvalidDataException(message);
    }

    private delegate BackupFileReadResult<T> ParseContent<T>(ReadOnlySpan<byte> content) where T : class;
}
