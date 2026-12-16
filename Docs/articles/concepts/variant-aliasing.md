<div class="article">

# Variant Aliasing

When a variant pipeline leaves its source unchanged, storing a second copy is wasted disk space. FulcrumFS handles that case by always writing a zero-byte *alias* marker instead of a duplicate data file, then resolving reads through the marker transparently. This article explains the aliasing model: how alias markers are written, what happens to them when their source is retired or replaced, and what an unhealthy repository would look like.

### Vocabulary

A *variant* is an additional file in a group, addressed by a variant ID. A *source* is the variant (or the main file) that another variant was produced from. An *alias* is a variant that resolves to its source's data file instead of holding its own copy.

## How Aliasing Works

The "256x256 thumbnail" pipeline applied to a 256x256 upload is the canonical case: when the image is already small enough and nothing else about it has to change, the output is the input, and writing a separate file accomplishes nothing. When no processor of a variant pipeline reports a change against its source, which includes a pipeline with no processors, the repository writes a zero-byte alias marker pointing at the source instead of a copy. There is nothing to set: every add of a variant does this, the variants declared on a main file's pipeline included. Whether anything changed is what the processors report; the content is not compared. The variant remains first-class and addressable; reads transparently return the source's bytes, and the variants it declares are produced from that same unchanged source.

> [!NOTE]
> Callers fetching an aliased variant cannot tell it apart from a real one: <xref:FulcrumFS.FileRepo.GetVariantAsync*> and <xref:FulcrumFS.FileRepo.OpenVariantAsync*> return the source's data either way. A gallery view never has to know whether a thumbnail is its own file or an alias; the URL works the same.

## Chain Compression

Aliases never point at other aliases. Every alias marker names a *real data file*: the exact file it was made from, generation included. When the static variant tree would produce an alias whose source is itself an alias, the marker is written to point straight through to the data file that the source resolves to.

This guarantees:

- **No cycles.** Alias chains cannot loop back on themselves.
- **One step to resolve.** The marker's name gives the name of the data file, so reading an alias never follows a chain.
- **A fixed target.** An alias reads the same bytes for as long as it exists, whatever later happens to its source.

## When the Source Is Retired or Replaced

Because an alias names the exact data file it was made from, retiring or replacing its source does not change what the alias reads. The source's data file stays in place for as long as an alias names it, and the repository removes it by itself once nothing names it any more. Nothing is copied, renamed or re-pointed for this.

A variant made from another one therefore keeps the content it was made from. That is usually what you want: a `"thumbnail-small"` that is an alias of `"thumbnail-medium"` keeps working after `"thumbnail-medium"` is retired. If a variant should follow its source instead, generate it again too: a replacement stores every variant that its pipeline declares, and a variant outside that pipeline is replaced with a call of its own (see [Replacing Variants](../guides/file-variants.md#replacing-variants)).

## Dangling Aliases

A *dangling alias* is an alias marker whose source data file is missing. A closely related condition is a *malformed alias* - an alias marker whose filename cannot be parsed or otherwise violates a structural invariant. Both are corruption states: they cannot occur during normal operation through the documented API and indicate external interference with the repository (e.g. a backup restore that missed files, or manual deletion of files on disk).

An alias whose data file is missing is read again before it is reported. A group that changes while it is read, as one does while a variant is added, replaced or retired, can briefly look as if an alias has no data file although nothing is wrong. A fetch then reads the variant again (a group fetch lists the group again), and only an alias that is still missing its data file, unchanged from the read before, is reported as dangling. An add reads the variants it is about to add, and its source variant, the same way.

The repository surfaces dangling aliases consistently:

- <xref:FulcrumFS.FileRepo.GetVariantAsync*> and <xref:FulcrumFS.FileRepo.OpenVariantAsync*> throw <xref:FulcrumFS.DanglingAliasException> (a subtype of <xref:FulcrumFS.RepoFileNotFoundException>) when the requested variant is a dangling alias. The exception exposes the variant ID, the source variant ID, and the source extension parsed from the marker.
- <xref:FulcrumFS.FileRepo.GetGroupAsync*> omits the dangling alias from <xref:FulcrumFS.RepoFileGroupInfo.VariantFiles> and reports it via <xref:FulcrumFS.RepoFileGroupInfo.DanglingAliases>. This keeps the invariant that every <xref:FulcrumFS.RepoFileInfo> in `VariantFiles` resolves to readable bytes, while still surfacing the corruption to callers that want to inspect or repair it.
- Adding or replacing a variant over a dangling alias self-heals: the variant is stored as if the alias were not there, and the dangling marker is removed after it.
- Every dangling alias detected fires the <xref:FulcrumFS.FileRepo.CorruptionDetected> event with a <xref:FulcrumFS.RepoCorruptionInfo> carrying <xref:FulcrumFS.RepoCorruptionKind.DanglingAlias>, the file ID, the variant ID, and a descriptive message. Malformed alias markers are silently treated as nonexistent but also fire the event with <xref:FulcrumFS.RepoCorruptionKind.MalformedAlias>. Subscribe to this event for centralized logging, alerting, or automated repair.

> [!NOTE]
> An alias whose source has been retired or replaced is *not* corruption: it still names its data file, which stays on disk while the alias names it, so fetches keep reading it. An alias that was itself retired is reported as a plain <xref:FulcrumFS.RepoFileNotFoundException> from per-variant fetches and silently omitted from group fetches, like any retired variant, and its marker is removed automatically.

## Further Reading

- [Thumbnails and Other Variants](../guides/file-variants.md) - Declaring, adding, replacing and retiring variants.
- [Repository Layout](repository-layout.md) - How alias markers and data files are named on disk.
- [Crash Recovery and Invariants](crash-recovery.md) - How an interrupted variant operation converges.

</div>
