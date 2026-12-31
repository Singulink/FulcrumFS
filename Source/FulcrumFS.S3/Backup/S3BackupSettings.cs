namespace FulcrumFS.Backup;

/// <summary>
/// The sizes and times that an <see cref="S3BackupTarget"/> works with. A host cannot set them; the tests do.
/// </summary>
internal sealed record S3BackupSettings
{
    /// <summary>
    /// Gets the settings that every target outside the tests has.
    /// </summary>
    public static S3BackupSettings Default { get; } = new();

    /// <summary>
    /// Gets the length in bytes up to which content is put with one request, and the length of a part of what is longer, unless that would make more parts than
    /// a service takes. The services take no part below 5 MiB, other than the last one.
    /// </summary>
    public int PartLength { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    /// Gets the number of objects that a page of a listing has at most.
    /// </summary>
    public int PageLength { get; init; } = 1000;

    /// <summary>
    /// Gets the least time between the starts of two paced writes to one key (see <see cref="S3WritePacer"/>).
    /// </summary>
    public TimeSpan WriteInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets how long to wait before a request that failed is repeated for the first time. Each further wait is twice as long.
    /// </summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets how long a request with no content may take, and how long a stream may give nothing. A request that sends content gets more time for it.
    /// </summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long the completion of an upload may take. AWS documents that it can take several minutes, in which it sends white space.
    /// </summary>
    public TimeSpan CompletionTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets the clock that the lease goes by, and the time for which a request that was not answered counts as in flight.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
