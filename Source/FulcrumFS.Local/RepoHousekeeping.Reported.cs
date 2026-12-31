namespace FulcrumFS;

/// <content>
/// The rename of the lost files that a run reported to the backup, in its consume step (the plan's 5.6 and 7.1 step 6), and what the run and its
/// session remember by the whole name of a lost file, extension included, which follows the rename.
/// </content>
internal sealed partial class RepoHousekeeping
{
    // The lost files under the extension .lost that the change set of this run reported, which the consume step renames.
    //
    // SEAM (the plan's 7.1 step 5, phase 3): nothing reports yet, so nothing is ever added in production use, and the consume step renames nothing.
    // The report adds each lost file whose lines it wrote into the change set, once the change set has been committed and not before.
    private readonly List<JournalLostFileName> _lostReported = [];

    /// <summary>
    /// Gets the lost files that this run has reported, which its consume step renames to <c>.reported</c>. Empty at the start of every run.
    /// </summary>
    internal List<JournalLostFileName> ReportedLostFiles => _lostReported;

    // 6.6. Renames the lost files that this run reported to .reported, so that no later run reports them again. Returns false if the session has
    //      ended. Without a backup policy there are none.
    //
    // It comes after the change set and after the carry, so a run that is interrupted before it, or a rename that fails or does not survive a power
    // loss, leaves a lost file that the next run reports again. That is harmless, so nothing is flushed or tried again here.
    //
    // ACTS BY PATH, inside the journal: a lost file is renamed. What covers it is the second check of the consume step, which this follows, with the
    // checks on the way for a long step. A lost file that an instance without the lock renames was reported by a change set that was committed.
    private bool RenameReportedLostFiles()
    {
        foreach (var name in _lostReported)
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
                FollowRenameOfLostFile(name, name.AsReported());
        }

        return true;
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
