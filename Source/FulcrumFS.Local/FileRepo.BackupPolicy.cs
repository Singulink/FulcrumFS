using Singulink.Enums;

namespace FulcrumFS;

/// <content>
/// The backup policy.
/// </content>
public sealed partial class FileRepo
{
    // SEAM (the plan's 9.1 and 7.8, phase 3): RemoveBackupPolicyAsync and StartNewBackupChainAsync go here.

    /// <summary>
    /// Gets the backup policy that is attached to the repository, or <see langword="null"/> if it has none.
    /// </summary>
    /// <remarks>
    /// The policy belongs to the repository and not to the instance. This is the one that the instance read when it last opened the repository, or that a call
    /// of <see cref="SetBackupPolicyAsync"/> has set since.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The repository has not been opened yet: no open has returned and no operation has run. Or the instance is
    /// read-only.</exception>
    public BackupPolicy? BackupPolicy
    {
        get {
            if (RefuseIfReadOnly() is { } refusal)
                throw refusal;

            if (Owner.RepositoryId == Guid.Empty)
            {
                throw new InvalidOperationException(
                    "The backup policy of the repository is not known until the repository has been opened. Call " +
                    $"'{nameof(EnsureCreatedAsync)}' or '{nameof(EnsureInitializedAsync)}' first.");
            }

            return Owner.BackupPolicy;
        }
    }

    /// <summary>
    /// Gets the chains that get no more backups and that the instance has yet to close, on whatever target they are. Empty if there are none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Such a chain is one of a target that the policy no longer names, or names with other content. The instance tries to close it, and tries again at each
    /// later housekeeping run for as long as it cannot: the target cannot be reached, the target provider does not know it, or something else is working on the
    /// chain. A chain that stays open can be restored from, but its backups never expire, so it takes up its space for good.</para>
    /// <para>
    /// <see cref="BackupChainLeftOpen.Failure"/> says what the last attempt failed with.</para>
    /// <para>
    /// <b>The instance remembers these chains in memory only.</b> One that is here when the application ends stays open and is not tried again, so an
    /// application that is about to end notes them, and closes them itself.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The instance is read-only.</exception>
    public IReadOnlyList<BackupChainLeftOpen> BackupChainsToClose
    {
        get {
            if (RefuseIfReadOnly() is { } refusal)
                throw refusal;

            return Owner.BackupTargets.GetChainsToClose();
        }
    }

