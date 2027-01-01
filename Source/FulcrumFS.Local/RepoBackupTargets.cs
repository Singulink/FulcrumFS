namespace FulcrumFS;

/// <summary>
/// The workers of the targets of the backup policy (the plan's 7.1 step 8, 7.8 and 9.3): what each target is asked to do and when, how far each one is, the gate
/// through which their work changes the repository, their status, and the waits for them. The owner has one (see <see cref="RepoOwner.BackupTargets"/>), and
/// <see cref="IBackupTargetWork"/> does what is done on a target. It also destroys what every target has (see <c>MakeReclaimAsync</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>A worker for each target</b> that the policy names, from the moment the policy is known: at a session start, or at the end of a call that sets it. It works
/// in passes, on the thread pool and in no caller's flow of execution. <b>There is never more than one pass for one target,</b> and none waits for that of
/// another target, so a target that hangs or fails holds up nothing but itself. One that was cancelled counts until it has returned, across sessions too,
/// because it holds the writer of its chain until then.</para>
/// <para>
/// <b>What starts a pass.</b> A run that has completed its steps (<see cref="StartWork"/>), for each target that has something to do; and a caller that waits,
/// for a target that is behind (<see cref="TryWaitAsync"/>). A run finds a target whose pass is under way busy and starts nothing for it: the next run does.
/// Two things are made up for without another run, because the run asked for them: a pass that had to wait for a cancelled one to return, and the change sets
/// of the runs that completed while a pass made a base. A pass applies up to the last run that has completed its steps, as it was when the pass began, and no
/// further.</para>
/// <para>
/// <b>A session.</b> Passes are made only between <see cref="OpenSession"/> and <see cref="EndSession"/>, which the owner calls where it comes to hold the lock
/// and where it forgets it. The end of a session cancels every pass and closes the gate for it, and waits for nothing; the session start that follows waits
/// until the gate is empty, and so does a dispose, for no longer than the access wait. <b>No pass is waited for,</b> since a call to a target can hang. In a new
/// session nothing starts before a run has completed its steps. How the last work on a target ended is kept from one session to the next, so a target that was
/// stopped stays stopped.</para>
/// <para>
/// <b>Calls of the host.</b> The provider and the targets are called with no lock held, inside no run and outside the gate. A wait for the targets that is made from
/// inside such a call would wait for itself, and is refused (<see cref="IsInsideTargetCall"/>). A dispose, an operation, a run and a change of the policy that are
/// made from there are not: none of them waits for a pass.</para>
/// <para>
/// <b>A target that is given up,</b> by its removal, a new chain or a detach (the plan's 9.1), goes through <see cref="CloseForAsync"/>: its pass is cancelled
/// and nothing of it writes in the repository any more. The chain gets no more backups and is closed where that can be done
/// (<see cref="CloseChainsAsync"/>), which waits for a cancelled pass to return first, since such a pass can still be creating the chain.</para>
/// <para>
/// <b>The reclaim</b> is made beside the passes. It looks at the chain of each target between two passes for that target, so the next one waits for that look to
/// return, as for a pass that was cancelled. The end of a session and a change of the policy cancel it, and wait for no more than what it has inside the gate.
/// </para>
/// <para>
/// <b>The lock</b> of this class is a leaf like the short locks of the owner, one of which may be held when it is taken. It is held for a few instructions, never
/// across I/O, a wait or a call out. <see cref="RepoOwner.PolicyLock"/> states the order of the locks, the gate among them.</para>
/// </remarks>
internal sealed partial class RepoBackupTargets
{
    private readonly RepoOwner _owner;
    private readonly TimeProvider _time;
    private readonly IBackupTargetWork? _work;

    // Guards everything below it.
    private readonly Lock _sync = new();

    // By target ID, for every ID that the instance has worked on: what is under way there, whatever has become of the target in the policy since.
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    // The passes that hold an entry of the gate. A pass that has ended is no longer in its slot, and is in here for as long as it has left an entry open.
    private readonly HashSet<BackupTargetPass> _passesInside = [];

    // Chains that get no more backups, from the moment they are noted until they are closed. In memory only: they are forgotten when the process ends.
    private readonly List<ChainToClose> _chainsToClose = [];

