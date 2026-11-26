using System.Globalization;

namespace FulcrumFS.Journal;

/// <summary>
/// The file name of a waiting file of the journal: finished deletions that wait for the removal rule. A run files them as
/// <c>{time}.{n}.del</c>, where <c>{n}</c> is the highest number of the run's input, such as <c>20261111T020004Z.0000000041.del</c>; the outcome
/// of a resolution is named for its transaction, <c>{time}.{tx}.del</c>.
/// </summary>
/// <remarks>
/// <para>
/// A waiting file is in the folder of the date of its time, <c>waiting/{yyyyMMdd}/</c>. <b>The time in the name is what is acted on:</b> a
/// waiting file is due as a whole, by that time, which for a file that a run filed is the latest commit time in it. Nothing is decided from the
/// number or the transaction ID, which only keep two names apart.</para>
/// <para>
/// Names are parsed strictly: a name the repository did not write is not acted on. A name is formatted and parsed without allocating; only
/// <see cref="ToString"/> and <see cref="GetFile"/> allocate.</para>
/// </remarks>
internal readonly struct JournalWaitingFileName : IEquatable<JournalWaitingFileName>, ISpanFormattable
{
    /// <summary>
    /// The largest number of characters a name can have.
    /// </summary>
    public const int MaxLength = JournalTime.SecondsLength + 1 + JournalTransactionId.Length + ExtensionLength;

    private const int NumberLength = 10;
    private const int ExtensionLength = 4;
    private const string Extension = ".del";

    private readonly long _timeTicks;

    private JournalWaitingFileName(DateTime time, long number, JournalTransactionId transaction)
    {
        long ticks = JournalTime.ToUtc(time).Ticks;

        _timeTicks = ticks - (ticks % TimeSpan.TicksPerSecond);
        Number = number;
        Transaction = transaction;
    }

    /// <summary>
    /// Gets the time in the name, in UTC to the second: the time by which the file is due.
    /// </summary>
    public DateTime Time => new(_timeTicks, DateTimeKind.Utc);

    /// <summary>
    /// Gets the number in the name of a file that a run filed, which is the highest number of that run's input; zero for the outcome of a
    /// resolution and in the default value, which is not a name.
    /// </summary>
    public long Number { get; }

    /// <summary>
    /// Gets the transaction in the name of the outcome of a resolution; the default value for a file that a run filed.
    /// </summary>
    public JournalTransactionId Transaction { get; }

    /// <summary>
    /// Gets the number of characters in the name.
    /// </summary>
    public int Length => JournalTime.SecondsLength + 1 + (Transaction.IsDefault ? NumberLength : JournalTransactionId.Length) + ExtensionLength;

    public static bool operator ==(JournalWaitingFileName left, JournalWaitingFileName right) => left.Equals(right);

    public static bool operator !=(JournalWaitingFileName left, JournalWaitingFileName right) => !left.Equals(right);

    /// <summary>
    /// Gets the name of a waiting file that a run files.
    /// </summary>
    /// <param name="time">The latest commit time in the file, which is kept to the second.</param>
    /// <param name="number">The highest number of the run's input.</param>
    public static JournalWaitingFileName ForRun(DateTime time, long number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, JournalSegment.MaxNumber);

        return new JournalWaitingFileName(time, number, default);
    }

    /// <summary>
    /// Gets the name of the waiting file that is the outcome of a resolution.
    /// </summary>
    /// <param name="time">The time of the resolution, which is kept to the second.</param>
    /// <param name="transaction">The transaction that was resolved.</param>
    public static JournalWaitingFileName ForTransaction(DateTime time, JournalTransactionId transaction)
    {
        if (transaction.IsDefault)
            throw new ArgumentException("The transaction ID is not set.", nameof(transaction));

        return new JournalWaitingFileName(time, 0, transaction);
    }

    /// <summary>
    /// Parses the file name of a waiting file strictly: exactly a form that <see cref="ToString"/> produces.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> fileName, out JournalWaitingFileName name)
    {
        name = default;

        int keyLength = fileName.Length - JournalTime.SecondsLength - 1 - ExtensionLength;

        if (keyLength is not (NumberLength or JournalTransactionId.Length) || fileName[JournalTime.SecondsLength] is not '.' ||
            !fileName[^ExtensionLength..].SequenceEqual(Extension) || !JournalTime.TryParse(fileName[..JournalTime.SecondsLength], out var time))
        {
            return false;
        }

        var key = fileName.Slice(JournalTime.SecondsLength + 1, keyLength);

        if (keyLength is JournalTransactionId.Length)
        {
            if (!JournalTransactionId.TryParse(key, out var transaction) || transaction.IsDefault)
                return false;

            name = new JournalWaitingFileName(time, 0, transaction);
            return true;
        }

        // Other digit characters, which the framework's parser accepts, are not what the repository writes.
        if (key.ContainsAnyExceptInRange('0', '9') || !long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out long number) || number < 1)
            return false;

        name = new JournalWaitingFileName(time, number, default);
        return true;
    }

    /// <summary>
    /// Gets this name with another time. A name that is taken gets the next second, and a file that is moved out of a folder dated ahead of
    /// the clock gets the current time.
    /// </summary>
    public JournalWaitingFileName WithTime(DateTime time) => new(time, Number, Transaction);

    /// <summary>
    /// Gets the path of the file with this name in a day folder.
    /// </summary>
    public IAbsoluteFilePath GetFile(IAbsoluteDirectoryPath dayFolder)
    {
        Span<char> name = stackalloc char[MaxLength];
        TryFormat(name, out int length);

        return dayFolder.CombineFile(name[..length], PathOptions.None);
    }

    /// <summary>
    /// Writes the file name, which has <see cref="Length"/> characters and never more than <see cref="MaxLength"/>.
    /// </summary>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;

        if (Number < 1 && Transaction.IsDefault)
            throw new InvalidOperationException("The default value is not the name of a waiting file.");

        if (destination.Length < Length)
            return false;

        JournalTime.Format(Time, destination[..JournalTime.SecondsLength]);
        destination[JournalTime.SecondsLength] = '.';

        var key = destination[(JournalTime.SecondsLength + 1)..];
        int keyLength;

        if (Transaction.IsDefault)
            Number.TryFormat(key, out keyLength, "D10", CultureInfo.InvariantCulture);
        else
            Transaction.TryFormat(key, out keyLength);

        Extension.CopyTo(key[keyLength..]);

        charsWritten = Length;
        return true;
    }

    /// <inheritdoc/>
    public bool Equals(JournalWaitingFileName other) => _timeTicks == other._timeTicks && Number == other.Number && Transaction == other.Transaction;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalWaitingFileName other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_timeTicks, Number, Transaction);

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
