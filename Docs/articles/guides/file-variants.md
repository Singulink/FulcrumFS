<div class="article">

# Thumbnails and Other Variants

A variant is an alternate rendition of a file stored in the same group: a thumbnail for a photo, a transcoded MP4 for a video upload, an optimized JPEG alongside a PNG original. This guide covers declaring variants on a pipeline so they are produced at add time, and adding variants after the fact when you need to generate a new rendition lazily or backfill an existing repository.

### Variants and the main file

A variant belongs to its main file. It is addressed by a string ID within the file group, not by a <xref:FulcrumFS.FileId> of its own, so the database never references one, and it is deleted with its main file. That is why retirement and the variant add methods sit on <xref:FulcrumFS.FileRepo> directly, and commit on their own, outside any transaction. The add methods are <xref:FulcrumFS.FileRepo.AddVariantAsync*>, <xref:FulcrumFS.FileRepo.TryAddVariantAsync*> and <xref:FulcrumFS.FileRepo.GetOrAddVariantAsync*>, and <xref:FulcrumFS.FileRepo.ReplaceVariantAsync*> generates a variant again.

Variants are immutable, like main files: a stored variant's content never changes in place. To generate a variant again, for example after changing the thumbnail size or the encoder, replace it (see [Replacing Variants](#replacing-variants)). [What Is in the Transactional Path](../concepts/commit-model.md#what-is-in-the-transactional-path) explains why variants are outside transactions.

> [!IMPORTANT]
> Content that changes on its own, rather than being generated from the main file, does not belong in a variant. Model it as a separate main file with its own <xref:FulcrumFS.FileId> that the database tracks, so each version can be transactionally added and deleted. Variants are for stable renditions of the main file, such as thumbnails, transcodes and format conversions.

There are two ways to create variants. Both end up as addressable entries in the file group, fetched the same way:

| | Produced when the main file is added | Added later |
|---|---|---|
| How | Attach variant pipelines to the main pipeline | Call one of the variant add methods |
| Best for | Every file needs the same set of variants up front, such as a gallery that always renders thumbnails | Variants generated on demand, such as a "download as JPEG" button, or backfilling an existing repository with a new kind of variant |

## Declaring Variants on a Pipeline

Attach a variant to a pipeline or a processor with <xref:FulcrumFS.FileProcessingPipeline.WithVariant*> (or <xref:FulcrumFS.FileProcessor.WithVariant*>), giving it a variant ID and the pipeline that produces it. When the main file is added, each declared variant is generated from the main result.

```csharp
// On upload, store the original image and a 256x256 thumbnail at the same time.
var pipeline = new ImageProcessor(ImageProcessingOptions.Preserve)
    .WithVariant("thumbnail", new ImageProcessor(thumbnailOptions));

var added = await txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline);

// added.MainFile      -> the original image
// added.VariantFiles  -> [ thumbnail ]
```

The declared variants are exposed through <xref:FulcrumFS.FileProcessingPipeline.Variants>, and the produced files appear in <xref:FulcrumFS.RepoFileGroupInfo.VariantFiles> on the result.

A variant ID has at most 100 characters. Every add checks this, for the variant it adds and for each variant its pipeline declares, and throws an <xref:System.ArgumentException> before it stores anything. A variant that an earlier version of FulcrumFS stored with a longer ID can still be fetched, used as a source and retired.

#### Aliasing identical variants

If a variant pipeline reports no changes relative to its source, the repository always stores a zero-byte alias to the source instead of a duplicate, and so it does for a pipeline with no processors. The variant remains fully addressable; reads transparently resolve to the source's bytes. This is exactly what you want for a thumbnail pipeline applied to an image that is already 256x256: there is no point storing the same bytes twice. See [Variant Aliasing](../concepts/variant-aliasing.md).

