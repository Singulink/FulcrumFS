namespace FulcrumFS.Backup;

/// <summary>
/// Writes a manifest, or the plan of an apply, to a stream, one line at a time (see <see cref="ManifestFormat"/> for the format and
/// <see cref="BackupLineWriter{TLine}"/> for how it is written).
/// </summary>
internal sealed class ManifestWriter : BackupLineWriter<ManifestLine>
{
    private readonly ManifestHeader _header;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestWriter"/> class.
    /// </summary>
    /// <param name="stream">The stream to write to, from its current position on. The caller disposes it.</param>
    /// <param name="header">The header. Every line that is written has a run that it covers.</param>
    /// <param name="bufferSize">The number of bytes that are gathered before they are written to the stream.</param>
    public ManifestWriter(Stream stream, ManifestHeader header, int bufferSize = BackupLineFormat.DefaultBufferSize)
        : base(stream, ManifestFormat.GetHeader(header), bufferSize)
    {
        _header = header;
    }

    /// <summary>
    /// Writes the byte change, the trailer and everything that was still held back to the stream.
    /// </summary>
    /// <param name="bytesChange">By how many bytes the manifest changed the chain's byte total, before any trim. Negative if the chain got smaller. For a plan,
    /// see <see cref="ManifestFormat"/>.</param>
    /// <exception cref="IOException">The stream could not be written. The writer writes nothing more.</exception>
    /// <exception cref="InvalidOperationException">The file has been completed already, or an earlier write failed.</exception>
    public void Complete(long bytesChange) => WriteEnd(ManifestFormat.GetBytesLine(bytesChange));

    /// <inheritdoc/>
    protected override int WriteLine(Span<byte> destination, in ManifestLine line) => ManifestFormat.WriteLine(destination, line);

    /// <inheritdoc/>
    protected override bool CanFollow(in ManifestLine previous, in ManifestLine line) => line.CompareTo(previous) > 0;

    /// <inheritdoc/>
    protected override string? GetProblem(in ManifestLine line)
    {
        return line == default ? "is the default value, which is no line" : ManifestFormat.GetProblem(_header, line);
    }
}
