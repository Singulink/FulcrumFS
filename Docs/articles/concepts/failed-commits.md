<div class="article">

# When a Commit Fails

This page states exactly what each outcome of a repository commit leaves behind: a database commit whose outcome is unknown, an exception from the repository commit, the failures that are not reported, and a staging that fails. [Committing Safely](../start/committing-safely.md) gives the rules that follow from it in short.

<!-- TODO(format-v3): commits change in v3 (the database commit is passed to CommitAsync or the transaction is staged; dispose rolls back an unstaged transaction; a commit no longer throws once the database commit returned); rewrite this page -->

## Database Commit with an Unknown Outcome

The ordering rule covers a database commit that succeeds (the repository commits next) and a process that ends between the two commits. There is a third case: the database commit throws, and the application does not know whether the database committed. That happens when the connection is lost after the server has committed and before its answer arrives, when a command timeout expires at that moment, or when a fail-over interrupts the call. The exception skips the repository commit, and the `await using` block disposes the repository transaction:

```csharp
await using var txn = await repo.BeginTransactionAsync();
await using var dbTxn = await dbContext.Database.BeginTransactionAsync();

var added = await txn.AddAsync(stream, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty);

dbContext.Photos.Add(new Photo { FileId = added.FileId });
await dbContext.SaveChangesAsync();
await dbTxn.CommitAsync();   // The server commits, the connection drops, and this throws...

await txn.CommitAsync();     // ...so this never runs, and txn is disposed without a commit.
```

The repository cannot tell this from a database commit that did not happen, so disposal does not guess. **Disposing a transaction that was neither committed nor rolled back rolls nothing back.** It releases what the transaction holds and leaves every file the transaction added, and every file it deleted, indeterminate, which is exactly the state that a process which ended at that point leaves. The added file stays readable through the <xref:FulcrumFS.FileId> that the committed row holds, and a file the transaction deleted stays in place with its deletion still on record. Rolling back instead would delete a file that a committed row references, and abandon a deletion that the database has committed.

What follows is what follows a crash:

- **The next cleanup pass with a resolution callback resolves the files.** It asks the callback about each of them, keeps the ones the database references and deletes the others. If the database did not commit after all, the files the transaction added are removed then, and the files it deleted are kept. If it did, the added files become ordinary committed files and the deletions are carried out.
- **A pass without a callback leaves them alone**, as it leaves every indeterminate file. A repository that never runs cleanup with a callback therefore keeps the files of every transaction that was disposed without a commit: that costs disk space, but never a file that a row references. <xref:FulcrumFS.FileRepo.EnumerateFilesAsync*> reports such files as indeterminate.
- **An application that knows that its database did not commit can discard the files at once** by calling <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> before the transaction is disposed. It knows that when the failure came before the database commit was attempted: a rejected upload, a validation error, a constraint violation from saving the changes.

```csharp
try
{
    dbContext.Photos.Add(new Photo { FileId = added.FileId });
    await dbContext.SaveChangesAsync();
}
catch (DbUpdateException)
{
    // The database commit has not been attempted, so no row can reference the file.
    await txn.RollbackAsync();
    throw;
}

await dbTxn.CommitAsync();   // Not inside the try: an exception from here says nothing about the outcome.
await txn.CommitAsync();
```

> [!IMPORTANT]
> Never call <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> in a handler that an exception from the database commit itself can reach. A rollback discards the added files and abandons the deletions immediately, which is only safe when the database certainly did not commit. When in doubt, let the transaction be disposed: the worst that leaves is a file for the next cleanup pass to remove.

A staged transaction behaves the same way. Disposed after staging, it leaves its staged journal and the files it added for the cleaner; <xref:FulcrumFS.FileRepoStagedTransaction.RollbackAsync*> discards them at once.

## What a Failed Commit Means

The repository commits after the database has, so the application has to know what an exception from the repository commit says about its files. It never says that anything was rolled back:

