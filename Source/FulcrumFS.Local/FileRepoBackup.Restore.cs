using FulcrumFS.Backup;
using Singulink.Enums;

namespace FulcrumFS;

/// <content>
/// Choosing the runs of a restore, and restoring a chain to a new repository (the plan's section 11).
/// </content>
public static partial class FileRepoBackup
{
    /// <summary>
    /// Suggests the run that a restore should begin at, for an application database that was restored to a point in time.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="chain">The chain. It is looked at anew, whatever the instance says of it.</param>
    /// <param name="databaseRestorePoint">The point in time that the database was restored to, by the clock of the database server and with the right offset from
    /// UTC. <b>A point that is later than the real one leaves out files that the database references,</b> and nothing says so. A <see cref="DateTime"/> that is
    /// converted without a <see cref="DateTime.Kind"/> counts as one in the time zone of this machine.</param>
    /// <param name="margin">The most that the clock of the database server and that of the repository's machine can have differed by. One hour is a good value. If
    /// there is any doubt about the clocks, give a longer one: it is always safe, and only puts more files to the database.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The first run for <see cref="RestoreAsync"/>, or why the chain cannot serve the point.</returns>
    /// <remarks>
    /// <para>
    /// <b>What it looks for.</b> A restore leaves out every file whose deletion was reported in a run before its first one. So each of those runs has to have read
    /// the repository before the point, and the suggestion is the first run for which the chain does not say so.</para>
    /// <para>
    /// <b>The suggestion rests on the times that the chain recorded.</b> The times of a run count if the clock was validated when the run recorded them (see
    /// <see cref="BackupPolicy.TimeValidation"/>) and they agree with those of the runs before it. A run whose times do not count is taken to be as late as
    /// the next one whose times do, which makes the restore begin earlier. <see cref="SuggestedRestoreSpan.RunsSteppedOver"/> names such runs. A time that was
    /// validated against a reference time source gets one more hour of margin by itself, the most that a policy can allow the clock to be off by.</para>
    /// <para>
    /// <b>A chain that cannot serve the point is no failure of the call,</b> and <see cref="SuggestedRestoreSpan.Refusal"/> says why. Its
    /// <see cref="SuggestedRestoreSpan.FirstRun"/> throws then, so a refusal cannot be passed on to a restore by mistake.</para>
    /// <para>
    /// Nothing is written and the chain is not held, so backups go on meanwhile. The record of every run that the chain has is read, one after another, through a
    /// temporary file in the directory for temporary files of the user. If the chain changes meanwhile it is read again, so a chain with many runs is
    /// best looked at while no backup is made.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="chain"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="margin"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">The FulcrumFS packages of the application do not all have the same version.</exception>
    /// <exception cref="NotSupportedException">The chain holds deleted files only, from which this version of the library cannot restore; or a file of the chain is
    /// of a newer version of its format.</exception>
    /// <exception cref="InvalidDataException">The description of the chain is damaged, or the target lists something that no chain has. The message names it.
    /// </exception>
    /// <exception cref="BackupTargetException">The target has no such chain (<see cref="BackupTargetErrorKind.NotFound"/>), or could not be read.</exception>
    /// <exception cref="IOException">The temporary file could not be written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task<SuggestedRestoreSpan> SuggestSpanAsync(
        BackupTarget target, BackupChainInfo chain, DateTimeOffset databaseRestorePoint, TimeSpan margin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        BackupPackageVersion.ThrowIfDifferent(typeof(FileRepoBackup).Assembly);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentOutOfRangeException.ThrowIfLessThan(margin, TimeSpan.Zero);