    /// <summary>
    /// Attaches a backup policy to the repository, or changes the one that is attached.
    /// </summary>
    /// <param name="policy">The policy that the repository is to have.</param>
    /// <param name="allowedChanges">The changes that cannot be undone and that the caller means to make. By default none is allowed, and a call that would
    /// make one throws.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call until it begins to write the policy.</param>
    /// <returns>What the call did.</returns>
    /// <remarks>
    /// <para>
    /// The policy is stored in the repository, which has it from then on, whatever instance opens it. <b>A policy that is equal to the one attached changes
    /// nothing,</b> and the call returns at once, so an application can make it each time it starts. An instance that opens a repository with a policy that
    /// it cannot serve, because it has no backup services, opens it normally.</para>
    /// <para>
    /// <b>What cannot be undone has to be allowed.</b> A shorter retention needs <see cref="BackupPolicyChanges.ShortenRetention"/>. A target that the policy
    /// no longer names, or names with other content, needs <see cref="BackupPolicyChanges.RemoveTargets"/>. Without it the call throws, names every such
    /// change, and changes nothing. This version of the library cannot remove a target yet: such a change throws a <see cref="NotSupportedException"/> even
    /// if it is allowed. Every other change is made: a new target, a longer retention, another time validation or allowed clock offset.</para>
    /// <para>
    /// <b>What it needs.</b> To attach a policy or to add a target, the instance must have backup services (see
    /// <see cref="FileRepoOptions.UseBackupServices"/>) whose provider knows every target that is added. The provider is asked for each of them, and whether
    /// a target can be reached is not looked at. A policy that begins to validate times against a reference time source needs services that have one.</para>
    /// <para>
    /// <b>What the provider throws comes out of the call unchanged,</b> whatever its type, and nothing was changed then. The one exception is a cancellation
    /// that the provider made by itself, such as the timeout of an HTTP request: it comes out inside an <see cref="IOException"/>, so that an
    /// <see cref="OperationCanceledException"/> always means that <paramref name="cancellationToken"/> was cancelled.</para>
    /// <para>
    /// <b>It is made between housekeeping runs.</b> The call waits for a run that is under way, for as long as that takes, and a run that comes meanwhile
    /// waits for the call. Transactions go on. Only a commit that removes the files it deleted (see <see cref="DeletedFileRemoval.AtCommit"/>) and the
    /// writing of the policy keep each other waiting, neither for longer than <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>. After a
    /// change a run is due within about one interval of <see cref="FileRepoOptions.Housekeeping"/>. Under <see cref="HousekeepingSchedule.Manual"/> the
    /// application makes it.</para>
    /// <para>
    /// <b>Files that are deleted already when a policy is attached get no copy in any backup.</b> A file whose deletion has committed, and that
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/> still keeps in the repository, loses what is left of its delay: the first housekeeping run that backs
    /// up under the policy takes it out of the repository's files, and it is destroyed once every target has its first full backup, which does not contain it.
    /// An application that needs those files for longer attaches the policy once they have been removed, or makes a copy of the repository's volume
    /// first.</para>
    /// <para>
    /// <b>Under a policy a deleted file leaves the repository's files at the next housekeeping run,</b> whatever
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/> says, and is kept in the repository's storage for the targets. The housekeeping runs of an instance that
    /// has no backup services end as <see cref="FileRepoRunOutcome.BackupNotConfigured"/>: they remove no deleted file, and the repository's records grow
    /// until an instance that has them makes a run.</para>
    /// <para>
    /// <b>A target for deleted files only</b> (see <see cref="BackupTargetContent.DeletedFilesOnly"/>) gets no copy of a file before it is deleted. A policy that has
    /// no other target protects against deletions, and not against the loss of the repository. This version of the library cannot restore from such a chain yet.
    /// </para>
    /// <para>
    /// If the call fails while it writes, the repository has either the policy before or the one given, never a part of one, and the call can be made
    /// again.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="allowedChanges"/> has a value that is not defined.</exception>
    /// <exception cref="InvalidOperationException">The change cannot be undone and was not allowed; or the instance lacks the backup services or the time
    /// source that it needs; or the provider does not know a target; or the policy names more targets than the repository can store, which is at least
    /// several hundred; or the call is made from inside a callback of a housekeeping run; or the instance is read-only. Nothing was changed.</exception>
    /// <exception cref="NotSupportedException">The change removes a target or changes its content, which this version of the library cannot do yet. Nothing was
    /// changed. Or the repository has a format that this library cannot own.</exception>
    /// <exception cref="TimeoutException">The repository's lock could not be had within the access wait, or commits that remove their deleted files kept the
    /// policy from being written for that long. The policy was not changed.</exception>
    /// <exception cref="IOException">The policy could not be written, or the instance lost the repository while the call was under way; or the provider
    /// cancelled a request by itself, whose <see cref="OperationCanceledException"/> is the inner exception.</exception>
    /// <exception cref="InvalidDataException">The repository's info file or the backup policy that it has cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. The policy was not changed.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task<BackupPolicyChangeResult> SetBackupPolicyAsync(
        BackupPolicy policy, BackupPolicyChanges allowedChanges = BackupPolicyChanges.None, CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException<BackupPolicyChangeResult>(refusal);

