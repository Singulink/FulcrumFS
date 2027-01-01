using System.Runtime.ExceptionServices;

namespace FulcrumFS;

/// <summary>
/// A point in a reclaim at which a test may observe it, run something as a concurrent operation would, or throw from
/// <see cref="RepoBackupTargets.ReclaimHook"/> to leave exactly what a crash at that point leaves. The hook is never set in production use. The hook for a move
/// that is about to be made is that of the groups (<see cref="RepoGroups.MovingRetainedHook"/>).
/// </summary>
internal enum BackupReclaimStep
{
    /// <summary>
    /// The change sets have been listed. No target has been called yet.
    /// </summary>
    Listed,

    /// <summary>
    /// Every chain was found to match its cursor. Nothing has been destroyed yet.
    /// </summary>
    Checked,

    /// <summary>
    /// A group has been moved into the working directory and has not been deleted there yet. The lock of the file has been given back, and the reclaim is still
    /// inside the gate.
    /// </summary>
    GroupMoved,

    /// <summary>
    /// A group has been deleted from the working directory, as far as it could be, outside the gate.
    /// </summary>
    GroupDestroyed,

    /// <summary>
    /// None of the deleted groups of a change set is left in the retained directory, and the change set is about to be deleted, inside the gate.
    /// </summary>
    ChangeSetDeleting,

    /// <summary>
    /// A change set has been deleted.
    /// </summary>
    ChangeSetDeleted,
}

/// <content>
/// The reclaim (the plan's 9.3): the destruction of the deleted groups, and of the change sets that report them, once every target has them.
/// </content>
/// <remarks>
/// <para>
/// <b>When.</b> A reclaim is made beside the passes and never inside one, and there is never more than one. What makes one due is a cursor that moved, a group that
/// a run could move only now, and whatever an earlier one had to leave. It starts where a pass has ended, or by a run that starts no pass, since no target
/// has anything to do. A reclaim that is due is itself a reason for a run (see <see cref="IsWorkDue"/>), so what it had to leave is tried again.</para>
/// <para>
/// <b>What it does,</b> in this order:</para>
/// <list type="number">
/// <item>It lists the change sets up to the one that the gate names (see <see cref="ReadGate"/>), and looks at the reported deletions that the last run handed
/// over. If there is nothing to destroy, it calls no target.</item>
/// <item>It compares every cursor with the repository's own change sets, and each change set with the one after it, which names it (see
/// <c>FindForeignChangeSet</c>). If one is of another history, nothing is destroyed.</item>
/// <item>It has the chain of every target compared with its cursor (see <see cref="IBackupChainCheck"/>), side by side. The check holds the writer of the chain, so
/// it waits for the pass that is under way for its target, and the next pass for that target waits for the check. A chain that does not match stops its target,
/// which closes the gate; one that is in use by somebody else, or cannot be looked at, ends the reclaim. Nothing is destroyed in either case.</item>
/// <item>For each change set, from the oldest on: it moves the group of each of its <c>D</c> lines out of the retained directory by one rename into the working
/// directory, and deletes it there. Then it deletes the change set, unless one of the groups is still in the retained directory, or
/// <c>backup/seq</c> names an earlier one (see <see cref="IsSequenceFileUpTo"/>). The next run writes that file, and a reclaim follows it.</item>
/// <item>For each of the reported deletions (a <c>Q</c> line of the carry, the plan's 7.3), whose change set is gone as a rule, it destroys the group in the same
/// way. The next run that cuts finds the group gone and drops the line.</item>
/// </list>
/// <para>
/// <b>Nothing is destroyed unless every chain was found in order by a check that began less than one access wait (<see cref="RepoOwner.AccessWait"/>) before the
/// destruction begins.</b> A chain that nothing here works on can be changed by something else at any time, as by a volume that is set back, and a pass that is
/// under way says nothing of it. So the checks are made in rounds (see <c>ReclaimRound</c>). In the first two no target waits for another: one that has been
/// checked goes on with its passes. If the passes keep the checks too far apart even so, all targets are checked together once, for which the next passes are
/// held back for no longer than <see cref="LongestHold"/>. A target that takes longer than the access wait to answer after the first round ends the reclaim.
/// The chains are not checked again once the destruction has begun: all of it goes by those checks, however long it takes, and by the gate.</para>
/// <para>
/// <b>While a target makes its base,</b> it has no cursor, so the gate is closed and nothing is destroyed for any target, however often the base is made again. The
/// base relies on that for the groups that it still has to copy from the retained directory. So a pass that makes a base is never held back for a check, and
/// holds back no other. What such a pass applies after it has written the cursor is work like any other.</para>
/// <para>
/// <b>Each group and each change set is destroyed inside an entry of the gate of its own,</b> in which ownership is confirmed and the gate is read again:
/// <see cref="ReadGate"/> alone says what may go. The lock of the file is only tried in there, and waited for outside. It orders the move against the listing
/// that an apply makes of the group, so that a copy never sees a part of one. What was moved is deleted outside the gate, since the move has decided everything.
/// </para>
/// <para>
/// <b>That a target has a file</b> means that its chain is as of the change set, or of a later one: the check reads <c>chain.info</c> and none of the files. A chain
/// of which something else has deleted files passes it. To look at the files of a chain is a task of its own. A file that no backup can hold, because of its
/// extension, was left out and reported (<see cref="RepoCorruptionKind.FileNotBackedUp"/>), and goes like any other once it is deleted.</para>
/// <para>
/// <b>An interruption anywhere loses nothing.</b> A group is in the retained directory, whole, or it is gone from it; what is in the working directory is removed
/// by the next run or session start. A change set is there until none of its groups is, so whatever is left is found by it again, and a group that a line names
/// and that is not there is passed over.</para>
/// <para>
/// <b>A target that hangs</b> holds the reclaim up for as long as the policy names it, since nothing may go without it, and both its status and the results say so.
/// A reclaim that is cancelled, by a change of the policy or the end of the session, makes way for the next at once, whether or not its calls have returned.
/// </para>
/// <para>
/// <b>A group in the retained directory that no change set and no reported deletion names is left alone,</b> however far the targets are: a run that was stopped
/// before its seal has moved it, and the next run reports it; or the change set that named it was lost or damaged. What is lost of <c>backup/changes/</c>
/// therefore costs space and no file. Only what is noticed on the way is reported (see <see cref="TakeReclaimed"/>): a change set that cannot be read, and one
/// that was there in this session and is gone. Neither makes a run due, since no run can mend it. The two cases can be told apart by a sweep, which is not built:
/// after a run that cut and completed, everything that belongs in the retained directory is named by a change set that is there or by a <c>P</c> or a <c>Q</c>
/// line of the carry.</para>
/// </remarks>
internal sealed partial class RepoBackupTargets
{
    private readonly IBackupChainCheck _chainCheck;

