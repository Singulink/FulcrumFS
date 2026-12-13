namespace FulcrumFS;

/// <content>
/// Confirming ownership, the health check, giving the lock up, and what the journal asks of its host.
/// </content>
internal sealed partial class RepoOwner
{
    /// <summary>
    /// Gets a value indicating whether a backup policy is attached to the repository, as the last session start read it from the info file. A
    /// run reads it, and so does a commit under <see cref="DeletedFileRemoval.AtCommit"/>, which removes its own deletions only while none is attached
    /// and reads this only while it holds <see cref="PolicyLock"/> in read mode. The rest of a commit is the same with or without a policy.
    /// </summary>
    public bool HasBackupPolicy => _hasBackupPolicy;

    /// <summary>
    /// Confirms that the instance still owns the repository: that its handle on the lock file still works, and that the session ID that the path of
    /// the session file leads to is the one it wrote when it took the lock.
    /// </summary>
    /// <returns><see langword="true"/> if the instance is the owner; <see langword="false"/> if it does not hold the lock, or if the check failed, in
    /// which case the run in progress has been cancelled and the lock given up.</returns>
    /// <remarks>
    /// <para>
    /// The check takes nothing back: it never takes the lock and never starts a session. The next operation of the application does, by
    /// <see cref="EnsureLockAsync"/>, and that take starts a new session. A health check and the checks that a run makes inside its long steps
    /// come here.</para>
    /// <para>
    /// <b>A check belongs to a hold.</b> This one is made against the hold the instance has now. The check of a confirmed flush is made against the
    /// hold that the journal's session was started under (<see cref="IJournalLockHold.ConfirmOwnership"/>), which compares against that hold's
    /// session ID and probes that hold's handle, so it is never answered by a take that the instance made since. A check that fails, whichever
    /// hold it is made against, ends the session that was started under that hold and gives that hold up.</para>
    /// <para>
    /// <b>The probe</b> is an in-place write through the lock handle, which fails once the volume has gone. Another instance can take the lock only
    /// after this handle has died, because the lock is exclusive.</para>
    /// <para>
    /// <b>The session ID is read by its path,</b> through a handle that is opened for the read. The handle that the instance keeps on the session file
    /// goes on reading the instance's own ID when the repository directory has been swapped under it, since a handle stays on the file it was opened
    /// on, and the lock handle goes on working too. Only the path leads to the file that is there now. This is what catches a swapped directory; a
    /// volume that came back with other content is caught by the probe, and then by the take that follows.</para>
    /// <para>
    /// <b>A session file that cannot be read by its path counts as lost,</b> like one that holds another ID, because the check cannot tell the two
    /// apart. While the instance keeps its own handle on its session file, with write access and sharing only reads, nothing else can open that
    /// file in a way that keeps it from being opened and read: on Windows any other handle on it has to share reading and writing, and on Unix
    /// nothing can hold an exclusive lock on it beside the shared one of the instance. So a file at the path that cannot be opened is another file.
    /// One thing can still keep the instance's own file from being read: on Windows a handle that shares everything can lock a range of the file,
    /// and no other handle then reads those bytes until it lets go. Unix has nothing like it on the file systems this library supports, where
    /// locks on a range are advisory and stop no read.</para>
    /// <para>
    /// Giving the lock up for a file that was the instance's own after all costs the session: the take that follows starts a new one, as every
    /// take does, and reads nothing of the file.</para>
    /// <para>
    /// The check allocates only the handle of the read by path. It is never made while a file's lock is held. It is synchronous I/O: on a volume that
    /// has stopped answering it returns when the volume answers or fails.</para>
    /// </remarks>
    public bool ConfirmOwnership() => _hold is { } hold && ConfirmOwnership(hold);

    /// <summary>
    /// Confirms that the instance still owns the repository unless the last check that confirmed it began less than the specified time ago, which is
    /// what a run does before each group it removes and each file it moves or deletes.
    /// </summary>
    /// <param name="maxAge">How old the last confirmation may be for it to stand. Zero always checks.</param>
    /// <returns><see langword="true"/> if the instance is the owner by a confirmation that is recent enough or by a check made now;
    /// <see langword="false"/> if it does not hold the lock or the check failed (see <see cref="ConfirmOwnership()"/>).</returns>
    /// <remarks>
    /// When the last confirmation stands, this does no I/O and allocates nothing. A take counts as a confirmation.
    /// </remarks>
    public bool ConfirmOwnership(TimeSpan maxAge)
    {
        if (_hold is not { } hold)
            return false;

        // A lock that has been given up answers from no earlier confirmation, however recent: the check that follows finds it released.
        // Nor does a hold whose session has ended: the check that follows gives it up.
        return (!hold.IsReleased && !hold.IsSessionEnded && _time.GetElapsedTime(hold.ConfirmedTimestamp) < maxAge) || ConfirmOwnership(hold);
    }

