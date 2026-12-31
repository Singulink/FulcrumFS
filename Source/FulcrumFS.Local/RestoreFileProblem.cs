namespace FulcrumFS;

/// <summary>
/// Describes something that a restore found wrong with a file in the chain (see <see cref="RestoreResult.FileProblems"/>): an entry of the file's group that was
/// left out, or one that was restored and that the repository cannot read or that could not be checked.
/// </summary>
public sealed class RestoreFileProblem
{
    internal RestoreFileProblem(RestoreFileProblemKind kind, FileId fileId, string? variantId, string entryName, string message, string? otherEntryName = null)
    {
        Kind = kind;
        FileId = fileId;
        VariantId = variantId;
        EntryName = entryName;
        OtherEntryName = otherEntryName;
        Message = message;
    }

    /// <summary>
    /// Gets what is wrong.
    /// </summary>
    public RestoreFileProblemKind Kind { get; }

    /// <summary>
    /// Gets the ID of the file.
    /// </summary>
    public FileId FileId { get; }

    /// <summary>
    /// Gets the ID of the variant that is concerned, or <see langword="null"/> if it is the main file or if the entry does not say which variant it is of.
    /// </summary>
    public string? VariantId { get; }

    /// <summary>
    /// Gets the name of the entry in the group of the file. Of two entries that stand for the same thing it is the first by name.
    /// </summary>
    public string EntryName { get; }

    /// <summary>
    /// Gets the name of the second of two entries that stand for the same thing (<see cref="RestoreFileProblemKind.DuplicateEntry"/>), and <see langword="null"/>
    /// for any other problem. The chain does not record which of the two is the right one, so both were restored if both could be, and the repository can
    /// read the file or the variant once somebody has removed the other.
    /// </summary>
    public string? OtherEntryName { get; }

    /// <summary>
    /// Gets a description for a log.
    /// </summary>
    public string Message { get; }
}
