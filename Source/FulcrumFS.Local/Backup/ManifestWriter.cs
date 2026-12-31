namespace FulcrumFS.Backup;

/// <summary>
/// Writes a manifest, or the plan of an apply, to a stream, one line at a time (see <see cref="ManifestFormat"/> for the format and
/// <see cref="BackupLineWriter{TLine}"/> for how it is written).
/// </summary>
internal sealed class ManifestWriter : BackupLineWriter<ManifestLine>
{
    private readonly ManifestHeader _header;
    private readonly bool _isPlan;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestWriter"/> class.
    /// </summary>
    /// <param name="stream">The stream to write to, from its current position on. The caller disposes it.</param>
    /// <param name="header">The header. Every line that is written has a run that it covers.</param>
    /// <param name="bufferSize">The number of bytes that are gathered before they are written to the stream.</param>
    /// <param name="isPlan">Whether the file is the plan of an apply and not a manifest.</param>
    public ManifestWriter(Stream stream, ManifestHeader header, int bufferSize = BackupLineFormat.DefaultBufferSize, bool isPlan = false)
        : base(stream, ManifestFormat.GetHeader(header), bufferSize)
    {
        _header = header;
        _isPlan = isPlan;
    }

    /// <summary>
    /// Writes the line with the bytes, the trailer and everything that was still held back to the stream.
    /// </summary>
    /// <param name="bytes">By how many bytes the manifest changed the chain's byte total, before any trim, which is negative if the chain got smaller. For a plan
    /// the size that the groups of its change set had in the chain before the apply.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is negative and the file is a plan.</exception>
    /// <exception cref="IOException">The stream could not be written. The writer writes nothing more.</exception>
    /// <exception cref="InvalidOperationException">The file has been completed already, or an earlier write failed.</exception>
    public void Complete(long bytes)
    {
        if (_isPlan)
            ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        WriteEnd(ManifestFormat.GetBytesLine(bytes, _isPlan));
    }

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
