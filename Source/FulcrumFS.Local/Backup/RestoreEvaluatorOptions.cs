namespace FulcrumFS.Backup;

/// <summary>
/// The bounds on what a <see cref="RestoreEvaluator"/> has open and holds in memory at once. No public option sets them: a restore uses the defaults, and
/// tests set them.
/// </summary>
internal sealed class RestoreEvaluatorOptions
{
    /// <summary>
    /// Gets the largest number of manifests, temporary files included, that are open at once. While there are more, some are first merged into one.
    /// </summary>
    public int MaxOpenManifests { get; init; } = 16;

    /// <summary>
    /// Gets the number of bytes of each open manifest that are held in memory.
    /// </summary>
    public int BufferSize { get; init; } = BackupLineFormat.DefaultBufferSize;

    /// <summary>
    /// Throws if a setting is out of range.
    /// </summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxOpenManifests, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(BufferSize, BackupLineFormat.MinBufferSize);
    }
}
