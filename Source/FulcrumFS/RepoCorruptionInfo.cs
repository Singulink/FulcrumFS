using Singulink.Enums;

namespace FulcrumFS;

// SEAM (the version 3 FileRepo class): the summary names the repository's CorruptionDetected event in prose. It refers to the event by cref once that
// exists.

/// <summary>
/// Describes damage that a repository found, which its <c>CorruptionDetected</c> event reports: damage in the group of a file, or damage in a file of
/// the repository's journal.
/// </summary>
/// <remarks>
/// Damage in the group of a file has the ID of that file in <see cref="FileId"/>, and <see cref="JournalFilePath"/> is <see langword="null"/>. Damage
/// in a file of the journal (<see cref="RepoCorruptionKind.DamagedJournalFile"/>) has the path of that file in <see cref="JournalFilePath"/>, and
/// <see cref="FileId"/> is <see langword="null"/>: a file of the journal is not about one file of the repository.
/// </remarks>
public sealed class RepoCorruptionInfo
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoCorruptionInfo"/> class for damage in the group of a file.
    /// </summary>
    /// <param name="kind">The kind of damage.</param>
    /// <param name="fileId">The ID of the file whose group holds the damage.</param>
    /// <param name="variantId">The ID of the variant that the damage concerns, or <see langword="null"/> if it concerns no one variant.</param>
    /// <param name="message">A description of the damage for a log.</param>
    /// <param name="exception">An exception that carries further detail, or <see langword="null"/> if there is none.</param>
    /// <remarks>
    /// This constructor exists for repository implementations and is not meant for application code. The variant ID is not validated, because it
    /// can come from the damaged state being reported.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined <see cref="RepoCorruptionKind"/> value.</exception>
    /// <exception cref="ArgumentException"><paramref name="kind"/> is <see cref="RepoCorruptionKind.DamagedJournalFile"/>, which is damage in a file
    /// of the journal and not in the group of a file.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public RepoCorruptionInfo(RepoCorruptionKind kind, FileId fileId, string? variantId, string message, Exception? exception = null)
    {
        kind.ThrowIfNotDefined();

        if (kind is RepoCorruptionKind.DamagedJournalFile)
            throw new ArgumentException("Damage in a file of the journal has the path of that file and no file ID.", nameof(kind));

        Kind = kind;
        FileId = fileId;
        VariantId = variantId;
        Message = message;
        Exception = exception;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoCorruptionInfo"/> class for damage in a file of the repository's journal.
    /// </summary>
    /// <param name="kind">The kind of damage, which is <see cref="RepoCorruptionKind.DamagedJournalFile"/>.</param>
    /// <param name="journalFilePath">The path of the damaged file relative to the base directory of the repository, with <c>/</c> as the
    /// separator.</param>
    /// <param name="message">A description of the damage for a log.</param>
    /// <param name="exception">An exception that carries further detail, or <see langword="null"/> if there is none.</param>
    /// <remarks>
    /// This constructor exists for repository implementations and is not meant for application code.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined <see cref="RepoCorruptionKind"/> value.</exception>
    /// <exception cref="ArgumentException"><paramref name="kind"/> is a kind of damage in the group of a file.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public RepoCorruptionInfo(RepoCorruptionKind kind, string journalFilePath, string message, Exception? exception = null)
    {
        kind.ThrowIfNotDefined();

        if (kind is not RepoCorruptionKind.DamagedJournalFile)
            throw new ArgumentException("Damage in the group of a file has the ID of that file and no path of a journal file.", nameof(kind));

        Kind = kind;
        JournalFilePath = journalFilePath;
        Message = message;
        Exception = exception;
    }

    /// <summary>
    /// Gets the kind of damage.
    /// </summary>
    public RepoCorruptionKind Kind { get; }

    /// <summary>
    /// Gets the ID of the file whose group holds the damage, or <see langword="null"/> for damage in a file of the repository's journal.
    /// </summary>
    public FileId? FileId { get; }

    /// <summary>
    /// Gets the ID of the variant that the damage concerns, or <see langword="null"/> if it concerns the main file, if the damaged entry does not say
    /// which variant it belongs to, or if the damage is in a file of the repository's journal.
    /// </summary>
    public string? VariantId { get; }

    /// <summary>
    /// Gets the path of the damaged file of the repository's journal relative to the base directory of the repository, with <c>/</c> as the
    /// separator, such as <c>journal/0000000042.log</c>; or <see langword="null"/> for damage in the group of a file.
    /// </summary>
    public string? JournalFilePath { get; }

    /// <summary>
    /// Gets a description of the damage for a log. For damage in a file of the journal it also says what the repository did about the file.
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// Gets an exception that carries further detail, or <see langword="null"/> if there is none.
    /// </summary>
    public Exception? Exception { get; }
}