        // Some of the work is synchronous file system work.
        var suggestion = await Task.Run(
            () => RestoreSpanReader.FindAsync(target, chain.Address, databaseRestorePoint.UtcDateTime, margin, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        return new SuggestedRestoreSpan(chain.Address, suggestion);
    }

    /// <summary>
    /// Writes a new repository from a chain of backups. The chain is not changed, so a restore can be made again, also with an earlier
    /// <paramref name="firstRun"/>.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="chain">The chain.</param>
    /// <param name="firstRun">The first run whose changes are put to the application: every file that was added, deleted or resolved from this run to the
    /// one that the restore ends at is indeterminate in the restored repository. An earlier one is always safe, and only puts more files to the application.
    /// It can be one above the newest run of the chain, in which case the repository gets exactly the files that the chain has as of that run, and nothing is
    /// put to the application but what was unresolved by then. <see cref="SuggestSpanAsync"/> suggests it for a point in time.</param>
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
    /// <b>To put a repository back to where a restored database is,</b> in this order:</para>
    /// <list type="number">
    /// <item>Stop the application, and everything else that writes to the database or the repository. It stays stopped until the last step.</item>
    /// <item>Restore the database to the point in time.</item>
    /// <item>Open the repository in a new instance with <see cref="HousekeepingSchedule.Manual"/>, call
    /// <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/> once, and wait for the target to restore from with
    /// <see cref="FileRepo.WaitForTargetsAsync"/>. If the repository is lost, there is nothing to do here.</item>
    /// <item>Get the first run from <see cref="SuggestSpanAsync"/>.</item>
    /// <item>Restore to a new directory as <see cref="RestoreIdentity.Replace"/>, with <see cref="RestoreEnd.Newest"/>, or with
    /// <see cref="RestoreEnd.LiveRepositoryIsLost"/> if the repository is lost, and look at the result.</item>
    /// <item>Dispose the old instance, put the new directory in the place of the old one, and open it. Attach the backup policy, make a housekeeping run, which
    /// starts the first full backup of a new chain on each target, and close the old chain with <see cref="CloseChainAsync"/>. Start the application.</item>
    /// </list>
    /// <para>
    /// <b>The old repository must not be used again</b> once the restored one has taken its place. The old chain describes the history of the old repository, and no
    /// backup of the restored one goes to it. It can be restored from for as long as it is kept, which is for good if it is not closed. Nothing can be restored
    /// from a new chain until its first full backup has completed.</para>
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
    /// holds the record of a run of another chain, is being deleted, or was trimmed too far meanwhile; or it may lack something that the live repository of
    /// <paramref name="end"/> has (see <see cref="RestoreEnd.Newest"/>), or that repository is read-only, or the call is made from inside a callback of one of its
    /// housekeeping runs. Or the FulcrumFS packages of the application do not all have the same version.</exception>
    /// <exception cref="NotSupportedException">The chain holds deleted files only, or a file of the chain is of a newer version of its format. This version of the
    /// library can restore neither. Or the live repository of <paramref name="end"/> has a format that the library cannot own.</exception>
    /// <exception cref="InvalidDataException">The description of the chain is damaged, or the target lists something that no chain has; or a record of the live
    /// repository of <paramref name="end"/> is damaged. The message names it.</exception>
    /// <exception cref="TimeoutException">The lock of the live repository of <paramref name="end"/> could not be had within its access wait.</exception>
    /// <exception cref="ObjectDisposedException">The live repository of <paramref name="end"/> has been disposed.</exception>
    /// <exception cref="BackupTargetException">The target could not do what it was asked, the chain is not there or is in use
    /// (<see cref="BackupTargetErrorKind.LeaseHeld"/>), or the restore lost its hold on it (<see cref="BackupTargetErrorKind.LeaseLost"/>). Or there were
    /// files to restore and not one main file could be; the kind is then that of the first failure, or <see cref="BackupTargetErrorKind.NotFound"/> if the
    /// chain has lost them all.</exception>
    /// <exception cref="IOException">The restored repository could not be written, or the live one of <paramref name="end"/> could not be read.</exception>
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

        if (end.LiveRepository is { IsReadOnly: true } readOnly)
        {
            throw new InvalidOperationException(
                $"The FulcrumFS repository at '{readOnly.BaseDirectory.PathDisplay}' was opened read-only, and only the instance that owns a repository can say " +
                "whether a backup chain holds everything that the repository does.");
        }

        var writer = new RestoreWriter(target, chain.Address, firstRun, end, identity, destinationDirectory);

        // Much of the work is synchronous file system work.
        return Task.Run(() => writer.RunAsync(cancellationToken), cancellationToken);
    }
}
