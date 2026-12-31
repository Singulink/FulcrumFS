using Amazon.Runtime;
using Amazon.S3.Model;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of an object as it arrives. It fails with a <see cref="BackupTargetException"/> if the connection breaks off or gives nothing for too long.
/// </summary>
/// <param name="key">The key of the object, for messages.</param>
/// <param name="response">The answer that brings the content. It is disposed with the stream.</param>
/// <param name="length">The number of bytes from the offset that was asked for to the end of the object.</param>
/// <param name="timeout">How long a reading may take.</param>
internal sealed class S3ReadStream(string key, GetObjectResponse response, long length, TimeSpan timeout) : Stream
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
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            return Count(buffer.Length, await response.ResponseStream.ReadAsync(buffer, timeoutSource.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && TryMap(ex, out var mapped))
        {
            throw mapped;
        }
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        try
        {
            return Count(count, response.ResponseStream.Read(buffer, offset, count));
        }
        catch (Exception ex) when (TryMap(ex, out var mapped))
        {
            throw mapped;
        }
    }

    /// <inheritdoc/>
    public override void Flush() => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            response.Dispose();

        base.Dispose(disposing);
    }

    private int Count(int asked, int read)
    {
        _remaining -= read;

        if (read is 0 && asked > 0 && _remaining > 0)
            throw new EndOfStreamException("The content ended early.");

        return read;
    }

    private bool TryMap(Exception exception, [NotNullWhen(true)] out BackupTargetException? mapped)
    {
        mapped = null;

        if (!S3Failure.TryMap(exception, out var failure))
            return false;

        // The client compares the checksum of a whole object at its end, and throws an exception of its own if it is not the one that the service gave.
        if (exception is AmazonClientException)
            failure = failure with { Kind = BackupTargetErrorKind.Mismatch, Reason = null };

        mapped = failure.CreateException($"The reading of '{key}'", exception);
        return true;
    }
}
