# FulcrumFS Version History

## Version 3.0

In development on the `format-v3` branch. This section grows as the work lands.

### Breaking changes

- A variant whose pipeline makes no changes is always stored as an alias of its source. The option `AliasWhenVariantSourceUnchanged` of `FileProcessingPipeline` and the matching parameter of `FileProcessor.ToPipeline` are gone
- `ThrowWhenMainSourceUnchanged` is now `UnchangedMainSourceMode`, an enum with the values `Store` (the default) and `Throw`, also as the parameter of `ToPipeline`
- A `FileSourceUnchangedException` that a processor throws itself fails the add of a variant, where it stored an alias if the option was set. A processor reports that it made no changes through its result
- `RepoVariantPendingCleanupException` is gone: a retired variant can be added again at once, whatever its retirement left on disk
- `CorruptionDetected` is no longer on `IFileRepo`. It is an event of `FileRepo`, whose handlers receive the `FileRepo`: subscribe to it where the repository is created. Through the interfaces, damage shows in the exceptions that a call throws (`RepoCorruptedException`, `DanglingAliasException`) and in `IRepoFileGroup.DanglingAliases`
- `FileProcessingContext` has no `FileId`, and its constructors have no `fileId` parameter. The ID of a new file is generated once its pipeline has run, so a pipeline that fails uses none, and sequential IDs follow the order in which files were stored and not the order in which their adds began
- `IFileRepo` and `IRepoFile` promise less about a stream that is open when its file is replaced or removed: it either goes on reading the content it was opened on or fails with an `IOException`, and never returns content of two versions. An implementation may do either. The streams of `FileRepo` go on reading, as before
- The FulcrumFS packages depend on each other's exact version, so all of them have to be updated together. A backup target of a package with another version than `Singulink.FulcrumFS` cannot be created, and `UseBackupServices` refuses such a `Singulink.FulcrumFS.Local`: both throw an `InvalidOperationException` that names both versions. Where a type no longer loads because of the difference, it is a `TypeLoadException` of the runtime

### New

- New `MaxTransactionIdleTime` option of `FileRepoOptions`, 24 hours by default: a housekeeping run rolls back a transaction that is not staged and through which no call was made for longer, so a transaction that the application never ends does not keep its files for good. The limit makes no run due of its own, and a transaction that holds nothing is never idle. Later calls on it throw a `RepoTransactionFinishedException` whose reason is `Idle`, and `TransactionsRolledBackAsIdle` of the run's result counts them
- New package `Singulink.FulcrumFS.S3` with `S3BackupTarget`, a backup target in a bucket of an object storage service with the S3 protocol and atomic conditional writes. It is tested against SeaweedFS, and not yet against AWS S3 and Cloudflare R2
- New `SntpTimeSource`, the reference time source that a backup policy needs by default. It checks the system clock against several time servers by SNTP, and answers only if more than half of them, and at least two, are within 1 second of each other
- New `ReplaceVariantAsync` on `IFileRepo` and `FileRepo`, which generates a variant and the variants its pipeline declares again while the old content stays readable
- New `FileId.TryFormat` overloads, and `ISpanFormattable` and `IUtf8SpanFormattable` on `FileId`, to write an ID into a buffer without allocating
- New `FileId.IsValidGuid` to check a GUID without creating a `FileId`
- New `ImageSourceValidationOptions.MaxDecodedSize`, which limits the total size in bytes of the decoded pixels of an image over all the frames that are kept. The other maximums apply to each frame, so a small animated PNG could decode to hundreds of MB within them

### Fixes

- `ImageProcessingOptions.MaxFrames` kept one frame too many of an animated PNG whose default image is not part of the animation
- With `ImageReorientMode.PreferNormal`, reorienting an image made the processor forget that `MaxFrames` had removed frames, so `AvoidReencoding` kept the source with all its frames

## Version 2.3.3

- On Linux and macOS, processing a video could hang forever: the output of ffprobe and of FFmpeg's stream compatibility checks was only read once the program had exited, so a program that wrote more than 64 KB of it (such as ffprobe's description of a file with a few dozen streams or one large tag, or FFmpeg's warnings about a damaged file) blocked and never exited. The output is now read while the program runs, as it already was on Windows, and the output of the compatibility checks is no longer kept
- When FFmpeg or ffprobe fails, the exception keeps only the last 256 K characters of its standard error instead of all of it
- XLSX and XLSM validation read the whole `[Content_Types].xml` entry into memory, so a small file that inflates to a huge entry could use hundreds of MB. The entry is now searched as it is read, and one larger than 64 MB is invalid
- ODT, ODS, ODP and EPUB validation reads at most 256 characters of the `mimetype` entry, and a longer entry is invalid
- An image whose pixel count is above about 2.1 billion (65536 x 65536, for example) passed `MaxPixels` and could fail `MinPixels`, because the count wrapped around. It is now counted correctly
- Images and PDF pages that are expected to encode to more than 20 MB are encoded to a work file instead of memory
- The memory stream pool that the processors share keeps at most 64 MB of free small blocks and 128 MB of free large buffers, so it shrinks back after a burst of work instead of keeping the most it ever handed out

## Version 2.3.2

- Videos with rotation metadata are no longer rotated twice when they are processed with hardware acceleration on FFmpeg 9.1 or later, which keeps that metadata on hardware decoded frames. This affected every `HardwareAccelerationKind` other than `None` (the default) and `DecodeOnly`
- Earlier FFmpeg versions are still supported. An app that uses hardware acceleration should update FulcrumFS before it moves to FFmpeg 9.1

## Version 2.3.1

