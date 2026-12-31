namespace FulcrumFS.Journal;

/// <summary>
/// A line of a record, which is a lost file or a waiting file: a kind and a file.
/// </summary>
/// <remarks>
/// The file is held as the <see cref="Guid"/> of its ID and not as a <see cref="FileId"/>, which is a class, so that reading a record allocates nothing for
/// each line and a line can be the key of a collection without an object behind it. <see cref="GetFileId"/> creates the ID where one is needed.
/// </remarks>
internal readonly struct JournalLine : IEquatable<JournalLine>
{
    private JournalLine(JournalLineKind kind, Guid fileGuid)
    {
        Kind = kind;
        FileGuid = fileGuid;
    }

    /// <summary>
    /// Gets the kind of the line.
    /// </summary>
    public JournalLineKind Kind { get; }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file the line is about.
    /// </summary>
    public Guid FileGuid { get; }

    public static bool operator ==(JournalLine left, JournalLine right) => left.Equals(right);

    public static bool operator !=(JournalLine left, JournalLine right) => !left.Equals(right);

    /// <summary>
    /// Creates a line that says the transaction added the file.
    /// </summary>
    public static JournalLine Add(Guid fileGuid) => Create(JournalLineKind.Add, fileGuid);

    /// <summary>
    /// Creates a line that says the file is deleted.
    /// </summary>
    public static JournalLine Delete(Guid fileGuid) => Create(JournalLineKind.Delete, fileGuid);

    /// <summary>
    /// Creates a line that says a resolution kept the file.
    /// </summary>
    public static JournalLine Keep(Guid fileGuid) => Create(JournalLineKind.Keep, fileGuid);

    /// <summary>
    /// Creates the ID of the file the line is about. This allocates, so it is for the lines that are acted on and not for every line that is read.
    /// </summary>
    public FileId GetFileId() => new(FileGuid);

    /// <inheritdoc/>
    public bool Equals(JournalLine other) => Kind == other.Kind && FileGuid == other.FileGuid;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalLine other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, FileGuid);

    /// <inheritdoc/>
    public override string ToString() => $"{(char)Kind} {FileGuid:D}";

    private static JournalLine Create(JournalLineKind kind, Guid fileGuid)
    {
        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));

        return new JournalLine(kind, fileGuid);
    }
}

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
}
