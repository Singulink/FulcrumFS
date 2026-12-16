<div class="article">

# Repository Layout

A FulcrumFS repository is a normal directory tree. This article describes how that tree is organized, how a <xref:FulcrumFS.FileId> maps to a path, and what each kind of on-disk marker means. Understanding the layout helps when inspecting a repository in a file manager, reasoning about backups, or building a side script that walks the directory directly.

### Why the layout matters

Stored files stay browsable in standard file managers and remain compatible with backup, replication, and file-system features like compression and encryption. An operator can open the repository in Explorer to see exactly what is there, and a backup tool sees plain files, with no special database to coordinate with. The layout is also what makes crash recovery deterministic: the set of files and markers present on disk fully describes the intended state, with no sidecar index or database to fall out of sync.

> [!TIP]
> When debugging a production issue, opening the repository directory and looking at the file group for a particular <xref:FulcrumFS.FileId> is often the fastest way to see what is going on. The marker file names are designed to be human-readable for exactly this reason.

## Top-Level Structure

<!-- TODO(format-v3): v3 replaces the cleanup directory with journal/, and adds fulcrumfs.session, fulcrumfs.lastrun, touched/ and retained/; the files/ layout does not change -->

A repository base directory contains a small number of well-known entries, created and repaired by <xref:FulcrumFS.FileRepo.EnsureCreated*>:

