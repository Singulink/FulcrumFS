namespace FulcrumFS.Backup;

/// <summary>
/// The order of the keys in a listing of a chain (see <see cref="BackupChainReader.ListAsync"/>): that of their UTF-8 bytes, which is the order of their code
/// points and the one in which storage services list.
/// </summary>
/// <remarks>
/// It is the ordinal order of .NET but for one case. A character outside the basic multilingual plane, which only the extension of a file can have, comes after
/// every other character, while its UTF-16 code units come before those from U+E000 on. Whoever walks something else in step with a listing sorts it by this
/// order.
/// </remarks>
internal sealed class BackupKeyOrder : IComparer<string>
{
    private const char FirstSurrogate = '\uD800';
    private const char FirstAfterSurrogates = '\uE000';

    private BackupKeyOrder()
    {
    }

    /// <summary>
    /// Gets the comparer that sorts by this order.
    /// </summary>
    public static BackupKeyOrder Comparer { get; } = new();

    /// <summary>
    /// Compares two keys, or parts of keys that begin after the same text, by their UTF-8 bytes, without producing them.
    /// </summary>
    public static int Compare(ReadOnlySpan<char> x, ReadOnlySpan<char> y)
    {
        int index = x.CommonPrefixLength(y);

        if (index == x.Length || index == y.Length)
            return x.Length.CompareTo(y.Length);

        return GetRank(x[index]).CompareTo(GetRank(y[index]));
    }

    int IComparer<string>.Compare(string? x, string? y) => Compare(x.AsSpan(), y.AsSpan());

    // The surrogates change places with the characters after them. Two characters outside the plane that differ in their second code unit alone need no more.
    private static int GetRank(char c) => c switch
    {
        >= FirstAfterSurrogates => c - FirstAfterSurrogates + FirstSurrogate,
        >= FirstSurrogate => c + (char.MaxValue - FirstAfterSurrogates + 1),
        _ => c,
    };
}
