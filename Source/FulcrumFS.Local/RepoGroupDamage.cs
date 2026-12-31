#pragma warning disable SA1649 // File name should match first type name

using System.Diagnostics;

namespace FulcrumFS;

/// <summary>
/// What is wrong in a group that a read found (see <see cref="RepoGroupDamage"/>).
/// </summary>
internal enum RepoGroupDamageKind : byte
{
    /// <summary>
    /// An alias whose data file was not in the group in two listings in a row. Its variant does not exist to a reader. The public kind
    /// <see cref="RepoCorruptionKind.DanglingAlias"/>.
    /// </summary>
    DanglingAlias,

    /// <summary>
    /// An entry whose name ends as an alias's does and does not parse as one. The variant it would belong to, if its name gives one, does not exist to
    /// a reader. The public kind <see cref="RepoCorruptionKind.MalformedAlias"/>.
    /// </summary>
    MalformedAlias,

    /// <summary>
    /// Two entries of one variant of the same generation, its highest, that are not its delete marker, or two main files, in two listings in a row.
    /// The slot cannot be read. The public kind <see cref="RepoCorruptionKind.DuplicateVariantEntry"/>, which means that in format version 3 (the plan's
    /// section 13): entries of different generations are the normal state of a variant that was added again after its retirement, and two entries of a lower
    /// generation are leftover, which nothing reads.
    /// </summary>
    DuplicateEntry,

    /// <summary>
    /// The group of a file is in neither the files directory nor the retained directory, and the file is not deleted, or is deleted and its backup still needed
    /// it. Only the work on a backup target finds it, which goes by what a change set says of the file. The public kind
    /// <see cref="RepoCorruptionKind.MissingFile"/>.
    /// </summary>
    MissingGroup,

    /// <summary>
    /// The group of a file is there and has no main file. Only the work on a backup target reports it: to a reader the file does not exist. The public kind
    /// <see cref="RepoCorruptionKind.MissingFile"/>.
    /// </summary>
    MissingMainFile,

    /// <summary>
    /// A chain of backups has a main file at another length than the repository, or one that the repository does not have. Only the work on a backup target
    /// finds it. The public kind <see cref="RepoCorruptionKind.BackupMismatch"/>.
    /// </summary>
    BackupMismatch,

    /// <summary>
    /// An entry whose name has no key in a backup chain (see <see cref="BackupChainLayout.IsKey"/>), since its extension is not well-formed text. Only the work
    /// on a backup target finds it. The public kind <see cref="RepoCorruptionKind.FileNotBackedUp"/>.
    /// </summary>
    NoBackupKey,
}

