namespace FulcrumFS;

/// <summary>
/// The names of the cleanup directory of format version 1 and 2 and of its entries. Format version 3 has no cleanup directory and reads these names to
/// upgrade a repository (see <see cref="RepoUpgrade"/>); format version 2 writes and reads them.
/// </summary>
/// <remarks>
/// <para>
/// The entries of the cleanup directory:</para>
/// <list type="bullet">
/// <item><description><c>{fileId}.ind</c>: the indeterminate marker of a file that a transaction that has not finished adds or deletes.</description></item>
/// <item><description><c>{fileId}.del</c>: the delete marker of a file whose deletion is committed.</description></item>
/// <item><description><c>{fileId} {variantId}.del</c>: the hint of a variant retirement, which tells the cleaner which group to look at.</description></item>
/// <item><description><c>{journalId}.staged</c> and <c>{journalId}.journal</c>: a delete journal, staged or committed (see
/// <see cref="CleanupJournalFormat"/>). Format version 2 only.</description></item>
/// <item><description><see cref="LockFileName"/>: the lock file that a cleaner holds while it runs.</description></item>
/// </list>
/// <para>
/// A file ID and a journal ID are written as GUIDs in lowercase <c>D</c> format, and a variant ID is a normalized variant ID, which holds no space, so the
/// one space between the two is unambiguous. Names are parsed as a cleaner of format version 2 parses them: a name the repository did not write is not one
/// of its entries.</para>
/// <para>
/// The names of the directory, of its lock file and of the extensions are written out here: they are those of format versions 1 and 2, which do not
/// change, whatever becomes of the public constants that the code of format version 2 has for them.
/// </para>
/// </remarks>
internal static class CleanupDirectoryFormat
{
    /// <summary>
    /// The name of the cleanup directory in the base directory.
    /// </summary>
    public const string DirectoryName = "cleanup";

    /// <summary>
    /// The name of the lock file of the cleanup directory, which a cleaner holds while it runs, opened to be deleted when it is closed.
    /// </summary>
    public const string LockFileName = "cleanup.lock";

    /// <summary>
    /// The extension of an indeterminate marker.
    /// </summary>
    public const string IndeterminateMarkerExtension = ".ind";

    /// <summary>
    /// The extension of a delete marker and of the hint of a variant retirement.
    /// </summary>
    public const string DeleteMarkerExtension = ".del";

    /// <summary>
    /// The extension of a staged delete journal.
    /// </summary>
    public const string StagedJournalExtension = ".staged";

    /// <summary>
    /// The extension of a committed delete journal.
    /// </summary>
    public const string CommittedJournalExtension = ".journal";

    /// <summary>
    /// Gets the name, without its extension, of an entry of a file, <c>{fileId}</c>, or of a variant of a file, <c>{fileId} {variantId}</c>. Format version 2
    /// also starts the names of its working directories in the temp directory with it, followed by a number that makes each of them unique.
    /// </summary>
    public static string GetFileIdAndVariantName(FileId fileId, string? variantId) => variantId is null ? fileId.ToString() : $"{fileId} {variantId}";

    /// <summary>
    /// Attempts to parse the name, without its extension, of an entry of a file, <c>{fileId}</c>, or of a variant of a file, <c>{fileId} {variantId}</c>. The
    /// file ID must be in lowercase and the variant ID normalized: a name the repository did not write is not acted on.
    /// </summary>
    public static bool TryParseFileIdAndVariant(string name, [MaybeNullWhen(false)] out FileId fileId, out string? variantId)
    {
        int separatorIndex = name.IndexOf(' ');

        if (separatorIndex < 0)
        {
            variantId = null;
            return FileId.TryParseUnsafe(name, out fileId);
        }

        var fileIdChars = name.AsSpan()[..separatorIndex];
        var variantIdChars = name.AsSpan()[(separatorIndex + 1)..];

        // The same lowercase-only rule as the plain form: a name the repository did not write is not acted on.
        if (FileId.TryParseUnsafe(fileIdChars.ToString(), out fileId) && VariantId.IsValidAndNormalized(variantIdChars))
        {
            variantId = variantIdChars.ToString();
            return true;
        }

        fileId = null;
        variantId = null;
        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the name of an entry, without its extension, is a journal ID: a GUID in lowercase <c>D</c> format.
    /// </summary>
    public static bool IsJournalId(string name) => Guid.TryParseExact(name, "D", out var journalId) && journalId.ToString("D") == name;
}
