using System.Globalization;

namespace FulcrumFS.Backup;

/// <summary>
/// A line of a manifest: a kind, the run it came from and a file, and but for a <see cref="ManifestLineKind.Resolved"/> line the size of the file's group.
/// </summary>
/// <remarks>
/// <b>Lines compare in the order of the file:</b> by file (see <see cref="BackupFileOrder"/>), then by run, then by kind in the order of the letters, which is
/// <c>A</c>, <c>D</c>, <c>R</c>. So of several deletions of a file the first one read is the earliest. The default value is not a line.
/// </remarks>
internal readonly record struct ManifestLine : IComparable<ManifestLine>
{
    private ManifestLine(ManifestLineKind kind, long run, Guid fileGuid, long bytes)
    {
        BackupText.ThrowIfNotRun(run);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));

        Kind = kind;
        Run = run;
        FileGuid = fileGuid;
        Bytes = bytes;
    }

    /// <summary>
    /// Gets the kind of the line.
    /// </summary>
    public ManifestLineKind Kind { get; }

    /// <summary>
    /// Gets the number of the run that the line came from. In a merged manifest the lines come from several.
    /// </summary>
    public long Run { get; }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file the line is about.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets the size of the file's group in the chain, in bytes. Zero for a <see cref="ManifestLineKind.Resolved"/> line, which has none.
    /// </summary>
    public long Bytes { get; }

    /// <summary>
    /// Creates a line that says the chain got the group with the run, or in a chain of deleted files only that the file was added (see
    /// <see cref="BackupContentRules.IsRecordedAsAdded"/>).
    /// </summary>
    public static ManifestLine Added(long run, Guid fileGuid, long bytes) => new(ManifestLineKind.Added, run, fileGuid, bytes);

    /// <summary>
    /// Creates a line that says the file was deleted in the run.
    /// </summary>
    public static ManifestLine Deleted(long run, Guid fileGuid, long bytes) => new(ManifestLineKind.Deleted, run, fileGuid, bytes);

    /// <summary>
    /// Creates a line that says the file was indeterminate and was resolved in the run.
    /// </summary>
    public static ManifestLine Resolved(long run, Guid fileGuid) => new(ManifestLineKind.Resolved, run, fileGuid, 0);

    /// <summary>
    /// Returns the line with another size, or the line as it is if its kind has none.
    /// </summary>
    public ManifestLine WithBytes(long bytes) => Kind is ManifestLineKind.Resolved ? this : new(Kind, Run, FileGuid, bytes);

    /// <inheritdoc/>
    public int CompareTo(ManifestLine other)
    {
        int result = BackupFileOrder.Compare(FileGuid, other.FileGuid);

        if (result is 0)
            result = Run.CompareTo(other.Run);

        return result is not 0 ? result : Kind.CompareTo(other.Kind);
    }

    /// <summary>
    /// Returns the text of the line.
    /// </summary>
    public override string ToString()
    {
        return Kind is ManifestLineKind.Resolved
            ? string.Create(CultureInfo.InvariantCulture, $"{(char)Kind} {Run:D10} {FileGuid:D}")
            : string.Create(CultureInfo.InvariantCulture, $"{(char)Kind} {Run:D10} {FileGuid:D} {Bytes}");
    }
}

/// <summary>
/// The kind of a line of a manifest. It is the line's first character.
/// </summary>
internal enum ManifestLineKind : byte
{
    /// <summary>
    /// The chain got the group with the run. In a chain of deleted files only, which gets a group with its deletion: the file was added in the run, and nothing had
    /// said before that it was there. Its size is then zero.
    /// </summary>
    Added = (byte)'A',

    /// <summary>
    /// The file was deleted in the run.
    /// </summary>
    Deleted = (byte)'D',

    /// <summary>
    /// The file was indeterminate and was resolved in the run.
    /// </summary>
    Resolved = (byte)'R',
}
