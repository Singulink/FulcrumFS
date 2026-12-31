using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// Reads a chain for a restore (the plan's section 11): its <c>chain.info</c>, the names of its manifests, its markers and its groups, and the content of its
/// objects.
/// </summary>
/// <remarks>
/// It writes nothing to the chain. The writer of the chain, which holds its lease, belongs to the caller. The type is not thread-safe, but that content can be
/// copied while the groups are walked.
/// </remarks>
internal sealed class RestoreSource(BackupChainReader chain, BackupChainAddress address)
{
    private const int CopyBufferSize = 128 * 1024;

    // How often the content of an object is copied that turns out not to be what the target says it is.
    private const int MaxCopies = 2;

    // How often the reading of an object can break off in a row without having given a byte. Each opening is repeated by the target itself.
    private const int MaxBreaksInPlace = 3;

    private const string FilesPrefix = BackupChainLayout.FilesDirectoryKey + "/";
    private const string IndeterminatePrefix = BackupChainLayout.IndeterminateDirectoryKey + "/";
    private const string BackupsPrefix = BackupChainLayout.BackupsDirectoryKey + "/";

    private readonly byte[] _buffer = new byte[CopyBufferSize];

    /// <summary>
    /// Gets the objects of the group that the walk stands at (see <see cref="WalkGroupsAsync"/>), in the order of their keys.
    /// </summary>
    public List<BackupObjectInfo> GroupObjects { get; } = [];

