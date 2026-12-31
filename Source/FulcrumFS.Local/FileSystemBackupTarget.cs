using System.Runtime.CompilerServices;
using Singulink.Enums;

namespace FulcrumFS;

/// <summary>
/// Represents a directory on a local disk that holds backup chains. One target can hold the chains of many repositories, and several instances can use one
/// directory.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the directory has to be on.</b></para>
/// <list type="bullet">
/// <item>A local file system: a local disk, or block storage that the operating system mounts as a local file system, such as an iSCSI or SAN volume. Network
/// file systems, such as SMB shares and NFS mounts, are not supported, as they are not for a repository. A file that a repository deletes is let go of once the
/// backup has it, so the only copy left rests on a flush that reaches the disk, on a rename that replaces a name in one step, and on a lock that ends with the
/// process that holds it.</item>
/// <item>A file system that keeps metadata operations in order across a power loss, such as NTFS, ext4, XFS or APFS: after a power loss it can lack the last of
/// them, and never one that came before another that it has. This is not checked.</item>
/// <item>Another disk than that of the repository, for the backup to be of any use.</item>
/// </list>
/// <para>
/// <b>The directory must exist.</b> It is never created, so that a volume that is not there is told from a target that holds nothing yet. On Linux and macOS
/// the directory that a volume is mounted at exists without the volume too, so give a directory inside the volume and not its mount point.</para>
/// <para>
/// A writer of a chain holds a lock file in the chain open exclusively. .NET on Linux and macOS emulates that with an advisory lock, and takes none when its
/// file locking is turned off (<c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>), which an application that makes backups on those platforms must not do.</para>
/// </remarks>
public sealed class FileSystemBackupTarget : BackupTarget
{
    private readonly IAbsoluteDirectoryPath _directory;
    private readonly BackupChecksum _checksum;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemBackupTarget"/> class. Nothing is looked at yet: a directory that is not there is an error of the
    /// first use.
    /// </summary>
    /// <param name="directory">The directory that holds the chains (see the remarks of <see cref="FileSystemBackupTarget"/> for what it has to be on). The path
    /// must be valid for <see cref="PathOptions.NoUnfriendlyNames"/> on every platform, as the base directory of a repository must.</param>
    /// <param name="checksum">The checksum to keep of each data file that is copied from now on. It can be changed at any time: a chain can hold files with and
    /// without one.</param>
    /// <exception cref="ArgumentException"><paramref name="directory"/> has a name that is not friendly.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="checksum"/> is not a member of the enumeration.</exception>
    public FileSystemBackupTarget(IAbsoluteDirectoryPath directory, BackupChecksum checksum = BackupChecksum.None)
    {
        ArgumentNullException.ThrowIfNull(directory);

        if (!directory.IsValidFor(PathOptions.NoUnfriendlyNames, out string? errorMessage))
            throw new ArgumentException($"The directory '{directory.PathDisplay}' must be a path with friendly names: {errorMessage}", nameof(directory));

        if (!checksum.IsDefined())
            throw new ArgumentOutOfRangeException(nameof(checksum), checksum, "The value is not a defined kind of checksum.");

        _directory = directory;
        _checksum = checksum;
    }

    /// <summary>
    /// Gets how long a file that somebody holds open is tried again before the call fails: the usual access wait, as
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/> has it by default.
    /// </summary>
    internal TimeSpan AccessWait { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets or sets the test-only observer of the chains that are opened from then on (see <see cref="FileSystemBackupChain.Observer"/>).
    /// </summary>
    internal Action<FileSystemBackupStep>? Observer { get; set; }

    /// <inheritdoc/>
    internal override bool TrimsItself => false;

    /// <inheritdoc/>
    internal override async IAsyncEnumerable<BackupChainAddress> ListChainsAsync(
        Guid? repositoryId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The repositories are listed at once, and the chains of one when its turn comes.
        var repositoryIds = await Task.Run(() => repositoryId is { } id ? [id] : ListIds(_directory), cancellationToken).ConfigureAwait(false);

        foreach (var repository in repositoryIds)
        {
            foreach (var chain in await Task.Run(() => ListChains(repository), cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return chain;
            }
        }
    }

    /// <inheritdoc/>
    internal override async ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        var directory = GetChain(chain);
        await Task.Run(directory.ThrowIfNotReachable, cancellationToken).ConfigureAwait(false);

        return new FileSystemBackupReader(directory);
    }

    /// <inheritdoc/>
    internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        return await Task.Run(() => FileSystemBackupWriter.OpenAsync(GetChain(chain), mode, _checksum, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the directory of a chain. Nothing is looked at.
    /// </summary>
    internal FileSystemBackupChain GetChain(BackupChainAddress chain) => new(_directory, chain, AccessWait) { Observer = Observer };

    private List<BackupChainAddress> ListChains(Guid repositoryId)
    {
        var chains = new List<BackupChainAddress>();

        foreach (var chainId in ListIds(_directory.CombineDirectory(repositoryId.ToString("D"), PathOptions.None)))
        {
            var chain = new BackupChainAddress(repositoryId, chainId);

            if (MayHaveChainInfo(chain))
                chains.Add(chain);
        }

        return chains;
    }

    // One that cannot be looked at is listed, so that it does not end the listing: whoever reads the chain is told why.
    private bool MayHaveChainInfo(BackupChainAddress chain)
    {
        try
        {
            return GetChain(chain).HasChainInfo();
        }
        catch (BackupTargetException)
        {
            FileSystemBackupErrors.ThrowIfTargetIsMissing(_directory);
            return true;
        }
    }

    // The IDs that directories in a directory have as their names. Whatever else is there means nothing.
    private List<Guid> ListIds(IAbsoluteDirectoryPath directory)
    {
        var ids = new List<Guid>();

        try
        {
            foreach (var child in directory.GetChildDirectories())
            {
                if (BackupChainLayout.TryParseDirectoryName(child.Name, out var id))
                    ids.Add(id);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing is there, if the target is.
            FileSystemBackupErrors.ThrowIfTargetIsMissing(_directory);
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw FileSystemBackupErrors.Create($"The directory '{directory.PathDisplay}' of the backup target could not be listed.", ex);
        }

        return ids;
    }
}
