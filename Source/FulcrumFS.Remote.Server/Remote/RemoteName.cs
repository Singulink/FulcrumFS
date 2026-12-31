using System.Buffers;

namespace FulcrumFS.Remote;

/// <summary>
/// The rules for the name of an area and the ID of a key, which are those for the ID of a backup target: 1 to <see cref="MaxLength"/> ASCII letters, digits,
/// hyphens and underscores, whose case does not matter. None of them is changed in a URL, and none is the dot that ends the ID in a key.
/// </summary>
internal static class RemoteName
{
    /// <summary>
    /// The largest number of characters a name can have.
    /// </summary>
    public const int MaxLength = 64;

    private static readonly SearchValues<char> _validChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_");

    /// <summary>
    /// Returns what is wrong with a name, as the end of a sentence that begins with what the name is of, or <see langword="null"/> if it is valid.
    /// </summary>
    public static string? GetProblem(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "is not set";

        if (name.Length > MaxLength)
            return $"can have at most {MaxLength} characters, and this one has {name.Length}";

        return name.ContainsAnyExcept(_validChars) ? "can contain only ASCII letters, digits, hyphens and underscores" : null;
    }

    /// <summary>
    /// Returns a valid name in lower case.
    /// </summary>
    public static string Normalize(string name) => name.ToLowerInvariant();
}
