using System.Diagnostics;
using System.Globalization;

namespace FulcrumFS;

/// <summary>
/// The names of the entries of a group other than the main file: the data file, the alias and the delete marker of a variant at a generation (the plan's
/// 8.3), and the rebase marker that format version 2 left. Every name of these kinds is built and parsed here, so that what writes a name and what reads
/// it agree.
/// </summary>
/// <remarks>
/// <para>
/// <b>The forms,</b> where <c>@{g}</c> is a generation and generation 0 is written without it:</para>
/// <list type="bullet">
/// <item>The data file of a variant, <c>{variantId}[@{g}]{ext}</c>, with the extension written with its dot, or not at all.</item>
/// <item>The alias of a variant, <c>{variantId}[@{g}].{source}[@{sg}].{sourceExt}.alias</c>, which names the exact data file it resolves to,
/// <c>{source}[@{sg}]{ext}</c>: the source is <see cref="FileRepoPaths.MainFileName"/>, which has no generation, or a variant ID, and the extension of
/// that data file is written without its dot, and is empty when it has none. An alias never names another alias.</item>
/// <item>The delete marker of a variant, <c>{variantId}[@{g}].del</c>: the generations of the variant up to <c>g</c> are retired.</item>
/// <item>A rebase marker, <c>{sourceVariantId}.{chosenVariantId}.rebase</c>, which a retirement of format version 2 wrote while it promoted an alias
/// of the retired source, and which nothing of format version 3 writes or reads.</item>
/// </list>
/// <para>
/// <b>A generation has one spelling:</b> the decimal digits of a number from 1 to <see cref="MaxGeneration"/>, with no sign and no leading zero.
/// Generation 0 is written without the separator, so <c>thumb@0.jpg</c> is not the name of a data file, and nor is <c>thumb@01.jpg</c>,
/// <c>thumb@+1.jpg</c> or a name whose number does not fit in an <see cref="int"/>: a name that is not spelled as these forms are does not parse. The
/// separator <c>@</c> is outside the alphabet of variant IDs, legal on every file system, and has no meaning in a short name or a search pattern
/// (decision 136). The names that format version 2 writes are the generation 0 forms, so a group that it left is read as it stands.</para>
/// <para>
/// Variant IDs are normalized variant IDs and extensions are normalized extensions. A name that is anything else is not an entry of these kinds.</para>
/// </remarks>
internal static class RepoGroupEntryName
{
    /// <summary>
    /// The character between a variant ID and its generation.
    /// </summary>
    public const char GenerationSeparator = '@';

    /// <summary>
    /// The highest generation that a name can have. An add that would need a higher one is refused (see <see cref="RepoVariantAdd.AssignGenerations"/>).
    /// </summary>
    public const int MaxGeneration = int.MaxValue;

    /// <summary>
    /// The extension of a rebase marker, which is that of <see cref="FileRepoPaths"/>.
    /// </summary>
    public const string RebaseMarkerExtension = FileRepoPaths.RebaseMarkerExtension;

    /// <summary>
    /// Returns the name of the data file of a variant at a generation, <c>{variantId}[@{g}]{ext}</c>.
    /// </summary>
    /// <param name="variantId">The normalized variant ID.</param>
    /// <param name="generation">The generation, 0 or more.</param>
    /// <param name="extension">The normalized extension with its dot, or empty.</param>
    public static string Data(string variantId, int generation, string extension) => GetStem(variantId, generation) + extension;

    /// <summary>
    /// Returns the name of the alias of a variant at a generation, <c>{variantId}[@{g}].{source}[@{sg}].{sourceExt}.alias</c>, which names the data
    /// file <c>{source}[@{sg}]{ext}</c>.
    /// </summary>
    /// <param name="variantId">The normalized variant ID.</param>
    /// <param name="generation">The generation of the alias, 0 or more.</param>
    /// <param name="sourceVariantId">The variant whose data file the alias names, or <see langword="null"/> for the main file.</param>
    /// <param name="sourceGeneration">The generation of that data file: 0 for the main file, which has none.</param>
    /// <param name="sourceExtension">The extension of that data file with its dot, or empty.</param>
    public static string Alias(string variantId, int generation, string? sourceVariantId, int sourceGeneration, string sourceExtension)
    {
        Debug.Assert(sourceVariantId is not null || sourceGeneration is 0, "The main file has no generation.");

        string source = sourceVariantId is null ? FileRepoPaths.MainFileName : GetStem(sourceVariantId, sourceGeneration);
        string extension = sourceExtension.Length is 0 ? string.Empty : sourceExtension[1..];

        return $"{GetStem(variantId, generation)}.{source}.{extension}{FileRepoPaths.AliasMarkerExtension}";
    }

