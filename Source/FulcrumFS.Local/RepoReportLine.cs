namespace FulcrumFS;

/// <summary>
/// A line of the report of a housekeeping run (see <see cref="RepoReport"/>), which is a line of its change set (the plan's 9.2).
/// </summary>
/// <param name="Kind">The kind of the line.</param>
/// <param name="FileGuid">The <see cref="FileId.Guid"/> of the file that the line is about.</param>
/// <param name="VariantId">The normalized ID of the variant that changed, for a <see cref="RepoReportLineKind.VariantChanged"/> line;
/// <see langword="null"/> for the other kinds.</param>
internal readonly record struct RepoReportLine(RepoReportLineKind Kind, Guid FileGuid, string? VariantId = null);

/// <summary>
/// The kind of a line of a report. It is the line's first character in a change set.
/// </summary>
internal enum RepoReportLineKind : byte
{
    /// <summary>
    /// The file was added.
    /// </summary>
    Added = (byte)'T',

    /// <summary>
    /// The file is indeterminate: whether the database references it is not known.
    /// </summary>
    Indeterminate = (byte)'I',

    /// <summary>
    /// The file was indeterminate, and was resolved and kept.
    /// </summary>
    Resolved = (byte)'R',

    /// <summary>
    /// The file was deleted.
    /// </summary>
    Deleted = (byte)'D',

    /// <summary>
    /// A variant of the file changed. The line can stand beside a line of any other kind for the file.
    /// </summary>
    VariantChanged = (byte)'V',
}
