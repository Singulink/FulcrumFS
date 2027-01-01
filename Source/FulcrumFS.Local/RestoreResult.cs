namespace FulcrumFS;

/// <summary>
/// Describes what a restore from a chain of backups wrote (see <see cref="FileRepoBackup.RestoreAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Damage in the chain does not stop a restore,</b> which makes what it can of the chain. So whoever decides about the use of the restored repository looks
/// at the result first:</para>
/// <list type="bullet">
/// <item><see cref="MissingFiles"/>, <see cref="FileProblems"/> and <see cref="Gaps"/> are empty for a chain without damage.
/// <see cref="PossiblyMissingFiles"/> can have files that are rightly gone, which they almost certainly are if <see cref="SizeCheck"/> is
/// <see cref="RestoreSizeCheck.Passed"/>.</item>
/// <item><see cref="SizeCheck"/> is <see cref="RestoreSizeCheck.Passed"/>. It is the only sign of the loss of a file that no run still kept for the retention
/// has recorded, which most files are.</item>
/// <item><see cref="FilesWithoutChecksum"/> is zero. Any other number is no damage, but nothing is known of the content of that many files: a clean result does
/// not say that it is right.</item>
/// </list>
/// <para>
/// <b>A restored repository with all of this</b> has every file that the chain is to have, with the content that was backed up and with its variants as of the
/// chain's newest run, but for what has no size.</para>
/// <para>
/// <b>What the size does not show:</b> the loss of an empty file, of a variant that has the content of another one, or of the mark that a variant was deleted;
/// content that was changed and has the length it had; and anything at all in a chain that a backup was being written to when it ended, or whose records are
/// damaged where the comparison needs them.</para>
/// </remarks>
public sealed class RestoreResult
{
    internal RestoreResult(Guid repositoryId, long firstRun, long lastRun)
    {
        RepositoryId = repositoryId;
        FirstRun = firstRun;
        LastRun = lastRun;
    }

    /// <summary>
    /// Gets the ID of the restored repository: that of the repository that the chain belongs to for <see cref="RestoreIdentity.Replace"/>, and a new one for
    /// <see cref="RestoreIdentity.Copy"/>.
    /// </summary>
    public Guid RepositoryId { get; }

    /// <summary>
    /// Gets the first run of the restore, as it was given. Every file that was added, deleted or resolved from this run to <see cref="LastRun"/> is
    /// indeterminate in the restored repository.
    /// </summary>
    public long FirstRun { get; }

    /// <summary>
    /// Gets the last run whose files were restored. It is one less than <see cref="FirstRun"/> if the restore had no run to put to the database.
    /// </summary>
    /// <remarks>
    /// It says which files the repository has. The variants of a file are always the ones that the chain got last, also if that was in a later run: a chain keeps
    /// one state of each file.
    /// </remarks>
    public long LastRun { get; }

    /// <summary>
    /// Gets the number of files that were restored, those that are indeterminate included. The variants of a file are not counted.
    /// </summary>
    public long RestoredFiles { get; internal set; }

    /// <summary>
    /// Gets the number of bytes that were restored, those of the variants included.
    /// </summary>
    public long RestoredBytes { get; internal set; }

    /// <summary>
    /// Gets the number of files that are indeterminate in the restored repository, which its resolver of indeterminate files is asked about (see
    /// <see cref="FileRepoOptions.IndeterminateFileResolver"/>).
    /// </summary>
    public long IndeterminateFiles { get; internal set; }

    /// <summary>
    /// Gets the number of files that the chain holds and that were not restored: those that were deleted before <see cref="FirstRun"/> or added after
    /// <see cref="LastRun"/>.
    /// </summary>
    public long LeftOutFiles { get; internal set; }

