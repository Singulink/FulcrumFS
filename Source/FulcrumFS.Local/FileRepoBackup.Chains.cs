using System.Runtime.CompilerServices;

namespace FulcrumFS;

/// <content>
/// Listing, closing and opening the chains of a target (the plan's 10.7 and 10.9).
/// </content>
public static partial class FileRepoBackup
{
    /// <summary>
    /// Lists the chains of backups that a target holds, those that are closed included.
    /// </summary>
    /// <param name="target">The target.</param>
    /// <param name="repositoryId">The ID of the repository whose chains to list, or <see langword="null"/> for those of every repository.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The chains, in no particular order, each as it is when it is given.</returns>
    /// <remarks>
    /// <para>
    /// Nothing is written and no chain is held, so backups go on meanwhile.</para>
    /// <para>
    /// <b>A chain whose description cannot be read does not end the listing.</b> It is given with the reason in <see cref="BackupChainInfo.Failure"/>. A chain
    /// that has no description, because it was only half created or its deletion is all but done, is not a chain yet or any more, and is left out.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The FulcrumFS packages of the application do not all have the same version.</exception>
    /// <exception cref="BackupTargetException">The target could not list its chains, at the start or after some of them.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static IAsyncEnumerable<BackupChainInfo> ListChainsAsync(
        BackupTarget target, Guid? repositoryId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        BackupPackageVersion.ThrowIfDifferent(typeof(FileRepoBackup).Assembly);