| The commit call | What has happened to the files | What disposing the transaction then does |
| --- | --- | --- |
| returns | Each file is committed, or its commit failed: then it is indeterminate, still readable, and the failure was reported through <xref:FulcrumFS.FileRepo.TransactionCompletionFailed>. A deletion that a committed [delete journal](crash-recovery.md#delete-journals) records is committed and is never reported, whatever went wrong with it afterwards: the cleaner carries it out. | Nothing. |
| throws what a <xref:FulcrumFS.FileRepo.TransactionCompletionFailed> handler threw | The same. The event is raised once every file has been attempted, so the exception arrives after the fact. | Nothing. |
| throws <xref:System.ObjectDisposedException> because the repository was disposed | Whatever was committed before the repository was disposed stays committed. Every other file is left indeterminate. | Nothing: those files stay indeterminate. |
| is <xref:FulcrumFS.FileRepoStage.CommitAsync*?displayProperty=nameWithType> and throws because the journal could not be committed | No added file is committed and no file is deleted. The journal is still staged, or already committed if only the flush of its rename failed. The call can be retried. | Leaves the files to the cleaner: it resolves them through the resolution callback, or deletes the listed files without asking if the journal is committed. |
| throws <xref:System.OperationCanceledException> | Nothing: the commit did not start, and the transaction is as it was. The commit can be called again. | Leaves every file of the transaction indeterminate, as for any transaction that was neither committed nor rolled back: the cleaner resolves them through the resolution callback. |

Three things follow for an application:

- **An exception from the commit is not a failed operation.** After the database commit, an added file is in the repository and a deleted file is gone or left for the cleaner, whatever the repository commit throws. Log it; the next cleanup pass resolves what is indeterminate through the resolution callback, which keeps a file the database references and deletes one it does not.
- **Do not let the commit be cancelled.** A cancellation is the one case in which nothing was committed at all: the transaction is still open, and disposing it leaves every one of its files indeterminate. That loses nothing, but it leaves to the next cleanup pass with a resolution callback what the commit would have finished at once, including the deletions the database has committed. Pass <xref:System.Threading.CancellationToken.None?displayProperty=nameWithType> to <xref:FulcrumFS.FileRepoTransaction.CommitAsync*?displayProperty=nameWithType> and <xref:FulcrumFS.FileRepoStage.CommitAsync*?displayProperty=nameWithType>. A <xref:FulcrumFS.FileRepo> observes the token only while the call waits for another call on the same transaction, and never once the commit has started.
- **A handler that throws does not undo anything.** It is the way to see a failure to commit a file as an exception at the call site, and what the caller must then assume is exactly what the event says: the affected files are indeterminate.

Committing a transaction that has itself already been disposed is a mistake of the caller rather than a failed commit: it throws <xref:System.ObjectDisposedException> too, the call commits nothing, and a transaction that was disposed without having been committed or rolled back left its files indeterminate when it was disposed.

## What Is Not Reported

A <xref:FulcrumFS.FileRepo> tolerates three things without reporting them, because none of them is a failure for the application:

- **An indeterminate marker that cannot be removed.** If the indeterminate marker of an added file cannot be removed when the add commits, because something else has the marker open, the file is accessible and stays indeterminate until the next cleanup pass resolves it through the resolution callback and removes the marker; the attempt is logged to the marker.
- **An immediate deletion that cannot complete.** In <xref:FulcrumFS.DeleteMode.Immediate> mode, a file that cannot be deleted at once has its deletion committed all the same, with a delete marker that a cleanup pass carries out.
- **Anything that goes wrong after a [delete journal](crash-recovery.md#delete-journals) is committed.** Once the journal is committed, the deletions it records are committed, so nothing that goes wrong with them afterwards is reported, including a repository that cannot be accessed at that moment: a file that could not be deleted, and a marker or the journal itself that could not be removed, are left to the cleaner, which deletes the files a committed journal lists without asking. That covers every deletion of a staged transaction once its stage has committed the journal, and the deletions of an ordinary transaction that records them in a journal when it commits.

## When Staging Fails

<xref:FulcrumFS.FileRepoStagedTransaction.StageAsync*> is different, because it comes before the database commit: when it throws, nothing has been staged and the database must not commit. The database commit is certainly not attempted then, so the application can call <xref:FulcrumFS.FileRepoStagedTransaction.RollbackAsync*> to discard the files the transaction added at once. Disposing the transaction without that leaves those files indeterminate for the cleaner and records nothing for its deletions, which were never staged.

## Further Reading

These pages cover what the outcomes above lead to:

- [Transactional Commit Model](commit-model.md) - The commit ordering rule and the indeterminate state.
- [Scheduling Cleanup](../guides/cleanup.md) - Resolving the indeterminate files that a failed commit leaves.
- [Handling Errors and Failed Commits](../guides/exception-handling.md) - The events that report a failed commit.

</div>
