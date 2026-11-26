namespace FulcrumFS.Journal;

/// <summary>
/// A line of a segment or a carry of the journal: its kind, and what a line of that kind carries of a transaction, a file, a time and a run
/// number.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="JournalSegmentFormat"/> writes a line into a buffer and parses one from a span. This type says what a line holds and nothing of what
/// it means for the repository.</para>
/// <para>
/// The file is held as the <see cref="Guid"/> of its ID and not as a <see cref="FileId"/>, which is a class, so that reading the journal allocates
/// nothing for each line. <see cref="GetFileId"/> creates the ID where one is needed.</para>
/// <para>
/// The lines of a lost file and a waiting file are another type, <see cref="JournalLine"/>: they carry no transaction, and their format is the
/// record format.</para>
/// </remarks>
internal readonly struct JournalSegmentLine : IEquatable<JournalSegmentLine>
{
    // The time of a line that has one, in ticks, or the run number of a line that has one.
    private readonly long _value;

    private JournalSegmentLine(JournalSegmentLineKind kind, JournalTransactionId transaction, Guid fileGuid, long value)
    {
        Kind = kind;
        Transaction = transaction;
        FileGuid = fileGuid;
        _value = value;
    }

    /// <summary>
    /// Gets the kind of the line.
    /// </summary>
    public JournalSegmentLineKind Kind { get; }

    /// <summary>
    /// Gets the transaction the line belongs to, or the default value for a <see cref="JournalSegmentLineKind.ReleasedDeletion"/> and a
    /// <see cref="JournalSegmentLineKind.ReportedDeletion"/> line, which belong to none.
    /// </summary>
    public JournalTransactionId Transaction { get; }

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file the line is about, or the empty GUID for a state line.
    /// </summary>
    public Guid FileGuid { get; }

    /// <summary>
    /// Gets the time in a <see cref="JournalSegmentLineKind.Committed"/>, a <see cref="JournalSegmentLineKind.RolledBackAfterReport"/> or a
    /// <see cref="JournalSegmentLineKind.Lost"/> line, in UTC to the second; the default value for the other kinds.
    /// </summary>
    public DateTime Time => HasTime(Kind) ? new DateTime(_value, DateTimeKind.Utc) : default;

    /// <summary>
    /// Gets the number of the run that reported the deletion, for a <see cref="JournalSegmentLineKind.ReportedDeletion"/> line; zero for the other
    /// kinds.
    /// </summary>
    public long Run => Kind is JournalSegmentLineKind.ReportedDeletion ? _value : 0;

    /// <summary>
    /// Gets a value indicating whether this is a state line: one of the lines that a transaction's state is taken from, in the order they appear.
    /// </summary>
    public bool IsStateLine => IsStateKind(Kind);

    /// <summary>
    /// Gets a value indicating whether the line is about a file: every line that is not a state line.
    /// </summary>
    public bool HasFile => HasFileId(Kind);

    public static bool operator ==(JournalSegmentLine left, JournalSegmentLine right) => left.Equals(right);

    public static bool operator !=(JournalSegmentLine left, JournalSegmentLine right) => !left.Equals(right);

    /// <summary>
    /// Creates a line that says the transaction added the file.
    /// </summary>
    public static JournalSegmentLine Add(JournalTransactionId transaction, Guid fileGuid) => CreateFileLine(JournalSegmentLineKind.Add, transaction, fileGuid);

    /// <summary>
    /// Creates a line that says the transaction deleted the file.
    /// </summary>
    public static JournalSegmentLine Delete(JournalTransactionId transaction, Guid fileGuid)
    {
        return CreateFileLine(JournalSegmentLineKind.Delete, transaction, fileGuid);
    }

    /// <summary>
    /// Creates the state line that says the transaction is staged.
    /// </summary>
    public static JournalSegmentLine Staged(JournalTransactionId transaction) => CreateStateLine(JournalSegmentLineKind.Staged, transaction, null);

    /// <summary>
    /// Creates the state line that says the transaction committed at the specified time, which is kept to the second.
    /// </summary>
    public static JournalSegmentLine Committed(JournalTransactionId transaction, DateTime time)
    {
        return CreateStateLine(JournalSegmentLineKind.Committed, transaction, time);
    }

    /// <summary>
    /// Creates the state line that says the transaction is being rolled back.
    /// </summary>
    public static JournalSegmentLine RollingBack(JournalTransactionId transaction)
    {
        return CreateStateLine(JournalSegmentLineKind.RollingBack, transaction, null);
    }

    /// <summary>
    /// Creates the state line that says the transaction was rolled back, at the specified time, after a run had reported it. The time is kept to
    /// the second.
    /// </summary>
    public static JournalSegmentLine RolledBackAfterReport(JournalTransactionId transaction, DateTime time)
    {
        return CreateStateLine(JournalSegmentLineKind.RolledBackAfterReport, transaction, time);
    }

    /// <summary>
    /// Creates the state line that says the transaction has ended.
    /// </summary>
    public static JournalSegmentLine Ended(JournalTransactionId transaction) => CreateStateLine(JournalSegmentLineKind.Ended, transaction, null);

    /// <summary>
    /// Creates the state line that says the transaction became lost at the specified time, which is kept to the second.
    /// </summary>
    public static JournalSegmentLine Lost(JournalTransactionId transaction, DateTime time) => CreateStateLine(JournalSegmentLineKind.Lost, transaction, time);

    /// <summary>
    /// Creates the line of a carry that says a deletion of the file was released and is not finished.
    /// </summary>
    public static JournalSegmentLine ReleasedDeletion(Guid fileGuid)
    {
        EnsureFile(fileGuid);
        return new JournalSegmentLine(JournalSegmentLineKind.ReleasedDeletion, default, fileGuid, 0);
    }

    /// <summary>
    /// Creates the line of a carry that says the deletion of the file was reported in the specified run and only its removal is left.
    /// </summary>
    public static JournalSegmentLine ReportedDeletion(Guid fileGuid, long run)
    {
        EnsureFile(fileGuid);
        ArgumentOutOfRangeException.ThrowIfNegative(run);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(run, JournalSegmentFormat.MaxRun);

        return new JournalSegmentLine(JournalSegmentLineKind.ReportedDeletion, default, fileGuid, run);
    }

    /// <summary>
    /// Creates the ID of the file the line is about. This allocates, so it is for the lines that are acted on and not for every line that is read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The line is a state line, which is about no file.</exception>
    public FileId GetFileId() => HasFile ? new(FileGuid) : throw new InvalidOperationException("A state line of the journal is about no file.");

    /// <inheritdoc/>
    public bool Equals(JournalSegmentLine other)
    {
        return Kind == other.Kind && _value == other._value && Transaction == other.Transaction && FileGuid == other.FileGuid;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalSegmentLine other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, Transaction, FileGuid, _value);

    /// <summary>
    /// Returns the text of the line without its line feed. The default value, which is no line, gives an empty string.
    /// </summary>
    public override string ToString()
    {
        if (!JournalSegmentFormat.IsKind((byte)Kind))
            return string.Empty;

        Span<byte> bytes = stackalloc byte[JournalSegmentFormat.MaxLineLength];
        int length = JournalSegmentFormat.Write(bytes, this);

        return System.Text.Encoding.ASCII.GetString(bytes[..(length - 1)]);
    }

    internal static bool IsStateKind(JournalSegmentLineKind kind)
    {
        return kind is JournalSegmentLineKind.Staged or JournalSegmentLineKind.Committed or JournalSegmentLineKind.RollingBack or
            JournalSegmentLineKind.RolledBackAfterReport or JournalSegmentLineKind.Ended or JournalSegmentLineKind.Lost;
    }

    internal static bool HasTime(JournalSegmentLineKind kind)
    {
        return kind is JournalSegmentLineKind.Committed or JournalSegmentLineKind.RolledBackAfterReport or JournalSegmentLineKind.Lost;
    }

    internal static bool HasFileId(JournalSegmentLineKind kind)
    {
        return kind is JournalSegmentLineKind.Add or JournalSegmentLineKind.Delete or JournalSegmentLineKind.ReleasedDeletion or
            JournalSegmentLineKind.ReportedDeletion;
    }

    private static JournalSegmentLine CreateFileLine(JournalSegmentLineKind kind, JournalTransactionId transaction, Guid fileGuid)
    {
        EnsureTransaction(transaction);
        EnsureFile(fileGuid);

        return new JournalSegmentLine(kind, transaction, fileGuid, 0);
    }

    private static JournalSegmentLine CreateStateLine(JournalSegmentLineKind kind, JournalTransactionId transaction, DateTime? time)
    {
        EnsureTransaction(transaction);
        long ticks = 0;

        if (time is { } value)
        {
            // A line holds its time to the second.
            ticks = JournalTime.ToUtc(value).Ticks;
            ticks -= ticks % TimeSpan.TicksPerSecond;
        }

        return new JournalSegmentLine(kind, transaction, default, ticks);
    }

    private static void EnsureTransaction(JournalTransactionId transaction)
    {
        if (transaction.IsDefault)
            throw new ArgumentException("The transaction ID is not set.", nameof(transaction));
    }

    private static void EnsureFile(Guid fileGuid)
    {
        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));
    }
}

