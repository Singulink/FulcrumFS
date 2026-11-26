<div class="article">

# Adding and Committing Files

Files enter a repository through a transaction. This guide covers the add APIs, the transaction lifecycle, rollback behavior, and how to coordinate a repository commit with a database commit so a user-uploaded file and the database row that references it stay consistent.

### When to use a transaction

Every add goes through a <xref:FulcrumFS.FileRepoTransaction>. A transaction can add multiple files, and it commits or rolls back as a whole. That is what lets you align a batch of file operations with a single database transaction.

Even a single-file upload should be wrapped in one, so that the add can be rolled back if the surrounding database work fails.

## Beginning a Transaction

Create a transaction with <xref:FulcrumFS.FileRepo.BeginTransactionAsync*>. The returned <xref:FulcrumFS.FileRepoTransaction> is an <xref:System.IAsyncDisposable>, so an `await using` block guarantees that it lets go of its files.

```csharp
await using var txn = await repo.BeginTransactionAsync();
```

<!-- TODO(format-v3): in v3 disposing a transaction that was not staged rolls it back -->

A transaction ends with <xref:FulcrumFS.FileRepoTransaction.CommitAsync*> or <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*>. Disposing it without either, for example because an exception skipped the commit, is not a rollback: its files are left for a later cleanup pass (see [Disposing Is Not a Rollback](../start/committing-safely.md#disposing-is-not-a-rollback)).

## Adding Files

<xref:FulcrumFS.FileRepoTransaction.AddAsync*> has two overloads. One takes a <xref:System.IO.FileStream> and infers the extension from it; the other takes any <xref:System.IO.Stream> together with an explicit extension. Both take a `leaveOpen` flag and an <xref:FulcrumFS.IFileProcessingPipelineSelector> that decides how the source is processed.

```csharp
// Storing a user-uploaded PDF attachment, after checking that it really is a PDF.
var pdfPipeline = new FileFormatValidationProcessor(new FileFormatValidationOptions(FileFormat.Pdf)).ToPipeline();

await using var source = uploadedFile.OpenReadStream();

var added = await txn.AddAsync(
    source,
    extension: ".pdf",
    leaveOpen: true,      // the request owns the upload stream
    pdfPipeline);

FileId fileId = added.FileId;   // the handle to store on the owning row
```

The result is a <xref:FulcrumFS.RepoFileGroupInfo>:

| Member | What it is |
|---|---|
| <xref:FulcrumFS.RepoFileGroupInfo.FileId> | The handle you persist on the owning database row, such as a `Documents.FileId` column. |
| <xref:FulcrumFS.RepoFileGroupInfo.MainFile> | The main file that was stored. |
| <xref:FulcrumFS.RepoFileGroupInfo.VariantFiles> | The variants, such as thumbnails, when the pipeline generates them. |

<xref:FulcrumFS.FileRepoTransaction.AddAsync*> flushes every data file it stores to disk before it returns, so the add survives a power loss. That flush per file is the cost of the guarantee (see [Durability Across Power Loss](../concepts/crash-recovery.md#durability-across-power-loss)).

The files in the result already know their sizes, which the add took from the files it stored. So reading <xref:FulcrumFS.RepoFileInfo.Length> to record the size of an upload on its row costs no further I/O.

> [!TIP]
> Pass `leaveOpen: true` when the calling code is responsible for disposing the source stream (the common case with HTTP upload streams owned by the request scope). Pass `leaveOpen: false` only when you want the transaction to take ownership of the stream: the add then closes it whether it succeeds or fails.

#### Passing a pipeline or a selector

When every source should be processed the same way, pass a single <xref:FulcrumFS.FileProcessingPipeline> directly, since it implements <xref:FulcrumFS.IFileProcessingPipelineSelector>. When different file types need different handling (for example an attachment endpoint that accepts both PDFs and images), pass a <xref:FulcrumFS.FileProcessingPipelineSelector> that routes by extension. See [Processing Pipelines](processing-pipelines.md).

#### Adding several files in one transaction

A single <xref:FulcrumFS.FileRepoTransaction> can carry any number of adds (and deletes). All of them commit or roll back together. That is what you want when a database operation creates multiple rows that each reference a file, such as a forum post with several attachments, or an import that produces a document plus generated previews:

```csharp
await using var txn = await repo.BeginTransactionAsync();

var added = new List<RepoFileGroupInfo>();

foreach (var upload in uploadedFiles)
{
    await using var source = upload.OpenReadStream();
    added.Add(await txn.AddAsync(source, Path.GetExtension(upload.FileName), leaveOpen: true, pipeline));
}

// ... persist each added.FileId on its owning row, commit the database, then:
await txn.CommitAsync();
```

## Committing

<!-- TODO(format-v3): in v3 the database commit is passed to CommitAsync, or the transaction is staged first; update this section and its examples -->

Call <xref:FulcrumFS.FileRepoTransaction.CommitAsync*> to make the adds permanent.

```csharp
await txn.CommitAsync();
```

When the file is owned by a database row, commit the database transaction first and the repository transaction second. A crash between the two leaves the file indeterminate, and a later cleanup pass keeps it because its row exists. See [Commit the Database First](../start/committing-safely.md#commit-the-database-first) for why this ordering is required.

A complete upload handler therefore looks like this:

```csharp
await using var source = uploadedFile.OpenReadStream();
await using var txn = await repo.BeginTransactionAsync();
await using var dbTxn = await dbContext.Database.BeginTransactionAsync();

var added = await txn.AddAsync(source, ".pdf", leaveOpen: true, pipeline);

dbContext.Documents.Add(new Document { Id = documentId, FileId = added.FileId });
await dbContext.SaveChangesAsync();
await dbTxn.CommitAsync();   // 1. Database first.

await txn.CommitAsync();     // 2. Repository second.
```

> [!IMPORTANT]
> A failed commit does not throw. Affected files are marked indeterminate and remain fully readable and usable, and the failure is reported through the <xref:FulcrumFS.FileRepo.TransactionCompletionFailed> event (with <xref:FulcrumFS.RepoTransactionCompletionFailureInfo.Operation> set to <xref:FulcrumFS.RepoTransactionCompletionOperation.Commit>). Subscribe to it if you need to log, alert, or surface commit failures to operators. See [Handling Errors and Failed Commits](exception-handling.md).

## Rolling Back

<!-- TODO(format-v3): in v3 rollback and dispose do the same thing, and a staged transaction is rolled back only when its database commit is known not to have happened -->

To abandon a transaction, call <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*>. The tentatively added files are discarded at once; if rollback itself cannot complete cleanly, the affected files become indeterminate and the same <xref:FulcrumFS.FileRepo.TransactionCompletionFailed> event fires with <xref:FulcrumFS.RepoTransactionCompletionFailureInfo.Operation> set to <xref:FulcrumFS.RepoTransactionCompletionOperation.Rollback>. Roll back when you know that the database did not commit, which you do whenever the failure comes before the database commit is attempted:

```csharp
await using var txn = await repo.BeginTransactionAsync();
var added = await txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline);

if (!await TrySaveDocumentRowAsync(added.FileId))
{
    // The database refused the row (for example a unique-constraint violation),
    // so nothing references the just-added file: discard it now.
    await txn.RollbackAsync();
    return Results.Conflict();
}

await txn.CommitAsync();
```

#### Disposing without a commit or a rollback

Disposing a transaction that was neither committed nor rolled back is not a rollback: its files are left indeterminate, for a cleanup pass with a resolution callback to resolve. So roll back only around the work before the database commit, and never around the database commit itself, as [Disposing Is Not a Rollback](../start/committing-safely.md#disposing-is-not-a-rollback) shows.

## Next Steps

Here is where to go from here:

- [Fetching Files](fetching-files.md) - Read files and variants back out.
- [Processing Pipelines](processing-pipelines.md) - Validate and transform during add.
- [Handling Errors and Failed Commits](exception-handling.md) - Commit and rollback failure events.

</div>
