<div class="article">

# Deleting Files

Deletion in FulcrumFS is designed to be safe under concurrency and crashes. This guide covers deleting whole files inside a transaction (for example when a user deletes a document), retiring individual variants (for example dropping a thumbnail size that is no longer needed), and choosing when deletions take physical effect.

### Logical versus physical deletion

<!-- TODO(format-v3): in v3 a deleted main file is removed by the removal rule -->

A deletion becomes *logically committed* the moment its delete marker is written. For a retired variant, fetches treat it as gone from that moment. A deleted main file is different, by design: it stays readable by its <xref:FulcrumFS.FileId> until the cleaner physically removes it, so a transaction or reader that still holds the ID, or a database snapshot taken before the delete, keeps working through the grace window. The bytes are reclaimed later by the cleaner. This separation is what lets concurrent readers, backups, and crash recovery all behave correctly: a stream a client started reading just before the delete keeps working until they close it, and a backup that ran during the grace window still captures the deleted content. See [Crash Recovery and Invariants](../concepts/crash-recovery.md).

## Deleting a Whole File

Inside a transaction, <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> deletes a whole file: its main file and all its variants. Pair it with the database operation that removes the owning row, and commit the database first. A crash between the two commits then leaves at worst a logically deleted file that no row references, which the cleaner reclaims, rather than a live row that references a deleted file.

```csharp
// Handler for "DELETE /api/documents/{id}".
await using var txn = await repo.BeginTransactionAsync();
await using var dbTxn = await dbContext.Database.BeginTransactionAsync();

await txn.DeleteAsync(doc.FileId);

dbContext.Documents.Remove(doc);
await dbContext.SaveChangesAsync();
await dbTxn.CommitAsync();   // Database first.

await txn.CommitAsync();     // Repository second.
```

If the transaction is rolled back with <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> instead of committed, the deletion is abandoned and the file remains.

<!-- TODO(format-v3): in v3 a deletion is written when the transaction is staged, and disposing an unstaged transaction rolls it back -->

