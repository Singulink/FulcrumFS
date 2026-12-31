namespace FulcrumFS;

/// <content>
/// The public side of the upgrade of a repository of format version 1 or 2: the dry run, and the event that reports an upgrade. The upgrade itself is
/// made by the open (see <see cref="RepoOwner.OpenAsync"/>), whichever operation makes it, because <see cref="FileRepoOptions.ToRepoOwnerOptions"/>
/// allows it.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Reports what an upgrade of the repository in the specified directory to format version 3 would do, without changing anything.
    /// </summary>
    /// <param name="baseDirectory">The base directory of the repository.</param>
    /// <returns>What an upgrade made now would do (see <see cref="RepoUpgradeResult"/>), with <see cref="RepoUpgradeResult.IsDryRun"/> set.</returns>
    /// <remarks>
    /// <para>
    /// <b>It takes no lock and writes nothing,</b> so it can be made while a process of FulcrumFS 2.x still uses the repository, which is how a host
    /// finds out what an upgrade will do before it stops that process to upgrade. It reports what the repository's cleanup directory held when it was
    /// looked at: what an upgrade would convert, by kind and count, what it would set aside in <see cref="RepoUpgradeResult.LeftoversDirectory"/>, and
    /// what it would leave. An entry that a transaction of FulcrumFS 2.x holds open is counted as what it is; an upgrade made while the transaction still
    /// holds it would leave it until it is let go. An entry that cannot be read is in <see cref="RepoUpgradeResult.Left"/>. A file in the place of the
    /// leftovers directory is reported as the upgrade would meet it: what would be set aside is left.</para>
    /// <para>
    /// <b>What it finds in the directory:</b></para>
    /// <list type="bullet">
    /// <item>A repository of format version 1 or 2 is reported as an upgrade from that version would find it.</item>
    /// <item>A repository whose upgrade began and is not complete is reported as the next open would carry the upgrade on (see
    /// <see cref="RepoUpgradeResult.IsCarriedOn"/>). It has format version 3 already, and FulcrumFS 2.x no longer opens it.</item>
    /// <item>A repository of format version 3 that needs no upgrade is reported so (see <see cref="RepoUpgradeResult.IsNeeded"/>), with nothing else.
    /// </item>
    /// <item>A directory that holds no repository throws a <see cref="DirectoryNotFoundException"/>, and one that is a backup chain of a repository a
    /// <see cref="NotSupportedException"/>.</item>
    /// </list>
    /// <para>
    /// The upgrade itself is made by the first open of the repository by an instance whose <see cref="FileRepoOptions.MinimumFormatVersion"/> allows it,
    /// and cannot be undone. <see cref="RepositoryUpgraded"/> reports it.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="baseDirectory"/> is <see langword="null"/>.</exception>
    /// <exception cref="DirectoryNotFoundException">The base directory does not exist or does not hold a repository.</exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed.</exception>
    /// <exception cref="NotSupportedException">The repository has a format version newer than this library supports, or the directory is a backup chain
    /// of a repository.</exception>
    /// <exception cref="IOException">The repository's info file or its cleanup directory could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not read the repository's info file or list its cleanup directory.</exception>
    public static RepoUpgradeResult DryRunUpgrade(IAbsoluteDirectoryPath baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        return RepoUpgrade.DryRun(baseDirectory);
    }

    /// <summary>
    /// Occurs when the instance has upgraded the repository from format version 1 or 2 to format version 3 in place, or has carried on an upgrade that
    /// an earlier open began.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoUpgradeResult"/> that says what the upgrade did: whether it is complete, what it
    /// converted, what it set aside in <see cref="RepoUpgradeResult.LeftoversDirectory"/> for a person to look at, and what it left for a later open. An
    /// upgrade that is not complete leaves the repository usable, and every later open carries it on, until one completes it. <b>The event is raised for
    /// each open that upgraded the repository or carried the upgrade on,</b> with what that open did, so an upgrade that takes several opens raises it
    /// several times; the instances that make those opens may be different ones.</para>
    /// <para>
    /// It is raised at the end of the operation whose open made the upgrade: <see cref="EnsureCreatedAsync(CancellationToken)"/>,
    /// <see cref="EnsureInitializedAsync(CancellationToken)"/>, or the first operation of the application, which opens the repository itself. An open
    /// waits for an upgrade however long it takes; another operation waits no longer than <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>, and if
    /// it gives up, the upgrade goes on and the event is raised by the next operation that finishes. It comes before <see cref="SessionRestarted"/>,
    /// <see cref="IndeterminateFilesUnresolved"/> and <see cref="HousekeepingOverdue"/> of that open, and after <see cref="CorruptionDetected"/> for each
    /// damaged journal of FulcrumFS 2.x that the upgrade found (see <see cref="RepoUpgradeResult.DamagedJournals"/>).</para>
    /// <para>
    /// <b>An open that fails.</b> One operation can make several attempts to open the repository within its wait. An attempt that upgraded the repository,
    /// or carried the upgrade on, and then failed is reported by the next attempt of this instance that succeeds, before that attempt's own report; if the
    /// instance is disposed first, it is not reported. An attempt whose upgrade itself failed part way, for an I/O error, reports nothing (see
    /// <see cref="RepoUpgradeResult"/>).</para>
    /// <para>
    /// <b>An exception that a handler throws does not fail the open:</b> it is listed in the result of the next housekeeping run (see
    /// <see cref="FileRepoRunResult.EventHandlerExceptions"/>). Every subscriber is called, one by one, whatever the others throw.</para>
    /// <para>
    /// Subscribe before the first operation, since that one may upgrade the repository. To find out what an upgrade would do before it is made, use
    /// <see cref="DryRunUpgrade"/>.</para>
    /// </remarks>
    public event RepoEventHandler<FileRepo, RepoUpgradeResult>? RepositoryUpgraded;

    // The subscribers of the event, for the owner's events, which call each subscriber on its own.
    internal RepoEventHandler<FileRepo, RepoUpgradeResult>? RepositoryUpgradedHandler => RepositoryUpgraded;
}
