namespace FulcrumFS;

/// <summary>
/// Represents the configuration of the role of a FulcrumFS service that accepts backups.
/// </summary>
public sealed class RemoteServerBackupsOptions
{
    /// <summary>
    /// Gets the areas by name. There must be at least one.
    /// </summary>
    /// <remarks>
    /// The name of an area has 1 to 64 ASCII letters, digits, hyphens and underscores, as the ID of a backup target has, and its case does not matter. It is
    /// part of the addresses that clients use, so an area that is renamed is a new one for them.
    /// </remarks>
    public IDictionary<string, RemoteServerBackupAreaOptions> Areas { get; } =
        new Dictionary<string, RemoteServerBackupAreaOptions>(StringComparer.OrdinalIgnoreCase);
}