    /// <summary>
    /// Gets the files that belong in the restored repository and whose main file it does not have, ordered as the repository stores them: the chain has none, or
    /// a damaged one (see <see cref="FileProblems"/>). Empty if there are none, as in every chain that is not damaged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file of which the chain has nothing can only be named if a backup run still kept for the retention has recorded it. For any other file its loss shows in
    /// <see cref="SizeCheck"/> alone.</para>
    /// <para>
    /// If the chain holds variants of a file that is named here, they were restored without it, and are only there on the disk: a repository gives no variant
    /// of a file that has no main file. Nothing at all is restored of a file that is indeterminate and whose main file is damaged or cannot be read. <b>One
    /// that is indeterminate and has no main file in the chain is deleted by the first housekeeping run without a question,</b> as a file that nothing is left
    /// of but its variants.</para>
    /// <para>
    /// With a gap in the records (see <see cref="Gaps"/>) a file can be named here that was deleted and has expired.</para>
    /// </remarks>
    public IReadOnlyList<FileId> MissingFiles { get; internal init; } = [];

    /// <summary>
    /// Gets the files of which the chain has nothing and which it may have lost, ordered as the repository stores them. Nothing was restored of them.
    /// </summary>
    /// <remarks>
    /// The records that are left say that such a file was deleted in <see cref="FirstRun"/> or later, so the restored database can reference it. But an
    /// interrupted housekeeping run is followed by one that records its deletions again. If the first record has expired, the file is rightly gone from the
    /// chain, and nothing tells that from a loss for sure. The size does almost always: if <see cref="SizeCheck"/> is <see cref="RestoreSizeCheck.Passed"/>,
    /// nothing is lost that has one, and the files are rightly gone. The restored database tells in any case: a file that it does not reference is not missed.
    /// A file can also be named here of which an expired record, left by an interrupted removal, says only that it was there. It was deleted and has expired since,
    /// or it is lost.
    /// </remarks>
    public IReadOnlyList<FileId> PossiblyMissingFiles { get; internal init; } = [];

    /// <summary>
    /// Gets what is wrong with files that the chain holds, ordered as the repository stores them. Empty if there is nothing, as in every chain that is not
    /// damaged and that no backup was being written to when the repository was lost. A backup that did not finish can leave variants in a state that cannot be
    /// read, which the next one would have repaired and which are named here.
    /// </summary>
    public IReadOnlyList<RestoreFileProblem> FileProblems { get; internal init; } = [];

    /// <summary>
    /// Gets the backup runs whose record is missing from the chain or damaged, in their order. Empty if there are none, as in every chain that is not damaged.
    /// </summary>
    /// <remarks>
    /// What such a run recorded is not known. <b>A file that was deleted in it can be back</b> in the restored repository although nothing references it, one
    /// that was added in it can be there although it was added after <see cref="LastRun"/>, and either can be missing from the indeterminate files. No file
    /// that the chain holds is left out because of a gap. A backup that did not finish and whose plan is damaged is named as well: files that it had begun to
    /// add can be in the repository. The record of a run that has expired is not missed, since it is removed with what was deleted in the run: if some of that
    /// is still there, it can be back as well.
    /// </remarks>
    public IReadOnlyList<BackupChainGap> Gaps { get; internal init; } = [];

    /// <summary>
    /// Gets whether the chain holds as many bytes as it records.
    /// </summary>
    public RestoreSizeCheck SizeCheck { get; internal set; }

    /// <summary>
    /// Gets how many bytes the chain at least lacks of what it records if <see cref="SizeCheck"/> is <see cref="RestoreSizeCheck.BytesMissing"/>, and zero
    /// otherwise. Which files they are of is not known, but for those that <see cref="MissingFiles"/> names.
    /// </summary>
    public long MissingBytes { get; internal set; }

    /// <summary>
    /// Gets the number of restored main files and variants that the backup target has no checksum for, so that only their length was checked. Whether a target
    /// has checksums depends on the target and its settings, so this is no damage.
    /// </summary>
    public long FilesWithoutChecksum { get; internal set; }
}
