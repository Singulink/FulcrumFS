using Singulink.Enums;

namespace FulcrumFS;

/// <content>
/// The backup policy.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Gets the backup policy that is attached to the repository, or <see langword="null"/> if it has none.
    /// </summary>
    /// <remarks>
    /// The policy belongs to the repository and not to the instance. This is the one that the instance read when it last opened the repository, or that a call
    /// of <see cref="SetBackupPolicyAsync"/> has set since. A policy whose removal has begun (see <see cref="RemoveBackupPolicyAsync"/>) is not returned any more, also
    /// if the removal was interrupted and is still to be finished. <see langword="null"/> does not tell the two apart. <see cref="RemoveBackupPolicyAsync"/> does: it
    /// finishes such a removal, and returns with <see cref="BackupPolicyChangeResult.Changed"/> set to <see langword="false"/> if there was nothing left to finish.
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
    /// Such a chain is one of a target that the policy no longer names, or names with other content, or for which a new chain was started; or one of a policy that was
    /// removed. The instance tries to close it, and tries again at each later housekeeping run for as long as it cannot: the target cannot be reached, the target
    /// provider does not know it, or something else is working on the chain. A chain that stays open can be restored from, but its backups never expire, so it
    /// takes up its space for good.</para>
    /// <para>
    /// <see cref="BackupChainLeftOpen.Failure"/> says what the last attempt failed with.</para>
    /// <para>
    /// <b>The instance remembers these chains in memory only.</b> One that is here when the application ends stays open and is not tried again, so an
    /// application that is about to end notes them, and closes them itself later with <see cref="FileRepoBackup.CloseChainAsync"/>.</para>
    /// <para>
    /// A chain that the instance does not know, because the file of the repository that names it cannot be read, is not here (see
    /// <see cref="BackupChainLeftOpen.ChainId"/>). The call that gave it up returns it, or the next call about the policy if that one failed.</para>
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
    /// change, and changes nothing. Every other change is made without that: a new target, a longer retention, another time validation or allowed clock
    /// offset.</para>
    /// <para>
    /// <b>A target that is removed gets no more backups,</b> and needs not be reachable, so one that is gone for good can be removed. The call then tries to close its
    /// chain of backups, for no longer than <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>. The chain keeps what it holds and can be restored from; once it
    /// is closed, its backups expire. If it cannot be closed, the call has still succeeded, and names it in <see cref="BackupPolicyChangeResult.ChainsLeftOpen"/>
    /// (see <see cref="BackupChainsToClose"/>). A target that is added later under the same ID starts a new chain, and so does one whose content is changed, which is
    /// removed and added.</para>
    /// <para>
    /// <b>The removal of a policy that was interrupted is finished first</b> (see <see cref="RemoveBackupPolicyAsync"/>), and the policy is then attached to a
    /// repository that has none, also if it is equal to the one that was being removed.</para>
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
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own.</exception>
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

        return await CallForPolicyAsync(() => Owner.SetBackupPolicyAsync(policy, allowedChanges, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the backup policy from the repository. Its deleted files are then removed by the removal rule of the instance, and no more backups are made.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the call until it begins to change the repository.</param>
    /// <returns>What the call did. <see cref="BackupPolicyChangeResult.Changed"/> is <see langword="false"/> if the repository has no policy.</returns>
    /// <remarks>
    /// <para>
    /// <b>It needs no backup services, and no target has to be reachable.</b> The call tries to close the chains of backups on the targets, for no longer than
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>. A chain keeps what it holds and can be restored from; once it is closed, its backups expire. If one
    /// cannot be closed, the call has still succeeded, and names it in <see cref="BackupPolicyChangeResult.ChainsLeftOpen"/> (see
    /// <see cref="BackupChainsToClose"/>).</para>
    /// <para>
    /// <b>Deleted files that the repository still keeps for the targets</b> are kept or removed by <see cref="FileRepoOptions.DeletedFileRemoval"/> from then on, like
    /// files that were deleted at the moment of the call, whether or not every target has them. No reader finds them again. Under
    /// <see cref="DeletedFileRemoval.Manual"/> they stay until a housekeeping run is told to remove them.</para>
    /// <para>
    /// <b>It is made between housekeeping runs,</b> as a change of the policy is (see <see cref="SetBackupPolicyAsync"/>). Transactions go on. If the call fails or
    /// the application ends once the removal has begun, the next housekeeping run finishes it, whichever instance makes it, and so does the next call of this
    /// method, of <see cref="SetBackupPolicyAsync"/> or of <see cref="StartNewBackupChainAsync"/>. The repository makes no backups meanwhile.</para>
    /// <para>
    /// <b>A file of the repository's backup directory that cannot be deleted keeps the removal from being finished,</b> and every housekeeping run fails until then. The
    /// exception, which is also the <see cref="FileRepoRunResult.Failure"/> of such a run, names the file and says what to do. What is in the file matters to the removal
    /// only where nothing else says which number the last run had.</para>
    /// <para>
    /// A policy that is attached later starts a new chain of backups on each of its targets, with a full backup. The numbers of the runs go on.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call is made from inside a callback of a housekeeping run; or the instance is read-only. Nothing was
    /// changed.</exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own.</exception>
    /// <exception cref="TimeoutException">The repository's lock could not be had within the access wait. Nothing was changed.</exception>
    /// <exception cref="IOException">Something could not be read or written, or the instance lost the repository while the call was under way. If the removal had
    /// begun, <see cref="BackupPolicy"/> is <see langword="null"/>, and the next housekeeping run finishes it.</exception>
    /// <exception cref="InvalidDataException">The repository's info file or the backup policy that it has cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. Nothing was changed.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task<BackupPolicyChangeResult> RemoveBackupPolicyAsync(CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException<BackupPolicyChangeResult>(refusal);

        return CallForPolicyAsync(() => Owner.RemoveBackupPolicyAsync(cancellationToken));
    }

    /// <summary>
    /// Gives up the chain of backups of a target of the backup policy and starts a new one, for a target that is <see cref="BackupTargetState.Stopped"/>, or whose
    /// chain is not to be gone on with for another reason.
    /// </summary>
    /// <param name="targetId">The ID of the target, in any case.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the call until it begins to change the repository.</param>
    /// <returns>The chains that were given up and that the call did not close. Empty if there are none. There is one at most, unless the repository had recorded more than
    /// one chain for the target; but a chain of any target that the instance has given up without knowing it is named here too, if no call has named it yet (see
    /// <see cref="BackupChainLeftOpen.ChainId"/>).</returns>
    /// <remarks>
    /// <para>
    /// The next housekeeping run starts the new chain with a full backup, as for a target that was just added. The other targets go on as before. Until that
    /// backup is complete the repository keeps the files that are deleted, whatever the other targets have.</para>
    /// <para>
    /// <b>Files that were deleted after the last run whose changes the old chain has, and before the new full backup, get no copy in the new chain.</b> The repository
    /// destroys them once that backup is complete. The old chain still has those of them that it had received, as files that were never deleted. Of one that was
    /// added after that run as well, no chain of this target has a copy. Other targets get those files as usual.</para>
    /// <para>
    /// <b>The old chain gets no more backups.</b> It keeps what it holds and can be restored from. The call tries to close it, for no longer than
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>, so that its backups expire. If it cannot, the call has still succeeded, returns the chain, and each
    /// later housekeeping run tries again for as long as the application runs (see <see cref="BackupChainsToClose"/>). The target does not have to be reachable for
    /// the call, but the target provider has to know it.</para>
    /// <para>
    /// It is made between housekeeping runs, as a change of the policy is (see <see cref="SetBackupPolicyAsync"/>). A removal of the policy that was interrupted is
    /// finished first, and the call then throws, since the repository has no policy.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="targetId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="targetId"/> cannot be the ID of a target (see <see cref="BackupPolicyTarget.Id"/>).</exception>
    /// <exception cref="InvalidOperationException">The repository has no backup policy, or it names no such target; or the instance has no backup services, or their
    /// provider does not know the target; or the call is made from inside a callback of a housekeeping run; or the instance is read-only. Nothing was changed.
    /// </exception>
    /// <exception cref="NotSupportedException">The repository has a format that this library cannot own.</exception>
    /// <exception cref="TimeoutException">The repository's lock could not be had within the access wait. Nothing was changed.</exception>
    /// <exception cref="IOException">Something could not be written, or the instance lost the repository while the call was under way; or the provider cancelled a
    /// request by itself. The target goes on with its old chain or has none, and the call can be made again.</exception>
    /// <exception cref="InvalidDataException">The repository's info file or the backup policy that it has cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. Nothing was changed.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public Task<IReadOnlyList<BackupChainLeftOpen>> StartNewBackupChainAsync(string targetId, CancellationToken cancellationToken = default)
    {
        if (RefuseIfReadOnly() is { } refusal)
            return Task.FromException<IReadOnlyList<BackupChainLeftOpen>>(refusal);

        return StartAsync();

        async Task<IReadOnlyList<BackupChainLeftOpen>> StartAsync()
        {
            ArgumentNullException.ThrowIfNull(targetId);
            string id = BackupTargetId.Normalize(targetId);

            return await CallForPolicyAsync(() => Owner.StartNewBackupChainAsync(id, cancellationToken)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns why a chain may lack something that the repository has, and what can be done about it, for a restore (see
    /// <see cref="RepoOwner.FindWhatChainLacksAsync"/>); or <see langword="null"/> if it has everything. The instance is not read-only.
    /// </summary>
    internal Task<string?> FindWhatChainLacksAsync(BackupChainAddress chain, ChangeSetReference asOf, CancellationToken cancellationToken)
    {
        return CallForPolicyAsync(() => Owner.FindWhatChainLacksAsync(chain, asOf, cancellationToken));
    }

    // A call about the policy, as every operation is made: what is queued is raised at its end.
    private async Task<T> CallForPolicyAsync<T>(Func<Task<T>> call)
    {
        ThrowIfDisposed();
        T result;

        try
        {
            result = await call().ConfigureAwait(false);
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
