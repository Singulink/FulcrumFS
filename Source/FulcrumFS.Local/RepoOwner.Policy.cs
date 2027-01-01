using System.Text;

namespace FulcrumFS;

/// <content>
/// The backup policy (the plan's 9.1): what the instance knows of it, its loading at a session start (the plan's 5.5, step 7), and the call that attaches and
/// changes it. The call that removes it is in <c>RepoOwner.Detach.cs</c>, and the one that starts a new chain for a target in <c>RepoOwner.NewChain.cs</c>.
/// </content>
internal sealed partial class RepoOwner
{
    private const string NotSetMessage = "The backup policy was not set";
    private const string SetServicesMessage = $"Set them with {nameof(FileRepoOptions)}.{nameof(FileRepoOptions.UseBackupServices)}.";

    // The longest time limit that the policy lock takes.
    private static readonly TimeSpan MaxPolicyLockWait = TimeSpan.FromMilliseconds(int.MaxValue);

    // The time between two tries of a write that failed. What fails one and lets the next succeed is a reader that has the file open for a moment on
    // Windows, and commits that remove wait for the lock meanwhile, so it is short.
    private static readonly TimeSpan PolicyWriteRetryDelay = TimeSpan.FromMilliseconds(20);

    // The file of the backup policy that is attached, or null if none is, as the last session start loaded it or a call that changed it since left it.
    // Written only while the policy lock is held in write mode (see SetLoadedPolicy), but for a detach, which changes nothing that a commit goes by.
    private volatile BackupPolicyFile? _backupPolicy;

    // The chains that the leftovers named which an attach has removed before it failed. The files are gone, so they are kept for the next call that succeeds to
    // name them.
    private IReadOnlyList<BackupChainLeftOpen> _chainsOfFailedAttach = [];

    // The chains that were given up without being known by their ID, and that no result has named yet: those of a call that failed, of a detach that a run has finished,
    // and of leftovers that a session start or the call that starts a new chain has removed. Locked on itself, and forgotten with the instance.
    private readonly List<BackupChainLeftOpen> _unknownChains = [];

    /// <summary>
    /// Gets a value indicating whether a backup policy is attached to the repository, as the last session start read it from disk or a call that attached one
    /// since left it. A run reads it, and so does a commit under <see cref="DeletedFileRemoval.AtCommit"/>, which removes its own deletions only while none is
    /// attached and reads this only while it holds <see cref="PolicyLock"/> in read mode. The rest of a commit is the same with or without a policy. While a detach
    /// is not finished (see <see cref="IsDetaching"/>) the repository still counts as one with a policy.
    /// </summary>
    public bool HasBackupPolicy => _backupPolicy is not null || _isDetaching;

    /// <summary>
    /// Gets the backup policy that is attached to the repository, or <see langword="null"/> if none is, a detach is not finished (see <see cref="IsDetaching"/>) or
    /// no session has started yet.
    /// </summary>
    public BackupPolicy? BackupPolicy => _backupPolicy?.Policy;

    /// <summary>
    /// Gets the backup services of the instance, or <see langword="null"/> if it has none (see <see cref="RepoOwnerOptions.BackupServices"/>).
    /// </summary>
    public FileRepoBackupServices? BackupServices => _options.BackupServices;

    /// <summary>
    /// Gets the longest time that anything waits for <see cref="PolicyLock"/>: the usual access wait, as far as the lock takes one.
    /// </summary>
    internal TimeSpan PolicyLockWait => _options.AccessWait < MaxPolicyLockWait ? _options.AccessWait : MaxPolicyLockWait;

