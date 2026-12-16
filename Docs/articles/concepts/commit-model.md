<div class="article">

# Transactional Commit Model

FulcrumFS gives file storage database-aligned commit semantics without requiring distributed transactions. This article explains the transaction lifecycle, the commit ordering rule that coordinates a repository with a database, and the indeterminate state that makes crash recovery safe.

### Core idea

A file almost always belongs to a row in a database: a `Photos.FileId`, a `Documents.FileId`, an attachment id on a forum post. The hard problem is keeping the file and the row consistent when either store can fail independently. The classical answer is a two-phase commit coordinator. Coordinators bring their own indeterminate states after a crash, in which an in-doubt transaction can block a database from reopening, and they require the database to take part.

FulcrumFS solves the problem differently: a strict commit ordering plus a cleanup pass that reclaims orphans. The ordering pushes any uncertainty a crash leaves behind into a shape the cleaner can resolve safely, with no coordinator and no special database support.

## Guarantees

When your application follows the commit ordering rule (commit the database first, then the repository), FulcrumFS guarantees two things, even across process crashes, power loss and unreliable file systems:

1. **Every file the database references is accessible in the repository.** A committed database row can always open its file, including one whose repository commit had not finished when a crash occurred.
2. **Every file the database no longer references is eventually deleted.** Orphaned and deleted files are reclaimed by a cleanup pass, so storage does not leak.

The rest of this article explains the mechanisms that deliver these guarantees: the commit ordering rule, the indeterminate state, and orphan reclamation.

## Transaction Lifecycle

<!-- TODO(format-v3): in v3 the database commit is passed to CommitAsync or the transaction is staged first, and disposing a transaction that was not staged rolls it back -->

A repository transaction is created with <xref:FulcrumFS.FileRepo.BeginTransactionAsync*> and represented by <xref:FulcrumFS.FileRepoTransaction>, which is an <xref:System.IAsyncDisposable>. Within it you add files with <xref:FulcrumFS.FileRepoTransaction.AddAsync*> and remove them with <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*>, then finalize with <xref:FulcrumFS.FileRepoTransaction.CommitAsync*>.

```csharp
await using var txn = await repo.BeginTransactionAsync();

var added = await txn.AddAsync(stream, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty);

await txn.CommitAsync();
```

