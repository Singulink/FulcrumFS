#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS.Backup;

/// <summary>
/// The stages of the copy of a group to a chain, in the order in which they are made (the plan's 10.3). A target keeps an order only across a flush, so the
/// operations of one stage can reach it in any order, and a flush after each stage keeps the stages apart.
/// </summary>
internal enum BackupGroupCopyStage : byte
{
    /// <summary>
    /// Puts the delete markers that have to be there before one of the next two stages: above a data file that is put and that they hide, such as the backing
    /// file of a retired variant, and above what an alias of the next stage leaves of its variant. Put later, a reader of the chain would find a variant in
    /// between that is not there, or an older generation of it. Few copies have this stage.
    /// </summary>
    PutLeadingMarkers,

    /// <summary>
    /// Deletes the aliases that the chain is not to hold any more and whose data file is replaced in the next stage. Deleted after it, their variant would have
    /// the content of another in between. Few copies have this stage.
    /// </summary>
    DeleteLeadingAliases,

    /// <summary>
    /// Puts the data files. The only stage that reads the source.
    /// </summary>
    PutDataFiles,

    /// <summary>
    /// Puts the aliases and the other delete markers.
    /// </summary>
    PutAliasesAndMarkers,

    /// <summary>
    /// Deletes the other aliases that the chain is not to hold any more.
    /// </summary>
    DeleteAliases,

    /// <summary>
    /// Deletes the data files of variants that the chain is not to hold any more. A main file is never one of them.
    /// </summary>
    DeleteDataFiles,

    /// <summary>
    /// Deletes the delete markers that hide nothing any more, and those that were put to cover this copy.
    /// </summary>
    DeleteMarkers,
}

/// <summary>
/// One operation of the copy of a group to a chain (see <see cref="BackupGroupCopyPlan"/>).
/// </summary>
/// <param name="Stage">The stage that the operation belongs to, which says what it does.</param>
/// <param name="Name">The name of the entry in the group: the key relative to the key of the group (see <see cref="BackupChainLayout.GetGroupKey"/>).</param>
/// <param name="Length">The length of the data file that is put; 0 for an alias or a delete marker that is put, which is put empty; and for a deletion the
/// length of what is deleted.</param>
/// <param name="WriteTimeUtc">The write time that the source file had when it was listed; <see langword="null"/> for everything that does not come from the
/// source.</param>
internal readonly record struct BackupGroupOperation(BackupGroupCopyStage Stage, string Name, long Length, DateTime? WriteTimeUtc = null)
{
    /// <summary>
    /// Gets a value indicating whether the operation puts the entry, in place of one of that name if the chain has it. Otherwise it deletes it.
    /// </summary>
    public bool IsPut => Stage is BackupGroupCopyStage.PutLeadingMarkers or BackupGroupCopyStage.PutDataFiles or BackupGroupCopyStage.PutAliasesAndMarkers;

    /// <summary>
    /// Gets a value indicating whether what is put is the content of the source file of that name. Every other put is of an empty entry, whose name says all,
    /// and which the source need not have.
    /// </summary>
    public bool IsFromSource => Stage is BackupGroupCopyStage.PutDataFiles;
}