        return SetBackupPolicyCoreAsync(policy, allowedChanges, cancellationToken);
    }

    private async Task<BackupPolicyChangeResult> SetBackupPolicyCoreAsync(
        BackupPolicy policy, BackupPolicyChanges allowedChanges, CancellationToken cancellationToken)
    {
        if (!allowedChanges.IsValid())
            throw new ArgumentOutOfRangeException(nameof(allowedChanges), allowedChanges, "The value has a change that is not defined.");

        ThrowIfDisposed();
        BackupPolicyChangeResult result;

        try
        {
            result = await Owner.SetBackupPolicyAsync(policy, allowedChanges, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            EndOperation(isFailing: true);
            throw;
        }

        EndOperation();
        return result;
    }

    /// <summary>
    /// Waits until the targets of the backup policy have the changes of the housekeeping runs, for a caller that needs a backup to have arrived.
    /// </summary>
    /// <param name="throughRun">The number of the run whose changes, with those of every run before it, the targets are to have; or <see langword="null"/> for the
    /// newest run that has reported changes.</param>
    /// <param name="targetId">The ID of the one target to wait for, in any case, whatever the others do; or <see langword="null"/> for every target of the
    /// policy.</param>
    /// <param name="cancellationToken">A cancellation token that ends the wait. The work on the targets goes on.</param>
    /// <returns>The status of each target that was waited for, ordered by ID; empty if the repository has no backup policy.</returns>
    /// <remarks>
    /// <para>
    /// <b>The call returns when each target has the run or cannot get it for now,</b> so the caller looks at what it returns: a target has the run if its
    /// <see cref="BackupTargetStatus.AppliedThroughRun"/> has reached it, whatever its state is, since the work on the target may still go on. If a target is
    /// behind and nothing is working on it, the call starts the work, and a failure of that work, or of the work that it found under way, is reported in the
    /// status and not thrown (see <see cref="BackupTargetStatus.Failure"/>).</para>
    /// <para>
    /// <b>It never waits for a housekeeping run.</b> A target gets the changes of a run once that run is over, and its first full backup is started by a run. Where
    /// a run is needed first, the call returns at once and the target is <see cref="BackupTargetState.Behind"/>. That is also so in an instance that has just
    /// opened the repository, or opened it again, until its first run is over. To bring a backup up to date, call
    /// <see cref="RunHousekeepingAsync(CancellationToken)"/> and then this.</para>
    /// <para>
    /// The first full backup of a target can take as long as copying the whole repository, and work on a target that does not answer has no limit of its own: use
    /// the token, or name the target that matters. Only work that the instance has cancelled, and that has not returned for
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/> since, is not waited for: nothing can be started for the target until it returns, and the status
    /// says so (see <see cref="BackupTargetStatus.Failure"/>).</para>
    /// <para>
    /// A target that works can be waited for longer than its own work takes, for up to an hour: before deleted files are removed from the repository, the backups of
    /// all targets are checked together once in a while, and new work on each of them is held back until the work that is under way on the others has ended.</para>
    /// <para>
    /// <b>The call cannot be made from inside a callback of a housekeeping run,</b> such as the resolver: the run waits for the callback, and the first full backup
    /// of a target can wait for the run.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="throughRun"/> is not a positive number.</exception>
    /// <exception cref="ArgumentException"><paramref name="targetId"/> cannot be the ID of a target (see <see cref="BackupPolicyTarget.Id"/>).</exception>
    /// <exception cref="InvalidOperationException">The backup policy names no target with the ID <paramref name="targetId"/>, or no longer does; or the call is made
    /// from inside the backup target provider while the instance works on a target, from inside the reference time source while it is asked, or from inside a
    /// callback of a housekeeping run; or the instance is read-only.</exception>
    /// <exception cref="TimeoutException">The repository's lock could not be had within the access wait.</exception>
    /// <exception cref="IOException">The instance lost the repository while the call waited.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed, also while the call waited.</exception>
    public Task<IReadOnlyList<BackupTargetStatus>> WaitForTargetsAsync(
        long? throughRun = null, string? targetId = null, CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException<IReadOnlyList<BackupTargetStatus>>(refusal);

        return WaitForTargetsCoreAsync(throughRun, targetId, cancellationToken);
    }

    private async Task<IReadOnlyList<BackupTargetStatus>> WaitForTargetsCoreAsync(long? throughRun, string? targetId, CancellationToken cancellationToken)
    {
        if (throughRun is <= 0)
            throw new ArgumentOutOfRangeException(nameof(throughRun), throughRun, "The number of a run is positive.");

        if (targetId is not null)
            targetId = BackupTargetId.Normalize(targetId);

        ThrowIfDisposed();
        IReadOnlyList<BackupTargetStatus> statuses;

        try
        {
            statuses = await Owner.WaitForTargetsAsync(throughRun, targetId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            EndOperation(isFailing: true);
            throw;
        }

        EndOperation();
        return statuses;
    }
}
