namespace FulcrumFS;

/// <summary>
/// Specifies what a restore found wrong with an entry in the group of a file (see <see cref="RestoreFileProblem"/>).
/// </summary>
public enum RestoreFileProblemKind
{
    /// <summary>
    /// The content is not what the backup target says it is, also when it was read a second time. The entry was left out: the main file of the file, or the
    /// variant. Nothing else takes its place: an older state of the variant that the chain holds is not shown.
    /// </summary>
    DamagedContent,

    /// <summary>
    /// The content could not be read, also when that was tried again at once and once more after all other files, although the rest of the chain could be, as with
    /// a damaged part of a disk or a file that the process has no access to. The entry was left out, as one with <see cref="DamagedContent"/> is. <b>The cause can
    /// be temporary,</b> such as a target that comes and goes: another restore may get the file.
    /// </summary>
    UnreadableContent,

    /// <summary>
    /// The target has more than one checksum for the content, so it was restored without a check. It can be damaged.
    /// </summary>
    UnclearChecksum,

    /// <summary>
    /// The entry marks the whole file as deleted, which nothing in a chain does: a chain records a deletion elsewhere. It was left out, and the file was
    /// restored.
    /// </summary>
    DeletionMarker,

    /// <summary>
    /// The entry has a name that the library does not know. It was left out.
    /// </summary>
    UnknownEntry,

    /// <summary>
    /// More than one entry stands for the main file, or for the same variant. All of them were restored, and the repository can read none of them until all but
    /// one are removed (see <see cref="RepoCorruptionKind.DuplicateVariantEntry"/>). Which is the right one is not known: the chain does not record it. If one of
    /// them was left out for another problem, no other is read in its place: another main file is left out as well, and the variant does not exist.
    /// </summary>
    DuplicateEntry,

    /// <summary>
    /// The variant is an alias whose source is not there, so it cannot be read (see <see cref="RepoCorruptionKind.DanglingAlias"/>). The alias was restored.
    /// </summary>
    DanglingAlias,

    /// <summary>
    /// The entry is named as an alias is and cannot be read as one (see <see cref="RepoCorruptionKind.MalformedAlias"/>). It was restored.
    /// </summary>
    MalformedAlias,
}
