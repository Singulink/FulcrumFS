namespace FulcrumFS;

/// <summary>
/// Contains path constants used by file repositories.
/// </summary>
public static class FileRepoPaths
{
    /// <summary>
    /// The name of the repository information / marker file. Its presence at the base directory identifies a directory as a FulcrumFS repository and stores
    /// repository metadata such as the format version.
    /// </summary>
    public const string InfoFileName = "fulcrumfs.info";

    /// <summary>
    /// The name of the lock file held by an active <c>FileRepo</c> instance at the repository base directory. Ensures only a single instance is operating on
    /// the repository at a time and is also used as the target of periodic health checks.
    /// </summary>
    public const string RepoLockFileName = "fulcrumfs.lock";

    /// <summary>
    /// The directory name where files are stored in the repository.
    /// </summary>
    public const string FilesDirectoryName = "files";

    /// <summary>
    /// The file name used for main files in the repository.
    /// </summary>
    public const string MainFileName = "$main";

    /// <summary>
    /// The name of the directory where temporary files are stored during processing.
    /// </summary>
    public const string TempDirectoryName = "temp";

    /// <summary>
    /// The file extension used for delete markers in the repository, which go in a file group's directory: <c>{variantId}[@{generation}].del</c> marks
    /// a variant as retired at that generation, so that the files that are left of it are not read, and the variant ID can be added again at the next
    /// generation at once.
    /// </summary>
    public const string DeleteMarkerExtension = ".del";

    /// <summary>
    /// The file extension used for alias markers in the repository, which go in a file group's directory alongside data files.
    /// </summary>
    /// <remarks>
    /// An alias marker stands in for a variant whose pipeline produced no changes, which is always stored as one in format version 3; the marker
    /// filename encodes a pointer to the resolved source data file in the form
    /// <c>{variantId}[@{generation}].{sourceVariantId}[@{sourceGeneration}].{sourceExt}.alias</c>, where <c>sourceVariantId</c> is either a normalized
    /// variant ID or the literal <see cref="MainFileName"/> sentinel (<c>$main</c>), which has no generation, and <c>sourceExt</c> is the data extension
    /// without a leading dot. A generation is written only when it is above 0. Aliases always point to real data files (never to other aliases) so
    /// resolution is a single direct lookup.
    /// </remarks>
    public const string AliasMarkerExtension = ".alias";

    /// <summary>
    /// The file extension used for rebase markers in the repository, which go in a file group's directory alongside data files.
    /// </summary>
    /// <remarks>
    /// A rebase marker, named <c>{sourceVariantId}.{chosenVariantId}.rebase</c>, is left by FulcrumFS 2.x, which wrote one while it promoted an alias of a
    /// variant that it was retiring. Format version 3 promotes nothing and writes no rebase marker; the tidying of a group removes one that it finds.
    /// </remarks>
    public const string RebaseMarkerExtension = ".rebase";
}
