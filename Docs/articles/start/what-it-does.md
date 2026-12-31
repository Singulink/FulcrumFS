# What FulcrumFS Does

FulcrumFS stores files, such as user uploads, next to the database rows that reference them, and keeps the two consistent through crashes and failed requests. This page shows the problem it solves, what a repository is, what is guaranteed, and what the packages and the host need.

### The Problem

A file and the row that references it live in two stores, and each write can fail on its own. If you write them directly, there is always some failure that leaves one of them behind:

```csharp
await File.WriteAllBytesAsync(path, bytes);        // 1. The file is on disk.
db.Photos.Add(new Photo { Path = path });
await db.SaveChangesAsync();                       // 2. If this fails, the file is an orphan that nothing deletes.
```

Write the row first instead, and a crash between the two writes leaves a row that references a file that was never written, or never flushed to disk. FulcrumFS handles both cases: orphans from failed commits are cleaned up, and a committed row always finds its file.

## What a Repository Is

A repository is an ordinary directory tree that FulcrumFS manages. Each stored file gets a <xref:FulcrumFS.FileId>, which goes on the database row. It also gets a directory of its own, its *file group*, which holds the main file and its *variants*, such as a thumbnail that a pipeline made from it.

```text
files/
    3f/
        a1/
            0198c2e5-3fa1-7b3c-9d4e-5f60718293a4/   one file group, named after its FileId
                $main.jpg                           the main file, as uploaded and processed
                thumbnail.jpg                       a variant
```

The files stay browsable in a file manager, and work with ordinary backup, compression and encryption tools. [Repository Layout](../concepts/repository-layout.md) describes the whole tree.

## What Is Guaranteed

When your application commits its database transaction before the repository transaction, FulcrumFS guarantees that:

- Every file the database references is accessible in the repository, even after a crash or power loss.
- Every file the database no longer references is eventually deleted, so storage never leaks.

FulcrumFS needs no distributed transaction for this. It needs only that commit order and a cleanup pass that runs regularly. [Committing Safely](committing-safely.md) gives the rules, and [Transactional Commit Model](../concepts/commit-model.md) explains how they work.

## Why Not Just Store Files Directly?

A few common alternatives, and how FulcrumFS compares:

| Approach | What goes wrong | FulcrumFS |
|---|---|---|
| Blobs in the database | Blob storage inflates the database, complicates backups, and limits I/O to whatever the database driver supports. | Keeps file bytes out of the database, and gives callers a direct <xref:System.IO.FileStream> for reads and processing. |
| Files written directly, tracked in the database | Works until something fails midway: files orphan on disk when an insert rolls back, and rows reference files that were never flushed when a crash comes between the two writes. | Cleans up orphans from failed commits, and guarantees that a committed row finds its file on disk. |
| Distributed transactions (such as MSDTC or XA) | Coordinator overhead on every commit, crash-recovery state on the database that must be resolved before it can be reopened, and a hard dependency on every resource manager supporting the protocol. | Reaches the same end-to-end guarantee with a defined commit order and a periodic cleanup pass, with no coordinator and no recovery state outside normal database recovery. |

## Packages

The libraries are on NuGet. Install the ones you need:

| Package | Install it when | Powered by |
|---|---|---|
| `Singulink.FulcrumFS.Local` | The app hosts a repository on a local file system, with <xref:FulcrumFS.FileRepo>. This is what a server-side app installs, and it brings in the next two. | |
| `Singulink.FulcrumFS` | A project uses a repository only through <xref:FulcrumFS.IFileRepo>, or defines processors, and creates no local repository. It holds the interfaces, the processing pipeline and the shared types. | |
| `Singulink.FulcrumFS.Core` | A project that hosts no repository wants <xref:FulcrumFS.FileId>, the repository path helpers or <xref:FulcrumFS.FileFormat> validation, such as a desktop client that checks uploads before sending them. | |
| `Singulink.FulcrumFS.Images` | Images are resized, given thumbnails or stripped of EXIF data. | ImageSharp |
| `Singulink.FulcrumFS.Pdf` | PDF pages are rendered to images, such as thumbnails. | PDFium, through PDFtoImage |
| `Singulink.FulcrumFS.Videos` | Videos are transcoded to web-friendly formats, or given poster frames. | FFmpeg and FFprobe |
| `Singulink.FulcrumFS.Documents` | Word processing documents, spreadsheets and presentations get PDF previews. | LibreOffice |
| `Singulink.FulcrumFS.S3` | Backups are kept in a bucket of an object storage service, such as AWS S3, Cloudflare R2 or SeaweedFS. See [Setting Up an S3 Backup Target](../guides/s3-backup-target.md). | AWS SDK for .NET |

The libraries need .NET 10.0 or later.

## What the Host Needs

| Need | For | See |
|---|---|---|
| A directory on a local file system | Every repository. Network file systems are not supported. | [Where to Put the Repository](../guides/configuring-a-repository.md#where-to-put-the-repository) |
| An FFmpeg build with the libraries the package uses | `Singulink.FulcrumFS.Videos` | [Setting Up FFmpeg](../guides/ffmpeg-setup.md) |
| A LibreOffice installation and fonts | `Singulink.FulcrumFS.Documents` | [Setting Up LibreOffice](../guides/libreoffice-setup.md) |

## Next Steps

Here is where to go from here:

- [Getting Started](getting-started.md) - Install the packages and store a first file.
- [Committing Safely](committing-safely.md) - The three rules that keep files and rows in step.
