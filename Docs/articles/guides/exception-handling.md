<div class="article">

# Handling Errors and Failed Commits

This guide covers the exceptions FulcrumFS raises, when they occur, and the events that report commit and rollback failures, which are not thrown.

### Two failure styles

Most errors surface as exceptions you catch at the call site, which is the natural shape for input validation: a bad upload becomes an exception in the upload handler that you translate into an HTTP 400.

Commit and rollback failures are different. The affected files stay readable, and the application has no useful way to "undo" a half-finished commit, so the repository reports these failures through events and marks the files indeterminate, to be resolved later.

## Exceptions at a Glance

<!-- TODO(format-v3): RepoFileBusyException and RepoVariantPendingCleanupException are no longer thrown in v3, a full volume refuses adds with an exception of its own, and a commit throws only before the database commit; update this table -->

| Exception | Thrown by | Means | What to do |
|---|---|---|---|
| <xref:FulcrumFS.RepoFileNotFoundException> | Fetching or opening a file or a variant, <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> | The file or variant is not there. | Return "not found", and investigate a row whose file is missing. See [Fetch Errors](#fetch-errors). |
| <xref:FulcrumFS.DanglingAliasException> | <xref:FulcrumFS.FileRepo.GetVariantAsync*>, <xref:FulcrumFS.FileRepo.OpenVariantAsync*> | The variant is an alias whose source data file is missing: the repository was damaged. It is a <xref:FulcrumFS.RepoFileNotFoundException>. | See [Corruption Detection](#corruption-detection). |
| <xref:FulcrumFS.FileProcessingException> | Adds, through their pipeline | The upload was rejected: wrong format, an extension no pipeline accepts, or content a processor cannot read. | Return a "bad request". See [Processing Errors](#processing-errors). |
| <xref:FulcrumFS.FileSourceUnchangedException> | Adds whose main pipeline's <xref:FulcrumFS.FileProcessingPipeline.UnchangedMainSourceMode> is <xref:FulcrumFS.UnchangedMainSourceMode.Throw> | Processing left the main source unchanged. It is a <xref:FulcrumFS.FileProcessingException>. | See [Unchanged main sources](#unchanged-main-sources). |
| <xref:System.InvalidOperationException> | <xref:FulcrumFS.FileRepo.AddVariantAsync*>; every member that writes, on a read-only repository | The variant already exists, or the repository was opened read-only. | See [Variant Collision Errors](#variant-collision-errors). |
| <xref:FulcrumFS.RepoVariantPendingCleanupException> | The variant add methods | The variant ID was retired and the cleaner has not removed what is left of it yet. It is an <xref:System.InvalidOperationException>. | Add the variant under a new ID, or after the next cleanup pass. |
| <xref:FulcrumFS.RepoFileBusyException> | <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*>, <xref:FulcrumFS.FileRepoTransaction.TryDeleteAsync*> | Another transaction is still adding the file. It is an <xref:System.IO.IOException>. | Roll back and try again. See [Delete Errors](#delete-errors). |
| <xref:FulcrumFS.RepoCorruptedException> | Fetches and other operations that find damage they cannot resolve | The repository was damaged outside the library. | See [Corruption Detection](#corruption-detection). |

## Fetch Errors

Fetching a file or variant that does not exist throws <xref:FulcrumFS.RepoFileNotFoundException>. This applies to <xref:FulcrumFS.FileRepo.GetAsync*>, <xref:FulcrumFS.FileRepo.OpenAsync*>, <xref:FulcrumFS.FileRepo.GetGroupAsync*>, <xref:FulcrumFS.FileRepo.GetVariantAsync*> and <xref:FulcrumFS.FileRepo.OpenVariantAsync*>.

```csharp
// "GET /api/documents/{id}" handler.
try
{
    var info = await repo.GetAsync(doc.FileId);
    return Results.File(info.Open(FileAccessPattern.Sequential), contentType: doc.ContentType);
}
catch (RepoFileNotFoundException)
{
    // The repository has no file for this row. Most likely the database
    // and repository have drifted apart, which warrants investigation.
    logger.LogError("Document {Id} references missing file {FileId}.", doc.Id, doc.FileId);
    return Results.NotFound();
}
```

## Processing Errors

A failure during add-time processing throws <xref:FulcrumFS.FileProcessingException>. This covers:

- content that fails format validation, such as a `.jpg` upload that is really an EXE;
- a <xref:FulcrumFS.FileProcessingPipelineSelector> with no matching pipeline and no default, such as for a file extension the endpoint does not accept;
- errors raised by a processor, such as for a corrupt image that ImageSharp cannot decode.

Catch it around <xref:FulcrumFS.FileRepoTransaction.AddAsync*> to reject bad uploads.

```csharp
// "POST /api/photos" handler.
try
{
    var added = await txn.AddAsync(source, ".jpg", leaveOpen: true, pipeline);
    // ... commit database, commit repository ...
    return Results.Ok();
}
catch (FileProcessingException ex)
{
    // The upload was rejected. An add that fails leaves nothing behind, so there is
    // nothing of it to roll back.
    return Results.BadRequest(new { error = ex.Message });
}
```

An add that throws cleans up after itself: it stores no file and leaves the transaction usable. <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> discards the files that earlier adds of the same transaction stored, and disposing the transaction does not (see [Disposing Is Not a Rollback](../start/committing-safely.md#disposing-is-not-a-rollback)).

> [!TIP]
> Place format validation as the first step in a pipeline so invalid content is rejected before any expensive transformation runs. See [Validating File Formats](file-formats.md).

#### Unchanged main sources

When a main-file pipeline sets <xref:FulcrumFS.FileProcessingPipeline.UnchangedMainSourceMode> to <xref:FulcrumFS.UnchangedMainSourceMode.Throw>, adding content the pipeline leaves unchanged throws <xref:FulcrumFS.FileSourceUnchangedException>, and nothing is stored. A variant pipeline that leaves its source unchanged never throws it: the variant is stored as an alias of its source. This is useful for detecting an accidental re-add of identical content. For example, a re-import that is supposed to produce a transformed copy can flag an input that was already in the target format. See [Processing Pipelines](processing-pipelines.md).

## Variant Collision Errors

Adding a variant that already exists with <xref:FulcrumFS.FileRepo.AddVariantAsync*> throws <xref:System.InvalidOperationException>. Choose the right method for your intent:

- <xref:FulcrumFS.FileRepo.AddVariantAsync*> when the variant is *required* to be new (caller error otherwise).
- <xref:FulcrumFS.FileRepo.TryAddVariantAsync*> when you want to attempt the add and get `null` back on collision.
- <xref:FulcrumFS.FileRepo.GetOrAddVariantAsync*> when you want "ensure this variant exists" semantics, for example a lazy thumbnail generator that runs on first request.

See [Thumbnails and Other Variants](file-variants.md).

## Delete Errors

<!-- TODO(format-v3): in v3 a deletion no longer waits on a file another transaction is adding, and RepoFileBusyException is no longer thrown for it -->

Deleting a file that is not there with <xref:FulcrumFS.FileRepoTransaction.DeleteAsync*> throws <xref:FulcrumFS.RepoFileNotFoundException>; <xref:FulcrumFS.FileRepoTransaction.TryDeleteAsync*> returns `false` instead. See [When the file may be missing](deleting-files.md#when-the-file-may-be-missing) for which of the two to use.

Deleting a file that another transaction has added and not committed yet throws <xref:FulcrumFS.RepoFileBusyException> if that transaction is still open after a brief wait. It derives from <xref:System.IO.IOException>, so code that catches that keeps working, but it is not a storage fault: nothing has been recorded, the transaction stays usable, and the same deletion succeeds once the add has committed. Roll the database transaction back and let the operation be tried again.

```csharp
// Handler for "DELETE /api/documents/{id}".
try
{
    await txn.DeleteAsync(doc.FileId);
}
catch (RepoFileBusyException)
{
    // The upload of this document is still being committed. Nothing was recorded, and
    // the database commit has not been attempted, so the repository transaction can be
    // rolled back to discard whatever else it holds. The client can try again.
    await txn.RollbackAsync();
    return Results.Conflict();
}
```

A staged transaction accepts such a deletion instead, on a repository of [format version](../concepts/format-versions.md) 2 or later. See [Concurrent Adds and Deletes](../concepts/concurrent-deletes.md).

## Commit and Rollback Failures

<!-- TODO(format-v3): in v3 handlers are synchronous and take the repository, the event reports a late commit that failed, and staged transactions merge into the one transaction type; rewrite this section -->

Commit and rollback do not throw on failure. Instead, the affected files are marked indeterminate and remain readable, and the failure is reported through a single event:

- <xref:FulcrumFS.FileRepo.TransactionCompletionFailed> fires when either a <xref:FulcrumFS.FileRepoTransaction.CommitAsync*> or a <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> cannot fully complete. Disposing a transaction rolls nothing back, so it never raises the event. The handler receives a <xref:FulcrumFS.RepoTransactionCompletionFailureInfo> exposing the failed <xref:FulcrumFS.RepoTransactionCompletionFailureInfo.Operation> (a <xref:FulcrumFS.RepoTransactionCompletionOperation> value of `Commit` or `Rollback`) and the underlying <xref:FulcrumFS.RepoTransactionCompletionFailureInfo.Exception> (an <xref:System.AggregateException> if multiple errors occurred during the step).

Subscribe to log or alert. If you want throwing behavior at the call site, the handler can raise an exception itself - handler exceptions are not caught and will propagate out of the completion call. The event is raised once the commit or rollback has done all it can, so such an exception arrives after the fact and undoes nothing: thrown from a commit, it does not mean that the transaction was rolled back. See [What a Failed Commit Means](../concepts/failed-commits.md#what-a-failed-commit-means) for what each exception from a commit says about the files.

A [staged transaction](../concepts/commit-model.md#staged-transactions) reports failures of individual files the same way, with two failures that are thrown because the caller still has to act on them. <xref:FulcrumFS.FileRepoStagedTransaction.StageAsync*> throws if it cannot write the transaction's journal: nothing has been staged, so the database must not commit. <xref:FulcrumFS.FileRepoStage.CommitAsync*> throws if it cannot commit the journal: no file has been committed or deleted yet, and the call can be retried.

```csharp
repo.TransactionCompletionFailed += failure =>
{
    if (failure.Operation is RepoTransactionCompletionOperation.Commit)
        logger.LogError(failure.Exception, "Repository commit failed; affected files are indeterminate and will be resolved during cleanup.");
    else
        logger.LogWarning(failure.Exception, "Repository rollback failed; affected files are indeterminate.");

    return Task.CompletedTask;
};
```

> [!IMPORTANT]
> The indeterminate files that these failures leave are resolved by a cleanup pass whose callback decides, per <xref:FulcrumFS.FileId>, whether to <xref:FulcrumFS.IndeterminateResolution.Keep> or <xref:FulcrumFS.IndeterminateResolution.Delete> each one. Make sure such a pass is scheduled in every environment that runs the repository (see [Scheduling Cleanup](cleanup.md)).

## Corruption Detection

<!-- TODO(format-v3): event handlers become synchronous and take the repository in v3; update the example -->

Damage to a repository, such as a variant whose data file was deleted by hand, is reported through the <xref:FulcrumFS.FileRepo.CorruptionDetected> event before the operation that found it throws. Subscribe to it to log or alert:

```csharp
repo.CorruptionDetected += info =>
{
    logger.LogError(
        "Repository corruption detected: kind={Kind}, fileId={FileId}, variantId={VariantId}, message={Message}",
        info.Kind, info.FileId, info.VariantId, info.Message);
    return Task.CompletedTask;
};
```

[Corruption Detection](../concepts/corruption.md) lists every kind of corruption, what each one throws, and the order in which handlers run.

## Next Steps

Here is where to go from here:

- [Transactional Commit Model](../concepts/commit-model.md) - The indeterminate state in depth.
- [Scheduling Cleanup](cleanup.md) - Resolving indeterminate files.
- [Adding and Committing Files](adding-files.md) - Where commit failures originate.

</div>
