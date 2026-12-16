<div class="article">

# Committing Safely

A file and the database row that references it are committed separately, and either commit can fail. Three rules keep the two in step without a distributed transaction. Code that breaks them still passes its tests, so they are worth learning before anything else.

<!-- TODO(format-v3): v3 changes all three rules: the database commit is passed to CommitAsync (or the transaction is staged), dispose rolls back a transaction that was not staged, and the resolver is set on the instance and housekeeping runs by itself; rewrite this page -->

## Commit the Database First

When a file belongs to a database row, commit the database transaction **first** and the repository transaction **second**:

```csharp
var added = await txn.AddAsync(source, ".pdf", leaveOpen: true, pipeline);
dbContext.Documents.Add(new Document { Id = documentId, FileId = added.FileId });   // the row references the file
await dbContext.SaveChangesAsync();

await dbTxn.CommitAsync();   // 1. Database first.
await txn.CommitAsync();     // 2. Repository second.
```

If the process crashes between the two commits, the row references a file whose repository commit had not finished. That file is still accessible, and a later cleanup pass keeps it because the row exists, so the reference is never left dangling.

Committing the repository first risks the opposite: a committed file that the database never recorded, with no clean way to tell it apart from a valid one.

> [!IMPORTANT]
> Always commit the database before the repository. This single rule is what lets FulcrumFS guarantee that every file the database references stays accessible, and that every file the database no longer references is eventually deleted. See [Transactional Commit Model](../concepts/commit-model.md) for the full rationale.

## Disposing Is Not a Rollback

When an exception skips the repository commit, the `await using` block disposes the transaction. Disposing does not roll it back: the files it added are left indeterminate and still readable, and the deletions it recorded stay on record, for a later cleanup pass to resolve. The database may have committed even though its commit call threw, for example when the connection was lost before the server's answer arrived, and a rollback would then delete a file that a committed row references.

So roll back only where you know that the database did not commit: around the work before the database commit, and never around the database commit itself.

```csharp
await using var txn = await repo.BeginTransactionAsync();
await using var dbTxn = await dbContext.Database.BeginTransactionAsync();

try
{
    var added = await txn.AddAsync(source, ".pdf", leaveOpen: true, pipeline);

    dbContext.Documents.Add(new Document { Id = documentId, FileId = added.FileId });
    await dbContext.SaveChangesAsync();
}
catch
{
    await txn.RollbackAsync();   // the database commit has not been attempted: discard the file now
    throw;
}

await dbTxn.CommitAsync();   // 1. If this throws, its outcome is unknown: no rollback, let disposal leave the file for cleanup.
await txn.CommitAsync();     // 2. Repository second.
```

> [!IMPORTANT]
> Do not call <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> in a handler that an exception from the database commit can reach. Let the transaction be disposed instead: cleanup then decides from what the database actually contains.

Rolling back is never required for correctness; it only reclaims the files at once instead of at the next cleanup pass. [When a Commit Fails](../concepts/failed-commits.md) states exactly what every outcome of a commit leaves behind.

## Cleanup Needs a Resolution Callback

The files that disposal leaves are resolved by a cleanup pass that is given a callback, which says for each file whether a row still references it:

```csharp
await repo.CleanAsync(
    TimeSpan.FromHours(24),   // the delete delay
    async fileId => await dbContext.Documents.AnyAsync(d => d.FileId == fileId)
        ? IndeterminateResolution.Keep      // a row references the file
        : IndeterminateResolution.Delete);  // nothing does
```

A pass without a callback leaves those files exactly as they are. So a repository that is never cleaned with a callback keeps the files of every request that failed before its commit, and never carries out the deletions of such a request either. Schedule the pass, as [Scheduling Cleanup](../guides/cleanup.md#scheduling) shows.

## Variants Are Outside the Transaction

A variant, such as a thumbnail, belongs to its main file and is not referenced by the database, so the methods that add, replace or retire variants later sit on <xref:FulcrumFS.FileRepo> and commit on their own. Variants that a pipeline produces while the main file is added are part of that add and share its transaction (see [Thumbnails and Other Variants](../guides/file-variants.md)).

## Next Steps

Here is where to go from here:

- [Before You Go Live](before-going-live.md) - What to check before a repository goes into production.
- [Adding and Committing Files](../guides/adding-files.md) - Transactions, commits and rollbacks in detail.
- [Scheduling Cleanup](../guides/cleanup.md) - Running the cleaner with a resolution callback.

</div>
