namespace FulcrumFS;

/// <content>
/// The rename of the lost files that a run reported to the backup, in its consume step (the plan's 5.6 and 7.1 step 6), and what the run and its
/// session remember by the whole name of a lost file, extension included, which follows the rename.
/// </content>
internal sealed partial class RepoHousekeeping
{
    // The lost files under the extension .lost that the change set of this run reported, which the consume step renames. They are added once the change
    // set has been committed and not before (see CommitReport).
    private readonly List<JournalLostFileName> _lostReported = [];

    // Under a backup policy, the lost files under the extension .lost that a committed change set of this session has reported: those whose rename has not been
    // made yet, failed, or was not come to. They are kept for the session, so that a later run tries only the rename again. A new session does not know of them
    // and has to report them once more.
    private readonly HashSet<JournalLostFileName> _lostLeftToRename = [];

    // Whether it is known that every other lost file of the repository has been reported, for a run that would not cut: a run of the session has committed a
    // report, which has every lost file, or has looked and found none that was not reported.
    private bool _isEveryLostFileReported;

    /// <summary>
    /// Gets the lost files that this run has reported, which its consume step renames to <c>.reported</c>. Empty at the start of every run.
    /// </summary>
    internal List<JournalLostFileName> ReportedLostFiles => _lostReported;

    // 6.6. Renames the lost files that this run reported to .reported, so that no later run reports them again. Returns false if the session has
    //      ended. Without a backup policy there are none.
    //
    // It comes after the change set and after the carry, so a run that is interrupted before it, or a rename that fails or does not survive a power
    // loss, leaves a lost file under its old name. The next run of the session that cuts reports it again, which is harmless, and one that does not cut tries the
    // rename again (see RenameLostFilesLeft). In a new session the first run that would not cut does so for it (see HasUnreportedLostFile). So nothing is
    // flushed here.
    //
    // ACTS BY PATH, inside the journal: a lost file is renamed. What covers it is the second check of the consume step, which this follows, with the
    // checks on the way for a long step. A lost file that an instance without the lock renames was reported by a change set that was committed.
    private bool RenameReportedLostFiles()
    {
        return RenameToReported(_lostReported);
    }

    // The renames that an earlier run of the session did not make, in a run that makes no cut. There is then no input that is not consumed, and the change set
    // that reported them has been committed. Returns false if the session has ended.
    //
    // ACTS BY PATH, as above, by a check that begins now.
    private bool RenameLostFilesLeft()
    {
        return _lostLeftToRename.Count is 0 || (ConfirmOwnership() && RenameToReported([.. _lostLeftToRename]));
    }

    private bool RenameToReported(List<JournalLostFileName> names)
    {
        foreach (var name in names)
        {
            // Reported by an earlier run, and by this one again.
            if (name.IsReported)
                continue;

            if (!ConfirmOwnershipWhenDue())
                return false;

            JournalLostFileChange change;

            try
            {
                StepHook?.Invoke(RepoHousekeepingStep.LostFileRenamingToReported, name.ToString());
                change = _journal.RenameLostFileToReported(name);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                change = JournalLostFileChange.Failed;
            }

            if (change is JournalLostFileChange.SessionEnded)
                return false;

            if (change is JournalLostFileChange.Made)
            {
                _lostLeftToRename.Remove(name);
            }
            else if (!name.GetFile(_directory.LostDirectory).Exists)
            {
                // One that was resolved and deleted since needs no rename. A directory that cannot be reached answers the same, so the next run that would not
                // cut looks again.
                _lostLeftToRename.Remove(name);
                _isEveryLostFileReported = false;
            }

            if (change is JournalLostFileChange.Made)
                FollowRenameOfLostFile(name, name.AsReported());
        }

        return true;
    }

    // Notes that the change set of the run has been committed, which has reported every lost file that the run has read.
    private void NoteLostFilesReported()
    {
        _lostReported.AddRange(_lostInReport);
        _lostLeftToRename.UnionWith(_lostInReport.Where(name => !name.IsReported));
        _isEveryLostFileReported = true;
    }

    // What is known of the reports of lost files belongs to a session, and to a repository that has a policy: a run without one writes lost files that no
    // run has reported.
    private void ForgetReportedLostFiles()
    {
        _lostLeftToRename.Clear();
        _isEveryLostFileReported = false;
    }

    // Whether a run under a policy that has nothing else to cut for has to report a lost file. That is one which a run of an earlier session reported and did not
    // get to rename, or which was written while the repository had no policy: nothing but its name says that it is to be reported, and it is in no input.
    //
    // The directory is listed for this once in a session, and again only for as long as what was found could not be reported. One that cannot be read is no
    // reason to cut: the run would end before its cut (see PrepareReportAsync), and the work on the targets with it.
    private bool HasUnreportedLostFile()
    {
        if (!_result.HasBackupPolicy || _isEveryLostFileReported)
            return false;

        var names = new List<JournalLostFileName>();
        NoteLostCount(_directory.ListLostFiles(names), _utcNow);

        _isEveryLostFileReported = names.TrueForAll(
            name => name.IsReported || _lostLeftToRename.Contains(name) || ((IRepoActedOnFiles)this).IsActedOn(name));

        return !_isEveryLostFileReported && TestLostFiles();
    }

    // What the session remembers of a lost file goes by its whole name, so it is moved to the new name straight after the rename, whatever stops the
    // run after that.
    //
    // The rename of a name that is dated ahead of the clock changes what the run listed as well (see RenameLostFilesDatedAhead). The rename to
    // .reported does not: what the run listed is used once more after it, to tell whether a flagged lost file that is deleted was the last one of its
    // transaction (see MayHaveOtherLostFile). One that was just renamed is then taken for two, and the journal keeps the time at which this session made
    // the transaction lost until the session ends, as it does whenever the run cannot tell.
    private void FollowRenameOfLostFile(JournalLostFileName name, JournalLostFileName renamed)
    {
        Follow(_lostLeftToRename);
        Follow(_lostFlagged);
        Follow(_lostResolverFailed);
        Follow(_lostResolvedNotDeleted);
        Follow(_lostLeftAfterActing);

        void Follow(HashSet<JournalLostFileName> names)
        {
            if (names.Remove(name))
                names.Add(renamed);
        }
    }
}
