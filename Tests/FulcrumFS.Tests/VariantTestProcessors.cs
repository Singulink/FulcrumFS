#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS;

/// <summary>
/// A processor that reports no changes (passing the source through unchanged) and counts how many times it was invoked. In a variant pipeline it causes an
/// alias marker to be written for the variant.
/// </summary>
internal sealed class NoChangeCountingProcessor : FileProcessor
{
    private int _invocationCount;

    public int InvocationCount => Volatile.Read(ref _invocationCount);

    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        Interlocked.Increment(ref _invocationCount);
        var sourceFile = await context.GetSourceAsFileAsync().ConfigureAwait(false);
        return FileProcessingResult.File(sourceFile, hasChanges: false);
    }
}

/// <summary>
/// A processor that produces a changed data file by writing a fixed set of bytes to a new work file, forcing a real (non-alias) variant data file to be
/// stored.
/// </summary>
internal sealed class RewriteProcessor : FileProcessor
{
    private readonly byte[] _content;

    public RewriteProcessor(byte[]? content = null) => _content = content ?? [1, 2, 3, 4, 5];

    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        var workFile = context.GetNewWorkFile(context.Extension);
        workFile.ParentDirectory.Create();

        var stream = workFile.OpenAsyncStream(FileMode.CreateNew, FileAccess.Write, FileShare.None);

        await using (stream.ConfigureAwait(false))
            await stream.WriteAsync(_content).ConfigureAwait(false);

        return FileProcessingResult.File(workFile, hasChanges: true);
    }
}

/// <summary>
/// A processor that produces a changed data file whose content is that of its source with a fixed suffix appended, so that a test can see which source the
/// pipeline ran against.
/// </summary>
internal sealed class AppendingProcessor : FileProcessor
{
    private readonly byte[] _suffix;

    public AppendingProcessor(byte[] suffix) => _suffix = suffix;

    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        var sourceFile = await context.GetSourceAsFileAsync().ConfigureAwait(false);
        byte[] content = [.. await File.ReadAllBytesAsync(sourceFile.PathExport, context.CancellationToken).ConfigureAwait(false), .. _suffix];

        var workFile = context.GetNewWorkFile(context.Extension);
        workFile.ParentDirectory.Create();
        await File.WriteAllBytesAsync(workFile.PathExport, content, context.CancellationToken).ConfigureAwait(false);

        return FileProcessingResult.File(workFile, hasChanges: true);
    }
}

/// <summary>
/// A processor that writes fixed content to a new work file with the specified extension. One that reports no changes although it made some is wrong, but
/// lets a test see that the result of an unchanged variant is not used for anything.
/// </summary>
internal sealed class ExtensionChangingProcessor(string extension, bool hasChanges) : FileProcessor
{
    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        var workFile = context.GetNewWorkFile(extension);
        workFile.ParentDirectory.Create();
        await File.WriteAllTextAsync(workFile.PathExport, "another result", context.CancellationToken).ConfigureAwait(false);

        return FileProcessingResult.File(workFile, hasChanges);
    }
}

/// <summary>
/// A processor that reports no changes and gives its source as a stream that is open on the source's file, as the file format validation processor does
/// for a large file.
/// </summary>
internal sealed class NoChangeOpenStreamProcessor : FileProcessor
{
    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        var stream = await context.GetSourceAsSeekableStreamAsync(preferInMemory: false, maxInMemoryCopySize: 0).ConfigureAwait(false);
        return FileProcessingResult.Stream(stream, context.Extension, hasChanges: false);
    }
}

/// <summary>
/// A processor that throws <see cref="FileSourceUnchangedException"/> itself, in place of reporting through its result that it made no changes.
/// </summary>
internal sealed class UnchangedThrowingProcessor : FileProcessor
{
    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override Task<FileProcessingResult> ProcessAsync(FileProcessingContext context) => throw new FileSourceUnchangedException();
}

/// <summary>
/// A processor that runs an action and then produces a changed data file like <see cref="RewriteProcessor"/>. The action runs while the add that uses the
/// processor is between checking its variants and storing them, with its locks held, so a test can change the repository there as something that does not
/// take those locks (a cleanup pass) can.
/// </summary>
internal sealed class ActingRewriteProcessor : FileProcessor
{
    private readonly Action _action;
    private readonly byte[] _content;