    // The reclaim that is under way, one of a session that has ended included until it has returned.
    private Reclaim? _reclaim;

    // Whether something may be there to destroy that no reclaim has looked at, or that one had to leave.
    private bool _isReclaimDue;

    // The deletions that a run reported earlier and whose group only a later one could move to the retained directory, each with the number of the run that
    // reported it, as the last run that cut found them.
    private IReadOnlyList<ReportedDeletion> _reportedRetained = [];

    // The numbers of the change sets that were seen in this session, or sealed in it, and that no reclaim has deleted.
    private readonly SortedSet<long> _changeSetsSeen = [];

    // What was destroyed since a result took the count, and what the last reclaim failed with.
    private long _filesReclaimed;
    private Exception? _reclaimFailure;

    // The number of times that a run has started the work on the targets, and what it was when the reclaims began to find a chain in use by somebody else.
    private long _workStarts;
    private long? _chainInUseSince;

    /// <summary>
    /// The run in a row from which on it is reported that somebody else uses a chain and keeps everything from being destroyed.
    /// </summary>
    internal const int RunsUntilChainInUseIsReported = 3;

    /// <summary>
    /// How long the passes of the targets are held back at most so that all chains can be checked together. It is longer than a pass takes that has only the
    /// change sets of a few runs to apply, and bounds what a pass that hangs costs the other targets.
    /// </summary>
    internal static readonly TimeSpan LongestHold = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets how old the last confirmation of ownership may be before a group is destroyed. Zero makes a check for each group. A change set is only ever
    /// deleted after a check of its own.
    /// </summary>
    internal TimeSpan ReclaimRecheckInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="BackupReclaimStep"/>, with the file that a step about a group is about, or the empty GUID.
    /// <see langword="null"/> in all production use.
    /// </summary>
    internal Action<BackupReclaimStep, Guid>? ReclaimHook { get; set; }

    /// <summary>
    /// Gets a value indicating whether a reclaim is under way.
    /// </summary>
    internal bool IsReclaiming
    {
        get {
            lock (_sync)
                return _reclaim is not null;
        }
    }

    /// <summary>
    /// Gets a value indicating whether a call that looks at a chain has not returned, whatever has become of the reclaim that made it.
    /// </summary>
    internal bool IsCheckingChain
    {
        get {
            lock (_sync)
                return _slots.Values.Any(s => s.Check is not null);
        }
    }

    // Whether a run is to start work for a reclaim: something is left to be destroyed that the gate does not hold, and nothing is at it.
    private bool IsReclaimDueLocked => _isReclaimDue && _reclaim is null && IsGateOpenLocked;

