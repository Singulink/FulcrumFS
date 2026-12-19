using System.Collections.Immutable;
using Microsoft.IO;

namespace FulcrumFS;

/// <summary>
/// Represents a base class for processing files in a file repository.
/// </summary>
public abstract class FileProcessor : IFileProcessingPipelineProvider, IFileProcessingPipelineSelector
{
    private FileProcessingPipeline? _selfPipeline;

    /// <summary>
    /// Gets a string that can be used in progress callbacks to indicate which processor is currently running.
    /// </summary>
    /// <remarks>
    /// Must not contain a space character - by default, processors use their class name.
    /// </remarks>
    public virtual string ProcessorName => GetType().Name;

    /// <summary>
    /// Gets the file extensions that this processor allows, including the leading dot (e.g., ".jpg", ".png"), or an empty collection if all file extensions are
    /// allowed.
    /// </summary>
    public abstract IReadOnlyList<string> AllowedFileExtensions { get; }

    /// <summary>
    /// Gets the <see cref="RecyclableMemoryStreamManager"/> shared by all processors for in-memory work and result streams, so that every processing
    /// pipeline in the process draws its memory streams from a single pool.
    /// </summary>
    /// <remarks>
    /// The pool keeps at most 64 MB of free small blocks and 128 MB of free large buffers, so that it shrinks back after a burst of work instead of holding on
    /// to the most it ever handed out.
    /// </remarks>
    protected internal static RecyclableMemoryStreamManager MemoryStreamManager { get; } = new(new RecyclableMemoryStreamManager.Options {
        // Enough free blocks for about three source copies or results at once, each of which is up to 20 MB in memory.
        MaximumSmallPoolFreeBytes = 64 * 1024 * 1024,

        // Large buffers are only made when a stream is asked for one contiguous buffer, and are pooled up to 128 MB each: room for one of the largest.
        MaximumLargePoolFreeBytes = 128 * 1024 * 1024,
    });

    /// <summary>
    /// Creates a <see cref="FileProcessingPipeline"/> that contains this processor.
    /// </summary>
    /// <param name="sourceBufferingMode">The mode to use for buffering source streams to temporary repository work files.</param>
    /// <param name="unchangedMainSourceMode">
    /// What the add of a new file does when the pipeline, as its main pipeline, makes no changes to the source. See
    /// <see cref="FileProcessingPipeline.UnchangedMainSourceMode"/> for details. A variant pipeline that makes no changes is always stored as an alias of
    /// its source.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sourceBufferingMode"/> is not a defined <see cref="SourceBufferingMode"/> value, or
    /// <paramref name="unchangedMainSourceMode"/> is not a defined <see cref="UnchangedMainSourceMode"/> value.</exception>
    public FileProcessingPipeline ToPipeline(
        SourceBufferingMode sourceBufferingMode = SourceBufferingMode.Auto,
        UnchangedMainSourceMode unchangedMainSourceMode = UnchangedMainSourceMode.Store)
    {
        return new FileProcessingPipeline(this)
        {
            SourceBufferingMode = sourceBufferingMode,
            UnchangedMainSourceMode = unchangedMainSourceMode,
        };
    }

    /// <summary>
    /// Returns a new <see cref="FileProcessingPipeline"/> containing this processor with the specified variant appended. Sugar for
    /// <c>ToPipeline().WithVariant(variantId, pipeline)</c>.
    /// </summary>
    /// <param name="variantId">The variant ID. Must only contain ASCII letters, digits, hyphens and underscores. A repository of format version 3
    /// refuses to add a variant whose ID has more than 100 characters.</param>
    /// <param name="pipeline">The pipeline used to process the variant.</param>
    public FileProcessingPipeline WithVariant(string variantId, IFileProcessingPipelineProvider pipeline) => ToPipeline().WithVariant(variantId, pipeline);

    /// <inheritdoc/>
    FileProcessingPipeline IFileProcessingPipelineProvider.GetPipeline() => _selfPipeline ??= ToPipeline();

    /// <inheritdoc/>
    FileProcessingPipeline IFileProcessingPipelineSelector.GetPipeline(string extension) => _selfPipeline ??= ToPipeline();

    /// <summary>
    /// Processes the file represented by the specified <see cref="FileProcessingContext"/>.
    /// </summary>
    protected abstract Task<FileProcessingResult> ProcessAsync(FileProcessingContext context);

    internal async Task<FileProcessingResult> CallProcessAsync(FileProcessingContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (AllowedFileExtensions.Count is not 0 && !AllowedFileExtensions.Contains(context.Extension, StringComparer.Ordinal))
        {
            string allowedExtensions = string.Join(", ", AllowedFileExtensions);
            throw new FileProcessingException($"Extension '{context.Extension}' is not allowed. Allowed extensions: {allowedExtensions}");
        }

        try
        {
            return await ProcessAsync(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not FileProcessingException)
        {
            throw new FileProcessingException($"An error occurred while processing the file: {ex.Message}", ex);
        }
    }
}
