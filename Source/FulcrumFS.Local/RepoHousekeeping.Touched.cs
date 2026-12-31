namespace FulcrumFS;

/// <content>
/// The touches: their listing in the third step, the touches on a group that the fourth step leaves stuck or retained, and the seventh step, the touched
/// groups (the plan's 7.1, 7.3 and 7.5).
/// </content>
internal sealed partial class RepoHousekeeping
{
    // The touches that the run listed, sorted by file so that the touches of one file are together, and the files whose touches the deletion step has
    // dealt with already.
    private readonly List<TouchMarker> _touches = [];
    private readonly HashSet<Guid> _touchesSettled = [];
    private bool _hasListedTouches;

    // The listing that the tidy of each group reads the group into, reused across the groups of a run.
    private readonly RepoGroupListing _tidyListing = new();

    // 3.4, and the start of step 7 in a run that makes no cut: lists the touches once. A touch that is written after this is for the next run.
    //
    // A touched directory that cannot be listed, as when it is missing, which is not created here, leaves every touch and the run makes no step 7; nothing
    // else of the run depends on it.
    private void ListTouches()
    {
        var result = _result.TouchedGroups;

        _touches.Clear();
        _touchesSettled.Clear();

        try
        {
            result.ForeignEntries = _owner.Layout.Touched.List(_touches);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            _touches.Clear();
            result.ListingError = ex;
            return;
        }

        _touches.Sort(static (x, y) => x.FileGuid.CompareTo(y.FileGuid));
        _hasListedTouches = true;

        result.IsListed = true;
        result.TouchesListed = _touches.Count;

        StepHook?.Invoke(RepoHousekeepingStep.TouchesListed, null);
    }

    // 7.3: a touch on a group that the deletion step left stuck or in the retained directory is removed, with the other touches of the file that the run
    // listed. Such a group gets no new touch, since a variant operation reads the group under the file's lock before it writes one, and a group that has
    // the whole-file delete marker or has left the files directory is not there to it. A group that is gone is dealt with by step 7.
    //
    // ACTS BY PATH: the touches are removed. The check made before the deletion of the group covers it.
    private void RemoveTouchesAfterDeletion(Guid fileGuid, RepoDeletionOutcome outcome)
    {
        if (!_hasListedTouches || outcome is not (RepoDeletionOutcome.Stuck or RepoDeletionOutcome.RetainedNotDestroyed or RepoDeletionOutcome.Retained))
            return;

        var (start, end) = FindTouches(fileGuid);

        if (start == end || !_touchesSettled.Add(fileGuid))
            return;

        _result.TouchedGroups.GroupsStuckOrRetained++;
        RemoveTouches(start, end, keepGroupTouch: false);
    }

    // 7. Tidies the group of each file with touches in the listing that the deletion step has not dealt with, and removes those touches. Returns false if
    //    a check of ownership failed.
    //
    //    Ownership is confirmed before the step, as before every other step, if the run listed a touch. A run that listed none makes no check: it does
    //    nothing by path here, and a run with nothing to tidy makes no more checks than it did before this step was built.
    //
    // Under a policy this step comes after the report that has each listed touch as a V line has been committed, so that a crash cannot lose the change.
    private async ValueTask<bool> TidyTouchedGroupsAsync()
    {
        if (_touches.Count is not 0 && !ConfirmOwnership())
            return false;

        for (int start = 0; start < _touches.Count;)
        {
            var fileGuid = _touches[start].FileGuid;
            int end = start + 1;

            while (end < _touches.Count && _touches[end].FileGuid == fileGuid)
                end++;

            if (!_touchesSettled.Contains(fileGuid) && !await TidyTouchedGroupAsync(fileGuid, start, end).ConfigureAwait(false))
                return false;

            start = end;
        }

        StepHook?.Invoke(RepoHousekeepingStep.TouchedGroupsTidied, null);
        return true;
    }

    // The tidy of one touched group (the plan's 7.5), under the file's lock alone. Returns false if a check of ownership failed.
    //
    // ACTS BY PATH, through the tidy: leftovers are removed from the group, the listed touches of the file removed, and the touch of the group written.
    // The check that covers it is made here, before the file's lock is taken, unless the last confirmation is younger than the recheck interval; no
    // check is made while a file's lock is held. So the lock is used only if it is had at once, as the deletion step has it: one that had to be waited
    // for is given back, and ownership confirmed again.
    private async ValueTask<bool> TidyTouchedGroupAsync(Guid fileGuid, int start, int end)
    {
        while (true)
        {
            if (!ConfirmOwnershipWhenDue())
                return false;

            var pending = _owner.FileLocks.LockAsync(fileGuid, _options.FileLockWait, _cancellationToken);

            if (pending.IsCompletedSuccessfully)
            {
                using var fileLock = pending.Result;
                TidyTouchedGroupLocked(fileGuid, start, end);

                return true;
            }

            try
            {
                using var waited = await pending.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A variant operation holds the lock for no more than the step from its touch to its change, so this takes a wait that the run was
                // given a bound for. Its touches stay for the next run.
                _result.TouchedGroups.GroupsNotReached++;
                return true;
            }
        }
    }

