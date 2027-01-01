using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace FulcrumFS.Backup;

/// <summary>
/// Writes a chain on a file-system target, and holds its lease (the plan's 10.2; see <see cref="FileSystemBackupChain"/> for how a chain is read and
/// <see cref="FileSystemBackupLease"/> for the lease).
/// </summary>
/// <remarks>
/// <para>
/// <b>A put</b> writes its content to a file under <c>temp/</c> and flushes that file. <b>The flush</b> renames the files of all puts into place, in any order,
/// and then flushes the directories that changed. So a name that can be seen always has its whole content on the disk. Between the renames and the flush of the
/// directories a file can be seen whose rename is not durable yet. The process can end there, or the flush fail.</para>
/// <para>
/// <b>So the opening of a writer makes everything durable that the ones before it have changed,</b> before anything is read through it: whoever goes by what it
/// reads also writes to other volumes, which a power loss does not set back with this one. It cannot know which directories those were, and need not. It makes
/// a change of its own in the chain and flushes that, and the file system keeps the order of metadata operations: what is durable then includes every change
/// before it. A flush of the directories that an earlier writer changed would not do, since a file system can take a directory that has not changed since for
/// one that has nothing to flush.</para>
/// <para>
/// <b>A commit</b> makes such a flush first, tests its condition, writes and flushes the object under <c>temp/</c>, renames it into place and flushes the
/// directory. <b>A deletion</b> is made at once, and the next flush makes it durable.</para>
/// <para>
/// <b>A replacement</b> is announced to whoever reads: the key is named in a file under <c>temp/</c> before the rename, since the file of the key can look as if
/// it was missing meanwhile (see <see cref="FileSystemBackupChain"/>). Before the file of a key is deleted it is made durable that no replacement is under way,
/// so that no power loss leaves a key announced that is gone (see <see cref="FileSystemBackupReplacementsFile"/>).</para>
/// <para>
/// <b>On Windows each flush of directories ends with one of the lock file,</b> which writes the log of the volume (see
/// <see cref="FileSystemBackupLease.FlushVolumeLog"/>). The flush of a directory alone is said to do nothing on file systems other than NTFS.</para>
/// <para>
/// <b>Every call but a dispose begins by finding out whether the lease is still held,</b> those that read included. The chain is another's once the lease is
/// lost, so a call finds it out again right before each file that it moves into place or deletes, each checksum marker that it creates and each directory that
/// it deletes, and before every further attempt at one. The files of the puts and commits under <c>temp/</c> do without, since they are in nobody's way
/// there.</para>
/// <para>
/// <b>What a failure says:</b> of a call that has changed nothing that can be seen it has the kind that fits it, and otherwise it is
/// <see cref="BackupTargetErrorKind.Unreachable"/>, so that nobody takes a call for not carried out that was. That a flush has placed some of its puts and then
/// fails at another is no such change, since a put can be seen from its start on.</para>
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

    // How often a replacement has to be denied while nobody holds the file open until the access counts as denied.
    private const int MaxDeniedMoves = 5;

    // How long the lock file is tried again at most while something has it open.
    private static readonly TimeSpan _maxLeaseWait = TimeSpan.FromSeconds(2);

    private readonly FileSystemBackupChain _chain;
    private readonly FileSystemBackupLease _lease;
    private readonly FileSystemBackupReplacementsFile _replacements;
    private readonly BackupChecksum _checksum;

    // Whoever has it is the only one to change anything in the chain but temp/.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Neither is ever disposed: neither has a timer or gives out its wait handle, and their tokens can be used after the writer was disposed.
    private readonly CancellationTokenSource _ended = new();
    private readonly CancellationTokenSource _leaseLost = new();

    // Completed once the lease has been given up by the end of the writer.
    private readonly TaskCompletionSource _leaseGivenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The directories with changes that are not durable yet. Used with the gate only.
    private readonly HashSet<IAbsoluteDirectoryPath> _changedDirectories = [];

    // How many files and directories this writer has deleted. Used with the gate only.
    private long _deletionCount;

    // Guards what follows.
    private readonly Lock _sync = new();
    private readonly Dictionary<string, PendingPut> _pendingPuts = new(StringComparer.Ordinal);
    private readonly List<IAbsoluteFilePath> _replacedTempFiles = [];
    private int _runningPutCount;
    private BackupTargetException? _failure;
    private bool _isRemoved;
    private bool _isEnded;
    private bool _isAbandoned;

    private FileSystemBackupWriter(
        FileSystemBackupChain chain, FileSystemBackupLease lease, FileSystemBackupReplacementsFile replacements, BackupChecksum checksum)
    {
        _chain = chain;
        _lease = lease;
        _replacements = replacements;
        _checksum = checksum;
    }

    /// <inheritdoc/>
    public override CancellationToken LeaseLost => _leaseLost.Token;

    /// <summary>
    /// Gets the lease, for the tests: closing it is what the loss of the volume does to it.
    /// </summary>
    internal FileSystemBackupLease Lease => _lease;

    /// <summary>
    /// Gets the file in which the writer names what it replaces, for the tests.
    /// </summary>
    internal FileSystemBackupReplacementsFile Replacements => _replacements;

    /// <summary>
    /// Takes the lease of a chain, clears what an earlier writer left in <c>temp/</c>, creates the directories and the info file of a chain that is new, and
    /// makes everything durable that an earlier writer has changed.
    /// </summary>
    /// <remarks>
    /// The lease is waited for a little, since on Windows any other program that has the lock file open for a moment, such as a virus scanner, stands in its way
    /// as a writer does. So another writer is reported only after the access wait, or after 2 seconds if that is shorter.
    /// </remarks>
    /// <exception cref="BackupTargetException">The chain could not be opened (see <see cref="BackupTarget.OpenWriterAsync"/>).</exception>
    public static async Task<FileSystemBackupWriter> OpenAsync(
        FileSystemBackupChain chain, BackupChainOpenMode mode, BackupChecksum checksum, CancellationToken cancellationToken)
    {
        try
        {
            var lease = await TakeLeaseAsync(chain, mode, cancellationToken).ConfigureAwait(false);

            try
            {
                // Looked for again, now that nobody else can remove the chain.
                bool isNew = !HasChainInfo(chain, mode);

                PrepareChain(chain, isNew);
                var replacements = FileSystemBackupReplacementsFile.Open(chain.ReplacingFile, chain.AccessWait);

                try
                {
                    MakeEverythingDurable(chain, lease);
                }
                catch
                {
                    replacements.Dispose();
                    throw;
                }

                chain.IsHeld = true;
                return new FileSystemBackupWriter(chain, lease, replacements, checksum);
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
        ThrowIfLeaseIsLost();
        cancellationToken.ThrowIfCancellationRequested();

        return await _chain.TryGetInfoAsync(key, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfNotUsable();
        ThrowIfLeaseIsLost();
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
        ThrowIfLeaseIsLost();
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
            ThrowIfLeaseIsLost();

            bool keepsChecksum = _checksum is BackupChecksum.Crc32C && FileSystemBackupChain.GetMarkerPrefix(key) is not null;
            var written = await RunAsync(ct => WriteTempFileAsync(content, keepsChecksum, isCommit: false, ct), cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                if (!_isEnded)
                {
                    // A put of the same key that was not flushed is replaced. A flush that runs can be moving its file just now, so the next one deletes it.
                    if (_pendingPuts.TryGetValue(key, out var replaced))
                        _replacedTempFiles.Add(replaced.File);

                    _pendingPuts[key] = new PendingPut(written.File, keepsChecksum ? written.Checksum : null);
                    return;
                }
            }

            // The writer ended meanwhile and can have deleted its other files already. A flush that still runs must not find this one.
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

    private static async Task<FileSystemBackupLease> TakeLeaseAsync(FileSystemBackupChain chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        var retry = new FileSystemBackupRetry(chain.AccessWait < _maxLeaseWait ? chain.AccessWait : _maxLeaseWait);
        int missingCount = 0;

        while (true)
        {
            try
            {
                // Looked for before every attempt: whoever has the lock file can be removing the chain, and a new lock file must not be created in what is left
                // of it.
                chain.ThrowIfNotReachable();
                HasChainInfo(chain, mode);

                if (mode is BackupChainOpenMode.CreateIfMissing)
                    chain.Directory.Create();

                if (FileSystemBackupLease.TryTake(chain.LockFile) is { } lease)
                    return lease;

                if (!retry.CanRetry())
                {
                    throw new BackupTargetException(
                        BackupTargetErrorKind.LeaseHeld, $"Another writer holds the backup chain '{chain.Directory.PathDisplay}'.");
                }
            }
            catch (DirectoryNotFoundException) when (++missingCount < MaxOpenAttempts)
            {
                // Another writer has just removed the chain, or another chain of the repository that was the last one.
                continue;
            }
            catch (FileDeletePendingException) when (retry.CanRetry())
            {
                // Somebody has deleted the lock file while another program had it open. No writer has it, so it is an error of its own if that goes on.
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && IsAccessDenied(ex) && retry.CanRetry())
            {
                // Windows also denies access to what is in a directory that is just being deleted, as that of a chain is whose writer removes it. That cannot be
                // told from access that is really denied, unless it goes on. The look for chain.info has waited for that itself, so its failure is not one of these.
            }

            await FileSystemBackupRetry.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        static bool IsAccessDenied(Exception exception)
        {
            return exception is UnauthorizedAccessException or UnauthorizedIOAccessException;
        }
    }

    private static void PrepareChain(FileSystemBackupChain chain, bool isNew)
    {
        chain.TempDirectory.Create();

        // What is made there has to be on the volume of the chain, and what is in the place that a link leads to is not the chain's to delete.
        if (FileSystemBackupChain.IsLink(chain.TempDirectory))
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.Unsupported,
                $"The directory '{chain.TempDirectory.PathDisplay}' of the backup chain is a link to somewhere else. It is created again once the link is deleted.");
        }

        ClearTempDirectory(chain, isEndOfChain: false);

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
        }
    }

    // What cannot be deleted stays until the next writer: every name is used once, but that of the one file that is there for as long as the chain. At the
    // end of a chain that file goes too, and a chain that is made anew has one of the same name: so the lease is found out again before each entry.
    private static void ClearTempDirectory(FileSystemBackupChain chain, bool isEndOfChain, FileSystemBackupLease? lease = null)
    {
        foreach (var entry in ListEntries(chain.TempDirectory))
        {
            if (!isEndOfChain && entry.Name == chain.ReplacingFile.Name)
                continue;

            lease?.Probe();

            try
            {
                if (entry is IAbsoluteDirectoryPath directory && !FileSystemBackupChain.IsLink(directory))
                    directory.Delete(recursive: true);
                else
                    TryDeleteFileOrLink(entry);
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
            {
            }
        }
    }

    // Makes every change durable that was made in the chain before this, by whichever writer (see the remarks of the type). What it creates for that is empty,
    // so that it needs no more space than the commit does that whoever frees space begins with.
    private static void MakeEverythingDurable(FileSystemBackupChain chain, FileSystemBackupLease lease)
    {
        var file = GetNewTempFile(chain);

        try
        {
            using (var stream = file.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0))
                DurableIO.FlushFile(stream);

            DurableIO.FlushDirectory(chain.TempDirectory);

            if (OperatingSystem.IsWindows())
                lease.FlushVolumeLog();

            chain.Observer?.Invoke(FileSystemBackupStep.Durable);
        }
        finally
        {
            DeleteTempFile(file);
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

    private static IAbsoluteFilePath GetNewTempFile(FileSystemBackupChain chain)
    {
        return chain.TempDirectory.CombineFile(RandomNumberGenerator.GetHexString(16, lowercase: true), PathOptions.None);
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
                    EndReplacement();
                    _gate.Release();
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EndAsync(bool isAbandoned)
    {
        bool isFirst;

        lock (_sync)
        {
            isFirst = !_isEnded;

            if (isFirst)
            {
                _isEnded = true;
                _isAbandoned = isAbandoned;
            }
        }

        if (!isFirst)
        {
            // The one before can still be waiting for a call, and whoever disposes a writer goes by that its lease is given up then.
            await _leaseGivenUp.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            // Runs all that the content of a put or a commit has registered on its token, and then throws what that has thrown.
            await _ended.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            // The lease must not end while a call is still changing something.
            await _gate.WaitAsync().ConfigureAwait(false);

            try
            {
                if (!isAbandoned)
                    DeleteTempFilesOfPuts();
            }
            finally
            {
                _replacements.Dispose();
                _lease.Dispose();
                _gate.Release();
                _leaseGivenUp.SetResult();
            }
        }
    }

    private void DeleteTempFilesOfPuts()
    {
        lock (_sync)
        {
            foreach (var put in _pendingPuts.Values)
                DeleteTempFile(put.File);

            foreach (var file in _replacedTempFiles)
                DeleteTempFile(file);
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
            lock (_sync)
            {
                // The writer gave it up itself: it is being disposed, or has removed its chain.
                ThrowIfNotUsableLocked();

                if (_isRemoved)
                    return;
            }

            Fail(new BackupTargetException(
                BackupTargetErrorKind.LeaseLost,
                $"The lock file of the backup chain '{_chain.Directory.PathDisplay}' is no longer held. {ex.Message}",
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
        var file = GetNewTempFile(_chain);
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
            _chain.Observer?.Invoke(FileSystemBackupStep.Changing);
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

            // As for a put, only a key that is there is announced as one that is being replaced.
            if (condition.Kind is not BackupConditionKind.MustMatch)
                isMoved = await TryMoveAsync(written.File, key, overwrite: false, cancellationToken).ConfigureAwait(false);

            if (!isMoved && condition.Kind is not BackupConditionKind.MustNotExist)
                isMoved = await TryMoveAsync(written.File, key, overwrite: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!isMoved && !_isAbandoned)
                DeleteTempFile(written.File);
        }

        if (!isMoved)
            throw GetConflictException();

        // From here on the object can be seen, so nothing stops the call any more, and whatever fails leaves its outcome unknown.
        FlushDirectories();
        return written.Tag;

        BackupTargetException GetConflictException()
        {
            string problem = condition.Kind is BackupConditionKind.MustNotExist ? "is there already" : "is not there with the tag that was expected";
            return new BackupTargetException(BackupTargetErrorKind.Conflict, $"'{key}' of the backup chain '{_chain.Directory.PathDisplay}' {problem}.");
        }
    }

    // Moves the file of a put into place, with its checksum marker. A marker is there only while its data file is, whatever interrupts this. If somebody has
    // deleted a data file by hand, its marker can still be there, and says nothing of the new one. So markers go first, whether there is a file or not.
    private async Task PlaceAsync(string key, PendingPut put, CancellationToken cancellationToken)
    {
        var file = _chain.GetFile(key);

        if (!put.IsPlaced)
        {
            await DeleteMarkersAsync(key, cancellationToken).ConfigureAwait(false);

            if (!await TryMoveAsync(put.File, key, overwrite: false, cancellationToken).ConfigureAwait(false))
                await TryMoveAsync(put.File, key, overwrite: true, cancellationToken).ConfigureAwait(false);

            put.IsPlaced = true;
        }

        if (put.Checksum is not { } checksum)
            return;

        string marker = $"{FileSystemBackupChain.GetMarkerPrefix(key)}{checksum:x8}";

        // The file can be that of the next writer by now, which the checksum would not be for.
        ThrowIfLeaseIsLost();

        try
        {
            _chain.Observer?.Invoke(FileSystemBackupStep.Changing);

            // One that is there already is from a flush that failed after it. One that cannot be created because it is being deleted is done without.
            var result = file.ParentDirectory.CombineFile(marker, PathOptions.None).TryCreateNew();

            if (result.Status is FileCreateStatus.DirectoryNotFound)
                result.ThrowIfFailed();
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.CreateAfterChange($"The checksum of '{file.PathDisplay}' could not be written.", ex);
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
        int deniedCount = 0;

        while (true)
        {
            // Before every attempt: a file that comes late could replace one of the next writer.
            ThrowIfLeaseIsLost();

            try
            {
                if (!isAnnounced)
                {
                    _replacements.Announce(key);
                    isAnnounced = true;
                }

                _chain.Observer?.Invoke(FileSystemBackupStep.Changing);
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
            catch (UnauthorizedIOAccessException) when (OperatingSystem.IsWindows() && ++deniedCount < MaxDeniedMoves)
            {
                // The last one who held it open can have closed it just now.
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsInUse(ex) && retry.CanRetry())
            {
                // Where the file system says of a file that is held open that it is in use.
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

    private void EndReplacement()
    {
        if (_isAbandoned)
            return;

        try
        {
            // Without the lease the file is the next writer's, which has said at its opening that nothing is under way.
            _lease.Probe();
            _replacements.End();
        }
        catch (Exception ex) when (ex is ObjectDisposedException || FileSystemBackupErrors.IsFileSystemError(ex))
        {
            // The volume or the lease has gone, which the next call finds out.
        }
    }

    // Makes durable that no replacement is under way, before the file of a key is deleted.
    private void SettleReplacements()
    {
        try
        {
            if (_replacements.Settle())
                _chain.Observer?.Invoke(FileSystemBackupStep.ReplacementsDurable);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The file '{_chain.ReplacingFile.PathDisplay}' of the backup chain could not be flushed.", ex);
        }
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
            {
                _chain.Observer?.Invoke(FileSystemBackupStep.Changing);
                DurableIO.FlushDirectory(directory);
            }

            if (OperatingSystem.IsWindows())
                _lease.FlushVolumeLog();

            _chain.Observer?.Invoke(FileSystemBackupStep.Durable);
        }
        catch (Exception ex) when (ex is ObjectDisposedException || FileSystemBackupErrors.IsFileSystemError(ex))
        {
            ThrowIfLeaseIsLost();
            Fail(FileSystemBackupErrors.CreateAfterChange($"The changes of the backup chain '{_chain.Directory.PathDisplay}' could not be made durable.", ex));
        }

        _changedDirectories.Clear();
    }

    // --- Deleting ---

    private async Task<IReadOnlyList<BackupDeleteFailure>> DeleteAloneAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ThrowIfPutsAreNotFlushed();
        ThrowIfLeaseIsLost();

        try
        {
            if (keys.Count > 0)
                SettleReplacements();
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.OutOfSpace)
        {
            // Some file systems need space even for that, and a deletion is what gives it. The next writer puts right what a power loss could leave then.
        }

        long deletionCount = _deletionCount;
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

        try
        {
            if (isAnyMissing)
                _chain.ThrowIfNotReachable();
        }
        catch (BackupTargetException ex) when (_deletionCount != deletionCount)
        {
            throw FileSystemBackupErrors.CreateAfterChange("The keys were deleted only in part.", ex);
        }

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

            ThrowIfLeaseIsLost();
            _chain.Observer?.Invoke(FileSystemBackupStep.Changing);
            group.Delete();
            SetDeleted(group);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
        }
    }

    private void SetDeleted(IAbsoluteDirectoryPath directory)
    {
        _deletionCount++;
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
        long deletionCount = _deletionCount;

        try
        {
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
            SettleReplacements();

            // 2. The end of the chain. The mark that keeps it from being opened as a repository is there for longer than it.
            await DeleteEntryAsync(_chain.ChainInfoFile, cancellationToken).ConfigureAwait(false);
            FlushDirectories();
            ThrowIfLeaseIsLost();
        }
        catch (BackupTargetException ex) when (
            _deletionCount != deletionCount && ex.Kind is not (BackupTargetErrorKind.Unreachable or BackupTargetErrorKind.LeaseLost))
        {
            throw FileSystemBackupErrors.CreateAfterChange("The backup chain was removed only in part.", ex);
        }

        lock (_sync)
            _isRemoved = true;

        _chain.IsHeld = false;

        // 3. What is left means nothing. The directory of the repository goes with its last chain. Without the lease it can be the beginning of a new chain.
        _replacements.Dispose();
        TryRemove(() =>
        {
            _lease.Probe();

            if (!FileSystemBackupChain.IsLink(_chain.TempDirectory))
                ClearTempDirectory(_chain, isEndOfChain: true, _lease);

            _lease.Probe();
            _chain.TempDirectory.Delete();
        });
        TryRemove(() =>
        {
            _lease.Probe();
            _chain.InfoFile.Delete();
        });
        TryRemove(() =>
        {
            _lease.Probe();
            _lease.Remove();
        });
        TryRemove(() => _chain.Directory.Delete());
        TryRemove(() => _chain.RepositoryDirectory.Delete());

        void TryRemove(Action remove)
        {
            try
            {
                _chain.Observer?.Invoke(FileSystemBackupStep.Changing);
                remove();
            }
            catch (Exception ex) when (ex is ObjectDisposedException || FileSystemBackupErrors.IsFileSystemError(ex))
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

    // Deletes a file, or a directory with all that is in it, trying each again for the access wait while somebody holds it open. Of a link to a directory, which
    // somebody can have put into the chain, it deletes the link and nothing else.
    private async Task DeleteEntryAsync(IAbsolutePath entry, CancellationToken cancellationToken)
    {
        var directory = entry as IAbsoluteDirectoryPath;
        bool isLink;

        try
        {
            isLink = directory is not null && FileSystemBackupChain.IsLink(directory);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw GetDeleteException(entry, ex);
        }

        if (directory is not null && !isLink)
        {
            foreach (var child in ListEntries(directory))
                await DeleteEntryAsync(child, cancellationToken).ConfigureAwait(false);
        }

        var retry = new FileSystemBackupRetry(_chain.AccessWait);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfLeaseIsLost();

            try
            {
                if (directory is not null)
                {
                    _chain.Observer?.Invoke(FileSystemBackupStep.Changing);

                    if (isLink)
                        TryDeleteFileOrLink(directory);
                    else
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
        catch (DirectoryNotFoundException)
        {
            // The group is new. Whether the target is there shows when something is put into it.
            return;
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw GetDeleteException(_chain.GetFile(key), ex);
        }

        foreach (var marker in markers)
            await DeleteEntryAsync(marker, cancellationToken).ConfigureAwait(false);
    }

    // Deletes the file of a key, and its checksum markers before it, each only while the lease is held.
    private FileDeleteStatus TryDeleteWithMarkers(string key)
    {
        var file = _chain.GetFile(key);

        if (FileSystemBackupChain.GetMarkerPrefix(key) is not null && file.Exists)
        {
            foreach (var marker in _chain.GetMarkers(key))
            {
                ThrowIfLeaseIsLost();
                var status = TryDelete(marker);

                if (IsInUse(status))
                    return status;
            }
        }

        ThrowIfLeaseIsLost();
        return TryDelete(file);
    }

    private FileDeleteStatus TryDelete(IAbsoluteFilePath file)
    {
        _chain.Observer?.Invoke(FileSystemBackupStep.Changing);
        var status = file.TryDelete().Status;

        if (status is FileDeleteStatus.Deleted)
        {
            _deletionCount++;
            _changedDirectories.Add(file.ParentDirectory);
        }

        return status;
    }

    // Deletes a file or a link, and never what a link leads to. A link to a directory is deleted like a directory on Windows and like a file on Unix.
    private static void TryDeleteFileOrLink(IAbsolutePath entry)
    {
        if (entry is IAbsoluteFilePath file)
            file.TryDelete();
        else if (OperatingSystem.IsWindows())
            ((IAbsoluteDirectoryPath)entry).Delete();
        else
            entry.ParentDirectory!.CombineFile(entry.Name, PathOptions.None).TryDelete();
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