    public ActingRewriteProcessor(Action action, byte[] content)
    {
        _action = action;
        _content = content;
    }

    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        _action();

        var workFile = context.GetNewWorkFile(context.Extension);
        workFile.ParentDirectory.Create();

        var stream = workFile.OpenAsyncStream(FileMode.CreateNew, FileAccess.Write, FileShare.None);

        await using (stream.ConfigureAwait(false))
            await stream.WriteAsync(_content).ConfigureAwait(false);

        return FileProcessingResult.File(workFile, hasChanges: true);
    }
}

/// <summary>
/// A processor that reports a stage display message followed by a progress fraction (passing the source through unchanged), used to test message reporting
/// through the pipeline.
/// </summary>
internal sealed class MessageReportingProcessor : FileProcessor
{
    public override IReadOnlyList<string> AllowedFileExtensions => [];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        if (context.ProgressDisplayMessageCallback is not null)
            await context.ProgressDisplayMessageCallback("Working").ConfigureAwait(false);

        if (context.ProgressCallback is not null)
            await context.ProgressCallback(0.5).ConfigureAwait(false);

        var sourceFile = await context.GetSourceAsFileAsync().ConfigureAwait(false);
        return FileProcessingResult.File(sourceFile, hasChanges: false);
    }
}

/// <summary>
/// A processor that waits until the test releases it and then passes the source through unchanged. An add that runs it holds its transaction busy for as
/// long as the test wants, which is how the tests make another call on the same transaction wait.
/// </summary>
internal sealed class GateProcessor : FileProcessor
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets a task that completes once the processor is running, which is when its add holds the transaction.
    /// </summary>
    public Task Entered => _entered.Task;

    public override IReadOnlyList<string> AllowedFileExtensions => [];

    public void Release() => _released.TrySetResult();

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        _entered.TrySetResult();
        await _released.Task.ConfigureAwait(false);

        var sourceFile = await context.GetSourceAsFileAsync().ConfigureAwait(false);
        return FileProcessingResult.File(sourceFile, hasChanges: false);
    }
}

/// <summary>
/// A processor that writes its result to a new work file in two parts and, between them, waits with the file open until the test releases it. An add that
/// runs it has its output open in the repository's temp directory for as long as the test wants, as a processor that takes long (a transcode) has.
/// </summary>
internal sealed class GatedRewriteProcessor : FileProcessor
{
    private readonly byte[] _firstPart;
    private readonly byte[] _secondPart;
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public GatedRewriteProcessor(byte[] firstPart, byte[] secondPart)
    {
        _firstPart = firstPart;
        _secondPart = secondPart;
    }

    /// <summary>
    /// Gets a task that completes once the processor has written the first part to its work file, which it holds open from then on.
    /// </summary>
    public Task Entered => _entered.Task;

    public override IReadOnlyList<string> AllowedFileExtensions => [];

    public void Release() => _released.TrySetResult();

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        var workFile = context.GetNewWorkFile(context.Extension);
        workFile.ParentDirectory.Create();

        var stream = workFile.OpenAsyncStream(FileMode.CreateNew, FileAccess.Write, FileShare.None);

        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(_firstPart).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            _entered.TrySetResult();
            await _released.Task.ConfigureAwait(false);

            await stream.WriteAsync(_secondPart).ConfigureAwait(false);
        }

        return FileProcessingResult.File(workFile, hasChanges: true);
    }
}

/// <summary>
/// Helpers for building common variant pipelines used across the variant alias and retirement tests.
/// </summary>
internal static class VariantPipelines
{
    /// <summary>
    /// Gets a variant pipeline with no processors, which produces an alias to its source because it makes no changes.
    /// </summary>
    public static FileProcessingPipeline Alias() => new();

    /// <summary>
    /// Gets a variant pipeline that produces a real data file with the specified content.
    /// </summary>
    public static FileProcessingPipeline RealData(byte[]? content = null) => new RewriteProcessor(content).ToPipeline();
}
