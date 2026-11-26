<div class="article">

# Converting Documents to PDF

The `Singulink.FulcrumFS.Documents` package adds document to PDF conversion built on LibreOffice. It converts word processing documents, spreadsheets and presentations, such as `.docx`, `.xlsx` and `.pptx` files and their legacy and OpenDocument counterparts, to PDF. The PDF is typically stored as a variant of the original document, so that it can be previewed in a browser or archived in a stable format. This guide covers installing and configuring LibreOffice, the conversion processor, and a practical end-to-end example for a document upload endpoint.

### Where it fits

<xref:FulcrumFS.Documents.DocumentPdfConversionProcessor> is a <xref:FulcrumFS.FileProcessor>, so it composes into pipelines and variants. Add `using FulcrumFS.Documents;` alongside `using FulcrumFS;`.

> [!NOTE]
> Document conversion shells out to LibreOffice, which can take several seconds per file and can consume a significant amount of memory per process. For high-volume upload endpoints, consider generating the PDF variant from a queued background service rather than during the upload request.

## Installing LibreOffice

Conversion runs LibreOffice's `soffice` executable, so the host needs a LibreOffice installation, and the fonts that your users' documents use. [Setting Up LibreOffice](libreoffice-setup.md) covers installing it on each platform and in a container image.

## Configuring LibreOffice

Conversion requires a LibreOffice installation on the host, so you must point the library at the directory containing the `soffice` executable once at startup, before constructing any processor. Call <xref:FulcrumFS.Documents.DocumentPdfConversionProcessor.ConfigureWithLibreOffice*> with the directory and optional configuration options.

```csharp
using FulcrumFS;
using FulcrumFS.Documents;
using Singulink.IO;

// In Program.cs or your composition root.
var libreOfficeDir = DirectoryPath.ParseAbsolute(@"C:\Program Files\LibreOffice\program");
DocumentPdfConversionProcessor.ConfigureWithLibreOffice(libreOfficeDir, new() { MaxConcurrentProcesses = 2 });
```

On Windows, this is the LibreOffice `program` directory, which contains `soffice.com` and `soffice.exe`. On Linux and macOS, it is the directory that contains the `soffice` executable, such as `/usr/bin`, `/usr/lib/libreoffice/program` or `/Applications/LibreOffice.app/Contents/MacOS`.

The <xref:FulcrumFS.Documents.DocumentPdfConversionConfigurationOptions> limit how the LibreOffice processes use the machine:

| Option | Default | What it does |
|---|---|---|
| <xref:FulcrumFS.Documents.DocumentPdfConversionConfigurationOptions.MaxConcurrentProcesses> | <xref:System.Environment.ProcessorCount?displayProperty=nameWithType> | Caps how many LibreOffice processes run at once, which protects a server from being overwhelmed when many users upload documents at the same time. |
| <xref:FulcrumFS.Documents.DocumentPdfConversionConfigurationOptions.ProcessorAffinity> | No affinity | Sets the processor affinity mask of the LibreOffice processes (see <xref:System.Diagnostics.Process.ProcessorAffinity?displayProperty=nameWithType>). Windows and Linux only. |
| <xref:FulcrumFS.Documents.DocumentPdfConversionConfigurationOptions.ProcessPriorityClass> | The default priority | Sets the priority class of the LibreOffice processes, for example to `BelowNormal` so that other work comes first (see <xref:System.Diagnostics.Process.PriorityClass?displayProperty=nameWithType>). |

Each conversion runs in an isolated LibreOffice user profile, so conversions can run concurrently without contending on shared state. Each process can consume a significant amount of memory, though, so consider a conservative cap on memory-constrained hosts.

> [!IMPORTANT]
> Constructing a <xref:FulcrumFS.Documents.DocumentPdfConversionProcessor> before configuring the LibreOffice path throws, so a misconfigured deployment fails fast at startup rather than on the first upload.

## Conversion Processor

Construct a <xref:FulcrumFS.Documents.DocumentPdfConversionProcessor> with a <xref:FulcrumFS.Documents.DocumentPdfConversionProcessingOptions>. The predefined <xref:FulcrumFS.Documents.DocumentPdfConversionProcessingOptions.Standard> options accept all the built-in word processing, spreadsheet and presentation formats:

```csharp
var processor = new DocumentPdfConversionProcessor(DocumentPdfConversionProcessingOptions.Standard);
```

To restrict the accepted source formats, initialize `SourceFormats` with the formats you want to allow. The processor's allowed file extensions are derived from the source formats, so anything else is rejected up front with a <xref:FulcrumFS.FileProcessingException>:

```csharp
// Only accept Word documents.
var processor = new DocumentPdfConversionProcessor(new() {
    SourceFormats = [FileFormat.Doc, FileFormat.Docx],
});
```

The processor does not validate the content of source files: it only converts them. When uploads cannot be trusted, chain a <xref:FulcrumFS.FileFormatValidationProcessor> before it, or validate the main file when it is added.

## Storing an Upload with a PDF Variant

The typical pattern validates the uploaded document against its declared format, stores it as the main file, and generates the PDF as a variant. Chaining a <xref:FulcrumFS.Pdf.PdfImageExtractionProcessor> and an <xref:FulcrumFS.Images.ImageProcessor> onto the converted PDF also produces a thumbnail, the same way a PDF upload usually gets one:

```csharp
// Validate that the upload really is a Word document.
var validationPipeline = new FileFormatValidationProcessor(
    new FileFormatValidationOptions(FileFormat.Doc, FileFormat.Docx)).ToPipeline();

// PDF variant with a nested 256x256 JPEG thumbnail variant rendered from it.
var pdfPipeline = new DocumentPdfConversionProcessor(DocumentPdfConversionProcessingOptions.Standard)
    .ToPipeline()
    .WithVariant("thumbnail", new FileProcessingPipeline(
        new PdfImageExtractionProcessor(new() { MaxPixelSize = 512 }),
        new ImageProcessor(new ImageProcessingOptions {
            Formats = [new ImageFormatMapping(ImageFormat.Png, ImageFormat.Jpeg)],
            Resize = new ImageResizeOptions(ImageResizeMode.FitDown, 256, 256),
        })));

await using var txn = await repo.BeginTransactionAsync();

var added = await txn.AddAsync(source, ".docx", leaveOpen: true, validationPipeline);
await repo.AddVariantAsync(added.FileId, "pdf", pdfPipeline);

// added.FileId main file -> original .docx
// "pdf" variant          -> converted PDF
// "thumbnail" variant    -> 256x256 JPEG preview of the first page

await txn.CommitAsync();
```

The application can then serve the original document for download, the PDF variant for in-browser preview, and the thumbnail for gallery tiles, with no extra processing at request time. See [Thumbnails and Other Variants](file-variants.md).

> [!TIP]
> Conversion fidelity depends on LibreOffice's import filters. Documents that rely on fonts not installed on the host are rendered with substituted fonts, so install the fonts your users' documents commonly use for best results (see [Fonts](libreoffice-setup.md#fonts)).

## Next Steps

- [Validating File Formats](file-formats.md) - Validating uploads against their declared format.
- [Thumbnails and Other Variants](file-variants.md) - Producing alternate renditions alongside the main file.
- [Processing Pipelines](processing-pipelines.md) - Routing and composing processors.

</div>
