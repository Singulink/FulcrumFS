namespace FulcrumFS.Backup;

/// <summary>
/// The content of an object that is read from a file-system target, from an offset to its end. A reading that fails throws a
/// <see cref="BackupTargetException"/>, and so does one that comes to an end before the content does.
/// </summary>
internal sealed class FileSystemBackupStream(FileStream stream, long length) : Stream
{
    private long _remaining = length;

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return Advance(buffer.Length, await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw GetException(ex);
        }
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        try
        {
            return Advance(buffer.Length, stream.Read(buffer));
        }
        catch (Exception ex) when (FileSystemBackupErrors.IsFileSystemError(ex))
        {
            throw GetException(ex);
        }
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        await stream.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            stream.Dispose();

        base.Dispose(disposing);
    }

    private int Advance(int requested, int count)
    {
        _remaining -= count;

        if (count is 0 && requested > 0 && _remaining > 0)
        {
            throw new BackupTargetException(
                BackupTargetErrorKind.Unreachable, $"The file '{stream.Name}' of the backup chain ended {_remaining} bytes before its end.");
        }

        return count;
    }

    private BackupTargetException GetException(Exception exception)
    {
        return FileSystemBackupErrors.Create($"The file '{stream.Name}' of the backup chain could not be read.", exception);
    }
}
