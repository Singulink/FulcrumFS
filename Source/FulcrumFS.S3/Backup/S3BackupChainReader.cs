namespace FulcrumFS.Backup;

/// <summary>
/// Reads a chain on an S3-style service without its lease.
/// </summary>
internal sealed class S3BackupChainReader : BackupChainReader
{
    private readonly S3ChainObjects _objects;
    private readonly User _user = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="S3BackupChainReader"/> class.
    /// </summary>
    /// <param name="store">The bucket.</param>
    /// <param name="prefix">The key of the chain in the bucket, with a <c>/</c> at its end.</param>
    public S3BackupChainReader(S3BackupStore store, string prefix)
    {
        _objects = new S3ChainObjects(store, prefix, _user);
    }

    /// <inheritdoc/>
    public override async ValueTask<BackupObjectInfo?> TryGetInfoAsync(string key, CancellationToken cancellationToken)
    {
        return await _objects.TryGetInfoAsync(key, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override IAsyncEnumerable<BackupObjectInfo> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        return _objects.ListAsync(prefix, cancellationToken);
    }

    /// <inheritdoc/>
    public override async ValueTask<BackupObjectStream> OpenReadAsync(string key, long offset, CancellationToken cancellationToken)
    {
        return await _objects.OpenReadAsync(key, offset, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override ValueTask DisposeAsync()
    {
        _user.IsClosed = true;
        return default;
    }

    private sealed class User : S3ChainUser
    {
        public volatile bool IsClosed;

        public override void ThrowIfNotUsable() => ObjectDisposedException.ThrowIf(IsClosed, typeof(BackupChainReader));

        public override void NoteUnansweredWrite() => throw new InvalidOperationException("A reader writes nothing.");
    }
}
