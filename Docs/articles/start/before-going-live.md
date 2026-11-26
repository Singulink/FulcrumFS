<div class="article">

# Before You Go Live

Most mistakes with a repository pass every test and only show in production, as leaked storage or a row whose file is gone. This page gathers what to check before a repository goes live, and the mistakes that are easiest to make.

## Checklist

<!-- TODO(format-v3): the rows on cleanup, the delete delay, the format version, the events and the commit's cancellation token change in v3 (resolver and removal rule on the instance, housekeeping by itself, synchronous handlers, a backup from a volume snapshot); update this table -->

| Check | Why | See |
|---|---|---|
| The repository is on a local file system. | Network file systems, such as NFS mounts and SMB shares, are not supported. | [Where to Put the Repository](../guides/configuring-a-repository.md#where-to-put-the-repository) |
| <xref:FulcrumFS.FileRepo.EnsureCreated*> runs once at startup. | A problem such as a format the library cannot use then stops the application from starting, instead of failing the first request. | [Registering With Dependency Injection](../guides/configuring-a-repository.md#registering-with-dependency-injection) |
| A cleanup pass with a resolution callback is scheduled. | Without one, the files of every request that failed before its commit stay forever, and deleted files are never reclaimed. | [Scheduling Cleanup](../guides/cleanup.md#scheduling) |
| The delete delay is longer than the backup interval. | Every deleted file is then captured by at least one backup before its bytes are reclaimed. | [Backups and Database Restores](../guides/backups-and-restores.md) |
| The <xref:FulcrumFS.FileRepo.TransactionCompletionFailed> and <xref:FulcrumFS.FileRepo.CorruptionDetected> events are logged. | A failed commit and detected corruption are reported through events, not thrown. | [Handling Errors and Failed Commits](../guides/exception-handling.md) |
| A commit after a database commit is not cancelled. | A cancelled commit commits nothing, and leaves to the next cleanup pass what it would have finished at once. | [What a Failed Commit Means](../concepts/failed-commits.md#what-a-failed-commit-means) |
| Every process that shares the repository supports its format version. | An older process refuses a repository that a newer one has upgraded. | [Choosing the Format Version](../guides/configuring-a-repository.md#choosing-the-format-version) |
| Uploads go through a validating pipeline, not <xref:FulcrumFS.FileProcessingPipeline.Empty>. | The extension of an upload is a label that the client controls. | [Validating File Formats](../guides/file-formats.md) |
| Image processors of uploads set <xref:FulcrumFS.Images.ImageProcessingOptions.SourceValidation>. | A "decompression bomb" image can exhaust memory in the decoder before any resize step bounds it. | [Source Validation](../guides/image-processing.md#source-validation) |
| `check-ffmpeg` has been run on the server. | The FFmpeg build needs libraries that not every build has. | [Checking a Build](../guides/ffmpeg-setup.md#checking-a-build) |
| The fonts that your users' documents use are installed for LibreOffice. | LibreOffice substitutes other fonts for missing ones, which changes the layout of the documents. | [Fonts](../guides/libreoffice-setup.md#fonts) |

## Common Mistakes

<!-- TODO(format-v3): the commit form and the rollback rule change in v3; update these examples -->

#### Committing the repository first

```csharp
await txn.CommitAsync();     // wrong: a crash here leaves a committed file that no row references
await dbTxn.CommitAsync();
```

Commit the database first and the repository second (see [Commit the Database First](committing-safely.md#commit-the-database-first)).

#### Rolling back after the database commit

```csharp
try { await dbTxn.CommitAsync(); }
catch { await txn.RollbackAsync(); throw; }   // wrong: the database may have committed although the call threw
```

Roll back only around the work before the database commit (see [Disposing Is Not a Rollback](committing-safely.md#disposing-is-not-a-rollback)).

#### Opening the path of a file

```csharp
var info = await repo.GetAsync(fileId);
using var stream = File.OpenRead(info.Path.PathExport);   // wrong: skips the sharing options the repository relies on
```

Open it with <xref:FulcrumFS.RepoFileInfo.Open*> or <xref:FulcrumFS.FileRepo.OpenAsync*> instead (see [Fetching Files](../guides/fetching-files.md)).

#### Storing uploads without validation

```csharp
var added = await txn.AddAsync(upload, ".pdf", leaveOpen: true, FileProcessingPipeline.Empty);   // wrong: stores whatever the client sent
```

Pass a pipeline that checks the content, such as a <xref:FulcrumFS.FileFormatValidationProcessor> (see [Validating File Formats](../guides/file-formats.md)).

## Next Steps

Here is where to go from here:

- [Scheduling Cleanup](../guides/cleanup.md) - Running the cleaner with a resolution callback.
- [Backups and Database Restores](../guides/backups-and-restores.md) - Backups, the delete delay and recovering after a database restore.
- [Handling Errors and Failed Commits](../guides/exception-handling.md) - Every exception, and the failure events.

</div>