- `fulcrumfs.info`, the info file that marks the directory as a FulcrumFS repository and records its [format version](format-versions.md).
- `fulcrumfs.lock`, a lock file that the <xref:FulcrumFS.FileRepo> instance using the repository holds open, so that only one instance uses it at a time.
- A `files` directory holding the file groups.
- A `temp` directory for in-progress processing work. Each pipeline that an add runs, for the main file or for a variant, works in a directory of its own there, named `{fileId} {n}` or `{fileId} {variantId} {n}`, where `n` is a number that no other pipeline run in the process has. The add removes its directories when it finishes, whether it succeeds or fails. A <xref:FulcrumFS.FileRepo> empties the directory when it first opens the repository, which removes what a process that ended in the middle of an operation left in it, and any working directory that its add could not remove (see [Crash Recovery and Invariants](crash-recovery.md#what-the-cleaner-does)).
- A `cleanup` directory holding the markers of operations that are in progress or waiting for the cleaner, and delete journals.

Foreign files and folders placed alongside these are left untouched. If a non-empty directory contains foreign content and is not already a repository, <xref:FulcrumFS.FileRepo.EnsureCreated*> throws rather than adopting it.

> [!CAUTION]
> Do not manually add, rename, or delete files inside a live repository directory. The library treats the on-disk markers as authoritative state; an ad-hoc edit (especially renaming a data file or removing a delete marker) can produce subtle inconsistencies that survive crashes. If you need to clean up, do it through the API.

## Format Version

<!-- TODO(format-v3): version 3 replaces the cleanup directory with the journal; update what the info file records -->

The info file records the version of the on-disk format, so that a library never misreads a repository written by a newer one. [Repository Format Versions](format-versions.md) describes each version, how to choose one and how repositories are upgraded.

## File Groups

Every <xref:FulcrumFS.FileId> owns a *file group*: a directory holding the main file plus any variants and markers as siblings. The group lives at a sharded path of the form `files/{shard}/{shard}/{file-id}/`, where the two shard levels are named after hex digits of the file ID. The shards keep any single directory from accumulating too many children, which preserves good file-system performance as a repository scales to millions of files.

How file IDs are generated is controlled by <xref:FulcrumFS.FileRepoOptions.FileIdMode>. The <xref:FulcrumFS.FileId> type itself is a GUID wrapper that can be created sequentially with <xref:FulcrumFS.FileId.CreateSequential*> or securely with <xref:FulcrumFS.FileId.CreateSecure*>, and it round-trips to and from strings and <xref:System.Guid>.

A sequential ID is a version 7 GUID with three parts: its creation time in milliseconds (see <xref:FulcrumFS.FileId.Timestamp>), a 4-bit counter of the IDs created in that millisecond, and random bits. Up to 16 IDs per millisecond therefore carry the current time, and the IDs from one <xref:FulcrumFS.FileIdGenerator> sort in the order they were created. Each repository has a generator of its own, while <xref:FulcrumFS.FileId.CreateSequential*> uses the process-wide <xref:FulcrumFS.FileIdGenerator.Shared?displayProperty=nameWithType>.

> [!NOTE]
> <xref:FulcrumFS.FileId.CreateSequential*> is the right default for files stored in a database. Its IDs are created in increasing order, so they append to a B-tree index instead of scattering across it, provided the column keeps that order. [Storing file IDs in a database](../guides/configuring-a-repository.md#storing-file-ids-in-a-database) gives the encoding to use; SQL Server's `uniqueidentifier` orders by the last six bytes and does not keep the order. Choose <xref:FulcrumFS.FileId.CreateSecure*> only when the ID is exposed in a URL that should not be guessable.

## Files and Markers

Inside a group directory the following kinds of entries can appear as siblings.

#### Data files

A data file is named `{variantId}[@{generation}].{ext}`. The main file uses a reserved `$main` sentinel as its variant ID, so a photo group typically contains a file like `$main.jpg` alongside variants such as `thumbnail.jpg`. Because normalized variant IDs cannot contain a period or an `@` and cannot equal `$main`, a caller can never collide with the main file or make a variant name ambiguous to parse.

The *generation* is a number that tells the entries of one variant ID apart when the variant is replaced, or retired and added again. The first generation, 0, is written without it, so `thumbnail.jpg` is generation 0 and `thumbnail@1.jpg` is generation 1; every other generation is written in decimal digits with no leading zero, so each generation has exactly one name. A name such as `thumbnail@0.jpg` or `thumbnail@01.jpg` is malformed. The main file has no generation. A repository of format version 2 has only generation 0, so its names are those of version 3 as they are.

Which entry of a variant counts is decided by its highest generation: of all the data files, alias markers and delete markers of a variant ID in the group, those of the highest generation present describe the variant, and those of lower generations are leftovers that a later step removes. Two entries of one variant ID in the same generation are corruption. Generations go up to 2,147,483,647; an add or a replacement that would need a higher one is refused until the variant has been retired and what is left of it has been removed.

#### Alias markers

An alias marker is a zero-byte file named `{variantId}[@{generation}].{sourceVariantId}[@{sourceGeneration}].{sourceExt}.alias`. All of its information lives in the file name, which names the exact data file that the alias resolves to, generation included (`$main` has none). An alias lets a variant resolve transparently to another variant's data file instead of storing a duplicate copy. A data file and an alias marker for the same variant ID and generation are mutually exclusive; the add path enforces this before any rename.

#### In-group delete markers

An in-group delete marker is named `{variantId}[@{generation}].del`. A retirement writes it at the highest generation of the variant, which retires the variant at once: fetch operations read it, so they report the variant missing while the data file of that generation may still linger on disk, kept by an alias that names it or by a handle that holds it open. The ID can be added again at once; the add takes the next generation, and the leftovers below it are removed as soon as nothing needs them.

#### Rebase plan markers

A rebase plan marker is named `{sourceVariantId}.{chosenVariantId}.rebase`. Only a repository that format version 2 used can hold one: version 2 promoted a variant to a data file of its own when the source of its alias was retired, and the marker pinned the variant it chose while it did. Version 3 does not promote, because the data file of a retired or replaced variant stays in place while an alias names it (see [Variant Aliasing](variant-aliasing.md#when-the-source-is-retired-or-replaced)). Nothing reads a rebase plan marker any more, and the repository removes one when it next tidies the group.

## Cleanup Directory

<!-- TODO(format-v3): the cleanup directory, its markers and the delete journals are gone in v3; describe the journal instead -->

The `cleanup` directory is flat and holds the state that the cleaner acts on. It can contain these entries:

- `{fileId}.ind` - Indeterminate marker. A transaction that adds or deletes the file holds it open until the transaction has finished; one that no transaction holds marks the file as indeterminate, for the cleaner to resolve through the resolution callback.
- `{fileId}.del` - Delete marker of a main file. The deletion has committed, and the cleaner deletes the file group once the marker is older than the delete delay. On a version 2 repository, where most deletions are recorded in delete journals, a delete marker is written when an ordinary transaction commits a single deletion (or cannot write its journal), when an immediate deletion could not complete, and by the cleaner when it resolves a file to <xref:FulcrumFS.IndeterminateResolution.Delete> with a delete delay.
- `{fileId} {variantId}.del` - Retirement hint of a variant (a space separates the two IDs), the cleaner's re-entry token for a variant retirement, described below.
- `{journalId}.staged` and `{journalId}.journal` - Delete journals, described below.
- `cleanup.lock` - Held by the cleaner during a clean pass, so that only one pass runs at a time.

#### Variant retirement hints

Separate from in-group delete markers, the cleaner uses hint files under `cleanup/{fileId} {variantId}.del` as its re-entry token. A hint without a matching in-group delete marker means nothing committed, so the cleaner simply sweeps the stray hint and leaves the variant live. This separation is central to crash recovery, covered in [Crash Recovery and Invariants](crash-recovery.md).

#### Delete journals

On a repository of [format version](format-versions.md) 2 or later, a [staged transaction](commit-model.md#staged-transactions) records its deletions in a journal file in the cleanup directory, named `cleanup/{journalId}.staged` while the transaction is staged and renamed to `cleanup/{journalId}.journal` when it commits. An ordinary transaction that commits two or more deletions in a deferred delete mode records them in a journal as well, written under the staged name when it commits and renamed to the committed name once it has been flushed to disk. A version 1 repository never contains journals. The journal ID is a version 7 GUID, so journals sort by the time they were written. A journal is a small UTF-8 text file: a header line, one lowercase file ID per line, and an `END` line with the number of IDs and a CRC-32 checksum of the ID lines. See [Delete Journals](crash-recovery.md#delete-journals) for what the cleaner does with a journal in each state.

## Further Reading

Continue with the conceptual articles that build on this layout:

- [Transactional Commit Model](commit-model.md) - How adds and deletes commit and recover.
- [Variant Aliasing](variant-aliasing.md) - Aliases and chain compression.
- [Crash Recovery and Invariants](crash-recovery.md) - The forward-only state machine and cleaner recovery rules.

</div>