/// <summary>
/// The kind of a line in a segment or a carry of the journal, which is the line's first character.
/// </summary>
internal enum JournalSegmentLineKind : byte
{
    /// <summary>
    /// <c>A {tx} {file-id}</c>: the transaction added the file.
    /// </summary>
    Add = (byte)'A',

    /// <summary>
    /// <c>D {tx} {file-id}</c>: the transaction deleted the file.
    /// </summary>
    Delete = (byte)'D',

    /// <summary>
    /// <c>S {tx}</c>, a state line: the transaction is staged, so its database commit may have happened.
    /// </summary>
    Staged = (byte)'S',

    /// <summary>
    /// <c>C {tx} {time}</c>, a state line: the transaction committed, at this time by the system clock.
    /// </summary>
    Committed = (byte)'C',

    /// <summary>
    /// <c>U {tx}</c>, a state line: the transaction is being rolled back, and its added groups are being removed.
    /// </summary>
    RollingBack = (byte)'U',

    /// <summary>
    /// <c>B {tx} {time}</c>, a state line: the transaction was rolled back after a run had reported it. Its adds are deletions recorded at this
    /// time, and its deletions are kept. Written under a backup policy only.
    /// </summary>
    RolledBackAfterReport = (byte)'B',

    /// <summary>
    /// <c>E {tx}</c>, a state line: the transaction has ended, and nothing of it is left.
    /// </summary>
    Ended = (byte)'E',

    /// <summary>
    /// <c>L {tx} {time}</c>, a state line: the transaction is lost, at this time.
    /// </summary>
    Lost = (byte)'L',

    /// <summary>
    /// <c>P {file-id}</c>, in a carry only: a deletion that was released and is not finished. It belongs to no transaction.
    /// </summary>
    ReleasedDeletion = (byte)'P',

    /// <summary>
    /// <c>Q {file-id} {run}</c>, in a carry only and under a backup policy: the deletion was reported in the run whose number the line carries, and
    /// only the removal is left. It belongs to no transaction.
    /// </summary>
    ReportedDeletion = (byte)'Q',
}
