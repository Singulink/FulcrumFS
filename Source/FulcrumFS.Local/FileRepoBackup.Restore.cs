using FulcrumFS.Backup;
using Singulink.Enums;

namespace FulcrumFS;

/// <content>
/// Restoring a chain to a new repository (the plan's section 11).
/// </content>
public static partial class FileRepoBackup
{
    /// <summary>
    /// Writes a new repository from a chain of backups. The chain is not changed, so a restore can be made again, also with an earlier
    /// <paramref name="firstRun"/>.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="chain">The chain.</param>
    /// <param name="firstRun">The first run whose changes are put to the application: every file that was added, deleted or resolved from this run to the
    /// one that the restore ends at is indeterminate in the restored repository. An earlier one is always safe, and only puts more files to the application.
    /// It can be one above the newest run of the chain, in which case the repository gets exactly the files that the chain has as of that run, and nothing is
    /// put to the application but what was unresolved by then.</param>
    /// <param name="end">The run that the restore ends at. It decides which files are restored, and not which state of a file: the variants of a file are always
    /// the ones that the chain got last.</param>
    /// <param name="identity">Whether the restored repository takes the place of the one that the chain belongs to.</param>
    /// <param name="destinationDirectory">The base directory of the restored repository, which must be missing or empty. It cannot be the root of a volume, or
    /// be inside a repository or a backup chain. Working files are put beside it, so its parent must be writable: on Linux and macOS it cannot be a mount point
    /// whose parent directory the process cannot write to. The path must be valid for <see cref="PathOptions.NoUnfriendlyNames"/>, as that of every
    /// repository.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>What was restored. An application looks at the result before it uses the repository: damage in the chain does not stop a restore, and
    /// <see cref="RestoreResult"/> says how it shows.</returns>
    /// <remarks>
    /// <para>
    /// No backup is written to the chain while it is being restored.</para>
    /// <para>
    /// <b>The files are copied one after another,</b> each flushed on its own, so the time that a restore takes grows with the number of files and variants more
    /// than with their size, and is hours for a chain of millions. A restore that ends early cannot be gone on with and begins again from the start. <b>That
    /// nothing can be read shows only at the end:</b> if the target refuses every file while the description of the chain can be read, as an S3-style service does
    /// whose objects were moved to an archive class, each file is tried up to three times before the restore fails, which can take hours.</para>
    /// <para>
    /// <b>One damaged file does not stop a restore.</b> It is left out, after a second attempt to read it, and named in the result, and so is a damaged record
    /// of a run. A target that cannot be reached, or a destination that cannot be written, does. So does a chain of which not one main file could be restored
    /// that was to be, or that has lost all of its files.</para>
    /// <para>
    /// <b>A restore that fails, is cancelled or is interrupted leaves no repository.</b> What it has copied by then stays in the destination, which cannot be
    /// opened, and has to be deleted before the restore is made again there. If the restore is refused because of the chain or the runs, the destination has
    /// not been touched, and directories above it that were missing are still missing. A process that ends during a restore also leaves a directory with a
    /// name that begins with <c>fulcrumfs-restore-</c> beside the destination, which can be deleted.</para>
    /// <para>
    /// The restored repository has no backup policy. The application opens it with a resolver of indeterminate files that looks in the restored database (see
    /// <see cref="FileRepoOptions.IndeterminateFileResolver"/>), and every indeterminate file is due at the first housekeeping run.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">An argument is not one that a restore can have.</exception>
    /// <exception cref="InvalidOperationException">The destination is not empty, or is inside a repository or a backup chain; or the chain cannot serve the runs,
    /// holds the record of a run of another chain, is being deleted, or was trimmed too far meanwhile. Or the FulcrumFS packages of the application do not all
    /// have the same version.</exception>
    /// <exception cref="NotSupportedException">The chain holds deleted files only, <paramref name="end"/> names a live repository, or a file of the chain is of
    /// a newer version of its format. This version of the library can restore none of these.</exception>
    /// <exception cref="InvalidDataException">The description of the chain is damaged, or the target lists something that no chain has. The message names it.
    /// </exception>
    /// <exception cref="BackupTargetException">The target could not do what it was asked, the chain is not there or is in use
    /// (<see cref="BackupTargetErrorKind.LeaseHeld"/>), or the restore lost its hold on it (<see cref="BackupTargetErrorKind.LeaseLost"/>). Or there were
    /// files to restore and not one main file could be; the kind is then that of the first failure, or <see cref="BackupTargetErrorKind.NotFound"/> if the
    /// chain has lost them all.</exception>
    /// <exception cref="IOException">The restored repository could not be written.</exception>
    public static Task<RestoreResult> RestoreAsync(
        BackupTarget target, BackupChainInfo chain, long firstRun, RestoreEnd end, RestoreIdentity identity, IAbsoluteDirectoryPath destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        BackupPackageVersion.ThrowIfDifferent(typeof(FileRepoBackup).Assembly);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentOutOfRangeException.ThrowIfLessThan(firstRun, 1);
        ArgumentNullException.ThrowIfNull(end);
        identity.ThrowIfNotDefined();
        ArgumentNullException.ThrowIfNull(destinationDirectory);

        if (!destinationDirectory.IsValidFor(PathOptions.NoUnfriendlyNames, out string? errorMessage))
        {
            throw new ArgumentException(
                $"The directory '{destinationDirectory.PathDisplay}' must be a path with friendly names: {errorMessage}", nameof(destinationDirectory));
        }

        var writer = new RestoreWriter(target, chain.Address, firstRun, end, identity, destinationDirectory);

        // Much of the work is synchronous file system work.
        return Task.Run(() => writer.RunAsync(cancellationToken), cancellationToken);
    }
}
