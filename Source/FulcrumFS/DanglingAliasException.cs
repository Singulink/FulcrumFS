namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when a variant is an alias whose source data file is missing from the repository. This always indicates repository
/// corruption: nothing in the repository removes a data file that an alias names, and a retired variant's content stays for as long as an alias of
/// another variant resolves to it, so this state is unreachable in normal operation. A fetch does not throw it for an alias whose data file is being
/// stored at that moment: it reads the variant again, and throws only for an alias that is still without its data file, whether or not its source is
/// retired. <see cref="IRepoFileGroup.DanglingAliases"/> lists the variants of a file that are in this state. An implementation may also report them, and
/// other corruption, to whoever hosts the repository, as the local one does through its <c>CorruptionDetected</c> event.
/// </summary>
public class DanglingAliasException : RepoFileNotFoundException
{
    /// <summary>
    /// Gets the file ID of the file group containing the dangling alias.
    /// </summary>
    public FileId FileId { get; }

    /// <summary>
    /// Gets the variant ID of the dangling alias.
    /// </summary>
    public string VariantId { get; }

    /// <summary>
    /// Gets the variant ID of the alias's expected source, or <see langword="null"/> if the alias source is the main file.
    /// </summary>
    public string? SourceVariantId { get; }

    /// <summary>
    /// Gets the file extension (including the leading dot, or empty) of the alias's expected source data file.
    /// </summary>
    public string SourceExtension { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DanglingAliasException"/> class.
    /// </summary>
    public DanglingAliasException(FileId fileId, string variantId, string? sourceVariantId, string sourceExtension)
        : this(fileId, variantId, sourceVariantId, sourceExtension, BuildMessage(fileId, variantId, sourceVariantId)) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="DanglingAliasException"/> class with a specified message.
    /// </summary>
    public DanglingAliasException(FileId fileId, string variantId, string? sourceVariantId, string sourceExtension, string message)
        : base(message)
    {
        FileId = fileId;
        VariantId = variantId;
        SourceVariantId = sourceVariantId;
        SourceExtension = sourceExtension;
    }

    private static string BuildMessage(FileId fileId, string variantId, string? sourceVariantId)
    {
        string sourceDescription = sourceVariantId is null ? "main file" : $"variant '{sourceVariantId}'";
        return $"File ID '{fileId}' variant '{variantId}' is an alias whose source ({sourceDescription}) was not found.";
    }
}
