namespace FulcrumFS.Backup;

/// <summary>
/// A line of a change set: a kind and a file, and for a <see cref="ChangeSetLineKind.VariantChanged"/> line the variant.
/// </summary>
/// <remarks>
/// <para>
/// The file is held as the <see cref="Guid"/> of its ID and not as a <see cref="FileId"/>, which is a class, so that reading a change set allocates nothing
/// for each line but the variant ID of a line that has one.</para>
/// <para>
/// <b>Lines compare in the order of the file:</b> by file (see <see cref="BackupFileOrder"/>), the line that says what became of the file before those of its
/// variants, and those by variant ID in ordinal order. The default value is not a line.</para>
/// </remarks>
internal readonly struct ChangeSetLine : IEquatable<ChangeSetLine>, IComparable<ChangeSetLine>
{
    private ChangeSetLine(ChangeSetLineKind kind, Guid fileGuid, string? variantId)
    {
        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));

        Kind = kind;
        FileGuid = fileGuid;
        VariantId = variantId;
    }

    /// <summary>
    /// Gets the kind of the line.
    /// </summary>
    public ChangeSetLineKind Kind { get; }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file the line is about.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets the normalized ID of the variant, for a <see cref="ChangeSetLineKind.VariantChanged"/> line; <see langword="null"/> for the other kinds.
    /// </summary>
    public string? VariantId { get; }

    public static bool operator ==(ChangeSetLine left, ChangeSetLine right) => left.Equals(right);

    public static bool operator !=(ChangeSetLine left, ChangeSetLine right) => !left.Equals(right);

    /// <summary>
    /// Creates a line that says the group was added.
    /// </summary>
    public static ChangeSetLine Added(Guid fileGuid) => new(ChangeSetLineKind.Added, fileGuid, null);

    /// <summary>
    /// Creates a line that says the file is indeterminate.
    /// </summary>
    public static ChangeSetLine Indeterminate(Guid fileGuid) => new(ChangeSetLineKind.Indeterminate, fileGuid, null);

    /// <summary>
    /// Creates a line that says the file was resolved and kept.
    /// </summary>
    public static ChangeSetLine Resolved(Guid fileGuid) => new(ChangeSetLineKind.Resolved, fileGuid, null);

    /// <summary>
    /// Creates a line that says the file was deleted.
    /// </summary>
    public static ChangeSetLine Deleted(Guid fileGuid) => new(ChangeSetLineKind.Deleted, fileGuid, null);

    /// <summary>
    /// Creates a line that says a variant of the file changed.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="variantId">The normalized variant ID, of at most the length that a touch can carry (<see cref="TouchMarker.MaxVariantIdLength"/>).
    /// </param>
    public static ChangeSetLine VariantChanged(Guid fileGuid, string variantId)
    {
        if (!IsVariantId(variantId))
            throw new ArgumentException("The value is not a normalized variant ID that a touch can carry.", nameof(variantId));

        return new ChangeSetLine(ChangeSetLineKind.VariantChanged, fileGuid, variantId);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the text can be the variant ID of a line.
    /// </summary>
    public static bool IsVariantId(ReadOnlySpan<char> s) => s.Length <= TouchMarker.MaxVariantIdLength && Utilities.VariantId.IsValidAndNormalized(s);

    /// <inheritdoc/>
    public int CompareTo(ChangeSetLine other)
    {
        int result = BackupFileOrder.Compare(FileGuid, other.FileGuid);

        if (result is 0)
            result = string.CompareOrdinal(VariantId, other.VariantId);

        return result is not 0 ? result : Kind.CompareTo(other.Kind);
    }

    /// <inheritdoc/>
    public bool Equals(ChangeSetLine other)
    {
        return Kind == other.Kind && FileGuid == other.FileGuid && string.Equals(VariantId, other.VariantId, StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ChangeSetLine other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, FileGuid, VariantId is null ? 0 : string.GetHashCode(VariantId, StringComparison.Ordinal));

    /// <summary>
    /// Returns the text of the line.
    /// </summary>
    public override string ToString() => VariantId is null ? $"{(char)Kind} {FileGuid:D}" : $"{(char)Kind} {FileGuid:D} {VariantId}";
}

/// <summary>
/// The kind of a line of a change set. It is the line's first character.
/// </summary>
/// <remarks>
/// <c>X</c> is reserved: this version never writes it, and refuses a change set that has one, like any other kind it does not know.
/// </remarks>
internal enum ChangeSetLineKind : byte
{
    /// <summary>
    /// The group was added.
    /// </summary>
    Added = (byte)'T',

    /// <summary>
    /// The file is indeterminate.
    /// </summary>
    Indeterminate = (byte)'I',

    /// <summary>
    /// The file was resolved and kept.
    /// </summary>
    Resolved = (byte)'R',

    /// <summary>
    /// The file was deleted.
    /// </summary>
    Deleted = (byte)'D',

    /// <summary>
    /// A variant of the file changed. It can stand beside a line of any other kind.
    /// </summary>
    VariantChanged = (byte)'V',
}