A transaction ends with <xref:FulcrumFS.FileRepoTransaction.CommitAsync*> or with <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*>, which discards the tentatively added files and abandons the pending deletions. Disposing a transaction that was neither committed nor rolled back does not roll it back: the files it added and the files it deleted are left [indeterminate](#indeterminate-state) for the cleaner to resolve, because the transaction cannot know whether the database committed before it was disposed. See [Database Commit with an Unknown Outcome](failed-commits.md#database-commit-with-an-unknown-outcome).

## Staged Transactions

<!-- TODO(format-v3): staged transactions merge into the one transaction type in v3, and delete journals are replaced by the shared journal; rewrite this section -->

An ordinary transaction writes a marker for every file it deletes, flushes it to disk and holds it open until the transaction commits. (When it commits two or more deletions in a deferred delete mode on a repository of [format version](format-versions.md) 2 or later, it records them in one delete journal, but by then it has already written, flushed and held a marker per file.) That suits the usual handful of files, but an application transaction that deletes thousands of files (closing an account, removing a large album) would hold that many file handles and pay that many flushes while its database transaction is open. A staged transaction, created with <xref:FulcrumFS.FileRepo.BeginStagedTransactionAsync*> and represented by <xref:FulcrumFS.FileRepoStagedTransaction>, records its deletions in memory instead and writes them all to a single journal file, flushed once and held open for the whole set. On a repository of [format version](format-versions.md) 1, which has no journals, staging writes, flushes and holds a marker per deleted file instead, as an ordinary transaction does: the behavior is identical, and only the cost of staging grows with the number of files again.

A staged transaction commits in three calls instead of one:

1. <xref:FulcrumFS.FileRepoStagedTransaction.StageAsync*> writes the journal, flushes it to disk and returns a <xref:FulcrumFS.FileRepoStage>.
2. The application commits its database.
3. <xref:FulcrumFS.FileRepoStage.CommitAsync*> commits the stage, which commits the transaction.

```csharp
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

The [commit ordering rule](#commit-ordering-rule) is the same as for an ordinary transaction: the database commits first and the repository second. Staging only prepares the repository commit, so it comes before the database commit, and a failure to write the journal surfaces from <xref:FulcrumFS.FileRepoStagedTransaction.StageAsync*> while the database transaction can still be rolled back. A staged transaction has no commit method of its own; only the stage can commit it, so committing without staging cannot be written by mistake. When there is no database step between the two, <xref:FulcrumFS.FileRepoStagedTransaction.StageAndCommitAsync*> does both in one call.

Committing the stage renames the journal from staged to committed, a single atomic operation however many files it lists, and flushes the rename to disk. If that step fails, <xref:FulcrumFS.FileRepoStage.CommitAsync*> throws, no file has been committed or deleted and the call can be retried. After it, the files the transaction added are committed as in an ordinary commit: a failure to commit one is reported through <xref:FulcrumFS.FileRepo.TransactionCompletionFailed>, and the file is left for the cleaner. The deletions are committed by that step, so none of them is reported afterwards: a file that cannot be deleted at once stays recorded in the journal, and a cleanup pass deletes it. Once <xref:FulcrumFS.FileRepoStage.CommitAsync*> has started the commit the transaction is never rolled back, because the database has committed by then: if the commit failed and is not retried, disposing the transaction leaves its files for the cleaner to resolve (see [What a Failed Commit Means](failed-commits.md#what-a-failed-commit-means)).

Files added in a staged transaction are tracked per file exactly as in an ordinary transaction and are committed or rolled back together with the deletions. <xref:FulcrumFS.FileRepoStagedTransaction.RollbackAsync*> rolls everything back, before or after staging. If the process ends between staging and committing, the cleaner treats the files listed in the journal like indeterminate files and resolves them through the resolution callback. Disposing the transaction before its stage commits leaves the same state and rolls nothing back: the staged journal and the markers of the added files stay in place with nobody holding them (see [Database Commit with an Unknown Outcome](failed-commits.md#database-commit-with-an-unknown-outcome)). A transaction that is disposed before it was staged has recorded its deletions only in memory, so nothing happens to those files and they are not indeterminate; the files it added are. See [Crash Recovery and Invariants](crash-recovery.md#delete-journals) for each state a journal can be in.

> [!NOTE]
> Other operations do not consult journals, except <xref:FulcrumFS.FileRepo.EnumerateFilesAsync*>: it reports a file whose deletion is staged as indeterminate, and a file listed in a committed journal as pending deletion. Another transaction can still delete such a file, as it can any file pending deletion, and the two deletions converge. Like any deleted main file, it stays readable until the cleaner removes it.

## Commit Ordering Rule

When a file is owned by a database row, the two commits must happen in a fixed order:

1. Commit the **database** transaction first.
2. Commit the **repository** transaction second.

If the process crashes between the two, the database row references a repository file whose commit had not yet completed. This is safe: the repository keeps that file accessible exactly as if it had committed, and flags it as *indeterminate* so that a later cleanup pass can resolve it against the database. Because the owning row exists, the file is kept and the reference is never left dangling.

The reverse ordering is what would be unsafe. If the repository commits first, a crash before the database commit leaves a fully committed file that no row references. That orphan has to be reclaimed separately, and without a separate audit it cannot be told apart from a valid file. Committing the database first ensures that any uncertainty a crash leaves behind surfaces as a referenced, indeterminate file that cleanup can confirm, rather than a silently orphaned one.

> [!IMPORTANT]
> The canonical pattern is therefore: call <xref:FulcrumFS.FileRepoTransaction.AddAsync*> to obtain the <xref:FulcrumFS.FileId>, write it onto the database row, commit the database, and only then commit the repository transaction. Code that commits the repository first will *appear* to work in tests but is the unsafe configuration.

## What Is in the Transactional Path

Not everything in a repository is transactional. The split is deliberate, and understanding it makes the rest of the API shape obvious.

#### Main files are transactional

A main file's <xref:FulcrumFS.FileId> is the unit that ties the repository to the database. Main files can only be added with <xref:FulcrumFS.FileRepoTransaction.AddAsync*> and deleted with <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*>, both of which sit on <xref:FulcrumFS.FileRepoTransaction>. The commit ordering rule above applies to them precisely because they are what the database references.

Main files are also treated as **immutable** once added. There is no "replace" operation. To update the content that a database row points at, add a new main file in the same transaction that deletes the old one, and overwrite the row's <xref:FulcrumFS.FileId> column with the new ID. The result is a clean swap with full transactional guarantees, and the old file is reclaimed by cleanup.

#### Variants are not transactional

A variant is auxiliary content attached to a main file, addressed by a string ID within the file group. The database typically knows only the main file's <xref:FulcrumFS.FileId> and does not reference variants directly, so a variant add does not need to be coordinated with a database commit. That is why the variant add APIs sit on <xref:FulcrumFS.FileRepo> directly rather than on the transaction: each one commits on its own.

Variant lifetimes are bound to the main file, not the transaction:

- When a main file is deleted, all of its variants are deleted with it.
- Variants added through <xref:FulcrumFS.FileProcessingPipeline.WithVariant*> *during* an add transaction are part of that add and share the fate of the main file: they are committed with it, and discarded with it if the transaction is rolled back.
- Variants added later through the variant add APIs are committed individually as they are written.

Like main files, variants are immutable once written. To generate a variant's content again, replace it with <xref:FulcrumFS.FileRepo.ReplaceVariantAsync*>, which keeps the old content readable until the new content takes its place, rather than retire it and add it again. Content that changes on its own, rather than being generated from the main file, does not belong in a variant; it belongs in its own main file with its own transactional lifecycle. See [Thumbnails and Other Variants](../guides/file-variants.md) for the practical API.

## Indeterminate State

<!-- TODO(format-v3): in v3 a transaction that was staged when it failed becomes lost, the resolver is set on the instance, and CleanAsync is replaced by housekeeping -->

Commit and rollback are not guaranteed to be instantaneous or infallible against an unreliable file system: a transient `IOException` from antivirus interference, a storage volume that stops answering mid-write, a full disk encountered partway through. Rather than throw and leave a caller guessing whether the file is now visible or not, FulcrumFS marks affected files as *indeterminate* when a commit or rollback fails, and keeps them accessible. The files of a transaction that ended without a commit or a rollback are in the same state: after a crash, and after the transaction was disposed without either (see [Database Commit with an Unknown Outcome](failed-commits.md#database-commit-with-an-unknown-outcome)).

Failures are surfaced through the single <xref:FulcrumFS.FileRepo.TransactionCompletionFailed> event (carrying a <xref:FulcrumFS.RepoTransactionCompletionFailureInfo> that identifies the failed <xref:FulcrumFS.RepoTransactionCompletionOperation> and the underlying exception) rather than thrown automatically, because the files involved are still readable; they are simply flagged for later resolution. A handler can log, alert, or choose to throw if it wants throwing behavior.

Indeterminate files are resolved during cleanup. <xref:FulcrumFS.FileRepo.CleanAsync*> accepts a callback that decides, per <xref:FulcrumFS.FileId>, whether to <xref:FulcrumFS.IndeterminateResolution.Keep> or <xref:FulcrumFS.IndeterminateResolution.Delete> each indeterminate file. This is where a process reconciles the repository against the source of truth (typically the owning database) after a crash.

> [!TIP]
> The indeterminate state is not a failure mode you need to handle in every request. It is a rare backstop for the worst case. In practice, the resolution callback is the same query the application would use to check whether a row exists, and the cleaner runs it for the small number of indeterminate files cleanup encounters.

## Orphan Reclamation

<!-- TODO(format-v3): CleanAsync is replaced by housekeeping that runs by itself in v3 -->

Because the commit ordering rule can intentionally leave orphans, and a transaction that is disposed without a commit leaves its files for the cleaner rather than guess whether the database committed, the repository expects a cleanup pass with a resolution callback to run periodically. <xref:FulcrumFS.FileRepo.CleanAsync*> removes deferred deletions whose grace period has elapsed, sweeps stray markers, and resolves indeterminate files via the supplied callback. See [Scheduling Cleanup](../guides/cleanup.md) for how to schedule and configure it.

## Further Reading

- [Adding and Committing Files](../guides/adding-files.md) - The practical add and rollback API.
- [When a Commit Fails](failed-commits.md) - What each outcome of a commit leaves behind.
- [Crash Recovery and Invariants](crash-recovery.md) - What states a crash can leave and how they converge.
- [Scheduling Cleanup](../guides/cleanup.md) - Running the cleaner and resolving indeterminate files.

</div>
