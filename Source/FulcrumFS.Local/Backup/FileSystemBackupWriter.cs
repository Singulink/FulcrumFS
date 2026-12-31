using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace FulcrumFS.Backup;

/// <summary>
/// Writes a chain on a file-system target, and holds its lease (the plan's 10.2; see <see cref="FileSystemBackupChain"/> for how a chain is read and
/// <see cref="FileSystemBackupLease"/> for the lease).
/// </summary>
/// <remarks>
/// <para>
/// <b>A put</b> writes its content to a file under <c>temp/</c> and flushes that file. <b>The flush</b> renames the files of all puts into place, in any order,
/// and then flushes the directories that changed. So a name that can be seen always has its whole content on the disk. Between the renames and the flush of the
/// directories a file can be seen whose rename is not durable yet. If the process ends there, the next writer finds that file, and nothing that it makes
/// durable can survive a power loss that undoes the rename, because the file system keeps the order of metadata operations.</para>
/// <para>
/// <b>A commit</b> makes such a flush first, tests its condition, writes and flushes the object under <c>temp/</c>, renames it into place and flushes the
/// directory. <b>A deletion</b> is made at once, and the next flush makes it durable.</para>
/// <para>
/// <b>A replacement</b> is announced to whoever reads: from before the rename until the end of the call the key is named in a file under <c>temp/</c>, since
/// the file of the key can look as if it was missing meanwhile (see <see cref="FileSystemBackupChain"/>).</para>
/// <para>
/// <b>On Windows a directory cannot be flushed.</b> There each flush ends with one of the lock file, which writes the log of the volume (see
/// <see cref="FileSystemBackupLease.FlushVolumeLog"/>).</para>
/// <para>
/// <b>A flush of directories that fails ends the use of the writer:</b> every later call fails with the same kind of error. After such a failure the operating
/// system can take the changes for written, so that another flush would succeed without having done anything. The next writer begins with what is there.</para>
/// <para>
/// One flush, commit or deletion runs at a time, and the others wait for it. Puts run beside them.</para>
/// </remarks>
internal sealed class FileSystemBackupWriter : BackupChainWriter
{
    private const int CopyBufferSize = 128 * 1024;
    private const int MaxOpenAttempts = 5;

    private readonly FileSystemBackupChain _chain;
    private readonly FileSystemBackupLease _lease;
    private readonly BackupChecksum _checksum;

    // Whoever has it is the only one to change anything in the chain but temp/.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Neither is ever disposed: neither has a timer or gives out its wait handle, and their tokens can be used after the writer was disposed.
    private readonly CancellationTokenSource _ended = new();
    private readonly CancellationTokenSource _leaseLost = new();

    // The directories with changes that are not durable yet. Used with the gate only.
    private readonly HashSet<IAbsoluteDirectoryPath> _changedDirectories = [];

    // The file that names the keys whose files the call is replacing, if there are any. Used with the gate only.
    private FileStream? _replacing;

    // Guards what follows.
    private readonly Lock _sync = new();
    private readonly Dictionary<string, PendingPut> _pendingPuts = new(StringComparer.Ordinal);
    private readonly List<IAbsoluteFilePath> _replacedTempFiles = [];
    private int _runningPutCount;
    private BackupTargetException? _failure;
    private bool _isRemoved;
    private bool _isEnded;
    private bool _isAbandoned;

    private FileSystemBackupWriter(FileSystemBackupChain chain, FileSystemBackupLease lease, BackupChecksum checksum)
    {
        _chain = chain;
        _lease = lease;
        _checksum = checksum;
    }

    /// <inheritdoc/>
    public override CancellationToken LeaseLost => _leaseLost.Token;

    /// <summary>
    /// Gets the lease, for the tests: closing it is what the loss of the volume does to it.
    /// </summary>
    internal FileSystemBackupLease Lease => _lease;