    /// <summary>
    /// Gets the monotonic time, as the instance's time provider counts it, at which the last check that confirmed ownership began, for the lock as it
    /// is held now. A take counts as a confirmation.
    /// </summary>
    /// <returns><see langword="false"/> if the instance does not hold the lock.</returns>
    public bool TryGetLastOwnershipConfirmation(out long timestamp)
    {
        if (_hold is { } hold)
        {
            timestamp = hold.ConfirmedTimestamp;
            return true;
        }

        timestamp = 0;
        return false;
    }

    /// <summary>
    /// Removes the group of a file that nothing references: takes the file's lock, moves the group out of the files directory into the working
    /// directory and deletes it there. A group that cannot be moved gets the whole-file delete marker (see <see cref="RepoGroups.Remove"/>).
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="lockWait">The longest time to wait for the file's lock: <see cref="Timeout.InfiniteTimeSpan"/> to wait until the token is
    /// cancelled, or zero to take the lock only if it is free. A lock that is not had in that time gives <see cref="JournalGroupRemoval.Busy"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait for the file's lock.</param>
    /// <remarks>
    /// <para>
    /// The journal calls this for each file of a transaction it rolls back. The file's lock is what orders the removal against an add of the same
    /// transaction that is still in flight, which holds the lock from before its line is appended until it returns.</para>
    /// <para>
    /// <b>ACTS BY PATH, and makes no ownership check:</b> none is made while a file's lock is held. What covers the removal is the journal's to
    /// have made sure of before it asks (see <see cref="JournalEngine.RollbackAsync"/>).</para>
    /// <para>
    /// While a session start is under way and its time for deleting is up (see <see cref="RepoOwnerOptions.SessionStartCleanupWait"/>), the group
    /// is moved and not deleted: it is left in the working directory for the next run. That holds for every removal made in that time, a
    /// rollback on another thread included, which loses nothing by it.</para>
    /// </remarks>
    public async ValueTask<JournalGroupRemoval> RemoveGroupAsync(Guid fileGuid, TimeSpan lockWait, CancellationToken cancellationToken)
    {
        bool isLocked = false;

        try
        {
            using var fileLock = await FileLocks.LockAsync(fileGuid, lockWait, cancellationToken).ConfigureAwait(false);
            isLocked = true;

            return Groups.Remove(fileGuid, deleteMoved: _time.GetTimestamp() < Volatile.Read(ref _cleanupDeadline));
        }
        catch (TimeoutException) when (!isLocked)
        {
            // Only a session start gives a limit. The group is as it was, and a run removes it.
            return JournalGroupRemoval.Busy;
        }
    }

    /// <inheritdoc/>
    void IJournalHost.ReportDamagedJournalFile(JournalFileName name) => EnqueueFileNotice(RepoOwnerNotice.ForDamagedJournalFile(name));

    /// <inheritdoc/>
    ValueTask<RepoLockResult> IJournalHost.TryEnsureLockAsync(CancellationToken cancellationToken) => TryEnsureLockAsync(cancellationToken);

    /// <summary>
    /// Reports a lost file that holds damage, which a run found when it went to read it. The call never throws and never runs application code: it
    /// only queues the report (see <see cref="RepoOwnerNotice"/>).
    /// </summary>
    public void ReportDamagedLostFile(JournalLostFileName name) => EnqueueFileNotice(RepoOwnerNotice.ForDamagedLostFile(name));

    /// <summary>
    /// Reports a lost file that a run had to read and could not. The call never throws and never runs application code: it only queues the report.
    /// </summary>
    public void ReportUnreadableLostFile(JournalLostFileName name, Exception error)
    {
        EnqueueFileNotice(RepoOwnerNotice.ForUnreadableLostFile(name, error));
    }

    /// <summary>
    /// Reports a waiting file that holds damage, which a run found when it went to carry it out. The call never throws and never runs application
    /// code: it only queues the report.
    /// </summary>
    public void ReportDamagedWaitingFile(JournalWaitingFileName name) => EnqueueFileNotice(RepoOwnerNotice.ForDamagedWaitingFile(name));

    /// <summary>
    /// Reports a waiting file that was due and that a run could not read. The call never throws and never runs application code: it only queues
    /// the report.
    /// </summary>
    public void ReportUnreadableWaitingFile(JournalWaitingFileName name, Exception error)
    {
        EnqueueFileNotice(RepoOwnerNotice.ForUnreadableWaitingFile(name, error));
    }

    /// <summary>
    /// Makes one health check, which is an ownership check. The timer calls it while the instance is being used; a test can call it directly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A check that fails gives the lock up and takes nothing back by itself: the application's next operation does. So an instance that its
    /// application no longer uses never takes a lock back, and never starts a session that would end the transactions of the real owner.</para>
    /// <para>
    /// Once the instance has not been used for <see cref="RepoOwnerOptions.HealthCheckInterval"/> the checks stop, so that an idle repository costs no
    /// I/O, and the next operation waits for a check before it goes on.</para>
    /// </remarks>
    internal void RunHealthCheck()
    {
        if (_hold is not { } hold)
            return;

        if (_time.GetElapsedTime(Volatile.Read(ref _lastAccessTimestamp)) >= _options.HealthCheckInterval)
        {
            lock (_sync)
            {
                // The lock stays held. The next operation checks it before it goes on, and starts the checks again.
                if (ReferenceEquals(_hold, hold))
                    _ready = false;
            }

            return;
        }

        if (!ConfirmOwnership(hold))
            return;

        lock (_sync)
        {
            if (ReferenceEquals(_hold, hold) && !_isDisposed)
                _healthCheckTimer?.Change(_options.HealthCheckInterval, Timeout.InfiniteTimeSpan);
        }
    }

