using System.Globalization;

namespace FulcrumFS.Journal;

/// <summary>
/// The kind of a numbered file of the journal, which is the extension of its name.
/// </summary>
internal enum JournalFileKind : byte
{
    /// <summary>
    /// A segment, <c>{n}.log</c>: lines of many transactions, in the order they were written.
    /// </summary>
    Segment,

    /// <summary>
    /// A carry, <c>{n}.carry</c>: what was still pending in everything numbered up to <c>n</c>.
    /// </summary>
    Carry,
}

/// <summary>
/// The file name of a segment or a carry of the journal: its number as ten decimal digits and its extension, such as <c>0000000042.log</c>
/// and <c>0000000041.carry</c>.
/// </summary>
/// <remarks>
/// Names are parsed strictly: a name the repository did not write is not acted on. A name is formatted and parsed without allocating; only
/// <see cref="ToString"/> and <see cref="GetFile"/> allocate.
/// </remarks>
internal readonly struct JournalFileName : IEquatable<JournalFileName>, ISpanFormattable
{
    /// <summary>
    /// The largest number of characters a name can have.
    /// </summary>
    public const int MaxLength = NumberLength + 6;

    private const int NumberLength = 10;
    private const string SegmentExtension = ".log";
    private const string CarryExtension = ".carry";

    private JournalFileName(JournalFileKind kind, long number)
    {
        Kind = kind;
        Number = number;
    }

    /// <summary>
    /// Gets a value indicating whether the file is a segment or a carry.
    /// </summary>
    public JournalFileKind Kind { get; }

    /// <summary>
    /// Gets the number of the file, from 1 to <see cref="JournalSegment.MaxNumber"/>. Zero in the default value, which is not a name.
    /// </summary>
    public long Number { get; }

    /// <summary>
    /// Gets the number of characters in the name.
    /// </summary>
    public int Length => NumberLength + Extension.Length;

    private string Extension => Kind is JournalFileKind.Segment ? SegmentExtension : CarryExtension;

    public static bool operator ==(JournalFileName left, JournalFileName right) => left.Equals(right);

    public static bool operator !=(JournalFileName left, JournalFileName right) => !left.Equals(right);

    /// <summary>
    /// Gets the name of the segment with the specified number.
    /// </summary>
    public static JournalFileName Segment(long number) => Create(JournalFileKind.Segment, number);

    /// <summary>
    /// Gets the name of the carry with the specified number.
    /// </summary>
    public static JournalFileName Carry(long number) => Create(JournalFileKind.Carry, number);

    /// <summary>
    /// Parses the file name of a segment or a carry strictly: exactly a form that <see cref="ToString"/> produces.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> fileName, out JournalFileName name)
    {
        name = default;

        if (fileName.Length <= NumberLength)
            return false;

        var digits = fileName[..NumberLength];
        var extension = fileName[NumberLength..];
        JournalFileKind kind;

        if (extension.SequenceEqual(SegmentExtension))
            kind = JournalFileKind.Segment;
        else if (extension.SequenceEqual(CarryExtension))
            kind = JournalFileKind.Carry;
        else
            return false;

        // Other digit characters, which the framework's parser accepts, are not what the repository writes.
        if (digits.ContainsAnyExceptInRange('0', '9') ||
            !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long number) || number < 1)
        {
            return false;
        }

        name = new JournalFileName(kind, number);
        return true;
    }

    /// <summary>
    /// Gets the path of the file with this name in a journal directory.
    /// </summary>
    public IAbsoluteFilePath GetFile(IAbsoluteDirectoryPath journalDirectory)
    {
        Span<char> name = stackalloc char[MaxLength];
        TryFormat(name, out int length);

        return journalDirectory.CombineFile(name[..length], PathOptions.None);
    }

    /// <summary>
    /// Writes the file name, which has <see cref="Length"/> characters and never more than <see cref="MaxLength"/>.
    /// </summary>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;

        if (Number < 1)
            throw new InvalidOperationException("The default value is not the name of a journal file.");

        if (destination.Length < Length)
            return false;

        Number.TryFormat(destination, out _, "D10", CultureInfo.InvariantCulture);
        Extension.CopyTo(destination[NumberLength..]);

        charsWritten = Length;
        return true;
    }

    /// <inheritdoc/>
    public bool Equals(JournalFileName other) => Kind == other.Kind && Number == other.Number;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalFileName other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, Number);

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

    private static JournalFileName Create(JournalFileKind kind, long number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, JournalSegment.MaxNumber);

        return new JournalFileName(kind, number);
    }
}
