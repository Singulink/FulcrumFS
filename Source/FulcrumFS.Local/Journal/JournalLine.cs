namespace FulcrumFS.Journal;

/// <summary>
/// The kind of a line of a record, which is a lost file or a waiting file. It is the line's first character.
/// </summary>
internal enum JournalLineKind : byte
{
    /// <summary>
    /// The transaction added the file.
    /// </summary>
    Add = (byte)'A',

    /// <summary>
    /// The transaction deleted the file, or a resolution answered that it is to be deleted.
    /// </summary>
    Delete = (byte)'D',

    /// <summary>
    /// A resolution answered that the file is kept. Written by a run under a backup policy only.
    /// </summary>
    Keep = (byte)'K',

    /// <summary>
    /// The deletion of the file was reported to the backup in the run whose number the line carries, and its group could not be moved out yet: only the
    /// removal is left to do. Written by a run under a backup policy only.
    /// </summary>
    Stuck = (byte)'S',
}

/// <summary>
/// A line of a record, which is a lost file or a waiting file: a kind and a file, and for a <see cref="JournalLineKind.Stuck"/> line the number of the run that reported the deletion.
/// </summary>
/// <remarks>
/// The file is held as the <see cref="Guid"/> of its ID and not as a <see cref="FileId"/>, which is a class, so that reading a record allocates nothing for
/// each line and a line can be the key of a collection without an object behind it. <see cref="GetFileId"/> creates the ID where one is needed.
/// </remarks>
internal readonly struct JournalLine : IEquatable<JournalLine>
{
    private JournalLine(JournalLineKind kind, Guid fileGuid, long run)
    {
        Kind = kind;
        FileGuid = fileGuid;
        Run = run;
    }

    /// <summary>
    /// Gets the kind of the line.
    /// </summary>
    public JournalLineKind Kind { get; }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file the line is about.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets the number of the run that reported the deletion, for a <see cref="JournalLineKind.Stuck"/> line; zero for the other kinds.
    /// </summary>
    public long Run { get; }

    public static bool operator ==(JournalLine left, JournalLine right) => left.Equals(right);

    public static bool operator !=(JournalLine left, JournalLine right) => !left.Equals(right);

    /// <summary>
    /// Creates a line that says the transaction added the file.
    /// </summary>
    public static JournalLine Add(Guid fileGuid) => Create(JournalLineKind.Add, fileGuid, 0);

    /// <summary>
    /// Creates a line that says the file is deleted.
    /// </summary>
    public static JournalLine Delete(Guid fileGuid) => Create(JournalLineKind.Delete, fileGuid, 0);

    /// <summary>
    /// Creates a line that says a resolution kept the file.
    /// </summary>
    public static JournalLine Keep(Guid fileGuid) => Create(JournalLineKind.Keep, fileGuid, 0);

    /// <summary>
    /// Creates a line that says the deletion of the file was reported in the specified run and only its removal is left.
    /// </summary>
    public static JournalLine Stuck(Guid fileGuid, long run)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(run);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(run, JournalRecordFormat.MaxRun);

        return Create(JournalLineKind.Stuck, fileGuid, run);
    }

    /// <summary>
    /// Creates the ID of the file the line is about. This allocates, so it is for the lines that are acted on and not for every line that is read.
    /// </summary>
    public FileId GetFileId() => new(FileGuid);

    /// <inheritdoc/>
    public bool Equals(JournalLine other) => Kind == other.Kind && Run == other.Run && FileGuid == other.FileGuid;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalLine other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, FileGuid, Run);

    /// <inheritdoc/>
    public override string ToString() => Kind is JournalLineKind.Stuck ? $"{(char)Kind} {FileGuid:D} {Run:D10}" : $"{(char)Kind} {FileGuid:D}";

    private static JournalLine Create(JournalLineKind kind, Guid fileGuid, long run)
    {
        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));

        return new JournalLine(kind, fileGuid, run);
    }
}
