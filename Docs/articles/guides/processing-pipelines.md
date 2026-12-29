# Processing Pipelines

A processing pipeline decides what happens to a source as it is added: validate it, transform it, leave it untouched, or fan it out into variants. This guide covers building pipelines, routing by file type so a single upload endpoint can accept images and videos, and the property switches that control buffering and change detection.

### Building blocks

A <xref:FulcrumFS.FileProcessingPipeline> is an ordered list of <xref:FulcrumFS.FileProcessor> steps. Each processor receives a <xref:FulcrumFS.FileProcessingContext> and returns a <xref:FulcrumFS.FileProcessingResult>. A pipeline both *provides* itself (<xref:FulcrumFS.IFileProcessingPipelineProvider>) and *selects* itself (<xref:FulcrumFS.IFileProcessingPipelineSelector>), so a single pipeline can be passed straight to <xref:FulcrumFS.FileRepoTransaction.AddAsync*> without wrapping it.

## Empty Pipeline

<xref:FulcrumFS.FileProcessingPipeline.Empty> stores the source as-is with no processing. Use it when you only need durable, transactional storage and the content has already been validated or comes from a trusted source.

```csharp
// Storing a generated PDF report - already known to be a valid PDF.
var added = await txn.AddAsync(reportStream, ".pdf", leaveOpen: true, FileProcessingPipeline.Empty);
```

> [!CAUTION]
> Do not use <xref:FulcrumFS.FileProcessingPipeline.Empty> for untrusted uploads. Anything that originates from a user (or an external API) should go through a pipeline with at least a <xref:FulcrumFS.FileFormatValidationProcessor> so the bytes are confirmed to match the declared extension. See [Validating File Formats](file-formats.md).

## Building a Pipeline

Construct a pipeline from one or more processors. Processors run in order, and each one receives the previous step's output, which is what lets you chain two transformations in one pipeline. A common case is producing a compact JPEG thumbnail of a video: <xref:FulcrumFS.Videos.VideoFrameExtractionProcessor> extracts a full-resolution PNG poster frame, then <xref:FulcrumFS.Images.ImageProcessor> resizes that frame and converts it to JPEG.

```csharp
// Extract a poster frame, then resize/convert it to a 256x256 JPEG thumbnail.
var pipeline = new FileProcessingPipeline(
    new VideoFrameExtractionProcessor(VideoFrameExtractionProcessingOptions.Standard),
    new ImageProcessor(new ImageProcessingOptions {
        Formats = [new ImageFormatMapping(ImageFormat.Png, ImageFormat.Jpeg)],
        Resize = new ImageResizeOptions(ImageResizeMode.FitDown, 256, 256),
    }));
```

A single processor can also produce a pipeline directly with <xref:FulcrumFS.FileProcessor.ToPipeline*>, which is convenient when there is exactly one step:

```csharp
var pipeline = new ImageProcessor(ImageProcessingOptions.Preserve).ToPipeline();
```

## Routing by File Type

When different extensions need different handling, build a <xref:FulcrumFS.FileProcessingPipelineSelector> from several pipeline providers. It routes each source to the first provider whose leading processor declares the file's extension in <xref:FulcrumFS.FileProcessor.AllowedFileExtensions>. At most one provider may act as a catch-all default.

This is the natural shape for a media upload endpoint that accepts both images and videos:

```csharp
var selector = new FileProcessingPipelineSelector(
    new ImageProcessor(imageOptions),
    new VideoProcessor(VideoProcessingOptions.StandardizedH264AACMP4));

// The selector picks the image pipeline for .jpg/.png and the video pipeline for .mp4/.mov.
var added = await txn.AddAsync(source, leaveOpen: true, selector);
```

If no provider matches the extension and there is no default, <xref:FulcrumFS.FileProcessingPipelineSelector.GetPipeline*> throws <xref:FulcrumFS.FileProcessingException>, which the upload handler can translate into a "file type not supported" error. See [Handling Errors and Failed Commits](exception-handling.md).

## Writing a Custom Processor

Derive from <xref:FulcrumFS.FileProcessor>, declare the extensions it accepts in <xref:FulcrumFS.FileProcessor.AllowedFileExtensions>, and implement the protected `ProcessAsync` method. Return a <xref:FulcrumFS.FileProcessingResult> describing the output:

