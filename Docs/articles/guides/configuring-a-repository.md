<div class="article">

# Configuring a Repository

[Getting Started](../start/getting-started.md) creates a repository with the options it needs. This guide covers the rest: the options, registering a repository with dependency injection, binding the options from configuration, the format version, file IDs and where to put the repository.

## Options

A repository is configured with <xref:FulcrumFS.FileRepoOptions>. The constructor of <xref:FulcrumFS.FileRepo> takes the two required options, the base directory and the minimum format version, and an optional callback that sets the others:

```csharp
var repo = new FileRepo(baseDir, RepoFormatVersion.Version2, options => {
    options.FileIdMode = FileIdMode.Sequential;   // the IDs go into an indexed database column
    options.DeleteMode = DeleteMode.DeferredUntilClean;   // the default, set here for clarity
});
```

<!-- TODO(format-v3): DeleteMode is replaced by the required removal rule, MarkerFileLogging is removed, and Housekeeping, MinimumFreeSpace, MaxDatabaseCommitTime, the classifier and the resolver are new; update this table -->

| Option | Default | When to change it |
|---|---|---|
| <xref:FulcrumFS.FileRepoOptions.BaseDirectory> | Required | Always: the directory of the repository (see [Where to Put the Repository](#where-to-put-the-repository)). |
| <xref:FulcrumFS.FileRepoOptions.MinimumFormatVersion> | Required | Always (see [Choosing the Format Version](#choosing-the-format-version)). |
| <xref:FulcrumFS.FileRepoOptions.DeleteMode> | <xref:FulcrumFS.DeleteMode.DeferredUntilClean> | Rarely: when deleted files need no grace period (see [Choosing a Delete Mode](deleting-files.md#choosing-a-delete-mode)). |
| <xref:FulcrumFS.FileRepoOptions.FileIdMode> | <xref:FulcrumFS.FileIdMode.Secure> | When the IDs go into an indexed database column and are never shown to untrusted parties (see [Choosing the File ID Mode](#choosing-the-file-id-mode)). |
| <xref:FulcrumFS.FileRepoOptions.ReadOnly> | `false` | In a second process that only reads the repository (see [Reading From Another Process](read-only-repositories.md)). |
| <xref:FulcrumFS.FileRepoOptions.HealthCheckInterval> | 15 seconds | To notice a storage volume that stops answering sooner or later. |
| <xref:FulcrumFS.FileRepoOptions.MaxAccessWaitOrRetryTime> | 8 seconds | To change how long an operation waits for an inaccessible repository before it throws a <xref:System.TimeoutException>. |
| <xref:FulcrumFS.FileRepoOptions.MarkerFileLogging> | <xref:FulcrumFS.RepoLoggingMode.HumanReadable> | To change how information and errors are logged to marker files. |

The most commonly set option is <xref:FulcrumFS.FileRepoOptions.DeleteMode>, which controls whether deletions take effect immediately or are deferred until a cleanup pass runs (see the [Deleting Files](deleting-files.md) guide).

The <xref:FulcrumFS.FileRepo> constructor checks the options and freezes them, after which their setters throw (see <xref:FulcrumFS.FileRepoOptions.IsFrozen>). Its exception lists every problem, such as a required option that options bound from configuration leave unset. <xref:FulcrumFS.FileRepoOptions.Validate*> makes the same check without freezing them.

<!-- TODO(format-v3): FileRepoCleaner and FileRepoCleaningOptions are removed in v3 -->

<xref:FulcrumFS.FileRepoCleaningOptions> work the same way with <xref:FulcrumFS.FileRepoCleaner>.

## Registering With Dependency Injection

A <xref:FulcrumFS.FileRepo> is intended to live for the lifetime of the application, so register it as a singleton rather than constructing one per request. The instance is thread-safe and supports many concurrent transactions. Code that only uses the repository can depend on the <xref:FulcrumFS.IFileRepo> interface that it implements instead; see [Coding Against the Repository Interface](../concepts/repository-abstraction.md).

<!-- TODO(format-v3): IFileRepoCleaner and AddFileRepoCleaner are removed in v3, and opening a repository waits for the lock -->

<xref:FulcrumFS.FileRepoServiceCollectionExtensions.AddFileRepo*> registers a repository that is created from the options system's <xref:FulcrumFS.FileRepoOptions>, as a singleton that is also the <xref:FulcrumFS.IFileRepo> and <xref:FulcrumFS.IFileRepoCleaner> of the application. The options are checked when the application starts, so that invalid options, such as a section in `appsettings.json` that leaves out the format version, stop it from starting with a message that lists every problem. The repository is created the first time it is resolved; call <xref:FulcrumFS.FileRepo.EnsureCreated*> on it at startup:

```csharp
builder.Services.AddFileRepo(options => {
    options.BaseDirectory = DirectoryPath.ParseAbsolute(@"C:\AppData\PhotoApp\Files");
    options.MinimumFormatVersion = RepoFormatVersion.Version2;
    options.DeleteMode = DeleteMode.DeferredUntilClean;
});

var app = builder.Build();
app.Services.GetRequiredService<FileRepo>().EnsureCreated();   // creates the repository if needed and opens it
```

<xref:FulcrumFS.FileRepoServiceCollectionExtensions.AddFileRepoCleaner*> does the same for a <xref:FulcrumFS.FileRepoCleaner>, for a process that only cleans a repository.

<xref:FulcrumFS.FileRepo.EnsureCreated*> creates the repository if it does not exist yet, or repairs a partially created one, and opens it: the instance takes the repository lock and upgrades an older repository to the minimum format version.

> [!IMPORTANT]
> Call <xref:FulcrumFS.FileRepo.EnsureCreated*> once at application startup, before any other repository operation. Because it also opens the repository, a problem such as a format this library cannot use surfaces at startup rather than on the first request. It does not wait for the repository lock: if another process still holds the repository, for example the previous instance of the application while it shuts down, it throws an <xref:System.IO.IOException>.

## Binding From Configuration

The options can also come from configuration, such as a section in `appsettings.json`, base directory included:

```json
"FileRepo": {
  "BaseDirectory": "C:\\AppData\\PhotoApp\\Files",
  "MinimumFormatVersion": "Version2"
}
```

```csharp
builder.Services.AddFileRepo();
builder.Services.Configure<FileRepoOptions>(builder.Configuration.GetSection("FileRepo"));
```

The reflection-based configuration binder (`Configure<T>(section)`, `Bind()` and `Get<T>()`) reads the base directory with the type converter of Singulink.IO.FileSystem. That converter reads a path as `ParseAbsolute` does with `PathOptions.None`, and so keeps every name as written.

> [!NOTE]
> <xref:FulcrumFS.FileRepoOptions.BaseDirectory> only accepts paths with friendly names. A typo in the configuration, such as a trailing space or dot, makes binding throw an <xref:System.ArgumentException> that names the option and the path. The application then stops at startup, instead of creating a directory with that literal name, which many tools handle badly.

`DirectoryPath.ParseAbsolute` uses `PathOptions.NoUnfriendlyNames` by default, so the paths it parses in code meet this rule.

The configuration binding source generator, which native AOT and trimmed applications use, does not use type converters and leaves the base directory unset. In those applications, parse the base directory in code, in the action passed to <xref:FulcrumFS.FileRepoServiceCollectionExtensions.AddFileRepo*>, and bind the other options from configuration.

## Choosing the Format Version

<!-- TODO(format-v3): v3 accepts only Version3 and Latest, and rejects Version1 and Version2; update this section -->

<xref:FulcrumFS.FileRepoOptions.MinimumFormatVersion> has no default, because the right version depends on which processes use the repository. It is the lowest version the repository has once it is open: a new repository is created at the version you choose, an existing one with an older version is upgraded to it when <xref:FulcrumFS.FileRepo.EnsureCreated*> opens it, and one with a newer version keeps it. Choose it as follows:

| Version | Use it when |
|---|---|
| <xref:FulcrumFS.RepoFormatVersion.Version1> | Any process that uses or cleans the repository, including a separately deployed cleanup job, still runs FulcrumFS 1.0.x. |
| <xref:FulcrumFS.RepoFormatVersion.Version2> | Every such process runs FulcrumFS 2.0 or later. This is the right choice for a new application. |
| <xref:FulcrumFS.RepoFormatVersion.Latest> | The application owns the repository exclusively and should always use the newest format of the library. |

The API works the same with every version. See [Repository Format Versions](../concepts/format-versions.md) for what each version contains and how to upgrade repositories that several processes share.

## Choosing the File ID Mode

<xref:FulcrumFS.FileRepoOptions.FileIdMode> decides how the repository creates the <xref:FulcrumFS.FileId> of each new file:

| Mode | The IDs | Choose it when |
|---|---|---|
| <xref:FulcrumFS.FileIdMode.Secure> (default) | Random, and cannot be predicted | Anyone who knows an ID can reach the file, for example through a URL |
| <xref:FulcrumFS.FileIdMode.Sequential> | Ordered by creation time, so they append to a database index instead of scattering across it; someone who knows one ID can guess others | The IDs are stored in an indexed database column and are not shown to untrusted parties |

Changing the mode does not affect existing file IDs: the repository keeps working, and only new IDs follow the new mode. The mode applies to the whole repository, so files that need different modes go in separate repositories. [File Groups](../concepts/repository-layout.md#file-groups) describes how the IDs are made.

## Storing File IDs in a Database

Store file IDs in a fixed 16-byte binary column, written with <xref:FulcrumFS.FileId.ToOrderedBytes*> and read back with <xref:FulcrumFS.FileId.FromOrderedBytes*>: `binary(16)` on SQL Server, and `bytea` or `BLOB` on other databases.

```csharp
byte[] column = fileId.ToOrderedBytes();         // the value to store in the binary(16) column
FileId fromRow = FileId.FromOrderedBytes(column); // the same ID, read back from the row
```

The ordered encoding puts the version nibble in front of the timestamp. Databases compare binary values byte by byte, so sequential IDs then sort in the order they were created, and after every secure ID. An index over the column receives new sequential IDs at its end, where B-tree inserts append, instead of splitting pages throughout the index.

The encoding matters most for a repository that switches its <xref:FulcrumFS.FileRepoOptions.FileIdMode> from <xref:FulcrumFS.FileIdMode.Secure> to <xref:FulcrumFS.FileIdMode.Sequential>. The plain RFC 9562 byte order, which <xref:System.Guid.ToByteArray(System.Boolean)?displayProperty=nameWithType> returns with `bigEndian: true`, would put the new IDs in the wrong place. In that order, a version 7 ID starts with the high byte of its timestamp, which is `0x01` from late 2004 to late 2039, while the first bytes of version 4 IDs are random. The new sequential IDs would all land in a narrow band in the middle of the old ones, where every insert splits a page.

SQL Server's `uniqueidentifier` type is no alternative, because it orders values by their last six bytes first, which are random in both kinds of ID.

> [!WARNING]
> The ordered encoding is not RFC 9562 byte order. Do not mix the two in one column: the same ID has different bytes in each, so lookups miss and the order is inconsistent.

## Where to Put the Repository

FulcrumFS layers on top of a normal file system, so the only hard requirement is a directory on a local file system that the process can read and write: a local disk, or block storage that the operating system mounts as a local file system, such as an iSCSI or SAN volume or a cloud block volume.

> [!IMPORTANT]
> Network file systems, such as NFS mounts and SMB shares, are not supported for a repository that is written to or cleaned. To use a repository from several machines, use an implementation of <xref:FulcrumFS.IFileRepo> made for that instead of a shared folder (see [Coding Against the Repository Interface](../concepts/repository-abstraction.md)).

#### Why a network share does not work

Transactions and the cleaner coordinate through file locks. On Linux and macOS, .NET emulates them with advisory locks. When a file is on an NFS or SMB mount, or on a file system that .NET cannot identify, .NET does not take the shared lock that a transaction holds on a file it is deleting. A cleanup pass there could remove the record of a deletion that the transaction has not committed yet.

For the same reason, do not turn off .NET's file locking (the `DOTNET_SYSTEM_IO_DISABLEFILELOCKING` environment variable, or the `System.IO.DisableFileLocking` runtime setting) in an application that uses a repository on Linux or macOS.

#### Keeping scanners away

Pick a base directory that lives on the same volume as your application's data and is excluded from any file indexer or antivirus on-access scanner. The repository writes lots of small marker files during normal operation, and a busy scanner can noticeably slow things down.

## Next Steps

Here is where to go from here:

- [Adding and Committing Files](adding-files.md) - Transactions, commits and rollbacks.
- [Repository Format Versions](../concepts/format-versions.md) - What each format version contains, and upgrading.
- [Reading From Another Process](read-only-repositories.md) - Opening a repository read-only.

</div>
