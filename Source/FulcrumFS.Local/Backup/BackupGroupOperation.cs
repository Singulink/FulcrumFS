#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS.Backup;

/// <summary>
/// The stages of the copy of a group to a chain, in the order in which they are made (the plan's 10.3). A target keeps an order only across a flush, so the
/// operations of one stage can reach it in any order, and a flush after each stage keeps the stages apart.
/// </summary>
internal enum BackupGroupCopyStage : byte
{
    /// <summary>
    /// Puts the delete markers that have to be there before a data file that they hide: of a retired variant whose backing file the chain does not have yet.
    /// Put after it, the retired variant would be there to a reader of the chain in between. Few copies have this stage.
    /// </summary>
    PutLeadingMarkers,

    /// <summary>
    /// Puts the data files. The only stage that reads the source.
    /// </summary>
    PutDataFiles,

    /// <summary>
    /// Puts the aliases and the other delete markers.
    /// </summary>
    PutAliasesAndMarkers,

    /// <summary>
    /// Deletes the aliases that the chain is not to hold any more.
    /// </summary>
    DeleteAliases,

    /// <summary>
    /// Deletes the data files that the chain is not to hold any more, and what else is in its copy that does not belong there.
    /// </summary>
    DeleteDataFiles,

    /// <summary>
    /// Deletes the delete markers that hide nothing any more.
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
internal readonly record struct BackupGroupOperation(BackupGroupCopyStage Stage, string Name, long Length)
{
    /// <summary>
    /// Gets a value indicating whether the operation puts the entry, in place of one of that name if the chain has it. Otherwise it deletes it.
    /// </summary>
    public bool IsPut => Stage <= BackupGroupCopyStage.PutAliasesAndMarkers;

    /// <summary>
    /// Gets a value indicating whether what is put is the content of the source file of that name. Every other put is of an empty entry, whose name says all,
    /// and which the source need not have.
    /// </summary>
    public bool IsFromSource => Stage is BackupGroupCopyStage.PutDataFiles;
}