    // MUST BE CALLED WITH THE FILE'S LOCK HELD. Steps 1 to 4 of the plan's 7.5 for one file.
    private void TidyTouchedGroupLocked(Guid fileGuid, int start, int end)
    {
        var result = _result.TouchedGroups;

        try
        {
            StepHook?.Invoke(RepoHousekeepingStep.TouchedGroupTidying, fileGuid.ToString("D"));
        }
        catch (IOException)
        {
            result.GroupsNotReached++;
            return;
        }

        // 1. A file that a transaction which no run has reported is adding keeps its touches until that add has finished. The set is asked before the
        //    disk, so that a group that the add has not created yet is never taken for one that is gone. A file that the run left out of its report keeps
        //    them as well, also if its add has finished since: nothing has reported them.
        if (IsLeftOut(fileGuid) || (_journal.TryGetFileStatus(fileGuid, out var status) && status.HoldsDeletions))
        {
            result.GroupsBeingAdded++;
            return;
        }

        // 2. What is left over is removed.
        var tidy = RepoGroupTidy.TidyLocked(_owner, fileGuid, _tidyListing);

        switch (tidy.Outcome)
        {
            case RepoGroupTidyOutcome.NotFound:
                // A volume that has stopped answering reports every group as missing, which must not remove a touch: the files directory tells the two
                // apart.
                if (!_owner.Layout.FilesDirectory.Exists)
                {
                    result.GroupsNotReached++;
                    return;
                }

                result.GroupsGone++;
                RemoveTouches(start, end, keepGroupTouch: false);
                return;

            case RepoGroupTidyOutcome.PendingDeletion:
                result.GroupsStuckOrRetained++;
                RemoveTouches(start, end, keepGroupTouch: false);
                return;

            case RepoGroupTidyOutcome.Unreadable:
                result.GroupsNotReached++;
                return;
        }

        result.GroupsTidied++;
        result.LeftoversRemoved += tidy.Removed;
        result.LeftoversLeft += tidy.Left;

        // 4. Something could not be removed: the touch of the group is put in place before the listed touches go, so that the group is never without a
        //    touch while it holds a leftover, and that touch, if the run listed it, is not removed in 3. One that cannot be written leaves every touch.
        bool keepGroupTouch = tidy.Left > 0;

        if (keepGroupTouch)
        {
            try
            {
                _owner.Layout.Touched.TryCreate(TouchMarker.ForGroup(fileGuid));
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                result.TouchesNotRemoved += end - start;
                return;
            }

            result.GroupsLeftForNextRun++;
        }

        // 3. The touches of the file that were in the listing, and no others.
        RemoveTouches(start, end, keepGroupTouch);
    }

    // Removes the listed touches of a file, but for the touch of its group if it is kept.
    private void RemoveTouches(int start, int end, bool keepGroupTouch)
    {
        var result = _result.TouchedGroups;
        var touched = _owner.Layout.Touched;

        for (int i = start; i < end; i++)
        {
            var touch = _touches[i];

            if (keepGroupTouch && touch.VariantId is null)
                continue;

            try
            {
                StepHook?.Invoke(RepoHousekeepingStep.TouchRemoving, touch.ToString());
                touched.TryRemove(touch);
                result.TouchesRemoved++;
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                result.TouchesNotRemoved++;
            }
        }
    }

    // The range of the listing that holds the touches of a file.
    private (int Start, int End) FindTouches(Guid fileGuid)
    {
        int low = 0;
        int high = _touches.Count;

        while (low < high)
        {
            int middle = (low + high) >>> 1;

            if (_touches[middle].FileGuid.CompareTo(fileGuid) < 0)
                low = middle + 1;
            else
                high = middle;
        }

        int end = low;

        while (end < _touches.Count && _touches[end].FileGuid == fileGuid)
            end++;

        return (low, end);
    }

    private void EndTouchedGroups()
    {
        _touches.ClearAndTrim();
        _touchesSettled.ClearAndTrim();
        _hasListedTouches = false;
    }
}
