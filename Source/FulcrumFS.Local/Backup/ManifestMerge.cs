namespace FulcrumFS.Backup;

/// <summary>
/// Merges manifests: gives the lines of several in the order of one, holding one line and one buffer of each. A line that more than one of them has is given
/// once, as when an interrupted merge left a merged manifest beside those that it was made from (the plan's 10.4).
/// </summary>
/// <remarks>
/// <para>
/// The manifests are added (<see cref="Add"/>), and then the lines are read (<see cref="TryRead"/>). A manifest is checked as it is read (see
/// <see cref="BackupLineReader{TLine}"/>), so what was read is known to be right only once <see cref="TryRead"/> has returned <see langword="false"/>.</para>
/// <para>
/// The merge owns the streams of the manifests and disposes them with itself. The type is not thread-safe.</para>
/// </remarks>
/// <param name="chainId">The ID of the chain whose manifests are merged.</param>
/// <param name="bufferSize">The number of bytes of each manifest that are held in memory at once.</param>
internal sealed class ManifestMerge(Guid chainId, int bufferSize) : IDisposable
{
    private readonly List<Source> _sources = [];

    // The manifests that have a line to give, by that line.
    private readonly PriorityQueue<Source, ManifestLine> _next = new();

    private ManifestLine _last;

    // The headers of the manifests with the lowest first run and with the highest last run.
    private ManifestHeader? _oldest;
    private ManifestHeader? _newest;

    /// <summary>
    /// Gets the number of manifests that were added.
    /// </summary>
    public int Count => _sources.Count;

    /// <summary>
    /// Gets the header of a manifest that has all the lines: it covers the runs from the lowest to the highest that the manifests cover, and has the ID and
    /// the times of the newest.
    /// </summary>
    /// <exception cref="InvalidOperationException">No manifest was added.</exception>
    public ManifestHeader Header
    {
        get {
            if (_oldest is null || _newest is null)
                throw new InvalidOperationException("No manifest was added.");

            return new ManifestHeader(chainId, _newest.Newest, _oldest.FirstRun, _oldest.Previous, _newest.Times);
        }
    }

    /// <summary>
    /// Adds a manifest, reads its header and its first line, and returns the header. Called before the first line of the merge is read.
    /// </summary>
    /// <param name="name">What the manifest is called in the message of an exception that says it is damaged.</param>
    /// <param name="stream">The manifest, which the merge disposes, also if this method throws.</param>
    /// <exception cref="InvalidDataException">The file is not a manifest, is damaged, or is the manifest of another chain.</exception>
    /// <exception cref="NotSupportedException">The manifest is of a newer version of the format.</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    public ManifestHeader Add(string name, Stream stream)
    {
        var source = new Source(name, stream);
        _sources.Add(source);

        var header = source.Open(bufferSize);

        if (header.ChainId != chainId)
            throw new InvalidDataException($"The manifest '{name}' is of the chain '{header.ChainId}' and not of '{chainId}'.");

        if (_oldest is null || header.FirstRun < _oldest.FirstRun)
            _oldest = header;

        if (_newest is null || header.LastRun > _newest.LastRun)
            _newest = header;

        if (source.TryRead(out var line))
            _next.Enqueue(source, line);

        return header;
    }

    /// <summary>
    /// Reads the next line. Returns <see langword="false"/> when there are no more, and every manifest has then been found to be undamaged.
    /// </summary>
    /// <exception cref="InvalidDataException">A manifest is damaged.</exception>
    /// <exception cref="IOException">A stream could not be read.</exception>
    public bool TryRead(out ManifestLine line)
    {
        while (_next.TryPeek(out var source, out line))
        {
            if (source.TryRead(out var following))
                _next.DequeueEnqueue(source, following);
            else
                _next.Dequeue();

            // The same line of two manifests: the size, which does not make it another, cannot differ.
            if (_last != default && line.CompareTo(_last) is 0)
                continue;

            _last = line;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Closes every manifest.
    /// </summary>
    public void Dispose()
    {
        foreach (var source in _sources)
            source.Dispose();

        _sources.Clear();
        _next.Clear();
    }

    private sealed class Source(string name, Stream stream) : IDisposable
    {
        private ManifestReader? _reader;

        public ManifestHeader Open(int bufferSize)
        {
            try
            {
                _reader = ManifestReader.Open(stream, bufferSize);
                return _reader.Header;
            }
            catch (InvalidDataException ex)
            {
                throw GetDamagedException(ex);
            }
        }

        public bool TryRead(out ManifestLine line)
        {
            try
            {
                return _reader!.TryRead(out line);
            }
            catch (InvalidDataException ex)
            {
                throw GetDamagedException(ex);
            }
        }

        public void Dispose()
        {
            _reader?.Dispose();
            stream.Dispose();
        }

        // Many manifests are open at once, and what a reader says does not tell them apart.
        private InvalidDataException GetDamagedException(InvalidDataException ex) => new($"The manifest '{name}' cannot be read. {ex.Message}", ex);
    }
}
