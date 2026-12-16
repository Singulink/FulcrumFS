namespace FulcrumFS;

/// <summary>
/// Represents the result of processing a file in a <see cref="FileProcessingPipeline"/>.
/// </summary>
/// <remarks>
/// A result that says it has no changes has to have the content of the source that the processor was given. The repository relies on it and does not compare
/// the two: a variant whose processors all report no changes is stored as an alias of its source, and the result is discarded.
/// </remarks>
public sealed class FileProcessingResult
{
    internal object Result { get; }

    internal string Extension { get; }

    internal bool HasChanges { get; }

    /// <summary>
    /// Creates a new <see cref="FileProcessingResult"/> for a file result.
    /// </summary>
    /// <param name="file">The file that holds the result.</param>
    /// <param name="hasChanges"><see langword="true"/> if the result differs from the source that the processor was given; otherwise
    /// <see langword="false"/>. See the remarks of <see cref="FileProcessingResult"/>.</param>
    public static FileProcessingResult File(IAbsoluteFilePath file, bool hasChanges) => new(file, file.Extension, hasChanges);

    /// <summary>
    /// Creates a new <see cref="FileProcessingResult"/> for a stream result. Make sure you set the stream position to where you want the next processor to start
    /// reading the stream from.
    /// </summary>
    /// <param name="stream">The stream that holds the result.</param>
    /// <param name="extension">The file extension of the result, including the leading dot, or <see langword="null"/> or empty if it has none.</param>
    /// <param name="hasChanges"><see langword="true"/> if the result differs from the source that the processor was given; otherwise
    /// <see langword="false"/>. See the remarks of <see cref="FileProcessingResult"/>.</param>
    public static FileProcessingResult Stream(Stream stream, string? extension, bool hasChanges) => new(stream, extension, hasChanges);

    /// <summary>
    /// Creates a new <see cref="FileProcessingResult"/> for a file stream result. Make sure you set the stream position to where you want the next processor to
    /// start reading the stream from.
    /// </summary>
    /// <param name="stream">The file stream that holds the result. The extension of the result is that of its name.</param>
    /// <param name="hasChanges"><see langword="true"/> if the result differs from the source that the processor was given; otherwise
    /// <see langword="false"/>. See the remarks of <see cref="FileProcessingResult"/>.</param>
    public static FileProcessingResult Stream(FileStream stream, bool hasChanges)
    {
        string extension = FilePath.ParseAbsolute(stream.Name, PathOptions.None).Extension;
        return new FileProcessingResult(stream, extension, hasChanges);
    }

    private FileProcessingResult(object result, string? extension, bool hasChanges)
    {
        Result = result;
        Extension = FileExtension.Normalize(extension);
        HasChanges = hasChanges;
    }
}
