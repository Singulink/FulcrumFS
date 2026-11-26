<div class="article">

# Scheduling Cleanup

Cleanup is the background maintenance pass that reclaims deferred deletions, sweeps stray markers, completes interrupted operations, and resolves files left in an indeterminate state. This guide covers running and scheduling the cleaner. Auditing a repository against the application's database is in [Backups and Database Restores](backups-and-restores.md).

<!-- TODO(format-v3): CleanAsync, FileRepoCleaner, IFileRepoCleaner and FileRepoCleaningOptions go in v3; housekeeping runs by itself (RunHousekeepingAsync), the resolver is set on the instance, and the removal rule replaces the delete delay; rewrite this page -->

### Why cleanup is required

FulcrumFS intentionally defers physical deletions and tolerates orphaned files from the commit ordering rule, so a repository relies on a periodic cleaner to reclaim space and finish recovery work. Without it, deleted files would accumulate on disk indefinitely, and any file orphaned by a crash between the database and repository commits would never be reclaimed. Neither would the files of a transaction that was disposed without a commit, for example because a request failed (see [Disposing Is Not a Rollback](../start/committing-safely.md#disposing-is-not-a-rollback)).

> [!NOTE]
> The cleaner is safe to run as often as you like because every step is idempotent and forward-only. Overlapping runs, extra runs, and runs against a quiescent repository are all harmless. See [Crash Recovery and Invariants](../concepts/crash-recovery.md).

## Running a Clean Pass

Call <xref:FulcrumFS.FileRepo.CleanAsync*> with a delete delay. Deferred deletions whose markers are older than the delay are physically removed; newer ones are left alone so concurrent readers and backups still have their grace window.

```csharp
await repo.CleanAsync(deleteDelay: TimeSpan.FromHours(24));
```

A larger delay keeps deleted content recoverable and backup-consistent for longer at the cost of disk usage; a smaller delay reclaims space sooner. A 24 hour delay is a reasonable default for systems with daily backups.

A pass does not stop at the first problem. A file that cannot be deleted, for example because another process has it open, is logged to its delete marker and retried by the next pass. An unexpected I/O failure is collected instead: the pass processes everything else, then throws it as an <xref:System.IO.IOException> (or an <xref:System.AggregateException> if there were several), and the affected files are left for the next pass.

#### Delete journals

A pass also applies the delete journals that transactions write on a repository of format version 2 or later: the delete delay applies to a committed journal as to a delete marker, and the files of a journal left staged go to the resolution callback. [Delete Journals](../concepts/crash-recovery.md#delete-journals) describes every state a journal can be in.

> [!WARNING]
> A committed journal that fails validation means the storage it is on was damaged or something outside the library changed it. The cleaner then deletes none of the files it lists and leaves the journal in place, finishes the rest of the pass, and throws an <xref:System.IO.IOException> that names the journal. The exception repeats on every pass until the journal is dealt with: check the storage, then restore the journal from a backup, or remove it and reclaim the files it listed with an audit (see [Backups and Database Restores](backups-and-restores.md#restoring-the-database-to-an-earlier-point)).

## Resolving Indeterminate Files

Files become indeterminate in three ways:

- A commit or rollback fails, typically because of a transient file system error. The affected files are kept accessible, so a reader holding the <xref:FulcrumFS.FileId> can still serve them.
- The process ends while a transaction is open.
- A transaction is disposed without a commit or a rollback, typically because an exception skipped its commit (see [Disposing Is Not a Rollback](../start/committing-safely.md#disposing-is-not-a-rollback)).

Resolution decides whether each file should ultimately survive or be reclaimed. That decision belongs to the application, because only the application knows whether the owning database row still exists.

Pass a callback to <xref:FulcrumFS.FileRepo.CleanAsync*> that decides, per <xref:FulcrumFS.FileId>, what to do. Both synchronous and asynchronous callback overloads are available.

```csharp
await repo.CleanAsync(
    TimeSpan.FromHours(24),
    async fileId =>
    {
        // The database is the source of truth: if a row references this
        // file, keep it; otherwise reclaim the bytes.
        bool referenced = await dbContext.Documents.AnyAsync(d => d.FileId == fileId);
        return referenced ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
    });
```

> [!IMPORTANT]
> The resolution callback must consult the same database (or other source of truth) that owns the file references. Returning <xref:FulcrumFS.IndeterminateResolution.Delete> for a file that a live database row references would orphan the row's reference. When in doubt, return <xref:FulcrumFS.IndeterminateResolution.Keep>; an extra orphan file costs disk but never breaks correctness.

A pass without a callback leaves indeterminate files exactly as they are. So a repository that is only ever cleaned without a callback keeps the files of every request that failed before its commit, and never carries out the deletions of such a request either. Schedule the pass with a callback, as in [Scheduling](#scheduling) below. An application that knows its database did not commit can also discard a transaction's files at once with <xref:FulcrumFS.FileRepoTransaction.RollbackAsync*> instead of leaving them to the cleaner (see [Rolling Back](adding-files.md#rolling-back)).

## Cleaning Without a Repository Instance

Cleanup does not require a live <xref:FulcrumFS.FileRepo>. The <xref:FulcrumFS.FileRepoCleaner> type runs a clean pass against a base directory on its own, which suits a separate maintenance process, a scheduled job, or a recovery tool that operates on an offline copy of the repository.

```csharp
var cleaner = new FileRepoCleaner(baseDirectory);
await cleaner.CleanAsync(TimeSpan.FromHours(24));
```

<xref:FulcrumFS.FileRepoCleaner> implements <xref:FulcrumFS.IFileRepoCleaner> and exposes the same <xref:FulcrumFS.FileRepoCleaner.CleanAsync*> overloads, including the indeterminate-resolution callbacks. Configure it with <xref:FulcrumFS.FileRepoCleaningOptions> when defaults are not enough.

With dependency injection, <xref:FulcrumFS.FileRepoServiceCollectionExtensions.AddFileRepoCleaner*> registers a <xref:FulcrumFS.FileRepoCleaner> created from the options system's <xref:FulcrumFS.FileRepoCleaningOptions> as a singleton that is also the <xref:FulcrumFS.IFileRepoCleaner>, and checks the options when the application starts. The options can be bound from configuration, base directory included, as described for the repository in [Binding From Configuration](configuring-a-repository.md#binding-from-configuration):

```csharp
builder.Services.AddFileRepoCleaner();
builder.Services.Configure<FileRepoCleaningOptions>(builder.Configuration.GetSection("FileRepo"));
```

Cleanup code written against <xref:FulcrumFS.IFileRepoCleaner> then runs unchanged in the application, where <xref:FulcrumFS.FileRepoServiceCollectionExtensions.AddFileRepo*> makes the repository the cleaner, and in a separate cleaning process.

The cleaner never changes a repository's [format version](../concepts/format-versions.md). It cleans every repository whose format it can clean, and refuses one that needs a newer version of FulcrumFS with a <xref:System.NotSupportedException> without touching it. A cleaner deployed separately from the application therefore has to be updated before the application upgrades the repositories it cleans.

## Scheduling

There is no built-in scheduler; you decide cadence. A common arrangement is a hosted background service that calls <xref:FulcrumFS.FileRepo.CleanAsync*> on an interval (for example hourly), passing a resolution callback that consults the database:

```csharp
public class CleanupHostedService(
    FileRepo repo, IDbContextFactory<AppDbContext> dbFactory, ILogger<CleanupHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);

                await repo.CleanAsync(
                    TimeSpan.FromHours(24),
                    async fileId => await db.Documents.AnyAsync(d => d.FileId == fileId, stoppingToken)
                        ? IndeterminateResolution.Keep
                        : IndeterminateResolution.Delete,
                    stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Whatever the pass could not finish is left for the next one.
                logger.LogError(ex, "Repository cleanup pass failed.");
            }
        }
    }
}
```

The call is wrapped in a try/catch because a pass that hits an I/O failure throws once it has finished (see [Running a Clean Pass](#running-a-clean-pass)), and an exception that escapes the loop ends the service, so one failed pass would stop all further cleanup; logging it and carrying on lets the next pass retry what was left.

Run cleanup after your scheduled backups, so that they capture deleted files before the cleaner reclaims them (see [Backups and Database Restores](backups-and-restores.md)).

## Next Steps

Here is where to go from here:

- [Deleting Files](deleting-files.md) - What cleanup reclaims.
- [Transactional Commit Model](../concepts/commit-model.md) - The indeterminate state.
- [Crash Recovery and Invariants](../concepts/crash-recovery.md) - What the cleaner completes after a crash.

</div>
