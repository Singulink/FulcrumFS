using System.Runtime.InteropServices;

namespace FulcrumFS;

/// <summary>
/// Sorts the candidates of a run's report (see <see cref="RepoReport"/>) with a bounded amount of memory, whatever their number: a fixed number of them is
/// held, and past it they are written in sorted pieces to temporary files in the journal directory, which are then merged.
/// </summary>
/// <remarks>
/// <para>
/// The candidates are added in any order (<see cref="Add"/>), the sort is completed (<see cref="Complete"/>), and they are read in order
/// (<see cref="TryRead"/>; see <see cref="RepoReportCandidate.Compare"/>). A candidate that was added more than once is given at least once. A sort whose
/// candidates fit in memory creates no file.</para>
/// <para>
/// <b>Rounds.</b> No more than a fixed number of pieces is open at once. While there are more pieces, some of them are merged into a new one, which is
/// added after the others, so that the pieces that have been merged least often come first.</para>
/// <para>
/// <b>No file is left open or left behind.</b> A piece is deleted as soon as everything in it has been merged into another or read. A call that fails or is
/// cancelled closes and deletes what there is before it throws, and the sort is then of no more use: every later call throws an
/// <see cref="ObjectDisposedException"/> that names the failure. Disposing the sort closes and deletes the same. A piece that a crash leaves, or that could
/// not be deleted, is removed by the next session start or run (see <see cref="RepoReportPiece"/>).</para>
/// <para>
/// The files are changed by path with no check of ownership: their names are never used twice, and nobody else reads them. The type is not thread-safe.
/// </para>
/// </remarks>
internal sealed class RepoReportSort : IDisposable
{
    private readonly IAbsoluteDirectoryPath _journalDirectory;
    private readonly RepoReportOptions _options;
    private readonly CancellationToken _cancellationToken;

    // The candidates that are held. Once the sort is complete they are read from here, up to the index, unless some were written out.
    private readonly List<RepoReportCandidate> _buffer = [];
    private int _nextBuffered;

    // The pieces that no merge has taken yet, the one that is being written included, and the last merge, which is read from.
    private readonly Queue<RepoReportPiece> _pieces = [];
    private Merge? _merge;

    private bool _isCompleted;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoReportSort"/> class. Nothing is created yet.
    /// </summary>
    /// <param name="journalDirectory">The journal directory of the repository.</param>
    /// <param name="options">The bounds on what is held in memory and open at once.</param>
    /// <param name="cancellationToken">The token that every call on the sort observes.</param>
    public RepoReportSort(IAbsoluteDirectoryPath journalDirectory, RepoReportOptions options, CancellationToken cancellationToken)
    {
        options.Validate();

        _journalDirectory = journalDirectory;
        _options = options;
        _cancellationToken = cancellationToken;
    }

    /// <summary>
    /// Gets what the first call that failed or was cancelled threw, or <see langword="null"/> if none has.
    /// </summary>
    public Exception? Failure { get; private set; }

    /// <summary>
    /// Gets or sets the test hook that is called with the path of a piece before each write to it. An <see cref="IOException"/> thrown from it is taken for
    /// a failure of the write. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<IAbsoluteFilePath>? WritingHook { get; set; }

