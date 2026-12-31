using System.Buffers;

namespace FulcrumFS.Backup;

/// <summary>
/// The rules for the ID of a backup target: 1 to <see cref="MaxLength"/> ASCII letters, digits, hyphens and underscores, in lower case. It is the name that
/// the target is asked for by, and a file name in <c>backup/targets/</c> (see <see cref="BackupDirectory"/>).
/// </summary>
internal static class BackupTargetId
{
    /// <summary>
    /// The largest number of characters an ID can have.
    /// </summary>
    public const int MaxLength = 64;

    private static readonly SearchValues<char> _validChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_");
    private static readonly SearchValues<char> _validNormalizedChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-_");

    /// <summary>
    /// Returns the ID in lower case.
    /// </summary>
    /// <exception cref="ArgumentException">The ID is empty, too long or contains a character that an ID cannot have.</exception>
    public static string Normalize(string id)
    {
        if (id.Length is 0)
            throw new ArgumentException("The ID of a backup target cannot be empty.", nameof(id));

        if (id.Length > MaxLength)
            throw new ArgumentException($"The ID of a backup target can have at most {MaxLength} characters, and '{id}' has {id.Length}.", nameof(id));

        if (id.ContainsAnyExcept(_validChars))
        {
            throw new ArgumentException(
                $"The ID of a backup target can contain only ASCII letters, digits, hyphens and underscores, which '{id}' does not.", nameof(id));
        }

        return id.ToLowerInvariant();
    }

    /// <summary>
    /// Returns <see langword="true"/> if the text is a valid ID in lower case, which is the only form the repository writes.
    /// </summary>
    public static bool IsValidAndNormalized(ReadOnlySpan<char> id) => id.Length is > 0 and <= MaxLength && !id.ContainsAnyExcept(_validNormalizedChars);
}
