# Backups and Database Restores

A repository is a directory of plain files, so ordinary backup tools can back it up. This guide covers backing up a repository, choosing the delete delay to suit your backups, and bringing the repository back in line after the application database was restored to an earlier point.

## Backing Up a Repository

<!-- TODO(format-v3): backup and restore change in v3; a plain copy of an open repository is not supported, take the backup from a volume snapshot or with the repository closed -->

There is no write-ahead log or index to replay: the set of files and markers on disk is the state of the repository (see [Crash Recovery and Invariants](../concepts/crash-recovery.md)). So a FulcrumFS repository directory is safe to copy, restore from backup, or move between machines, and a backup tool sees plain files, with no special database to coordinate with.

## Delete Delay and Your Backups

<!-- TODO(format-v3): the delete delay of CleanAsync is replaced by the removal rule, and housekeeping runs by itself; backup and restore change in v3 -->

In the deferred delete modes, a deleted file stays on disk until a cleanup pass runs after the delete delay. Two habits make sure that your backups capture it first:

- **Pick the delete delay (commonly 24 hours) to be longer than your backup interval.** That way every deleted file is captured by at least one backup before its bytes are reclaimed, so a restore can recover content a user accidentally deleted.
- **Run cleanup after scheduled backups complete,** so backups capture deleted content within its grace window before the cleaner reclaims it. A nightly backup at 02:00 followed by a cleanup pass at 03:00 is a typical pattern.

[Scheduling Cleanup](cleanup.md) covers running the cleaner, and [Choosing a Delete Mode](deleting-files.md#choosing-a-delete-mode) the delete modes.

## Restoring the Database to an Earlier Point

<!-- TODO(format-v3): enumeration takes its flags from the journal in v3, and the commit with no database commit changes; check this sweep; backup and restore change in v3 -->

<xref:FulcrumFS.FileRepo.EnumerateFilesAsync*> lists every file group in the repository as a <xref:FulcrumFS.RepoFileEntry>. It exists for two rare situations that the cleaner cannot handle on its own:

- **Recovering after a database restore.** When the application database is restored to an earlier point in time, files added after that point are still in the repository but no row references them. Their transactions committed normally, so they are not indeterminate and the cleaner has no reason to look at them.
- **Auditing.** An operator can check that the repository and the application agree: that every file in the repository is referenced by the application, and (by querying in the other direction) that every file the application references exists.

Each entry carries the <xref:FulcrumFS.RepoFileEntry.FileId>, the <xref:FulcrumFS.RepoFileEntry.CreationTimeUtc> of its file group, and two flags. <xref:FulcrumFS.RepoFileEntry.IsPendingDeletion> means the file has already been deleted and is waiting for a cleanup pass. <xref:FulcrumFS.RepoFileEntry.IsIndeterminate> means a transaction that adds or deletes it is still open or did not complete, which the resolution callback of a cleanup pass takes care of (see [Resolving Indeterminate Files](cleanup.md#resolving-indeterminate-files)). A recovery sweep leaves both kinds to the cleaner and deletes the remaining files that no row references:

```csharp
// After restoring the database to an earlier point, delete the files that no row references.
var cutoff = DateTime.UtcNow.AddHours(-1);

await foreach (var entry in repo.EnumerateFilesAsync(cancellationToken))
{
    // Leave deleted and indeterminate files to the cleaner, and skip recent files
    // whose database rows may not be committed yet.
    if (entry.IsPendingDeletion || entry.IsIndeterminate || entry.CreationTimeUtc > cutoff)
        continue;

    if (!await dbContext.Documents.AnyAsync(d => d.FileId == entry.FileId, cancellationToken))
    {
        await using var txn = await repo.BeginTransactionAsync();
        await txn.TryDeleteAsync(entry.FileId, cancellationToken);
        await txn.CommitAsync(cancellationToken);
    }
}
```

An audit runs the same loop and reports the unreferenced files instead of deleting them.

The enumeration takes no locks and does not block other repository operations. The cleanup state behind the two flags is read once when it starts, files added or deleted while it runs may or may not appear, and the order of the results is unspecified. Only well-formed file group directories are reported; anything else under the files directory is skipped.

> [!CAUTION]
> Enumerating a repository reads every one of its shard directories (up to 65,536), and a sweep like the one above also queries the database once per file. On a large repository that is a long, I/O-heavy operation. Run it deliberately when you need it, not on a schedule: routine reclamation is the cleaner's job.

<!-- TODO(format-v3): restoring the repository itself; backup and restore change in v3; say that every backup target needs a new chain after the repository was set back from an image (see BackupTargetState.Stopped); say that one unreadable manifest of an expired run stops all backups to its target, that the message in BackupTargetStatus.Failure names it, that deleting that file from the target by hand is the way out, and what that leaves behind (the remarks of Failure have it) -->

<!-- TODO(format-v3): trimming a chain that no repository looks after (FileRepoBackup.TrimChainAsync): when it is needed, closing the chain first, the time source it needs, and a table of what BackupChainTrimResult can say with what to do about each; the XML documentation of the call and its result has all of it -->

## Next Steps

Here is where to go from here:

- [Scheduling Cleanup](cleanup.md) - Running the cleaner and resolving indeterminate files.
- [Deleting Files](deleting-files.md) - The delete modes, and when deleted files are removed.