    // The workers in the order of the policy, which is by ID; empty without a policy.
    private List<Worker> _workers = [];
    private BackupPolicy? _policy;

    // The session that passes are made in, or null while there is none.
    private Session? _session;
    private bool _isDisposed;

    // The newest change set of the runs that have completed their steps in this session, or null if none has.
    private ChangeSetReference? _completed;
    private long _newestSealed;

    // Completed and replaced whenever something changes that a wait may be for. Null while nobody waits.
    private TaskCompletionSource? _changed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoBackupTargets"/> class.
    /// </summary>
    /// <param name="owner">The owner.</param>
    /// <param name="timeProvider">The clock of the instance.</param>
    /// <param name="work">What does the work on the targets, or <see langword="null"/> if there is nothing that does: no pass is made then, and no target is
    /// asked for anything.</param>
    /// <param name="chainCheck">What looks at the chains before anything is destroyed.</param>
    public RepoBackupTargets(RepoOwner owner, TimeProvider timeProvider, IBackupTargetWork? work, IBackupChainCheck chainCheck)
    {
        _owner = owner;
        _time = timeProvider;
        _work = work;
        _chainCheck = chainCheck;
    }

    /// <summary>
    /// Gets the highest number that a change set is known to have been sealed under, or zero if none is.
    /// </summary>
    public long NewestSealedRun
    {
        get {
            lock (_sync)
                return _newestSealed;
        }
    }

