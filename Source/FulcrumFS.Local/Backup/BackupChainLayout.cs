namespace FulcrumFS.Backup;

/// <summary>
/// The layout of a chain on a target (the plan's 10.2): the keys of what it holds, which are relative paths with <c>/</c> as the separator and the same on every
/// kind of target.
/// </summary>
/// <remarks>
/// <code>
/// {repository-id}/{chain-id}/             the chain, in the root of the target
///   fulcrumfs.info                        marks a backup chain
///   chain.info                            identity and state (BackupChainInfoFile)
///   files/{shard}/{shard}/{file-id}/      the groups, with the layout of a repository
///   indeterminate/{file-id}               empty markers: the file was backed up unresolved
///   backups/{run}.manifest                a manifest (ManifestFormat)
///   backups/{run}.tmp                     the plan of an apply that is under way (ManifestFormat)
///   temp/                                 what is being written
/// </code>
/// <para>
/// The methods other than <see cref="GetChainKey"/> give keys relative to the chain. A directory is named without a separator at its end.</para>
/// </remarks>
internal static class BackupChainLayout
{
    /// <summary>
    /// The key of the file that marks a directory as a chain, which has the name and the format of a repository's info file.
    /// </summary>
    public const string InfoFileKey = FileRepoPaths.InfoFileName;

    /// <summary>
    /// The key of the file that holds the identity and the state of the chain (see <see cref="BackupChainInfoFile"/>).
    /// </summary>
    public const string ChainInfoFileKey = "chain.info";

    /// <summary>
    /// The key of the directory of the groups.
    /// </summary>
    public const string FilesDirectoryKey = FileRepoPaths.FilesDirectoryName;

    /// <summary>
    /// The key of the directory of the markers of indeterminate files.
    /// </summary>
    public const string IndeterminateDirectoryKey = "indeterminate";

    /// <summary>
    /// The key of the directory of the manifests and the plan.
    /// </summary>
    public const string BackupsDirectoryKey = "backups";

    /// <summary>
    /// The key of the directory of what is being written.
    /// </summary>
    public const string TempDirectoryKey = FileRepoPaths.TempDirectoryName;

    /// <summary>
    /// Gets the key of a chain in the root of its target.
    /// </summary>
    public static string GetChainKey(Guid repositoryId, Guid chainId) => $"{repositoryId:D}/{chainId:D}";

    /// <summary>
    /// Parses the name of the directory of a repository or a chain on a target, which is its ID as <see cref="GetChainKey"/> writes it.
    /// </summary>
    public static bool TryParseDirectoryName(ReadOnlySpan<char> name, out Guid id) => BackupText.TryParseId(name, out id);

    /// <summary>
    /// Gets the key of the directory of a file's group.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    public static string GetGroupKey(Guid fileGuid)
    {
        Span<char> path = stackalloc char[RepoLayout.GroupPathLength];
        RepoLayout.FormatGroupPath(fileGuid, path);

        return $"{FilesDirectoryKey}/{path}";
    }

    /// <summary>
    /// Gets the key of the marker that says a file was backed up unresolved. Its name is the file ID.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    public static string GetIndeterminateKey(Guid fileGuid) => $"{IndeterminateDirectoryKey}/{fileGuid:D}";

    /// <summary>
    /// Gets the key of the manifest whose last run is the specified one.
    /// </summary>
    public static string GetManifestKey(long run) => $"{BackupsDirectoryKey}/{new BackupRunFileName(BackupRunFileKind.Manifest, run)}";

    /// <summary>
    /// Gets the key of the plan of the apply of a run.
    /// </summary>
    public static string GetPlanKey(long run) => $"{BackupsDirectoryKey}/{new BackupRunFileName(BackupRunFileKind.ManifestPlan, run)}";
}