    private bool IsGateOpenLocked => _workers.Count > 0 && ReadGate().DestroyableThrough is not null;

    /// <summary>
    /// Notes the reported deletions whose group a run has found in the retained directory, which nothing but their <c>Q</c> lines may name any more. They take
    /// the place of those that the run before it noted. A run that has read the carry calls this, before it starts the work on the targets.
    /// </summary>
    public void NoteReportedRetained(IReadOnlyList<ReportedDeletion> deletions)
    {
        lock (_sync)
        {
            _reportedRetained = deletions;
            _isReclaimDue |= deletions.Count > 0;
        }
    }

    /// <summary>
    /// Returns the number of deleted files that reclaims have removed from the repository's storage since the last call, and starts the count again; and what
    /// the last reclaim could not do, or <see langword="null"/>.
    /// </summary>
    public (long FilesRemoved, Exception? Failure) TakeReclaimed()
    {
        lock (_sync)
        {
            long count = _filesReclaimed;
            _filesReclaimed = 0;

            // Without a policy no reclaim follows that would replace it, so it is said once.
            if (_policy is null)
                return (count, Interlocked.Exchange(ref _reclaimFailure, null));

            // The first two keep the reclaim that is under way from ending, and any from starting.
            if (_workers.Find(w => IsCheckOverdue(w.Slot)) is { } hanging)
                return (count, CreateNotReturned(hanging, null));

            return (count, HasForeignCursorLocked ? CreateForeignCursor() : _reclaimFailure);
        }
    }

    /// <summary>
    /// Notes what a detach could not read of what the runs had reported as deleted, for the next result to say: nothing else names those files any more. It is called
    /// once the policy is gone. A detach that is made again has read all of it again, so the last one stands.
    /// </summary>
    public void NoteDetachFailure(Exception failure)
    {
        lock (_sync)
            _reclaimFailure = failure;
    }

    // Whether the look at a chain has not returned for longer than an answer of a target is waited for.
    private bool IsCheckOverdue(Slot slot) => slot.Check is { } check && _time.GetElapsedTime(check.BeganTimestamp) >= AccessWait;

    // Whether the gate is closed by nothing but two cursors that name different change sets at one number. No status says so: each target has what its own cursor
    // names, until a pass finds that the next change set does not follow it.
    private bool HasForeignCursorLocked => _session is not null && _workers.Count > 0 &&
        _workers.TrueForAll(w => w.Position is { Problem: null, Cursor: not null } && !w.IsStopped) && ReadGate().DestroyableThrough is null;

    private static InvalidDataException CreateForeignCursor()
    {
        return new InvalidDataException(
            "Two targets of the backup policy have different change sets of the same run, so the backups of one of them are those of another repository or of " +
            "a copy of this one. No deleted file is removed from the repository until that target has a new chain or is removed from the policy.");
    }

    private static IOException CreateNotReturned(Worker worker, Exception? failure)
    {
        return new IOException(
            $"A call to the backup target '{worker.Target.Id}' or to its provider, which looks whether its backups are in order, has not returned. Until it has, " +
            "no work is started for the target, and no deleted file is removed from the repository.",
            failure);
    }

    // MUST BE CALLED WITHIN THE LOCK. Whether a reclaim is still to look at the chain of the target, so that no pass begins for it before that.
    private bool IsCheckWantedLocked(Worker worker) => _reclaim is { IsChecking: true, IsRevoked: false } reclaim && !reclaim.CheckedAt.ContainsKey(worker);

    private bool CanStartLocked(Worker worker) => worker.CanStart && !IsCheckWantedLocked(worker);

    // MUST BE CALLED WITHIN THE LOCK. Starts a reclaim if one is due and nothing is in its way.
    private void TryStartReclaimLocked()
    {
        if (!_isReclaimDue || _reclaim is not null || !CanWorkLocked || _completed is null || _workers.Exists(w => w.IsHeld) || !IsGateOpenLocked)
            return;

        // From here on no pass begins for a target before its chain has been looked at.
        var reclaim = _reclaim = new Reclaim { HasToWait = _workers.Exists(w => !w.CanStart) };
        _isReclaimDue = false;

        _ = RunDetachedAsync(() => MakeReclaimAsync(reclaim));
    }

