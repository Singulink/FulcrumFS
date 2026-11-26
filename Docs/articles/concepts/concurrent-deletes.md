<div class="article">

# Concurrent Adds and Deletes

The database commits before the repository, so another part of the application can ask to delete a file whose add has not committed yet. This page states exactly what happens then. Most applications never meet the case; [Deleting Files](../guides/deleting-files.md) covers ordinary deletion.

<!-- TODO(format-v3): in v3 a deletion never waits on a file another open transaction is adding and takes effect whatever the order of the two commits; RepoFileBusyException is no longer thrown for it; rewrite this page -->

## What Happens

The database commits before the repository, so the row of a new file is visible to the rest of the application before the transaction that added the file has committed it. Another transaction can therefore be asked to delete a file whose add is still open: a message that is removed the moment it is delivered, an upload that is cancelled as it completes. Such a file exists, so neither delete method reports it as missing. What happens depends on how the deleting transaction records its deletions:

- **A staged transaction, on a repository of [format version](format-versions.md) 2 or later, accepts the deletion, and it wins.** Once the stage is committed the file is deleted, by the commit itself in <xref:FulcrumFS.DeleteMode.Immediate> mode and by the cleaner in the deferred modes, whatever the adding transaction does afterwards: its commit succeeds, reports nothing and does not bring the file back, and its rollback discards the file as it always does. If the staged transaction is rolled back instead, the file is left to its add.
- **An ordinary transaction waits briefly for the add, and refuses the deletion if the add is still open then.** The adding transaction holds the marker the deletion would be recorded in until it has committed or rolled back, which is normally a matter of milliseconds: the time between its database commit and its repository commit. <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> and <xref:FulcrumFS.FileRepoTransaction.TryDeleteAsync*> therefore wait for the marker, for up to half a second, and then go on as if they had been called at that moment: the file is deleted if its add was committed, and is not there if it was rolled back, so that the one throws <xref:FulcrumFS.RepoFileNotFoundException> and the other returns `false`. If the marker is still in use when the wait is over, both throw a <xref:FulcrumFS.RepoFileBusyException>, which is an <xref:System.IO.IOException> and not a <xref:FulcrumFS.RepoFileNotFoundException>. Nothing is recorded and the transaction stays usable; roll the database transaction back and try again, which succeeds once the add has committed. On a version 1 repository a staged transaction waits and is refused the same way when it is staged, by <xref:FulcrumFS.FileRepoStagedTransaction.StageAsync*>, which is still before the database commit.

Either way a deletion that has committed is never undone by the add, and no file whose deletion committed stays on disk without a record of it. An application in which this can happen should delete with a staged transaction, or be prepared to retry a deletion that throws <xref:FulcrumFS.RepoFileBusyException>.

The wait cannot end when the adding transaction is one that the caller itself has open: a file added in one transaction and deleted from a second one before the first has committed. Delete such a file in the transaction that added it, which discards the add, or commit that transaction first.

A cleanup pass that runs while the add is open does not ask the resolution callback about the file and leaves it alone, unless a deletion of it has committed, which the pass then carries out.

## Further Reading

These pages cover the rest of deletion:

- [Deleting Files](../guides/deleting-files.md) - Deleting files in a transaction, and the delete modes.
- [Transactional Commit Model](commit-model.md) - Staged transactions and the commit ordering rule.
- [Handling Errors and Failed Commits](../guides/exception-handling.md) - Catching a deletion that was refused.

</div>