    // No lock is held across the probe or the read, so that giving the lock up, which a dispose does, never waits for a check that the volume does not
    // answer. A hold that is released under a check fails the check: the probe finds its handle closed.
    private bool ConfirmOwnership(Hold hold)
    {
        long began = _time.GetTimestamp();
        bool isOwner;

        try
        {
            StepHook?.Invoke(RepoOwnerStep.Probing);

            if (hold.IsReleased)
                return false;

            // The journal's session that was started under the hold has ended, at a fault of its own or because the hold is being given up.
            // The instance is not the owner by this hold any more, whatever the handle and the session file say: nothing can be appended
            // under it, and the next take starts a new session. The hold is given up here, in case whoever ended the session has not got to
            // that yet.
            if (hold.IsSessionEnded)
            {
                GiveUp(hold);
                return false;
            }

            hold.LockFile.Probe();

            StepHook?.Invoke(RepoOwnerStep.SessionIdChecking);

            // Anything but the instance's own ID at the path is a loss, a file that cannot be read included (see ConfirmOwnership()). So is a lock
            // that was given up while the check was under way, by a dispose or by another check: its ID is still on disk.
            isOwner = SessionFile.ReadByPath(Layout.SessionFilePath, out var onDisk) is SessionIdRead.Id && onDisk == hold.SessionId &&
                !hold.IsReleased;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            isOwner = false;
        }

        if (isOwner)
            hold.ConfirmedTimestamp = began;
        else
            GiveUp(hold);

        return isOwner;
    }

    // Gives a hold of the lock up, after a check against it that failed or a failed append or flush in the journal's session that was started under
    // it: ends that session before anything else, so that every append is refused before the lock is free, then cancels the run in progress, forgets
    // the lock and closes the handles. The lock file is not deleted. Nothing is taken back here: the next operation of the application makes a
    // take, which starts a new session.
    //
    // Only the hold that is passed is given up. A hold that the instance took later is not touched: a session that ended, or a check of it that
    // failed, says nothing about the lock as it is held by then.
    private void GiveUp(Hold hold)
    {
        RepoRun? run;
        bool isHeld;

        hold.Journal?.NoteLockGivenUp();

        lock (_sync)
        {
            isHeld = ReferenceEquals(_hold, hold);
            run = _run;
        }

        if (!isHeld)
        {
            // Given up already, or the hold of a take that is still under way. That take does not come to see a hold as held that has been
            // released, which it looks at under the state lock. If it saw the hold as held just before the release, the hold is given up below
            // like any other.
            hold.Release();

            lock (_sync)
                isHeld = ReferenceEquals(_hold, hold);

            if (!isHeld)
                return;
        }

        // The session has ended and its waiters have been answered, and the instance still has the hold. Whatever asks for the lock from here
        // until the hold is forgotten is not told that it is held (see IsReady).
        StepHook?.Invoke(RepoOwnerStep.LockGivingUp);

        run?.Cancel();

        RepoRun? entered = null;
        bool isForgotten;

        lock (_sync)
        {
            isForgotten = !ReferenceEquals(_hold, hold);

            if (!isForgotten)
            {
                _hold = null;
                _ready = false;
                entered = _run;
            }
        }

        if (isForgotten)
        {
            // Another thread is giving the same hold up and got here first. The handles are closed before this returns all the same, so that
            // a take which gave the hold up on its way finds the lock file free.
            hold.Release();
            return;
        }

        // A run that entered between the two holds found the lock still held.
        if (!ReferenceEquals(entered, run))
            entered?.Cancel();

        hold.Release();

        StepHook?.Invoke(RepoOwnerStep.LockGivenUp);
    }

    // Lets operations go on again on a lock that the instance held while it was idle and has just checked.
    private bool TryResume(Hold hold)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_hold, hold) || _isDisposed || hold.IsSessionEnded)
                return false;

            ArmHealthCheckTimerLocked();
            _ready = true;
            return true;
        }
    }

    // MUST BE CALLED WITHIN THE STATE LOCK. Starts or resumes the health checks, one interval from now.
    private void ArmHealthCheckTimerLocked()
    {
        Volatile.Write(ref _lastAccessTimestamp, _time.GetTimestamp());

        if (_healthCheckTimer is null)
        {
            _healthCheckTimer = _time.CreateTimer(
                static state => ((RepoOwner)state!).RunHealthCheck(), this, _options.HealthCheckInterval, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _healthCheckTimer.Change(_options.HealthCheckInterval, Timeout.InfiniteTimeSpan);
        }
    }
}
