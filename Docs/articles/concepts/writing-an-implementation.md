<div class="article">

# Writing a Repository Implementation

This page is for the author of another implementation of <xref:FulcrumFS.IFileRepo>, such as a repository server. Application code does not need it: [Coding Against the Repository Interface](repository-abstraction.md) covers using the interface.

### Package layout for an implementation

Of the FulcrumFS packages, an implementation references only `Singulink.FulcrumFS`, and it uses only the public members of that package. The local implementation is built the same way as any other.

### Members hidden from the API reference

A few public members of `Singulink.FulcrumFS` exist only for implementations and are hidden from IntelliSense and from the API reference. Their XML documentation describes them for implementers. Application code does not need them:

| Type | Hidden members |
|---|---|
| <xref:FulcrumFS.FileProcessingContext> | The constructors, and the `ReleaseSourceAsync` method |
| <xref:FulcrumFS.FileProcessingPipeline> | `ExecuteAsync` and `AllVariants` |
| <xref:FulcrumFS.TaskWithProgress`1> | The constructor with its `TaskFactory` delegate, and the `Upcast` method |
| <xref:FulcrumFS.RepoFileEntry>, <xref:FulcrumFS.DanglingAliasInfo>, <xref:FulcrumFS.RepoCorruptionInfo>, <xref:FulcrumFS.RepoTransactionCompletionFailureInfo> | The constructors |
| `FulcrumFS.Utilities.IOExtensions` | The file helpers |

## Requirements

<!-- TODO(format-v3): the commit model, disposal, cancellation of a commit and concurrent deletion change in v3, and IFileRepo no longer extends IFileRepoCleaner; rewrite these requirements -->

Another implementation must behave as the documentation of each interface member describes, so that applications do not need to know which implementation they have. In particular:

- **The commit model holds.** A file whose add has returned is durable, committing the database before the repository is safe, and a file whose commit or rollback did not finish stays accessible until a cleanup pass resolves it through the resolution callback. Failures of individual files during a commit or rollback are reported through <xref:FulcrumFS.IFileRepo.TransactionCompletionFailed> rather than thrown. See [Transactional Commit Model](commit-model.md).
- **Disposal does not roll back.** Disposing a transaction that was neither committed nor rolled back leaves the files it added, and the files whose deletion it made durable, as a process that ended at that point would: readable, reported as indeterminate by <xref:FulcrumFS.IFileRepo.EnumerateFilesAsync*>, and resolved by a cleanup pass through the resolution callback. The application's database may have committed although its commit call threw, so only <xref:FulcrumFS.IFileRepoTransaction.RollbackAsync*> and <xref:FulcrumFS.IFileRepoStagedTransaction.RollbackAsync*> discard a transaction's files. See [Database Commit with an Unknown Outcome](failed-commits.md#database-commit-with-an-unknown-outcome).
- **A commit is cancelled before it starts or not at all.** The token passed to a commit is honored only before anything has been committed, and the <xref:System.OperationCanceledException> then leaves the transaction open and uncommitted. An exception from a commit that has started leaves every file committed or indeterminate, never rolled back. See [What a Failed Commit Means](failed-commits.md#what-a-failed-commit-means).
- **A committed deletion is never undone by an add.** Deleting a file that another transaction has added and not committed yet is either refused with a <xref:FulcrumFS.RepoFileBusyException> before the application commits its database (by the delete method, or by <xref:FulcrumFS.IFileRepoStagedTransaction.StageAsync*>, either of which may first wait briefly for the adding transaction to finish), or accepted, and then the file is deleted once the deletion has committed, whatever the adding transaction does afterwards. See [Concurrent Adds and Deletes](concurrent-deletes.md).
- **An instance is safe for concurrent use**, since one instance serves the whole application.
- **Open streams do not block deletion.** A reader holding a stream from <xref:FulcrumFS.IRepoFile.OpenReadAsync*> must not prevent the file from being deleted or cleaned up.
- **Streams are seekable, whatever the access pattern.** The stream must report the size of the file as its <xref:System.IO.Stream.Length> and support <xref:System.IO.Stream.Seek*>, and it must return the same content for either <xref:FulcrumFS.FileAccessPattern>. It may support only asynchronous reads. An implementation that reads over a network can provide seeking with range requests.
- **Sizes are cached once known.** <xref:FulcrumFS.IRepoFile.GetLengthAsync*> returns the same size as the <xref:System.IO.Stream.Length> of an opened stream, and once an instance knows it, later calls on that instance return it without I/O, even after the file has been deleted.
- **Files returned by an add know their size.** For every file in the result of an add or of <xref:FulcrumFS.IFileRepo.ReplaceVariantAsync*>, and for the variants that <xref:FulcrumFS.IFileRepo.GetOrAddVariantAsync*> added, <xref:FulcrumFS.IRepoFile.GetLengthAsync*> completes synchronously and requires no storage access or network round trip. The add knows the size of what it has just written; a remote implementation returns it in the add response.
- **A variant goes on existing while it is replaced.** <xref:FulcrumFS.IFileRepo.ReplaceVariantAsync*> stores each variant of its tree in place of what was there, whether it existed, was retired or never existed, without the gap in which it does not exist that a retirement and an add would leave: a reader finds the old content or the new. (The local implementation lists a group without a lock, so for a file with a very large number of variants a fetch can, in a rare race, still miss a variant that is being replaced.) A variant outside the tree, an alias of the old content included, keeps reading the content it had.
- **A variant whose pipeline made no changes is an alias.** When the `ExecuteAsync` of a variant pipeline returns, the implementation reads <xref:FulcrumFS.FileProcessingContext.HasChanges>. If it is `false`, which it always is for a pipeline with no processors, the variant resolves to the content of its source, with the extension of its source whatever extension the pipeline gave its result, and the implementation does not store a copy of it. The variants it declares run against that source too. `ExecuteAsync` throws <xref:FulcrumFS.FileSourceUnchangedException> only for a main pipeline whose <xref:FulcrumFS.FileProcessingPipeline.UnchangedMainSourceMode> is <xref:FulcrumFS.UnchangedMainSourceMode.Throw>; one that a processor throws itself fails the add like any other <xref:FulcrumFS.FileProcessingException>.

## File IDs From Uncoordinated Generators

> [!IMPORTANT]
> A replicated or remote implementation must keep enough random bits in the file IDs it generates that two generators that are never coordinated, such as a primary and a secondary promoted during a fail-over, cannot collide.

A single repository could make its IDs unique by construction, for example with a counter. A replicated implementation cannot rely on that: after a fail-over, the promoted secondary generates IDs without knowing which IDs the old primary generated in its last moments, and applications may already have stored some of those. Uniqueness then rests only on the random part of each ID.

The version 7 IDs that FulcrumFS generates in <xref:FulcrumFS.FileIdMode.Sequential> mode keep 70 random bits for this reason (see <xref:FulcrumFS.FileIdGenerator>), and the version 4 IDs of <xref:FulcrumFS.FileIdMode.Secure> mode are random apart from their version and variant bits. The simplest way for an implementation to meet the requirement is to generate its IDs the same way, with <xref:FulcrumFS.FileId.CreateSecure*> or a <xref:FulcrumFS.FileIdGenerator>.

## Further Reading

These articles describe the behavior that every implementation keeps:

- [Transactional Commit Model](commit-model.md) - Commit ordering, staged transactions and the indeterminate state.
- [When a Commit Fails](failed-commits.md) - What each outcome of a commit must leave behind.
- [Crash Recovery and Invariants](crash-recovery.md) - What the cleaner finishes after a crash.

</div>