    /// <summary>
    /// Attaches a backup policy to the repository, or changes the one that is attached (the plan's 9.1 and decision 78).
    /// </summary>
    /// <param name="policy">The policy that the repository has from then on.</param>
    /// <param name="allowedChanges">The changes that cannot be undone and that the caller means to make.</param>
    /// <param name="cancellationToken">A token that cancels the call until it begins to write. It has changed nothing of the policy then.</param>
    /// <remarks>
    /// <para>
    /// <b>What is asked first.</b> A detach that was interrupted is finished before anything else (see <see cref="RemoveBackupPolicyAsync"/>): the policy file can
    /// still be there and equal to the one given. The policy is then compared with the one that the instance knows, which needs no wait: an equal one returns at
    /// once, whatever services the instance has and whatever it is doing. Then come the refusals, and last the provider, which is asked for each target that is added. All
    /// of that is outside every lock and outside the entry of a run, so the provider may use the repository.</para>
    /// <para>
    /// <b>Between runs.</b> The change is made inside an entry of a run (<see cref="TryEnterRun"/>), as the flags of an enumeration are read (see
    /// <see cref="TryReadFileFlagsAsync"/>): the call waits for a run that is inside its steps, with the caller's token and no other bound, and a run that
    /// comes meanwhile waits for the call. If the policy is no longer the one that was compared once the entry is had, because another call or another
    /// session changed it, the call leaves the entry and starts over.</para>
    /// <para>
    /// <b>Inside the entry,</b> in this order: the leftovers of targets that the policy before does not name, or names with another content kind, are removed
    /// from <c>backup/targets/</c>, all of them at an attach, so that none is there when a target of that ID starts its chain; the directories of the backup
    /// are created; the work on the targets that the change takes away is cancelled and the gate closed to it, which waits for no pass (see
    /// <see cref="RepoBackupTargets.CloseForAsync"/>); <see cref="PolicyLock"/> is entered in write mode, for no longer than the usual access wait;
    /// <c>backup/policy</c> is written, which is the moment at which a change has happened; and an attach then writes the info file, which is the moment at
    /// which an attach has. The memory of the instance follows and the lock is released. The files of the targets that the change has taken away are leftovers from
    /// then on and are removed, the entry is left, and a run is noted as due. The work on a target that stays goes on, and the run brings the values of the policy
    /// to its chain. A target that is named with other content is taken away and added again.</para>
    /// <para>
    /// <b>With nothing held,</b> at the end, the chains that the leftovers and the files of the removed targets named are closed, for no longer than the usual
    /// access wait. One that cannot be is
    /// left open and named in the result, and each later run tries again (see <see cref="RepoBackupTargets.CloseChainsAsync"/>). If the call fails once the
    /// leftovers are gone, the next run closes them. An attach closes none and only names them; if it fails, the next call that succeeds does.</para>
    /// <para>
    /// <b>Ownership</b> is confirmed before the first of these changes and twice in each try of each of the two writes, before its temporary file is written
    /// and right before that is moved into place, never from an earlier confirmation. A write that fails is tried again until the usual access wait has passed
    /// since the lock was entered, as a reader that has the file open makes it fail on Windows. From the moment the lock is held the caller's token is no
    /// longer observed.</para>
    /// <para>
    /// <b>What an interruption leaves.</b> Before the write of <c>backup/policy</c>: directories, which mean nothing by themselves. Between the two
    /// writes of an attach: a <c>backup/policy</c> of a repository without a policy, which nothing reads, since the info file says whether one is attached, and
    /// which the next attach replaces. After the last write: the policy as it was given, which the next session start loads, and the files of a removed target,
    /// which are not counted as those of any target. The next session start removes them and has the next run close their chain, and so does the next call that
    /// changes the policy, before a target of that ID can start its chain. A file that cannot be deleted does not fail the call for the same reason.</para>
    /// <para>
    /// <b>A write that failed and may have reached the file</b> is settled by what is on disk. If that is still what the instance knows, the call has
    /// changed nothing. If not, the hold is given up, so that the next take loads the policy as it is.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The change is refused (see <see cref="FileRepo.SetBackupPolicyAsync"/>), or the call is made from inside one
    /// of a run's own callbacks. Nothing was changed.</exception>
    /// <exception cref="NotSupportedException">As in <see cref="EnsureLockAsync"/>.</exception>
    /// <exception cref="TimeoutException">The repository lock or <see cref="PolicyLock"/> could not be had within the usual access wait. The policy was not
    /// changed.</exception>
    /// <exception cref="IOException">Something could not be written, or the instance lost its session while the call was under way, or the provider cancelled a
    /// request by itself.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. The policy was not changed.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public async Task<BackupPolicyChangeResult> SetBackupPolicyAsync(
        BackupPolicy policy, BackupPolicyChanges allowedChanges, CancellationToken cancellationToken)
    {
        // The call makes synchronous I/O, which is not made on the caller's thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        ThrowIfInsideRunCallback("The backup policy cannot be set");
        bool hasFinishedDetach = false;

        while (true)
        {
            await EnsureLockAsync(cancellationToken).ConfigureAwait(false);
            var current = _backupPolicy;

            if (_isDetaching)
            {
                hasFinishedDetach |= await TryDetachAsync(current, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (policy == current?.Policy)
            {
                // An attach can fail and be in force all the same (see GiveUpUnlessPolicyOnDiskIs), and is then equal when it is made again.
                IReadOnlyList<BackupChainLeftOpen> named = [.. TakeChainsOfFailedAttach(), .. TakeUnknownChains()];
                return named.Count is 0 ? BackupPolicyChangeResult.Unchanged : new(changed: false, attached: false, targetsAdded: [], targetsRemoved: [], named);
            }

            var added = GetAddedTargets(current?.Policy, policy);

            RefuseUnlessAllowed(current?.Policy, policy, allowedChanges);
            RefuseWithoutServices(current?.Policy, policy, added);

            var file = current is null ? new BackupPolicyFile(policy) : current with { Policy = policy };
            byte[] content = file.GetContent();

            await RefuseUnknownTargetsAsync(added, NotSetMessage, cancellationToken).ConfigureAwait(false);

            // The chains that the leftovers and the targets that are removed named, which get no more backups.
            var chains = new List<BackupChainLeftOpen>();

            using (var run = await EnterForPolicyAsync(cancellationToken).ConfigureAwait(false))
            {
                // The session ended before the entry was had, or the policy is another one than was compared. Nothing was changed: the call starts over.
                if (run is null || _backupPolicy != current || _isDetaching)
                    continue;

                if (current is null)
                    chains.AddRange(TakeChainsOfFailedAttach());

                try
                {
                    await ChangePolicyAsync(run, current, file, content, chains, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // The files that named them are gone, so nothing but this call knows of them.
                    if (current is null)
                        Volatile.Write(ref _chainsOfFailedAttach, chains);
                    else
                        KeepChains(chains);

                    throw;
                }
            }

            NoteRunDue(RepoRunDue.LeftByOperation);

            IReadOnlyList<BackupChainLeftOpen> leftOpen = chains;

            // An attach closes only a chain that it is told to close (decision 182): one that a repository without a policy still has a cursor of is named and
            // left as it is.
            if (current is not null)
                leftOpen = [.. TakeChainsOfFailedAttach(), .. await BackupTargets.CloseChainsAsync(chains, _lifetime.Token).ConfigureAwait(false)];

            // The chains of the policy before, which the detach that this call has finished gave up.
            if (hasFinishedDetach)
                leftOpen = [.. leftOpen, .. await CloseChainsOfDetachAsync().ConfigureAwait(false)];

            // Those that are not known, and that no call has named yet.
            leftOpen = [.. leftOpen, .. TakeUnknownChains()];

            return new BackupPolicyChangeResult(changed: true, attached: current is null, added, GetTargetsTakenAway(current?.Policy, policy), leftOpen);
        }
    }

    /// <summary>
    /// MUST BE CALLED WITH <see cref="PolicyLock"/> HELD IN WRITE MODE, but by a detach (see <see cref="IsDetaching"/>). Sets what the instance knows of the policy
    /// once it is on disk, and gives the targets of the policy their workers. The reference time source is asked if the policy goes by it. Internal for
    /// the tests, which set it without writing anything.
    /// </summary>
    /// <param name="file">The policy, or <see langword="null"/> for none.</param>
    /// <param name="targets">What a session start has read of the targets, or <see langword="null"/> for a change of the policy.</param>
    internal void SetLoadedPolicy(BackupPolicyFile? file, RepoBackupTargets.LoadedState? targets = null)
    {
        _backupPolicy = file;
        BackupTargets.SetPolicy(file?.Policy, targets);

        // Asks the reference time source, if the policy goes by it, so that the first seal usually finds an answer (the plan's 10.5). It waits for nothing.
        if (file is not null)
            AskForReferenceTime(file.Policy);
    }

    private IReadOnlyList<BackupChainLeftOpen> TakeChainsOfFailedAttach() => Interlocked.Exchange(ref _chainsOfFailedAttach, []);

    // Keeps chains that get no more backups and whose files are gone, or are about to go: for the next run to close, and those that are not known by their ID for the
    // next call to name, since nothing can close them. Keeping one twice changes nothing.
    private void KeepChains(IReadOnlyCollection<BackupChainLeftOpen> chains)
    {
        BackupTargets.CloseAtNextRun(chains);

        lock (_unknownChains)
            AddChains(_unknownChains, chains.Where(c => c.ChainId is null));
    }

    private IReadOnlyList<BackupChainLeftOpen> TakeUnknownChains()
    {
        lock (_unknownChains)
        {
            BackupChainLeftOpen[] chains = [.. _unknownChains];
            _unknownChains.Clear();

            return chains;
        }
    }

    // The run waits for the callback, and the call would wait for the run. Refused whatever the policy, so that it does not depend on it.
    private void ThrowIfInsideRunCallback(string what)
    {
        if (IsInsideRunCallback)
        {
            throw new InvalidOperationException(
                $"{what} from inside a callback of a housekeeping run, such as the callback of the removal rule or the resolver: the run waits for the callback, " +
                "and the call would wait for the run.");
        }
    }

    // The IDs of the targets that the policy names and the one before it does not, or names with other content, in the order of the policy, which is by ID.
    private static List<string> GetAddedTargets(BackupPolicy? current, BackupPolicy policy)
    {
        return [.. policy.Targets.Where(t => current is null || !current.Targets.Contains(t)).Select(t => t.Id)];
    }

    // The IDs of the targets that the policy before names and this one does not, or names with other content.
    private static List<string> GetTargetsTakenAway(BackupPolicy? current, BackupPolicy policy)
    {
        return [.. (current?.Targets ?? []).Where(t => !policy.Targets.Contains(t)).Select(t => t.Id)];
    }

    // The changes that cannot be undone, each of which the caller has to allow. All that are not allowed are named in one message.
    private static void RefuseUnlessAllowed(BackupPolicy? current, BackupPolicy policy, BackupPolicyChanges allowedChanges)
    {
        if (current is null)
            return;

        var problems = new StringBuilder();

        foreach (var target in current.Targets)
        {
            var kept = policy.Targets.FirstOrDefault(t => t.Id == target.Id);

            if (kept?.Content == target.Content || allowedChanges.HasFlag(BackupPolicyChanges.RemoveTargets))
                continue;

            string change = kept is null
                ? $"The target '{target.Id}' would be removed"
                : $"The content of the target '{target.Id}' would change from {target.Content} to {kept.Content}, which removes the target and adds it again";

            problems.Append($" {change}: allow it with {nameof(BackupPolicyChanges)}.{nameof(BackupPolicyChanges.RemoveTargets)}.");
        }

        if (policy.Retention < current.Retention && !allowedChanges.HasFlag(BackupPolicyChanges.ShortenRetention))
        {
            problems.Append(
                $" The retention would be shortened from {current.Retention} to {policy.Retention}: allow it with " +
                $"{nameof(BackupPolicyChanges)}.{nameof(BackupPolicyChanges.ShortenRetention)}.");
        }

        if (problems.Length > 0)
            throw new InvalidOperationException($"The backup policy was not changed, because the change cannot be undone and was not allowed.{problems}");
    }

    // What the change asks of the instance that the policy before did not. A repository that already has a policy that the instance cannot serve opens
    // normally, so a change that asks for nothing new, such as a longer retention, is made by such an instance as well.
    private void RefuseWithoutServices(BackupPolicy? current, BackupPolicy policy, List<string> added)
    {
        var services = _options.BackupServices;

        if (added.Count > 0 && services is null)
        {
            throw new InvalidOperationException(
                $"The backup policy was not {(current is null ? "attached" : "changed")}: the instance has no backup services, which provide its targets. " +
                SetServicesMessage);
        }

        if (policy.TimeValidation is BackupTimeValidation.ReferenceSource && current?.TimeValidation is not BackupTimeValidation.ReferenceSource &&
            services?.TimeSource is null)
        {
            throw new InvalidOperationException(
                $"The backup policy was not {(current is null ? "attached" : "changed")}: it validates times against a reference time source " +
                $"({nameof(BackupTimeValidation)}.{nameof(BackupTimeValidation.ReferenceSource)}), and the backup services of the instance have none. " +
                SetServicesMessage);
        }
    }

    // Asks the provider for each target that is added, or gets a new chain. It is the application's code, so it is called with nothing held, and on a thread of its own: a dispose
    // of the instance and the caller's token cancel the request, and the call goes on without it at once, whether or not the provider observes that. What it
    // throws comes out as it is, but for a cancellation that neither the caller nor a dispose asked for, such as the timeout of an HTTP client: as it is, it
    // would say that the caller's token was cancelled.
    private async ValueTask RefuseUnknownTargetsAsync(List<string> added, string notDone, CancellationToken cancellationToken)
    {
        if (added.Count is 0)
            return;

        var provider = _options.BackupServices!.TargetProvider;
        var repositoryId = RepositoryId;
        var unknown = new List<string>();

        using var cancellation = new HostCancellation(cancellationToken, _lifetime.Token);

        try
        {
            foreach (string targetId in added)
            {
                cancellation.Token.ThrowIfCancellationRequested();

                var request = new BackupTargetRequest(targetId, repositoryId);
                var answer = Task.Run(() => provider.GetTargetAsync(request, cancellation.Token).AsTask(), CancellationToken.None);

                // Once the call has stopped waiting, nobody is there to see what the request fails with.
                answer.ObserveFailure();

                if (await answer.WaitAsync(cancellation.Token).ConfigureAwait(false) is null)
                    unknown.Add(targetId);
            }
        }
        catch (OperationCanceledException) when (_isDisposed && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(DisposedObjectName);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException(
                $"{notDone}: the backup target provider of the instance cancelled a request for a target by itself, as it does when a request of its own times " +
                "out.",
                ex);
        }

        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"{notDone}: the backup target provider of the instance knows no target with the ID '{string.Join("' or '", unknown)}'.");
        }
    }

    // Holds runs off with an entry of a run, as TryReadFileFlagsAsync does. Returns null if the instance does not hold the lock: the caller makes sure of
    // it and starts over.
    private async ValueTask<RepoRun?> EnterForPolicyAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = TryEnterRun(out var run);

            if (run is not null)
                return run;

            if (entry is RepoRunEntry.Disposed)
                throw new ObjectDisposedException(DisposedObjectName);

            if (entry is RepoRunEntry.NotOwner)
                return null;

            await WaitForRunAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // MUST BE CALLED INSIDE THE ENTRY OF A RUN. Makes the change (see SetBackupPolicyAsync for the order and for what an interruption leaves).
    //
    // ACTS BY PATH: every change follows an ownership check that was made for it. A stale instance that wrote backup/policy or the info file would change the
    // repository of its owner for good, so the two writes never go by an earlier confirmation.
    //
    // Adds the chain that a leftover named to the list as soon as the leftover is gone, so that the caller has it if the change fails after that; and those of the
    // targets that the change takes away once they are removed.
    private async Task ChangePolicyAsync(
        RepoRun run, BackupPolicyFile? current, BackupPolicyFile file, byte[] content, List<BackupChainLeftOpen> chains,
        CancellationToken cancellationToken)
    {
        var entryToken = run.CancellationToken;
        bool isWriting = false;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entryToken);

            StepHook?.Invoke(RepoOwnerStep.PolicyChangeEntered);
            ConfirmOwnershipForPolicy();

            // Every leftover has to go before a target can start a chain: a cursor that stayed would let an old chain go on although change sets in between
            // are gone. So one that cannot be deleted fails the call.
            await RemoveTargetLeftoversAsync(current?.Policy.Targets ?? [], chains, isRequired: true, PolicyLockWait, ConfirmOwnership, linked.Token)
                .ConfigureAwait(false);

            CreateBackupDirectories();

            StepHook?.Invoke(RepoOwnerStep.PolicyDirectoriesReady);
            cancellationToken.ThrowIfCancellationRequested();

            // Before the policy lock: what is inside the gate is waited for, and no commit is to wait for that. A target that is named with other content is
            // taken away and added again. If the change fails, the work goes on where it was cancelled.
            var takenAway = GetTargetsTakenAway(current?.Policy, file.Policy);
            using var closing = await BackupTargets.CloseForAsync(takenAway, linked.Token).ConfigureAwait(false);

            // Their files do not change any more. They are read before the write, so that the call can name the chains whatever becomes of the files after it.
            var chainsTakenAway = takenAway.Count is 0 ? [] : await ReadChainsOfTargetFilesAsync(takenAway.Contains, linked.Token).ConfigureAwait(false);

            using (var policyHold = await PolicyLock.TryEnterWriteGuardAsync(PolicyLockWait, linked.Token).ConfigureAwait(false))
            {
                if (!policyHold.IsEntered)
                {
                    throw new TimeoutException(
                        "The backup policy was not set: commits that remove their deleted files kept it from being changed for longer than the access wait.");
                }

                isWriting = true;
                var retry = RetryTimer.Start(PolicyLockWait, PolicyWriteRetryDelay);

                try
                {
                    await WriteForPolicyAsync(
                        () => BackupKeyFile.WriteTemporary(Layout.Backup.PolicyFile, content),
                        movedHook => BackupKeyFile.MoveIntoPlace(Layout.Backup.PolicyFile, movedHook),
                        (RepoOwnerStep.PolicyFileWriting, RepoOwnerStep.PolicyFileReady, RepoOwnerStep.PolicyFileMoved),
                        retry,
                        entryToken).ConfigureAwait(false);

                    StepHook?.Invoke(RepoOwnerStep.PolicyFileWritten);

                    if (current is null)
                    {
                        // Read here and not taken from the take, so that every key of the file is kept as it is now.
                        await WriteInfoFileForPolicyAsync(Layout.ReadInfoFile().WithBackupPolicyAttached(true), retry, entryToken).ConfigureAwait(false);
                        StepHook?.Invoke(RepoOwnerStep.PolicyInfoFileWritten);
                    }
                }
                catch
                {
                    GiveUpUnlessPolicyOnDiskIs(current);
                    throw;
                }

                SetLoadedPolicy(file);
            }

            if (takenAway.Count is 0)
                return;

            // The targets are removed. What names their chains now is this list, and their files for a session start that follows an interruption.
            AddChains(chains, chainsTakenAway);
            StepHook?.Invoke(RepoOwnerStep.TargetsRemoved);

            // The change is made, so nothing here fails the call: a session that has ended leaves the files to the next. Those of a target that is named with other
            // content go as well, whatever they say: the new one has written none yet.
            var kept = file.Policy.Targets.Where(t => !takenAway.Contains(t.Id)).ToList();
            await RemoveTargetLeftoversAsync(kept, chains, isRequired: false, PolicyLockWait, ConfirmOwnership, entryToken).ConfigureAwait(false);

            StepHook?.Invoke(RepoOwnerStep.TargetFilesRemoved);
        }
        catch (OperationCanceledException) when (entryToken.IsCancellationRequested && (isWriting || !cancellationToken.IsCancellationRequested))
        {
            // Once the lock is held only the entry's token is observed, and a write may have reached the disk: the caller is then not told that its token
            // was cancelled, which says that the policy was not changed.
            throw _isDisposed ? new ObjectDisposedException(DisposedObjectName) : CreatePolicySessionEndedException();
        }
    }

    // Makes one of the two writes, and makes it again for as long as the timer allows. Each try makes two ownership checks of its own: one before the temporary
    // file is written, whose path is the same for every instance, and one once it is flushed, right before it is moved into place. The flush can be slow on
    // a volume that is failing, and another instance can take the lock meanwhile.
    //
    // What no check closes is the instant between the second one and the move. A volume that drops and returns in it, with another instance that takes the
    // lock and reads the policy before the move is made, leaves a policy on disk that the new owner does not go by until its next session start.
    private async ValueTask WriteForPolicyAsync(
        Action writeTemporary, Action<Action> moveIntoPlace, (RepoOwnerStep Writing, RepoOwnerStep Ready, RepoOwnerStep Moved) steps, RetryTimer retry,
        CancellationToken entryToken)
    {
        while (true)
        {
            entryToken.ThrowIfCancellationRequested();
            ConfirmOwnershipForPolicy();

            try
            {
                StepHook?.Invoke(steps.Writing);
                writeTemporary();
                StepHook?.Invoke(steps.Ready);

                if (ConfirmOwnership())
                {
                    moveIntoPlace(() => StepHook?.Invoke(steps.Moved));
                    return;
                }

                // The check has given the hold up, which the checks at the top of the loop find. The temporary file is left: its path is the new owner's.
            }
            catch (IOException)
            {
                if (!await retry.TryWaitAsync(entryToken).ConfigureAwait(false))
                    throw;
            }
        }
    }

    private ValueTask WriteInfoFileForPolicyAsync(InfoFile info, RetryTimer retry, CancellationToken entryToken)
    {
        return WriteForPolicyAsync(
            () => info.WriteTemporary(Layout.BaseDirectory),
            movedHook => InfoFile.MoveIntoPlace(Layout.BaseDirectory, movedHook),
            (RepoOwnerStep.PolicyInfoFileWriting, RepoOwnerStep.PolicyInfoFileReady, RepoOwnerStep.PolicyInfoFileMoved),
            retry,
            entryToken);
    }

    private void ConfirmOwnershipForPolicy()
    {
        if (!ConfirmOwnership())
            throw _isDisposed ? new ObjectDisposedException(DisposedObjectName) : CreatePolicySessionEndedException();
    }

    private static IOException CreatePolicySessionEndedException()
    {
        return new IOException(
            "The instance's session ended while the backup policy was being changed. The repository is as it was before the call, or the change is made; and a " +
            "removal of the policy that has begun is finished by the next housekeeping run. The call can be made again.");
    }

    // After a write that failed: a flush can fail once the rename has been made, so what is on disk decides. If it is not what the instance knows, or
    // cannot be read, the hold is given up, and the take that follows loads it.
    private void GiveUpUnlessPolicyOnDiskIs(BackupPolicyFile? current)
    {
        // A session that has ended is loaded again by the next take in any case.
        if (_hold is not { IsSessionEnded: false } hold)
            return;

        try
        {
            if (LoadPolicy(Layout.ReadInfoFile()) == current)
                return;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
        }

        GiveUp(hold);
    }

    /// <summary>
    /// Reads the policy that the info file says is attached, and returns <see langword="null"/> if it says that none is, or that a detach is under way. A
    /// <c>backup/policy</c> that is there without the flag is not looked at: an attach that was interrupted leaves one. Neither is that of a detach, which can have
    /// removed it already.
    /// </summary>
    /// <exception cref="InvalidDataException">A policy is attached, and the file is missing or malformed. Trying again does not mend that.</exception>
    /// <exception cref="NotSupportedException">A policy is attached, and its file is one that only a newer version of FulcrumFS reads.</exception>
    /// <exception cref="IOException">The file could not be read, or the volume has gone away.</exception>
    private BackupPolicyFile? LoadPolicy(InfoFile info)
    {
        if (!info.IsBackupPolicyAttached || info.IsDetaching)
            return null;

        BackupFileReadResult<BackupPolicyFile> result;

        try
        {
            StepHook?.Invoke(RepoOwnerStep.PolicyFileReading);
            result = BackupPolicyFile.Parse(BackupKeyFile.Read(Layout.Backup.PolicyFile));
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException && Layout.IsRepository)
        {
            // The info file is still there, so it is the file that is missing. Without it the volume has gone away since the info file was read, and what
            // the read threw comes out: the take is made again for it.
            throw new InvalidDataException(
                $"The FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' has a backup policy, and its file " +
                $"'{Layout.Backup.PolicyFile.PathDisplay}' is missing.",
                ex);
        }

        if (result.File is { } file)
            return file;

        string message =
            $"The backup policy of the FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' cannot be read from " +
            $"'{Layout.Backup.PolicyFile.PathDisplay}': {result.Problem}";

        throw result.Status is BackupFileReadStatus.NotSupported ? new NotSupportedException(message) : new InvalidDataException(message);
    }

    // Step 7 of a session start (the plan's 5.5): loads the policy again from disk, and removes the leftovers of targets that were removed from it.
    //
    // It is made right after the session ID is written and before the journal's part, because it can fail: the journal's part ends the transactions in memory
    // and consumes its input, so what it found would be lost to a start that failed after it. Nothing of this step needs the journal. The session before
    // has ended by the time a take gets here, so a commit that is removing stops before its next group, and one that waits for the policy lock finds no
    // session and removes nothing.
    //
    // The take has read the policy once before it wrote its session ID, to refuse a repository whose policy it cannot read before it changes anything. That is
    // not the reading that counts: an instance that had lost the lock without knowing it could still write between its last ownership check and the write
    // of this session's ID. From that write on its checks fail, and it makes one right before it moves a file into place, so the policy is read again here.
    // What remains is a move that such an instance makes in the instant after a check that still passed: one that lands after this reading is not seen
    // until the next session start (see WriteForPolicyAsync).
    //
    // It is set under the exclusive hold of the policy lock, so that no commit that removes reads whether a policy is attached across the change. The
    // commits that hold the lock stop at their next group, since their session has ended, so the wait is short. A hold that is not had within the usual access
    // wait fails the take as a volume that is away does: the instance has no session, and the next operation makes the take again. Without a policy before
    // or after there is no change to keep a commit from, and nothing is held.
    //
    // The number of the last change set is forgotten with the session as well, by the run that has it: the first seal of a session reads it from the repository
    // (see RepoHousekeeping.GetLastSealed).
    //
    // A detach that was interrupted is only noted. The next run finishes it, or the next call about the policy: it takes a cut of the journal, which no session
    // has yet. Until then the files of the targets stay, since they are what names the chains.
    private async ValueTask ReloadPolicyAsync(Hold hold, CancellationToken cancellationToken)
    {
        var info = Layout.ReadInfoFile();
        var loaded = LoadPolicy(info);

        if (loaded is null && !info.IsDetaching && !HasBackupPolicy)
            return;

        // How far each target is, for its worker. No pass of the session before writes any of these files now: the take has waited for the gate.
        var targets = loaded is null ? null : RepoBackupTargets.Load(Layout.Backup, loaded.Policy);

        // Before anything of it replaces what the instance knows: on a volume that has gone away in between, files that are there look missing, and a target
        // would look as if it had no chain, which makes the workers forget that it was stopped.
        ConfirmOwnershipForStart(hold);

        using (var policyHold = await PolicyLock.TryEnterWriteGuardAsync(PolicyLockWait, cancellationToken).ConfigureAwait(false))
        {
            if (!policyHold.IsEntered)
            {
                throw new IOException(
                    "The session could not be started: a commit that removes its deleted files kept the backup policy from being loaded for longer than the " +
                    "access wait.");
            }

            (_isDetaching, _isDetachFiled) = (info.IsDetaching, false);
            SetLoadedPolicy(loaded, targets);
        }

        if (loaded is null)
            return;

        // What cannot be deleted now is found again by the next session start, and by the call that adds a target. A session start calls no target, so the
        // chains that the leftovers name are left to step 8 of the next run. They are kept if the take fails after this, since the files are gone.
        var chains = new List<BackupChainLeftOpen>();

        try
        {
            await RemoveTargetLeftoversAsync(loaded.Policy.Targets, chains, isRequired: false, TimeSpan.Zero, () => ConfirmOwnership(hold), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            KeepChains(chains);
        }
    }

    // Against the hold of the take, which is not the instance's yet.
    private void ConfirmOwnershipForStart(Hold hold)
    {
        if (!ConfirmOwnership(hold))
            throw new IOException("The repository lock was lost while the session was being started.");
    }

    // Removes the cursors and base files of all targets but those given, which are the ones of a policy, and the temporary files beside them. A name that is not one
    // of a target is left alone.
    //
    // A cursor or a base file of a target that the policy names is a leftover too if it records another content kind than the policy gives the target. The
    // kind was changed, which removes the target and adds it again under the same ID, and that was interrupted before the files of the old one were gone.
    // One that cannot be parsed records none, so it stays for whoever works on the target to report.
    //
    // Adds the chains that the files that were removed name to the list, each once and as soon as its file is gone, so that the caller has them if the removal
    // fails at a later file: they get no more backups. A file that cannot be read stands for a chain that is not known, which stays open. One of another content kind that cannot
    // be deleted at a session start is read again by the pass that replaces it (see RepoBackupTargets.NoteChainsOfOtherContent).
    //
    // At a change of the policy the passes of the targets go on, and one can replace or delete a file of its target while it is read here. A file that is gone by
    // then, or whose name is not there while it is replaced, is no leftover: a pass writes only what its target has now. An open or a deletion that is denied is
    // tried again for the time given. At a session start there is no pass, and nothing is waited for.
    //
    // It is required before a change, since a target that is added must not find a leftover of its ID. Where it is not, a file that cannot be deleted is left for the
    // next call or session start, and a session that ends stops it.
    private async ValueTask RemoveTargetLeftoversAsync(
        IReadOnlyCollection<BackupPolicyTarget> targets, List<BackupChainLeftOpen> chains, bool isRequired, TimeSpan wait, Func<bool> confirmOwnership,
        CancellationToken cancellationToken)
    {
        var directory = Layout.Backup.TargetsDirectory;
        var retry = RetryTimer.Start(wait, PolicyWriteRetryDelay);

        try
        {
            if (!directory.Exists)
                return;

            foreach (var file in directory.GetChildFiles().ToList())
            {
                var name = BackupDirectory.TrimTemporaryExtension(file.Name);

                if (!BackupDirectory.TryParseTargetFileName(name, out string? targetId, out bool isBase))
                    continue;

                var target = targets.FirstOrDefault(t => t.Id == targetId);

                // Nothing reads a temporary file, and the next write of the file beside it replaces it.
                bool isTemporary = name.Length != file.Name.Length;

                if (target is not null && isTemporary)
                    continue;

                (Guid ChainId, BackupTargetContent Content)? recorded = null;
                Exception? problem = null;

                try
                {
                    recorded = await ReadRecordedChainAsync(file, isBase, retry, cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
                catch (IOException ex) when (target is null)
                {
                    problem = ex;
                }

                if (target is not null && (recorded is not { } known || known.Content == target.Content))
                    continue;

                bool isDeleted = true;

                while (true)
                {
                    // ACTS BY PATH: each try after a check of its own, since a try before it can have been waited after.
                    if (!confirmOwnership())
                    {
                        if (isRequired)
                            throw _isDisposed ? new ObjectDisposedException(DisposedObjectName) : CreatePolicySessionEndedException();

                        return;
                    }

                    try
                    {
                        file.Delete();
                        break;
                    }
                    catch (IOException)
                    {
                        if (await retry.TryWaitAsync(cancellationToken).ConfigureAwait(false))
                            continue;

                        if (isRequired)
                            throw;

                        // Named by the session start that finds the file again.
                        isDeleted = false;
                        break;
                    }
                }

                // A temporary file need not have been written to its end, so one that cannot be read says nothing.
                if (isDeleted && (recorded is not null || !isTemporary))
                    AddChains(chains, [CreateGivenUp(targetId, file, recorded?.ChainId, problem)]);
            }

            // Not flushed (see DurableIO): what a call writes after this is flushed, and a power loss that undoes a deletion undoes that as well. Where nothing is
            // written after it, the file is a leftover again, which the next session start removes.
        }
        catch (Exception ex) when (!isRequired && ex is IOException or OperationCanceledException)
        {
        }
    }

    // The chains that the cursors and the base files of targets name, each once. Nothing may be changing the files. One that cannot be read, or holds damage, stands for
    // a chain that is not known: it stays open, which the caller says, and which must not keep a target from being given up.
    private async ValueTask<List<BackupChainLeftOpen>> ReadChainsOfTargetFilesAsync(Func<string, bool> isWanted, CancellationToken cancellationToken)
    {
        var directory = Layout.Backup.TargetsDirectory;
        var retry = RetryTimer.Start(PolicyLockWait, PolicyWriteRetryDelay);
        var chains = new List<BackupChainLeftOpen>();

        if (!directory.Exists)
            return chains;

        foreach (var file in directory.GetChildFiles().ToList())
        {
            if (!BackupDirectory.TryParseTargetFileName(file.Name, out string? targetId, out bool isBase) || !isWanted(targetId))
                continue;

            Guid? chainId = null;
            Exception? problem = null;

            try
            {
                chainId = (await ReadRecordedChainAsync(file, isBase, retry, cancellationToken).ConfigureAwait(false))?.ChainId;
            }
            catch (IOException ex)
            {
                problem = ex;
            }

            AddChains(chains, [CreateGivenUp(targetId, file, chainId, problem)]);
        }

        return chains;
    }

    // The chain that a file of a target names, which gets no more backups. Without its ID nothing can close it, and the calls name it with what is wrong.
    private static BackupChainLeftOpen CreateGivenUp(string targetId, IAbsoluteFilePath file, Guid? chainId, Exception? problem)
    {
        if (chainId is not null)
            return new(targetId, chainId);

        return new(targetId, null, new InvalidDataException(
            $"The file '{file.PathDisplay}', which named a chain of backups on the backup target '{targetId}', " +
            $"{(problem is null ? "was damaged" : "could not be read")}. The chain is not known, so it was not closed, and it can still be open.",
            problem));
    }

    private static void AddChains(List<BackupChainLeftOpen> chains, IEnumerable<BackupChainLeftOpen> added)
    {
        foreach (var chain in added)
        {
            if (!chains.Exists(c => c.TargetId == chain.TargetId && c.ChainId == chain.ChainId))
                chains.Add(chain);
        }
    }

    // What a cursor or a base file records of its chain, or null if the file cannot be parsed. An open that is denied is tried again for as long as the timer allows.
    private async ValueTask<(Guid ChainId, BackupTargetContent Content)?> ReadRecordedChainAsync(
        IAbsoluteFilePath file, bool isBase, RetryTimer retry, CancellationToken cancellationToken)
    {
        byte[] bytes;

        while (true)
        {
            try
            {
                StepHook?.Invoke(RepoOwnerStep.TargetFileReading);
                bytes = BackupKeyFile.Read(file);
                break;
            }
            catch (IOException ex) when (ex is UnauthorizedIOAccessException or FileDeletePendingException)
            {
                if (!await retry.TryWaitAsync(cancellationToken).ConfigureAwait(false))
                    throw;
            }
        }

        if (isBase)
            return BackupBaseFile.Parse(bytes).File is { } begun ? (begun.ChainId, begun.Content) : null;

        return BackupCursorFile.Parse(bytes).File is { } cursor ? (cursor.ChainId, cursor.Content) : null;
    }

    // Creates the directories of the backup if they are not there, and flushes them. backup/seq is not made here: a repository that has never sealed a change
    // set has none, and one that has keeps its own (the plan's 9.2).
    private void CreateBackupDirectories()
    {
        var backup = Layout.Backup;

        backup.ChangesDirectory.Create();
        backup.TargetsDirectory.Create();

        DurableIO.FlushDirectory(backup.ChangesDirectory);
        DurableIO.FlushDirectory(backup.TargetsDirectory);
        DurableIO.FlushDirectory(backup.Directory);
        DurableIO.FlushDirectory(Layout.BaseDirectory);
    }
}
