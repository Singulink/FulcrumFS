using System.Security.Cryptography;

namespace FulcrumFS.Backup;

/// <summary>
/// The directory of a chain on a file-system target: where its files are, and how they are read. A reader and a writer of the chain read through it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A file that is missing is believed to be missing only if the target is there.</b> A volume that has gone would otherwise look like a chain that lost
/// everything. For a reader that is the directory of the target, since its chain need not be there. For a writer it is the info file of the chain, which is
/// there from the opening of the writer to the removal of the chain (see <see cref="IsHeld"/>).</para>
/// <para>
/// <b>The tag</b> of an object that a commit puts is a hash of its content, so that it is the same whoever computes it and nothing has to keep it. The others
/// have none, and a listing gives none.</para>
/// <para>
/// <b>The checksum</b> of a data file is in the name of its marker (see <see cref="BackupChecksumMarker"/>). A writer deletes the markers of a data file before
/// it replaces or deletes the file, and creates the new one after the file is in place, so a marker that is seen both before and after a look at the file
/// belongs to what was seen. One counts only if it is the only one for its variant and generation, and if there is only one data file of these.</para>
/// </remarks>
internal sealed class FileSystemBackupChain
{
    private volatile bool _isHeld;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemBackupChain"/> class. Nothing is looked at.
    /// </summary>
    /// <param name="targetDirectory">The directory of the target.</param>
    /// <param name="address">Which chain it is.</param>
    /// <param name="accessWait">How long a file that somebody holds open is tried again.</param>
    public FileSystemBackupChain(IAbsoluteDirectoryPath targetDirectory, BackupChainAddress address, TimeSpan accessWait)
    {
        Address = address;
        AccessWait = accessWait;
        TargetDirectory = targetDirectory;
        RepositoryDirectory = targetDirectory.CombineDirectory(address.RepositoryId.ToString("D"), PathOptions.None);
        Directory = RepositoryDirectory.CombineDirectory(address.ChainId.ToString("D"), PathOptions.None);
        TempDirectory = Directory.CombineDirectory(BackupChainLayout.TempDirectoryKey, PathOptions.None);
        LockFile = Directory.CombineFile(FileRepoPaths.RepoLockFileName, PathOptions.None);
        InfoFile = Directory.CombineFile(BackupChainLayout.InfoFileKey, PathOptions.None);
        ChainInfoFile = Directory.CombineFile(BackupChainLayout.ChainInfoFileKey, PathOptions.None);
    }

    /// <summary>
    /// Gets which chain it is.
    /// </summary>
    public BackupChainAddress Address { get; }

    /// <summary>
    /// Gets how long a file that somebody holds open is tried again before the call fails.
    /// </summary>
    public TimeSpan AccessWait { get; }

    /// <summary>
    /// Gets the directory of the target, which holds a directory for each repository.
    /// </summary>
    public IAbsoluteDirectoryPath TargetDirectory { get; }

    /// <summary>
    /// Gets the directory of the repository on the target, which holds a directory for each chain.
    /// </summary>
    public IAbsoluteDirectoryPath RepositoryDirectory { get; }

    /// <summary>
    /// Gets the directory of the chain.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Gets the directory of what is being written.
    /// </summary>
    public IAbsoluteDirectoryPath TempDirectory { get; }

    /// <summary>
    /// Gets the lock file (see <see cref="FileSystemBackupLease"/>).
    /// </summary>
    public IAbsoluteFilePath LockFile { get; }

    /// <summary>
    /// Gets the file that marks the directory as a chain (see <see cref="InfoFile.IsBackupChain"/>).
    /// </summary>
    public IAbsoluteFilePath InfoFile { get; }

    /// <summary>
    /// Gets the file of the identity and the state of the chain, <c>chain.info</c>.
    /// </summary>
    public IAbsoluteFilePath ChainInfoFile { get; }

