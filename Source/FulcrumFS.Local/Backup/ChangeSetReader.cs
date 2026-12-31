namespace FulcrumFS.Backup;

/// <summary>
/// Reads a change set from a stream, one line at a time (see <see cref="ChangeSetFormat"/> for the format and <see cref="BackupLineReader{TLine}"/> for how
/// it is read and what is refused).
/// </summary>
internal sealed class ChangeSetReader : BackupLineReader<ChangeSetLine>
{
    private ChangeSetReader(Stream stream, int bufferSize) : base(stream, ChangeSetFormat.Title, "a change set", bufferSize)
    {
    }

    /// <summary>
    /// Gets the header.
    /// </summary>
    public ChangeSetHeader Header { get; private set; } = null!;

    /// <summary>
    /// Creates a reader and reads the header. The first line is read next.
    /// </summary>
    /// <param name="stream">The stream to read, from its current position to its end. The caller disposes it.</param>
    /// <param name="bufferSize">The number of bytes of the file that are held in memory at once.</param>
    /// <exception cref="InvalidDataException">The file is not a change set, or its header is damaged.</exception>
    /// <exception cref="NotSupportedException">The change set is of a newer version of the format.</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    public static ChangeSetReader Open(Stream stream, int bufferSize = BackupLineFormat.DefaultBufferSize)
    {
        var reader = new ChangeSetReader(stream, bufferSize);

        try
        {
            reader.Start();
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    protected override void ReadHeader()
    {
        var id = ReadValue<Guid>("id", BackupText.TryParseId);
        var reference = new ChangeSetReference(ReadValue<long>("seq", BackupText.TryParseRun), id);
        var previous = ReadValue<ChangeSetReference?>("previous", BackupLineFormat.TryParsePrevious);

        if (previous?.Run >= reference.Run)
            throw Refuse("names a change set that does not have a lower number");

        Header = new ChangeSetHeader(reference, previous, ReadTimes());
    }

    /// <inheritdoc/>
    protected override bool IsKind(char kind) => ChangeSetFormat.IsKind(kind);

    /// <inheritdoc/>
    protected override bool TryParseLine(ReadOnlySpan<char> s, out ChangeSetLine line) => ChangeSetFormat.TryParseLine(s, out line);

    /// <inheritdoc/>
    protected override bool CanFollow(in ChangeSetLine previous, in ChangeSetLine line) => ChangeSetFormat.CanFollow(previous, line);
}
