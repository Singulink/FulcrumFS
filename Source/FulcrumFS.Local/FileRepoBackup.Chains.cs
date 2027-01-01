using System.Runtime.CompilerServices;

namespace FulcrumFS;

/// <content>
/// Listing, closing, trimming and opening the chains of a target (the plan's 10.7 and 10.9).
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

    // TODO(format-v3): the remarks say that a repository trims its chains in its housekeeping runs. That is so once slice C6 (the trim in a run) is in.

    /// <summary>
    /// Removes what has expired from a chain: the files that the repository had deleted longer ago than the retention, or the whole chain if it has been closed
    /// for that long. It is for a chain that no repository looks after.
    /// </summary>
    /// <param name="target">The target that holds the chain.</param>
    /// <param name="chain">The chain.</param>
    /// <param name="timeSource">The reference time source that the system clock is checked against, such as an <see cref="SntpTimeSource"/>. <b>A chain needs
    /// it if its <see cref="BackupChainInfo.TimeValidation"/> is <see cref="BackupTimeValidation.ReferenceSource"/>,</b> and nothing expires without it. Use
    /// one instance for all calls. It is not used for a chain that goes by the system clock, and can be <see langword="null"/> there.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests. A call that is cancelled may have trimmed a part, and the next one goes
    /// on.</param>
    /// <returns>What was done, and what kept the trim from doing more. Look at <see cref="BackupChainTrimResult.IsComplete"/>: a clock that cannot be validated
    /// and damage in the chain are no exceptions.</returns>
    /// <remarks>
    /// <para>
    /// <b>When it is needed.</b> A repository trims the chains that it backs up to, and its closed chains on the targets of its policy, in its housekeeping
    /// runs. What is left are the chains that nobody looks after: those on a target that was taken out of the policy, those of a repository whose backup policy
    /// was removed, and those of a repository that is gone. Nothing expires there until this is called, for example once a day by a scheduled job, or by hand
    /// now and then to free space.</para>
    /// <para>
    /// <b>What to do with such a chain.</b> Close it if it is still open (see <see cref="CloseChainAsync"/>), and then call this from time to time until
    /// <see cref="BackupChainTrimResult.IsChainRemoved"/> says that the chain is gone. Of an open chain only the deleted files expire. What was live at its
    /// last backup stays for good. <b>A closed chain is removed even if it is the only backup that there is,</b> so make sure first that nobody needs
    /// it.</para>
    /// <para>
    /// <b>The values of the chain decide,</b> which are in <see cref="BackupChainInfo.Retention"/>, <see cref="BackupChainInfo.TimeValidation"/> and
    /// <see cref="BackupChainInfo.AllowedClockOffset"/>. They are those that the policy had when the repository last wrote them there, so a change of the
    /// policy since then that has not reached the target does not count. Up to two hours are added to the retention, since clocks can be off.</para>
    /// <para>
    /// <b>Without a validated time nothing expires.</b> If the chain asks for a reference time source and <paramref name="timeSource"/> is
    /// <see langword="null"/>, does not answer, or finds the system clock too far off, the call does not fail and never falls back to the system clock. It says
    /// why in <see cref="BackupChainTrimResult.TimeNotValidated"/>, and can be made again later. Two things need no time and are done all the same: what an
    /// interrupted trim has left is finished, and the removal of a chain that had begun goes on. The source is given 10 seconds to answer, and is asked a
    /// second time if the clock was set meanwhile. An answer that is less than an hour old is used again, and after a question that did not help the source is
    /// not asked for some minutes (see <see cref="BackupTimeNotValidated.NextTryAt"/>).</para>
    /// <para>
    /// <b>Runs without a validated time</b> expire later. If the clock was not validated at a backup, as where the repository had no time source that answered,
    /// the run goes by the next one whose time was. If there is none, it counts from the first trim that has a validated time. So a file that was deleted long
    /// ago can still be there after a trim that is complete, and expires a retention after that trim.</para>
    /// <para>
    /// <b>A chain that was closed without a time</b> gets one from the first trim that has a validated time as well, and its retention counts from then on. So
    /// such a chain needs at least two calls that are its retention apart.</para>
    /// <para>
    /// <b>A call that failed or was interrupted can be made again</b> and goes on where the other ended. In between the chain can be restored from, except once
    /// its removal has begun.</para>
    /// <para>
    /// <b>The removal of a whole chain that cannot delete a file</b>, for example because a program has it open, fails the call with a
    /// <see cref="BackupTargetException"/>, and not with <see cref="BackupChainTrimResult.FailedDeletions"/>. The chain cannot be restored from any more, and
    /// the next call goes on with the removal.</para>
    /// <para>
    /// <b>If something that an interrupted trim has left cannot be read,</b> the call fails with <see cref="BackupTargetErrorKind.Unreachable"/>, and its
    /// message names the file, the <c>.manifest</c> file of a run that was being trimmed. Make the call again first. If it fails each time, as with a bad
    /// sector on the disk, move that file out of the chain. No file that a restore needs is lost by that. What the interrupted trim had not deleted yet then
    /// stays until the whole chain is removed, and <see cref="BackupChainInfo.Bytes"/> can stay wrong. A restore brings such files back, and can find more
    /// bytes than the chain records (see <see cref="RestoreSizeCheck.MoreThanRecorded"/>).</para>
    /// <para>
    /// <b>While something else works on the chain,</b> such as a backup or a restore, nothing is trimmed and the call fails with
    /// <see cref="BackupTargetErrorKind.LeaseHeld"/>. On a target that cannot tell at once whether whoever holds the chain is still there, such as an S3-style
    /// one, the call waits for as long as that takes, up to about 100 seconds, and tries once more before it fails.</para>
    /// <para>
    /// The records of the runs are copied to the directory of the system for temporary files while they are worked on. A process that ends during a trim can
    /// leave a directory there whose name begins with <c>fulcrumfs-trim-</c>, which can be deleted.</para>
    /// </remarks>
    /// <example>
    /// Trims every closed chain of a target. One that fails, as a chain that is in use does, does not keep the others from being trimmed:
    /// <code>
    /// var timeSource = new SntpTimeSource("ntp1.example.com", "ntp2.example.com", "ntp3.example.com");
    ///
    /// await foreach (var chain in FileRepoBackup.ListChainsAsync(target))
    /// {
    ///     if (chain.Failure is not null || !chain.IsClosed)
    ///         continue;
    ///
    ///     try
    ///     {
    ///         var result = await FileRepoBackup.TrimChainAsync(target, chain, timeSource);
    ///
    ///         if (!result.IsComplete)
    ///             Console.WriteLine($"Chain {chain.ChainId} was not fully trimmed: {result.TimeNotValidated?.Reason.ToString() ?? "see the result"}");
    ///     }
    ///     catch (Exception ex) when (ex is BackupTargetException or InvalidDataException or NotSupportedException or IOException)
    ///     {
    ///         Console.WriteLine($"Chain {chain.ChainId} could not be trimmed: {ex.Message}");
    ///     }
    /// }
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="chain"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The FulcrumFS packages of the application do not all have the same version.</exception>
    /// <exception cref="BackupTargetException">The target has no such chain (<see cref="BackupTargetErrorKind.NotFound"/>), the chain is in use
    /// (<see cref="BackupTargetErrorKind.LeaseHeld"/>), or the target failed in another way. In the last case a part may have been trimmed.</exception>
    /// <exception cref="InvalidDataException">The description of the chain is damaged, or is that of another chain. Nothing was trimmed, unless the description
    /// was replaced during the trim.</exception>
    /// <exception cref="NotSupportedException">The target trims its chains by itself, as a backup service does, so there is nothing to call this for. Or a
    /// newer version of FulcrumFS wrote the description of the chain. Nothing was trimmed, as above.</exception>
    /// <exception cref="IOException">A temporary file could not be written. A part may have been trimmed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<BackupChainTrimResult> TrimChainAsync(
        BackupTarget target, BackupChainInfo chain, IReferenceTimeSource? timeSource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(chain);
        BackupPackageVersion.ThrowIfDifferent(typeof(FileRepoBackup).Assembly);

        // Much of the work is synchronous file system work.
        return Task.Run(() => TrimCoreAsync(target, chain.Address, timeSource, ReferenceTimeValidation.Shared, TimeProvider.System, cancellationToken), cancellationToken);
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

    // With the validation of the time, and the clock that a lease is waited for on.
    internal static async Task<BackupChainTrimResult> TrimCoreAsync(
        BackupTarget target, BackupChainAddress chain, IReferenceTimeSource? timeSource, ReferenceTimeValidation validation, TimeProvider leaseTimers,
        CancellationToken cancellationToken)
    {
        var options = new BackupTrimOptions { LookAtTime = (info, token) => validation.LookForTrimAsync(info, timeSource, token) };

        var result = await BackupChainTrim.TrimChainAsync(target, chain, options, waitsForLease: true, leaseTimers, workDirectory: null, cancellationToken)
            .ConfigureAwait(false);

        return result is not null
            ? new BackupChainTrimResult(result)
            : throw new BackupTargetException(BackupTargetErrorKind.NotFound, $"The backup target has no chain '{chain}'.");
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
