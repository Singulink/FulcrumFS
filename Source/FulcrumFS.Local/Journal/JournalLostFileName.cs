namespace FulcrumFS.Journal;

/// <summary>
/// The file name of a lost file of the journal, <c>{tx}.{time}.lost</c>, or <c>{tx}.{time}.reported</c> once a run under a backup policy has
/// reported it: the ID of the lost transaction and the time at which it became lost, in UTC to the second, such as
/// <c>4f9c2a7d31b8e605.20261111T020004Z.lost</c>.
/// </summary>
/// <remarks>
/// <para>
/// A lost file holds one lost transaction, and a run writes it. A session start only counts the names in the directory of the lost files, under
/// either extension, and takes the oldest time among them, for the warning that is raised when lost transactions pile up.</para>
/// <para>
/// Names are parsed strictly: a name the repository did not write is not counted and not acted on. A name is formatted and parsed without
/// allocating; only <see cref="ToString"/> and <see cref="GetFile"/> allocate.</para>
/// </remarks>
internal readonly struct JournalLostFileName : IEquatable<JournalLostFileName>, ISpanFormattable
{
    /// <summary>
    /// The largest number of characters a name can have.
    /// </summary>
    public const int MaxLength = StemLength + 9;

    private const int StemLength = JournalTransactionId.Length + 1 + JournalTime.SecondsLength;
    private const string LostExtension = ".lost";
    private const string ReportedExtension = ".reported";

    private readonly long _timeTicks;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalLostFileName"/> struct.
    /// </summary>
    /// <param name="transaction">The ID of the lost transaction.</param>
    /// <param name="time">The time at which the transaction became lost, which is kept to the second.</param>
    /// <param name="isReported">Whether the lost file has been reported to the backup.</param>
    public JournalLostFileName(JournalTransactionId transaction, DateTime time, bool isReported = false)
    {
        if (transaction.IsDefault)
            throw new ArgumentException("The transaction ID is not set.", nameof(transaction));

        long ticks = JournalTime.ToUtc(time).Ticks;

        Transaction = transaction;
        IsReported = isReported;
        _timeTicks = ticks - (ticks % TimeSpan.TicksPerSecond);
    }

    /// <summary>
    /// Gets the ID of the lost transaction. The default value in the default value, which is not a name.
    /// </summary>
    public JournalTransactionId Transaction { get; }

    /// <summary>
    /// Gets the time at which the transaction became lost, in UTC to the second.
    /// </summary>
    public DateTime Time => new(_timeTicks, DateTimeKind.Utc);

    /// <summary>
    /// Gets a value indicating whether the lost file has been reported to the backup, which is what the extension <c>.reported</c> says.
    /// </summary>
    public bool IsReported { get; }

    /// <summary>
    /// Gets the number of characters in the name.
    /// </summary>
    public int Length => StemLength + Extension.Length;

    /// <summary>
    /// Gets the name that the lost file has once it has been reported to the backup: the same transaction and time, with the extension
    /// <c>.reported</c>.
    /// </summary>
    public JournalLostFileName AsReported() => new(Transaction, Time, isReported: true);

    private string Extension => IsReported ? ReportedExtension : LostExtension;

    public static bool operator ==(JournalLostFileName left, JournalLostFileName right) => left.Equals(right);

    public static bool operator !=(JournalLostFileName left, JournalLostFileName right) => !left.Equals(right);

    /// <summary>
    /// Parses the file name of a lost file strictly: exactly a form that <see cref="ToString"/> produces.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> fileName, out JournalLostFileName name)
    {
        name = default;

        if (fileName.Length <= StemLength || fileName[JournalTransactionId.Length] is not '.')
            return false;

        var extension = fileName[StemLength..];
        bool isReported;

        if (extension.SequenceEqual(LostExtension))
            isReported = false;
        else if (extension.SequenceEqual(ReportedExtension))
            isReported = true;
        else
            return false;

        if (!JournalTransactionId.TryParse(fileName[..JournalTransactionId.Length], out var transaction) ||
            !JournalTime.TryParse(fileName.Slice(JournalTransactionId.Length + 1, JournalTime.SecondsLength), out var time))
        {
            return false;
        }

        name = new JournalLostFileName(transaction, time, isReported);
        return true;
    }

    /// <summary>
    /// Gets the path of the file with this name in the directory of the lost files.
    /// </summary>
    public IAbsoluteFilePath GetFile(IAbsoluteDirectoryPath lostDirectory)
    {
        Span<char> name = stackalloc char[MaxLength];
        TryFormat(name, out int length);

        return lostDirectory.CombineFile(name[..length], PathOptions.None);
    }

    /// <summary>
    /// Writes the file name, which has <see cref="Length"/> characters and never more than <see cref="MaxLength"/>.
    /// </summary>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;

        if (Transaction.IsDefault)
            throw new InvalidOperationException("The default value is not the name of a lost file.");

        if (destination.Length < Length)
            return false;

        Transaction.TryFormat(destination, out _);
        destination[JournalTransactionId.Length] = '.';
        JournalTime.Format(Time, destination.Slice(JournalTransactionId.Length + 1, JournalTime.SecondsLength));
        Extension.CopyTo(destination[StemLength..]);

        charsWritten = Length;
        return true;
    }

    /// <inheritdoc/>
    public bool Equals(JournalLostFileName other) => Transaction == other.Transaction && _timeTicks == other._timeTicks && IsReported == other.IsReported;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalLostFileName other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Transaction, _timeTicks, IsReported);

    /// <summary>
    /// Returns the file name.
    /// </summary>
    public override string ToString() => string.Create(Length, this, static (destination, name) => name.TryFormat(destination, out _));

    /// <inheritdoc/>
    bool ISpanFormattable.TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        return TryFormat(destination, out charsWritten);
    }

    /// <inheritdoc/>
    string IFormattable.ToString(string? format, IFormatProvider? formatProvider) => ToString();
}
