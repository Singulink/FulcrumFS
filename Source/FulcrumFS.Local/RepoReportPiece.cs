using System.Buffers;
using System.Text;
using FulcrumFS.Backup;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS;

/// <summary>
/// A piece of the sort of a run's report (see <see cref="RepoReportSort"/>): a temporary file of the journal that holds candidates in order, each once.
/// </summary>
/// <remarks>
/// <para>
/// <b>The records.</b> A piece holds nothing but records, one after the other, each as long as its candidate needs: one byte for the kind, the 16 bytes of
/// the file's GUID in the order in which they are spelled, one byte for the length of the variant ID, which is zero unless the candidate names a
/// variant, and the characters of the variant ID, which are all ASCII.</para>
/// <para>
/// <b>The name</b> is that of every temporary file of the journal (see <see cref="JournalTemporaryFile"/>). It is what a piece that an interrupted run left
/// is known by: the next run and the next session start remove it with the other temporary files that their listing finds
/// (<see cref="JournalListing.DeleteTemporaryFiles"/>). Only the sort that wrote a piece reads it, so it has no header, is not flushed to disk, and is no
/// part of the format of a repository.</para>
/// <para>
/// <b>The checksum</b> of what was written is held in memory, and the reader compares it with that of what it read once it has come to the end of the piece. So
/// a piece that was changed after it was written fails the report, whatever the change made of its records, before the last line of the report is given.</para>
/// </remarks>
internal sealed class RepoReportPiece(IAbsoluteFilePath file)
{
    /// <summary>
    /// The length of the longest record: that of a candidate with the longest variant ID that a touch can name.
    /// </summary>
    public const int MaxRecordLength = FixedLength + TouchMarker.MaxVariantIdLength;

    private const int GuidStart = 1;
    private const int GuidLength = 16;
    private const int VariantLengthStart = GuidStart + GuidLength;
    private const int FixedLength = VariantLengthStart + 1;

    // Of what was written so far.
    private Crc32C _checksum;

    /// <summary>
    /// Gets the path of the piece.
    /// </summary>
    public IAbsoluteFilePath File { get; } = file;

    /// <summary>
    /// Gets the number of bytes that were written to the piece.
    /// </summary>
    public long Length { get; private set; }