If the transaction is disposed without a commit or a rollback, for example because the database commit threw, the deletion is neither made nor abandoned: a later cleanup pass with a resolution callback decides from the database (see [Disposing Is Not a Rollback](../start/committing-safely.md#disposing-is-not-a-rollback)).

#### When the file may be missing

<xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> throws <xref:FulcrumFS.RepoFileNotFoundException> when the file is not there. That is deliberate: when the application believes a file exists, a missing one points to an application bug (such as a stale reference) or to a referenced file that has gone missing, and either should surface.

Deleting a file that is already pending deletion succeeds and converges: if another transaction has deleted the file and a cleanup pass has not removed it yet, the second deletion is accepted and both are carried out as one, in every delete mode and whichever kind of transaction made them. Only a file that is gone, or never existed, throws.

When a missing file is not an error for the operation, use <xref:FulcrumFS.FileRepoTransaction.TryDeleteAsync*>: it deletes the file if it exists and returns whether it did. When the file is gone it returns `false` without writing anything; a file that is pending deletion still exists, so it returns `true` and the deletions converge. The typical case is a record whose file may already be gone, for example after the database was restored from a backup taken later than the repository's, where deleting the record should still succeed:

```csharp
// Delete an attachment whose file may be missing.
await using var txn = await repo.BeginTransactionAsync();

if (!await txn.TryDeleteAsync(attachment.FileId))
    logger.LogWarning("The file {FileId} of attachment {AttachmentId} was already gone.", attachment.FileId, attachment.Id);

dbContext.Attachments.Remove(attachment);
await dbContext.SaveChangesAsync();   // Database first.

await txn.CommitAsync();              // Repository second.
```

Use <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> whenever the application believes the file exists, so that a mismatch surfaces, and <xref:FulcrumFS.FileRepoTransaction.TryDeleteAsync*> where a missing file is expected. Within a single transaction, deleting the same file a second time does nothing with either method.

#### Deleting many files at once

<!-- TODO(format-v3): staged transactions merge into the one transaction type in v3, and delete journals are replaced by the shared journal -->

When one operation deletes many files, such as removing an album with thousands of photos, use a staged transaction from <xref:FulcrumFS.FileRepo.BeginStagedTransactionAsync*>. An ordinary transaction writes and flushes a marker and holds a file handle for every file it deletes until it commits. A <xref:FulcrumFS.FileRepoStagedTransaction> records the deletions in memory and writes them all to one journal file when it is staged, so the cost no longer grows with the number of files while the database transaction is open. On a repository of [format version](../concepts/format-versions.md) 1, which has no journals, it writes a marker per file when it is staged instead, with identical behavior. It commits in two calls placed around the database commit:

```csharp
// Handler for "DELETE /api/albums/{id}".
await using var txn = await repo.BeginStagedTransactionAsync();
await using var dbTxn = await dbContext.Database.BeginTransactionAsync();

foreach (var photo in album.Photos)
    await txn.DeleteAsync(photo.FileId);

dbContext.Albums.Remove(album);
await dbContext.SaveChangesAsync();

var stage = await txn.StageAsync();   // Write the journal.
await dbTxn.CommitAsync();            // Database first.
await stage.CommitAsync();            // Repository second.
```

<xref:FulcrumFS.FileRepoStagedTransaction.DeleteAsync*> and <xref:FulcrumFS.FileRepoStagedTransaction.TryDeleteAsync*> behave like their ordinary counterparts, including the exception for a file that is not there. [Staged Transactions](../concepts/commit-model.md#staged-transactions) describes what the stage, a rollback and disposal do with the journal.

#### Deleting a file another transaction is adding

<!-- TODO(format-v3): in v3 a deletion never waits on a file another open transaction is adding, and RepoFileBusyException is no longer thrown for it -->

The row of a new file can be visible before the transaction that added the file has committed it, so another transaction can be asked to delete a file whose add is still open. On a repository of [format version](../concepts/format-versions.md) 2 or later, a staged transaction accepts such a deletion. An ordinary transaction waits up to half a second for the add and then throws a <xref:FulcrumFS.RepoFileBusyException> if the add is still open. [Concurrent Adds and Deletes](../concepts/concurrent-deletes.md) gives the exact rules.

## Retiring Variants

Remove one or more variants from a single file group with <xref:FulcrumFS.FileRepo.DeleteVariantsAsync*>, which takes a <xref:FulcrumFS.FileId> and a span of variant IDs. A common use is dropping a thumbnail size that the front-end no longer renders. The call operates on the variants of one file, so a batch migration loops over the affected files:

```csharp
// Drop the old 128px thumbnails for every photo in a batch migration.
foreach (var photo in await dbContext.Photos.ToListAsync())
    await repo.DeleteVariantsAsync(photo.FileId, ["thumbnail-128"]);   // a photo without the variant is skipped
```

This call is not part of a <xref:FulcrumFS.FileRepoTransaction>: the database does not reference variants, so the commit ordering rule applies to main-file adds and deletes, not to variants. [Retiring Variants](file-variants.md#retiring-variants) gives its rules. To generate a variant again rather than drop it, replace it instead of retiring it and adding it again (see [Replacing Variants](file-variants.md#replacing-variants)).

## Choosing a Delete Mode

<!-- TODO(format-v3): DeleteMode is replaced by the required removal rule (DeletedFileRemoval) in v3, DeferredFilesOnly has no successor, and variants have no delete mode -->

When deletions take physical effect is governed by <xref:FulcrumFS.FileRepoOptions.DeleteMode>, set at repository construction:

#### Deferred until clean (default)

<xref:FulcrumFS.DeleteMode.DeferredUntilClean> records the deletion and defers the physical removal until a cleaner pass runs past the grace period. This is the recommended mode: it lets concurrent transactions keep reading a file that is being deleted, supports crash recovery, and gives scheduled backups a window to capture files before they vanish.

In this mode and in <xref:FulcrumFS.DeleteMode.DeferredFilesOnly> mode, on a repository of [format version](../concepts/format-versions.md) 2 or later, a committing transaction records its deletions in one delete journal, flushed to disk once for all of them, when it is a staged transaction or an ordinary one that deletes two or more files. Otherwise each deleted file gets a delete marker of its own.

#### Immediate

<xref:FulcrumFS.DeleteMode.Immediate> removes files as soon as the operation completes or the containing transaction commits, with no marker and no grace period. Use it only when the deferral guarantees are not needed, for example a scratch repository used by tests or a short-lived processing cache that does not participate in backups.

> [!CAUTION]
> Immediate deletion forfeits the grace window that protects in-flight readers and backups. A concurrent stream of a file being deleted may fail mid-read, and a backup that runs after a delete will not capture the deleted bytes. Prefer the default unless you have a specific reason not to.

#### Deferred files only

<xref:FulcrumFS.DeleteMode.DeferredFilesOnly> defers main-file deletions but removes variants immediately. This is appropriate only when variants are excluded from backups (for example because they are regenerated on demand) or when force-removing variants on an offline, already-backed-up repository.

## Reclaiming Space

<!-- TODO(format-v3): CleanAsync and its delete delay are replaced by housekeeping and the removal rule in v3 -->

Deferred deletions occupy disk until a cleaner pass removes markers older than the configured delay. Schedule <xref:FulcrumFS.FileRepo.CleanAsync*> to reclaim that space, as described in [Scheduling Cleanup](cleanup.md).

Pick a delete delay longer than your backup interval, so that every deleted file is captured by a backup (see [Backups and Database Restores](backups-and-restores.md)).

## Next Steps

Here is where to go from here:

- [Scheduling Cleanup](cleanup.md) - Reclaiming deferred deletions and resolving indeterminate files.
- [Retiring Variants](file-variants.md#retiring-variants) - The variant retirement model.
- [Transactional Commit Model](../concepts/commit-model.md) - Commit ordering for deletions.

</div>