    // One reclaim, to its end. It never throws.
    private async Task MakeReclaimAsync(Reclaim reclaim)
    {
        bool isDone = false;
        bool isInUse = false;
        Exception? failure = null;

        try
        {
            isDone = await ReclaimAsync(reclaim).ConfigureAwait(false);
            failure = reclaim.Failure;
        }
        catch (OperationCanceledException) when (reclaim.IsRefused)
        {
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld)
        {
            // Somebody works on the chain, who is not waited for. That is an ordinary state, unless it lasts.
            (isInUse, failure) = (true, ex);
        }
        catch (Exception ex)
        {
            // Whatever it is, another run tries again. Damage in the repository, which it would only find once more, does not come here (see ReclaimAsync).
            failure = ex;
        }

        lock (_sync)
        {
            // Calls that have not returned have nothing left to say.
            reclaim.End();
            reclaim.IsChecking = false;

            if (_reclaim == reclaim)
                _reclaim = null;

            // Passes wait for the look at their chain from the start of the reclaim on, which may have ended before it came to that.
            foreach (var worker in _workers)
                StartPendingLocked(worker);

            // One that was cancelled has made way already, and says nothing.
            if (reclaim.IsRevoked)
            {
                NotifyLocked();
                return;
            }

            _chainInUseSince = isInUse ? _chainInUseSince ?? _workStarts : null;
            _reclaimFailure = isInUse && _workStarts - _chainInUseSince < RunsUntilChainInUseIsReported - 1 ? null : failure;

            // Whether a cursor has moved on since it began. What it had to leave waits for the next run, or for the next pass that ends.
            bool isAskedAgain = _isReclaimDue;
            _isReclaimDue |= !isDone;

            if (isAskedAgain)
                TryStartReclaimLocked();

            NotifyLocked();
        }
    }

    // Returns whether nothing is left that it could have destroyed.
    private async Task<bool> ReclaimAsync(Reclaim reclaim)
    {
        IReadOnlyList<ReportedDeletion> reported;

        lock (_sync)
            reported = _reportedRetained;

        var gate = ReadGate();

        if (gate.DestroyableThrough is not { } through)
            return false;

        var all = ListChangeSets();
        var runs = all.FindAll(run => run <= through.Run);
        var byLine = reported.Where(d => d.Run <= through.Run).ToList();

        ReclaimHook?.Invoke(BackupReclaimStep.Listed, default);
        NoteLostChangeSets(reclaim, runs, through);

        if (runs.Count is 0 && byLine.Count is 0)
            return true;

        if (FindForeignChangeSet(gate, all, through, isVerified: false) is not null && FindForeignChangeSet(gate, all, through, isVerified: true) is { } foreign)
        {
            // Another run would only find the same.
            reclaim.Failure = new InvalidDataException(foreign);
            return true;
        }

        if (!await TryCheckChainsAsync(reclaim).ConfigureAwait(false))
            return false;

        ReclaimHook?.Invoke(BackupReclaimStep.Checked, default);
        bool isLeft = false;

        foreach (long run in runs)
            isLeft |= !await TryReclaimChangeSetAsync(reclaim, run).ConfigureAwait(false);

        // Where the change set of one was there still, its D line has seen to the group by now.
        foreach (var deletion in byLine)
            isLeft |= !await TryDestroyAsync(reclaim, deletion.Run, deletion.FileGuid).ConfigureAwait(false);

        return !isLeft;
    }

    // Compares every cursor with the repository's own change set of that number, and each change set with the one after it, which names the one before it by its
    // number and its ID. Whatever is of another history says nothing about what the targets have, and neither do the others then: nothing is destroyed.
    //
    // It goes by what is there. A change set that is gone or damaged keeps nothing from being compared but itself, and says nothing of the others: what does not
    // agree is looked at once more with every file verified to its end, since damage can be in the number and the IDs. Returns what is wrong, or null.
    private string? FindForeignChangeSet(BackupGateReading gate, List<long> runs, ChangeSetReference through, bool isVerified)
    {
        var cursors = gate.Targets.Select(t => t.Cursor!.AsOf).ToList();
        var known = new SortedList<long, ChangeSetReference>();
        var headers = new List<ChangeSetHeader>();

        // Those that may be destroyed, those that a cursor names, and the one after each of them.
        for (int i = 0; i < runs.Count; i++)
        {
            long run = runs[i];
            long before = i > 0 ? runs[i - 1] : 0;

            if (before > through.Run && !cursors.Exists(c => c.Run >= before && c.Run <= run))
                continue;

            try
            {
                var header = ReadHeader(run, isVerified);

                if (header.Reference.Run != run)
                    continue;

                known.Add(run, header.Reference);
                headers.Add(header);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                // It is reported where it is to be reclaimed, or by the pass that is to apply it.
            }
        }

        foreach (var cursor in cursors)
        {
            if (!known.TryAdd(cursor.Run, cursor) && known[cursor.Run] != cursor)
                return $"The change set of run {cursor.Run} is '{known[cursor.Run]}', and a backup target has '{cursor}'.";
        }

        foreach (var header in headers)
        {
            int index = known.IndexOfKey(header.Reference.Run);

            if (index is 0)
                continue;

            var before = known.GetValueAtIndex(index - 1);

            if (before.Run >= (header.Previous?.Run ?? 0) && before != header.Previous)
            {
                return $"The change set '{header.Reference}' follows '{header.Previous?.ToString() ?? "none"}', and the repository or a backup target has " +
                    $"'{before}' before it.";
            }
        }

        return null;
    }

