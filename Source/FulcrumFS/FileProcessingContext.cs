using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace FulcrumFS;

/// <summary>
/// Represents the context for processing a file, providing access to the source file or stream and methods to create new work files or directories.
/// </summary>
public sealed class FileProcessingContext : IAsyncDisposable
{
    private readonly IAbsoluteDirectoryPath _tempWorkingDir;

    private object? _source;
    private bool _leaveOpen;

    private int _lastWorkEntryId;

    /// <summary>
    /// Gets the file ID that is being processed in the pipeline.
    /// </summary>
    public FileId FileId { get; }

    /// <summary>
    /// Gets the variant ID of the file being processed in the pipeline, or <see langword="null"/> if the file is not a variant.
    /// </summary>
    public string? VariantId { get; }

    /// <summary>
    /// Gets the file extension of the source, including the leading dot (e.g., ".jpg", ".png"), otherwise an empty string. File extensions are always
    /// lowercase.
    /// </summary>
    public string Extension { get; private set; }

    /// <summary>
    /// Gets the cancellation token that can be used to observe cancellation requests.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Gets a value indicating whether the pipeline is at the last process step.
    /// </summary>
    public bool IsLastProcessStep { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the source has had any changes made to it during processing.
    /// </summary>
    /// <remarks>
    /// The value is <see langword="true"/> once a processor of the pipeline has returned a result that reports changes; the content is not compared with the
    /// source. An <see cref="IFileRepo"/> implementation reads it when <see cref="FileProcessingPipeline.ExecuteAsync"/> returns, and stores a variant
    /// whose pipeline made no changes as an alias of its source.
    /// </remarks>
    public bool HasChanges { get; private set; }

    /// <summary>
    /// Gets a value that represents the callback function to report the progress of the file processing operation. The callback function takes a double value
    /// representing the progress fraction (between 0.0 and 1.0) and returns a <see cref="ValueTask" /> to await.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This value is only meant to be read by the <see cref="FileProcessor"/> instances in the pipeline. It is set by the <see cref="FileProcessingPipeline" />
    /// before each processor is executed and is not intended to be used outside of this.
    /// </para>
    /// <para>
    /// Should not be called concurrently from multiple threads/tasks.
    /// </para>
    /// </remarks>
    public Func<double, ValueTask>? ProgressCallback { get; internal set; }

    /// <summary>
    /// Gets a value that represents the callback function to report an optional informative display message for the current processing stage.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The callback function takes a string (or <see langword="null"/> to clear the message) and returns a <see cref="ValueTask" /> to await. The message is
    /// combined with the most recently reported progress fraction when reported to the caller.
    /// </para>
    /// <para>
    /// This value is only meant to be read by the <see cref="FileProcessor"/> instances in the pipeline. It is set by the <see cref="FileProcessingPipeline" />
    /// before each processor is executed and is not intended to be used outside of this.
    /// </para>
    /// <para>
    /// Should not be called concurrently from multiple threads/tasks.
    /// </para>
    /// </remarks>
    public Func<string?, ValueTask>? ProgressDisplayMessageCallback { get; internal set; }

    internal bool IsSourceInMemoryOrFile => _source is IAbsoluteFilePath or MemoryStream or FileStream;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileProcessingContext"/> class whose source is the specified file.
    /// </summary>
    /// <param name="fileId">The ID of the file group the processed file belongs to.</param>
    /// <param name="variantId">The normalized ID of the variant being processed, or <see langword="null"/> if the main file is being processed.</param>
    /// <param name="tempWorkingDir">A directory reserved for this context. It does not need to exist: work files and directories are created inside it, and it
    /// is deleted with everything in it when the context is disposed.</param>
    /// <param name="sourceFile">The source file. The context reads it but does not take ownership of it.</param>
    /// <param name="cancellationToken">A token that cancels the processing.</param>
    /// <remarks>
    /// This constructor exists for <see cref="IFileRepo"/> implementations and is not meant for application code. The implementation runs a pipeline on the
    /// context with <see cref="FileProcessingPipeline.ExecuteAsync"/>, reads the result as the context's source unless the variant becomes an alias (see
    /// <see cref="HasChanges"/>), and disposes the context when it no longer needs the result.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="variantId"/> is not <see langword="null"/> or a valid normalized variant ID.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FileProcessingContext(
        FileId fileId,
        string? variantId,
        IAbsoluteDirectoryPath tempWorkingDir,
        IAbsoluteFilePath sourceFile,
        CancellationToken cancellationToken)
    {
        ThrowIfInvalidVariantId(variantId);

        FileId = fileId;
        VariantId = variantId;
        _tempWorkingDir = tempWorkingDir;

        _source = sourceFile;
        Extension = FileExtension.Normalize(sourceFile.Extension);
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileProcessingContext"/> class whose source is the specified stream.
    /// </summary>
    /// <param name="fileId">The ID of the file group the processed file belongs to.</param>
    /// <param name="variantId">The normalized ID of the variant being processed, or <see langword="null"/> if the main file is being processed.</param>
    /// <param name="tempWorkingDir">A directory reserved for this context. It does not need to exist: work files and directories are created inside it, and it
    /// is deleted with everything in it when the context is disposed.</param>
    /// <param name="stream">The source stream.</param>
    /// <param name="extension">The file extension of the source, including the leading dot, or empty if it has none.</param>
    /// <param name="leaveOpen"><see langword="true"/> to leave <paramref name="stream"/> open when the context no longer needs it; <see langword="false"/> to
    /// let the context dispose it.</param>
    /// <param name="cancellationToken">A token that cancels the processing.</param>
    /// <remarks>
    /// This constructor exists for <see cref="IFileRepo"/> implementations and is not meant for application code. The implementation runs a pipeline on the
    /// context with <see cref="FileProcessingPipeline.ExecuteAsync"/>, reads the result as the context's source unless the variant becomes an alias (see
    /// <see cref="HasChanges"/>), and disposes the context when it no longer needs the result.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="variantId"/> is not <see langword="null"/> or a valid normalized variant ID, or
    /// <paramref name="extension"/> is not a valid file extension.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FileProcessingContext(
        FileId fileId,
        string? variantId,
        IAbsoluteDirectoryPath tempWorkingDir,
        Stream stream,
        string extension,
        bool leaveOpen,
        CancellationToken cancellationToken)
    {
        ThrowIfInvalidVariantId(variantId);

        FileId = fileId;
        VariantId = variantId;
        _tempWorkingDir = tempWorkingDir;

        _source = stream;
        Extension = FileExtension.Normalize(extension);
        _leaveOpen = leaveOpen;
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Gets a new non-existent file path that can be used for any intermediate work required by a <see cref="FileProcessor"/> or to store the final result.
    /// </summary>
    /// <remarks>
    /// The file is not created automatically. Work files are automatically cleaned up after the processing pipeline completes but file processors can clean up
    /// intermediate work files earlier if they are no longer needed.
    /// </remarks>
    /// <param name="extension">The file extension to use for the work file. Must be empty for no extension or start with a dot (e.g., ".jpg", ".png").</param>
    public IAbsoluteFilePath GetNewWorkFile(string extension)
    {
        ObjectDisposedException.ThrowIf(_source is null, this);
        extension = FileExtension.Normalize(extension);
        return _tempWorkingDir.CombineFile(GetNextWorkId().ToString(CultureInfo.InvariantCulture) + extension, PathOptions.None);
    }

    /// <summary>
    /// Gets a new non-existent directory path that can be used for any intermediate work required by a <see cref="FileProcessor"/> or to store the final
    /// result.
    /// </summary>
    /// <remarks>
    /// The directory is not created automatically. Work directories are automatically cleaned up after the processing pipeline completes but file processors
    /// can clean up intermediate work directories or their contents earlier if they are no longer needed.
    /// </remarks>
    public IAbsoluteDirectoryPath GetNewWorkDirectory()
    {
        ObjectDisposedException.ThrowIf(_source is null, this);
        return _tempWorkingDir.CombineDirectory(GetNextWorkId().ToString(CultureInfo.InvariantCulture), PathOptions.None);
    }

    /// <summary>
    /// Gets a value indicating whether the specified file is located within the temporary working directory for this processing context.
    /// </summary>
    public bool IsTempWorkingFile(IAbsoluteFilePath file)
    {
        ObjectDisposedException.ThrowIf(_source is null, this);

        // A directory's display path may or may not end with a separator depending on the path library's formatting, so the comparison is made against the
        // directory path with exactly one trailing separator (which also keeps "work" from matching "work2").
        string directory = _tempWorkingDir.PathDisplay;
        char separator = _tempWorkingDir.PathFormat.Separator;

        if (directory.Length is 0 || directory[^1] != separator)
            directory += separator;

        return file.PathDisplay.Length > directory.Length && file.PathDisplay.StartsWith(directory, StringComparison.Ordinal);
    }

    /// <summary>
    /// Gets the source as an <see cref="IAbsoluteFilePath"/>.
    /// </summary>
    /// <remarks>
    /// If the source is a non-file stream, it will be copied to a new work file and returned. If the source is already an <see cref="IAbsoluteFilePath"/>, it
    /// will be returned directly.
    /// </remarks>
    public async ValueTask<IAbsoluteFilePath> GetSourceAsFileAsync()
    {
        ObjectDisposedException.ThrowIf(_source is null, this);

        if (_source is IAbsoluteFilePath sourceFile)
            return sourceFile;

        var sourceStream = (Stream)_source;

        if (sourceStream is FileStream fileStream)
        {
            // If the source is already a file stream, we can return the file path it is associated with directly.
            sourceFile = FilePath.ParseAbsolute(fileStream.Name, PathOptions.None);
        }
        else
        {
            sourceFile = GetNewWorkFile(Extension);
            sourceFile.ParentDirectory.Create();
            fileStream = sourceFile.OpenAsyncStream(FileMode.CreateNew, FileAccess.Write, FileShare.Delete);

            await using (fileStream.ConfigureAwait(false))
            {
                await sourceStream.CopyToAsync(fileStream, CancellationToken).ConfigureAwait(false);
            }
        }

        if (!_leaveOpen)
            await sourceStream.DisposeAsync().ConfigureAwait(false);

        _leaveOpen = false;

        _source = sourceFile;
        return sourceFile;
    }

    /// <summary>
    /// Gets the source as a seekable <see cref="Stream"/>.
    /// </summary>
    /// <param name="preferInMemory">If <see langword="true"/>, a memory stream will always be returned as long as the source is smaller than
    /// <paramref name="maxInMemoryCopySize"/>. If <see langword="false"/>, different stream types can be returned depending on what the source is, but it will
    /// always be a seekable stream.</param>
    /// <param name="maxInMemoryCopySize">The maximum number of bytes that will be copied from the source stream to a memory stream. If the source stream
    /// exceeds this size, it will be copied to a new work file instead.</param>
    public async ValueTask<Stream> GetSourceAsSeekableStreamAsync(bool preferInMemory, long maxInMemoryCopySize)
    {
        ObjectDisposedException.ThrowIf(_source is null, this);

        if (_source is not Stream sourceStream)
        {
            var sourceFile = (IAbsoluteFilePath)_source;
            _source = sourceStream = sourceFile.OpenAsyncStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            _leaveOpen = false;
        }

        if (sourceStream.CanSeek && (sourceStream is MemoryStream || !preferInMemory || sourceStream.Length > maxInMemoryCopySize))
            return sourceStream;

        var fallbackFile = GetNewWorkFile(Extension);
        var streamCopy = await sourceStream
            .CopyToSeekableAsync(maxInMemoryCopySize, fallbackFile, CancellationToken)
            .ConfigureAwait(false);

        if (!_leaveOpen)
            await sourceStream.DisposeAsync().ConfigureAwait(false);

        streamCopy.Position = 0;
        _source = streamCopy;
        _leaveOpen = false;
        return streamCopy;
    }

    /// <summary>
    /// Asynchronously releases the resources used by the instance, including disposing the source (if owned) and deleting the temporary working directory.
    /// </summary>
    /// <remarks>
    /// The working directory is deleted even if disposing the source throws; the exception is thrown once the deletion has been attempted. The deletion is
    /// best effort: a working directory that cannot be deleted, for example because something still has a file in it open, is left as it is.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_leaveOpen && _source is IAsyncDisposable disposable)
                await disposable.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _source = null;

            // A deletion that the operating system denies (a read-only file on Windows, a directory that cannot be written to on Unix) throws an
            // UnauthorizedIOAccessException, which is an IOException, so it is ignored like one that fails because a file is open.
            _tempWorkingDir.TryDelete(recursive: true, out _);
        }
    }

    /// <summary>
    /// Disposes the source (if owned) but keeps the temporary working directory until <see cref="DisposeAsync"/>. After this call the context can only be
    /// disposed.
    /// </summary>
    /// <remarks>
    /// This method exists for <see cref="IFileRepo"/> implementations and is not meant for application code. It is used when the context's result is not a
    /// data file but its working directory must outlive the pipeline: a source stream a processor left open on another file shares only reading and deletion,
    /// which would stop that file from being opened for the write access its flush to disk needs on Windows.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async ValueTask ReleaseSourceAsync()
    {
        if (!_leaveOpen && _source is IAsyncDisposable disposable)
            await disposable.DisposeAsync().ConfigureAwait(false);

        _source = null;
    }

    internal async Task SetResultAsync(FileProcessingResult result, bool oneStepLeft)
    {
        ObjectDisposedException.ThrowIf(_source is null, this);

        Extension = result.Extension;
        IsLastProcessStep = oneStepLeft;
        HasChanges |= result.HasChanges;

        if (_source == result.Result)
            return;

        if (!_leaveOpen && _source is IAsyncDisposable disposable)
            await disposable.DisposeAsync().ConfigureAwait(false);

        _source = result.Result;
        _leaveOpen = false;
    }

    internal async Task BufferSourceToWorkFileAsync()
    {
        ObjectDisposedException.ThrowIf(_source is null, this);

        var workFile = GetNewWorkFile(Extension);
        workFile.ParentDirectory.Create();

        if (_source is IAbsoluteFilePath sourceFile)
        {
            await sourceFile.CopyToAsync(workFile, CancellationToken).ConfigureAwait(false);
            _source = workFile;
            return;
        }

        var sourceStream = (Stream)_source;
        var workFileStream = workFile.OpenAsyncStream(FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
        await sourceStream.CopyToAsync(workFileStream, CancellationToken).ConfigureAwait(false);

        if (!_leaveOpen)
            await sourceStream.DisposeAsync().ConfigureAwait(false);

        workFileStream.Position = 0;
        _source = workFileStream;
        _leaveOpen = false;
    }

    private int GetNextWorkId() => Interlocked.Increment(ref _lastWorkEntryId);

    private static void ThrowIfInvalidVariantId(string? variantId)
    {
        if (variantId is not null && !Utilities.VariantId.IsValidAndNormalized(variantId))
            throw new ArgumentException("Variant ID must be a valid normalized variant ID.", nameof(variantId));
    }
}
