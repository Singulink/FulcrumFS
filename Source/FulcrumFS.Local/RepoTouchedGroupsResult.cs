namespace FulcrumFS;

/// <summary>
/// What a run did with the touches and the touched groups: its listing of the touches in step 3 and step 7 (the plan's 7.1 and 7.5), with the touches
/// it removed in step 4 (the plan's 7.3). It is part of the result of the run's steps (see <see cref="RepoRunStepsResult.TouchedGroups"/>).
/// </summary>
/// <remarks>
/// A group is counted once among the counts of groups, under the first that applies to it, except that a group that was tidied and kept a leftover
/// is counted as tidied and as left for the next run. Without a policy nothing of this is reported to a backup.
/// </remarks>
internal sealed class RepoTouchedGroupsResult
{
    /// <summary>
    /// Gets or sets a value indicating whether the run listed the touches.
    /// </summary>
    public bool IsListed { get; internal set; }

    /// <summary>
    /// Gets or sets the failure of the listing of the touched directory, as when that directory is missing, which is not created: the volume is away or
    /// the repository is damaged. The run then left every touch, and made no step 7; the rest of the run is not affected.
    /// </summary>
    public Exception? ListingError { get; internal set; }

    /// <summary>
    /// Gets or sets the number of touches that the run listed. Only these are removed by the run: a touch written after the listing is for the next.
    /// </summary>
    public int TouchesListed { get; internal set; }

    /// <summary>
    /// Gets or sets the number of entries in the touched directory that are not touches: names the repository did not write, and directories. They are
    /// left where they are.
    /// </summary>
    public int ForeignEntries { get; internal set; }

    /// <summary>
    /// Gets or sets the number of groups that were tidied.
    /// </summary>
    public int GroupsTidied { get; internal set; }

    /// <summary>
    /// Gets or sets the number of leftovers that the tidy removed: what retired variants left, and format version 2 rebase markers.
    /// </summary>
    public int LeftoversRemoved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of leftovers that the tidy could not remove, because something holds them open or their deletion is pending.
    /// </summary>
    public int LeftoversLeft { get; internal set; }

    /// <summary>
    /// Gets or sets the number of groups that kept a leftover, for each of which the touch of the group (<c>touched/{file-id}</c>) is in place: the next
    /// run tidies it again, and reports nothing for it.
    /// </summary>
    public int GroupsLeftForNextRun { get; internal set; }

    /// <summary>
    /// Gets or sets the number of touched files that have no group in the files directory, whose touches were removed: the file is deleted, or its group
    /// is in the retained directory.
    /// </summary>
    public int GroupsGone { get; internal set; }

    /// <summary>
    /// Gets or sets the number of touched files whose group is stuck, with the whole-file delete marker, or was left in the retained directory by the
    /// deletion step of this run, whose touches were removed.
    /// </summary>
    public int GroupsStuckOrRetained { get; internal set; }

    /// <summary>
    /// Gets or sets the number of touched files that a transaction which no run has reported is adding. Their touches were left: the add has not
    /// finished.
    /// </summary>
    public int GroupsBeingAdded { get; internal set; }

    /// <summary>
    /// Gets or sets the number of touched files whose group could not be looked at: the file's lock was not had within the run's wait, the group could
    /// not be listed, or the files directory could not be reached. Their touches were left for the next run.
    /// </summary>
    public int GroupsNotReached { get; internal set; }

    /// <summary>
    /// Gets or sets the number of listed touches that the run removed.
    /// </summary>
    public int TouchesRemoved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of listed touches that the run meant to remove and could not. The next run lists them again and finds nothing to do.
    /// </summary>
    public int TouchesNotRemoved { get; internal set; }
}
