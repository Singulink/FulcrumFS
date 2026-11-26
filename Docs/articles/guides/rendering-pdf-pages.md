<div class="article">

# Rendering PDF Pages

The `Singulink.FulcrumFS.Pdf` package renders a page of a PDF document to a PNG image. It uses the PDFium renderer, through the PDFtoImage library. The usual use is a thumbnail of the first page, stored as a variant of the PDF. This guide covers the processor, a thumbnail example and the options.

### Where it fits

<xref:FulcrumFS.Pdf.PdfImageExtractionProcessor> is a <xref:FulcrumFS.FileProcessor>, so it composes into pipelines and variants. Add `using FulcrumFS.Pdf;` alongside `using FulcrumFS;`.

| | The processor |
|---|---|
| Accepts | `.pdf` |
| Produces | A PNG image of one page |
| Validates the source | No: chain a <xref:FulcrumFS.FileFormatValidationProcessor> for <xref:FulcrumFS.FileFormat.Pdf> before it |
| Platforms | Windows, Linux and macOS, as well as iOS, Mac Catalyst and Android |

> [!NOTE]
> The PDFium renderer is not thread-safe, so rendering is serialized process-wide: only one PDF page is rendered at a time within the process, whatever the number of uploads.

## Thumbnail of the First Page

This pipeline validates a PDF upload and stores it as the main file. Its variant pipeline renders the first page and shapes the image into a JPEG thumbnail:

```csharp
// Store the validated PDF, with a JPEG thumbnail of its first page as a variant.
var pipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Pdf))
    .WithVariant("thumbnail", new FileProcessingPipeline(
        new PdfImageExtractionProcessor(new PdfImageExtractionProcessingOptions {
            MaxPixelSize = 512,                                                // render page 1 at 512 pixels on its longest edge, as PNG
        }),
        new ImageProcessor(new ImageProcessingOptions {
            Formats = [new ImageFormatMapping(ImageFormat.Png, ImageFormat.Jpeg)],   // convert the PNG to JPEG
            Resize = new ImageResizeOptions(ImageResizeMode.FitDown, 256, 256),      // and fit it into 256x256
        })));

var added = await txn.AddAsync(source, ".pdf", leaveOpen: true, pipeline);

// added.MainFile      -> the PDF
// added.VariantFiles  -> [ thumbnail (JPEG, at most 256x256) ]
```

A PDF page is vector-based, so the options do not resize an image: they decide the size at which the page is rasterized. Chain an <xref:FulcrumFS.Images.ImageProcessor> after the processor, as above, for further resizing or for another format (see [Image Processing](image-processing.md)).

The same chain renders the first page of a converted document, as [Storing an Upload with a PDF Variant](document-pdf-conversion.md#storing-an-upload-with-a-pdf-variant) shows.

## Options

Construct the processor with a <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions>. The predefined <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.Standard> options render the first page with the defaults below:

| Option | Default | What it does |
|---|---|---|
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.PageNumber> | `1` | The 1-based number of the page to render. Must be at least 1. |
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.MaxPixelSize> | `2048` | The size in pixels of the longest edge of the image, between 1 and 16384. The other edge keeps the page's aspect ratio. With <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.Dpi> set, it is a cap instead. |
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.Dpi> | `null` | Renders the page at this resolution, between 1 and 2400 dots per inch, from the page's physical size. |
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.BackgroundColor> | <xref:FulcrumFS.Pdf.PdfBackgroundColor.White?displayProperty=nameWithType> | The color behind transparent regions of the page. |
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.Password> | `null` | The password that opens a password-protected document. |
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.RenderAnnotations> | `true` | Whether annotations are rendered. |
| <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.RenderFormFields> | `true` | Whether filled form fields are rendered. |

#### Choosing the size

The two size options work together. At least one of them must be set, and the constructor of <xref:FulcrumFS.Pdf.PdfImageExtractionProcessor> throws an <xref:System.ArgumentException> when both are `null`:

```csharp
var bySize = new PdfImageExtractionProcessingOptions { MaxPixelSize = 1024 };   // the longest edge is always 1024 pixels

var byResolution = new PdfImageExtractionProcessingOptions {
    Dpi = 150,              // 150 dots per inch of the page's physical size...
    MaxPixelSize = 4096,    // ...but never more than 4096 pixels on the longest edge
};

var uncapped = new PdfImageExtractionProcessingOptions { Dpi = 150, MaxPixelSize = null };   // 150 dots per inch, however large the page
```

The cap keeps a page with large physical dimensions from producing an excessively large image.

#### When rendering fails

The processor fails the add with a <xref:FulcrumFS.FileProcessingException> when it cannot render the image:

- the document has fewer pages than <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.PageNumber>;
- the document is password-protected and the right <xref:FulcrumFS.Pdf.PdfImageExtractionProcessingOptions.Password> is not given;
- the document cannot be read or rendered, or the rendering produces no image data.

## Next Steps

Here is where to go from here:

- [Image Processing](image-processing.md) - Resizing and converting the rendered page.
- [Thumbnails and Other Variants](file-variants.md) - Producing variants when a file is added, or later.
- [Converting Documents to PDF](document-pdf-conversion.md) - PDF previews of word processing documents, spreadsheets and presentations.

</div>