- The assemblies are built with the Singulink.CodeAnalysis analyzer, so a project that uses the analyzer no longer gets warning SCA1025 for them
- The packages depend on Singulink.CodeAnalysis 1.0.0, which provides the `[NonCopyable]` attribute and brings the analyzer to the projects that use FulcrumFS
- Requires Singulink.Threading 3.2.1 and Singulink.IO.FileSystem 3.3.0 or later

## Version 2.3

Disposing a transaction no longer rolls it back. A database commit can take effect although its call throws, for example when the connection is lost before the server's answer arrives; the exception then skips the repository commit, and the rollback that disposal made deleted files that a committed row references. A transaction that is disposed without having been committed or rolled back now leaves its files indeterminate for cleanup to resolve, as a crash at that point does. Apps that relied on disposal to discard files should call `RollbackAsync` where they know that their database did not commit, and must run cleanup with a resolution callback.

### Changes

- Disposing a `FileRepoTransaction` or a `FileRepoStagedTransaction` that was neither committed nor rolled back no longer rolls it back: the files it added, the files an ordinary transaction deleted and the files whose deletion a staged transaction staged stay readable and are left indeterminate
- The next `CleanAsync` with a resolution callback keeps the files the callback keeps and deletes the others; a pass without a callback leaves them, so a repository that is never cleaned with a callback keeps the files of every transaction that was disposed without a commit
- To discard a transaction's files at once, as disposal did, call `RollbackAsync` before the transaction is disposed, and only where the database commit has certainly not been attempted; `RollbackAsync` itself is unchanged
- A commit that is cancelled before it starts still leaves the transaction open, but disposing that transaction now leaves its files indeterminate instead of rolling it back
- Disposing a transaction no longer waits for access to the repository and no longer raises `TransactionCompletionFailed`
- `IFileRepoTransaction` and `IFileRepoStagedTransaction` require the same of every implementation

### Fixes

- Variant aliases are more resilient under rare conditions: an alias stays readable while the variant it points to is being retired, and fetches and adds no longer fail or report a dangling alias when a retirement or a cleanup pass changes the alias at the same moment

## Version 2.2

The repository options now work with the .NET options system: they can be bound from configuration, registered with `AddFileRepo` and `AddFileRepoCleaner`, and validated when the application starts. The breaking changes only affect apps that subclass the options classes or use a base directory whose names are not friendly.

### Breaking changes

- `FileRepoOptions` and `FileRepoCleaningOptions` are sealed
- The `BaseDirectory` of both options, and the constructors that take one, throw an `ArgumentException` for a path with names that are not friendly, such as one that ends with a space or a dot, or `CON` on Windows

### Fixes

- A variant add that followed a failed attempt whose working files could not be deleted, such as a file still held open on Windows, failed with "already exists"
- A failed alias variant add could leave its working directory in the repository's temp directory and its source stream open
- An add with `leaveOpen: false` that failed before processing started left the source stream open
- An add whose cleanup also failed threw the cleanup's exception instead of its own, and could leave its working directory behind
- Binding `FileRepoOptions` from configuration without `MinimumFormatVersion` threw from the binder; the version now stays unset and the `FileRepo` constructor reports it
- `ImageProcessingOptions.SourceValidation` with a minimum greater than its maximum made every image fail; setting it now throws
- The options' `BaseDirectory` is annotated as nullable, matching that it is `null` while it is not set
- `ImageProcessingOptions.ReorientMode` rejects undefined values, and `DocumentPdfConversionProcessingOptions.SourceFormats` rejects `null` entries
- On Linux and macOS, enumerating a repository while files were being deleted could leave other files out, and a cleanup pass could fail when a transaction ended during it

### New

- New `AddFileRepo` and `AddFileRepoCleaner` registration methods, which validate the options when the application starts
- The options can be bound from configuration, including `BaseDirectory` with the reflection-based binder
- New `IsFrozen` and `Validate()` on `FileRepoOptions` and `FileRepoCleaningOptions`
- New `FileRepo.BaseDirectory` and `FileRepoCleaner.BaseDirectory`
- New `RepoFormatVersion.Unspecified`, the value of `MinimumFormatVersion` while it is not set

Requires Singulink.IO.FileSystem 3.2.1 or later.

## Version 2.1

### Fixes

- A deletion's indeterminate marker could be removed while a transaction still relied on it, so a crash after the application's database commit could leave the file with nothing for the cleaner to resolve
- Deleting a file that another transaction is adding could lose the deletion's record; it now waits briefly and then throws `RepoFileBusyException`
- Committing a disposed transaction returned normally without committing anything; it now throws `ObjectDisposedException`
- A `TransactionCompletionFailed` handler that acted on its transaction deadlocked when a file added and then deleted in that transaction could not be removed
- On a storage volume that stopped answering, a commit or rollback waited `MaxAccessWaitOrRetryTime` once for each file instead of once
- When a repository initialized again after a health check, the working files of adds in progress were deleted, so those adds failed
- A deletion recorded in a committed delete journal was reported as a failed commit when finishing it threw
- Updated ImageSharp to 4.1.3, which fixes security advisories GHSA-j3p4-wp97-rph4, GHSA-gwg2-r3hj-4w44 and GHSA-wmxv-xphr-5c9g

### New

- New `FileId.ToOrderedBytes` and `FileId.FromOrderedBytes` for storing IDs in ordered binary columns, with sequential IDs sorting by creation

## Version 2.0.2

- Fixed: the `FileId` equality operators threw for `null` operands

## Version 2.0.1

- The assemblies are strong-named

## Version 2.0

First release of the 2.x line; see the documentation.
