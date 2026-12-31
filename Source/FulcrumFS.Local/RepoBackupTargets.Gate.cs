namespace FulcrumFS;

/// <content>
/// The gate of the plan's 9.3: who is inside, and what it says about how far the targets are.
/// </content>
internal sealed partial class RepoBackupTargets
{
    /// <summary>
    /// Reads the gate: how far every target of the policy is, and through which change set all of them are.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is what the repository knows by itself, from the cursors. A reclaim first compares each target's chain with its cursor, through the writer of that
    /// chain (the plan's 9.3, steps 1 and 2), and reports one that does not match with <see cref="NoteStopped"/>.</para>
    /// <para>
    /// A reclaim reads it inside each entry of the gate that it destroys something in. Nothing takes a target or its cursor away without having waited for
    /// that entry, and a cursor only moves on, so what is read there holds until the entry is left. A target that is added meanwhile needs nothing that was
    /// deleted before its base began.</para>
    /// </remarks>
    public BackupGateReading ReadGate()
    {
        lock (_sync)
        {
            var targets = _workers.ConvertAll(w => new BackupGateTarget(w.Target, w.Position.Problem is null ? w.Position.Cursor : null, w.IsStopped));

            return new BackupGateReading(targets, _session is null ? null : GetDestroyableThrough(targets));
        }
    }

    /// <summary>
    /// Notes that the chain of a target does not match its cursor, as a reclaim found it. The target is stopped and holds the gate until a pass for it has
    /// completed that began after this: the end of one that is under way, that of the reclaim included, does not take the stop back.
    /// </summary>
    public void NoteStopped(string targetId, Exception reason)
    {
        lock (_sync)
        {
            _workers.Find(w => w.Target.Id == targetId)?.End(PassEnd.Stopped, reason);
            NotifyLocked();
        }
    }

    internal BackupTargetPosition GetPosition(BackupTargetPass pass)
    {
        lock (_sync)
            return FindLocked(pass)?.Position ?? BackupTargetPosition.None;
    }

    // Enters the gate for a pass, and confirms ownership inside it. The check is made while the entry is held and gives the hold up if it fails, which waits for
    // nothing, so it cannot wait for the entry.
    internal bool TryEnterGate(BackupTargetPass pass)
    {
        lock (_sync)
        {
            if (pass.IsRevoked)
                return false;

            if (pass.EntriesHeld++ is 0)
                _passesInside.Add(pass);
        }

        bool isOwner = false;

        try
        {
            isOwner = _owner.ConfirmOwnership();
        }
        finally
        {
            if (!isOwner)
                ExitGate(pass, revoke: true);
        }

        return isOwner;
    }

    internal void ExitGate(BackupTargetPass pass, bool revoke = false)
    {
        lock (_sync)
        {
            if (revoke)
                pass.Revoke();

            if (--pass.EntriesHeld is 0)
            {
                _passesInside.Remove(pass);
                NotifyLocked();
            }
        }
    }

    // Sets how far the target of a pass is, once that is on disk. A pass that was cancelled while it wrote has written all the same.
    internal void Move(BackupTargetPass pass, Func<BackupTargetPosition, BackupTargetPosition> move, bool isCursor)
    {
        lock (_sync)
        {
            if (FindLocked(pass) is not { } worker)
                return;

            worker.Position = move(worker.Position);

            if (isCursor)
            {
                worker.LastAppliedAt = _time.GetUtcNow();
                _isReclaimDue = true;
            }
        }
    }

    // Sets how far the target of a pass is, as the pass has read it from disk, outside the gate. A pass that was cancelled meanwhile sets nothing: the files,
    // and the worker that the target has by now, can be those of another chain, or of none.
    internal bool TrySetPosition(BackupTargetPass pass, BackupTargetPosition position)
    {
        lock (_sync)
        {
            if (pass.IsRevoked || FindLocked(pass) is not { } worker)
                return false;

            worker.Position = position;
            return true;
        }
    }

    internal void ReportChain(BackupTargetPass pass, BackupChainReport report)
    {
        lock (_sync)
        {
            if (!pass.IsRevoked && FindLocked(pass) is { } worker)
                worker.Report = report;
        }
    }

    // The worker of the target that a pass is made for, or null if the policy has dropped the target since.
    private Worker? FindLocked(BackupTargetPass pass) => _workers.Find(w => ReferenceEquals(w.Slot.Pass, pass) && w.Target == pass.Target);

    // Waits until no pass that was cancelled or has ended is inside the gate, and no cancelled reclaim. One that goes on is not waited for.
    private async Task WaitUntilOutsideAsync(Func<BackupTargetPass, bool> isWaitedFor, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;

            lock (_sync)
            {
                if (!_passesInside.Any(p => p.IsRevoked && isWaitedFor(p)) && _reclaim is not { IsRevoked: true, EntriesHeld: > 0 })
                {
                    return;
                }

                changed = GetChangedLocked();
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // The lowest cursor, or null while a target holds the gate: one without a cursor, whose base has not completed or whose files cannot be read, and one
    // that is stopped. Two cursors at one number with different IDs cannot both be of this repository's change sets, and hold it as well, whatever that number
    // is.
    private static ChangeSetReference? GetDestroyableThrough(List<BackupGateTarget> targets)
    {
        ChangeSetReference? lowest = null;

        foreach (var target in targets)
        {
            if (target.Cursor is not { AsOf: var asOf } || target.IsStopped)
                return null;

            if (targets.Exists(t => t.Cursor is { AsOf: var other } && other.Run == asOf.Run && other.Id != asOf.Id))
                return null;

            if (lowest is null || asOf.Run < lowest.Value.Run)
                lowest = asOf;
        }

        return lowest;
    }
}

/// <summary>
/// What the gate says at one moment (see <see cref="RepoBackupTargets.ReadGate"/>).
/// </summary>
/// <param name="Targets">Every target of the policy, by ID.</param>
/// <param name="DestroyableThrough">The last change set that every target has, by the cursors: what the change sets up to it list as deleted may be destroyed,
/// once the chains are found to match the cursors. <see langword="null"/> if nothing may be: a target has no cursor or is stopped, two cursors name different
/// change sets at one number, there is no policy, or the instance has no session.</param>
internal sealed record BackupGateReading(IReadOnlyList<BackupGateTarget> Targets, ChangeSetReference? DestroyableThrough);

/// <summary>
/// How far one target is, for the gate.
/// </summary>
/// <param name="Target">The target as the policy names it.</param>
/// <param name="Cursor">Its cursor, with which its chain is to be compared, or <see langword="null"/> if it has none that can be read.</param>
/// <param name="IsStopped">Whether its chain has failed a check and no pass that began after that has completed.</param>
internal sealed record BackupGateTarget(BackupPolicyTarget Target, BackupCursorFile? Cursor, bool IsStopped);
