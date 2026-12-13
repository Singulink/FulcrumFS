<div class="article">

# Thumbnails and Other Variants

A variant is an alternate rendition of a file stored in the same group: a thumbnail for a photo, a transcoded MP4 for a video upload, an optimized JPEG alongside a PNG original. This guide covers declaring variants on a pipeline so they are produced at add time, and adding variants after the fact when you need to generate a new rendition lazily or backfill an existing repository.

### Variants and the main file

A variant belongs to its main file. It is addressed by a string ID within the file group, not by a <xref:FulcrumFS.FileId> of its own, so the database never references one, and it is deleted with its main file. That is why retirement and the variant add methods sit on <xref:FulcrumFS.FileRepo> directly, and commit on their own, outside any transaction. The add methods are <xref:FulcrumFS.FileRepo.AddVariantAsync*>, <xref:FulcrumFS.FileRepo.TryAddVariantAsync*> and <xref:FulcrumFS.FileRepo.GetOrAddVariantAsync*>.

Variants are immutable, like main files. To "update" a variant, give the new content a new variant ID and retire the old one once nothing reads it; do not drop and re-add the same variant ID to swap content. [What Is in the Transactional Path](../concepts/commit-model.md#what-is-in-the-transactional-path) explains the split.

> [!IMPORTANT]
> Content that changes repeatedly does not belong in a variant. Model it as a separate main file with its own <xref:FulcrumFS.FileId> that the database tracks, so each version can be transactionally added and deleted. Variants are for stable renditions of the main file, such as thumbnails, transcodes and format conversions.

There are two ways to create variants. Both end up as addressable entries in the file group, fetched the same way:

| | Produced when the main file is added | Added later |
|---|---|---|
| How | Attach variant pipelines to the main pipeline | Call one of the variant add methods |
| Best for | Every file needs the same set of variants up front, such as a gallery that always renders thumbnails | Variants generated on demand, such as a "download as JPEG" button, or backfilling an existing repository with a new kind of variant |

## Declaring Variants on a Pipeline

Attach a variant to a pipeline or a processor with <xref:FulcrumFS.FileProcessingPipeline.WithVariant*> (or <xref:FulcrumFS.FileProcessor.WithVariant*>), giving it a variant ID and the pipeline that produces it. When the main file is added, each declared variant is generated from the main result.

<!-- TODO(format-v3): the ID of a new variant has at most 100 characters, which every add of a variant checks, for the variant and for each variant its pipeline declares; a variant that 2.x stored with a longer ID is still fetched, used as a source and retired by it -->

```csharp
// On upload, store the original image and a 256x256 thumbnail at the same time.
var pipeline = new ImageProcessor(ImageProcessingOptions.Preserve)
    .WithVariant(
        "thumbnail",
        new ImageProcessor(thumbnailOptions).ToPipeline(aliasWhenVariantSourceUnchanged: true));

var added = await txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline);

// added.MainFile      -> the original image
// added.VariantFiles  -> [ thumbnail ]
```

The declared variants are exposed through <xref:FulcrumFS.FileProcessingPipeline.Variants>, and the produced files appear in <xref:FulcrumFS.RepoFileGroupInfo.VariantFiles> on the result.

#### Aliasing identical variants

<!-- TODO(format-v3): in v3 a variant whose content equals its source is always an alias, and AliasWhenVariantSourceUnchanged goes -->

If a variant pipeline reports no changes relative to its source and the pipeline's <xref:FulcrumFS.FileProcessingPipeline.AliasWhenVariantSourceUnchanged> is `true`, the repository stores a zero-byte alias to the source instead of a duplicate. The variant remains fully addressable; reads transparently resolve to the source's bytes. This is exactly what you want for a thumbnail pipeline applied to an image that is already 256x256: there is no point storing the same bytes twice. See [Variant Aliasing](../concepts/variant-aliasing.md).

> [!TIP]
> Use descriptive variant IDs that encode their purpose, for example `"thumbnail-256"` or `"web-jpeg"`. The IDs are stable identifiers your code passes back to <xref:FulcrumFS.FileRepo.GetVariantAsync*>, so picking meaningful names up front makes call sites self-documenting and makes it easy to add new sizes later without ambiguity.

## Adding Variants Later

To add a variant to an existing file, use one of the variant add methods. Each accepts a <xref:FulcrumFS.FileId>, a new variant ID, an optional source variant ID, and a pipeline. They differ in what they do when the variant already exists:

| Method | When the variant exists | Use it when |
|---|---|---|
| <xref:FulcrumFS.FileRepo.AddVariantAsync*> | Throws <xref:System.InvalidOperationException> | Adding the variant is the whole point of the call, and a collision is a programming error. |
| <xref:FulcrumFS.FileRepo.TryAddVariantAsync*> | Returns `null` | You want to attempt the add and react to a race. |
| <xref:FulcrumFS.FileRepo.GetOrAddVariantAsync*> | Returns the existing variant | You want "ensure this variant exists", such as a lazy thumbnail generator that runs on the first request for a thumbnail and reuses it thereafter. |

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

## Retiring Variants

Retire one or more variants from a file group with <xref:FulcrumFS.FileRepo.DeleteVariantsAsync*>, passing the <xref:FulcrumFS.FileId> and the set of variant IDs to remove. Retirement is a stand-alone repository operation, not part of a <xref:FulcrumFS.FileRepoTransaction>, because the database does not reference the variants it removes.

```csharp
// The front-end no longer uses the 128px thumbnail; drop it from every photo.
var retired = await repo.DeleteVariantsAsync(photo.FileId, ["thumbnail-128"]);
```

<!-- TODO(format-v3): promotion goes in v3 (a retired file stays in place while an alias names it), a retired variant has no grace period, and RepoVariantPendingCleanupException is no longer thrown -->

The call has a few properties worth relying on:

- **Unlisted dependents are preserved.** If a variant you did *not* name was internally aliased against one you did, the system promotes a survivor to a real data file and re-points the surviving siblings at it. Nothing observable is lost: a `"thumbnail-small"` aliased against a now-retired `"thumbnail-medium"` keeps working, transparently backed by its own data file afterward.
- **Order independence.** The input is deduplicated and sorted internally, so the outcome does not depend on the order of the IDs. IDs that were never added or are already retired are silent no-ops, as is an empty list.
- **It reports what it retired.** The call returns the IDs of the variants it actually retired, normalized and in ordinal order. The silently skipped IDs are not in the list, and neither are the unlisted dependents that were preserved, so an empty list means there was nothing to retire.

> [!IMPORTANT]
> The preserve-unlisted-dependents rule is what makes retirement safe to invoke from a migration script or feature-toggle cleanup. If you only know the variant IDs *you* want to drop and not which ones internally point at them, just pass yours; anything that still depends on what you dropped quietly gets promoted to a real data file behind the scenes.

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
