using System.Runtime.ExceptionServices;

namespace FulcrumFS;

/// <content>
/// The take of the repository lock, the session procedure, and how an operation waits for them.
/// </content>
internal sealed partial class RepoOwner
{
    private const string AccessTimeoutMessage = "The operation timed out attempting to get I/O access to the repository.";

    private const string InsideRunCallbackMessage =
        "The repository cannot be opened from inside a callback of a housekeeping run, such as the callback of the removal rule or the resolver, once " +
        "the instance's session has ended: a new session waits for the run, and the run waits for the callback.";

    // The number of session starts that have finished. Written by the take that is under way only, and there is one at a time.
    private int _sessionCount;

    // Whether the take that is under way has the lock file, so that it goes on to a session by itself. A take that is still trying to open the lock
    // file, or has just failed to, is one that the next operation makes again.
    private volatile bool _takeHasLock;

    // Whether an operation may go on without a take: the lock is held, health checks are running, and the session that was started under the
    // hold has not ended. A session ends by itself, at a failed append or flush or at a check that one of its flushes made, and answers the
    // callers that waited for a flush before the instance has forgotten the hold. A caller that is answered that way and asks for the lock at
    // once, as a commit does for its late commit, must not be told that the lock is held on the strength of what the instance still remembers:
    // it waits for the take, which gives the old hold up if that is still under way, and starts a new session.
    private bool IsReady => _ready && _hold is { IsSessionEnded: false };

    private enum TakeResult
    {
        // The lock is held and a session has started.
        Ready,

        // The take failed in a way that a later one may not: the lock is held by another instance, or the volume is away.
        Unavailable,

        // The take failed in a way that trying again does not mend.
        Failed,

        // The instance was disposed.
        Disposed,
    }