    /// <summary>
    /// Deletes the piece, which is closed. One that is not there is no failure, and one that cannot be deleted is left for the next session start or run.
    /// </summary>
    public void Delete()
    {
        try
        {
            File.TryDelete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private InvalidDataException GetDamagedException()
    {
        return new($"The temporary file '{File.Name}' of the run's report was changed: it does not hold what was written to it.");
    }

    /// <summary>
    /// Writes a piece through a buffer of a fixed size.
    /// </summary>
    public sealed class Writer : IDisposable
    {
        private readonly RepoReportPiece _piece;
        private readonly int _bufferSize;
        private readonly Action<IAbsoluteFilePath>? _writingHook;
        private readonly SafeFileHandle _handle;

        private byte[]? _buffer;
        private int _buffered;
        private RepoReportCandidate _last;

        /// <summary>
        /// Initializes a new instance of the <see cref="Writer"/> class and creates the file of the piece.
        /// </summary>
        /// <exception cref="IOException">The file could not be created.</exception>
        public Writer(RepoReportPiece piece, int bufferSize, Action<IAbsoluteFilePath>? writingHook)
        {
            _piece = piece;
            _bufferSize = bufferSize;
            _writingHook = writingHook;
            _handle = piece.File.OpenHandle(FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
            _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        }

        /// <summary>
        /// Writes the next candidate in order. One that equals the last is passed over.
        /// </summary>
        /// <exception cref="IOException">The piece could not be written.</exception>
        public void Write(in RepoReportCandidate candidate)
        {
            if (candidate == _last)
                return;

            _last = candidate;

            int variantLength = candidate.VariantId?.Length ?? 0;
            int length = FixedLength + variantLength;

            if (_buffered + length > _bufferSize)
                WriteBuffer();

            var record = _buffer.AsSpan(_buffered, length);

            record[0] = (byte)candidate.Kind;
            candidate.FileGuid.TryWriteBytes(record.Slice(GuidStart, GuidLength), bigEndian: true, out _);
            record[VariantLengthStart] = (byte)variantLength;
            Encoding.ASCII.GetBytes(candidate.VariantId, record[FixedLength..]);

            _buffered += length;
        }

        /// <summary>
        /// Writes what the buffer still holds. The piece is then complete.
        /// </summary>
        /// <exception cref="IOException">The piece could not be written.</exception>
        public void Complete() => WriteBuffer();

        /// <summary>
        /// Closes the file. Nothing more is written to it, and it stays where it is.
        /// </summary>
        public void Dispose()
        {
            _handle.Dispose();

            if (_buffer is { } buffer)
            {
                _buffer = null;
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private void WriteBuffer()
        {
            _writingHook?.Invoke(_piece.File);

            RandomAccess.Write(_handle, _buffer.AsSpan(0, _buffered), _piece.Length);
            _piece._checksum.Append(_buffer.AsSpan(0, _buffered));
            _piece.Length += _buffered;
            _buffered = 0;
        }
    }

    /// <summary>
    /// Reads a complete piece through a buffer of a fixed size.
    /// </summary>
    /// <remarks>
    /// The run wrote the piece itself a moment ago, so only damage explains one that is shorter than what was written, holds something that is no record, is
    /// not in order, or has another checksum. The report would silently be another one, so reading the piece then fails. A change that leaves valid records in
    /// order is noticed only when the end of the piece is read: the candidates given until then may be wrong ones.
    /// </remarks>
    public sealed class Reader : IDisposable
    {
        private readonly RepoReportPiece _piece;
        private readonly int _bufferSize;
        private readonly SafeFileHandle _handle;

        // The part of the buffer that holds what was read and not given yet, and how much of the piece has been read.
        private byte[]? _buffer;
        private int _start;
        private int _end;
        private long _read;
        private Crc32C _checksum;

        private RepoReportCandidate _last;

        /// <summary>
        /// Initializes a new instance of the <see cref="Reader"/> class and opens the piece.
        /// </summary>
        /// <exception cref="IOException">The piece could not be opened, or is no longer there.</exception>
        public Reader(RepoReportPiece piece, int bufferSize)
        {
            _piece = piece;
            _bufferSize = bufferSize;
            _handle = piece.File.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        }

        /// <summary>
        /// Reads the next candidate. Returns <see langword="false"/> at the end of the piece.
        /// </summary>
        /// <exception cref="IOException">The piece could not be read.</exception>
        /// <exception cref="InvalidDataException">The piece does not hold what was written to it.</exception>
        public bool TryRead(out RepoReportCandidate candidate)
        {
            candidate = default;

            if (_end - _start < MaxRecordLength && _read < _piece.Length)
                Fill();

            var remaining = _buffer.AsSpan(_start, _end - _start);

            if (remaining.IsEmpty)
                return false;

            if (remaining.Length < FixedLength || remaining.Length < FixedLength + remaining[VariantLengthStart])
                throw _piece.GetDamagedException();

            int length = FixedLength + remaining[VariantLengthStart];
            var fileGuid = new Guid(remaining.Slice(GuidStart, GuidLength), bigEndian: true);
            string? variantId = length is FixedLength ? null : Encoding.ASCII.GetString(remaining[FixedLength..length]);

            if (!RepoReportCandidate.TryCreate((RepoReportCandidateKind)remaining[0], fileGuid, variantId, out candidate) ||
                (_last != default && RepoReportCandidate.Compare(_last, candidate) >= 0))
            {
                throw _piece.GetDamagedException();
            }

            _last = candidate;
            _start += length;

            return true;
        }

        /// <summary>
        /// Closes the piece, which stays where it is.
        /// </summary>
        public void Dispose()
        {
            _handle.Dispose();

            if (_buffer is { } buffer)
            {
                _buffer = null;
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // Moves what is left in the buffer to its start and reads on behind it, up to the end of the piece or of the buffer.
        private void Fill()
        {
            var buffer = _buffer.AsSpan(0, _bufferSize);

            buffer[_start.._end].CopyTo(buffer);
            _end -= _start;
            _start = 0;

            while (_end < buffer.Length && _read < _piece.Length)
            {
                int count = (int)Math.Min(buffer.Length - _end, _piece.Length - _read);
                int read = RandomAccess.Read(_handle, buffer.Slice(_end, count), _read);

                if (read is 0)
                    throw _piece.GetDamagedException();

                _checksum.Append(buffer.Slice(_end, read));
                _end += read;
                _read += read;
            }

            if (_read == _piece.Length && _checksum.Value != _piece._checksum.Value)
                throw _piece.GetDamagedException();
        }
    }
}
