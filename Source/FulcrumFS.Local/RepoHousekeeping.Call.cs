using System.Runtime.ExceptionServices;

namespace FulcrumFS;

/// <content>
/// The contract of a run (the plan's 7.8): the call and the scheduled run, what overlaps, cancellation, the result of each run, the last run, and
/// the hand-off to the events, which the run raises once it has passed its turn on.
/// </content>
internal sealed partial class RepoHousekeeping
{
    private const string AccessTimeoutMessage = "The repository lock could not be taken within the usual access wait.";

    // Guards the turns: the run whose turn it is, and the called runs that wait for theirs, in the order they were called. Held for a few
    // instructions, never across I/O, a wait or a call out. While no run has the turn, none waits.
    private readonly Lock _turnSync = new();
    private readonly List<RunCall> _waitingCalls = [];
    private RunCall? _turn;

    // What the instance keeps between results: the last one, the count of runs in a row that did not complete, and how many failures of the
    // classifier the results have counted so far. Written by the run that has the turn only, of which there is one at a time.
    private volatile FileRepoRunResult? _lastRun;
    private int _consecutiveFailures;
    private int _classifierFailuresCounted;
    private readonly List<JournalWaitingDay> _resultDays = [];

    /// <summary>
    /// Gets the result of the last run that started, called or scheduled, or <see langword="null"/> if none has. A run that every caller
    /// cancelled after its turn had come is one, and so is a scheduled run that did not start for want of the lock.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is set before the run raises its events (see <see cref="RepoEvents.RaiseRunCompleted"/>), so a handler of the event that reports a run
    /// finds it there. A run that is called once that run has passed its turn on can have set a newer one by the time the handler reads it.</para>
    /// <para>
    /// Its <see cref="FileRepoRunResult.EventHandlerExceptions"/> is filled a moment after it is set here, once the handlers of what the run raised as
    /// queued have returned, and does not change after that: a reader that looks at the last run while those handlers run finds the list empty.
    /// The callers of the run and the handler of its report always get it filled.</para>
    /// </remarks>
    public FileRepoRunResult? LastRun => _lastRun;

    /// <summary>
    /// Makes a called housekeeping run with the cut-off that the removal rule gives, as the public housekeeping call without a cut-off does (the
    /// plan's 7.8). Under the manual rule the run has none.
    /// </summary>
    /// <param name="cancellationToken">A token that ends this caller's wait.</param>
    /// <returns>The result of the run that this call made or joined.</returns>
    /// <remarks>
    /// See <see cref="RunAsync(RepoRunCutOff?, CancellationToken)"/>, which this is with no cut-off given.
    /// </remarks>
    public Task<FileRepoRunResult> RunAsync(CancellationToken cancellationToken = default) => RunAsync(null, cancellationToken);

