using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace FulcrumFS.Journal;

/// <summary>
/// The ID of a transaction in the journal: sixteen lowercase hex digits from a cryptographic random source, such as <c>4f9c2a7d31b8e605</c>,
/// never used twice.
/// </summary>
/// <remarks>
/// <para>
/// It is what ties the lines of one transaction together in a segment and a carry, and it is the first part of the name of a lost file. Nothing is
/// decided from the order of two IDs.</para>
/// <para>
/// The ID is held as one number, and is formatted and parsed without allocating, as text and as the bytes of a line; only <see cref="ToString"/>
/// allocates. Parsing is strict: exactly the form that is written, so that a name or a line the repository did not write is never taken for one of
/// its own.</para>
/// </remarks>
internal readonly struct JournalTransactionId : IEquatable<JournalTransactionId>, ISpanFormattable, IUtf8SpanFormattable
{
    /// <summary>
    /// The number of characters in the text of an ID, and of bytes in a line.
    /// </summary>
    public const int Length = 16;

    // No ID that is created or parsed is zero, so that is the default value.
    private readonly ulong _value;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalTransactionId"/> struct with the number that its sixteen hex digits spell.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is zero, which is the default value and not an ID.</exception>
    public JournalTransactionId(ulong value)
    {
        ArgumentOutOfRangeException.ThrowIfZero(value);
        _value = value;
    }

    /// <summary>
    /// Gets a value indicating whether this is the default value, which is not an ID. A line that is about no transaction carries it.
    /// </summary>
    public bool IsDefault => _value is 0;

    public static bool operator ==(JournalTransactionId left, JournalTransactionId right) => left.Equals(right);

    public static bool operator !=(JournalTransactionId left, JournalTransactionId right) => !left.Equals(right);

    /// <summary>
    /// Creates a new ID from a cryptographic random source.
    /// </summary>
    public static JournalTransactionId Create()
    {
        Span<byte> random = stackalloc byte[sizeof(ulong)];
        ulong value;

        do
        {
            RandomNumberGenerator.Fill(random);
            value = BinaryPrimitives.ReadUInt64LittleEndian(random);
        }
        while (value is 0);

        return new JournalTransactionId(value);
    }

    /// <summary>
    /// Parses the text of an ID strictly: exactly sixteen lowercase hex digits that are not all zero.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> s, out JournalTransactionId id)
    {
        id = default;

        // The number parser accepts upper case, which an ID the repository wrote never has.
        if (s.Length is not Length || s.ContainsAnyExcept("0123456789abcdef") ||
            !ulong.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value) || value is 0)
        {
            return false;
        }

        id = new JournalTransactionId(value);
        return true;
    }

    /// <summary>
    /// Parses the bytes of an ID in a line strictly: exactly sixteen lowercase hex digits that are not all zero.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8Text, out JournalTransactionId id)
    {
        id = default;

        if (utf8Text.Length is not Length || utf8Text.ContainsAnyExcept("0123456789abcdef"u8) ||
            !ulong.TryParse(utf8Text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value) || value is 0)
        {
            return false;
        }

        id = new JournalTransactionId(value);
        return true;
    }

    /// <summary>
    /// Writes the text of the ID, which has <see cref="Length"/> characters.
    /// </summary>
    public bool TryFormat(Span<char> destination, out int charsWritten) => _value.TryFormat(destination, out charsWritten, "x16", CultureInfo.InvariantCulture);

    /// <summary>
    /// Writes the ID as the bytes of a line, of which there are <see cref="Length"/>.
    /// </summary>
    public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten)
    {
        return _value.TryFormat(utf8Destination, out bytesWritten, "x16", CultureInfo.InvariantCulture);
    }

    /// <inheritdoc/>
    public bool Equals(JournalTransactionId other) => _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalTransactionId other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _value.GetHashCode();

    /// <summary>
    /// Returns the text of the ID.
    /// </summary>
    public override string ToString() => string.Create(Length, this, static (destination, id) => id.TryFormat(destination, out _));

    /// <inheritdoc/>
    bool ISpanFormattable.TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        return TryFormat(destination, out charsWritten);
    }

    /// <inheritdoc/>
    bool IUtf8SpanFormattable.TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        return TryFormat(utf8Destination, out bytesWritten);
    }

    /// <inheritdoc/>
    string IFormattable.ToString(string? format, IFormatProvider? formatProvider) => ToString();
}
