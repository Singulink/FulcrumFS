namespace FulcrumFS;

/// <summary>
/// Identifies the kind of damage that a repository found (see <see cref="RepoCorruptionInfo.Kind"/>).
/// </summary>
/// <remarks>
/// <para>
/// Damage that keeps an operation from completing also makes it throw: <see cref="DanglingAliasException"/> for a dangling alias that the operation
/// was asked to read, <see cref="RepoFileNotFoundException"/> for one that it was asked to make a variant from, as for a source that does not exist,
/// and <see cref="RepoCorruptedException"/> for the other kinds that it cannot read past. Damage that an operation can read past,
/// and damage that the repository finds in its own background work, is only reported.</para>
/// <para>
/// The values 4 and 5 were kinds of damage of format version 2 (<c>RebaseInconsistency</c> and <c>OrphanRebaseMarker</c>), which format version 3
/// cannot have. They are not used again, so a value that an application stored means what it meant.</para>
/// </remarks>
public enum RepoCorruptionKind
{
    /// <summary>
    /// The kind of damage is unknown or unspecified. This is the default value and is not a meaningful kind.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// A variant is an alias whose source data file is missing. The variant does not exist to a reader. See <see cref="DanglingAliasException"/>
    /// and <see cref="DanglingAliasInfo"/> for the data carried alongside this kind.
    /// </summary>
    DanglingAlias,

    /// <summary>
    /// An entry in the group of a file is named as an alias is and cannot be read as one. The repository treats it as nonexistent: the variant it
    /// would belong to, if its name says which, does not exist to a reader.
    /// </summary>
    MalformedAlias,

    /// <summary>
    /// More than one entry in the group of a file maps to the same variant and generation (for example, two data files for the main file, or a data
    /// file and an alias of the same generation of one variant ID). Operations that need that variant throw <see cref="RepoCorruptedException"/>: it
    /// cannot be read safely without manual intervention, but for a replacement of the variant, which stores it anew in place of both. Entries of one
    /// variant with different generations are not damage: they are what a variant that was added again or replaced leaves until the repository has
    /// removed the older ones.
    /// </summary>
    DuplicateVariantEntry,

    /// <summary>
    /// A file of the repository's journal holds damage: content that a write cut short by a crash cannot explain. The journal is where the
    /// repository records its transactions and the files that are deleted. <see cref="RepoCorruptionInfo.JournalFilePath"/> names the file,
    /// <see cref="RepoCorruptionInfo.FileId"/> is <see langword="null"/>, and <see cref="RepoCorruptionInfo.Message"/> says what the repository did
    /// about it. A journal of an earlier format version that an upgrade found damaged is named by the path it was found at, and the message says
    /// where the upgrade then put it.
    /// </summary>
    /// <remarks>
    /// The repository does not act on the damaged part of the file. Where the damage leaves the outcome of a transaction unknown, or keeps a
    /// recorded deletion from being carried out as it stands, the files concerned are treated as indeterminate: they are kept until the
    /// repository's resolver of indeterminate files has decided about them. A file of the journal that cannot be read for an input or output error
    /// is not damage and is not reported as this kind: a housekeeping run counts it in its result and tries it again.
    /// </remarks>
    DamagedJournalFile = 6,

    /// <summary>
    /// A file has no main file in the repository, although it was added and not deleted, or was deleted and is still needed for a backup. Nothing else may be
    /// left of it either; <see cref="RepoCorruptionInfo.Message"/> says which. The backup of the repository found it, and goes on without the file. What a chain of
    /// backups already holds of it stays there.
    /// </summary>
    /// <remarks>
    /// <b>A file that is put back</b> after it was reported is not copied at once: the backup gets it only with the next change of the file. If that change is
    /// its deletion, a restore to a run between the report and the deletion leaves the file out, also where it was back in the repository by then. If it is a
    /// change of a variant, the whole file is copied without a record of its own, and every restore gives it as a live file, one to a run before it was added
    /// included.
    /// </remarks>
    MissingFile = 7,

    /// <summary>
    /// The directory in which the repository keeps how far the backup of each of its targets is was missing, although the repository had made backups. The
    /// repository created it again. A target whose state it held gets a new chain with a new full backup, and the chain that it had is not written to any more,
    /// unless the directory was lost while the instance was running, which then goes on with the chains that it knows.
    /// <see cref="RepoCorruptionInfo.JournalFilePath"/> has the path of the directory, and <see cref="RepoCorruptionInfo.FileId"/> is <see langword="null"/>.
    /// </summary>
    MissingBackupState = 8,

    /// <summary>
    /// A backup of a file has its main file at another length than the repository, or a main file that the repository does not have. A main file never changes,
    /// so one of the two is damaged, and the repository cannot tell which. The backup keeps what it has and goes on.
    /// <see cref="RepoCorruptionInfo.Message"/> gives the lengths and names the target of the backup.
    /// </summary>
    /// <remarks>
    /// If the file in the repository is the damaged one, a restore from the backup has the good copy. If it is the one in the backup, no later backup to the
    /// same chain mends it: a new chain of backups does.
    /// </remarks>
    BackupMismatch = 9,

    /// <summary>
    /// The backup cannot take a file, or a variant of it, because its extension is not well-formed text: it holds an unpaired surrogate, which format version 2
    /// accepted for a new file and format version 3 does not. The file itself is not damaged and can be read. The backup goes on without it, so there is no
    /// copy of it. To have it backed up, add its content again with another extension.
    /// </summary>
    FileNotBackedUp = 10,
}
