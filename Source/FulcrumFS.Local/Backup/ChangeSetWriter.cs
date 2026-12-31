namespace FulcrumFS.Backup;

/// <summary>
/// Writes a change set to a stream, one line at a time (see <see cref="ChangeSetFormat"/> for the format and <see cref="BackupLineWriter{TLine}"/> for how it
/// is written).
/// </summary>
internal sealed class ChangeSetWriter : BackupLineWriter<ChangeSetLine>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ChangeSetWriter"/> class.
    /// </summary>
    /// <param name="stream">The stream to write to, from its current position on. The caller disposes it.</param>
    /// <param name="header">The header.</param>
    /// <param name="bufferSize">The number of bytes that are gathered before they are written to the stream.</param>
    public ChangeSetWriter(Stream stream, ChangeSetHeader header, int bufferSize = BackupLineFormat.DefaultBufferSize)
        : base(stream, ChangeSetFormat.GetHeader(header), bufferSize)
    {
    }

    /// <summary>
    /// Writes the trailer and everything that was still held back to the stream.
    /// </summary>
    /// <exception cref="IOException">The stream could not be written. The writer writes nothing more.</exception>
    /// <exception cref="InvalidOperationException">The file has been completed already, or an earlier write failed.</exception>
    public void Complete() => WriteEnd(string.Empty);

    /// <inheritdoc/>
    protected override int WriteLine(Span<byte> destination, in ChangeSetLine line) => ChangeSetFormat.WriteLine(destination, line);

    /// <inheritdoc/>
    protected override bool CanFollow(in ChangeSetLine previous, in ChangeSetLine line) => ChangeSetFormat.CanFollow(previous, line);

    /// <inheritdoc/>
    protected override string? GetProblem(in ChangeSetLine line) => line == default ? "is the default value, which is no line" : null;
}
