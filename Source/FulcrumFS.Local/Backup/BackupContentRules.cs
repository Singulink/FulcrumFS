namespace FulcrumFS.Backup;

/// <summary>
/// Everything in which a chain of deleted files only differs from one of all files (the plan's 10.12): what its base walks, which groups an apply copies, and
/// which records say what. All else of a chain is the same for both kinds.
/// </summary>
/// <remarks>
/// What each line of a change set brings to a chain of deleted files only:
/// <list type="table">
/// <listheader><term>The line</term><description>What the chain gets</description></listheader>
/// <item><term><c>T</c></term><description>Nothing of the group. An <c>A</c> of the size 0, or the end of the file's marker with an <c>R</c> if it has one: the
/// file was there before, unresolved.</description></item>
/// <item><term><c>I</c></term><description>Nothing of the group. The file's marker, and no record.</description></item>
/// <item><term><c>R</c></term><description>Nothing of the group. An <c>R</c>, and the end of the marker.</description></item>
/// <item><term><c>D</c></term><description>The whole group, as it was when it was deleted, and a <c>D</c> with its size; also an <c>R</c> and the end of the
/// marker if the file has one. No <c>A</c>: the chain gets the group with this run, but the file was there before, and nothing tells since when.</description></item>
/// <item><term><c>V</c></term><description>The group as it is now if the chain holds it: beside a <c>D</c>, or for a group that could not be moved when an
/// earlier run reported its deletion. Otherwise nothing.</description></item>
/// </list>
/// <para>
/// <b>What whoever reads such a chain can go by.</b> A group that no committed manifest has a <c>D</c> for can be a part: only a pending plan names it. One that a
/// manifest has a <c>D</c> for is all that there was to get when the manifest was committed. That is the whole group, unless the repository had lost something of it:
/// the group can then be a part, and it can be missing altogether, with a <c>D</c> of the size 0 for a file that had a marker. Such a loss was reported when the
/// backup was made, and the chain does not say it. So that there is a <c>D</c> does not mean that there is a group, nor does a group mean that it is whole. The size
/// is that of the chain's copy at the time, which a <c>V</c> of a later run can change.</para>
/// <para>
/// <b>SEAM (slice X2, the restore of such chains).</b> Two things are left to be decided there, which a trim brings about where two runs report the same deletion:</para>
/// <list type="bullet">
/// <item>How a group is recorded that comes back after its trim, with the apply of the later report. There is only the <c>D</c> of that run, so to a restore that ends
/// before it the file was live, although it had been deleted: an orphan, and no loss. Nor does the plan of an interrupted apply say whether the chain had the group. So one
/// that was trimmed meanwhile, and that the repository has destroyed, is reported as missing.</item>
/// <item>What a file means of which a manifest that an interrupted trim has left has only an <c>A</c> or an <c>R</c>. A restore of all files takes it for trimmed, and says
/// that it may be missing. Here an <c>A</c> without a group is what every live file has.</item>
/// </list>
/// </remarks>
/// <param name="content">What the chain holds.</param>
internal readonly struct BackupContentRules(BackupTargetContent content)
{
    /// <summary>
    /// Gets a value indicating whether the chain holds the files that are not deleted. If not, its base copies nothing, and only marks the files that are
    /// indeterminate.
    /// </summary>
    public bool HoldsLiveFiles => content is BackupTargetContent.AllFiles;

    /// <summary>
    /// Returns whether the chain is to have the group of a file as the repository has it.
    /// </summary>
    /// <param name="file">What the change set says of the file, or nothing for the walk of a base.</param>
    /// <param name="isHeldByChain">Whether the chain holds the group already.</param>
    public bool IsCopied(BackupChangedFile file, bool isHeldByChain)
    {
        return HoldsLiveFiles || file.Kind is ChangeSetLineKind.Deleted || (isHeldByChain && file.VariantIds is not null);
    }

    /// <summary>
    /// Returns whether the chain can hold the group of a file that the repository has where it is given, so that it has to be asked. Each such question is a call to
    /// the target.
    /// </summary>
    /// <remarks>
    /// Such a chain has no group of a live file. One that is deleted and could be neither moved nor given the whole-file delete marker looks live as well. The chain
    /// holds it from its <c>D</c> on, as it was at the time of that apply, and does not follow a variant that is changed after that for as long as the group looks so.
    /// Whatever is changed by then is changed after the file was deleted, so the chain has what it is to have.
    /// </remarks>
    public bool CanBeHeld(BackupChangedFile file, RepoGroupPlace place)
    {
        return HoldsLiveFiles || file.Kind is ChangeSetLineKind.Deleted || place is not RepoGroupPlace.Files;
    }

    /// <summary>
    /// Returns whether a file whose group the repository has is recorded as added in the run.
    /// </summary>
    /// <remarks>
    /// In a chain of all files the record says that the chain got the group with the run. One of deleted files only gets it with the run that deletes the file, and
    /// a restore to an earlier run would leave the file out by such a record although it was there. So there the record says that the file itself was added.
    /// A file that the chain holds was deleted by an earlier run, and a <c>T</c> that comes after it repeats an older one.
    /// </remarks>
    public bool IsRecordedAsAdded(ChangeSetLineKind kind, bool isHeldByChain, bool isMarked)
    {
        return !isHeldByChain && (HoldsLiveFiles || (kind is ChangeSetLineKind.Added && !isMarked));
    }

    /// <summary>
    /// Returns whether a record in the plan of an apply names a file whose group the apply can have copied in part. While the plan has no manifest, nothing else
    /// tells such a group from a whole one.
    /// </summary>
    public bool IsCopyPlanned(ManifestLineKind kind) => kind == (HoldsLiveFiles ? ManifestLineKind.Added : ManifestLineKind.Deleted);
}
