namespace FulcrumFS;

/// <content>
/// The status of the targets, and the waits for them (the plan's 7.8).
/// </content>
internal sealed partial class RepoBackupTargets
{
    /// <summary>
    /// Gets the status of every target of the policy, in the order of their IDs, for the result of a run; empty without a policy.
    /// </summary>
    public IReadOnlyList<BackupTargetStatus> GetStatuses()
    {
        lock (_sync)
            return _workers.ConvertAll(GetStatusLocked);
    }

    /// <summary>
    /// Waits until the targets have the change sets through a run, or cannot (see <see cref="FileRepo.WaitForTargetsAsync"/> for what that means).
    /// </summary>
    /// <param name="throughRun">The run, or <see langword="null"/> for the newest one that has sealed a change set and completed its steps. While no run has
    /// completed in this session it is the newest that is known.</param>
    /// <param name="targetId">The normalized ID of the one target to wait for, or <see langword="null"/> for every target that the policy names, which is looked
    /// at again each time something has changed.</param>
    /// <param name="cancellationToken">A token that ends the wait. It never cancels a pass.</param>
    /// <returns>The status of each target that was waited for, or <see langword="null"/> if there was no session when the call was made: the caller makes sure of
    /// the lock and calls again.</returns>
    /// <remarks>
    /// <para>
    /// <b>A wait never waits for a run,</b> only for passes. For each target that is behind it goes by one pass that reaches the run: the one that is under way,
    /// or one that it starts, and however that pass ends is the answer. A pass that does not reach the run is waited for and does not count, and neither does one
    /// that was cancelled. A target for which no pass can reach the run is not waited for: no run that high has completed its steps in this session, the target
    /// has no chain yet, or there is nothing that provides it. Nor is one whose cancelled pass has not returned within the access wait, or the look of a reclaim
    /// at its chain: no pass can start before that call to the target does, and it may hang for ever.</para>
    /// <para>
    /// <b>A pass can wait for a run,</b> which one that makes a base does. So the call must not be made from inside a callback of a run (see
    /// <see cref="RepoOwner.WaitForTargetsAsync"/>).</para>
    /// <para>
    /// Several waits share the passes: each finds the one that another has started.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The policy does not name the target, or no longer does.</exception>
    /// <exception cref="IOException">The session ended while the call waited.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<IReadOnlyList<BackupTargetStatus>?> TryWaitAsync(long? throughRun, string? targetId, CancellationToken cancellationToken)
    {
        Session? session = null;
        long through = 0;
        var passes = new Dictionary<Worker, BackupTargetPass>();

        while (true)
        {
            Task changed;
            var longest = Timeout.InfiniteTimeSpan;

            lock (_sync)
            {
                if (_isDisposed)
                    throw new ObjectDisposedException(RepoOwner.DisposedObjectName);

                if (session is null)
                {
                    if (_session is null)
                        return null;

                    session = _session;
                    through = throughRun ?? _completed?.Run ?? _newestSealed;
                }
                else if (_session != session)
                {
                    throw new IOException(
                        "The instance's session ended while the call waited for the backup targets. The work on them goes on after a later housekeeping run.");
                }

                var workers = targetId is null ? _workers : _workers.FindAll(w => w.Target.Id == targetId);

                if (targetId is not null && workers.Count is 0)
                    throw new InvalidOperationException($"The backup policy of the repository names no target with the ID '{targetId}'.");

                bool hasToWait = false;

                // Every target is looked at, so that all the passes that are needed are started at once.
                foreach (var worker in workers)
                    hasToWait |= HasToWaitLocked(worker, through, passes, ref longest);

                if (!hasToWait)
                    return workers.ConvertAll(GetStatusLocked);

                changed = GetChangedLocked();
            }

            try
            {
                await changed.WaitAsync(longest, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A call has not returned in time: looked at again.
            }
        }
    }

    // Whether a wait goes on for a target. Starts the pass that it needs, if there is none and one can start. The longest time after which to look again is
    // shortened to what is left for a call to return.
    private bool HasToWaitLocked(Worker worker, long through, Dictionary<Worker, BackupTargetPass> passes, ref TimeSpan longest)
    {
        if (worker.IsUpTo(through))
            return false;

        // The pass that this wait goes by has ended, and the target still lacks the run.
        if (passes.TryGetValue(worker, out var seen) && seen.HasAnswered)
            return false;

        var pass = worker.Slot.Pass is { IsRevoked: false } running ? running : null;

        if (pass is null || pass.Through.Run < through)
        {
            // Nothing can bring the target to the run, neither now nor once what is under way has returned.
            if (!CanWorkLocked || _completed is not { } completed || completed.Run < through || (pass is null && worker.Position.HasNoChain))
                return false;

            if (!CanStartLocked(worker))
            {
                // The call that has to return first: that of a pass which was cancelled, or the look of a reclaim at the chain.
                long? since = worker.Slot.Pass is { IsRevoked: true } cancelled ? cancelled.RevokedTimestamp : worker.Slot.Check?.BeganTimestamp;

                if (since is { } timestamp)
                {
                    var left = AccessWait - _time.GetElapsedTime(timestamp);

                    if (left <= TimeSpan.Zero)
                        return false;

                    if (longest == Timeout.InfiniteTimeSpan || left < longest)
                        longest = left;
                }

                return true;
            }

            StartLocked(worker, startsBase: false);
            pass = worker.Slot.Pass!;
        }

        passes[worker] = pass;
        return true;
    }

    private BackupTargetStatus GetStatusLocked(Worker worker)
    {
        return new BackupTargetStatus(worker.Target.Id, GetStateLocked(worker))
        {
            AppliedThroughRun = worker.Position.Cursor?.AsOf.Run,
            LastAppliedAt = worker.LastAppliedAt,
            ChainBytes = worker.Report?.ChainBytes,
            FilesLeftOut = worker.Report?.FilesLeftOut ?? 0,
            LastTrimmedAt = worker.Report?.LastTrimmedAt,
            TrimmedThroughRun = worker.Report?.TrimmedThroughRun,
            TrimSkipped = worker.Report?.TrimSkipped ?? false,
            Failure = GetFailureLocked(worker),
            ChainsToClose = [.. _chainsToClose.Where(c => c.Chain.TargetId == worker.Target.Id).Select(c => c.Chain)],
            OtherOpenChains = [.. worker.OtherOpenChains.Where(c => !_chainsToClose.Exists(k => k.Chain.ChainId == c.ChainId))],
        };
    }

    // What the last work failed with, unless a run has found since that nothing can be started for the target, because a call that was cancelled, or
    // the look of a reclaim at the chain, has not returned. A stop is said before that: it holds the gate, whatever becomes of the call.
    private Exception? GetFailureLocked(Worker worker)
    {
        if (worker.IsStopped || worker.IsHeld || _completed is null)
            return worker.Failure;

        if (IsCheckOverdue(worker.Slot))
            return CreateNotReturned(worker, worker.Failure);

        bool isBlocked = worker.Slot.Pass is { IsRevoked: true } ||
            (worker.Position.HasNoChain && worker.Slot.Question is { IsOver: true });

        if (!isBlocked)
            return worker.Failure;

        return new IOException(
            "Nothing can be started for the backup target: work on it was cancelled, and a call to the target or to its provider has not returned since. The " +
            "work goes on once it has returned.",
            worker.Failure);
    }

    private BackupTargetState GetStateLocked(Worker worker)
    {
        // A pass that waits for a reclaim to look at the chain has been asked for and starts by itself, unless that look does not come to an end.
        bool isWaiting = worker is { IsPassPending: true, Slot.Pass: null } && (worker.Slot.Check is not null || IsCheckWantedLocked(worker)) &&
            !IsCheckOverdue(worker.Slot);

        if (isWaiting || worker.Slot.Pass is { IsRevoked: false })
            return worker.Position.Cursor is null && worker.Position.Problem is null ? BackupTargetState.BaseRunning : BackupTargetState.ApplyRunning;

        switch (worker.LastEnd)
        {
            case PassEnd.Stopped:
                return BackupTargetState.Stopped;
            case PassEnd.Failed:
                return BackupTargetState.Failed;
            case PassEnd.NotProvided:
                return BackupTargetState.NotProvided;
        }

        if (worker.IsUpTo(_newestSealed))
            return BackupTargetState.UpToDate;

        return _owner.BackupServices is null ? BackupTargetState.NotProvided : BackupTargetState.Behind;
    }
}
