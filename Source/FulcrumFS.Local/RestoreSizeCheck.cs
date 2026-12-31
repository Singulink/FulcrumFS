namespace FulcrumFS;

/// <summary>
/// Specifies what a restore found when it compared the size of the files in the chain with the size that the chain records (see
/// <see cref="RestoreResult.SizeCheck"/>).
/// </summary>
/// <remarks>
/// Files that have expired and that an interrupted removal has left in the chain are not counted: the chain does not record them any more. Nor are entries with
/// a name that the library does not know, which no backup puts there.
/// </remarks>
public enum RestoreSizeCheck
{
    /// <summary>
    /// The chain holds as much as it records.
    /// </summary>
    Passed,

    /// <summary>
    /// The chain holds more than it records. Something was put into it, or the record of an expired run is gone while files that were deleted in it are still
    /// there. Or the first full backup of the chain was complete but for its last step in the repository, and was interrupted when it was made again: what that
    /// had copied is not recorded yet. It says nothing about a loss: one of fewer bytes than the chain has too many is hidden by them.
    /// </summary>
    MoreThanRecorded,

    /// <summary>
    /// The chain holds less than it records: files or parts of them are gone from it (see <see cref="RestoreResult.MissingBytes"/>).
    /// </summary>
    BytesMissing,

    /// <summary>
    /// The size could not be compared, because a backup was being written to the chain when it ended, and how far it had come is not recorded. Files can be
    /// missing without anything that says so. Variants that this backup was changing can be missing as well, or be those from before it.
    /// </summary>
    NotCheckedUnfinishedBackup,

    /// <summary>
    /// The size could not be compared, because a record is damaged that it takes: that of the newest run, which says by how much the run changed the size, or
    /// that of an expired run, which says which files are left of an interrupted removal. Files can be missing without anything that says so.
    /// </summary>
    NotCheckedDamagedRecord,
}