    /// <summary>
    /// Adds a candidate.
    /// </summary>
    /// <exception cref="IOException">A piece could not be written.</exception>
    /// <exception cref="InvalidOperationException">The sort has been completed.</exception>
    public void Add(in RepoReportCandidate candidate)
    {
        EnsureUsable(isCompleted: false);

        if (candidate == default)
            throw new ArgumentException("The default value is not a candidate.", nameof(candidate));

        try
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (_buffer.Count == _options.MaxBufferedCandidates)
                WriteBuffer();

            _buffer.Add(candidate);
        }
        catch (Exception ex)
        {
            Fail(ex);
            throw;
        }
    }

    /// <summary>
    /// Ends the adding, and merges pieces until those that are left can be read at once.
    /// </summary>
    /// <exception cref="IOException">A piece could not be written or read.</exception>
    /// <exception cref="InvalidDataException">A piece does not hold what was written to it.</exception>
    /// <exception cref="InvalidOperationException">The sort has been completed already.</exception>
    public void Complete()
    {
        EnsureUsable(isCompleted: false);

        try
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (_pieces.Count is 0)
            {
                SortBuffer();
            }
            else
            {
                WriteBuffer();
                _buffer.TrimExcess();

                while (_pieces.Count > _options.MaxOpenPieces)
                    MergeIntoOne();

                _merge = new Merge(_options.PieceBufferSize);
                TakePieces(_merge, _pieces.Count);
            }

            _isCompleted = true;
        }
        catch (Exception ex)
        {
            Fail(ex);
            throw;
        }
    }

    /// <summary>
    /// Reads the next candidate in order. Returns <see langword="false"/> when there are no more, and no piece is then left.
    /// </summary>
    /// <exception cref="IOException">A piece could not be read.</exception>
    /// <exception cref="InvalidDataException">A piece does not hold what was written to it.</exception>
    /// <exception cref="InvalidOperationException">The sort has not been completed.</exception>
    public bool TryRead(out RepoReportCandidate candidate)
    {
        EnsureUsable(isCompleted: true);

        try
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (_merge is not null)
            {
                if (_merge.TryRead(out candidate))
                    return true;

                _merge.Dispose();
                return false;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
            throw;
        }

        bool hasNext = _nextBuffered < _buffer.Count;
        candidate = hasNext ? _buffer[_nextBuffered++] : default;

        return hasNext;
    }

    /// <summary>
    /// Ends the sort for a failure, which every later call names: closes and deletes every piece that is left. Only the first failure is kept.
    /// </summary>
    public void Fail(Exception failure)
    {
        Failure ??= failure;
        Dispose();
    }

    /// <summary>
    /// Throws if the sort has been disposed or has failed.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The sort has been disposed, or an earlier call has failed or been cancelled, which is then the inner
    /// exception.</exception>
    public void ThrowIfDisposed()
    {
        if (Failure is not null)
            throw new ObjectDisposedException($"The report of the run is of no more use, because an earlier call on it failed: {Failure.Message}", Failure);

        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    /// <summary>
    /// Closes and deletes every piece that is left.
    /// </summary>
    public void Dispose()
    {
        _isDisposed = true;

        _merge?.Dispose();

        while (_pieces.TryDequeue(out var piece))
            piece.Delete();
    }

    private void SortBuffer() => CollectionsMarshal.AsSpan(_buffer).Sort(RepoReportCandidate.Compare);

    // Writes the candidates that are held to a new piece.
    private void WriteBuffer()
    {
        SortBuffer();

        using var writer = CreatePiece();

        foreach (ref readonly var candidate in CollectionsMarshal.AsSpan(_buffer))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            writer.Write(candidate);
        }

        writer.Complete();
        _buffer.Clear();
    }

    // Merges the first pieces into one that comes last: as many as can be open at once, or fewer if that is enough for the last merge.
    private void MergeIntoOne()
    {
        int count = Math.Min(_options.MaxOpenPieces, _pieces.Count - _options.MaxOpenPieces + 1);

        using var merge = new Merge(_options.PieceBufferSize);
        TakePieces(merge, count);

        using var writer = CreatePiece();

        while (merge.TryRead(out var candidate))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            writer.Write(candidate);
        }

        writer.Complete();
    }

    private void TakePieces(Merge merge, int count)
    {
        for (int i = 0; i < count; i++)
            merge.Add(_pieces.Dequeue());
    }

    private RepoReportPiece.Writer CreatePiece()
    {
        var piece = new RepoReportPiece(JournalTemporaryFile.GetNewFile(_journalDirectory));

        // Before the file is created, so that it is deleted whatever fails from here on.
        _pieces.Enqueue(piece);

        return new RepoReportPiece.Writer(piece, _options.PieceBufferSize, WritingHook);
    }

    private void EnsureUsable(bool isCompleted)
    {
        ThrowIfDisposed();

        if (_isCompleted != isCompleted)
            throw new InvalidOperationException(isCompleted ? "The sort has not been completed." : "The sort has been completed.");
    }

    // A merge of pieces, which it owns: it closes and deletes them when it is disposed.
    private sealed class Merge(int bufferSize) : IDisposable
    {
        private static readonly Comparer<RepoReportCandidate> _comparer = Comparer<RepoReportCandidate>.Create(RepoReportCandidate.Compare);

        private readonly List<RepoReportPiece> _pieces = [];
        private readonly List<RepoReportPiece.Reader> _readers = [];

        // The readers that have a candidate to give, by that candidate.
        private readonly PriorityQueue<RepoReportPiece.Reader, RepoReportCandidate> _next = new(_comparer);

        public void Add(RepoReportPiece piece)
        {
            _pieces.Add(piece);

            var reader = new RepoReportPiece.Reader(piece, bufferSize);
            _readers.Add(reader);

            if (reader.TryRead(out var candidate))
                _next.Enqueue(reader, candidate);
        }

        public bool TryRead(out RepoReportCandidate candidate)
        {
            if (!_next.TryPeek(out var reader, out candidate))
                return false;

            if (reader.TryRead(out var following))
                _next.DequeueEnqueue(reader, following);
            else
                _next.Dequeue();

            return true;
        }

        public void Dispose()
        {
            foreach (var reader in _readers)
                reader.Dispose();

            foreach (var piece in _pieces)
                piece.Delete();

            _next.Clear();
            _readers.Clear();
            _pieces.Clear();
        }
    }
}