        return ListChainsCoreAsync(target, repositoryId, cancellationToken);
    }

    /// <summary>
    /// Closes a chain that gets no more backups: one that the removal of a target, a new chain, the removal of the backup policy or a restore has left open.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="chain">The chain.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests. A call that is cancelled may have closed the chain.</param>
    /// <returns>A task that completes once the chain is closed.</returns>
    /// <remarks>
    /// <para>
    /// A closed chain keeps everything it holds and can be restored from until it has been closed for its retention, and is then deleted whole. An open one is
    /// never deleted. <b>Closing cannot be undone.</b> Do not close the chain that a repository backs up to: its backups to that target stop, and the
    /// repository keeps the files that it deletes until a new chain is started there.</para>
    /// <para>
    /// <b>The time of the close decides when the chain is deleted</b> (see <see cref="BackupChainInfo.ClosedAt"/>). It is that of the system clock of the machine
    /// that makes this call, and is recorded only if the chain goes by the system clock (<see cref="BackupTimeValidation.SystemClock"/>) and that clock is not
    /// behind the newest times that the description of the chain and its newest backup have. Otherwise, or if that backup cannot be read, the chain is closed
    /// without a time: it is kept until the first trim that has a validated time records one, and its retention counts from then on. The time is held against
    /// nothing else, so it is too early if the clock was behind at the last backup already, and a trim does not rely on it alone: it keeps the chain until every
    /// validated time of its backups is old enough as well. A clock that is ahead cannot be noticed, and the chain is then kept for longer, until its retention
    /// after the time that was recorded. Closing the chain again does not change its time.</para>
    /// <para>
    /// <b>For the time of a chain that goes by the system clock,</b> the call reads the manifest of the newest backup, the newest <c>.manifest</c> file in the
    /// chain. If the target answers that it cannot be reached (<see cref="BackupTargetErrorKind.Unreachable"/>), the call fails, so that an outage that passes
    /// does not cost the time. A manifest that stays unreachable, as one on a damaged part of a disk does, therefore keeps the chain from being closed until it
    /// can be read again or is removed. A manifest that is missing already is not noticed: the clock is then held against what is left, and if that is nothing,
    /// its time is recorded as it is.</para>
    /// <para>
    /// <b>A chain that is closed already is left as it is,</b> with the time it was closed at, and so is one that is being deleted. A call that failed or was
    /// interrupted can be made again: it leaves the chain either open as it was or closed.</para>
    /// <para>
    /// <b>While something else works on the chain,</b> such as a backup, a trim or a restore, it is not closed and the call fails with
    /// <see cref="BackupTargetErrorKind.LeaseHeld"/>. On a target that cannot tell at once whether whoever holds the chain is still there, such as an S3-style
    /// one, the call waits for as long as that takes, up to about 100 seconds, and tries once more before it fails.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="chain"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The FulcrumFS packages of the application do not all have the same version.</exception>
    /// <exception cref="BackupTargetException">The target has no such chain (<see cref="BackupTargetErrorKind.NotFound"/>), the chain is in use
    /// (<see cref="BackupTargetErrorKind.LeaseHeld"/>), or the target failed in another way.</exception>
    /// <exception cref="InvalidDataException">The description of the chain is damaged, or is that of another chain. Nothing was changed.</exception>
    /// <exception cref="NotSupportedException">A newer version of FulcrumFS wrote the description of the chain. Nothing was changed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task CloseChainAsync(BackupTarget target, BackupChainInfo chain, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(chain);
        BackupPackageVersion.ThrowIfDifferent(typeof(FileRepoBackup).Assembly);

        if (!await BackupChainClose.CloseWaitingForLeaseAsync(target, chain.Address, TimeProvider.System, cancellationToken).ConfigureAwait(false))
            throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"The backup target has no chain '{chain.Address}'.");
    }

    /// <summary>
    /// Creates an instance that reads a chain on a file-system target as if it were a repository, for an inspection of the backups or a drill. It is a read-only
    /// instance (see <see cref="FileRepo.OpenReadOnly"/>), with what is said below.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="chain">The chain.</param>
    /// <returns>The read-only instance. Its <see cref="FileRepo.BaseDirectory"/> is the directory of the chain, and its <see cref="FileRepo.RepositoryId"/> is
    /// the ID of the repository that the chain belongs to.</returns>
    /// <remarks>
    /// <para>
    /// <b>A file that the repository has deleted looks live</b> for as long as the chain holds it. So this is not for serving files, and every other way to open
    /// a directory as a repository refuses a chain. A chain of deleted files only (<see cref="BackupTargetContent.DeletedFilesOnly"/>) shows the deleted files
    /// that it holds and nothing else.</para>
    /// <para>
    /// <b>An enumeration</b> gives a file as indeterminate (see <see cref="RepoFileEntry.IsIndeterminate"/>) if it was backed up while it was not settled whether
    /// the application's database references it, and no later backup has settled it. It also gives every file as indeterminate that a backup which has not
    /// completed was to add to the chain, settled or not, since only the complete backup tells which are. No file is pending deletion.</para>
    /// <para>
    /// <b>A chain whose first full backup has not completed</b> can be opened as well, and shows what has been copied so far. It can lack any file of the repository,
    /// and gives files as settled of which only a completed backup would say whether they are, so it tells nothing about what the application's database
    /// references. <see cref="BackupChainInfo.FirstRestorableRun"/> is <see langword="null"/> for such a chain.</para>
    /// <para>
    /// <b>It takes no lock, and creates and changes nothing in the chain.</b> Backups can be written to the chain meanwhile. What a backup has copied so far can
    /// be seen before it is complete: a file that was just copied can lack variants, and a variant that is being replaced can be missing for a moment. <b>This
    /// stays so if the backup fails or is interrupted,</b> until a later one completes it, and for good if the chain is closed before that. An enumeration reads
    /// once, at its start, which files are indeterminate, so a file that a backup copies after that can appear without being indeterminate. So can a file that an
    /// interrupted backup has copied, if the repository was then set back to an earlier state, as from an image of its machine, and has begun another backup in
    /// the place of that one, until a backup reports the file, and for good if none does. On Windows a backup
    /// cannot replace or delete a file of the chain while a stream of the instance is open on it: it tries again for a while and then fails, to be made again by
    /// a later run.</para>
    /// <para>
    /// <b>Nothing is read here.</b> The first operation opens the chain, as <see cref="FileRepo.EnsureInitializedAsync(CancellationToken)"/> does, and fails with
    /// one of these:</para>
    /// <list type="bullet">
    /// <item>an <see cref="InvalidOperationException"/> if the chain is being deleted, since some of its files may be gone, or if its directory is an ordinary
    /// repository;</item>
    /// <item>a <see cref="DirectoryNotFoundException"/> if there is no such chain, or if it was only half created or is all but deleted;</item>
    /// <item>an <see cref="InvalidDataException"/> if the description of the chain or its info file is damaged, or a <see cref="NotSupportedException"/> if a
    /// newer version of FulcrumFS wrote it;</item>
    /// <item>a <see cref="BackupTargetException"/> or an <see cref="IOException"/> if the target is not there or cannot be read, which an enumeration can fail
    /// with as well.</item>
    /// </list>
    /// <para>
    /// Each enumeration makes the same checks again, at its start and once it has given the last file. So one during which the chain began to be deleted, or
    /// during which it or the target went away, fails at the latest at its end instead of ending as if the files that it gave were all (see
    /// <see cref="FileRepo.EnumerateFilesAsync"/> for what it cannot notice). It also fails, with a
    /// <see cref="DirectoryNotFoundException"/> or an <see cref="InvalidDataException"/>, if the chain has lost what says which files are indeterminate. A fetch
    /// makes no such checks: files of a chain whose deletion begins after the open are reported as not found one after another.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="chain"/> is <see langword="null"/>.</exception>
    public static FileRepo OpenChainReadOnly(FileSystemBackupTarget target, BackupChainInfo chain)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(chain);

        return new FileRepo(target.GetChain(chain.Address));
    }

    private static async IAsyncEnumerable<BackupChainInfo> ListChainsCoreAsync(
        BackupTarget target, Guid? repositoryId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var address in target.ListChainsAsync(repositoryId, cancellationToken).ConfigureAwait(false))
        {
            if (await TryDescribeAsync(target, address, cancellationToken).ConfigureAwait(false) is { } chain)
                yield return chain;
        }
    }

    // Null for a chain that has gone since it was listed.
    private static async Task<BackupChainInfo?> TryDescribeAsync(BackupTarget target, BackupChainAddress address, CancellationToken cancellationToken)
    {
        try
        {
            var reader = await target.OpenReaderAsync(address, cancellationToken).ConfigureAwait(false);

            await using (reader.ConfigureAwait(false))
            {
                var info = await BackupChainInfoReader.TryReadAsync(reader, address, cancellationToken).ConfigureAwait(false);
                return info is { } value ? new BackupChainInfo(value.File) : null;
            }
        }
        catch (Exception ex) when (ex is BackupTargetException or InvalidDataException or NotSupportedException)
        {
            return new BackupChainInfo(address, ex);
        }
    }
}
