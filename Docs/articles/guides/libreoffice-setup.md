<div class="article">

# Setting Up LibreOffice

`Singulink.FulcrumFS.Documents` converts documents to PDF by running LibreOffice, which you install on the host. This page covers installing it, the fonts it needs and a container image. Once it is installed, see [Converting Documents to PDF](document-pdf-conversion.md) for configuring the library with it.

## Installing

Conversion runs LibreOffice's `soffice` executable in headless mode, so the host needs a LibreOffice installation, but no display or desktop session. LibreOffice 7 or later is recommended. Only the Writer, Calc and Impress components are used, for word processing documents, spreadsheets and presentations respectively. Each is needed only for the formats it opens.

| Platform | Install with | Directory to configure |
| --- | --- | --- |
| Windows | The installer from [libreoffice.org](https://www.libreoffice.org/download/download-libreoffice/), or `winget install --id TheDocumentFoundation.LibreOffice` | `C:\Program Files\LibreOffice\program` |
| Debian, Ubuntu | `sudo apt-get install --no-install-recommends libreoffice-writer libreoffice-calc libreoffice-impress` | `/usr/lib/libreoffice/program` |
| macOS | The installer from libreoffice.org, or `brew install --cask libreoffice` | `/Applications/LibreOffice.app/Contents/MacOS` |

On other Linux distributions, install the distribution's LibreOffice packages and configure the directory containing `soffice` (or `/usr/bin`, if the packages put a link to it there).

## Fonts

LibreOffice renders documents with the fonts installed on the host. It substitutes other fonts for any that are missing, which changes the layout of the documents that use them. Servers, and Linux containers in particular, often have few fonts installed.

Metric-compatible replacements for the most common Microsoft Office fonts keep the layout of most documents intact. On Debian and Ubuntu, they are in these packages:

| Package | Replaces |
| --- | --- |
| `fonts-liberation` | Arial, Times New Roman, Courier New |
| `fonts-crosextra-carlito` | Calibri |
| `fonts-crosextra-caladea` | Cambria |

Install any other fonts your users' documents commonly use as well.

## Containers

In a container image based on a Debian or Ubuntu .NET image, install LibreOffice in the final image, which adds several hundred megabytes to it:

```dockerfile
RUN apt-get update \
    && apt-get install -y --no-install-recommends libreoffice-writer libreoffice-calc libreoffice-impress \
       fonts-liberation fonts-crosextra-carlito fonts-crosextra-caladea \
    && rm -rf /var/lib/apt/lists/*
```

## Configuring the Library

Point the library at the directory that the table above gives for your platform, once at startup, with <xref:FulcrumFS.Documents.DocumentPdfConversionProcessor.ConfigureWithLibreOffice*>. [Configuring LibreOffice](document-pdf-conversion.md#configuring-libreoffice) shows the call and its options.

## Next Steps

Here is where to go from here:

- [Converting Documents to PDF](document-pdf-conversion.md) - Configuring the library, the conversion processor and a document upload example.

</div>