    // Has the chain of every target compared with its cursor, in rounds (see ReclaimRound). Returns true only if each of the checks began less than an access wait
    // before, and false or throws if one does not match or could not be made, which ends the reclaim.
    private async Task<bool> TryCheckChainsAsync(Reclaim reclaim)
    {
        try
        {
            while (true)
            {
                Task changed;
                var longest = Timeout.InfiniteTimeSpan;

                lock (_sync)
                {
                    if (reclaim.IsRevoked)
                        return false;

                    if (IsEveryChainCheckedLocked(reclaim))
                        return true;

                    if (!reclaim.HasFailedCheck)
                        StartChecksLocked(reclaim, ref longest);

                    if (reclaim.HasFailedCheck)
                    {
                        if (reclaim.CheckFailure is { } failure)
                            ExceptionDispatchInfo.Throw(failure);

                        return false;
                    }

                    changed = GetChangedLocked();
                }

                try
                {
                    await changed.WaitAsync(longest, _time, reclaim.CancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Something has taken too long: looked at again.
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                reclaim.IsChecking = false;
                NotifyLocked();
            }
        }
    }

    // MUST BE CALLED WITHIN THE LOCK. Returns whether a round has found every chain in order, and recently enough for something to be destroyed by it. If only that
    // is not so, the next round begins, or the reclaim fails after the last one.
    private bool IsEveryChainCheckedLocked(Reclaim reclaim)
    {
        // Until the policy changes, which cancels the reclaim, these are the targets that hold the gate.
        if (reclaim.HasFailedCheck || !_workers.TrueForAll(reclaim.CheckedAt.ContainsKey))
            return false;

        long now = _time.GetTimestamp();
        bool areRecent = reclaim.CheckedAt.Values.All(began => _time.GetElapsedTime(began, now) < AccessWait);

        if (areRecent && !(reclaim.Round is ReclaimRound.First && reclaim.HasToWait))
            return true;

        switch (reclaim.Round)
        {
            case ReclaimRound.First:
                reclaim.Round = ReclaimRound.Second;
                break;

            case ReclaimRound.Second:
                (reclaim.Round, reclaim.HoldingSince) = (ReclaimRound.Together, now);
                break;

            default:
                reclaim.FailCheck(CreateNotCheckedTogether());
                break;
        }

        reclaim.CheckedAt.Clear();
        return false;
    }

    // MUST BE CALLED WITHIN THE LOCK. Starts the checks that can be made now, or notes that the round has taken too long. The longest time after which to look again
    // is what is left until then.
    private void StartChecksLocked(Reclaim reclaim, ref TimeSpan longest)
    {
        if (reclaim.HoldingSince is { } since)
        {
            if (_workers.Exists(w => !w.CanStart))
            {
                longest = LongestHold - _time.GetElapsedTime(since);

                if (longest <= TimeSpan.Zero)
                    reclaim.FailCheck(CreateNotCheckedTogether());

                return;
            }

            reclaim.HoldingSince = null;
        }

        foreach (var worker in _workers)
        {
            // It has a pass, or a call that a reclaim before this one has made.
            if (reclaim.CheckedAt.ContainsKey(worker) || !worker.CanStart)
                continue;

            if (worker.Position.Cursor is not { } cursor)
            {
                reclaim.FailCheck(null);
                return;
            }

            var check = worker.Slot.Check = new ChainCheck(_time.GetTimestamp());
            _ = RunDetachedAsync(() => CheckChainAsync(reclaim, worker, check, cursor));
        }

        // The first round waits for a target for as long as it takes, which holds up nothing but the reclaim.
        if (reclaim.Round is ReclaimRound.First)
            return;

        foreach (var worker in _workers)
        {
            if (worker.Slot.Check is not { } check)
                continue;

            var left = AccessWait - _time.GetElapsedTime(check.BeganTimestamp);

            if (left <= TimeSpan.Zero)
                reclaim.FailCheck(CreateNotAnsweredInTime(worker));
            else if (longest == Timeout.InfiniteTimeSpan || left < longest)
                longest = left;
        }
    }

    private static TimeoutException CreateNotAnsweredInTime(Worker worker)
    {
        return new TimeoutException(
            $"The backup target '{worker.Target.Id}' did not say within the access wait whether its backups are in order, so no deleted file is removed from the " +
            "repository. A later housekeeping run tries again.");
    }

    private static TimeoutException CreateNotCheckedTogether()
    {
        return new TimeoutException(
            "The backups of the targets could not be checked at the same time, because the work on one of them went on for too long, so no deleted file is removed " +
            "from the repository. A later housekeeping run tries again.");
    }

    // Compares the chain of one target with its cursor. It never throws.
    private async Task CheckChainAsync(Reclaim reclaim, Worker worker, ChainCheck check, BackupCursorFile cursor)
    {
        bool isMatch = false;
        Exception? failure = null;
        using var cancellation = new HostCancellation(reclaim.CancellationToken);
        var token = cancellation.Token;

        try
        {
            var next = GetChangeSetAfter(cursor.AsOf);
            var expected = new BackupChainPosition(cursor.ChainId, worker.Target.Content, cursor.AsOf, next);

            isMatch = await CallAsync(
                worker.Target.Id, TargetCallKind.Check, (target, request) => _chainCheck.CheckAsync(target, request, expected, token), token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        lock (_sync)
        {
            bool isLate = reclaim.Round is not ReclaimRound.First && IsCheckOverdue(worker.Slot);

            // There is one for a target at a time.
            worker.Slot.Check = null;

            // A reclaim that was cancelled, or has ended without this answer, says nothing about what the target has become since.
            if (reclaim is { IsRevoked: false, IsChecking: true })
            {
                if (isMatch && !isLate)
                {
                    reclaim.CheckedAt[worker] = check.BeganTimestamp;

                    // Here already, so that no pass begins that the next round would have to wait for.
                    IsEveryChainCheckedLocked(reclaim);
                }
                else if (isMatch)
                {
                    reclaim.FailCheck(CreateNotAnsweredInTime(worker));
                }
                else if (failure is null or BackupTargetStoppedException)
                {
                    // Noted while no pass is under way for the target, so none that began before the check takes it back. The status says why.
                    if (failure is not null)
                        NoteStopped(worker.Target.Id, failure);
                    else
                        worker.End(PassEnd.NotProvided, null);

                    reclaim.FailCheck(null);
                }
                else
                {
                    reclaim.FailCheck(failure);
                }
            }

            // The target may have another worker by now, which waited for the check to return.
            if (_workers.Find(w => w.Slot == worker.Slot) is { } waiting)
                StartPendingLocked(waiting);

            NotifyLocked();
        }
    }

    // Notes the change sets that the targets have and that are gone although nothing here has deleted them. Something outside the library did, and the groups that
    // they named are left where they are.
    private void NoteLostChangeSets(Reclaim reclaim, List<long> runs, ChangeSetReference through)
    {
        lock (_sync)
        {
            // What it has listed can be of a session that has ended, and gone rightly since.
            if (reclaim.IsRevoked)
                return;

            _changeSetsSeen.UnionWith(runs);

            foreach (long run in _changeSetsSeen)
            {
                if (run > through.Run || runs.Contains(run))
                    continue;

                reclaim.Failure ??= new FileNotFoundException(
                    $"The file '{Directory.GetChangeSetFile(run).PathDisplay}', in which a housekeeping run reported its changes to the backup, is gone. The " +
                    $"backup targets have those changes. Deleted files that it names can stay in '{_owner.Layout.RetainedDirectory.PathDisplay}'.");

                break;
            }
        }
    }

    // Destroys the groups that a change set reports as deleted, and then the change set. Returns false if something of it is left that a later reclaim can do. A
    // change set that cannot be read keeps its groups and itself, and does not keep the others from being reclaimed.
    private async Task<bool> TryReclaimChangeSetAsync(Reclaim reclaim, long run)
    {
        var file = Directory.GetChangeSetFile(run);

        try
        {
            bool isLeft = false;

            using (var stream = OpenChangeSet(file))
            {
                // Nothing is destroyed on the word of a line before the whole file was found to be what was written.
                using (var reader = ChangeSetReader.Open(stream))
                {
                    if (reader.Header.Reference.Run != run)
                        throw new InvalidDataException($"The change set of run {run} has the number of another, '{reader.Header.Reference}'.");

                    reader.Verify();
                }

                stream.Position = 0;

                using (var reader = ChangeSetReader.Open(stream))
                {
                    while (reader.TryRead(out var line))
                    {
                        if (line.Kind is ChangeSetLineKind.Deleted)
                            isLeft |= !await TryDestroyAsync(reclaim, run, line.FileGuid).ConfigureAwait(false);
                    }
                }
            }

            if (isLeft)
                return false;

            // Until backup/seq has the number, only this file and the cursors do, and a session that finds neither would give it out again. The next run writes
            // it, for which work stays due.
            if (!IsSequenceFileUpTo(run))
                return false;

            // ACTS BY PATH, inside an entry whose check was made for it. The groups have left the retained directory before, and the file systems that the format
            // requires keep the order of the two across a power loss.
            using (EnterGate(reclaim, run, TimeSpan.Zero))
            {
                ReclaimHook?.Invoke(BackupReclaimStep.ChangeSetDeleting, default);
                var result = file.TryDelete();

                if (result.Status is not (FileDeleteStatus.Deleted or FileDeleteStatus.NotFound or FileDeleteStatus.DeletePending))
                    result.ThrowIfFailed();
            }

            lock (_sync)
                _changeSetsSeen.Remove(run);

            ReclaimHook?.Invoke(BackupReclaimStep.ChangeSetDeleted, default);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            // Damage, which the next reclaim finds again whenever there is another reason for one.
            reclaim.Failure ??= ex;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reclaim.Failure ??= ex;
            return false;
        }
    }

    // Destroys the group of a deletion that a run reported, if it is in the retained directory. Returns false if it is still there, or may be. A group that is
    // in the files directory is none of a reclaim's: the Q line of its deletion sees to it.
    private async ValueTask<bool> TryDestroyAsync(Reclaim reclaim, long run, Guid fileGuid)
    {
        while (true)
        {
            using (var destination = _owner.Temp.Reserve(fileGuid))
            {
                RepoRetainedMove? move = null;

                using (EnterGate(reclaim, run, ReclaimRecheckInterval))
                {
                    if (TryLock(fileGuid, out var fileLock))
                    {
                        // ACTS BY PATH, inside the entry, whose check covers it.
                        using (fileLock)
                            move = _owner.Groups.MoveRetainedOut(fileGuid, destination.Path);
                    }

                    if (move is RepoRetainedMove.Moved)
                    {
                        lock (_sync)
                            _filesReclaimed++;

                        ReclaimHook?.Invoke(BackupReclaimStep.GroupMoved, fileGuid);
                    }
                }

                switch (move)
                {
                    case RepoRetainedMove.Moved:
                        // Outside the gate, which a large group would keep closed for long. It is out of the retained directory, which is all that has to be
                        // done, under a name that is never used again: whatever is left of it goes with the next clearing of the working directory.
                        RepoGroups.DeleteMoved(destination.Path);
                        ReclaimHook?.Invoke(BackupReclaimStep.GroupDestroyed, fileGuid);
                        return true;

                    case RepoRetainedMove.NotFound:
                        return true;

                    case RepoRetainedMove.NotMoved:
                        reclaim.Failure ??= new IOException(
                            $"The deleted file with the ID '{fileGuid}' could not be removed from the repository although every backup target has it, because " +
                            "something holds it open or it cannot be reached. A later housekeeping run tries again.");

                        return false;
                }
            }

            // Whoever has the lock lists the group, or looks for it, which is short. It is waited for outside the gate, and the entry is made anew.
            try
            {
                (await _owner.FileLocks.LockAsync(fileGuid, AccessWait, reclaim.CancellationToken).ConfigureAwait(false)).Dispose();
            }
            catch (TimeoutException ex)
            {
                reclaim.Failure ??= ex;
                return false;
            }
        }
    }

    private bool TryLock(Guid fileGuid, out KeyLock<Guid> fileLock)
    {
        try
        {
            fileLock = _owner.FileLocks.Lock(fileGuid, TimeSpan.Zero);
            return true;
        }
        catch (TimeoutException)
        {
            fileLock = default;
            return false;
        }
    }

    // Enters the gate for a reclaim, to destroy something that a run has reported. Ownership is confirmed inside the entry, unless the last confirmation is
    // younger than the given time, and the gate is read after that. Nothing takes a target or its cursor away without having waited for the entry.
    private ReclaimEntry EnterGate(Reclaim reclaim, long run, TimeSpan maxConfirmationAge)
    {
        lock (_sync)
        {
            if (reclaim.IsRevoked)
                throw reclaim.Refuse();

            reclaim.EntriesHeld++;
        }

        bool isAllowed = false;

        try
        {
            isAllowed = _owner.ConfirmOwnership(maxConfirmationAge) && ReadGate().DestroyableThrough is { } through && run <= through.Run;
        }
        finally
        {
            if (!isAllowed)
                ExitGate(reclaim);
        }

        return isAllowed ? new ReclaimEntry(this, reclaim) : throw reclaim.Refuse();
    }

    private void ExitGate(Reclaim reclaim)
    {
        lock (_sync)
        {
            if (--reclaim.EntriesHeld is not 0)
                return;

            if (reclaim.IsRevoked)
                GiveUpLocked(reclaim);

            NotifyLocked();
        }
    }

    // MUST BE CALLED WITHIN THE LOCK. A reclaim that was cancelled and is outside the gate does nothing more in the repository. The next one can begin, although a
    // call of this one to a target may never return: the slot of that target knows of it.
    private void GiveUpLocked(Reclaim reclaim)
    {
        if (_reclaim != reclaim)
            return;

        _reclaim = null;
        TryStartReclaimLocked();
    }

    // MUST BE CALLED WITHIN THE LOCK. Cancels the reclaim that is under way. What it leaves is due again.
    private void RevokeReclaimLocked()
    {
        if (_reclaim is not { IsRevoked: false } reclaim)
            return;

        reclaim.Revoke();
        _isReclaimDue = true;

        // The next one is started by whoever has cancelled this one, or by a run.
        if (reclaim.EntriesHeld is 0)
            _reclaim = null;
    }

    // The numbers of the change sets that the repository has, in order.
    private List<long> ListChangeSets()
    {
        var runs = new List<long>();

        try
        {
            foreach (var file in Directory.ChangesDirectory.GetChildFiles())
            {
                if (BackupRunFileName.TryParse(file.Name, out var name) && name.Kind is BackupRunFileKind.ChangeSet)
                    runs.Add(name.Run);
            }
        }
        catch (DirectoryNotFoundException) when (Directory.PolicyFile.Exists)
        {
            // It holds nothing if something outside the library removed it. A volume that has stopped answering looks the same but for the policy.
        }

        runs.Sort();
        return runs;
    }

    private ChangeSetReference? GetChangeSetAfter(ChangeSetReference asOf)
    {
        long next = ListChangeSets().Find(run => run > asOf.Run);

        return next is 0 ? null : ReadHeader(next).Reference;
    }

    private ChangeSetHeader ReadHeader(long run, bool isVerified = false)
    {
        using var stream = OpenChangeSet(Directory.GetChangeSetFile(run));
        using var reader = ChangeSetReader.Open(stream);

        if (isVerified)
            reader.Verify();

        return reader.Header;
    }

    private static FileStream OpenChangeSet(IAbsoluteFilePath file)
    {
        return file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);
    }

    // Which look at the chains a reclaim is at. A round begins with nothing known of any chain.
    private enum ReclaimRound
    {
        // Each target is looked at as soon as nothing works on it. If something had to be waited for, a second round follows, however long it took.
        First,

        // The same once more. It does unless the first check in it is an access wait old when the last one is made.
        Second,

        // No pass begins until the last one that is under way has ended, and then all are looked at together.
        Together,
    }

    // One reclaim. Its fields are read and written under the lock, but for the failure.
    private sealed class Reclaim
    {
        private readonly CancellationTokenSource _cancellation = new();
        private volatile bool _isRefused;

        public CancellationToken CancellationToken => _cancellation.Token;

        // Whether it was cancelled, and gets no entry of the gate any more.
        public bool IsRevoked { get; private set; }

        // Whether it was cancelled, or the gate has let it destroy nothing more.
        public bool IsRefused => _isRefused;

        public int EntriesHeld { get; set; }

        // Whether it is still looking at the chains.
        public bool IsChecking { get; set; } = true;

        public ReclaimRound Round { get; set; }

        // The targets whose chain was found in order in this round, with when that check began, but for those that a pass has failed for since.
        public Dictionary<Worker, long> CheckedAt { get; } = [];

        // Whether something was under way for a target when it began, which the first round has to wait for.
        public bool HasToWait { get; init; }

        // When the passes began to be held back for the last round, or null if they are not, or no longer.
        public long? HoldingSince { get; set; }

        // Whether a chain did not match or could not be looked at, and why if that is not in the status of its target.
        public bool HasFailedCheck { get; private set; }

        public Exception? CheckFailure { get; private set; }

        // The first thing that it could not destroy, or why.
        public Exception? Failure { get; set; }

        public void FailCheck(Exception? failure)
        {
            CheckFailure ??= failure;
            HasFailedCheck = true;
        }

        public OperationCanceledException Refuse()
        {
            _isRefused = true;
            return new OperationCanceledException(CancellationToken);
        }

        public void Revoke()
        {
            IsRevoked = true;
            _isRefused = true;
            End();
        }

        // Cancels the calls that are under way. The callbacks of the token run on the thread pool.
        public void End() => _ = _cancellation.CancelAsync();
    }

    // An entry of the gate that a reclaim holds.
    private readonly struct ReclaimEntry(RepoBackupTargets targets, Reclaim reclaim) : IDisposable
    {
        public void Dispose() => targets.ExitGate(reclaim);
    }
}

/// <summary>
/// A deletion that a run has reported and whose group only a later run could move to the retained directory.
/// </summary>
/// <param name="FileGuid">The <see cref="FileId.Guid"/> of the file.</param>
/// <param name="Run">The number of the run that reported the deletion.</param>
internal readonly record struct ReportedDeletion(Guid FileGuid, long Run);