    /// <summary>
    /// Returns the name of the delete marker of a variant at a generation, <c>{variantId}[@{g}].del</c>.
    /// </summary>
    /// <param name="variantId">The normalized variant ID.</param>
    /// <param name="generation">The generation, 0 or more.</param>
    public static string DeleteMarker(string variantId, int generation) => GetStem(variantId, generation) + FileRepoPaths.DeleteMarkerExtension;

    /// <summary>
    /// Attempts to parse the part of a name that gives a variant and its generation, <c>{variantId}[@{g}]</c>: the stem of a data file or of a delete
    /// marker, or the first part of the name of an alias.
    /// </summary>
    /// <param name="stem">The part of the name.</param>
    /// <param name="variantId">The normalized variant ID.</param>
    /// <param name="generation">The generation, which is 0 when the part has no separator.</param>
    public static bool TryParseStem(ReadOnlySpan<char> stem, [NotNullWhen(true)] out string? variantId, out int generation)
    {
        variantId = null;
        generation = 0;

        int separator = stem.IndexOf(GenerationSeparator);
        var id = separator < 0 ? stem : stem[..separator];

        if (!VariantId.IsValidAndNormalized(id) || (separator >= 0 && !TryParseGeneration(stem[(separator + 1)..], out generation)))
            return false;

        variantId = id.ToString();
        return true;
    }

    /// <summary>
    /// Attempts to parse the name of an alias without its extension, <c>{variantId}[@{g}].{source}[@{sg}].{sourceExt}</c>. The source variant ID is
    /// <see langword="null"/> when the source is the main file, whose generation is always 0, and the source extension is returned with its leading
    /// dot, or empty if the data file has no extension.
    /// </summary>
    public static bool TryParseAlias(
        ReadOnlySpan<char> name,
        [NotNullWhen(true)] out string? variantId,
        out int generation,
        out string? sourceVariantId,
        out int sourceGeneration,
        [NotNullWhen(true)] out string? sourceExtension)
    {
        variantId = null;
        generation = 0;
        sourceVariantId = null;
        sourceGeneration = 0;
        sourceExtension = null;

        int firstDot = name.IndexOf('.');
        if (firstDot <= 0)
            return false;

        int secondDot = name[(firstDot + 1)..].IndexOf('.');
        if (secondDot < 0)
            return false;

        secondDot += firstDot + 1;

        var sourceSpan = name[(firstDot + 1)..secondDot];
        var sourceExtSpan = name[(secondDot + 1)..];

        if (!TryParseStem(name[..firstDot], out string? parsedVariantId, out int parsedGeneration))
            return false;

        // The main file has no generation, so "$main@1" is no source.
        bool sourceIsMain = sourceSpan.SequenceEqual(FileRepoPaths.MainFileName);
        string? parsedSourceVariantId = null;
        int parsedSourceGeneration = 0;

        if (!sourceIsMain && !TryParseStem(sourceSpan, out parsedSourceVariantId, out parsedSourceGeneration))
            return false;

        string sourceExt = sourceExtSpan.Length is 0 ? string.Empty : "." + sourceExtSpan.ToString();
        if (sourceExt.Length is not 0 && !FileExtension.IsValidAndNormalized(sourceExt))
            return false;

        variantId = parsedVariantId;
        generation = parsedGeneration;
        sourceVariantId = parsedSourceVariantId;
        sourceGeneration = parsedSourceGeneration;
        sourceExtension = sourceExt;
        return true;
    }

    /// <summary>
    /// Returns whether a name without its extension is that of a rebase marker, <c>{sourceVariantId}.{chosenVariantId}</c>. A rebase marker has no
    /// generations: format version 2 wrote it, which had none.
    /// </summary>
    public static bool IsRebase(ReadOnlySpan<char> name)
    {
        int dot = name.IndexOf('.');
        return dot >= 0 && VariantId.IsValidAndNormalized(name[..dot]) && VariantId.IsValidAndNormalized(name[(dot + 1)..]);
    }

    // "{variantId}" for generation 0 and "{variantId}@{g}" for any other.
    private static string GetStem(string variantId, int generation)
    {
        Debug.Assert(generation >= 0, "A generation is never negative.");

        return generation is 0 ? variantId : string.Create(CultureInfo.InvariantCulture, $"{variantId}{GenerationSeparator}{generation}");
    }

    // The one spelling of a generation other than 0: ASCII digits with no leading zero, of a number that fits. Other digit characters, which the
    // framework's parser accepts, are not what the repository writes.
    private static bool TryParseGeneration(ReadOnlySpan<char> digits, out int generation)
    {
        generation = 0;

        return digits.Length is not 0 && digits[0] is not '0' && !digits.ContainsAnyExceptInRange('0', '9') &&
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out generation);
    }
}
