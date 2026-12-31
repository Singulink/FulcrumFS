namespace FulcrumFS;

/// <summary>
/// Represents the configuration of a FulcrumFS service, which says what the service does: each role has a section of its own, and a section that is missing
/// turns its role off.
/// </summary>
/// <remarks>
/// <para>
/// The options are checked when the application starts, which fails with a list of every problem if they are not valid, or if no role is configured. They are
/// read once: a change takes effect when the application is started again.</para>
/// <para>
/// This is a configuration with one area for backups:</para>
/// <code>
/// {
///   "Backups": {
///     "Areas": {
///       "group-a": {
///         "Directory": "E:/backups/group-a",
///         "MinimumRetention": "30.00:00:00",
///         "QuotaBytes": 4000000000000,
///         "Keys": [ { "Id": "node1", "SecretHash": "sha256:...", "Rights": [ "backup-write" ] } ]
///       }
///     }
///   }
/// }
/// </code>
/// </remarks>
public sealed class RemoteServerOptions
{
    /// <summary>
    /// Gets or sets the configuration of the role that serves repositories to remote clients, or <see langword="null"/> if the service does not have it.
    /// Default is <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <b>The role is not available in this version.</b> An application that configures it fails to start.
    /// </remarks>
    public RemoteServerRepositoriesOptions? Repositories { get; set; }

    /// <summary>
    /// Gets or sets the configuration of the role that accepts backups, or <see langword="null"/> if the service does not have it. Default is
    /// <see langword="null"/>.
    /// </summary>
    public RemoteServerBackupsOptions? Backups { get; set; }
}