    /// <summary>
    /// Gets or sets a value indicating whether a writer holds the chain through this instance, so that its info file has to be there.
    /// </summary>
    public bool IsHeld
    {
        get => _isHeld;
        set => _isHeld = value;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the text is a key that can be there: one of a chain, and not the name of a checksum marker.
    /// </summary>
    public static bool IsKey(string key)
    {
        return BackupChainLayout.IsKey(key) && !BackupChecksumMarker.TryParseName(key.AsSpan(key.LastIndexOf('/') + 1), out _, out _, out _);
    }

    /// <summary>
    /// Returns the tag of an object that a commit puts, for the SHA-256 of its content.
    /// </summary>
    public static string GetTag(ReadOnlySpan<byte> hash) => Convert.ToHexStringLower(hash[..16]);

    /// <summary>
    /// Returns the text that the names of the checksum markers of a key begin with, or <see langword="null"/> if it has none: only a data file in a group does.
    /// </summary>
    public static string? GetMarkerPrefix(string key)
    {
        // The names in the other directories can look like that of a data file.
        return key.StartsWith(BackupChainLayout.FilesDirectoryKey + "/", StringComparison.Ordinal)
            ? GetMarkerPrefixOfName(key[(key.LastIndexOf('/') + 1)..])
            : null;
    }

    /// <summary>
    /// Gets the file of a key.
    /// </summary>
    public IAbsoluteFilePath GetFile(string key) => Directory.CombineFile(key, PathFormat.Universal, PathOptions.None);

    /// <summary>
    /// Throws if the target, or the chain that a writer holds, is not there.
    /// </summary>
    /// <exception cref="BackupTargetException">It is not there or cannot be looked at.</exception>
    public void ThrowIfNotReachable()
    {
        FileSystemBackupErrors.ThrowIfTargetIsMissing(TargetDirectory);

        // Looked at again afterwards, since the writer can be removing the chain meanwhile.
        if (IsHeld && !Exists(InfoFile) && IsHeld)
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.Unreachable, $"The backup chain '{Directory.PathDisplay}' is no longer there: '{InfoFile.Name}' is missing.");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if the chain has a <c>chain.info</c>.
    /// </summary>
    /// <exception cref="BackupTargetException">The target is not there or cannot be looked at.</exception>
    public bool HasChainInfo()
    {
        if (Exists(ChainInfoFile))
            return true;

        ThrowIfNotReachable();
        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if a file exists. Whether the target is there is not checked if it does not.
    /// </summary>
    /// <exception cref="BackupTargetException">The file cannot be looked at.</exception>
    public static bool Exists(IAbsoluteFilePath file)
    {
        try
        {
            return file.State is EntryState.Exists;
        }
        catch (FileDeletePendingException)
        {
            return false;
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The file '{file.PathDisplay}' of the backup chain could not be looked at.", ex);
        }
    }

    /// <summary>
    /// Gets what is there under a key, or <see langword="null"/> if nothing is.
    /// </summary>
    /// <exception cref="BackupTargetException">The target is not there or cannot be read.</exception>
    public async ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
    {
        if (!IsKey(key))
            return null;

        // The tag of the others is computed from the content.
        if (BackupChainLayout.IsCommitKey(key))
        {
            var stream = await TryOpenAsync(key, cancellationToken).ConfigureAwait(false);

            if (stream is null)
                return null;

            await using (stream.ConfigureAwait(false))
                return await GetInfoAsync(key, stream, null, cancellationToken).ConfigureAwait(false);
        }

        var info = Exists(GetFile(key)) ? TryGetInfo(key) : null;

        if (info is null)
            ThrowIfNotReachable();

        return info;
    }

    /// <summary>
    /// Opens an object for reading from an offset.
    /// </summary>
    /// <exception cref="BackupTargetException">The key is missing, the object is shorter than the offset, or the target is not there or cannot be read.
    /// </exception>
    public async ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        bool isKey = IsKey(key);
        uint? checksum = isKey ? TryGetChecksum(key) : null;
        var stream = isKey ? await TryOpenAsync(key, cancellationToken).ConfigureAwait(false) : null;

        if (stream is null)
            throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"The backup chain '{Directory.PathDisplay}' has no '{key}'.");

        try
        {
            var info = await GetInfoAsync(key, stream, checksum, cancellationToken).ConfigureAwait(false);

            if (offset > info.Length)
            {
                throw new BackupTargetException(
                    BackupTargetErrorKind.Mismatch, $"The file '{stream.Name}' has {info.Length} bytes, and is to be read from offset {offset}.");
            }

            stream.Position = offset;
            return new BackupObjectStream(info, new FileSystemBackupStream(stream, info.Length - offset));
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Lists the objects whose key begins with a prefix, in the order of the keys (see <see cref="BackupKeyOrder"/>). A directory is read when its turn comes.
    /// </summary>
    /// <exception cref="BackupTargetException">The target is not there or cannot be read, at the start or after some of the objects.</exception>
    public IEnumerable<BackupObjectInfo> List(string prefix)
    {
        ThrowIfNotReachable();

        // What the root holds, in the order of the keys.
        foreach (var info in ListFiles(BackupChainLayout.BackupsDirectoryKey + "/", prefix))
            yield return info;

        if (BackupChainLayout.ChainInfoFileKey.StartsWith(prefix, StringComparison.Ordinal) && Exists(ChainInfoFile) &&
            TryGetInfo(BackupChainLayout.ChainInfoFileKey) is { } chainInfo)
        {
            yield return chainInfo;
        }

        foreach (string shard in ListDirectories(BackupChainLayout.FilesDirectoryKey + "/", prefix))
        {
            foreach (string innerShard in ListDirectories(shard, prefix))
            {
                foreach (string group in ListDirectories(innerShard, prefix))
                {
                    foreach (var info in ListFiles(group, prefix))
                        yield return info;
                }
            }
        }

        foreach (var info in ListFiles(BackupChainLayout.IndeterminateDirectoryKey + "/", prefix))
            yield return info;
    }

    /// <summary>
    /// Returns the checksum markers of a key, or none if it can have none.
    /// </summary>
    /// <exception cref="IOException">The group could not be listed.</exception>
    /// <exception cref="DirectoryNotFoundException">There is no such group.</exception>
    public List<IAbsoluteFilePath> GetMarkers(string key)
    {
        var markers = new List<IAbsoluteFilePath>();

        if (GetMarkerPrefix(key) is not { } markerPrefix)
            return markers;

        foreach (var entry in GetFile(key).ParentDirectory.GetChildFiles())
        {
            if (entry.Name.StartsWith(markerPrefix, StringComparison.Ordinal) && BackupChecksumMarker.TryParseName(entry.Name, out _, out _, out _))
                markers.Add(entry);
        }

        return markers;
    }

    private static string? GetMarkerPrefixOfName(string name)
    {
        var entry = RepoGroupEntry.Parse(name);

        return entry.Kind is RepoGroupEntryKind.Main or RepoGroupEntryKind.Data
            ? BackupChecksumMarker.GetName(entry.VariantId, entry.Generation, 0)[..^Crc32C.HexLength]
            : null;
    }

    // Reads the checksum of a key from its marker. Null if there is none, or if it cannot be said that the marker belongs to the file.
    private uint? TryGetChecksum(string key)
    {
        if (GetMarkerPrefix(key) is not { } markerPrefix)
            return null;

        var file = GetFile(key);
        uint? checksum = null;

        try
        {
            foreach (var entry in file.ParentDirectory.GetChildFiles())
            {
                if (entry.Name.StartsWith(markerPrefix, StringComparison.Ordinal))
                {
                    if (!BackupChecksumMarker.TryParseName(entry.Name, out _, out _, out uint value))
                        continue;

                    if (checksum is not null)
                        return null;

                    checksum = value;
                }
                else if (entry.Name != file.Name && GetMarkerPrefixOfName(entry.Name) == markerPrefix)
                {
                    return null;
                }
            }
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            // A marker is never required. What is wrong with the group shows when the file is looked at.
            return null;
        }

        return checksum;
    }

    // Without the tag. Null if the file has gone.
    private BackupObjectInfo? TryGetInfo(string key)
    {
        var file = GetFile(key);
        uint? checksum = TryGetChecksum(key);
        long length;

        try
        {
            length = file.Length;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or FileDeletePendingException)
        {
            return null;
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The file '{file.PathDisplay}' of the backup chain could not be looked at.", ex);
        }

        return new BackupObjectInfo(key, length, null, checksum is not null && TryGetChecksum(key) == checksum ? checksum : null);
    }

    // The info of an object that is open, with its tag, and the checksum that was read before it was opened if that is still there. The stream can be anywhere
    // afterwards.
    private async ValueTask<BackupObjectInfo> GetInfoAsync(string key, FileStream stream, uint? checksum, CancellationToken cancellationToken)
    {
        try
        {
            string? tag = null;

            if (BackupChainLayout.IsCommitKey(key))
                tag = GetTag(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));

            return new BackupObjectInfo(key, stream.Length, tag, checksum is not null && TryGetChecksum(key) == checksum ? checksum : null);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The file '{stream.Name}' of the backup chain could not be read.", ex);
        }
    }

    // Opens the file of a key, or returns null if it is not there. A writer looks for whoever is in its way by opening the file exclusively for a moment on
    // Windows, and a virus scanner can do the same.
    private async ValueTask<FileStream?> TryOpenAsync(string key, CancellationToken cancellationToken)
    {
        var file = GetFile(key);
        var retry = new FileSystemBackupRetry(AccessWait);

        while (true)
        {
            try
            {
                return file.OpenAsyncStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, options: FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or FileDeletePendingException)
            {
                ThrowIfNotReachable();
                return null;
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsInUse(ex) && retry.CanRetry())
            {
            }
            catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
            {
                throw FileSystemBackupErrors.Create($"The file '{file.PathDisplay}' of the backup chain could not be opened.", ex);
            }

            await FileSystemBackupRetry.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // The directories in one, as the beginnings of the keys in them, in their order.
    private List<string> ListDirectories(string parentKey, string prefix)
    {
        var keys = new List<string>();

        if (!CanHaveKeys(parentKey, prefix))
            return keys;

        ReadDirectory(parentKey, directory =>
        {
            foreach (var child in directory.GetChildDirectories())
            {
                string key = $"{parentKey}{child.Name}/";

                if (CanHaveKeys(key, prefix))
                    keys.Add(key);
            }
        });

        // Each ends with the separator, so this is the order of the keys in them.
        keys.Sort(BackupKeyOrder.Comparer);
        return keys;
    }

    // The objects in a directory, in their order.
    private List<BackupObjectInfo> ListFiles(string parentKey, string prefix)
    {
        var infos = new List<BackupObjectInfo>();

        if (!CanHaveKeys(parentKey, prefix))
            return infos;

        bool hasMarkers = false;

        ReadDirectory(parentKey, directory =>
        {
            foreach (var child in directory.GetChildFilesInfo())
            {
                string key = parentKey + child.Path.Name;

                if (IsKey(key))
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                        infos.Add(new BackupObjectInfo(key, child.Length, null, null));
                }
                else
                {
                    hasMarkers |= BackupChecksumMarker.TryParseName(child.Path.Name, out _, out _, out _);
                }
            }
        });

        // A marker counts only with the look at its file in between, so each file of a group that has any is looked at on its own.
        if (hasMarkers)
            infos = [.. infos.Select(i => TryGetInfo(i.Key)).OfType<BackupObjectInfo>()];

        infos.Sort((x, y) => BackupKeyOrder.Compare(x.Key, y.Key));
        return infos;
    }

    private void ReadDirectory(string key, Action<IAbsoluteDirectoryPath> read)
    {
        var directory = Directory.CombineDirectory(key.AsSpan(..^1), PathFormat.Universal, PathOptions.None);

        try
        {
            read(directory);
        }
        catch (DirectoryNotFoundException)
        {
            // Deleted meanwhile, or never there.
            ThrowIfNotReachable();
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The directory '{directory.PathDisplay}' of the backup chain could not be listed.", ex);
        }
    }

    // Whether a key with this beginning can begin with the prefix.
    private static bool CanHaveKeys(string keyStart, string prefix)
    {
        return keyStart.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(keyStart, StringComparison.Ordinal);
    }
}
