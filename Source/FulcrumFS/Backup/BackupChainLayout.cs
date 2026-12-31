using System.Buffers;
using System.Text;

namespace FulcrumFS.Backup;

/// <summary>
/// The layout of a chain on a target (the plan's 10.2): the keys of what it holds, which are relative paths with <c>/</c> as the separator and the same on
/// every kind of target. It is here and not in <c>FulcrumFS.Local</c> because every kind of target needs some of it, and those of other packages reference only
/// this one.
/// </summary>
/// <remarks>
/// <code>
/// {repository-id}/{chain-id}/             the chain, in the root of the target
///   chain.info                            identity and state (BackupChainInfoFile)
///   files/{shard}/{shard}/{file-id}/      the groups, with the layout of a repository
///   indeterminate/{file-id}               empty markers: the file was backed up unresolved
///   backups/{run}.manifest                a manifest (ManifestFormat)
///   backups/{run}.plan                    the plan of an apply that is under way (ManifestFormat)
///                                         on a file-system target only:
///   fulcrumfs.info                        marks a backup chain
///   fulcrumfs.lock                        the lease
///   temp/                                 what is being written
/// </code>
/// <para>
/// <b>The first five are the keys of a chain,</b> which <see cref="IsKey"/> recognizes. The rest is the machinery of one kind of target, which the contract of
/// a target never shows (see <see cref="BackupChainReader"/>).</para>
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
    /// The key of the file that holds the identity and the state of the chain (<c>BackupChainInfoFile</c>).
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
    /// The number of characters of the path of a group (see <see cref="FormatGroupPath"/>): <c>xx/yy/</c> and a GUID with hyphens.
    /// </summary>
    public const int GroupPathLength = 6 + BackupText.IdLength;

    private const string FilesPrefix = FilesDirectoryKey + "/";
    private const string IndeterminatePrefix = IndeterminateDirectoryKey + "/";
    private const string BackupsPrefix = BackupsDirectoryKey + "/";

    /// <summary>
    /// Returns <see langword="true"/> if the text is a key that a chain can have: exactly a form that the remarks of the type list, with the shard that belongs
    /// to the file ID and one name after a group.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Whatever else a target is given, it refuses before the text becomes a part of a path: one with <c>..</c> in it or an absolute path would reach out of
    /// the chain.</para>
    /// <para>
    /// The name of an entry of a group is not looked at beyond that it is one name on every platform, is well-formed text and is its own lower case, as every
    /// name that a repository gives is. So no two keys differ only by case, which a file system that ignores case could not keep apart, and every key has a
    /// UTF-8 form (see <see cref="BackupKeyOrder"/>).</para>
    /// </remarks>
    public static bool IsKey(ReadOnlySpan<char> key)
    {
        if (IsCommitKey(key))
            return true;

        if (key.StartsWith(IndeterminatePrefix))
            return BackupText.TryParseFileId(key[IndeterminatePrefix.Length..], out _);

        if (!key.StartsWith(FilesPrefix) || key.Length <= FilesPrefix.Length + GroupPathLength + 1)
            return false;

        var path = key.Slice(FilesPrefix.Length, GroupPathLength);
        var name = key[(FilesPrefix.Length + GroupPathLength)..];

        if (name[0] is not '/' || !BackupText.TryParseFileId(path[^BackupText.IdLength..], out var fileGuid))
            return false;

        Span<char> expectedPath = stackalloc char[GroupPathLength];
        FormatGroupPath(fileGuid, expectedPath);

        return path.SequenceEqual(expectedPath) && PathFormat.Universal.IsValidEntryName(name[1..], PathOptions.None) && IsWellFormedLowerCase(name[1..]);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the text is the key of an object that is only ever put by a commit (see <see cref="BackupChainWriter.CommitAsync"/>):
    /// <c>chain.info</c>, a manifest or a plan.
    /// </summary>
    public static bool IsCommitKey(ReadOnlySpan<char> key)
    {
        return key.SequenceEqual(ChainInfoFileKey) ||
            (key.StartsWith(BackupsPrefix) && BackupRunFileName.TryParse(key[BackupsPrefix.Length..], out var name) &&
                name.Kind is BackupRunFileKind.Manifest or BackupRunFileKind.ManifestPlan);
    }

    /// <summary>
    /// Gets the key of a chain in the root of its target.
    /// </summary>
    public static string GetChainKey(Guid repositoryId, Guid chainId) => $"{repositoryId:D}/{chainId:D}";

    /// <summary>
    /// Parses the name of the directory of a repository or a chain on a target, which is its ID as <see cref="GetChainKey"/> writes it.
    /// </summary>
    public static bool TryParseDirectoryName(ReadOnlySpan<char> name, out Guid id) => BackupText.TryParseId(name, out id);

    /// <summary>
    /// Writes the path of a group relative to the directory that holds the groups, <c>{shard}/{shard}/{file-id}</c>, which has <see cref="GroupPathLength"/>
    /// characters: the same path as <see cref="FileId.RelativeDirectory"/> gives, without a <see cref="FileId"/> and its strings. A repository and a chain have
    /// the same.
    /// </summary>
    public static void FormatGroupPath(Guid fileGuid, Span<char> destination)
    {
        var id = destination[6..];
        fileGuid.TryFormat(id, out _, "D");

        destination[0] = id[9];
        destination[1] = id[10];
        destination[2] = '/';
        destination[3] = id[11];
        destination[4] = id[12];
        destination[5] = '/';
    }

    /// <summary>
    /// Gets the key of the directory of a file's group.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    public static string GetGroupKey(Guid fileGuid)
    {
        Span<char> path = stackalloc char[GroupPathLength];
        FormatGroupPath(fileGuid, path);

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

    private static bool IsWellFormedLowerCase(ReadOnlySpan<char> text)
    {
        while (text.Length > 0)
        {
            if (Rune.DecodeFromUtf16(text, out var rune, out int length) is not OperationStatus.Done || Rune.ToLowerInvariant(rune) != rune)
                return false;

            text = text[length..];
        }

        return true;
    }
}
