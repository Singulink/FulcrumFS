namespace FulcrumFS.Journal;

/// <summary>
/// The temporary files of the journal: a carry, a lost file or a waiting file while it is being written. Each is created in the journal
/// directory itself under a random name, <c>{16 hex digits}.tmp</c>, and moved to where it belongs.
/// </summary>
/// <remarks>
/// The digits are the text of a new <see cref="JournalTransactionId"/>, which comes from a cryptographic random source, so a name is never used
/// twice, whichever process or instance made it. A session start and a run remove the temporary files they find
/// (<see cref="JournalListing.DeleteTemporaryFiles"/>), which are those that an interruption left.
/// </remarks>
internal static class JournalTemporaryFile
{
    /// <summary>
    /// The number of characters of the name of a temporary file.
    /// </summary>
    public const int NameLength = JournalTransactionId.Length + 4;

    private const string Extension = ".tmp";

    /// <summary>
    /// Returns <see langword="true"/> if the file name is exactly one that <see cref="GetNewFile"/> produces. A name the repository did not write
    /// is not acted on.
    /// </summary>
    public static bool IsName(ReadOnlySpan<char> fileName)
    {
        return fileName.Length is NameLength && fileName[JournalTransactionId.Length..].SequenceEqual(Extension) &&
            JournalTransactionId.TryParse(fileName[..JournalTransactionId.Length], out _);
    }

    /// <summary>
    /// Gets the path of a temporary file in a journal directory, under a name that has never been used. Nothing is created.
    /// </summary>
    public static IAbsoluteFilePath GetNewFile(IAbsoluteDirectoryPath journalDirectory)
    {
        Span<char> name = stackalloc char[NameLength];

        JournalTransactionId.Create().TryFormat(name, out _);
        Extension.CopyTo(name[JournalTransactionId.Length..]);

        return journalDirectory.CombineFile(name, PathOptions.None);
    }
}
