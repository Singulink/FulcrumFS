using System.Buffers;

namespace FulcrumFS;

/// <summary>
/// The name of a touch: an empty marker in the touched directory that says a variant of a file changed, <c>{file-id} {variant-id}</c>, or that a run has
/// to tidy a file's group again, <c>{file-id}</c>.
/// </summary>
/// <remarks>
/// <para>
/// The file ID is written as a file ID is everywhere in the repository, in lowercase with hyphens, and the variant ID is a normalized variant ID (see
/// <see cref="Utilities.VariantId.IsValidAndNormalized(ReadOnlySpan{char})"/>). Neither can hold a space, so the one space between them is unambiguous.
/// </para>
/// <para>
/// Names are parsed strictly: a name the repository did not write is not a marker. Formatting allocates nothing. Parsing allocates the variant ID of a
/// variant marker, as a string, and nothing for a marker without one.</para>
/// <para>
/// A name has at most <see cref="MaxLength"/> characters, the length of a file name that every supported file system allows, so a variant ID has at most
/// <see cref="MaxVariantIdLength"/>. The variant ID rule itself sets no limit. The ID of a new variant is limited where it is defined, to
/// <see cref="RepoVariants.MaxVariantIdLength"/> characters, which a touch always carries (decision 81); a longer ID that format version 2 gave a variant
/// cannot be touched.</para>
/// </remarks>
internal readonly struct TouchMarker : IEquatable<TouchMarker>
{
    /// <summary>
    /// The largest number of characters a name can have: the longest file name that NTFS, ext4, XFS and APFS all allow for names of ASCII characters.
    /// </summary>
    public const int MaxLength = 255;

    /// <summary>
    /// The number of characters of a file ID in a name.
    /// </summary>
    public const int FileIdLength = 36;

    /// <summary>
    /// The largest number of characters a variant ID can have in a name.
    /// </summary>
    public const int MaxVariantIdLength = MaxLength - FileIdLength - 1;

    private const char Separator = ' ';

    // The characters of a file ID as the repository writes it. The GUID parser also accepts upper case, which is a different name on a case-sensitive file
    // system and not one the repository writes.
    private static readonly SearchValues<char> _fileIdChars = SearchValues.Create("0123456789abcdef-");

    private TouchMarker(Guid fileGuid, string? variantId)
    {
        FileGuid = fileGuid;
        VariantId = variantId;
    }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file the marker is for. It is <see cref="Guid.Empty"/> only for the default value, which is not a marker.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets the normalized ID of the variant that changed, or <see langword="null"/> for the marker that says only that the group is to be tidied again.
    /// </summary>
    public string? VariantId { get; }

    /// <summary>
    /// Gets a value indicating whether this is the default value, which is not a marker.
    /// </summary>
    public bool IsDefault => FileGuid == Guid.Empty;

    /// <summary>
    /// Gets the number of characters in the name.
    /// </summary>
    public int Length => VariantId is null ? FileIdLength : FileIdLength + 1 + VariantId.Length;

    public static bool operator ==(TouchMarker left, TouchMarker right) => left.Equals(right);

    public static bool operator !=(TouchMarker left, TouchMarker right) => !left.Equals(right);

    /// <summary>
    /// Gets the marker that says the specified variant of a file changed.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file. A <see cref="FileId"/> converts to it implicitly.</param>
    /// <param name="variantId">The normalized variant ID.</param>
    /// <exception cref="ArgumentException"><paramref name="fileGuid"/> is not the GUID of a file ID, or <paramref name="variantId"/> is not a valid normalized
    /// variant ID or is longer than <see cref="MaxVariantIdLength"/>.</exception>
    public static TouchMarker ForVariant(Guid fileGuid, string variantId)
    {
        ThrowIfInvalidFileGuid(fileGuid);

        if (!Utilities.VariantId.IsValidAndNormalized(variantId))
            throw new ArgumentException("The variant ID is not a valid normalized variant ID.", nameof(variantId));

        if (variantId.Length > MaxVariantIdLength)
            throw new ArgumentException($"A variant ID in a touch marker can have at most {MaxVariantIdLength} characters.", nameof(variantId));

        return new TouchMarker(fileGuid, variantId);
    }

    /// <summary>
    /// Gets the marker that says a run has to tidy the group of a file again, with no variant.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file. A <see cref="FileId"/> converts to it implicitly.</param>
    /// <exception cref="ArgumentException"><paramref name="fileGuid"/> is not the GUID of a file ID.</exception>
    public static TouchMarker ForGroup(Guid fileGuid)
    {
        ThrowIfInvalidFileGuid(fileGuid);
        return new TouchMarker(fileGuid, null);
    }

    /// <summary>
    /// Parses a name strictly: exactly a form that <see cref="ToString"/> produces. The variant ID, if there is one, is allocated as a string.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> name, out TouchMarker marker)
    {
        if (!TryParse(name, out var fileGuid, out var variantId))
        {
            marker = default;
            return false;
        }

        marker = new TouchMarker(fileGuid, variantId.IsEmpty ? null : variantId.ToString());
        return true;
    }

    /// <summary>
    /// Parses a name strictly without allocating, giving the file's GUID and the variant ID as a part of the name, which is empty for a marker without one.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> name, out Guid fileGuid, out ReadOnlySpan<char> variantId)
    {
        fileGuid = default;
        variantId = default;

        if (name.Length is < FileIdLength or > MaxLength)
            return false;

        var id = name[..FileIdLength];

        if (id.ContainsAnyExcept(_fileIdChars) || !Guid.TryParseExact(id, "D", out var guid) || !FileId.IsValidGuid(guid))
            return false;

        if (name.Length > FileIdLength)
        {
            if (name[FileIdLength] is not Separator || !Utilities.VariantId.IsValidAndNormalized(name[(FileIdLength + 1)..]))
                return false;

            variantId = name[(FileIdLength + 1)..];
        }

        fileGuid = guid;
        return true;
    }

    /// <summary>
    /// Writes the name, which has <see cref="Length"/> characters and never more than <see cref="MaxLength"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the name was written; <see langword="false"/> if the span is too short or this is the default value.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;

        // The same form as FileId.TryFormat writes, from the GUID, so that a marker needs no FileId object.
        if (IsDefault || destination.Length < Length || !FileGuid.TryFormat(destination, out int position, "D"))
            return false;

        if (VariantId is not null)
        {
            destination[position++] = Separator;
            VariantId.CopyTo(destination[position..]);
            position += VariantId.Length;
        }

        charsWritten = position;
        return true;
    }

    /// <summary>
    /// Returns the name.
    /// </summary>
    public override string ToString() => IsDefault ? string.Empty : string.Create(Length, this, static (destination, marker) => marker.TryFormat(destination, out _));

    /// <inheritdoc/>
    public bool Equals(TouchMarker other) => FileGuid == other.FileGuid && string.Equals(VariantId, other.VariantId, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TouchMarker other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(FileGuid, VariantId is null ? 0 : string.GetHashCode(VariantId, StringComparison.Ordinal));

    private static void ThrowIfInvalidFileGuid(Guid fileGuid)
    {
        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));
    }
}