    /// <summary>
    /// Reads <c>chain.info</c> (see <see cref="BackupChainInfoReader"/> for what it throws).
    /// </summary>
    /// <exception cref="BackupTargetException">The chain is gone (<see cref="BackupTargetErrorKind.NotFound"/>), or the file could not be read.</exception>
    public async Task<BackupChainInfoFile> ReadChainInfoAsync(CancellationToken cancellationToken)
    {
        return await BackupChainInfoReader.TryReadAsync(chain, address, cancellationToken).ConfigureAwait(false) is { } info
            ? info.File
            : throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"The backup chain '{address}' was deleted while it was being restored.");
    }

    /// <summary>
    /// Lists the manifests and the plans, in the order of their runs.
    /// </summary>
    /// <exception cref="BackupTargetException">The listing failed.</exception>
    public async Task<List<BackupRunFileName>> ListRunFilesAsync(CancellationToken cancellationToken)
    {
        var names = new List<BackupRunFileName>();

        await foreach (var info in chain.ListAsync(BackupsPrefix, cancellationToken).ConfigureAwait(false))
        {
            if (!BackupChainLayout.IsKey(info.Key) || !BackupRunFileName.TryParse(info.Key.AsSpan(BackupsPrefix.Length), out var name))
                throw GetUnknownKeyException(info.Key);

            names.Add(name);
        }

        return names;
    }

    /// <summary>
    /// Lists the files that the chain has an indeterminate marker for.
    /// </summary>
    /// <exception cref="BackupTargetException">The listing failed.</exception>
    public async Task<List<Guid>> ListMarkersAsync(CancellationToken cancellationToken)
    {
        var markers = new List<Guid>();

        await foreach (var info in chain.ListAsync(IndeterminatePrefix, cancellationToken).ConfigureAwait(false))
        {
            if (!BackupText.TryParseFileId(info.Key.AsSpan(IndeterminatePrefix.Length), out var fileGuid))
                throw GetUnknownKeyException(info.Key);

            markers.Add(fileGuid);
        }

        return markers;
    }

    /// <summary>
    /// Walks the groups of the chain in their order, by one listing. While the walk stands at a group, <see cref="GroupObjects"/> has what is in it.
    /// </summary>
    /// <exception cref="BackupTargetException">The listing failed.</exception>
    public async IAsyncEnumerable<Guid> WalkGroupsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Guid group = default;

        await foreach (var info in chain.ListAsync(FilesPrefix, cancellationToken).ConfigureAwait(false))
        {
            // The name of the object becomes a part of a path.
            if (!BackupChainLayout.IsKey(info.Key))
                throw GetUnknownKeyException(info.Key);

            var path = info.Key.AsSpan(FilesPrefix.Length, BackupChainLayout.GroupPathLength);
            var fileGuid = Guid.ParseExact(path[^BackupText.IdLength..], "D");

            if (fileGuid != group)
            {
                if (GroupObjects.Count > 0)
                    yield return group;

                GroupObjects.Clear();
                group = fileGuid;
            }

            GroupObjects.Add(info);
        }

        if (GroupObjects.Count > 0)
            yield return group;
    }

    /// <summary>
    /// Returns the name in its group of an object that the walk has given.
    /// </summary>
    public static string GetEntryName(BackupObjectInfo groupObject) => groupObject.Key[(FilesPrefix.Length + BackupChainLayout.GroupPathLength + 1)..];

    /// <summary>
    /// Copies the content of an object, and checks that it has the length and the checksum that the target gives for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A reading that breaks off goes on where it was. Content that is not what the target says is copied once more from its start.</para>
    /// <para>
    /// <b>An object that cannot be read</b> is told from a target that cannot be: after the failure <c>chain.info</c> is read. If that works, the object is copied
    /// once more, and after a second failure of either kind it is given as a bad one. A disk with a bad sector gives the same error as one that is gone.</para>
    /// </remarks>
    /// <param name="key">The key of the object.</param>
    /// <param name="destination">An empty stream that can seek, at its start.</param>
    /// <param name="isRetry">Whether the object could not be read before. A failure to read it is then not followed by a second attempt.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>What the target says of the object, or why the object alone cannot be used.</returns>
    /// <exception cref="BackupTargetException">The target could not be read, or the lease was lost.</exception>
    /// <exception cref="IOException">The destination could not be written.</exception>
    public async Task<RestoreCopy> CopyAsync(string key, Stream destination, bool isRetry, CancellationToken cancellationToken)
    {
        // That of the first reading for which the target gave one: it can leave it out of a later one.
        uint? knownChecksum = null;

        for (int copy = 1; ; copy++)
        {
            try
            {
                var info = await CopyOnceAsync(key, destination, i => knownChecksum ??= i.Crc32C, cancellationToken).ConfigureAwait(false);
                return new RestoreCopy(info, null);
            }
            catch (BackupTargetException ex) when (ex.Kind is not BackupTargetErrorKind.LeaseLost)
            {
                if (ex.Kind is not BackupTargetErrorKind.Mismatch && !await CanReadChainInfoAsync(cancellationToken).ConfigureAwait(false))
                    throw;

                if (copy is MaxCopies || (isRetry && ex.Kind is not BackupTargetErrorKind.Mismatch))
                    return new RestoreCopy(null, ex);
            }

            destination.SetLength(0);
        }
    }

    private static InvalidDataException GetUnknownKeyException(string key) => new($"The backup target lists '{key}', which is not a key that a chain has.");

    private async Task<bool> CanReadChainInfoAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await BackupChainInfoReader.TryReadAsync(chain, address, cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is BackupTargetException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    // Where the target gives no checksum, the one counts that noteInfo returns, which is told what the target says of the object.
    private async Task<BackupObjectInfo> CopyOnceAsync(
        string key, Stream destination, Func<BackupObjectInfo, uint?> noteInfo, CancellationToken cancellationToken)
    {
        BackupObjectInfo? info = null;
        var checksum = default(Crc32C);
        long length = 0;
        int breaksInPlace = 0;

        while (true)
        {
            var source = await chain.OpenReadAsync(key, length, cancellationToken).ConfigureAwait(false);

            await using (source.ConfigureAwait(false))
            {
                if (info is null)
                {
                    uint? knownChecksum = noteInfo(source.Info);
                    info = source.Info with { Crc32C = source.Info.Crc32C ?? knownChecksum };
                }

                // A target can leave out the checksum of an object that is not read from its start.
                if (source.Info.Length != info.Length || source.Info.Tag != info.Tag)
                    throw GetMismatch("was replaced while it was read");

                try
                {
                    // No further than one piece beyond the end that was given, however much there is.
                    while (length <= info.Length)
                    {
                        int count = await source.Content.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);

                        if (count is 0)
                            break;

                        checksum.Append(_buffer.AsSpan(0, count));
                        await destination.WriteAsync(_buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);

                        length += count;
                        breaksInPlace = 0;
                    }

                    break;
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unreachable && ++breaksInPlace < MaxBreaksInPlace)
                {
                }
            }
        }

        if (length != info.Length)
            throw GetMismatch($"does not have the {info.Length} bytes that the target says it has");

        if (info.Crc32C is { } expected && checksum.Value != expected)
            throw GetMismatch($"has the checksum {checksum.Value:x8} and not {expected:x8}, which the target has for it");

        return info;

        BackupTargetException GetMismatch(string problem)
        {
            return new(BackupTargetErrorKind.Mismatch, $"The object '{key}' of the backup chain '{address}' {problem}.");
        }
    }
}

/// <summary>
/// What came of the copy of an object of a chain (see <see cref="RestoreSource.CopyAsync"/>).
/// </summary>
/// <param name="Info">What the target says of the object, which was copied; or <see langword="null"/>.</param>
/// <param name="Failure">Why the object cannot be used, while the rest of the chain can be read: with <see cref="BackupTargetErrorKind.Mismatch"/> its content
/// is not what the target says it is, and with any other kind it could not be read. <see langword="null"/> if it was copied.</param>
internal readonly record struct RestoreCopy(BackupObjectInfo? Info, BackupTargetException? Failure);
