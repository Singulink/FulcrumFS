using System.Runtime.CompilerServices;
using FulcrumFS.Backup;

namespace FulcrumFS;

// A target of any kind with a test between it and whoever uses it: the test sees each call before it is made and can fail it, can change what is said of an
// object that is opened, can take the lease away, and knows whether anything was written.
internal sealed class ObservedBackupTarget(BackupTarget target) : BackupTarget
{
    private readonly Dictionary<string, int> _openings = [];
    private CancellationTokenSource _leaseLost = new();

    // Runs before each call and before each piece that a listing or a stream gives, with what it is and the key or the prefix. What it throws, the call throws.
    public Action<string, string?>? Calling { get; set; }

    // Changes what is said of an object that is opened. It is also given how often the object has been opened, this time included.
    public Func<BackupObjectInfo, int, BackupObjectInfo>? Opened { get; set; }

    // A key that is listed after the others that begin as it does, up to the first slash.
    public string? ExtraKey { get; set; }

    // How many bytes a reading gives at most.
    public int MaxPieceLength { get; set; } = 4096;

    // The real writer that was opened last, through which a test can change the chain under whoever holds it.
    public BackupChainWriter Writer { get; private set; } = null!;

    public int WriteCount { get; private set; }

    internal override bool TrimsItself => target.TrimsItself;

    public void LoseLease() => _leaseLost.Cancel();

    internal override IAsyncEnumerable<BackupChainAddress> ListChainsAsync(Guid? repositoryId, CancellationToken cancellationToken)
    {
        return target.ListChainsAsync(repositoryId, cancellationToken);
    }

    internal override ValueTask<BackupChainReader> OpenReaderAsync(BackupChainAddress chain, CancellationToken cancellationToken)
    {
        return target.OpenReaderAsync(chain, cancellationToken);
    }

    internal override async ValueTask<BackupChainWriter> OpenWriterAsync(
        BackupChainAddress chain, BackupChainOpenMode mode, CancellationToken cancellationToken)
    {
        Calling?.Invoke("OpenWriter", null);
        mode.ShouldBe(BackupChainOpenMode.Existing);

        _leaseLost = new CancellationTokenSource();
        _openings.Clear();
        Writer = await target.OpenWriterAsync(chain, mode, cancellationToken);

        return new ObservedWriter(this, Writer);
    }

    private sealed class ObservedWriter : BackupChainWriter
    {
        private readonly ObservedBackupTarget _owner;
        private readonly BackupChainWriter _writer;
        private readonly CancellationTokenSource _leaseLost;

        public ObservedWriter(ObservedBackupTarget owner, BackupChainWriter writer)
        {
            _owner = owner;
            _writer = writer;
            _leaseLost = CancellationTokenSource.CreateLinkedTokenSource(writer.LeaseLost, owner._leaseLost.Token);
        }

        public override CancellationToken LeaseLost => _leaseLost.Token;

        public override ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
        {
            _owner.Calling?.Invoke("GetInfo", key);
            return _writer.TryGetInfoAsync(key, cancellationToken);
        }

        public override async IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var info in _writer.ListAsync(prefix, cancellationToken))
            {
                _owner.Calling?.Invoke("List", prefix);
                yield return info;
            }

            if (_owner.ExtraKey is { } extraKey && extraKey.StartsWith(prefix, StringComparison.Ordinal))
                yield return new BackupObjectInfo(extraKey, 0, null, null);

            _owner.Calling?.Invoke("List", prefix);
        }

        public override async ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
        {
            _owner.Calling?.Invoke("OpenRead", key);

            var stream = await _writer.OpenReadAsync(key, offset, cancellationToken);
            int openings = _owner._openings[key] = _owner._openings.GetValueOrDefault(key) + 1;

            return new BackupObjectStream(_owner.Opened?.Invoke(stream.Info, openings) ?? stream.Info, new ObservedStream(_owner, key, stream.Content));
        }

        public override ValueTask PutAsync(string key, BackupContent content, CancellationToken cancellationToken) => throw NoteWrite();

        public override ValueTask FlushAsync(CancellationToken cancellationToken) => throw NoteWrite();

        public override ValueTask<string> CommitAsync(string key, BackupContent content, BackupCondition condition, CancellationToken cancellationToken)
        {
            throw NoteWrite();
        }

        public override ValueTask<IReadOnlyList<BackupDeleteFailure>> DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            throw NoteWrite();
        }

        public override ValueTask DeleteChainAsync(CancellationToken cancellationToken) => throw NoteWrite();

        public override async ValueTask DisposeAsync()
        {
            await _writer.DisposeAsync();
            _leaseLost.Dispose();
        }

        private InvalidOperationException NoteWrite()
        {
            _owner.WriteCount++;
            return new InvalidOperationException("Nothing is written to the chain.");
        }
    }

    private sealed class ObservedStream(ObservedBackupTarget owner, string key, Stream stream) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            owner.Calling?.Invoke("Read", key);
            return await stream.ReadAsync(buffer[..Math.Min(buffer.Length, owner.MaxPieceLength)], cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}
