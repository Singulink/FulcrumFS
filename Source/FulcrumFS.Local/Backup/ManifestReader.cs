namespace FulcrumFS.Backup;

/// <summary>
/// Reads a manifest, or the plan of an apply, from a stream, one line at a time (see <see cref="ManifestFormat"/> for the format and
/// <see cref="BackupLineReader{TLine}"/> for how it is read and what is refused).
/// </summary>
internal sealed class ManifestReader : BackupLineReader<ManifestLine>
{
    private readonly bool _isPlan;
    private long _bytes;

    private ManifestReader(Stream stream, int bufferSize, bool isPlan)
        : base(stream, ManifestFormat.Title, isPlan ? "the plan of an apply" : "a manifest", bufferSize)
    {
        _isPlan = isPlan;
    }

    /// <summary>
    /// Gets the header.
    /// </summary>
    public ManifestHeader Header { get; private set; } = null!;

    /// <summary>
    /// Gets by how many bytes the manifest changed the chain's byte total, before any trim. It is negative if the chain got smaller. It stands after the
    /// lines, so it is known only once the manifest was read to its end.
    /// </summary>
    /// <exception cref="InvalidOperationException">The manifest was not read to its end (see <see cref="BackupLineReader{TLine}.IsCompleted"/>), or the file is a
    /// plan.</exception>
    public long BytesChange => GetBytes(isOfPlan: false);

    /// <summary>
    /// Gets the size that the groups of the change set of a plan had in the chain before the apply. It is known only once the plan was read to its end.
    /// </summary>
    /// <exception cref="InvalidOperationException">The plan was not read to its end (see <see cref="BackupLineReader{TLine}.IsCompleted"/>), or the file is a
    /// manifest.</exception>
    public long BytesBefore => GetBytes(isOfPlan: true);

    /// <summary>
    /// Creates a reader and reads the header. The first line is read next.
    /// </summary>
    /// <param name="stream">The stream to read, from its current position to its end. The caller disposes it.</param>
    /// <param name="bufferSize">The number of bytes of the file that are held in memory at once.</param>
    /// <param name="isPlan">Whether the file is to be the plan of an apply and not a manifest. The one is refused for the other, which shows only at its end.
    /// </param>
    /// <exception cref="InvalidDataException">The file is not a manifest, or its header is damaged.</exception>
    /// <exception cref="NotSupportedException">The manifest is of a newer version of the format.</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    public static ManifestReader Open(Stream stream, int bufferSize = BackupLineFormat.DefaultBufferSize, bool isPlan = false)
    {
        var reader = new ManifestReader(stream, bufferSize, isPlan);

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
    protected override bool IsEnd(ReadOnlySpan<char> s)
    {
        return base.IsEnd(s) || s.StartsWith(_isPlan ? ManifestFormat.BytesBeforeName + " " : ManifestFormat.BytesName + " ");
    }

    /// <inheritdoc/>
    protected override void ReadBeforeTrailer()
    {
        _bytes = GetValue<long>(_isPlan ? ManifestFormat.BytesBeforeName : ManifestFormat.BytesName, BackupText.TryParseNumber);

        if (_isPlan && _bytes < 0)
            throw Refuse("has a size that is negative");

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

    private long GetBytes(bool isOfPlan)
    {
        if (isOfPlan != _isPlan)
            throw new InvalidOperationException("A manifest has the change of the bytes, and a plan the bytes before.");

        return IsCompleted ? _bytes : throw new InvalidOperationException("The bytes of a manifest or a plan are known once its last line has been read.");
    }
}
