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

## Restoring the Repository From a Backup Target

<!-- TODO(format-v3): this section needs one before it on the backup policy and its targets, to link here; the sections above are about a repository without a policy -->

This section is for a repository with a backup policy, whose housekeeping runs write backups to a target. It puts the repository back to the point that the application database was restored to, or brings it back if it is lost.

You don't have to work out which files belong to that point. You tell FulcrumFS when the point was, and it suggests the backup run to begin at. Every file that was added or deleted since that run comes back marked as *indeterminate*. Your [resolver of indeterminate files](cleanup.md#resolving-indeterminate-files) then looks each one up in the restored database: a file that a row references is kept, and any other is deleted.

### The Steps

1. **Stop the application,** and everything else that writes to the database or the repository. Leave it stopped until the last step.
2. **Restore the database** to the point you want.
3. **Bring the backup up to date.** Open the repository in a new instance that makes no scheduled runs, run housekeeping once, and wait for the target that you restore from. Skip this if the repository is lost.
4. **Ask for the first run.**
5. **Restore into a new directory,** and look at the result.
6. **Swap the directories and start again.** Dispose the old instance, put the new directory in the place of the old one, and open it. Attach the backup policy, run housekeeping, close the old chain, and start the application.

Steps 3 to 5 in code:

```csharp
// 3. The repository options are the usual ones, but for the schedule.
options.Housekeeping = HousekeepingSchedule.Manual;
await using var repo = new FileRepo(options);

var run = await repo.RunHousekeepingAsync(cancellationToken);
var status = (await repo.WaitForTargetsAsync(targetId: "backup-disk", cancellationToken: cancellationToken)).Single();
Console.WriteLine($"{run.Outcome}, target: {status.State} {status.Failure}");

// 4. A chain is a set of backups that the target holds for the repository. The one in use has the newest run.
var chains = await FileRepoBackup.ListChainsAsync(target, repo.RepositoryId, cancellationToken).ToListAsync(cancellationToken);

BackupChainInfo chain = chains
    .Where(c => c.Failure is null && !c.IsClosed && c.Content is BackupTargetContent.AllFiles && c.AsOfRun is not null)
    .MaxBy(c => c.AsOfRun) ?? throw new InvalidOperationException("The target has no chain to restore from.");

// Write the point with its offset from UTC.
var databaseRestorePoint = new DateTimeOffset(2026, 12, 30, 14, 0, 0, TimeSpan.FromHours(-5));

var span = await FileRepoBackup.SuggestSpanAsync(target, chain, databaseRestorePoint, margin: TimeSpan.FromHours(1), cancellationToken);

if (span.Refusal is { } refusal)
    throw new InvalidOperationException($"This chain cannot serve the point: {refusal}.");

// 5. The new directory must be empty or missing.
var result = await FileRepoBackup.RestoreAsync(
    target, chain, span.FirstRun, RestoreEnd.Newest(repo), RestoreIdentity.Replace, newDirectory, cancellationToken);
```

And step 6, once the directories are swapped, with an instance that has the resolver and the backup services of the application:

```csharp
await repo.SetBackupPolicyAsync(policy, cancellationToken: cancellationToken);
await repo.RunHousekeepingAsync(cancellationToken);   // resolves the indeterminate files, and starts a new full backup
await FileRepoBackup.CloseChainAsync(target, chain, cancellationToken);
```

> [!CAUTION]
> Check the time zone of the restore point. If the point you give is later than the one the database was really restored to, files that the database references can be left out, and nothing tells you. If you aren't sure, give an earlier point or a longer margin: that only puts more files to the database.

> [!CAUTION]
> Don't use the old repository again once the restored one has taken its place. Keep its directory until you have checked the application if you like, but don't open it: both have the same repository ID.

### If the Repository Is Lost

Leave step 3 out, list the chains by the ID of the repository (or list all of them, and look at <xref:FulcrumFS.BackupChainInfo.RepositoryId>), and pass <xref:FulcrumFS.RestoreEnd.LiveRepositoryIsLost> in place of `RestoreEnd.Newest(repo)`. Files that were added after the last backup are lost with the repository.

### Trying a Restore

A restore drill doesn't need the application to be stopped. Restore a copy of the database somewhere else. Then, in the running application, call `RunHousekeepingAsync` and `WaitForTargetsAsync` on the instance that it already has: a second instance can't open the repository while the application uses it. Get the first run as in step 4, and restore the repository as <xref:FulcrumFS.RestoreIdentity.Copy> with `RestoreEnd.AtRun(span.LastRun)`. The copy gets an ID of its own, so nothing you do with it reaches the backups of the real one.

### Details

**Choosing the chain.** A target can hold several chains of one repository: a new one starts when a target is added again, when a chain is given up, and after a restore. Older ones can still be open if they couldn't be closed at the time. The chain in use is the one with the highest <xref:FulcrumFS.BackupChainInfo.AsOfRun>, which is what the code above picks. `RestoreEnd.Newest(repo)` refuses any other. For a point before the first full backup of that chain, use an older chain, closed or not, with `RestoreEnd.AtRun`. Files that were added after the last run of that chain aren't in it.

**Looking at the result.** Damage in the backups doesn't stop a restore, so look at the <xref:FulcrumFS.RestoreResult> before you swap the directories. For an undamaged chain `MissingFiles`, `FileProblems` and `Gaps` are empty and `SizeCheck` is `Passed`. Nothing was changed on the target, so you can always restore again into another directory, also with an earlier first run.

**Choosing the margin.** It covers the difference between the clock of the database server and that of the repository's machine. An hour is plenty for machines that keep their time. A longer margin is always safe: it only puts more files to the database. The suggestion rests on the times that the backup runs recorded, and where a run has no time that counts it begins earlier by itself. <xref:FulcrumFS.SuggestedRestoreSpan.RunsSteppedOver> names such runs.

**When the point is refused.** <xref:FulcrumFS.SuggestedRestoreSpan.Refusal> says why: most often the point is before the first full backup of the chain, or further back than the chain keeps deleted files. Try another chain or a later point. Don't give the restore a later first run to get around it: files that the database references could be missing, and nothing would tell you.

**When the restore is refused.** With `RestoreEnd.Newest(repo)` the restore first makes sure that the chain has everything the repository has, and says what is missing if it doesn't, and what you can do about it. Usually that is one more housekeeping run and a wait for the target. Other targets don't matter: one that is broken doesn't keep you from restoring from one that works.

**After the restore.** A restored repository has no backup policy, and attaching one starts a new chain with a full backup on every target. Until that backup is complete you can't restore from the new chain, so start it right away. The old chain can still be restored from. It is only ever cleaned up once it is closed, which is why closing it is one of the steps.

**Chains of deleted files only.** This version can't restore from a chain of a target that holds deleted files only.

<!-- TODO(format-v3): say that every backup target needs a new chain after the repository was set back from an image (see BackupTargetState.Stopped); say that one unreadable manifest of an expired run stops all backups to its target, that the message in BackupTargetStatus.Failure names it, that deleting that file from the target by hand is the way out, and what that leaves behind (the remarks of Failure have it) -->

<!-- TODO(format-v3): trimming a chain that no repository looks after (FileRepoBackup.TrimChainAsync): when it is needed, closing the chain first, the time source it needs, and a table of what BackupChainTrimResult can say with what to do about each; the XML documentation of the call and its result has all of it -->

## Next Steps

Here is where to go from here:

- [Scheduling Cleanup](cleanup.md) - Running the cleaner and resolving indeterminate files.
- [Deleting Files](deleting-files.md) - The delete modes, and when deleted files are removed.