    /// <summary>
    /// Makes a called housekeeping run, as the public housekeeping call does (the plan's 7.8).
    /// </summary>
    /// <param name="cutOff">The cut-off that the caller gives the run, which says which deletions are due, or <see langword="null"/> if it gives
    /// none and the removal rule gives the run its cut-off. Only the manual rule takes one: <see cref="RepoRunCutOff.None"/> releases no deletion,
    /// and the run then does everything else, and an instant later than now is taken as now.</param>
    /// <param name="cancellationToken">A token that ends this caller's wait. The run itself is cancelled only when no caller that waits for it is
    /// left.</param>
    /// <returns>The result of the run that this call made or joined.</returns>
    /// <remarks>
    /// <para>
    /// <b>The order at the start.</b> When the run's turn comes it makes sure that the instance holds the lock and has a session, as any
    /// operation of the application does, and only then enters its steps. In the other order a session start, whose first step is to stop the
    /// run in progress and wait for it, would wait for the very run that caused it. Nothing inside the steps asks for the lock.</para>
    /// <para>
    /// <b>What overlaps.</b> Nothing throws for overlap. A call made while a run has its turn, which is from the moment it makes sure of the
    /// lock until its result is recorded, waits for that run and then makes its own. A call that comes while a call with the same cut-off waits
    /// for its turn joins that call's run, so calls that come faster than runs complete build no queue. Runs take their turns in the order
    /// they were called, and a scheduled run starts only when no run has the turn.</para>
    /// <para>
    /// <b>Cancellation.</b> A caller's token ends that caller's wait, and the caller gets the cancellation. A run whose callers have all left
    /// before its turn came is dropped: it never started and has no result. One whose callers have all left after its turn came is cancelled,
    /// and ends as <see cref="FileRepoRunOutcome.Canceled"/> where its steps observe it. A caller who joined is never cancelled by another's token.
    /// </para>
    /// <para>
    /// <b>A repository that cannot be reached is an outcome,</b> <see cref="FileRepoRunOutcome.Unavailable"/>, and so is every other way a run
    /// ends. A run that is inside its steps when the instance is disposed ends as <see cref="FileRepoRunOutcome.Disposed"/>, and its callers get
    /// that result.</para>
    /// <para>
    /// <b>The removal rule gives the cut-off</b> (the plan's 7.4): a call without one, and a scheduled run, go by the rule of the instance. A call
    /// that names one where the rule is not the manual one throws, whether or not a policy is attached. Under the manual rule a call without a
    /// cut-off is a call with <see cref="RepoRunCutOff.None"/>, and joins one.</para>
    /// <para>
    /// <b>A call made from inside one of a run's own callbacks</b> (see <see cref="RepoOwner.IsInsideRunCallback"/>) throws, since the run waits
    /// for that callback and the call would wait for the run. So does one that is made from inside the question that a run asks the backup targets before its
    /// steps (see <see cref="RepoBackupTargets.IsInsideTargetQuestion"/>). A call from a handler of an event is an ordinary one: no handler runs inside a run.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A cut-off is given and the removal rule is not the manual one; or the call is made from inside
    /// one of a run's own callbacks, or from inside the question that a run asks the backup targets.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed, also when it was disposed while the call waited for its run's
    /// turn or while the run made sure of the lock.</exception>
    /// <exception cref="OperationCanceledException">The caller's token was cancelled.</exception>
    public async Task<FileRepoRunResult> RunAsync(RepoRunCutOff? cutOff, CancellationToken cancellationToken = default)
    {
        ThrowIfCutOffIsRefused(cutOff);

        if (_owner.IsInsideRunCallback)
        {
            throw new InvalidOperationException(
                "Housekeeping cannot be run from inside a callback of a housekeeping run, such as the callback of the removal rule or the resolver: the " +
                "run waits for the callback, so the call would wait for itself.");
        }

        if (_owner.BackupTargets.IsInsideTargetQuestion)
        {
            throw new InvalidOperationException(
                "Housekeeping cannot be run from inside the call of the backup target provider or of a backup target that a housekeeping run makes before its " +
                "steps: the run waits for that call, so the call would wait for itself.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_owner.IsDisposed)
            throw new ObjectDisposedException(RepoOwner.DisposedObjectName);

        if (_removalRule.TakesCutOff)
            cutOff ??= RepoRunCutOff.None;

        RunCall? call = null;
        bool hasTurn = false;

        lock (_turnSync)
        {
            foreach (var waiting in _waitingCalls)
            {
                if (waiting.CutOff == cutOff)
                {
                    call = waiting;
                    call.Callers++;

                    break;
                }
            }

            if (call is null)
            {
                call = new RunCall(cutOff, FileRepoRunTrigger.Called);

                if (_turn is null)
                {
                    _turn = call;
                    hasTurn = true;
                }
                else
                {
                    _waitingCalls.Add(call);
                }
            }
        }

        if (hasTurn)
            StartTurn(call);

        try
        {
            return await call.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Leave(call);
            throw;
        }
    }

    /// <summary>
    /// Makes a scheduled housekeeping run, with the cut-off that the removal rule gives, unless a run has the turn: a called run that is under way
    /// sets the next due time, and nothing is started (the plan's 7.7).
    /// </summary>
    /// <param name="place">The place that the scheduler gave the run, which it gives up once it is over and before its events are raised; or
    /// <see langword="null"/> for a run that the scheduler did not start.</param>
    /// <returns>The result of the run, or <see langword="null"/> if a run had the turn or the instance was disposed before the run entered its
    /// steps: no run started then, and nothing is kept or reported. A run that did not start because the instance does not hold the lock has a
    /// result, <see cref="FileRepoRunOutcome.NotOwner"/>.</returns>
    /// <remarks>
    /// A scheduled run never takes the lock and never starts a session: at its start, where it ends as <see cref="FileRepoRunOutcome.NotOwner"/>, and
    /// when one of its own ownership checks fails, where it ends as <see cref="FileRepoRunOutcome.OwnershipLost"/>. It is cancelled only by a dispose
    /// and by the end of its session. Calls that come while it has the turn wait for it.
    /// </remarks>
    public async Task<FileRepoRunResult?> TryRunScheduledAsync(RepoHousekeepingScheduler.Place? place = null)
    {
        var call = new RunCall(null, FileRepoRunTrigger.Scheduled) { Place = place };

        lock (_turnSync)
        {
            if (_turn is not null)
                return null;

            _turn = call;
        }

        return await TakeTurnAsync(call).ConfigureAwait(false);
    }

    // The turn of a called run runs by itself on the thread pool: no caller is inside it, so every caller can leave at any moment.
    private void StartTurn(RunCall call) => _ = Task.Run(() => TakeTurnAsync(call));

    // The turn of a run: the run before it has passed the turn on. Makes the run, records its result and passes the turn on, and only then raises
    // the events and hands the result to the callers, so that neither a handler nor a caller's continuation runs while the turn is held.
    private async Task<FileRepoRunResult?> TakeTurnAsync(RunCall call)
    {
        bool isDropped;

        lock (_turnSync)
        {
            // Every caller left before the turn came. The run never started.
            isDropped = call.Callers is 0;

            call.IsStarted = !isDropped;
            call.IsDone = isDropped;
        }

        if (isDropped)
        {
            OnTurnEndedWithoutRun();
            PassTurn(call);

            return null;
        }

        FileRepoRunResult? result = null;
        Exception? error = null;

        try
        {
            result = await MakeRunAsync(call).ConfigureAwait(false);

            if (result is not null)
            {
                // The place is given up before anything is raised, and before the result is kept, which says whether the run overran.
                if (call.Place is { } place)
                    result.Overran = place.Release();

                Record(result);
            }
        }
        catch (Exception ex)
        {
            // Nothing above throws by design. If something did, the callers are told rather than left waiting.
            error = ex;
            result = null;
        }
        finally
        {
            call.Place?.Release();

            lock (_turnSync)
                call.IsDone = true;

            PassTurn(call);
        }

        if (result is null)
        {
            OnTurnEndedWithoutRun();

            if (call.Trigger is FileRepoRunTrigger.Scheduled)
            {
                // Nobody waits for the completion of a scheduled run, so what was thrown comes out of the call that made it.
                if (error is not null)
                    ExceptionDispatchInfo.Throw(error);

                return null;
            }

            // Otherwise a called run that found the instance disposed before it entered its steps: its callers were waiting when the dispose came.
            call.Completion.TrySetException(error ?? new ObjectDisposedException(RepoOwner.DisposedObjectName));
            return null;
        }

        try
        {
            // The plan's 15.1 rule 6: the run has given up its exclusion and passed its turn on. What is queued is raised, with what its handlers
            // throw caught into the result, and then the event that reports the run. No handler's exception comes out of here, where nothing would
            // observe it. The callers are given the result only once the handlers have returned, since it lists what they threw.
            _owner.Events.RaiseRunCompleted(result);
        }
        finally
        {
            call.Completion.TrySetResult(result);
        }

        return result;
    }

    // Makes the run that has the turn: for a called run, makes sure of the lock first, and then the steps. It never throws: what a run comes to
    // is its outcome. It returns null for a run that finds the instance disposed before it entered its steps: such a run never started, and has
    // no result.
    private async ValueTask<FileRepoRunResult?> MakeRunAsync(RunCall call)
    {
        var result = new FileRepoRunResult(call.Trigger, _time.GetUtcNow());
        var token = call.CancellationToken;
        bool isCalled = call.Trigger is FileRepoRunTrigger.Called;
        long? stepsBegan = null;

        try
        {
            while (true)
            {
                if (isCalled)
                {
                    // Not inside the steps, so a take that starts a session can be made here: it waits for no run.
                    var taken = await _owner.TryEnsureLockAsync(token).ConfigureAwait(false);

                    if (taken.Status is RepoLockStatus.Disposed)
                        return null;

                    if (!taken.IsHeld)
                    {
                        result.Outcome = FileRepoRunOutcome.Unavailable;
                        result.Failure = taken.Status is RepoLockStatus.Failed && taken.Error is { } failure
                            ? failure
                            : new TimeoutException(AccessTimeoutMessage, taken.Error);

                        return result;
                    }
                }

                // Asked before the steps, since nothing inside them calls a target: a target that hangs holds up a run for no longer than the access wait, and
                // nothing that waits for the steps. No target is asked if each has its chain, or if the instance does not hold the lock.
                var highestRuns = await _owner.BackupTargets.AskHighestRunsAsync(token).ConfigureAwait(false);

                long began = _time.GetTimestamp();
                stepsBegan = began;

                var steps = await RunStepsAsync(call.CutOff, highestRuns, token).ConfigureAwait(false);
                stepsBegan = null;

                if (steps.Outcome is RepoRunStepsOutcome.RunInProgress)
                {
                    // An entry that was made without taking a turn: the reading of an enumeration's flags, which holds runs off while it reads, or a
                    // test of the steps. This one waits for it, as a call waits for any run that is inside its steps, and makes sure of the lock
                    // again.
                    await _owner.WaitForRunAsync().WaitAsync(token).ConfigureAwait(false);
                    continue;
                }

                if (steps is { Outcome: RepoRunStepsOutcome.Disposed, HasEntered: false })
                    return null;

                if (steps.HasEntered)
                    result.Duration = _time.GetElapsedTime(began);

                result.Steps = steps;
                result.Failure = steps.Error;
                result.Outcome = steps.Outcome switch
                {
                    RepoRunStepsOutcome.Completed => FileRepoRunOutcome.Completed,
                    RepoRunStepsOutcome.NotSealed => FileRepoRunOutcome.NotSealed,
                    RepoRunStepsOutcome.BackupNotConfigured => FileRepoRunOutcome.BackupNotConfigured,

                    // A called run has made sure of the lock, so the session ended between that and its entry.
                    RepoRunStepsOutcome.NotOwner => isCalled ? FileRepoRunOutcome.OwnershipLost : FileRepoRunOutcome.NotOwner,
                    RepoRunStepsOutcome.Disposed => FileRepoRunOutcome.Disposed,
                    RepoRunStepsOutcome.OwnershipLost => FileRepoRunOutcome.OwnershipLost,
                    RepoRunStepsOutcome.Canceled => FileRepoRunOutcome.Canceled,
                    _ => FileRepoRunOutcome.Failed,
                };

                return result;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Every caller left while the run made sure of the lock, or waited for a run that it did not take turns with.
            result.Outcome = FileRepoRunOutcome.Canceled;
            return result;
        }
        catch (Exception ex)
        {
            // What the steps do not expect comes out of them without their result: the run stopped where the exception came from, and what it
            // had done up to there is not counted. How long it was inside them is known.
            result.Outcome = FileRepoRunOutcome.Failed;
            result.Failure = ex;

            if (stepsBegan is { } began)
                result.Duration = _time.GetElapsedTime(began);

            return result;
        }
    }

    // Fills in what the instance knows rather than the run, and keeps the result as the last run. Made while the run has the turn, so results
    // are recorded in the order of their runs.
    private void Record(FileRepoRunResult result)
    {
        result.RepositoryId = _owner.RepositoryId;

        // What the steps saw first: a session start between their look and this one cannot make a run that stopped for a policy say there is none.
        result.HasBackupPolicy = result.Steps is { HasBackupPolicy: true } || _owner.HasBackupPolicy;

        result.Targets = _owner.BackupTargets.GetStatuses();
        (result.FilesReclaimed, result.ReclaimFailure) = _owner.BackupTargets.TakeReclaimed();

        result.ConsecutiveFailures = result.Outcome switch
        {
            FileRepoRunOutcome.Completed or FileRepoRunOutcome.NotSealed or FileRepoRunOutcome.BackupNotConfigured => _consecutiveFailures = 0,
            FileRepoRunOutcome.NotOwner or FileRepoRunOutcome.Disposed => _consecutiveFailures,
            _ => ++_consecutiveFailures,
        };

        result.StuckFileCount = _stuckGroups;
        result.OldestStuckRuns = _stuckSince.Count > 0 ? _deletionRuns - _oldestStuckSince + 1 : 0;

        result.LateCommitsFailed = _journal.TakeLateCommitsFailed();

        // A run that did not enter its steps has a steps result all the same, which says nothing about the resolution.
        result.ResolutionSkipped = _resolver is null
            ? ResolutionSkipReason.NoResolver
            : result.Steps is { HasEntered: true } entered ? entered.ResolutionSkipped : ResolutionSkipReason.NotReached;

        // The run's own count, or the last count of the instance if the run made none: that of a session start or of the run before it. A
        // session start that came after the run's steps does not replace what the run counted.
        if (result.Steps is { HasCountedLostFiles: true } counted)
        {
            result.LostFileCount = counted.LostFileCount;
            result.OldestLostFileAge = counted.LostFileCount > 0 ? counted.OldestLostFileAge : null;
        }
        else if (_owner.Events.TryGetLostFiles(out int lostFiles, out var oldestLostFileAge))
        {
            result.LostFileCount = lostFiles;
            result.OldestLostFileAge = lostFiles > 0 ? oldestLostFileAge : null;
        }

        if (_transactions is { } transactions)
        {
            // Read in this order, the exception is at least as new as the count. One that comes between the two reads is counted by the next
            // result and may be named by this one as well.
            int count = transactions.ClassifierFailureCount;
            var last = transactions.LastClassifierFailure;

            result.ClassifierFailureCount = count - _classifierFailuresCounted;
            result.LastClassifierFailure = result.ClassifierFailureCount > 0 ? last : null;

            _classifierFailuresCounted = count;
        }

        _resultDays.Clear();
        var work = _journal.GetRunWork(_resultDays);

        result.UnconsumedJournalLength = _journal.Session is null ? null : work.UnconsumedLength;
        result.DeletionDaysWaiting = _resultDays.Count;
        result.OldestDeletionDayWaiting = _resultDays.Count > 0 ? DateOnly.FromDateTime(_resultDays[0].Date) : null;

        // Each run works out when the next is due, and says so (the plan's 7.7).
        ScheduleNext(result, work, _resultDays);

        _resultDays.Clear();
        _lastRun = result;
    }

    // Passes the turn on to the first called run that waits for one, if any does.
    private void PassTurn(RunCall call)
    {
        RunCall? next = null;

        lock (_turnSync)
        {
            if (!ReferenceEquals(_turn, call))
                return;

            _turn = null;

            if (_waitingCalls.Count > 0)
            {
                next = _waitingCalls[0];
                _waitingCalls.RemoveAt(0);
                _turn = next;
            }
        }

        if (next is not null)
            StartTurn(next);
    }

    // A caller that gave up. The run is cancelled only when no caller is left that waits for it, and is dropped if its turn has not come.
    private void Leave(RunCall call)
    {
        lock (_turnSync)
        {
            if (--call.Callers > 0 || call.IsDone)
                return;

            if (!call.IsStarted)
            {
                _waitingCalls.Remove(call);
                return;
            }
        }

        call.Cancel();
    }

    // One run, with the callers that wait for it. The counts and flags are read and changed under the lock of the turns.
    private sealed class RunCall(RepoRunCutOff? cutOff, FileRepoRunTrigger trigger)
    {
        // A scheduled run has no callers and nothing that cancels it but a dispose and the end of its session, which its entry sees to.
        private readonly CancellationTokenSource? _cancellation = trigger is FileRepoRunTrigger.Called ? new() : null;

        // The cut-off that the callers gave, or null if the removal rule gives the run its cut-off.
        public RepoRunCutOff? CutOff { get; } = cutOff;

        public FileRepoRunTrigger Trigger { get; } = trigger;

        // The place that the scheduler gave a scheduled run, or null.
        public RepoHousekeepingScheduler.Place? Place { get; init; }

        public TaskCompletionSource<FileRepoRunResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken CancellationToken => _cancellation?.Token ?? default;

        // The number of callers that wait for the run.
        public int Callers { get; set; } = 1;

        // Whether the run's turn has come and it has started.
        public bool IsStarted { get; set; }

        // Whether the run is over, or was dropped.
        public bool IsDone { get; set; }

        // The callbacks of the token run on the thread pool, so that nothing of the run goes on inside the caller that left.
        public void Cancel() => _cancellation?.CancelAsync().ObserveFailure();
    }
}
