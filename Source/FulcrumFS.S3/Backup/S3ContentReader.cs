namespace FulcrumFS.Backup;

/// <summary>
/// Reads the content of a put and compares it with the length and the checksum that were given for it.
/// </summary>
internal sealed class S3ContentReader(string key, BackupContent content, Stream stream)
{
    private Crc32C _checksum;

    /// <summary>
    /// Fills the buffer with what comes next.
    /// </summary>
    /// <exception cref="BackupTargetException">The content is shorter than was said.</exception>
    public async Task ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);

        // The stream need not look at the token.
        cancellationToken.ThrowIfCancellationRequested();

        if (length < buffer.Length)
            throw new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The content of '{key}' is shorter than the {content.Length} bytes it was said to have.");

        _checksum.Append(buffer.Span);
    }

    /// <summary>
    /// Checks that all of the content was read. It is called before anything of the object can become visible.
    /// </summary>
    /// <exception cref="BackupTargetException">The content is longer than was said or has another checksum.</exception>
    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) > 0)
            throw new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The content of '{key}' is longer than the {content.Length} bytes it was said to have.");

        cancellationToken.ThrowIfCancellationRequested();

        if (content.Crc32C is { } expected && expected != _checksum.Value)
            throw new BackupTargetException(BackupTargetErrorKind.Mismatch, $"The content of '{key}' does not have the checksum that was given.");
    }
}