> [!TIP]
> Use descriptive variant IDs that encode their purpose, for example `"thumbnail-256"` or `"web-jpeg"`. The IDs are stable identifiers your code passes back to <xref:FulcrumFS.FileRepo.GetVariantAsync*>, so picking meaningful names up front makes call sites self-documenting and makes it easy to add new sizes later without ambiguity.

## Adding Variants Later

To add a variant to an existing file, use one of the variant add methods. Each accepts a <xref:FulcrumFS.FileId>, a variant ID, an optional source variant ID, and a pipeline. They differ in what they do when the variant already exists:

| Method | When the variant exists | Use it when |
|---|---|---|
| <xref:FulcrumFS.FileRepo.AddVariantAsync*> | Throws <xref:System.InvalidOperationException> | Adding the variant is the whole point of the call, and a collision is a programming error. |
| <xref:FulcrumFS.FileRepo.TryAddVariantAsync*> | Returns `null` | You want to attempt the add and react to a race. |
| <xref:FulcrumFS.FileRepo.GetOrAddVariantAsync*> | Returns the existing variant | You want "ensure this variant exists", such as a lazy thumbnail generator that runs on the first request for a thumbnail and reuses it thereafter. |
| <xref:FulcrumFS.FileRepo.ReplaceVariantAsync*> | Stores it again in place of the existing one | You want to generate the variant again. See [Replacing Variants](#replacing-variants). |

These methods sit on <xref:FulcrumFS.FileRepo> rather than on <xref:FulcrumFS.FileRepoTransaction> because a variant add does not need to participate in a database transaction: the database row already references the main file, and the variant is just additional content under that ID.

A lazy thumbnail endpoint is the canonical example:

```csharp
// "GET /api/photos/{id}/thumb" - generate the thumbnail on first request.
var thumb = await repo.GetOrAddVariantAsync(
    photo.FileId,
    variantId: "thumbnail",
    sourceVariantId: null,                                // Source = the main file.
    new ImageProcessor(thumbnailOptions));

return Results.File(thumb[0].Open(FileAccessPattern.Sequential), contentType: "image/jpeg");
```

Passing `null` for the source variant ID uses the main file as the source. Passing an existing variant ID uses that variant, resolved through any aliases to its underlying data. That is useful for chaining: a small thumbnail can be generated from a larger thumbnail rather than re-decoding the full-resolution original.

## Replacing Variants

To generate a variant again, for example after the thumbnail size or the encoder has changed, call <xref:FulcrumFS.FileRepo.ReplaceVariantAsync*>. It takes the same arguments as the add methods and stores the variant anew, whether it exists, was retired or was never added:

```csharp
// The gallery now renders 512px thumbnails; generate the thumbnail of every photo again.
foreach (var photo in await dbContext.Photos.ToListAsync())
{
    await repo.ReplaceVariantAsync(
        photo.FileId,
        variantId: "thumbnail",
        sourceVariantId: null,                            // Source = the main file.
        new ImageProcessor(newThumbnailOptions));
}
```

Do not retire a variant and add it again for this: between the two calls the variant does not exist, and a request for it in that moment fails. During a replacement, readers get the old content until the new content takes its place, and a stream that is already open keeps reading the old content to its end.

A <xref:FulcrumFS.RepoFileInfo> names the content it was fetched for, so one that you fetched just before a replacement may fail to open with a <xref:System.IO.FileNotFoundException>. In an endpoint that can run while variants are being replaced, open the variant with <xref:FulcrumFS.FileRepo.OpenVariantAsync*>, which looks it up and opens it in one step and looks again if the file was replaced in between.

A few things are worth knowing:

- **The variants its pipeline declares are replaced with it.** If the pipeline declares variants of its own, for example a small thumbnail made from the large one, each of them is stored anew too. Each variant commits on its own as it is stored, so a replacement that fails part way leaves each variant whole, old or new, and can simply be run again.
- **Other variants are left alone.** Only the variant and those its pipeline declares now are replaced. A variant that an earlier pipeline declared and the new one does not stays as it is, so retire it if it should go. A variant made from the replaced one by a call of its own also stays, and keeps the content it was made from, even when it is an alias (see [Variant Aliasing](../concepts/variant-aliasing.md#when-the-source-is-retired-or-replaced)). Replace it as well if it should follow.
- **The source cannot be one of the variants it replaces.** A replacement whose source is the variant itself, or a variant that its pipeline declares, throws an <xref:System.ArgumentException> before it does anything, since what it stores would be made from what it replaces.
- **The last one wins.** Two replacements of the same variant at once run one after the other, and the variant keeps the content of the one that ran last. The same holds for a replacement and a retirement of the variant.

## Retiring Variants

Retire one or more variants from a file group with <xref:FulcrumFS.FileRepo.DeleteVariantsAsync*>, passing the <xref:FulcrumFS.FileId> and the set of variant IDs to remove. Retirement is a stand-alone repository operation, not part of a <xref:FulcrumFS.FileRepoTransaction>, because the database does not reference the variants it removes.

```csharp
// The front-end no longer uses the 128px thumbnail; drop it from every photo.
var retired = await repo.DeleteVariantsAsync(photo.FileId, ["thumbnail-128"]);
```

The call has a few properties worth relying on:

- **It takes effect at once.** A retired variant can no longer be fetched once the call returns, while a stream that is already open keeps reading it to the end. The ID can be added again straight away, but to generate a variant again, replace it instead (see [Replacing Variants](#replacing-variants)): between a retirement and the add that follows it, the variant does not exist.
- **Unlisted dependents keep working.** If a variant you did *not* name is an alias of one you did, it keeps reading the same content: the retired variant's data file stays on disk, out of sight, for as long as an alias names it, and is removed once nothing does. A `"thumbnail-small"` that is an alias of a now-retired `"thumbnail-medium"` keeps working, with nothing copied or moved.
- **Order independence.** The input is deduplicated and sorted internally, so the outcome does not depend on the order of the IDs. IDs that were never added or are already retired are silent no-ops, as is an empty list.
- **It reports what it retired.** The call returns the IDs of the variants it actually retired, normalized and in ordinal order. The silently skipped IDs are not in the list, and neither are the unlisted dependents that keep working, so an empty list means there was nothing to retire.

> [!IMPORTANT]
> Because unlisted dependents keep working, retirement is safe to invoke from a migration script or feature-toggle cleanup. If you only know the variant IDs *you* want to drop and not which ones internally point at them, just pass yours; anything that is an alias of what you dropped keeps reading it.

Retirement only removes the listed variants. To remove the main file along with all of its variants, use the transactional <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> instead (see [Deleting Files](deleting-files.md)).

#### Retirement is not transactional

Retirement commits on its own as it runs, like the variant add methods, so it cannot be ordered with a database commit the way a main file's deletion can. An application that records variant IDs in its database must therefore tolerate a recorded variant being gone, for example by treating a <xref:FulcrumFS.RepoFileNotFoundException> from <xref:FulcrumFS.FileRepo.GetVariantAsync*> as a missing variant and regenerating it on demand with <xref:FulcrumFS.FileRepo.GetOrAddVariantAsync*>, rather than expect the retirement and its database update to commit together.

## Fetching Variants

Read a variant with <xref:FulcrumFS.FileRepo.GetVariantAsync*> or <xref:FulcrumFS.FileRepo.OpenVariantAsync*>, or enumerate all variants with <xref:FulcrumFS.FileRepo.GetGroupAsync*>. See [Fetching Files](fetching-files.md).

## Next Steps

Here is where to go from here:

- [Image Processing](image-processing.md) - Producing image variants like thumbnails.
- [Video Processing](video-processing.md) - Producing transcodes and poster frames.
- [Deleting Files](deleting-files.md) - Deleting a main file with its variants.
- [Variant Aliasing](../concepts/variant-aliasing.md) - How identical variants are stored as zero-byte aliases.

</div>
