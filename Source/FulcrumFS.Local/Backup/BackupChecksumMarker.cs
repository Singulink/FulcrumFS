using System.Globalization;

namespace FulcrumFS.Backup;

/// <summary>
/// The name of the empty file in a group of a chain that holds the CRC-32C of a data file beside it (the plan's 10.6):
/// <c>{variant}[@{g}]#crc32c.{8 hex digits}</c>, such as <c>thumb@2#crc32c.e3069283</c>.
/// </summary>
/// <remarks>
/// The variant and its generation are those of the data file, since a chain can hold two data files of one variant. The main file has no variant ID, and its
/// marker begins with its own name: <c>$main#crc32c.e3069283</c>. Generation 0 is not written, as in the names of the data files (see
/// <see cref="RepoGroupEntryName"/>). No name that a group of a repository gives a meaning to has a <c>#</c> in it, so whoever lists a group takes the marker
/// for a name it does not know.
/// </remarks>
internal static class BackupChecksumMarker
{
    private const string Infix = "#crc32c.";

    /// <summary>
    /// Returns the name of the marker of a data file.
    /// </summary>
    /// <param name="variantId">The normalized ID of the variant, or <see langword="null"/> for the main file.</param>
    /// <param name="generation">The generation of the data file: 0 for the main file, which has none.</param>
    /// <param name="checksum">The CRC-32C of the content of the data file (see <see cref="Crc32C"/>).</param>
    /// <exception cref="ArgumentException">The variant ID is not a normalized variant ID, or a generation is given for the main file.</exception>
    public static string GetName(string? variantId, int generation, uint checksum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(generation);

        if (variantId is null ? generation is not 0 : !VariantId.IsValidAndNormalized(variantId))
            throw new ArgumentException("The value is not a normalized variant ID, or the main file is given a generation.", nameof(variantId));

        // A data file without an extension is named by its variant and its generation alone.
        string stem = variantId is null ? FileRepoPaths.MainFileName : RepoGroupEntryName.Data(variantId, generation, string.Empty);
        return string.Create(CultureInfo.InvariantCulture, $"{stem}{Infix}{checksum:x8}");
    }

    /// <summary>
    /// Parses a name strictly: exactly a form that <see cref="GetName"/> returns.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="variantId">The normalized ID of the variant, or <see langword="null"/> for the main file.</param>
    /// <param name="generation">The generation of the data file.</param>
    /// <param name="checksum">The CRC-32C of the content of the data file.</param>
    public static bool TryParseName(ReadOnlySpan<char> name, out string? variantId, out int generation, out uint checksum)
    {
        variantId = null;
        generation = 0;
        checksum = 0;

        int stemLength = name.Length - Infix.Length - Crc32C.HexLength;

        if (stemLength < 1 || !name[stemLength..].StartsWith(Infix))
            return false;

        var stem = name[..stemLength];
        var digits = name[(stemLength + Infix.Length)..];

        // The number parser accepts upper case, which is not what is written.
        if (digits.ContainsAnyExcept("0123456789abcdef") ||
            !uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out checksum))
        {
            return false;
        }

        return stem.SequenceEqual(FileRepoPaths.MainFileName) || RepoGroupEntryName.TryParseStem(stem, out variantId, out generation);
    }
}
