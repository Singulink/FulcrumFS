namespace FulcrumFS.Backup;

/// <summary>
/// The backup directory of a repository, <c>backup/</c>, which is there only with a backup policy: where its files are and how they are named.
/// </summary>
/// <remarks>
/// <code>
/// backup/policy                                   the policy (BackupPolicyFile)
/// backup/seq                                      the last change set (BackupSequenceFile)
/// backup/changes/{run}.changes                    a change set (ChangeSetFormat)
/// backup/changes/{run}.{16 hex digits}.tmp        a change set that is being written
/// backup/targets/{target-id}                      the cursor of a target (BackupCursorFile)
/// backup/targets/{target-id}.base                 the base of a target that is under way (BackupBaseFile)
/// </code>
/// <para>
/// A file that is replaced (the policy, the last change set, a cursor) is written as <c>{name}.tmp</c> beside it first, as the info file is, and so is a base
/// file. A target ID has no dot, so none of these names can be that of a target.</para>
/// <para>
/// This type only gives paths. It reads and writes nothing.</para>
/// </remarks>
internal sealed class BackupDirectory
{
    /// <summary>
    /// The name of the backup directory in the base directory of a repository.
    /// </summary>
    public const string DirectoryName = "backup";

    /// <summary>
    /// The name of the directory of the cursors and the base files of the targets in the backup directory.
    /// </summary>
    public const string TargetsDirectoryName = "targets";

    private const string PolicyFileName = "policy";
    private const string SequenceFileName = "seq";
    private const string ChangesDirectoryName = "changes";
    private const string BaseExtension = ".base";
    private const string TemporaryExtension = ".tmp";

    // The run, a dot, the random digits and the extension.
    private const int TemporaryChangeSetNameLength = BackupText.RunLength + 1 + JournalTransactionId.Length + 4;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupDirectory"/> class for the repository with the specified base directory.
    /// </summary>
    public BackupDirectory(IAbsoluteDirectoryPath baseDirectory)
    {
        Directory = baseDirectory.CombineDirectory(DirectoryName, PathOptions.None);
        PolicyFile = Directory.CombineFile(PolicyFileName, PathOptions.None);
        SequenceFile = Directory.CombineFile(SequenceFileName, PathOptions.None);
        ChangesDirectory = Directory.CombineDirectory(ChangesDirectoryName, PathOptions.None);
        TargetsDirectory = Directory.CombineDirectory(TargetsDirectoryName, PathOptions.None);
    }

    /// <summary>
    /// Gets the backup directory.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Gets the path of the policy.
    /// </summary>
    public IAbsoluteFilePath PolicyFile { get; }

    /// <summary>
    /// Gets the path of the file that names the last change set.
    /// </summary>
    public IAbsoluteFilePath SequenceFile { get; }

    /// <summary>
    /// Gets the directory of the change sets.
    /// </summary>
    public IAbsoluteDirectoryPath ChangesDirectory { get; }

    /// <summary>
    /// Gets the directory of the cursors and the base files of the targets.
    /// </summary>
    public IAbsoluteDirectoryPath TargetsDirectory { get; }

    /// <summary>
    /// Parses the name of a file in the directory of the targets strictly: the cursor of a target, or its base file.
    /// </summary>
    /// <param name="fileName">The name.</param>
    /// <param name="targetId">The ID of the target.</param>
    /// <param name="isBase"><see langword="true"/> for the base file, <see langword="false"/> for the cursor.</param>
    public static bool TryParseTargetFileName(ReadOnlySpan<char> fileName, [NotNullWhen(true)] out string? targetId, out bool isBase)
    {
        targetId = null;
        isBase = fileName.EndsWith(BaseExtension);

        var id = isBase ? fileName[..^BaseExtension.Length] : fileName;

        if (!BackupTargetId.IsValidAndNormalized(id))
            return false;

        targetId = id.ToString();
        return true;
    }

    /// <summary>
    /// Returns the name of the file that a temporary file is written for (see <see cref="GetTemporaryFile"/>), or the name itself if it is not that of a
    /// temporary file.
    /// </summary>
    public static ReadOnlySpan<char> TrimTemporaryExtension(ReadOnlySpan<char> fileName)
    {
        return fileName.EndsWith(TemporaryExtension) ? fileName[..^TemporaryExtension.Length] : fileName;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the name is exactly one that <see cref="GetNewTemporaryChangeSetFile"/> gives.
    /// </summary>
    public static bool IsTemporaryChangeSetName(ReadOnlySpan<char> fileName)
    {
        return fileName.Length is TemporaryChangeSetNameLength && BackupText.TryParseRun(fileName[..BackupText.RunLength], out _) &&
            fileName[BackupText.RunLength] is '.' &&
            JournalTransactionId.TryParse(fileName.Slice(BackupText.RunLength + 1, JournalTransactionId.Length), out _) &&
            fileName.EndsWith(TemporaryExtension);
    }

    /// <summary>
    /// Gets the path of the temporary file through which a file of the backup is replaced: <c>{name}.tmp</c> beside it. The caller is the only writer.
    /// </summary>
    public static IAbsoluteFilePath GetTemporaryFile(IAbsoluteFilePath file)
    {
        return file.ParentDirectory.CombineFile(file.Name + TemporaryExtension, PathOptions.None);
    }

    /// <summary>
    /// Gets the path of the change set of a run.
    /// </summary>
    public IAbsoluteFilePath GetChangeSetFile(long run)
    {
        return ChangesDirectory.CombineFile(new BackupRunFileName(BackupRunFileKind.ChangeSet, run).ToString(), PathOptions.None);
    }

    /// <summary>
    /// Gets the path under which the change set of a run is written, <c>{run}.{16 hex digits}.tmp</c>, with random digits that were never used before, so that
    /// an instance that has lost the lock never writes into the file of another.
    /// </summary>
    public IAbsoluteFilePath GetNewTemporaryChangeSetFile(long run)
    {
        BackupText.ThrowIfNotRun(run);
        return ChangesDirectory.CombineFile($"{BackupKeyValues.ToRunText(run)}.{JournalTransactionId.Create()}{TemporaryExtension}", PathOptions.None);
    }

    /// <summary>
    /// Gets the path of the cursor of a target.
    /// </summary>
    /// <param name="targetId">The normalized ID of the target (see <see cref="BackupPolicyTarget.Id"/>).</param>
    public IAbsoluteFilePath GetCursorFile(string targetId)
    {
        ThrowIfNotNormalized(targetId);
        return TargetsDirectory.CombineFile(targetId, PathOptions.None);
    }

    /// <summary>
    /// Gets the path of the base file of a target.
    /// </summary>
    /// <param name="targetId">The normalized ID of the target (see <see cref="BackupPolicyTarget.Id"/>).</param>
    public IAbsoluteFilePath GetBaseFile(string targetId)
    {
        ThrowIfNotNormalized(targetId);
        return TargetsDirectory.CombineFile(targetId + BaseExtension, PathOptions.None);
    }

    // The ID becomes a part of a path, so nothing else is let through.
    private static void ThrowIfNotNormalized(string targetId)
    {
        if (!BackupTargetId.IsValidAndNormalized(targetId))
            throw new ArgumentException("The value is not the normalized ID of a backup target.", nameof(targetId));
    }
}
