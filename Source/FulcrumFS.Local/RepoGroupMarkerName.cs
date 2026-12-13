namespace FulcrumFS;

/// <summary>
/// The names of the alias markers and the rebase markers of a group, without their extensions, as format version 2 writes them. Format version 3 keeps
/// alias markers under the same names, and reads the rebase markers that a retirement of format version 2 left (the plan's 8.3 and section 12). Both
/// versions parse a name through this type, so that both read it alike.
/// </summary>
/// <remarks>
/// <para>
/// An alias marker is <c>{variantId}.{sourceVariantId}.{sourceExt}.alias</c>: the variant, and the data file it resolves to, which is the main file when
/// the source is <see cref="FileRepoPaths.MainFileName"/>, with the extension of that data file without its dot (empty when it has none).</para>
/// <para>
/// A rebase marker is <c>{sourceVariantId}.{chosenVariantId}.rebase</c>: a retirement of format version 2 that promotes an alias of the retired source
/// to a data file of its own pins the chosen alias with it while it does.</para>
/// <para>
/// Variant IDs are normalized variant IDs and extensions are normalized extensions. A name that is anything else is not a marker of these kinds.</para>
/// </remarks>
internal static class RepoGroupMarkerName
{
    /// <summary>
    /// The extension of a rebase marker, which is that of <see cref="FileRepoPaths"/>.
    /// </summary>
    public const string RebaseMarkerExtension = FileRepoPaths.RebaseMarkerExtension;

    /// <summary>
    /// Attempts to parse the name of an alias marker without its extension, <c>{variantId}.{sourceVariantId}.{sourceExt}</c>. The source variant ID is
    /// <see langword="null"/> when the source is the main file, and the source extension is returned with its leading dot, or empty if the source has no
    /// extension.
    /// </summary>
    public static bool TryParseAlias(
        ReadOnlySpan<char> name,
        [NotNullWhen(true)] out string? variantId,
        out string? sourceVariantId,
        [NotNullWhen(true)] out string? sourceExtension)
    {
        variantId = null;
        sourceVariantId = null;
        sourceExtension = null;

        int firstDot = name.IndexOf('.');
        if (firstDot <= 0)
            return false;

        int secondDot = name[(firstDot + 1)..].IndexOf('.');
        if (secondDot < 0)
            return false;

        secondDot += firstDot + 1;

        var variantIdSpan = name[..firstDot];
        var sourceVariantSpan = name[(firstDot + 1)..secondDot];
        var sourceExtSpan = name[(secondDot + 1)..];

        if (!VariantId.IsValidAndNormalized(variantIdSpan))
            return false;

        bool sourceIsMain = sourceVariantSpan.SequenceEqual(FileRepoPaths.MainFileName.AsSpan());
        if (!sourceIsMain && !VariantId.IsValidAndNormalized(sourceVariantSpan))
            return false;

        string sourceExt = sourceExtSpan.Length is 0 ? string.Empty : "." + sourceExtSpan.ToString();
        if (sourceExt.Length is not 0 && !FileExtension.IsValidAndNormalized(sourceExt))
            return false;

        variantId = variantIdSpan.ToString();
        sourceVariantId = sourceIsMain ? null : sourceVariantSpan.ToString();
        sourceExtension = sourceExt;
        return true;
    }

    /// <summary>
    /// Attempts to parse the name of a rebase marker without its extension, <c>{sourceVariantId}.{chosenVariantId}</c>.
    /// </summary>
    public static bool TryParseRebase(
        ReadOnlySpan<char> name,
        [NotNullWhen(true)] out string? sourceVariantId,
        [NotNullWhen(true)] out string? chosenVariantId)
    {
        sourceVariantId = null;
        chosenVariantId = null;

        int dot = name.IndexOf('.');
        if (dot <= 0 || dot == name.Length - 1)
            return false;

        // Reject names with more than one dot in the parsed portion (filenames are exactly two dot-separated segments).
        var sourceSpan = name[..dot];
        var chosenSpan = name[(dot + 1)..];

        if (chosenSpan.IndexOf('.') >= 0)
            return false;

        if (!VariantId.IsValidAndNormalized(sourceSpan) || !VariantId.IsValidAndNormalized(chosenSpan))
            return false;

        sourceVariantId = sourceSpan.ToString();
        chosenVariantId = chosenSpan.ToString();
        return true;
    }
}
