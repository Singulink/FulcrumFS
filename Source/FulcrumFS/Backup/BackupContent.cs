namespace FulcrumFS.Backup;

/// <summary>
/// The content of an object that is put on a target.
/// </summary>
internal sealed record BackupContent
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BackupContent"/> class.
    /// </summary>
    /// <param name="length">The length in bytes. Content of any other length is refused.</param>
    /// <param name="crc32C">The CRC-32C of the whole content, or <see langword="null"/> if it is not known. Content that does not have it is refused.</param>
    /// <param name="open">Opens the content from its start. It is a function so that a target can repeat a put by itself, and is called once for each attempt.
    /// The target disposes the stream, which need not be able to seek.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public BackupContent(long length, uint? crc32C, Func<CancellationToken, ValueTask<Stream>> open)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        Length = length;
        Crc32C = crc32C;
        Open = open;
    }

    /// <summary>
    /// Gets the length in bytes.
    /// </summary>
    public long Length { get; }

    /// <summary>
    /// Gets the CRC-32C of the whole content, or <see langword="null"/> if it is not known.
    /// </summary>
    public uint? Crc32C { get; }

    /// <summary>
    /// Gets the function that opens the content from its start.
    /// </summary>
    public Func<CancellationToken, ValueTask<Stream>> Open { get; }

    /// <summary>
    /// Creates content that is in memory. The array must not change afterwards.
    /// </summary>
    public static BackupContent FromBytes(byte[] content, uint? crc32C = null)
    {
        return new(content.Length, crc32C, _ => new(new MemoryStream(content, writable: false)));
    }
}
