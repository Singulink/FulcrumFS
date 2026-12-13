namespace FulcrumFS.Journal;

/// <summary>
/// What the journal says of a file for the flags of an enumeration (the plan's section 13): whether the file's deletion is pending, and whether it is
/// indeterminate. A file can be both, and a file that the journal does not name is neither.
/// </summary>
/// <remarks>
/// <see cref="JournalFileFlagsReader"/> says which line, file or state gives which flag. The whole-file delete marker gives
/// <see cref="PendingDeletion"/> as well, which is not the journal's to say: the enumeration looks for it in each group it lists.
/// </remarks>
[Flags]
internal enum JournalFileFlags : byte
{
    /// <summary>
    /// The journal says nothing of the file that makes it pending deletion or indeterminate.
    /// </summary>
    None = 0,

    /// <summary>
    /// The file's deletion has committed and the removal of its group is pending.
    /// </summary>
    PendingDeletion = 1,

    /// <summary>
    /// Whether the application's database references the file is not known: a transaction that adds or deletes it has not finished, or is lost.
    /// </summary>
    Indeterminate = 2,
}
