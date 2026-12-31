namespace FulcrumFS.Backup;

/// <summary>
/// Reads a manifest, or the plan of an apply, from a stream, one line at a time (see <see cref="ManifestFormat"/> for the format and
/// <see cref="BackupLineReader{TLine}"/> for how it is read and what is refused).
/// </summary>
internal sealed class ManifestReader : BackupLineReader<ManifestLine>
{
    private long _bytesChange;

    private ManifestReader(Stream stream, int bufferSize) : base(stream, ManifestFormat.Title, "a manifest", bufferSize)
    {
    }

    /// <summary>
    /// Gets the header.
    /// </summary>
    public ManifestHeader Header { get; private set; } = null!;

    /// <summary>
    /// Gets by how many bytes the manifest changed the chain's byte total, before any trim. It is negative if the chain got smaller. It stands after the
    /// lines, so it is known only once the manifest was read to its end. For a plan, see <see cref="ManifestFormat"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The manifest was not read to its end (see <see cref="BackupLineReader{TLine}.IsCompleted"/>).</exception>
    public long BytesChange
    {
        get => IsCompleted ? _bytesChange : throw new InvalidOperationException("The byte change of a manifest is known once its last line has been read.");
    }

    /// <summary>
    /// Creates a reader and reads the header. The first line is read next.
    /// </summary>
    /// <param name="stream">The stream to read, from its current position to its end. The caller disposes it.</param>
    /// <param name="bufferSize">The number of bytes of the file that are held in memory at once.</param>
    /// <exception cref="InvalidDataException">The file is not a manifest, or its header is damaged.</exception>
    /// <exception cref="NotSupportedException">The manifest is of a newer version of the format.</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    public static ManifestReader Open(Stream stream, int bufferSize = BackupLineFormat.DefaultBufferSize)
    {
        var reader = new ManifestReader(stream, bufferSize);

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
        var chainId = ReadValue<Guid>(ManifestFormat.ChainName, BackupText.TryParseId);
        var id = ReadValue<Guid>("id", BackupText.TryParseId);
        var runs = ReadValue<(long First, long Last)>("runs", ManifestFormat.TryParseRuns);
        var previous = ReadValue<ChangeSetReference?>("previous", BackupLineFormat.TryParsePrevious);

        if (previous?.Run >= runs.First)
            throw Refuse("names a run that is not before those of the manifest");

        var times = ReadTimes();
        Header = new ManifestHeader(chainId, new ChangeSetReference(runs.Last, id), runs.First, previous, times);
    }

    /// <inheritdoc/>
    protected override bool IsEnd(ReadOnlySpan<char> s) => base.IsEnd(s) || s.StartsWith(ManifestFormat.BytesName + " ");

    /// <inheritdoc/>
    protected override void ReadBeforeTrailer()
    {
        _bytesChange = GetValue<long>(ManifestFormat.BytesName, BackupText.TryParseNumber);
        ReadLine();
    }

    /// <inheritdoc/>
    protected override bool IsKind(char kind) => ManifestFormat.IsKind(kind);

    /// <inheritdoc/>
    protected override bool TryParseLine(ReadOnlySpan<char> s, out ManifestLine line) => ManifestFormat.TryParseLine(s, out line);

    /// <inheritdoc/>
    protected override bool CanFollow(in ManifestLine previous, in ManifestLine line) => line.CompareTo(previous) > 0;

    /// <inheritdoc/>
    protected override string? GetProblem(in ManifestLine line) => ManifestFormat.GetProblem(Header, line);
}
