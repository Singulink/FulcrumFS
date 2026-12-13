namespace FulcrumFS;

/// <content>
/// Removal at commit: under <see cref="DeletedFileRemoval.AtCommit"/>, a commit that stands removes the groups of its own deletions.
/// </content>
internal sealed partial class RepoTransaction
{
    /// <summary>
    /// The most deletions that one commit carries out (the plan's 5.4, condition 5). A transaction holds no more deletions in memory than the
    /// journal's threshold for writing them out, which is 1,000 by default, so this binds only where that threshold is set higher.
    /// </summary>
    internal const int MaxRemovedAtCommit = 1000;

    // How old the last confirmation of ownership may be for the removal of the next group to go on it, as a run's steps have it.
    private static readonly TimeSpan RemovalRecheckInterval = TimeSpan.FromSeconds(1);

    // The longest time limit that the policy lock takes.
    private static readonly TimeSpan MaxPolicyLockWait = TimeSpan.FromMilliseconds(int.MaxValue);

    // Removal at commit (the plan's 5.4): a commit that stands, under AtCommit and while no backup policy is attached, carries out the deletions
    // that its journal transaction still holds in memory, with the run's deletion step. It is made once the commit's own work is done: the
    // transaction's lock has been released and the transaction freed for its next batch, and what is queued and the commit's own event have not
    // been raised yet (see CommitCoreAsync and CommitStageAsync). It observes no cancellation, never throws and changes nothing of the commit's
    // result: whatever it does not remove stays in the journal, and a run carries it out.
    //
    // It runs outside the transaction's lock. That lock serializes the calls on the transaction object, and the removal touches nothing that a
    // later call does: it reads only the deletions of the journal transaction that the commit has just committed, which nothing changes once it
    // is staged, while a later batch begins a journal transaction of its own. Held, the lock would only hold the next call up behind up to a
    // thousand groups. So the only locks it takes are the policy lock, in read mode, and each file's lock, tried.
    //
    // Its conditions, in the plan's order: it only tries each file's lock (a lock wait of zero); it holds the policy lock in read mode from its read of
    // whether a policy is attached until it has stopped removing; the set of files being added is asked first, which the deletion step does; it
    // confirms ownership before each group unless the last confirmation is less than a second old, and a check that fails stops it and does
    // nothing else; and it carries out at most MaxRemovedAtCommit deletions. A group that it had the lock of and could not move gets the
    // whole-file delete marker, as the run's step gives it: what stays readable is what the step never came to act on (a file whose lock is
    // held, a file that another transaction is adding, what is past the cap, and everything when the removal was not made).
    //
    // A dispose of the owner waits for it (see RepoOwner.TryEnterActing), so that nothing is moved once the repository lock is free.
    //
    // It needs a C line that is confirmed: a commit that stands and holds a deletion has had its C, or the lone C of its late commit, confirmed
    // before it returned. A late commit that failed confirmed nothing and removes nothing. The deletions that were written out early are not read
    // back from the journal.
    //
    // A commit that left something it could not remove makes a run due at once, but not sooner than the settling time after the last run ended
    // (the plan's 5.4 and 7.7): a deleted file must not stay readable for an interval because a lock was held. A commit that removed everything it
    // deleted makes none of its own; its lines make a run due by the first rule, as every commit's do.
    private async ValueTask RemoveAtCommitAsync(JournalTransaction journal, JournalCommitResult result)
    {
        if (_owner.RemovalRule.Kind is not DeletedFileRemovalKind.AtCommit ||
            result.Outcome is not (JournalCommitOutcome.Committed or JournalCommitOutcome.CommittedLate) ||
            !journal.HasDeletions)
        {
            return;
        }

        if (!await TryRemoveAllAtCommitAsync(journal).ConfigureAwait(false))
            _owner.NoteRunDue(RepoRunDue.LeftByRemovalAtCommit);
    }

    // Returns false if the commit left a deletion that it could not carry out: one written out early, one past the cap, one whose file's lock
    // was held or whose group could not be moved, and all that follow a failed check, or every one when the removal was not made. Under a
    // policy the rule does nothing, so nothing is left by it.
    private async ValueTask<bool> TryRemoveAllAtCommitAsync(JournalTransaction journal)
    {
        // Only deletions that were written out early: none of them is in memory.
        if (journal.PendingDeletionCount is 0)
            return _owner.HasBackupPolicy;

        // An instance that is disposed removes nothing more.
        if (!_owner.TryEnterActing())
            return false;

        try
        {
            // The wait ends with the instance: a dispose is not the caller's cancellation, which the commit no longer observes here.
            var wait = _owner.AccessWait < MaxPolicyLockWait ? _owner.AccessWait : MaxPolicyLockWait;
            using var policyHold = await _owner.PolicyLock.TryEnterReadGuardAsync(wait, _owner.LifetimeToken).ConfigureAwait(false);

            // An attach held the lock for longer than the usual access wait: the commit does not wait longer, and leaves its deletions for a run.
            if (!policyHold.IsEntered)
                return false;

            // The session first, and whether a policy is attached after it, both inside the hold: a session start sets what it loaded of the
            // policy before it hands its session out, so the look at the policy is never older than the session that the removal acts in.
            // Under a policy a commit removes nothing: the first run after the deletion moves the group to the retained directory for the gate.
            if (_owner.JournalSession is not { } session)
                return false;

            if (_owner.HasBackupPolicy)
                return true;

            return await RemoveHeldAsync(journal, session).ConfigureAwait(false) && !journal.WroteDeletionsOut;
        }
        catch
        {
            // Nothing in here is expected to throw but the wait that a dispose cancels. Whatever did, the commit stands, and what was not
            // removed is left for a run.
            return false;
        }
        finally
        {
            _owner.ExitActing();
        }
    }

    // MUST BE CALLED WITH THE POLICY LOCK HELD IN READ MODE, after the look that found no policy attached.
    //
    // ACTS BY PATH, through the deletion step: the group is moved into the retained directory and destroyed there. The check that covers it is
    // made here, before each group and before the file's lock is taken, unless the last confirmation is younger than a second; no check is made
    // while a file's lock is held. A check that fails gives the lock up and ends the session, as every failed check does, and the removal stops
    // there: it takes nothing back and starts nothing. What makes the removal right is the journal: each deletion is one of this transaction,
    // whose C line has had its confirmed flush.
    //
    // The checks are made against the hold that the instance has when the removal starts, and the session that was started under it: a hold that
    // is given up meanwhile ends that session, and a later hold is never taken for it. For a late commit that came after a take, that is the
    // session in which its C was written, or a later one, whose start read that line.
    //
    // Returns whether it carried out every deletion that the transaction holds in memory.
    private async ValueTask<bool> RemoveHeldAsync(JournalTransaction journal, JournalSession session)
    {
        var deletions = journal.Deletions;
        int count = Math.Min(deletions.Count, MaxRemovedAtCommit);
        bool isAllDone = count == deletions.Count;

        for (int i = 0; i < count; i++)
        {
            if (session.IsEnded || !_owner.ConfirmOwnership(RemovalRecheckInterval) || session.IsEnded)
                return false;

            // What it comes to is left as it is: a deletion that is not done stays in the journal, and the run that reads it carries it out. One
            // that is done is met again by that run, which finds the group gone.
            var fileGuid = deletions[i].FileGuid;

            var outcome = await _factory.Deletions.CarryOutAsync(
                fileGuid, isReleased: true, hasBackupPolicy: false, lockWait: TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);

            isAllDone &= RepoDeletions.IsDone(outcome);
        }

        return isAllDone;
    }
}