    /// <summary>
    /// Takes the lease of a chain, clears what an earlier writer left in <c>temp/</c>, and creates the directories and the info file of a chain that is new.
    /// </summary>
    /// <exception cref="BackupTargetException">The chain could not be opened (see <see cref="BackupTarget.OpenWriterAsync"/>).</exception>
    public static FileSystemBackupWriter Open(FileSystemBackupChain chain, BackupChainOpenMode mode, BackupChecksum checksum)
    {
        try
        {
            var lease = TakeLease(chain, mode);

            try
            {
                // Looked for again, now that nobody else can remove the chain.
                bool isNew = !HasChainInfo(chain, mode);

                Prepare(chain, lease, isNew);
                chain.IsHeld = true;

                return new FileSystemBackupWriter(chain, lease, checksum);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The backup chain '{chain.Directory.PathDisplay}' could not be opened for writing.", ex);
        }
    }

    /// <inheritdoc/>
    public override async ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();
        cancellationToken.ThrowIfCancellationRequested();

        return await _chain.TryGetInfoAsync(key, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var info in _chain.List(prefix))
        {
            yield return info;

            ThrowIfNotUsable();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc/>
    public override async ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();
        cancellationToken.ThrowIfCancellationRequested();

        return await _chain.OpenReadAsync(key, offset, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();

        if (!FileSystemBackupChain.IsKey(key) || BackupChainLayout.IsCommitKey(key))
            throw new ArgumentException($"'{key}' is not the key of an object that is put without a commit.", nameof(key));

        lock (_sync)
        {
            ThrowIfRemovedLocked();
            _runningPutCount++;
        }

        try
        {
            bool keepsChecksum = _checksum is BackupChecksum.Crc32C && FileSystemBackupChain.GetMarkerPrefix(key) is not null;
            var written = await RunAsync(ct => WriteTempFileAsync(content, keepsChecksum, isCommit: false, ct), cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                // A put of the same key that was not flushed is replaced. A flush that runs can be moving its file just now, so the next one deletes it.
                if (_pendingPuts.TryGetValue(key, out var replaced))
                    _replacedTempFiles.Add(replaced.File);

                _pendingPuts[key] = new PendingPut(written.File, keepsChecksum ? written.Checksum : null);

                if (!_isEnded)
                    return;
            }

            // The writer ended meanwhile and has deleted its other files already.
            DeleteTempFile(written.File);
            ThrowIfNotUsable();
        }
        finally
        {
            lock (_sync)
                _runningPutCount--;
        }
    }

    /// <inheritdoc/>
    public override async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        await RunAloneAsync(
            async ct =>
            {
                await FlushAloneAsync(ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask<string> CommitAsync(string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();

        if (!BackupChainLayout.IsCommitKey(key))
            throw new ArgumentException($"'{key}' is not the key of an object that a commit puts.", nameof(key));

        return await RunAloneAsync(ct => CommitAloneAsync(key, content, condition, ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();

        foreach (string key in keys)
        {
            if (!FileSystemBackupChain.IsKey(key) || key is BackupChainLayout.ChainInfoFileKey)
                throw new ArgumentException($"'{key}' is not the key of an object that can be deleted.", nameof(keys));
        }

        return await RunAloneAsync(ct => DeleteAloneAsync(keys, ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask DeleteChainAsync(CancellationToken cancellationToken)
    {
        await RunAloneAsync(
            async ct =>
            {
                await DeleteChainAloneAsync(ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken,
            isRemoval: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the step that a call is making, deletes the files of the puts that were not flushed, and gives the lease up.
    /// </summary>
    public override ValueTask DisposeAsync() => EndAsync(isAbandoned: false);

    /// <summary>
    /// Ends the writer as the end of its process does, as far as that can be done from within, for the tests: what runs stops at its next step, nothing is
    /// flushed or deleted, and the lock file is closed as the operating system closes it.
    /// </summary>
    internal ValueTask AbandonAsync() => EndAsync(isAbandoned: true);

    private static bool HasChainInfo(FileSystemBackupChain chain, BackupChainOpenMode mode)
    {
        if (chain.HasChainInfo())
            return true;

        if (mode is BackupChainOpenMode.Existing)
            throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"The backup target has no chain '{chain.Directory.PathDisplay}'.");

        return false;
    }

    private static FileSystemBackupLease TakeLease(FileSystemBackupChain chain, BackupChainOpenMode mode)
    {
        for (int attempt = 1; ; attempt++)
        {
            chain.ThrowIfNotReachable();
            HasChainInfo(chain, mode);

            try
            {
                if (mode is BackupChainOpenMode.CreateIfMissing)
                    chain.Directory.Create();

                return FileSystemBackupLease.TryTake(chain.LockFile) ?? throw new BackupTargetException(
                    BackupTargetErrorKind.LeaseHeld, $"Another writer holds the backup chain '{chain.Directory.PathDisplay}'.");
            }
            catch (DirectoryNotFoundException) when (attempt < MaxOpenAttempts)
            {
                // Another writer has just removed the chain, or another chain of the repository that was the last one.
            }
        }
    }

    private static void Prepare(FileSystemBackupChain chain, FileSystemBackupLease lease, bool isNew)
    {
        // What cannot be deleted stays until the next writer: every name in it is used once.
        new RepoTempDirectory(chain.TempDirectory).Clear();
        chain.TempDirectory.Create();

        bool isMarked = FileSystemBackupChain.Exists(chain.InfoFile);

        // The mark comes before chain.info, so that nothing with a chain.info can be opened as a repository.
        if (isMarked)
            ThrowIfNoChain(chain);
        else
            InfoFile.CreateNewForBackupChain(chain.Address.RepositoryId, DateTime.UtcNow).Write(chain.Directory);

        if (isNew)
        {
            chain.Directory.CombineDirectory(BackupChainLayout.FilesDirectoryKey, PathOptions.None).Create();
            chain.Directory.CombineDirectory(BackupChainLayout.IndeterminateDirectoryKey, PathOptions.None).Create();
            chain.Directory.CombineDirectory(BackupChainLayout.BackupsDirectoryKey, PathOptions.None).Create();
        }

        if (isNew || !isMarked)
        {
            DurableIO.FlushDirectory(chain.Directory);
            DurableIO.FlushDirectory(chain.RepositoryDirectory);
            DurableIO.FlushDirectory(chain.TargetDirectory);

            if (OperatingSystem.IsWindows())
                lease.FlushVolumeLog();
        }
    }

    private static void ThrowIfNoChain(FileSystemBackupChain chain)
    {
        var result = InfoFile.Read(chain.Directory);

        if (result.Status is InfoFileReadStatus.Valid && result.File!.IsBackupChain)
            return;

        string problem = result.Status switch
        {
            InfoFileReadStatus.Valid => "does not mark a backup chain",
            InfoFileReadStatus.NewerFormat =>
                $"has format version {result.Versions.Format}, which is newer than this version of FulcrumFS supports ({InfoFile.SupportedVersion})",
            _ => $"cannot be read: {result.Problem}",
        };

        throw new BackupTargetException(BackupTargetErrorKind.Unsupported, $"The info file '{chain.InfoFile.PathDisplay}' of the backup chain {problem}.");
    }

    // Best effort: whoever opens the next writer clears the directory.
    private static void DeleteTempFile(IAbsoluteFilePath file) => file.TryDelete(out _);

    // --- Calls ---

    private void ThrowIfNotUsable()
    {
        lock (_sync)
            ThrowIfNotUsableLocked();
    }

    private void ThrowIfNotUsableLocked()
    {
        ObjectDisposedException.ThrowIf(_isEnded, this);

        if (_failure is not null)
            throw new BackupTargetException(_failure.Kind, _failure.Message, _failure);
    }

    private void ThrowIfRemovedLocked()
    {
        if (_isRemoved)
            throw new InvalidOperationException("The writer has removed its chain.");
    }

    // Runs a call off the thread of its caller, and stops it when the writer ends.
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);

        try
        {
            return await Task.Run(() => call(stop.Token), stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfNotUsable();
            throw;
        }
    }

    // Runs a call that has the gate.
    private async Task<T> RunAloneAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken, bool isRemoval = false)
    {
        ThrowIfNotUsable();

        return await RunAsync(
            async ct =>
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);

                try
                {
                    lock (_sync)
                    {
                        ThrowIfNotUsableLocked();

                        if (!isRemoval)
                            ThrowIfRemovedLocked();
                    }

                    return await call(ct).ConfigureAwait(false);
                }
                finally
                {
                    EndReplacements();
                    _gate.Release();
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EndAsync(bool isAbandoned)
    {
        lock (_sync)
        {
            if (_isEnded)
                return;

            _isEnded = true;
            _isAbandoned = isAbandoned;
        }

        await _ended.CancelAsync().ConfigureAwait(false);

        // The lease must not end while a call is still changing something.
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (isAbandoned)
                return;

            lock (_sync)
            {
                foreach (var put in _pendingPuts.Values)
                    DeleteTempFile(put.File);

                foreach (var file in _replacedTempFiles)
                    DeleteTempFile(file);
            }
        }
        finally
        {
            _lease.Dispose();
            _gate.Release();
        }
    }

    // --- The lease and failures ---

    private void ThrowIfLeaseIsLost()
    {
        try
        {
            _lease.Probe();
        }
        catch (Exception ex) when (ex is ObjectDisposedException || FileSystemBackupErrors.IsFileSystemError(ex))
        {
            Fail(new BackupTargetException(
                BackupTargetErrorKind.LeaseLost,
                $"The lock file of the backup chain '{_chain.Directory.PathDisplay}' can no longer be written. {ex.Message}",
                ex));
        }
    }

    // Ends the use of the writer, whose later calls fail in the same way.
    [DoesNotReturn]
    private void Fail(BackupTargetException exception)
    {
        lock (_sync)
            _failure ??= exception;

        // The callbacks run elsewhere, since one of them can wait for the call that is failing here.
        if (exception.Kind is BackupTargetErrorKind.LeaseLost)
            _leaseLost.CancelAsync().ObserveFailure();

        throw exception;
    }

    private void ThrowIfPutsAreNotFlushed()
    {
        lock (_sync)
        {
            if (_runningPutCount > 0 || _pendingPuts.Count > 0)
                throw new InvalidOperationException("A put is running or was not flushed.");
        }
    }

    private BackupTargetException GetInUseException(IAbsoluteFilePath file)
    {
        return new BackupTargetException(
            BackupTargetErrorKind.Unreachable, $"The file '{file.PathDisplay}' of the backup chain was held open for longer than the access wait.");
    }

    // --- Writing ---

    // Writes content to a new file under temp/ and flushes it. What the content throws comes out as it is.
    private async Task<WrittenFile> WriteTempFileAsync(BackupContent content, bool keepsChecksum, bool isCommit, CancellationToken cancellationToken)
    {
        var file = _chain.TempDirectory.CombineFile(RandomNumberGenerator.GetHexString(16, lowercase: true), PathOptions.None);
        bool isWritten = false;

        try
        {
            using var hash = isCommit ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            uint checksum;

            var target = CreateTempFile(file);

            await using (target.ConfigureAwait(false))
            {
                var source = await content.Open(cancellationToken).ConfigureAwait(false);

                await using (source.ConfigureAwait(false))
                    checksum = await CopyAsync(content, source, target, keepsChecksum, hash, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    DurableIO.FlushFile(target);
                }
                catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
                {
                    throw GetWriteException(ex);
                }
            }

            isWritten = true;
            return new WrittenFile(file, checksum, hash is null ? string.Empty : FileSystemBackupChain.GetTag(hash.GetHashAndReset()));
        }
        finally
        {
            if (!isWritten && !_isAbandoned)
                DeleteTempFile(file);
        }
    }

    // Copies content of the length and the checksum that it was said to have, and returns the checksum if it was computed.
    private static async Task<uint> CopyAsync(
        BackupContent content, Stream source, FileStream target, bool keepsChecksum, IncrementalHash? hash, CancellationToken cancellationToken)
    {
        bool hasChecksum = keepsChecksum || content.Crc32C is not null;
        var checksum = default(Crc32C);
        long length = 0;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);

        try
        {
            while (length <= content.Length)
            {
                int count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

                if (count is 0)
                    break;

                length += count;

                if (hasChecksum)
                    checksum.Append(buffer.AsSpan(0, count));

                hash?.AppendData(buffer, 0, count);

                try
                {
                    await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
                {
                    throw GetWriteException(ex);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (length != content.Length)
        {
            string actual = length > content.Length ? "more" : $"{length}";
            throw new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The content was to have {content.Length} bytes and has {actual}.");
        }

        if (content.Crc32C is { } expected && checksum.Value != expected)
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.Mismatch, $"The content was to have the CRC-32C {expected:x8} and has {checksum.Value:x8}.");
        }

        return checksum.Value;
    }

    private static BackupTargetException GetWriteException(Exception exception)
    {
        return FileSystemBackupErrors.Create("The content could not be written to the backup target.", exception);
    }

    private FileStream CreateTempFile(IAbsoluteFilePath file)
    {
        try
        {
            return file.OpenAsyncStream(FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"A file could not be created in '{_chain.TempDirectory.PathDisplay}'.", ex);
        }
    }

    private async Task FlushAloneAsync(CancellationToken cancellationToken)
    {
        ThrowIfLeaseIsLost();

        KeyValuePair<string, PendingPut>[] puts;
        IAbsoluteFilePath[] replacedTempFiles;

        lock (_sync)
        {
            puts = [.. _pendingPuts];
            replacedTempFiles = [.. _replacedTempFiles];
            _replacedTempFiles.Clear();
        }

        foreach (var file in replacedTempFiles)
            DeleteTempFile(file);

        foreach (var (key, put) in puts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await PlaceAsync(key, put, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                // Another put of the key can have taken its place, and is one for the next flush.
                if (_pendingPuts.TryGetValue(key, out var current) && current == put)
                    _pendingPuts.Remove(key);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        FlushDirectories();
    }

    private async Task<string> CommitAloneAsync(string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
    {
        await FlushAloneAsync(cancellationToken).ConfigureAwait(false);

        if (condition.Kind is not BackupConditionKind.None)
        {
            string? tag = (await _chain.TryGetInfoAsync(key, cancellationToken).ConfigureAwait(false))?.Tag;

            if (tag != condition.Tag)
                throw GetConflictException();
        }

        var written = await WriteTempFileAsync(content, keepsChecksum: false, isCommit: true, cancellationToken).ConfigureAwait(false);
        bool isMoved = false;

        try
        {
            ThrowIfLeaseIsLost();
            isMoved = await TryMoveAsync(written.File, key, condition.Kind is not BackupConditionKind.MustNotExist, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!isMoved && !_isAbandoned)
                DeleteTempFile(written.File);
        }

        if (!isMoved)
            throw GetConflictException();

        // From here on the object can be seen, so nothing stops the call any more.
        FlushDirectories();
        return written.Tag;

        BackupTargetException GetConflictException()
        {
            string problem = condition.Kind is BackupConditionKind.MustNotExist ? "is there already" : "is not there with the tag that was expected";
            return new BackupTargetException(BackupTargetErrorKind.Conflict, $"'{key}' of the backup chain '{_chain.Directory.PathDisplay}' {problem}.");
        }
    }

    // Moves the file of a put into place, with its checksum marker. A marker is there only while its data file is, whatever interrupts this.
    private async Task PlaceAsync(string key, PendingPut put, CancellationToken cancellationToken)
    {
        var file = _chain.GetFile(key);

        if (!put.IsPlaced)
        {
            if (!await TryMoveAsync(put.File, key, overwrite: false, cancellationToken).ConfigureAwait(false))
            {
                await DeleteMarkersAsync(key, cancellationToken).ConfigureAwait(false);
                await TryMoveAsync(put.File, key, overwrite: true, cancellationToken).ConfigureAwait(false);
            }

            put.IsPlaced = true;
        }

        if (put.Checksum is not { } checksum)
            return;

        string marker = $"{FileSystemBackupChain.GetMarkerPrefix(key)}{checksum:x8}";

        try
        {
            // One that is there already is from a flush that failed after it. One that cannot be created because it is being deleted is done without.
            var result = file.ParentDirectory.CombineFile(marker, PathOptions.None).TryCreateNew();

            if (result.Status is FileCreateStatus.DirectoryNotFound)
                result.ThrowIfFailed();
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The checksum of '{file.PathDisplay}' could not be written.", ex);
        }
    }

    // Moves a file into the place of a key, trying again for the access wait while something is in the way. Returns false if a file is there that is not to be
    // replaced.
    private async Task<bool> TryMoveAsync(IAbsoluteFilePath source, string key, bool overwrite, CancellationToken cancellationToken)
    {
        var file = _chain.GetFile(key);
        var retry = new FileSystemBackupRetry(_chain.AccessWait);
        bool hasCreatedDirectory = false;
        bool isAnnounced = !overwrite;

        while (true)
        {
            try
            {
                if (!isAnnounced)
                {
                    AnnounceReplacement(key);
                    isAnnounced = true;
                }

                var result = source.TryMoveToExclusive(file, overwrite);

                switch (result.Status)
                {
                    case FileMoveStatus.Moved:
                        _changedDirectories.Add(file.ParentDirectory);
                        return true;

                    case FileMoveStatus.DestinationExists:
                        return false;

                    case FileMoveStatus.DestinationDirectoryNotFound when !hasCreatedDirectory:
                        hasCreatedDirectory = true;
                        CreateDirectory(file.ParentDirectory);
                        continue;

                    case FileMoveStatus.RequiresCopy:
                        throw new BackupTargetException(
                            BackupTargetErrorKind.Unsupported,
                            $"The directory '{file.ParentDirectory.PathDisplay}' is on another volume than its backup chain.");

                    case FileMoveStatus.SourceInUse or FileMoveStatus.DestinationDeletePending when retry.CanRetry():
                        break;

                    case FileMoveStatus.SourceInUse or FileMoveStatus.DestinationDeletePending:
                        throw GetInUseException(file);

                    default:
                        result.ThrowIfFailed();
                        throw new InvalidOperationException($"The move ended with the status {result.Status}.");
                }
            }
            catch (UnauthorizedIOAccessException) when (OperatingSystem.IsWindows() && retry.CanRetry())
            {
                // Windows also denies access if somebody holds the file open that is to be replaced. Whoever did can have closed it by now, so this cannot be
                // told from access that is really denied, unless it goes on.
            }
            catch (UnauthorizedIOAccessException) when (OperatingSystem.IsWindows() && IsHeldOpen(file))
            {
                throw GetInUseException(file);
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsInUse(ex) && retry.CanRetry())
            {
                // Somebody still reads the file in which an earlier call has named its keys.
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
            {
                throw GetException(ex);
            }

            await FileSystemBackupRetry.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        BackupTargetException GetException(Exception ex)
        {
            return FileSystemBackupErrors.Create($"The file '{file.PathDisplay}' of the backup chain could not be put in its place.", ex);
        }
    }

    // Names a key whose file is about to be replaced, for whoever finds it missing meanwhile. It stays named until the call that has the gate ends, and not
    // only until the rename has ended, so that a listing that has just missed the file still finds the key.
    private void AnnounceReplacement(string key)
    {
        _replacing ??= _chain.ReplacingFile.OpenStream(FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0);
        _replacing.Write(Encoding.UTF8.GetBytes(key + "\n"));
    }

    private void EndReplacements()
    {
        if (_replacing is null)
            return;

        _replacing.Dispose();
        _replacing = null;

        if (!_isAbandoned)
            DeleteTempFile(_chain.ReplacingFile);
    }

    private static bool IsHeldOpen(IAbsoluteFilePath file)
    {
        try
        {
            file.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
            return false;
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            return FileSystemBackupErrors.IsInUse(ex);
        }
    }

    // Creates a directory in the chain, and those that it is in, but never the chain itself.
    private void CreateDirectory(IAbsoluteDirectoryPath directory)
    {
        if (directory.State is EntryState.Exists)
            return;

        if (directory.Equals(_chain.Directory))
            throw new DirectoryNotFoundException($"The directory '{directory.PathDisplay}' does not exist.");

        var parent = directory.ParentDirectory!;
        CreateDirectory(parent);
        directory.Create();
        _changedDirectories.Add(parent);
    }

    // Makes everything that was renamed, created or deleted before this durable.
    private void FlushDirectories()
    {
        if (_changedDirectories.Count is 0)
            return;

        try
        {
            foreach (var directory in _changedDirectories)
                DurableIO.FlushDirectory(directory);

            if (OperatingSystem.IsWindows())
                _lease.FlushVolumeLog();
        }
        catch (Exception ex) when (ex is ObjectDisposedException || FileSystemBackupErrors.IsFileSystemError(ex))
        {
            Fail(FileSystemBackupErrors.Create($"The changes of the backup chain '{_chain.Directory.PathDisplay}' could not be made durable.", ex));
        }

        _changedDirectories.Clear();
    }

    // --- Deleting ---

    private async Task<IReadOnlyList<BackupDeleteFailure>> DeleteAloneAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ThrowIfPutsAreNotFlushed();
        ThrowIfLeaseIsLost();

        var failures = new List<BackupDeleteFailure>();
        var groups = new HashSet<IAbsoluteDirectoryPath>();
        var remaining = new List<string>(keys);
        var retry = new FileSystemBackupRetry(_chain.AccessWait);
        bool isAnyMissing = false;

        while (true)
        {
            // Those that somebody holds open stay in the list. Each has had one attempt before the first wait.
            remaining.RemoveAll(key =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = _chain.GetFile(key);

                try
                {
                    var status = TryDeleteWithMarkers(key);
                    isAnyMissing |= status is FileDeleteStatus.NotFound or FileDeleteStatus.DirectoryNotFound;

                    if (status is FileDeleteStatus.Deleted && key.StartsWith(BackupChainLayout.FilesDirectoryKey + "/", StringComparison.Ordinal))
                        groups.Add(file.ParentDirectory);

                    return !IsInUse(status);
                }
                catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
                {
                    failures.Add(new(key, GetDeleteException(file, ex)));
                    return true;
                }
            });

            if (remaining.Count is 0 || !retry.CanRetry())
                break;

            await FileSystemBackupRetry.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (string key in remaining)
            failures.Add(new(key, GetInUseException(_chain.GetFile(key))));

        if (isAnyMissing)
            _chain.ThrowIfNotReachable();

        foreach (var group in groups)
            DeleteGroupIfEmpty(group);

        return failures;
    }

    // An empty group means nothing, so one that cannot be deleted is left.
    private void DeleteGroupIfEmpty(IAbsoluteDirectoryPath group)
    {
        try
        {
            if (!group.IsEmpty)
                return;

            group.Delete();
            SetDeleted(group);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
        }
    }

    private void SetDeleted(IAbsoluteDirectoryPath directory)
    {
        _changedDirectories.Remove(directory);
        _changedDirectories.Add(directory.ParentDirectory!);
    }

    private async Task DeleteChainAloneAsync(CancellationToken cancellationToken)
    {
        ThrowIfPutsAreNotFlushed();

        lock (_sync)
        {
            if (_isRemoved)
                return;
        }

        ThrowIfLeaseIsLost();

        // 1. Everything but chain.info and the machinery, with whatever else somebody has put there.
        foreach (var entry in ListEntries(_chain.Directory))
        {
            if (entry.Name is BackupChainLayout.ChainInfoFileKey or BackupChainLayout.InfoFileKey or FileRepoPaths.RepoLockFileName
                or BackupChainLayout.TempDirectoryKey)
            {
                continue;
            }

            await DeleteEntryAsync(entry, cancellationToken).ConfigureAwait(false);
        }

        FlushDirectories();
        ThrowIfLeaseIsLost();

        // 2. The end of the chain. The mark that keeps it from being opened as a repository is there for longer than it.
        await DeleteEntryAsync(_chain.ChainInfoFile, cancellationToken).ConfigureAwait(false);
        FlushDirectories();

        lock (_sync)
            _isRemoved = true;

        _chain.IsHeld = false;

        // 3. What is left means nothing. The directory of the repository goes with its last chain.
        TryRemove(() => _chain.TempDirectory.Delete(recursive: true));
        TryRemove(() => _chain.InfoFile.Delete());
        TryRemove(_lease.Remove);
        TryRemove(() => _chain.Directory.Delete());
        TryRemove(() => _chain.RepositoryDirectory.Delete());

        static void TryRemove(Action remove)
        {
            try
            {
                remove();
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
            {
            }
        }
    }

    private static List<IAbsolutePath> ListEntries(IAbsoluteDirectoryPath directory)
    {
        try
        {
            return [.. directory.GetChildEntries()];
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The directory '{directory.PathDisplay}' of the backup chain could not be listed.", ex);
        }
    }

    // Deletes a file, or a directory with all that is in it, trying each again for the access wait while somebody holds it open.
    private async Task DeleteEntryAsync(IAbsolutePath entry, CancellationToken cancellationToken)
    {
        var directory = entry as IAbsoluteDirectoryPath;

        if (directory is not null)
        {
            foreach (var child in ListEntries(directory))
                await DeleteEntryAsync(child, cancellationToken).ConfigureAwait(false);
        }

        var retry = new FileSystemBackupRetry(_chain.AccessWait);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (directory is not null)
                {
                    directory.Delete();
                    SetDeleted(directory);
                    return;
                }

                var file = (IAbsoluteFilePath)entry;

                if (!IsInUse(TryDelete(file)))
                    return;

                if (!retry.CanRetry())
                    throw GetInUseException(file);
            }
            catch (IOException) when (directory is not null && OperatingSystem.IsWindows() && retry.CanRetry())
            {
                // Somebody is just listing it, or still holds a file open that was deleted from it.
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
            {
                throw GetDeleteException(entry, ex);
            }

            await FileSystemBackupRetry.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeleteMarkersAsync(string key, CancellationToken cancellationToken)
    {
        List<IAbsoluteFilePath> markers;

        try
        {
            markers = _chain.GetMarkers(key);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw GetDeleteException(_chain.GetFile(key), ex);
        }

        foreach (var marker in markers)
            await DeleteEntryAsync(marker, cancellationToken).ConfigureAwait(false);
    }

    // Deletes the file of a key, and its checksum markers before it.
    private FileDeleteStatus TryDeleteWithMarkers(string key)
    {
        var file = _chain.GetFile(key);

        if (FileSystemBackupChain.GetMarkerPrefix(key) is not null && file.Exists)
        {
            foreach (var marker in _chain.GetMarkers(key))
            {
                var status = TryDelete(marker);

                if (IsInUse(status))
                    return status;
            }
        }

        return TryDelete(file);
    }

    private FileDeleteStatus TryDelete(IAbsoluteFilePath file)
    {
        var status = file.TryDelete().Status;

        if (status is FileDeleteStatus.Deleted)
            _changedDirectories.Add(file.ParentDirectory);

        return status;
    }

    private static bool IsInUse(FileDeleteStatus status) => status is FileDeleteStatus.InUse or FileDeleteStatus.DeletePending;

    private static BackupTargetException GetDeleteException(IAbsolutePath entry, Exception exception)
    {
        return FileSystemBackupErrors.Create($"'{entry.PathDisplay}' of the backup chain could not be deleted.", exception);
    }

    /// <summary>
    /// A file under <c>temp/</c> with its whole content, flushed.
    /// </summary>
    private readonly record struct WrittenFile(IAbsoluteFilePath File, uint Checksum, string Tag);

    /// <summary>
    /// A put that was not flushed yet.
    /// </summary>
    /// <param name="file">The file under <c>temp/</c>.</param>
    /// <param name="checksum">The checksum that is kept beside the file, if any.</param>
    private sealed class PendingPut(IAbsoluteFilePath file, uint? checksum)
    {
        public IAbsoluteFilePath File { get; } = file;

        public uint? Checksum { get; } = checksum;

        // Set once the file has been moved, if the flush can still fail for it. Used with the gate only.
        public bool IsPlaced { get; set; }
    }
}
