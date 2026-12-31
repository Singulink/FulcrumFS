namespace FulcrumFS;

/// <summary>
/// Something that a housekeeping run read about a file and that can become a line of its report: what the rules of <see cref="RepoReport"/> choose from.
/// </summary>
/// <remarks>
/// A candidate says what the source that it came from means for the file, and nothing about the group of the file or about the lost files that list it,
/// which are looked at when the candidates are merged.
/// </remarks>
internal readonly record struct RepoReportCandidate
{
    private RepoReportCandidate(RepoReportCandidateKind kind, Guid fileGuid, string? variantId)
    {
        Kind = kind;
        FileGuid = fileGuid;
        VariantId = variantId;
    }

    /// <summary>
    /// Gets the kind of the candidate. It is zero, which is no kind, only for the default value.
    /// </summary>
    public RepoReportCandidateKind Kind { get; }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file that the candidate is about.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets the normalized ID of the variant that changed, for a <see cref="RepoReportCandidateKind.VariantChanged"/> candidate; <see langword="null"/> for
    /// the other kinds.
    /// </summary>
    public string? VariantId { get; }

    /// <summary>
    /// Creates a candidate of any kind but <see cref="RepoReportCandidateKind.VariantChanged"/>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="fileGuid"/> is not the GUID of a file ID.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a kind of candidate, or is
    /// <see cref="RepoReportCandidateKind.VariantChanged"/>.</exception>
    public static RepoReportCandidate ForFile(RepoReportCandidateKind kind, Guid fileGuid)
    {
        if (kind is < RepoReportCandidateKind.BeingAdded or >= RepoReportCandidateKind.VariantChanged)
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The value is not a kind of candidate that is about a whole file.");

        if (!TryCreate(kind, fileGuid, null, out var candidate))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));

        return candidate;
    }

    /// <summary>
    /// Creates the candidate for a touch that names a variant.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="fileGuid"/> is not the GUID of a file ID, or <paramref name="variantId"/> is not a valid
    /// normalized variant ID or is longer than a touch can name (<see cref="TouchMarker.MaxVariantIdLength"/>).</exception>
    public static RepoReportCandidate ForVariant(Guid fileGuid, string variantId)
    {
        if (!TryCreate(RepoReportCandidateKind.VariantChanged, fileGuid, variantId, out var candidate))
            throw new ArgumentException("The values are not the GUID of a file ID and the normalized ID of a variant that a touch can name.");

        return candidate;
    }

    /// <summary>
    /// Creates a candidate from its parts. Returns <see langword="false"/> if they do not make one.
    /// </summary>
    public static bool TryCreate(RepoReportCandidateKind kind, Guid fileGuid, string? variantId, out RepoReportCandidate candidate)
    {
        bool isValid = kind is >= RepoReportCandidateKind.BeingAdded and <= RepoReportCandidateKind.VariantChanged && FileId.IsValidGuid(fileGuid) &&
            (kind is RepoReportCandidateKind.VariantChanged
                ? variantId?.Length <= TouchMarker.MaxVariantIdLength && Utilities.VariantId.IsValidAndNormalized(variantId)
                : variantId is null);

        candidate = isValid ? new RepoReportCandidate(kind, fileGuid, variantId) : default;
        return isValid;
    }

    /// <summary>
    /// Compares two candidates in the order in which they are merged: by file, in the order of a change set (see <see cref="BackupFileOrder"/>), then by
    /// kind, and then by variant ID. Only equal candidates compare as equal.
    /// </summary>
    public static int Compare(RepoReportCandidate x, RepoReportCandidate y)
    {
        int result = BackupFileOrder.Compare(x.FileGuid, y.FileGuid);

        if (result is 0)
            result = ((byte)x.Kind).CompareTo((byte)y.Kind);

        return result is not 0 ? result : string.CompareOrdinal(x.VariantId, y.VariantId);
    }
}

/// <summary>
/// The kind of a candidate for a run's report: what its source means for the file (see <see cref="RepoReport"/> for the rules).
/// </summary>
/// <remarks>
/// The values are in the order of the rules, and the candidates of a file are merged in it: what leaves the file out comes first, and the variants, of
/// which a file can have any number, come last.
/// </remarks>
internal enum RepoReportCandidateKind : byte
{
    /// <summary>
    /// A transaction that no run has reported, and that was unfinished at the cut, is adding the file: an <c>A</c> line of a transaction that is copied into
    /// the new carry and that this run did not mark. The file is left out of the report, whatever else names it.
    /// </summary>
    BeingAdded = 1,

    /// <summary>
    /// The file is deleted: a <c>D</c> line of a committed transaction or of a waiting file, an <c>A</c> line of a transaction that was rolled back after a
    /// report, or a <c>P</c> line of the carry.
    /// </summary>
    Deleted,

    /// <summary>
    /// An earlier run reported the file as deleted, and only the removal of its group is left: a <c>Q</c> line of the carry. It gives no line itself, and
    /// keeps the file from being reported as indeterminate, as kept or as added.
    /// </summary>
    DeletionReported,

    /// <summary>
    /// The file is indeterminate: an <c>A</c> or a <c>D</c> line of a lost transaction, of a lost file that is not reported yet, or of a staged transaction
    /// that this run marked.
    /// </summary>
    Indeterminate,

    /// <summary>
    /// The file was resolved and kept: a <c>K</c> line of a waiting file, or a <c>D</c> line of a transaction that was rolled back after a report.
    /// </summary>
    Kept,

    /// <summary>
    /// The file was added: an <c>A</c> line of a committed transaction, or of a lost file that is read as committed.
    /// </summary>
    Added,

    /// <summary>
    /// A variant of the file changed: a touch that names the variant.
    /// </summary>
    VariantChanged,
}
