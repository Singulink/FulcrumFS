namespace FulcrumFS.Backup;

/// <summary>
/// What a change set and a manifest have in common (see <see cref="ChangeSetFormat"/> and <see cref="ManifestFormat"/>): text (ASCII, LF line endings) with a
/// title that ends with the version of the format, a header of <c>name value</c> lines in a fixed order, one line for each file or variant in a strict
/// order, and a trailer. A manifest has one more <c>name value</c> line right before the trailer.
/// </summary>
/// <remarks>
/// <para>
/// <b>The trailer</b> is <c>END {count} {crc32c}</c>: the number of lines about a file or a variant in decimal, and the CRC-32C of every byte before
/// the trailer, the title and the <c>name value</c> lines included, as eight lowercase hex digits. Nothing follows its line feed. A file without a trailer
/// was not written to its end.</para>
/// <para>
/// <b>Reading is strict:</b> a file has exactly the bytes that a writer gives for its content, and anything else is refused.</para>
/// <para>
/// <b>So nothing can be added within a version.</b> The formats have no way to say that an older version may read a file that has something new, as the
/// <c>key=value</c> files have (see <see cref="BackupKeyReader"/>). Every addition, a kind of line or a header line included, is a new version of the format,
/// which the versions before it refuse.</para>
/// </remarks>
internal static class BackupLineFormat
{
    /// <summary>
    /// The most bytes a line can have, with its line feed. The longest that is written names a variant and has about 260.
    /// </summary>
    public const int MaxLineLength = 512;

    /// <summary>
    /// The size of the buffer of a reader and a writer unless another is asked for: 64 KB.
    /// </summary>
    public const int DefaultBufferSize = 64 * 1024;

    /// <summary>
    /// The smallest buffer that a reader and a writer work with, which holds any line and any header.
    /// </summary>
    public const int MinBufferSize = 2 * MaxLineLength;

    /// <summary>
    /// The version of both formats that this library writes and the only one it reads.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// The text that stands for no predecessor.
    /// </summary>
    public const string NoPrevious = "none";

    private const string NotValidated = "no";
    private const string ValidatedByReferenceSource = "yes reference-source";
    private const string ValidatedBySystemClock = "yes system-clock";

    /// <summary>
    /// Returns the header line that names the predecessor, with its line feed.
    /// </summary>
    public static string GetPreviousLine(ChangeSetReference? previous) => $"previous {previous?.ToString() ?? NoPrevious}\n";

    /// <summary>
    /// Returns the four header lines of the times of a run, each with its line feed.
    /// </summary>
    public static string GetTimesLines(BackupRunTimes times)
    {
        string validated = times.ValidatedBy switch
        {
            null => NotValidated,
            BackupTimeValidation.ReferenceSource => ValidatedByReferenceSource,
            _ => ValidatedBySystemClock,
        };

        return $"read-from {BackupTime.ToText(times.ReadFrom)}\nread-to {BackupTime.ToText(times.ReadTo)}\n" +
            $"sealed-at {BackupTime.ToText(times.SealedAt)}\ntime-validated {validated}\n";
    }

    /// <summary>
    /// Parses the value of a header line that names the predecessor: a reference, or <see langword="null"/> for <see cref="NoPrevious"/>.
    /// </summary>
    public static bool TryParsePrevious(ReadOnlySpan<char> s, out ChangeSetReference? previous)
    {
        previous = null;

        if (s.SequenceEqual(NoPrevious))
            return true;

        if (!ChangeSetReference.TryParse(s, out var reference))
            return false;

        previous = reference;
        return true;
    }

    /// <summary>
    /// Parses the value of the header line that says whether the times were validated, and against what.
    /// </summary>
    public static bool TryParseValidatedBy(ReadOnlySpan<char> s, out BackupTimeValidation? validatedBy)
    {
        validatedBy = s switch
        {
            ValidatedByReferenceSource => BackupTimeValidation.ReferenceSource,
            ValidatedBySystemClock => BackupTimeValidation.SystemClock,
            _ => null,
        };

        return validatedBy is not null || s.SequenceEqual(NotValidated);
    }
}
