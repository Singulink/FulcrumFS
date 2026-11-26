<div class="article">

# Fetching Files

Once a file is committed, you read it back by its <xref:FulcrumFS.FileId>. This guide covers fetching the main file, opening streams for HTTP responses, retrieving variants such as thumbnails, and reading an entire group at once.

### Always open through the API

Fetch methods return a <xref:FulcrumFS.RepoFileInfo>. Its <xref:FulcrumFS.RepoFileInfo.Open*> method opens the file with the sharing options that the repository depends on for safe concurrent access and cleanup. Open files through <xref:FulcrumFS.RepoFileInfo.Open*> or the repository's open methods, rather than by opening <xref:FulcrumFS.RepoFileInfo.Path> directly.

<!-- TODO(format-v3): DeleteMode goes in v3; reword the deferred delete mode in this warning -->

> [!WARNING]
> Opening <xref:FulcrumFS.RepoFileInfo.Path> with `File.OpenRead` skips the repository's sharing semantics. Under the default deferred delete mode the file may be flagged for deletion while you hold it open, and an ad-hoc open will not coordinate with the cleaner. Always go through the API.

## Fetching the Main File

<xref:FulcrumFS.FileRepo.GetAsync*> returns a <xref:FulcrumFS.RepoFileInfo> describing the main file. From it you can read metadata such as <xref:FulcrumFS.RepoFileInfo.Extension> and <xref:FulcrumFS.RepoFileInfo.Length>, then open a read-only stream. This is the natural shape for an HTTP file response:

```csharp
// Handler for "GET /api/documents/{id}".
var doc = await dbContext.Documents.FindAsync(id);
var info = await repo.GetAsync(doc.FileId);

return Results.File(info.Open(FileAccessPattern.Sequential), contentType: doc.ContentType, fileDownloadName: doc.Name);
```

For a direct stream without the intermediate info object, use <xref:FulcrumFS.FileRepo.OpenAsync*>:

```csharp
await using var stream = await repo.OpenAsync(fileId, FileAccessPattern.Sequential);
```

If the file does not exist, these throw <xref:FulcrumFS.RepoFileNotFoundException>. See [Handling Errors and Failed Commits](exception-handling.md) for the recommended catch pattern.

#### Choosing the access pattern

Every open method takes a <xref:FulcrumFS.FileAccessPattern> that says how you are going to read the stream. Pass <xref:FulcrumFS.FileAccessPattern.Sequential> when the content is read from start to end, as in a download, a copy or a single processing pass. Pass <xref:FulcrumFS.FileAccessPattern.Random> when you seek within it, for example to serve byte ranges to a video player or to read an archive whose directory is at the end of the file. The pattern only tunes caching and read-ahead: the stream is seekable and returns the same content either way, so a wrong choice only affects performance.

```csharp
// Handler for "GET /api/videos/{id}". Players request byte ranges as they seek.
var info = await repo.GetAsync(video.FileId);

return Results.File(info.Open(FileAccessPattern.Random), contentType: "video/mp4", enableRangeProcessing: true);
```

## Fetching Variants

To fetch a specific variant, pass its variant ID to <xref:FulcrumFS.FileRepo.GetVariantAsync*>, or to <xref:FulcrumFS.FileRepo.OpenVariantAsync*> to open it directly. A typical use is serving a precomputed thumbnail for a gallery view:

```csharp
// Handler for "GET /api/photos/{id}/thumb".
var thumb = await repo.GetVariantAsync(photo.FileId, "thumbnail");

return Results.File(thumb.Open(FileAccessPattern.Sequential), contentType: "image/jpeg");
```

A variant can be an alias, for example when the thumbnail pipeline reported no changes because the image was already small enough. An alias resolves transparently to its source's data, so the caller never has to know whether a real file or an alias is on disk. See [Variant Aliasing](../concepts/variant-aliasing.md).

## Fetching a Whole Group

To retrieve the main file and every variant in one call, use <xref:FulcrumFS.FileRepo.GetGroupAsync*>, which returns a <xref:FulcrumFS.RepoFileGroupInfo>. This is the right call whenever the caller needs to see *which* variants exist before deciding what to do, for example:

- A request handler that picks the best available rendition for the current client (the WebP variant if present, falling back to JPEG, then the original).
- A lazy-generation pass that walks the variants for a file and produces any that are missing.
- An admin or archive view that lists or packages every rendition of a file.

```csharp
var group = await repo.GetGroupAsync(fileId);

Console.WriteLine($"Main: {group.MainFile.Extension} ({group.MainFile.Length} bytes)");

foreach (var variant in group.VariantFiles)
    Console.WriteLine($"  {variant.VariantId}: {variant.Extension} ({variant.Length} bytes)");
```

## Next Steps

- [Thumbnails and Other Variants](file-variants.md) - How variants are produced and addressed.
- [Deleting Files](deleting-files.md) - Removing files and variants.
- [Handling Errors and Failed Commits](exception-handling.md) - Handling not-found and other errors.

</div>