- <xref:FulcrumFS.FileProcessingResult.File*> when the output is a file on disk. Use this when the processor invokes an external tool that writes to a temp file.
- <xref:FulcrumFS.FileProcessingResult.Stream*> when the output is a stream, optionally with a new extension. Use this when the processor produces its result in memory.

This processor accepts CSV files whose first line is the header an import expects, and passes the file through unchanged:

```csharp
public sealed class CsvHeaderProcessor(string expectedHeader) : FileProcessor
{
    public override IReadOnlyList<string> AllowedFileExtensions { get; } = [".csv"];

    protected override async Task<FileProcessingResult> ProcessAsync(FileProcessingContext context)
    {
        // A seekable view of the source, in memory when it is no larger than 1 MB.
        var stream = await context.GetSourceAsSeekableStreamAsync(preferInMemory: true, maxInMemoryCopySize: 1024 * 1024);
        stream.Position = 0;

        using (var reader = new StreamReader(stream, leaveOpen: true))
        {
            if (await reader.ReadLineAsync(context.CancellationToken) != expectedHeader)
                throw new FileProcessingException("The file is not an export in the expected format.");   // rejects the add
        }

        stream.Position = 0;
        return FileProcessingResult.Stream(stream, context.Extension, hasChanges: false);   // the source, unchanged
    }
}
```

Each result carries a `hasChanges` flag. Report `false` only when the result has exactly the content of the source the step was given. The repository reads this flag once the pipeline has run: a variant whose pipeline reported no changes is stored as an alias of its source and its result is discarded, so a step that alters the content but reports `false` loses its output there. A main pipeline can be set to throw when it leaves the source unchanged. Both are described below.

The <xref:FulcrumFS.FileProcessingContext> exposes <xref:FulcrumFS.FileProcessingContext.VariantId>, <xref:FulcrumFS.FileProcessingContext.Extension>, <xref:FulcrumFS.FileProcessingContext.IsLastProcessStep>, and a <xref:FulcrumFS.FileProcessingContext.CancellationToken>. It has no file ID, because the ID of a new file is generated only once its pipeline has run.

> [!TIP]
> Custom processors are usually unnecessary because the built-in image and video processors cover most needs. Reach for one to integrate an external tool that has to take part in the same transaction as the storage step, such as a PDF flattener, an OCR step that embeds extracted text into the PDF, or a virus scanner that fails the add on detection.

## Buffering and Change Detection

A few pipeline properties tune behavior:

#### Source buffering

<xref:FulcrumFS.FileProcessingPipeline.SourceBufferingMode> controls whether the source is buffered before processing. The default is automatic, which buffers when a processor needs random access or rewinds. Override only if you know the upload stream is already seekable and want to skip the extra copy, or you want to force buffering for a forward-only source that an early processor needs to re-read.

#### Aliasing unchanged variants

A variant whose pipeline reports no changes is always stored as an alias of its source instead of a duplicate copy, and so is a variant whose pipeline has no processors. There is nothing to set: this is what makes a "256x256 thumbnail" pipeline storage-efficient when the source image is already 256x256 or smaller. Only the `hasChanges` flags count, and the content is not compared, so a step that rewrites the source and reports a change stores a file of its own even when its output matches the source byte for byte. See [Variant Aliasing](../concepts/variant-aliasing.md).

#### Rejecting unchanged main sources

On a main-file pipeline, set <xref:FulcrumFS.FileProcessingPipeline.UnchangedMainSourceMode> to <xref:FulcrumFS.UnchangedMainSourceMode.Throw> to throw <xref:FulcrumFS.FileSourceUnchangedException> when processing leaves the main source unchanged; nothing is stored then. The default, <xref:FulcrumFS.UnchangedMainSourceMode.Store>, stores the main file with the content it was given. Throwing is useful when an unchanged result points to a caller error. For example, on a re-encode endpoint, output identical to the input means that the upload was already in the target format, and the call should be rejected as a no-op rather than succeed silently. The setting has no effect on a variant pipeline.

## Next Steps

- [Validating File Formats](file-formats.md) - The format validation processor.
- [Image Processing](image-processing.md) - The image processor and its options.
- [Video Processing](video-processing.md) - The video and thumbnail processors.
- [Thumbnails and Other Variants](file-variants.md) - Attaching variant pipelines.
