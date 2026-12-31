namespace FulcrumFS;

/// <summary>
/// Represents the configuration of a FulcrumFS service, which says what the service does: each role has a section of its own, and a section that is missing
/// turns its role off.
/// </summary>
/// <remarks>
/// <para>
/// The options are checked when the application starts, which fails with a list of every problem if they are not valid, or if no role is configured.</para>
/// <para>
/// <b>They are read once, when the application starts. Every change needs a restart, and so does the revocation of a key:</b> one that is removed or whose hash
/// is replaced works until then. A restart costs the clients little: each writer of a backup loses its lease, so its backup pass fails and is made again at its
/// next run, which skips what has arrived already, and a request that is under way is cut off if it does not end in time.</para>
/// <para>
/// This is a configuration with one area for backups:</para>
/// <code>
/// {
///   "Backups": {
///     "Areas": {
///       "group-a": {
///         "Directory": "E:/backups/group-a",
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
