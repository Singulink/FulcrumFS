namespace FulcrumFS;

/// <content>
/// The call that starts a new chain for a target of the backup policy (the plan's 9.1).
/// </content>
internal sealed partial class RepoOwner
{
    /// <summary>
    /// Gives up the chain of a target of the policy, so that the next run starts a new one with a base.
    /// </summary>
    /// <param name="targetId">The normalized ID of the target.</param>
    /// <param name="cancellationToken">A token that cancels the call until it begins to remove the files of the target. It has changed nothing then.</param>
    /// <returns>The chains that were given up and are not closed: those that the cursor and the base file of the target named. One of them that could not be read stands
    /// for a chain that is not known, and so do those of other targets that no call has named yet. Empty if all are closed or the target had none.</returns>
    /// <remarks>
    /// <para>
    /// It is made between runs, inside an entry of a run, as a change of the policy is (see <see cref="SetBackupPolicyAsync"/>), once a detach that was interrupted is
    /// finished and the leftovers are removed. The pass of the target is cancelled and the gate closed to it. Then the base file is removed, if there is
    /// one, and after it the cursor. <b>Without either the target has no chain, which is the point at which the new one has been asked for.</b> The base file goes first,
    /// since beside a cursor it is a leftover: an interruption between the two leaves the old chain in use. A base that was under way has no cursor, and with its
    /// file in place the next pass would go on with it.</para>
    /// <para>
    /// The gate holds from then on, since the target has no cursor: nothing is destroyed for any target until the base has completed. A stop and the last failure of
    /// the target are forgotten, and what a pass of the old chain still finds says nothing about the target (see <see cref="RepoBackupTargets.StartNewChain"/>).
    /// </para>
    /// <para>
    /// With nothing held, at the end, the old chain is closed, for no longer than the usual access wait, and by each later run if it cannot be. <b>If the process
    /// ends before that,</b> nothing in the repository names the chain any more: it stays open, and the status of the target names it once the run has asked the target
    /// for the base (see <see cref="BackupTargetStatus.OtherOpenChains"/>).</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The repository has no policy, or it names no such target; or the instance has no backup services, or their provider
    /// does not know the target; or the call is made from inside one of a run's own callbacks. Nothing was changed.</exception>
    /// <exception cref="NotSupportedException">As in <see cref="EnsureLockAsync"/>.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait, or something stayed inside the gate for that long.
    /// Nothing was changed.</exception>
    /// <exception cref="IOException">A file could not be removed, or the instance lost its session while the call was under way, or the provider cancelled a request by
    /// itself. The target has its old chain or none, and the call can be made again.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. Nothing was changed.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public async Task<IReadOnlyList<BackupChainLeftOpen>> StartNewBackupChainAsync(string targetId, CancellationToken cancellationToken)
    {
        const string NotDone = "No new chain of backups was started";

        // The call makes synchronous I/O, which is not made on the caller's thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ThrowIfInsideRunCallback("A new chain of backups cannot be started");

        while (true)
        {
            await EnsureLockAsync(cancellationToken).ConfigureAwait(false);
            var current = _backupPolicy;

            if (_isDetaching)
            {
                await TryDetachAsync(current, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (current is null)
                throw new InvalidOperationException($"{NotDone}: the repository has no backup policy.");

            if (!current.Policy.Targets.Any(t => t.Id == targetId))
                throw new InvalidOperationException($"{NotDone}: the backup policy of the repository names no target with the ID '{targetId}'.");

            // A chain is not given up for one that this instance could not begin, as for a target that is added.
            if (_options.BackupServices is null)
                throw new InvalidOperationException($"{NotDone}: the instance has no backup services, which provide its targets. {SetServicesMessage}");

            await RefuseUnknownTargetsAsync([targetId], NotDone, cancellationToken).ConfigureAwait(false);

            // The chains of leftovers, which the next run closes, and those of the target.
            var leftovers = new List<BackupChainLeftOpen>();
            var chains = new List<BackupChainLeftOpen>();

            try
            {
                using var run = await EnterForPolicyAsync(cancellationToken).ConfigureAwait(false);

                if (run is null || _backupPolicy != current || _isDetaching)
                    continue;

                await GiveUpChainAsync(run, current.Policy, targetId, leftovers, chains, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Kept here, whatever ended the call: the files that named them are gone.
                KeepChains([.. leftovers, .. chains]);
            }

            NoteRunDue(RepoRunDue.LeftByOperation);

            // Of the leftovers, those that are not known: nothing else names them.
            var known = chains.FindAll(c => c.ChainId is not null);
            return [.. await BackupTargets.CloseChainsAsync(known, _lifetime.Token).ConfigureAwait(false), .. TakeUnknownChains()];
        }
    }

    // MUST BE CALLED INSIDE THE ENTRY OF A RUN. Adds the chains of the target to the list once its files are gone.
    private async Task GiveUpChainAsync(
        RepoRun run, BackupPolicy policy, string targetId, List<BackupChainLeftOpen> leftovers, List<BackupChainLeftOpen> chains,
        CancellationToken cancellationToken)
    {
        var entryToken = run.CancellationToken;
        bool isDropping = false;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entryToken);

            StepHook?.Invoke(RepoOwnerStep.PolicyChangeEntered);
            ConfirmOwnershipForPolicy();
            await RemoveTargetLeftoversAsync(policy.Targets, leftovers, isRequired: true, PolicyLockWait, ConfirmOwnership, linked.Token).ConfigureAwait(false);

            // Until the end of this, no pass and no reclaim begins.
            using var closing = await BackupTargets.CloseForAsync([targetId], linked.Token).ConfigureAwait(false);
            var givenUp = await ReadChainsOfTargetFilesAsync(id => id == targetId, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();

            isDropping = true;
            var target = policy.Targets.First(t => t.Id == targetId);

            try
            {
                // Something outside the library can have removed the directory, and both files with it. A volume that has gone away looks the same but for the check.
                if (Layout.Backup.TargetsDirectory.Exists)
                {
                    var retry = RetryTimer.Start(PolicyLockWait, PolicyWriteRetryDelay);
                    await DropAsync(Layout.Backup.GetBaseFile(targetId), retry).ConfigureAwait(false);
                    StepHook?.Invoke(RepoOwnerStep.TargetBaseFileDropped);
                    await DropAsync(Layout.Backup.GetCursorFile(targetId), retry).ConfigureAwait(false);

                    // Nothing is written after this that would take the deletions with it, and the old chain is about to be closed.
                    DurableIO.FlushDirectory(Layout.Backup.TargetsDirectory);
                }
                else
                {
                    ConfirmOwnershipForPolicy();
                }
            }
            catch
            {
                // One of them can be gone. On a volume that has gone away both look so: the check, made after they were read, tells that apart.
                var position = BackupTargetPosition.Read(Layout.Backup, target);

                if (ConfirmOwnership())
                {
                    if (position.HasNoChain)
                        GiveUp();
                    else
                        BackupTargets.ReloadPosition(targetId, position);
                }

                throw;
            }

            GiveUp();
            StepHook?.Invoke(RepoOwnerStep.TargetCursorDropped);

            void GiveUp()
            {
                chains.AddRange(givenUp);
                BackupTargets.StartNewChain(targetId);
            }
        }
        catch (OperationCanceledException) when (entryToken.IsCancellationRequested && (isDropping || !cancellationToken.IsCancellationRequested))
        {
            throw _isDisposed ? new ObjectDisposedException(DisposedObjectName) : CreatePolicySessionEndedException();
        }

        // ACTS BY PATH: each try after a check of its own.
        async ValueTask DropAsync(IAbsoluteFilePath file, RetryTimer retry)
        {
            while (true)
            {
                ConfirmOwnershipForPolicy();

                try
                {
                    StepHook?.Invoke(RepoOwnerStep.TargetFileDropping);
                    file.Delete();
                    return;
                }
                catch (IOException)
                {
                    if (!await retry.TryWaitAsync(entryToken).ConfigureAwait(false))
                        throw;
                }
            }
        }
    }
}
