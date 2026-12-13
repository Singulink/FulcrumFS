namespace FulcrumFS;

/// <summary>
/// Identifies the kind of damage that a repository found (see <see cref="RepoCorruptionInfo.Kind"/>).
/// </summary>
/// <remarks>
/// Damage that keeps an operation from completing also makes it throw: <see cref="DanglingAliasException"/> for a dangling alias that the operation
/// was asked to read, <see cref="RepoFileNotFoundException"/> for one that it was asked to make a variant from, as for a source that does not exist,
/// and <see cref="RepoCorruptedException"/> for the other kinds that it cannot read past. Damage that an operation can read past,
/// and damage that the repository finds in its own background work, is only reported.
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
    /// More than one entry in the group of a file maps to the same variant (for example, two data files for the main file, or a data file and an
    /// alias for one variant ID). Operations that need that variant throw <see cref="RepoCorruptedException"/>: it cannot be read safely without
    /// manual intervention.
    /// </summary>
    DuplicateVariantEntry,

    /// <summary>
    /// A rebase operation cannot be resumed because required files are missing (for example, the chosen survivor has neither a materialized data file nor
    /// an alias marker, or the source data file is missing while the chosen variant is still an unmaterialized alias). Operations that surface this kind
    /// throw <see cref="RepoCorruptedException"/>. Only <see cref="ILegacyFileRepo"/> implementations report this kind.
    /// </summary>
    RebaseInconsistency,

    /// <summary>
    /// A rebase marker was observed whose source data, chosen data, and surviving alias dependents are all gone - leaving the marker with no derivable
    /// source extension and nothing to fork. The marker is residue from a rebase whose final marker-delete step was skipped or lost, and the cleaner will
    /// physically remove it. Surfaced for visibility only; no exception is thrown. Only <see cref="ILegacyFileRepo"/> implementations report this kind.
    /// </summary>
    OrphanRebaseMarker,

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
    DamagedJournalFile,
}