    /// <summary>
    /// Makes sure that the instance holds the repository lock and has a session, which every operation of the application does before anything else. An
    /// operation that cannot go on without the lock calls this; one that can calls <see cref="TryEnsureLockAsync(CancellationToken)"/>.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the caller's wait. It never stops a take.</param>
    /// <remarks>
    /// <para>
    /// While the lock is held, health checks are running and the session that was started under the hold has not ended, this is a few volatile
    /// reads and allocates nothing.</para>
    /// <para>
    /// <b>It must never be called from inside a run's steps</b> (see <see cref="TryEnterRun"/>), and neither must
    /// <see cref="TryEnsureLockAsync(CancellationToken)"/>. A take that starts a session waits, without a bound, for the run to return, and the run
    /// would be waiting for the take: a stall of the access wait at best. Only an operation of the application takes the lock; a called run makes
    /// its take before it enters its steps.</para>
    /// <para>
    /// <b>An operation made from inside one of a run's own callbacks</b> (see <see cref="IsInsideRunCallback"/>) is one of the application's, and
    /// goes on under the hold whose session the run is part of. Once that session has ended, it fails at once instead of making a take: the session
    /// that a take starts would wait for the run, and the run waits for the callback. A hold that is idle with its session going on is taken up by
    /// an ownership check, which starts no session; if that check fails, the take that follows waits as above.</para>
    /// </remarks>
    /// <exception cref="TimeoutException">The take was not complete within the usual access wait. Nothing was done for the caller. A take that is under
    /// way goes on by itself.</exception>
    /// <exception cref="InvalidOperationException">The call is made from inside one of a run's own callbacks, and the session that the run is part of
    /// has ended. Thrown at once.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="DirectoryNotFoundException">The base directory is not a repository. It is thrown only as the inner exception of a
    /// <see cref="TimeoutException"/>, because a volume that is away looks the same.</exception>
    /// <exception cref="NotSupportedException">The repository cannot be owned by this library (see <see cref="RepoLayout.ReadInfoFile"/>), or is of
    /// format version 1 or 2 and <see cref="RepoOwnerOptions.AllowUpgrade"/> is not set.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed.</exception>
    public ValueTask EnsureLockAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _lastAccessTimestamp, _time.GetTimestamp());

        return IsReady ? default : EnsureLockSlowAsync(cancellationToken);
    }

    /// <summary>
    /// Makes sure that the instance holds the repository lock and has a session, waiting for the take for no longer than the usual access wait, and
    /// says what came of it instead of throwing.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the caller's wait. It never stops a take.</param>
    /// <remarks>
    /// <para>
    /// If the instance does not hold the lock, a take is started unless one is under way, and the caller waits for it. The bound covers the whole take,
    /// a session start included, and is counted from this call. When it runs out the call returns <see cref="RepoLockStatus.TimedOut"/> and the take
    /// goes on: a session start completes without its callers, and what it found is queued for the next operation that finishes its work. A take that
    /// failed because the repository could not be reached is made again after <see cref="RepoOwnerOptions.TakeRetryDelay"/>, for as long as the bound
    /// allows, and by the next operation after that.</para>
    /// <para>
    /// While the lock is held, health checks are running and the session that was started under the hold has not ended, this is a few volatile
    /// reads and allocates nothing. A hold whose session has ended is not held, although the instance may not have forgotten it yet: the caller
    /// waits for the take that follows, which starts a new session. The first operation after the instance
    /// has not been used for <see cref="RepoOwnerOptions.HealthCheckInterval"/> waits for an ownership check, which takes the place of a take.</para>
    /// <para>
    /// It must never be called from inside a run's steps (see <see cref="EnsureLockAsync"/>). From inside one of a run's own callbacks, once the
    /// session that the run is part of has ended, it returns <see cref="RepoLockStatus.Failed"/> at once, with an
    /// <see cref="InvalidOperationException"/> (see <see cref="EnsureLockAsync"/>).</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled while the caller waited.</exception>
    public ValueTask<RepoLockResult> TryEnsureLockAsync(CancellationToken cancellationToken = default)
    {
        return TryEnsureLockAsync(_options.AccessWait, cancellationToken);
    }

    /// <summary>
    /// Makes sure that the instance holds the repository lock and has a session, waiting for the take for no longer than the specified time (see
    /// <see cref="TryEnsureLockAsync(CancellationToken)"/>).
    /// </summary>
    /// <param name="wait">The caller's bound for the whole take. Zero waits for nothing, but it is still a request for the lock: it starts a take
    /// if the lock is not held and none is under way. To look without taking anything, use <see cref="IsLockHeld"/>.</param>
    /// <param name="cancellationToken">A token that cancels the caller's wait. It never stops a take.</param>
    public ValueTask<RepoLockResult> TryEnsureLockAsync(TimeSpan wait, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _lastAccessTimestamp, _time.GetTimestamp());

        return IsReady ? new(new RepoLockResult(RepoLockStatus.Held)) : WaitForTakeAsync(wait, create: false, tryAgain: true, cancellationToken);
    }

    /// <summary>
    /// Opens the repository: does what the first operation would do to take the repository lock and start a session, at a time the caller chooses,
    /// and can create the repository.
    /// </summary>
    /// <param name="create">Whether to create the repository if the base directory holds none, and to restore the directories that an existing one is
    /// missing.</param>
    /// <param name="cancellationToken">A token that cancels the caller's wait. It never stops a take.</param>
    /// <remarks>
    /// <para>
    /// Operations take the lock themselves, so this is needed only to create a repository, or to find out at startup whether it can be opened.
    /// </para>
    /// <para>
    /// It waits as an operation does (see <see cref="TryEnsureLockAsync(CancellationToken)"/>): for the take that is under way, or for the one it
    /// starts, for no longer than the usual access wait, which is counted from the call and covers every take and every delay between two of them.
    /// A take that failed because the repository could not be reached, because another instance holds the lock, the volume is away or the base
    /// directory is missing, is made again after <see cref="RepoOwnerOptions.TakeRetryDelay"/> for as long as the bound allows. A take that
    /// failed in a way that trying again does not mend is thrown at once.</para>
    /// <para>
    /// <b>One thing differs from an operation.</b> When the bound runs out, an open throws what the last take failed with, as itself, and not a
    /// <see cref="TimeoutException"/> that wraps it: the caller asked whether the repository can be opened, and that failure is the answer. Only
    /// when no take has finished within the bound, as on a volume that does not answer, is there no failure to throw, and the open throws a
    /// <see cref="TimeoutException"/>. A take that is under way then goes on by itself, as it does for an operation, and so does the last one
    /// that was started as the bound ran out: the instance may come to hold the lock after an open has thrown.</para>
    /// <para>
    /// <b>A take that was under way and was not asked to create is not this caller's</b> when <paramref name="create"/> is set. If it comes to
    /// hold the lock, the repository is there and is open. If it fails, what it failed with is not thrown and not waited after: the caller's own
    /// take, which creates, is made at once. The bound covers the wait for the one and the other.</para>
    /// <para>
    /// <b>An upgrade is waited for past the bound.</b> A take upgrades a repository of format version 1 or 2 if
    /// <see cref="RepoOwnerOptions.AllowUpgrade"/> is set, and carries an upgrade that is under way on (see <see cref="RepoUpgrade"/>). If the bound
    /// runs out while a take is upgrading, the open waits for that take, and then for the lock as at first, with a new bound. An operation does not:
    /// it times out, and the take goes on.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException"><paramref name="create"/> is set and the base directory contains content that does not belong to a
    /// repository, or the call is made from inside one of a run's own callbacks once the session that the run is part of has ended (see
    /// <see cref="EnsureLockAsync"/>). Thrown at once.</exception>
    /// <exception cref="DirectoryNotFoundException">The base directory was not a repository, or was missing a directory of the layout, at the last
    /// take that finished within the usual access wait.</exception>
    /// <exception cref="IOException">Another instance held the repository lock, or another I/O error occurred, at the last take that finished within
    /// the usual access wait.</exception>
    /// <exception cref="TimeoutException">No take finished within the usual access wait.</exception>
    /// <exception cref="NotSupportedException">The repository cannot be owned by this library (see <see cref="RepoLayout.ReadInfoFile"/>), or is of
    /// format version 1 or 2 and <see cref="RepoOwnerOptions.AllowUpgrade"/> is not set. Thrown at once.</exception>
    /// <exception cref="InvalidDataException">The info file is malformed. Thrown at once.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled while the caller waited.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public async Task OpenAsync(bool create, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _lastAccessTimestamp, _time.GetTimestamp());

        var result = await WaitForTakeAsync(_options.AccessWait, create, tryAgain: true, cancellationToken).ConfigureAwait(false);

        // An upgrade is not bounded by the access wait: it converts the whole cleanup directory of format version 2. An open that runs out of time
        // while a take upgrades waits for that take, and then waits again as at first, so that a host that opens the repository at startup finds it
        // upgraded when the open returns. A take that stops part way, at a failure or a dispose, is carried on by the next take.
        while (result.Status is RepoLockStatus.TimedOut && await WaitForUpgradeAsync(cancellationToken).ConfigureAwait(false))
            result = await WaitForTakeAsync(_options.AccessWait, create, tryAgain: true, cancellationToken).ConfigureAwait(false);

        ThrowUnlessOpened(result);
    }

    // Waits for the take that is under way if it is upgrading the repository, and returns false at once if not. A dispose of the instance ends the
    // wait, as it ends that take at its next entry.
    private async ValueTask<bool> WaitForUpgradeAsync(CancellationToken cancellationToken)
    {
        Task? take;

        lock (_sync)
            take = GetUpgradingTakeLocked();

        if (take is null)
            return false;

        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        try
        {
            await take.WaitAsync(waitCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Disposed: the wait that follows says so.
        }

        return true;
    }

    /// <summary>
    /// Makes one take, or waits for the one that is under way, without a bound and without trying again, and throws what it failed with, as an
    /// open does.
    /// </summary>
    /// <param name="create">Whether the take creates the repository (see <see cref="OpenAsync"/>).</param>
    /// <param name="cancellationToken">A token that cancels the caller's wait. It never stops a take.</param>
    /// <remarks>
    /// Nothing in the library calls this. It is there for the tests of what a single take does and leaves behind: an open and an operation make a
    /// take that failed again, and a test of the state after one take must not depend on how many were made.
    /// </remarks>
    internal async Task TakeOnceAsync(bool create = false, CancellationToken cancellationToken = default)
    {
        ThrowUnlessOpened(await WaitForTakeAsync(Timeout.InfiniteTimeSpan, create, tryAgain: false, cancellationToken).ConfigureAwait(false));
    }

    // What an open throws for a wait that did not come to hold the lock: the failure of the last take as itself, whether trying again would not
    // mend it or the bound ran out, and a timeout only when no take finished and there is no failure to throw.
    private void ThrowUnlessOpened(RepoLockResult result)
    {
        switch (result.Status)
        {
            case RepoLockStatus.Held:
                return;

            case RepoLockStatus.Disposed:
                throw new ObjectDisposedException(DisposedObjectName);
        }

        if (result.Error is { } error)
            ExceptionDispatchInfo.Throw(error);

        throw new TimeoutException(AccessTimeoutMessage);
    }

    private async ValueTask EnsureLockSlowAsync(CancellationToken cancellationToken)
    {
        var result = await WaitForTakeAsync(_options.AccessWait, create: false, tryAgain: true, cancellationToken).ConfigureAwait(false);

        switch (result.Status)
        {
            case RepoLockStatus.Held:
                return;

            case RepoLockStatus.Disposed:
                throw new ObjectDisposedException(DisposedObjectName);

            case RepoLockStatus.Failed:
                ExceptionDispatchInfo.Throw(result.Error!);
                return;

            default:
                throw new TimeoutException(AccessTimeoutMessage, result.Error);
        }
    }

    // Waits for the instance to hold the lock with a session, for no longer than the caller's bound, which is counted from here and covers every take
    // that is waited for and every delay between two of them.
    //
    // The bound and the delays are counted by the system's clock, whatever time provider the instance was given. The provider is for what a test
    // moves by hand: the journal's names and ages, the health checks and the age of a confirmation. A caller's wait that was counted on a clock
    // that does not move by itself would never run out while the takes go on failing.
    //
    // An operation, an open and the single take of the tests all wait here. With create, the takes that this caller starts create the repository,
    // and a take that was under way and was not asked to create is not counted as the caller's: if it fails, the caller's own is made at once,
    // within the same bound. Without tryAgain, a take that failed is not made again, and the wait ends as if its bound had run out.
    //
    // RepoLockStatus.TimedOut carries the failure of the last take that this caller counts as its own, if one finished.
    private async ValueTask<RepoLockResult> WaitForTakeAsync(TimeSpan wait, bool create, bool tryAgain, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var retry = RetryTimer.Start(wait, _options.TakeRetryDelay);
        Exception? lastError = null;

        // The caller waits, for a take and between two takes, until its bound runs out, its own token is cancelled or the instance is disposed,
        // whichever comes first. A dispose does not leave a caller waiting for a take that a volume is holding up, or for the next one to be made.
        CancellationTokenSource? waitCancellation = null;

        try
        {
            while (true)
            {
                Task<TakeOutcome> take;

                lock (_sync)
                {
                    if (_isDisposed)
                        return new(RepoLockStatus.Disposed);

                    if (IsReady)
                        return new(RepoLockStatus.Held);

                    // From inside a callback of a run, a take that starts a session would wait for the run, which waits for the callback: the caller
                    // would wait out its whole bound for nothing. Only a hold whose session goes on is taken up from there, by an ownership check.
                    // If that check then fails, the take that follows does wait for the run, and the caller waits out its bound: the check
                    // would have to fail at the moment a callback calls in, and the cost is one access wait.
                    if (IsInsideRunCallback && _hold is not { IsSessionEnded: false })
                        return new(RepoLockStatus.Failed, new InvalidOperationException(InsideRunCallbackMessage));

                    take = _take ??= StartTakeLocked(create);
                }

                waitCancellation ??= CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                TakeOutcome outcome;

                if (take.IsCompleted)
                {
                    outcome = await take.ConfigureAwait(false);
                }
                else
                {
                    var left = wait == Timeout.InfiniteTimeSpan ? wait : wait - retry.Elapsed;

                    // The caller gives up, and the take goes on.
                    if (left != Timeout.InfiniteTimeSpan && left <= TimeSpan.Zero)
                        return new(RepoLockStatus.TimedOut, lastError, _takeHasLock);

                    try
                    {
                        outcome = await take.WaitAsync(left, waitCancellation.Token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        return new(RepoLockStatus.TimedOut, lastError, _takeHasLock);
                    }
                }

                switch (outcome.Result)
                {
                    case TakeResult.Ready:
                        return new(RepoLockStatus.Held);

                    case TakeResult.Disposed:
                        return new(RepoLockStatus.Disposed);
                }

                // The take that was under way was not asked to create anything. This caller's own take is, and nothing is waited for before it.
                if (create && !outcome.IsCreating)
                    continue;

                if (outcome.Result is TakeResult.Failed)
                    return new(RepoLockStatus.Failed, outcome.Error);

                lastError = outcome.Error;

                if (!tryAgain || !await retry.TryWaitAsync(waitCancellation.Token).ConfigureAwait(false))
                    return new(RepoLockStatus.TimedOut, lastError);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Not the caller's own token, so the instance was disposed while the caller waited.
            return new(RepoLockStatus.Disposed);
        }
        finally
        {
            waitCancellation?.Dispose();
        }
    }

    // MUST BE CALLED WITHIN THE STATE LOCK. Starts a take, which runs by itself on the thread pool: no caller's thread is inside it, so every caller is
    // bounded by its own wait even when the volume hangs instead of failing.
    private Task<TakeOutcome> StartTakeLocked(bool create) => Task.Run(() => TakeAsync(create));

    // One take: from opening the lock file to a session that has started. Nothing a caller does stops it; only a dispose of the instance does.
    //
    // A dispose waits for the take no longer than the access wait, so a take that was held up for longer, by a volume that did not answer, goes on
    // after the instance was disposed. Only an operation of the application takes the lock, and the application has let this instance go, so the
    // take must then do nothing that matters to another instance. It looks at the cancellation before it creates anything, before and after it
    // opens the lock file, before the write of its session ID, and, in the journal, before the first change of a session start. A take that
    // stops closes what it opened.
    //
    // What that covers, exactly. The write of a session ID is what makes every other instance start over, and the journal's first change is
    // what ends the transactions in memory, so those two are never begun for an instance that is disposed. An upgrade of a repository of format
    // version 1 or 2 looks at the cancellation before each entry it converts, and one that stops is carried on by the next take. Two stretches
    // are not looked at:
    //
    // - Between the upgrade and the write of the session ID, the take creates or repairs the layout if it was asked to, reads the info file,
    //   makes sure of the directories and opens the session file, which creates it empty if it is missing. None of that writes an ID or touches
    //   the journal, and all of it is under the lock, which the take holds exclusively.
    // - Once the journal's session start has made its first change, it goes on to put its carry in place and to finish the rollbacks of that
    //   carry whatever the token says, until one of its waits observes the token or it returns to the look that follows it here. By then the
    //   session ID is written, so any other instance starts over in any case, and the take still holds the lock, so nobody else is in the
    //   repository. Stopping half way would spare nothing.
    private async Task<TakeOutcome> TakeAsync(bool create)
    {
        RepoLockFile? lockFile = null;
        SessionFile? session = null;
        Hold? hold = null;
        bool isHeld = false;
        var cancellationToken = _lifetime.Token;
        long tookAt = _time.GetTimestamp();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // An instance that has not been used for a while holds the lock without having checked it. The check takes the place of a take: if it
            // fails, it has given the lock up and ended the session, and the take is made. If it passes, the session goes on: this is not a take.
            // A hold whose session has ended already fails the check, whatever its handle says: there is no session to go on with. The same is
            // met by an operation that asks for the lock in the moment between the end of a session and the forgetting of its hold.
            // If the check passes and the lock cannot be resumed, the instance was disposed or another check gave the lock up meanwhile, which the
            // cancellation below tells apart.
            if (_hold is { } idle)
            {
                _takeHasLock = true;

                if (ConfirmOwnership(idle) && TryResume(idle))
                    return new(TakeResult.Ready, null, create);

                // Not resumed. If that is because the journal's session that was started under the hold has ended, the hold is given up here,
                // whoever else is doing the same at this moment, so that the lock file can be opened again below.
                if (idle.IsSessionEnded)
                    GiveUp(idle);

                _takeHasLock = false;
            }

            StepHook?.Invoke(RepoOwnerStep.TakeStarted);
            cancellationToken.ThrowIfCancellationRequested();

            // All before the lock file is opened, which creates it: no lock file is left in a directory that is not a repository, or that is refused.
            if (create)
                Layout.PrepareForCreate();
            else if (!Layout.IsRepository)
                Layout.ReadInfoFile();

            RefuseBeforeTheLock();

            cancellationToken.ThrowIfCancellationRequested();
            lockFile = RepoLockFile.Open(Layout.LockFilePath);
            _takeHasLock = true;
            StepHook?.Invoke(RepoOwnerStep.LockOpened);
            cancellationToken.ThrowIfCancellationRequested();

            // 1. Stop a run that is in progress, and wait for it to return. The next one starts from the state on disk. Nothing bounds this wait but
            //    the run, which observes its cancellation; the callers of the take are bounded by their own waits. It is the first step of the
            //    session start (the plan's 5.5), made here because an upgrade that is carried on writes into the journal directory, where a run of
            //    the session that has just ended would still remove temporary files and empty day folders.
            await StopRunAsync().ConfigureAwait(false);

            // A repository of format version 1 or 2 is upgraded, or refused, and an upgrade that is under way carried on, before anything else
            // reads the info file. What the upgrade did is handed on with what the session start finds.
            var upgrades = Upgrade(cancellationToken);

            if (create)
                Layout.CreateOrRepair(_time.GetUtcNow().UtcDateTime);

            var info = Layout.ReadInfoFile();
            Layout.VerifyDirectories();

            session = SessionFile.Open(Layout.BaseDirectory);

            long began = _time.GetTimestamp();

            // Every take starts a new session, in the order of the plan's 5.5. There is no session to go on with: the lock is given up only when
            // the session has ended. So the take never reads the session file, whatever it holds. Step 1 was made above.

            // 2. Write and flush a new session ID, always a new value. From here every other instance's ownership check reads a value it did not
            //    write, and fails, even if this start never finishes. A write that fails, or whose outcome is not known, fails the take, which is
            //    made again and writes another ID: the instance never accepts an ID that it reads, so a write of unknown outcome can only make
            //    another instance's check fail.
            var sessionId = WriteSessionId(session, cancellationToken);

            // The lock counts as held only from here: a hold exists once its ID is written and flushed, so a check against it compares against one
            // ID. Having just opened the lock file and written the ID is a confirmation of ownership.
            hold = new Hold(this, lockFile, session, sessionId, began);
            lockFile = null;
            session = null;

            // 3 to 9. What the start found is queued, and a run noted as due, by the start itself, before it is noted as finished.
            await StartSessionAsync(hold, info, tookAt, upgrades, cancellationToken).ConfigureAwait(false);

            StepHook?.Invoke(RepoOwnerStep.TakeCompleting);

            lock (_sync)
            {
                // Said here, and not left to the token: a dispose marks the instance under this lock before it cancels the token.
                if (_isDisposed)
                    return new(TakeResult.Disposed, null, create);

                // The journal's session ended while it was being started, and gave the hold up or is about to: there is no lock to see as held.
                if (hold.IsReleased || hold.IsSessionEnded)
                    throw new IOException("The repository lock was given up while the session was being started.");

                _hold = hold;
                _repositoryId = info.RepositoryId.GetValueOrDefault();
                ArmHealthCheckTimerLocked();
                _ready = true;
                isHeld = true;
            }

            return new(TakeResult.Ready, null, create);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested || _isDisposed)
        {
            return new(TakeResult.Disposed, ex, create);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // The volume is away, another instance holds the lock, or the directory is not a repository, which a volume that is away looks like. A
            // cancellation that is not the instance's own is not expected of anything a take calls; it is not taken for a dispose, and the next
            // operation makes the take again.
            return new(TakeResult.Unavailable, ex, create);
        }
        catch (Exception ex)
        {
            return new(TakeResult.Failed, ex, create);
        }
        finally
        {
            // A take that did not come to hold the lock gives up what it opened, and ends the journal's session if it had started one. The lock file
            // stays.
            if (!isHeld && hold is not null)
            {
                hold.Journal?.NoteLockGivenUp();
                hold.Release();
            }

            session?.Dispose();
            lockFile?.Dispose();

            lock (_sync)
            {
                _takeHasLock = false;
                _take = null;
            }
        }
    }

    // Starts a new session under the hold of the take, steps 3 to 9 of the plan's 5.5; the take has made steps 1 and 2. Every step can be repeated: a
    // start that is interrupted leaves the instance without a session, and the next take starts one again from the first step.
    //
    // What a start waits for has a budget (see step 3), and what it deletes has a point in time at which it stops: half of the access wait after the
    // take began, unless the options say otherwise. Both are there for the same reason: the access wait bounds the whole take for the operation
    // that asked for it, and a start that waited for the lock of a file, or deleted the groups of a large batch and a full working directory, for
    // longer than that would make the first operation after an open time out. What is never cut short is the move of each group out of the files
    // directory, which is what makes its file go for every reader. What is left to delete is in the working directory, and the next run, which
    // the start makes due sooner for it, clears that.
    private async ValueTask StartSessionAsync(
        Hold hold, InfoFile info, long tookAt, IReadOnlyList<RepoUpgradeResult>? upgrades, CancellationToken cancellationToken)
    {
        // The reading of the clock at which the deleting stops. The time is counted in the clock's own units, and never runs past what a reading holds.
        double cleanupTicks = _sessionStartCleanupWait.TotalSeconds * _time.TimestampFrequency;
        long cleanupDeadline = cleanupTicks >= long.MaxValue - tookAt ? long.MaxValue : tookAt + (long)cleanupTicks;

        JournalSessionStartResult journal;
        int tempEntriesLeft;
        bool isCleanupCutShort;

        Volatile.Write(ref _cleanupDeadline, cleanupDeadline);

        try
        {
            // 3 to 6, and the temporary files of 6: the journal ends every transaction it has in memory, reads its input, writes the session's
            //    carry, confirms ownership with a check that begins after the input was read, moves the carry into place, deletes the input,
            //    creates the session's segment, and finishes the rollbacks of the carry. It reports the files of its input that hold damage to
            //    this instance, which queues them. It looks at the cancellation before its first change.
            //
            //    The start has one budget for what it waits for there, which is the locks of the files whose groups it removes. The whole take
            //    is bounded for the operation that asked for it, so a file whose lock is held must not use that bound up. What is left undone is
            //    a run's, which this start makes due sooner. The groups of the transactions it rolls back are all moved out of the files
            //    directory, and deleted until the time for deleting is up.
            //
            //    The session is started under this hold and is with the hold before anything else can see the hold, so whoever gives the hold up
            //    ends it. A start that fails throws, and fails the take: the session that it had created, if it had, has ended, and the hold is
            //    given up where the take ends.
            var started = await Journal.StartSessionAsync(hold, _sessionStartWait, cancellationToken).ConfigureAwait(false);

            hold.Journal = started.Session;
            journal = started.Result;

            StepHook?.Invoke(RepoOwnerStep.JournalSessionStarted);
            cancellationToken.ThrowIfCancellationRequested();

            // 7. Load the policy again from disk.
            ReloadPolicy(info);

            // 8. Delete what can be deleted in the working directory, skipping what the operations of this instance still use, until the time for
            //    deleting is up. Never required to succeed: what is left, the groups that were moved and not deleted among it, is a run's.
            tempEntriesLeft = Temp.Clear(_time, cleanupDeadline, out isCleanupCutShort);
        }
        finally
        {
            Volatile.Write(ref _cleanupDeadline, long.MaxValue);
        }

        // What the start found is handed on, and a run noted as due, before the start is noted as finished: the input has been consumed, so a later
        // start would not find again what this one found, and nothing would hand it on.
        int number = _sessionCount + 1;

        // The time of the last completed run, which says when the run that follows the start is due and whether the housekeeping is overdue (the
        // plan's 7.7). Whatever the file holds that is not such a time counts as none, and costs one early run. Where none is recorded, the creation
        // time in the info file stands in for it in the test of overdue housekeeping only (decision 169).
        var utcNow = _time.GetUtcNow();
        var lastCompletedRun = RepoLastRunFile.Read(Layout.LastRunFilePath, utcNow);

        var sessionStart = new RepoSessionStart(
            number, hold.SessionId, journal, tempEntriesLeft, isCleanupCutShort, lastCompletedRun, utcNow, upgrades, info.Created);

        // The count of the lost files is judged here, where it is made, and not where the notice is raised: takes are made one after the other.
        Events.NoteLostFiles(journal.LostFiles, journal.OldestLostFileAge);

        EnqueueSessionStart(sessionStart);
        NoteUpgradeHandedOn();
        Volatile.Write(ref _lastSessionStart, sessionStart);
        NoteRunDue(sessionStart.LeftUnfinishedWork ? RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork : RepoRunDue.SessionStarted);

        // 9. Note in memory that the start has finished. The session has started, under the ID written at step 2.
        Volatile.Write(ref _sessionCount, number);
    }

    // SEAM (the plan's 5.5 step 7, 5.4 and 9.1): the reload of the backup policy at a session start.
    //
    // Once a policy can be attached, this is made under the exclusive hold of the lock between a removal at commit and an attach (PolicyLock), so
    // that no commit reads whether a policy is attached across the change: a commit that removes holds that lock in read mode from the moment it
    // reads the flag until it has stopped removing. The lock prefers commits, so this reload waits for the commits that are removing and must
    // enter with a time limit: what it does when the limit passes is the phase's to decide.
    //
    // Phase 1 has no policy to reload and nothing takes the lock exclusively, so nothing is held: the flag is read from the info file that this take
    // read under the repository lock. Whoever builds the policy also reads backup/policy here, refuses the repository if the info file says that a
    // policy is attached and the policy cannot be read, and forgets the last run number.
    private void ReloadPolicy(InfoFile info) => _hasBackupPolicy = info.IsBackupPolicyAttached;

    // SEAM (the plan's 9.1, phase 3): what an attach and a detach call once their writes are made, inside their exclusive hold of the policy
    // lock. MUST BE CALLED WITH THE POLICY LOCK HELD IN WRITE MODE. Until the attach is built only the tests call it.
    internal void SetBackupPolicyAttached(bool isAttached) => _hasBackupPolicy = isAttached;

    // Writes and flushes a fresh session ID and returns it. Nothing of it is remembered if the write fails: the take fails, and the next one
    // writes another.
    private Guid WriteSessionId(SessionFile session, CancellationToken cancellationToken)
    {
        // A new ID makes every other instance's ownership check fail, so an instance that has been disposed writes none.
        cancellationToken.ThrowIfCancellationRequested();

        var sessionId = Guid.NewGuid();

        StepHook?.Invoke(RepoOwnerStep.SessionIdWriting);
        session.Write(sessionId);
        StepHook?.Invoke(RepoOwnerStep.SessionIdWritten);

        return sessionId;
    }

    private async ValueTask StopRunAsync()
    {
        RepoRun? run;

        lock (_sync)
            run = _run;

        if (run is null)
            return;

        run.Cancel();
        await run.Returned.ConfigureAwait(false);
    }

    // What a take came to, for every caller that waited for it.
    private readonly record struct TakeOutcome(TakeResult Result, Exception? Error, bool IsCreating);
}