    /// <summary>
    /// Returns the change set that a chain is as of by the cursor of the target that has it, or <see langword="null"/> if no target of the policy goes on with
    /// that chain or its base has not completed.
    /// </summary>
    public ChangeSetReference? GetAsOf(Guid chainId)
    {
        lock (_sync)
            return _workers.Find(w => w.Position.Cursor?.ChainId == chainId)?.Position.Cursor!.AsOf;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the first full backup of a target goes to the chain and is not recorded as complete in the repository.
    /// </summary>
    public bool IsBaseUnderWay(Guid chainId)
    {
        lock (_sync)
            return _workers.Exists(w => w.Position.Cursor is null && w.Position.Base?.ChainId == chainId);
    }

    /// <summary>
    /// Gets a value indicating whether a run should make its step 8 although it has consumed nothing: a target is behind, its base is under way, its last pass
    /// did not succeed, it may lack the values of the policy, or a chain is left to be closed, which stays a reason for as long as it cannot be; or every target
    /// has something that is still to be reclaimed. A target that has no chain is not a reason: a run that starts its base seals (see
    /// <see cref="AskHighestRunsAsync"/>). Without a policy only the chains that are left to be closed are one, as a detach leaves them.
    /// </summary>
    public bool IsWorkDue
    {
        get {
            lock (_sync)
                return IsWorkDueLocked;
        }
    }

    /// <summary>
    /// Gets a value indicating whether a scheduled run should follow within an interval on account of the targets: there is work that a run starts (see
    /// <see cref="IsWorkDue"/>), or a target has no chain yet, because it did not answer or because the pass that starts its base has not got that far. One
    /// that was refused for the number that it holds is no reason: it is asked again by the runs that are made for something else. A reclaim that is under way is
    /// one as well: the run that has started it does not learn how it ends, and it can leave what the next run is to try again.
    /// </summary>
    public bool IsRunDue
    {
        get {
            lock (_sync)
            {
                return IsWorkDueLocked || _reclaim is { IsRevoked: false } ||
                    (CanWorkLocked && _workers.Any(w => w.Position.HasNoChain && !w.IsNumberRefused));
            }
        }
    }

    internal BackupDirectory Directory => _owner.Layout.Backup;

    internal Guid RepositoryId => _owner.RepositoryId;

    internal TimeSpan AccessWait => _owner.AccessWait;

    internal TimeProvider Time => _time;

    private bool CanWorkLocked => _session is not null && _work is not null && _owner.BackupServices is not null;

    private bool IsWorkDueLocked => CanWorkLocked &&
        (_chainsToClose.Count > 0 || IsReclaimDueLocked || _workers.Exists(w => w.IsWorkDue(_newestSealed)));

    // The life of a session

    /// <summary>
    /// Lets passes be made. The owner calls this inside the hold of its state lock in which it comes to hold the repository lock.
    /// </summary>
    public void OpenSession()
    {
        lock (_sync)
        {
            if (_isDisposed)
                return;

            _session = new Session();
            _completed = null;
        }
    }

    /// <summary>
    /// Ends the session: cancels every pass and closes the gate to it, and ends every wait. It waits for nothing. The owner calls this inside the hold of its state
    /// lock in which it forgets that it holds the repository lock.
    /// </summary>
    public void EndSession()
    {
        lock (_sync)
            EndSessionLocked();
    }

    /// <summary>
    /// Ends the session for good (see <see cref="EndSession"/>). The owner calls this inside the hold of its state lock in which it is marked as disposed.
    /// </summary>
    public void NoteDisposed()
    {
        lock (_sync)
        {
            _isDisposed = true;
            EndSessionLocked();
        }
    }

    /// <summary>
    /// Returns once no pass and no reclaim of a session that has ended is inside the gate. A session start waits with this without a bound, as it waits for a run, and a dispose for
    /// no longer than the access wait.
    /// </summary>
    public Task WaitUntilGateIsEmptyAsync(CancellationToken cancellationToken) => WaitUntilOutsideAsync(_ => true, cancellationToken);

    private void EndSessionLocked()
    {
        _session?.Cancel();
        _session = null;
        _completed = null;
        RevokeReclaimLocked();

        foreach (var slot in _slots.Values)
        {
            slot.Pass?.Revoke();
            slot.Question?.Abandon();
        }

        foreach (var worker in _workers)
            worker.IsPassPending = false;

        NoteSequenceFile(0);
        NotifyLocked();
    }

    // The policy

    /// <summary>
    /// Reads what a session start needs of the backup directory, for <see cref="SetPolicy"/>: how far each target is, and the highest number in use.
    /// </summary>
    public static LoadedState Load(BackupDirectory directory, BackupPolicy policy)
    {
        var positions = policy.Targets.ToDictionary(t => t.Id, t => BackupTargetPosition.Read(directory, t), StringComparer.Ordinal);
        long newest = 0;

        foreach (var position in positions.Values)
            newest = Math.Max(newest, Math.Max(position.Cursor?.AsOf.Run ?? 0, position.Base?.Run.Run ?? 0));

        // A change set stays until every target has it, so a target that is behind is seen to be from the names alone. The last number is only needed where all
        // of them have gone. Neither has to be there, and one that cannot be read is found by the run that seals next.
        try
        {
            newest = Math.Max(newest, ReadRunOfSequenceFile(directory));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
        }

        try
        {
            newest = Math.Max(newest, ReadNewestChangeSetRun(directory));
        }
        catch (IOException)
        {
        }

        return new(positions, newest);
    }

    /// <summary>
    /// Reads the highest number that <c>backup/seq</c> or a change set names, or zero if there is neither. Unlike <see cref="Load"/> it does not pass over what
    /// cannot be read, for a caller to whom too low a number would say that a chain has everything.
    /// </summary>
    /// <exception cref="IOException">The file or the directory could not be read.</exception>
    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    /// <exception cref="NotSupportedException">A newer version of the library wrote the file.</exception>
    public static long ReadNewestSealedRun(BackupDirectory directory)
    {
        return Math.Max(ReadRunOfSequenceFile(directory), ReadNewestChangeSetRun(directory));
    }

    private static long ReadRunOfSequenceFile(BackupDirectory directory)
    {
        byte[] content;

        try
        {
            content = BackupKeyFile.Read(directory.SequenceFile);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }

        var result = BackupSequenceFile.Parse(content);

        if (result.File is { } sequence)
            return sequence.Last.Run;

        string message = $"The number of the last change set cannot be read from '{directory.SequenceFile.PathDisplay}': {result.Problem}";
        throw result.Status is BackupFileReadStatus.NotSupported ? new NotSupportedException(message) : new InvalidDataException(message);
    }

    private static long ReadNewestChangeSetRun(BackupDirectory directory)
    {
        long newest = 0;

        foreach (var file in directory.ChangesDirectory.GetChildFiles())
        {
            if (BackupRunFileName.TryParse(file.Name, out var name) && name.Kind is BackupRunFileKind.ChangeSet)
                newest = Math.Max(newest, name.Run);
        }

        return newest;
    }

    /// <summary>
    /// Goes by another policy: a target that it names and the one before it did not gets a worker, and one that it does not name, or names with other content, has
    /// none any more, and its pass is cancelled. A target that stays goes on with what it does, and gets the values of the policy at its next pass.
    /// </summary>
    /// <param name="policy">The policy, or <see langword="null"/> for none.</param>
    /// <param name="loaded">What a session start has read, which replaces what the workers know of the chains (see <see cref="Worker.Load"/>); or
    /// <see langword="null"/> for a change of the policy, at which a target that is added has no chain.</param>
    /// <remarks>
    /// It is called where the owner sets the policy that it knows. A change that removes a target has closed the gate for it before (see
    /// <see cref="CloseForAsync"/>).
    /// </remarks>
    public void SetPolicy(BackupPolicy? policy, LoadedState? loaded)
    {
        lock (_sync)
        {
            var before = _workers;
            bool areValuesSame = policy is not null && _policy is not null && HaveSameValues(policy, _policy);

            _policy = policy;
            _workers = [];

            // The gate may be another one now, whose chains no reclaim has looked at. What a session start loads was left by whoever had the repository before.
            RevokeReclaimLocked();
            _isReclaimDue = true;

            if (policy is null)
            {
                _changeSetsSeen.Clear();
                (_reportedRetained, _reclaimFailure, _chainInUseSince) = ([], null, null);
            }

            foreach (var target in policy?.Targets ?? [])
            {
                var worker = before.Find(w => w.Target == target);

                if (worker is null)
                    worker = new Worker(target, GetSlotLocked(target.Id));
                else if (!areValuesSame)
                    worker.IsVisitDue = true;

                if (loaded is not null)
                    worker.Load(loaded.Positions.GetValueOrDefault(target.Id) ?? BackupTargetPosition.None);

                _workers.Add(worker);
            }

            foreach (var removed in before.Where(w => !_workers.Contains(w)))
            {
                removed.Slot.Pass?.Revoke();
                removed.Slot.Question?.Abandon();
            }

            if (loaded is not null)
            {
                _newestSealed = loaded.NewestSealedRun;

                // Of a session that has ended. The first run of this one reads the carry, and notes the reported deletions again.
                _changeSetsSeen.Clear();
                _reportedRetained = [];
            }

            NotifyLocked();
        }
    }

    /// <summary>
    /// Cancels the passes of the targets that a change of the policy takes away, closes the gate to them, and waits for what is inside, so that no cursor and no
    /// base file is written for them once their files are removed. A new chain for a target does the same for that target, and a detach for all of them (the
    /// plan's 9.1).
    /// </summary>
    /// <param name="targetIds">The IDs of the targets. For none this does nothing.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>What keeps passes for those targets from being started. It is disposed once the policy is changed, or the change has failed: a target that is
    /// still in the policy then goes on where it was cancelled.</returns>
    /// <remarks>
    /// It is called inside the entry of a run and before <see cref="RepoOwner.PolicyLock"/> is asked for. It does not wait for a pass to return.
    /// </remarks>
    /// <exception cref="TimeoutException">Something stayed inside the gate for longer than the usual access wait.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async ValueTask<Closing> CloseForAsync(IReadOnlyCollection<string> targetIds, CancellationToken cancellationToken)
    {
        var workers = new List<Worker>();
        var closing = new Closing(this, workers);

        if (targetIds.Count is 0)
            return closing;

        lock (_sync)
        {
            workers.AddRange(_workers.Where(w => targetIds.Contains(w.Target.Id)));
            RevokeReclaimLocked();

            foreach (var worker in workers)
            {
                worker.IsHeld = true;
                worker.Slot.Question?.Abandon();

                if (worker.Slot.Pass is { IsRevoked: false } pass)
                {
                    pass.Revoke();
                    worker.IsPassPending = true;
                }
            }

            NotifyLocked();
        }

        try
        {
            await WaitUntilOutsideAsync(pass => workers.Any(w => w.Target.Id == pass.TargetId), cancellationToken)
                .WaitAsync(AccessWait, cancellationToken).ConfigureAwait(false);

            return closing;
        }
        catch
        {
            closing.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Goes by a target that has no chain any more, once its files are gone and while the gate is closed to it (see <see cref="CloseForAsync"/>). How the last
    /// work on it ended is forgotten, and a pass of the chain before that has not returned yet says nothing about the target any more. The next run starts the
    /// base of its new chain.
    /// </summary>
    public void StartNewChain(string targetId)
    {
        lock (_sync)
        {
            _workers.Find(w => w.Target.Id == targetId)?.ForgetChain();
            NotifyLocked();
        }
    }

    /// <summary>
    /// Goes by how far a target is, as it was read again while the gate was closed to it, after its files could not all be removed.
    /// </summary>
    public void ReloadPosition(string targetId, BackupTargetPosition position)
    {
        lock (_sync)
        {
            _workers.Find(w => w.Target.Id == targetId)?.Load(position);
            NotifyLocked();
        }
    }

    private void Reopen(List<Worker> workers)
    {
        lock (_sync)
        {
            foreach (var worker in workers)
            {
                worker.IsHeld = false;
                StartPendingLocked(worker);
            }

            TryStartReclaimLocked();
            NotifyLocked();
        }
    }

    private static bool HaveSameValues(BackupPolicy a, BackupPolicy b)
    {
        return (a.Retention, a.TimeValidation, a.AllowedClockOffset) == (b.Retention, b.TimeValidation, b.AllowedClockOffset);
    }

    // The passes

    /// <summary>
    /// Notes that a run has sealed a change set, as soon as it is in its place. No pass applies it until <see cref="StartWork"/> says that the run has completed its
    /// steps.
    /// </summary>
    public void NoteSealed(ChangeSetReference changeSet)
    {
        lock (_sync)
        {
            _newestSealed = Math.Max(_newestSealed, changeSet.Run);
            _changeSetsSeen.Add(changeSet.Run);
        }
    }

    /// <summary>
    /// Makes step 8 of a run: starts a pass for every target that has something to do or whose base the run starts, unless one is under way, tries to close the
    /// chains that are still to be closed, and starts a reclaim if one is due and no pass is started, whose end would do that. It waits for nothing.
    /// <see cref="RepoOwner.StartTargetWork"/> says how a run calls it.
    /// </summary>
    /// <param name="newest">The newest change set that is sealed, which is the run's own if it sealed one.</param>
    /// <param name="basesStarted">The targets whose base the run starts, for each of which it knew the highest number (see <see cref="AskHighestRunsAsync"/>).
    /// </param>
    public void StartWork(ChangeSetReference newest, IReadOnlyCollection<string> basesStarted)
    {
        lock (_sync)
        {
            if (!CanWorkLocked)
                return;

            _completed = newest;
            _workStarts++;

            // The run knows the last one: it has read the repository, or this session has sealed it. What a session start took from a name alone can have been a
            // file that the repository did not write and that is gone since, and must not keep every target behind.
            _newestSealed = newest.Run;

            bool startsPass = false;

            foreach (var worker in _workers)
            {
                bool startsBase = worker.NeedsBase && basesStarted.Contains(worker.Target.Id);

                // Each target by itself: what one lacks, or a chain that cannot be closed, costs no other a request.
                if (startsBase || worker.IsWorkDue(_newestSealed))
                {
                    if (CanStartLocked(worker))
                    {
                        StartLocked(worker, startsBase);
                        startsPass = true;
                    }
                    else if (worker.IsHeld || worker.Slot.Pass is null or { IsRevoked: true })
                    {
                        worker.IsPassPending = true;
                    }
                }
            }

            // A pass that ends starts the reclaim, which then goes by what the pass has brought. Where no target has anything to do, no pass does.
            if (!startsPass)
                TryStartReclaimLocked();

            StartClosingLocked();
            NotifyLocked();
        }
    }

    // MUST BE CALLED WITHIN THE LOCK, where the worker can start (see CanStartLocked) and a run has completed its steps.
    private void StartLocked(Worker worker, bool startsBase)
    {
        var pass = new BackupTargetPass(this, worker.Target, _policy!, _completed!.Value, startsBase, worker.Position.Cursor is not null);

        worker.Slot.Pass = pass;
        worker.IsPassPending = false;

        _ = RunDetachedAsync(() => MakePassAsync(worker, pass));
    }

    private void StartPendingLocked(Worker worker)
    {
        if (worker.IsPassPending && CanWorkLocked && _completed is not null && CanStartLocked(worker) && !worker.Position.HasNoChain && _workers.Contains(worker))
            StartLocked(worker, startsBase: false);
    }

    // One pass, from the look at the files of the target to its end. It never throws.
    private async Task MakePassAsync(Worker worker, BackupTargetPass pass)
    {
        var end = PassEnd.Failed;
        Exception? failure = null;

        try
        {
            // Files that could not be read when the session started are looked at again first: without them nothing is known of the chain.
            if (pass.Position.Problem is not null)
            {
                var position = BackupTargetPosition.Read(Directory, pass.Target);
                _owner.StepHook?.Invoke(RepoOwnerStep.TargetPositionRead);

                // On a volume that has gone away, files that are there look missing. The check, made after they were read, ends the session then.
                if (!_owner.ConfirmOwnership() || !TrySetPosition(pass, position))
                    throw new OperationCanceledException(pass.CancellationToken);

                ThrowIfNotRead(position);

                if (position.HasNoChain)
                    throw new IOException("The files that say how far the backup target is are gone. The next housekeeping run starts a new chain.");
            }

            if (pass.BeganWithoutCursor)
                NoteChainsOfOtherContent(pass);

            bool isProvided = await CallAsync(
                pass.TargetId, TargetCallKind.Pass, (target, _) => _work!.MakePassAsync(target, pass, pass.CancellationToken), pass.CancellationToken)
                .ConfigureAwait(false);

            end = isProvided ? PassEnd.Completed : PassEnd.NotProvided;
        }
        catch (BackupTargetStoppedException ex)
        {
            (end, failure) = (PassEnd.Stopped, ex);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        lock (_sync)
        {
            var slot = worker.Slot;
            slot.Pass = null;

            // A pass that was cancelled says nothing about its target but that it has found the chain wrong, which a later one may not get to look at. If only
            // what cancelled it made the chain look so, the next pass that completes says that.
            if (pass.IsRevoked)
            {
                if (end is PassEnd.Stopped && !pass.IsOfFormerChain)
                    worker.End(end, failure);
            }
            else
            {
                if (end is PassEnd.Completed && !worker.IsUpTo(pass.Through.Run))
                {
                    end = PassEnd.Failed;
                    failure = new InvalidOperationException("The work on the backup target ended before the target had every change set of the pass.");
                }

                worker.End(end, failure, pass);
                pass.HasAnswered = true;

                if (end is PassEnd.Completed)
                {
                    if (HaveSameValues(pass.Policy, _policy!))
                        worker.IsVisitDue = false;

                    // The runs that completed while the base was made found the target busy, and the base is not complete without them (the plan's 10.3).
                    if (pass.BeganWithoutCursor && _completed is { } completed && !worker.IsUpTo(completed.Run))
                        worker.IsPassPending = true;
                }
            }

            // A pass that has completed has found the chain in order. After any other, a reclaim that has looked at the chain before looks again.
            if (pass.IsRevoked || end is not PassEnd.Completed)
                _reclaim?.CheckedAt.Remove(worker);

            pass.End();

            // The target may have another worker by now, which waited for this pass to return.
            if (_workers.Find(w => w.Slot == slot) is { } current)
                StartPendingLocked(current);

            TryStartReclaimLocked();
            NotifyLocked();
        }
    }

    // A pass that makes a base replaces the files of its target. Those that are left of the target that had the ID before, with other content, go with that if
    // a session start could not delete them (see RepoOwner.RemoveTargetLeftoversAsync), and nothing else names their chain. They are read inside the gate, so
    // that they are never the files that another owner of the repository has written since.
    private void NoteChainsOfOtherContent(BackupTargetPass pass)
    {
        using var entry = pass.EnterGate();

        foreach (var content in Enum.GetValues<BackupTargetContent>())
        {
            if (content == pass.Target.Content)
                continue;

            var left = BackupTargetPosition.Read(Directory, pass.Target with { Content = content });
            ThrowIfNotRead(left);

            if (left.Cursor is { } cursor)
                CloseAtNextRun([new(pass.TargetId, cursor.ChainId)]);

            if (left.Base is { } begun)
                CloseAtNextRun([new(pass.TargetId, begun.ChainId)]);
        }
    }

    private static void ThrowIfNotRead(BackupTargetPosition position)
    {
        if (position.Problem is { } problem)
            throw problem is IOException ? problem : new BackupTargetStoppedException(problem.Message, problem);
    }

    private Slot GetSlotLocked(string targetId)
    {
        if (!_slots.TryGetValue(targetId, out var slot))
            _slots.Add(targetId, slot = new Slot());

        return slot;
    }

    private void NotifyLocked()
    {
        _changed?.TrySetResult();
        _changed = null;
    }

    private Task GetChangedLocked() => (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    // Runs something on the thread pool in a flow of execution of its own, so that nothing of the caller's flow is seen in it: a caller inside a callback of a run
    // would otherwise make everything that the pass calls look as if it were inside that callback.
    private static Task RunDetachedAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadPool.UnsafeQueueUserWorkItem(static s => _ = RunAsync(s.action, s.completion), (action, completion), preferLocal: false);

        return completion.Task;

        static async Task RunAsync(Func<Task> action, TaskCompletionSource completion)
        {
            try
            {
                await action().ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }
    }

    /// <summary>
    /// What a session start has read of the backup directory (see <see cref="Load"/>).
    /// </summary>
    /// <param name="Positions">How far each target is, by its ID.</param>
    /// <param name="NewestSealedRun">The highest number that is in use, or zero.</param>
    internal sealed record LoadedState(IReadOnlyDictionary<string, BackupTargetPosition> Positions, long NewestSealedRun);

    /// <summary>
    /// Keeps passes for targets that a change takes away from being started (see <see cref="CloseForAsync"/>).
    /// </summary>
    internal sealed class Closing : IDisposable
    {
        private readonly RepoBackupTargets _targets;
        private readonly List<Worker> _workers;

        internal Closing(RepoBackupTargets targets, List<Worker> workers)
        {
            _targets = targets;
            _workers = workers;
        }

        /// <summary>
        /// Lets passes be started again for the targets that are still in the policy.
        /// </summary>
        public void Dispose()
        {
            if (_workers.Count > 0)
                _targets.Reopen(_workers);
        }
    }

    // A chain that gets no more backups and is to be closed.
    private sealed class ChainToClose(BackupChainLeftOpen chain)
    {
        // With what the last attempt failed with.
        public BackupChainLeftOpen Chain { get; private set; } = chain;

        // The attempt that is under way, or null. One that was given up counts until it has returned, so that no number of calls piles up on a target that
        // hangs.
        public Task? Attempt { get; set; }

        public void NoteFailure(Exception failure) => Chain = new BackupChainLeftOpen(Chain.TargetId, Chain.ChainId, failure);
    }

    // How the last pass of a target, or the last question to it, ended.
    internal enum PassEnd
    {
        // There was none, or a question was answered.
        None,
        Completed,
        NotProvided,
        Stopped,
        Failed,
    }

    // A session of the workers. Its token ends what a run started beside the passes.
    private sealed class Session
    {
        private readonly CancellationTokenSource _cancellation = new();

        public CancellationToken CancellationToken => _cancellation.Token;

        public void Cancel() => _cancellation.CancelAsync().ObserveFailure();
    }

    // What is under way on the target of one ID. It is kept when the policy drops the target, so that a target that is added again under the ID waits for what
    // the one before still has under way.
    internal sealed class Slot
    {
        public BackupTargetPass? Pass { get; set; }

        public Question? Question { get; set; }

        // The look of a reclaim at the chain of the target, which holds the writer of the chain until that call has returned; or null.
        public ChainCheck? Check { get; set; }
    }

    // One look at a chain, and when it began by the monotonic clock.
    internal sealed record ChainCheck(long BeganTimestamp);

    // One target of the policy.
    internal sealed class Worker(BackupPolicyTarget target, Slot slot)
    {
        public BackupPolicyTarget Target { get; } = target;

        public Slot Slot { get; } = slot;

        // The chain that the target had when its files could last be read, or null for none.
        private Guid? _chainId;

        // The pass that was in the slot when the target was last noted as stopped, whose end does not take the stop back.
        private BackupTargetPass? _stoppedDuring;

        public BackupTargetPosition Position
        {
            get;
            set {
                field = value;

                if (value.Problem is null)
                    _chainId = GetChainId(value);
            }
        } = BackupTargetPosition.None;

        public BackupChainReport? Report { get; set; }

        public DateTimeOffset? LastAppliedAt { get; set; }

        public PassEnd LastEnd { get; private set; }

        public Exception? Failure { get; private set; }

        // Whether the chain may lack the values of the policy: they have changed, or the session has not visited the target yet, so that a change just before a
        // restart is not forgotten.
        public bool IsVisitDue { get; set; } = true;

        // Whether a pass is to start once nothing keeps it from starting.
        public bool IsPassPending { get; set; }

        // Whether a change of the policy is taking the target away.
        public bool IsHeld { get; set; }

        // Whether the target gets no base because of the number that it answered to the last question.
        public bool IsNumberRefused { get; set; }

        // The chains of the repository that were open on the target when it was asked before its base.
        public IReadOnlyList<BackupChainInfo> OtherOpenChains { get; set; } = [];

        // A stop stands until a pass has completed that began after it was noted: a failure to reach the target says nothing about its chain, and a pass that
        // was under way may have looked at the chain before.
        public bool IsStopped => LastEnd is PassEnd.Stopped;

        public bool CanStart => !IsHeld && Slot.Check is null && Slot.Pass is null;

        public bool NeedsBase => Position.HasNoChain && CanStart;

        public bool IsUpTo(long run) => Position.Cursor is { } cursor && cursor.AsOf.Run >= run;

        // Whether a run is to start a pass for the target although it does not start its base.
        public bool IsWorkDue(long newestSealed)
        {
            return !Position.HasNoChain && (IsVisitDue || LastEnd is not PassEnd.Completed || Position.Base is not null || !IsUpTo(newestSealed));
        }

        // Takes what a session start has read. How the last work ended is kept, a stop above all, unless the files say that the target has another chain or
        // none any more. Files that cannot be read do not say that.
        public void Load(BackupTargetPosition position)
        {
            if (position.Problem is null && (position.HasNoChain ? !Position.HasNoChain : _chainId is { } chainId && chainId != GetChainId(position)))
            {
                (LastEnd, Failure, _stoppedDuring) = (PassEnd.None, null, null);

                if (Slot.Pass is { } pass)
                    pass.IsOfFormerChain = true;
            }

            Position = position;
            Report = null;
            IsVisitDue = true;
            IsNumberRefused = false;

            if (position.Problem is { } problem)
                End(problem is IOException ? PassEnd.Failed : PassEnd.Stopped, problem);
        }

        // The target has given its chain up. Whatever is still under way for that chain, or was cancelled with it, is not the new one's.
        public void ForgetChain()
        {
            if (Slot.Pass is { } pass)
                pass.IsOfFormerChain = true;

            (LastEnd, Failure, _stoppedDuring) = (PassEnd.None, null, null);
            IsPassPending = false;
            OtherOpenChains = [];

            Load(BackupTargetPosition.None);
        }

        // Notes how a pass, which is given if it is one, a question or a check has ended.
        public void End(PassEnd end, Exception? failure, BackupTargetPass? pass = null)
        {
            if (IsStopped && end is not PassEnd.Stopped && (end is not PassEnd.Completed || ReferenceEquals(pass, _stoppedDuring)))
                return;

            LastEnd = end;
            Failure = failure;
            _stoppedDuring = end is PassEnd.Stopped ? Slot.Pass : null;
        }

        private static Guid? GetChainId(BackupTargetPosition position) => position.Cursor?.ChainId ?? position.Base?.ChainId;
    }
}