/// <summary>
/// Damage that a read of a group found: its kind, the file, the variant and the entries. It is data: whatever reads the group raises nothing, and the
/// call that read it raises it as its own corruption event once its own work is done (the plan's 15.1 rule 4; see
/// <see cref="RepoEvents.RaiseOwnCorruption"/>).
/// </summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="FileId">The ID of the file whose group holds it.</param>
/// <param name="VariantId">The variant whose slot holds it; <see langword="null"/> for the main file, and for a malformed alias whose name gives no
/// variant.</param>
/// <param name="EntryName">The name of the entry in the group: the alias, or the first of two entries in ordinal order. Empty for a group or a main file that
/// is missing. For a mismatch with a backup, the main file of the chain.</param>
/// <param name="OtherEntryName">For two entries, the second in ordinal order; <see langword="null"/> otherwise.</param>
/// <param name="SourceVariantId">For a dangling alias, the variant whose data file it names, or <see langword="null"/> for the main file.</param>
/// <param name="SourceExtension">For a dangling alias, the extension of the data file it names, with its dot, or empty; <see langword="null"/>
/// otherwise.</param>
/// <param name="Length">For a mismatch with a backup, the length of the main file in the repository, or <see langword="null"/> if it is not there;
/// <see langword="null"/> otherwise.</param>
/// <param name="BackupLength">For a mismatch with a backup, the length of the main file in the chain; <see langword="null"/> otherwise.</param>
/// <param name="TargetId">For a mismatch with a backup, the ID of the target that has the chain, which whoever reports the damage gives;
/// <see langword="null"/> otherwise.</param>
/// <remarks>
/// The public <see cref="RepoCorruptionInfo"/> is made from this (see <see cref="ToCorruptionInfo"/>). A read-only instance, which has no owner and so
/// no <see cref="RepoEvents"/>, makes it in the same way from what its reads return (see <see cref="RepoGroupReader"/>).
/// </remarks>
internal readonly record struct RepoGroupDamage(
    RepoGroupDamageKind Kind,
    FileId FileId,
    string? VariantId,
    string EntryName,
    string? OtherEntryName = null,
    string? SourceVariantId = null,
    string? SourceExtension = null,
    long? Length = null,
    long? BackupLength = null,
    string? TargetId = null)
{
    /// <summary>
    /// Gets a description of the damage for a log, in the words of the corruption events of format version 2.
    /// </summary>
    public string Message => Kind switch
    {
        RepoGroupDamageKind.DanglingAlias =>
            $"File ID '{FileId}' variant '{VariantId}' is an alias whose source ({DescribeSource(SourceVariantId)}) was not found.",
        RepoGroupDamageKind.MalformedAlias => $"File ID '{FileId}' alias marker '{EntryName}' is malformed; treating as nonexistent.",
        RepoGroupDamageKind.MissingGroup =>
            $"File ID '{FileId}' has no files in the repository, although it has to have them. The backup goes on without it.",
        RepoGroupDamageKind.MissingMainFile => $"File ID '{FileId}' has no main file in the repository. The backup goes on without it.",
        RepoGroupDamageKind.BackupMismatch when Length is null =>
            $"File ID '{FileId}' has the main file '{EntryName}' with {BackupLength} bytes in {DescribeBackup(TargetId)}, and the repository does not " +
            "have it. The backup keeps it.",
        RepoGroupDamageKind.BackupMismatch =>
            $"File ID '{FileId}' has the main file '{EntryName}' with {Length} bytes in the repository and with {BackupLength} bytes in " +
            $"{DescribeBackup(TargetId)}, so one of the two is damaged. The backup keeps what it has.",
        RepoGroupDamageKind.NoBackupKey =>
            $"File ID '{FileId}' {DescribeSlot(VariantId)} is not backed up, because the extension of '{EntryName}' is not well-formed text.",
        _ => $"File ID '{FileId}' has multiple files mapping to {DescribeSlot(VariantId)}: '{EntryName}', '{OtherEntryName}'.",
    };

    /// <summary>
    /// Returns what <see cref="RepoEvents.CorruptionDetected"/> is told of the damage: the public kind that each value of <see cref="RepoGroupDamageKind"/>
    /// names, the file ID, the variant ID, for a malformed alias too where its name gives one, and <see cref="Message"/>.
    /// </summary>
    public RepoCorruptionInfo ToCorruptionInfo()
    {
        var kind = Kind switch
        {
            RepoGroupDamageKind.DanglingAlias => RepoCorruptionKind.DanglingAlias,
            RepoGroupDamageKind.MalformedAlias => RepoCorruptionKind.MalformedAlias,
            RepoGroupDamageKind.DuplicateEntry => RepoCorruptionKind.DuplicateVariantEntry,
            RepoGroupDamageKind.MissingGroup or RepoGroupDamageKind.MissingMainFile => RepoCorruptionKind.MissingFile,
            RepoGroupDamageKind.BackupMismatch => RepoCorruptionKind.BackupMismatch,
            RepoGroupDamageKind.NoBackupKey => RepoCorruptionKind.FileNotBackedUp,
            _ => throw new UnreachableException($"A kind of group damage that has no kind of corruption: {Kind}."),
        };

        return new RepoCorruptionInfo(kind, FileId, VariantId, Message);
    }

    /// <summary>
    /// Returns the damage of a file whose group is not in the repository and has to be.
    /// </summary>
    public static RepoGroupDamage ForMissingGroup(FileId fileId) => new(RepoGroupDamageKind.MissingGroup, fileId, null, string.Empty);

    /// <summary>
    /// Returns the damage of a file whose group has no main file.
    /// </summary>
    public static RepoGroupDamage ForMissingMainFile(FileId fileId) => new(RepoGroupDamageKind.MissingMainFile, fileId, null, string.Empty);

    /// <summary>
    /// Returns the damage of a file whose main file in a chain of backups is not as the repository has it.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="entryName">The name of the main file in the chain.</param>
    /// <param name="length">The length of the main file of that name in the repository, or <see langword="null"/> if it has none.</param>
    /// <param name="backupLength">The length of the main file in the chain.</param>
    public static RepoGroupDamage ForBackupMismatch(FileId fileId, string entryName, long? length, long backupLength)
    {
        return new(RepoGroupDamageKind.BackupMismatch, fileId, null, entryName, Length: length, BackupLength: backupLength);
    }

    /// <summary>
    /// Returns the damage that a slot holds, or <see langword="null"/> if it holds none: a slot that is
    /// <see cref="RepoVariantSlotKind.DanglingAlias"/>, <see cref="RepoVariantSlotKind.MalformedAlias"/> or <see cref="RepoVariantSlotKind.Duplicate"/>
    /// holds damage, and any other none.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The normalized ID of the variant whose slot it is, or <see langword="null"/> for the slot of the main file.</param>
    /// <param name="slot">The slot, from a steady read for a dangling alias or a duplicate (see <see cref="RepoGroupListing.ReadSteady"/>).</param>
    public static RepoGroupDamage? FromSlot(FileId fileId, string? variantId, RepoVariantSlot slot) => slot.Kind switch
    {
        RepoVariantSlotKind.DanglingAlias =>
            new(RepoGroupDamageKind.DanglingAlias, fileId, variantId, slot.Name!, null, slot.SourceVariantId, slot.SourceExtension),
        RepoVariantSlotKind.MalformedAlias => new(RepoGroupDamageKind.MalformedAlias, fileId, variantId, slot.Name!),
        RepoVariantSlotKind.Duplicate => new(RepoGroupDamageKind.DuplicateEntry, fileId, variantId, slot.Name!, slot.OtherName),
        _ => null,
    };

    /// <summary>
    /// Adds the damage that a slot holds to what a call has found, unless it holds none or the call has found it already: a call can read a slot more
    /// than once, as an add that starts again from its source does, and reports each damage once.
    /// </summary>
    /// <returns>The damage, or <see langword="null"/> if the slot holds none.</returns>
    public static RepoGroupDamage? AddFromSlot(List<RepoGroupDamage> found, FileId fileId, string? variantId, RepoVariantSlot slot)
    {
        if (FromSlot(fileId, variantId, slot) is not { } damage)
            return null;

        if (!found.Contains(damage))
            found.Add(damage);

        return damage;
    }

    /// <summary>
    /// Creates the exception that a call throws for a slot that cannot be read because it holds two entries, as format version 2 throws it.
    /// </summary>
    public RepoCorruptedException CreateException()
    {
        return new RepoCorruptedException(
            $"Multiple data files found for '{VariantId ?? FileRepoPaths.MainFileName}' in file group of file ID '{FileId}': '{EntryName}', " +
            $"'{OtherEntryName}'. This indicates repository corruption.");
    }

    private static string DescribeSource(string? sourceVariantId) => sourceVariantId is null ? "main file" : $"variant '{sourceVariantId}'";

    private static string DescribeBackup(string? targetId) => targetId is null ? "a backup" : $"the backup on the target '{targetId}'";

    private static string DescribeSlot(string? variantId) => variantId is null ? "main file" : $"variant '{variantId}'";
}
