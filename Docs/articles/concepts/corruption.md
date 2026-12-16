<div class="article">

# Corruption Detection

A repository that is only changed through the API is never corrupt. This page lists what the library reports when something outside it, such as a partial restore or a file deleted by hand, has damaged a repository, and what each kind of damage throws.

<!-- TODO(format-v3): handlers become synchronous and take the repository; RebaseInconsistency and OrphanRebaseMarker go, and a kind for damage in the journal is added; rewrite this page -->

## Event and Kinds of Corruption

FulcrumFS surfaces detected repository corruption through the <xref:FulcrumFS.FileRepo.CorruptionDetected> event. The handler is a <xref:FulcrumFS.RepoCorruptionHandler> that receives a <xref:FulcrumFS.RepoCorruptionInfo> describing the issue: a <xref:FulcrumFS.RepoCorruptionKind>, the affected <xref:FulcrumFS.FileId>, an optional variant ID, and a descriptive message. Every code path that throws because of repository corruption fires this event first, so consumers can observe and repair corruption regardless of which entry point detected it.

The currently detected kinds are:

- <xref:FulcrumFS.RepoCorruptionKind.DanglingAlias> - an alias marker whose source data file is missing. Cannot occur during normal API usage; indicates external interference (a partial backup restore, manual file deletion, a crash recovery failure). Surfaced at the call site as <xref:FulcrumFS.DanglingAliasException> (a subtype of <xref:FulcrumFS.RepoFileNotFoundException>).
- <xref:FulcrumFS.RepoCorruptionKind.MalformedAlias> - an alias marker whose filename cannot be parsed or otherwise violates a structural invariant. The repository treats malformed alias markers as nonexistent.
- <xref:FulcrumFS.RepoCorruptionKind.DuplicateVariantEntry> - more than one file in a file group directory maps to the same logical variant slot: the same variant ID in the same generation (for example, two data files for the main file, or two alias markers for the same variant ID and generation). Entries of one variant ID in different generations are not damage; the highest generation counts (see [Repository Layout](repository-layout.md#data-files)). The slot cannot be safely resolved without manual intervention; throws <xref:FulcrumFS.RepoCorruptedException>.
- <xref:FulcrumFS.RepoCorruptionKind.RebaseInconsistency> - a rebase operation cannot be resumed because required files are missing (the chosen survivor has neither a materialized data file nor an alias marker, or the source data file is missing while the chosen variant is still an unmaterialized alias). Throws <xref:FulcrumFS.RepoCorruptedException>.
- <xref:FulcrumFS.RepoCorruptionKind.OrphanRebaseMarker> - a rebase marker observed with no source data, chosen data, or surviving alias dependents - residue from a rebase whose final marker-delete step was lost. Surfaced for visibility only; no exception is thrown and the marker is physically removed inline.

The handler is asynchronous (`Task`-returning) so consumers can perform I/O-bound logging or alerting work without resorting to sync-over-async. Handlers are awaited sequentially before the detecting operation returns, so keep them fast; any handler exception is not caught and will propagate out of the operation that fired the event.

```csharp
repo.CorruptionDetected += info =>
{
    logger.LogError(
        "Repository corruption detected: kind={Kind}, fileId={FileId}, variantId={VariantId}, message={Message}",
        info.Kind, info.FileId, info.VariantId, info.Message);
    return Task.CompletedTask;
};
```

In addition to the event, dangling aliases are surfaced at the call site:

- <xref:FulcrumFS.FileRepo.GetVariantAsync*> and <xref:FulcrumFS.FileRepo.OpenVariantAsync*> throw <xref:FulcrumFS.DanglingAliasException> (a subtype of <xref:FulcrumFS.RepoFileNotFoundException>).
- <xref:FulcrumFS.FileRepo.GetGroupAsync*> omits the dangling alias from <xref:FulcrumFS.RepoFileGroupInfo.VariantFiles> and exposes it via <xref:FulcrumFS.RepoFileGroupInfo.DanglingAliases>.
- Adding a variant over a dangling alias self-heals: the dangling marker is removed and the add proceeds normally.

See [Variant Aliasing](variant-aliasing.md#dangling-aliases) for the full dangling-alias model.

## Further Reading

These pages cover the rest of error handling:

- [Handling Errors and Failed Commits](../guides/exception-handling.md) - Every exception the repository throws, and the failure events.
- [Variant Aliasing](variant-aliasing.md) - Aliases, and what makes one dangling.

</div>
