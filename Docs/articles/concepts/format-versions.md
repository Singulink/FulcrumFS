<div class="article">

# Repository Format Versions

A repository records the version of its on-disk format, and every process that uses or cleans it must support that version. This page describes the versions, how to choose one, and how repositories move to a newer one.

<!-- TODO(format-v3): describe format version 3 and its info file; Version1 and Version2 can no longer be created, a version 2 repository is converted in place, and the cleaner is gone; rewrite this page -->

### What the format version is

The info file records the version of the on-disk format, so that a library never misreads a repository written by a newer one. A library never changes the format of a repository on its own: an existing repository keeps its version until the application configures a newer one.

## What the Info File Declares

The info file is a small text file of `key=value` lines. Three keys describe the format:

- `version` is the format version of the repository, and the version a library must support for full access: opening it with a <xref:FulcrumFS.FileRepo> to add, delete and fetch files.
- `read-compat-version` is the version a library must support to read files from the repository with a read-only <xref:FulcrumFS.FileRepo>. When it is missing, it is the same as `version`.
- `clean-compat-version` is the version a library must support to clean the repository. When it is missing, it is the same as `version`.

A format change that only adds new kinds of entries, without changing how files are stored, keeps `read-compat-version` at 1. Version 2 is such a change: it adds [delete journals](repository-layout.md#delete-journals), which record many deletions in one file, to the cleanup directory, which a FulcrumFS 1.0.x cleaner does not know and would leave undeleted, so a version 2 info file declares `read-compat-version=1` and `clean-compat-version=2`. A version 1 info file, as FulcrumFS 1.0.x writes it, has only `version=1` and the time the repository was created.

## Choosing the Version

The format version is chosen with <xref:FulcrumFS.FileRepoOptions.MinimumFormatVersion?displayProperty=nameWithType>, which every repository must set, usually through the constructor. It is the lowest version the repository has once a <xref:FulcrumFS.FileRepo> has opened it, not an exact version:

```csharp
var repo = new FileRepo(baseDir, RepoFormatVersion.Version2, options => {
    options.DeleteMode = DeleteMode.DeferredUntilClean;
});
```

There are three choices:

| Version | Use it when | Effect |
|---|---|---|
| <xref:FulcrumFS.RepoFormatVersion.Version1> | Any process that uses or cleans the repositories still runs FulcrumFS 1.0.x. | Repositories stay compatible with FulcrumFS 1.0.x. Transactions record their deletions with a marker per file. |
| <xref:FulcrumFS.RepoFormatVersion.Version2> | Every process that uses or cleans the repositories runs FulcrumFS 2.0 or later. | Staged transactions, and ordinary ones that commit two or more deletions in a deferred delete mode, record their deletions in one delete journal. FulcrumFS 1.0.x refuses the repositories. |
| <xref:FulcrumFS.RepoFormatVersion.Latest> | The application owns the repositories exclusively. | Repositories always have the newest format of the library in use, and are upgraded when the library is updated to one with a newer format. |

The option governs only the creation and upgrade of repositories:

- <xref:FulcrumFS.FileRepo.EnsureCreated*> creates a new repository at the configured version.
- An existing repository with an older version is upgraded when the <xref:FulcrumFS.FileRepo> is initialized, which <xref:FulcrumFS.FileRepo.EnsureCreated*> and <xref:FulcrumFS.FileRepo.EnsureInitialized*> both do, and the first operation does if neither has been called. The upgrade is made while the instance holds the repository lock and before any operation runs: the info file is replaced in one atomic step and flushed to disk, keeping the time the repository was created.
- A repository with a newer version that the library supports is used with full access and is not changed.

The option is not a precondition: an older repository is upgraded, not refused. <xref:FulcrumFS.FileRepo.FormatVersion?displayProperty=nameWithType> reports the version a repository actually has, which is the configured version or a newer one. Nothing behaves differently for the application on a version 1 repository: a feature that needs a newer format falls back to behavior that is the same from the caller's point of view. Today that is one feature, the delete journal: on a version 1 repository a staged transaction records its deletions with a marker per file, exactly as an ordinary transaction does, and an ordinary transaction commits each of its deletions with a delete marker of its own. A future feature that cannot fall back will throw a <xref:System.NotSupportedException> that names the version it needs.

> [!NOTE]
> The package version and the format version are independent: updating to FulcrumFS 2.0 changes nothing on disk until the application chooses <xref:FulcrumFS.RepoFormatVersion.Version2> or <xref:FulcrumFS.RepoFormatVersion.Latest>. Options bound from configuration must set <xref:FulcrumFS.FileRepoOptions.MinimumFormatVersion> too: there is no default, and the <xref:FulcrumFS.FileRepo> constructor throws an <xref:System.ArgumentException> that names the choices when it is missing.

## Upgrading Repositories Used by Several Processes

An application that shares its repositories with other processes, such as a cleanup job deployed on its own or a second application, upgrades them in two steps:

1. Update every process that uses or cleans the repositories to FulcrumFS 2.0 or later, keeping <xref:FulcrumFS.RepoFormatVersion.Version1>. Processes on different library versions work side by side on version 1 repositories.
2. Once every process has been updated, set <xref:FulcrumFS.RepoFormatVersion.Version2> in the applications that write to the repositories. Each repository is upgraded the next time one of them initializes it.

> [!IMPORTANT]
> Upgrading is one-way. Once a repository has been upgraded, a FulcrumFS 1.0.x process fails with a <xref:System.NotSupportedException> when it opens or cleans the repository, and nothing downgrades it.

## Older Libraries and Newer Repositories

A library refuses full access to a repository whose `version` is newer than it supports, and its cleaner refuses a repository whose `clean-compat-version` is newer than it supports. Both throw a <xref:System.NotSupportedException> and change nothing. A <xref:FulcrumFS.FileRepo> opened in [read-only mode](../guides/read-only-repositories.md) only needs the `read-compat-version` to be supported, so a library can still read files from a newer repository whose format change only added entries. FulcrumFS 1.0.x has no read-only mode.

## The Cleaner Never Changes the Format

A clean pass never writes the info file. A <xref:FulcrumFS.FileRepoCleaner> does not hold the repository lock, so it could not upgrade a repository safely, and it cleans every repository whose `clean-compat-version` it supports, whatever its version. <xref:FulcrumFS.FileRepo.CleanAsync*?displayProperty=nameWithType> initializes its <xref:FulcrumFS.FileRepo> first, like any other operation, so the minimum format version configured on that instance applies to it as usual.

## Further Reading

These pages cover what the format versions affect:

- [Configuring a Repository](../guides/configuring-a-repository.md) - Setting the minimum format version.
- [Repository Layout](repository-layout.md) - The info file and the rest of the directory tree.
- [Reading From Another Process](../guides/read-only-repositories.md) - Reading a repository whose format is newer.

</div>
