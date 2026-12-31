namespace FulcrumFS;

/// <summary>
/// Represents the configuration of the role of a FulcrumFS service that serves repositories to remote clients, which is not available in this version (see
/// <see cref="RemoteServerOptions.Repositories"/>).
/// </summary>
public sealed class RemoteServerRepositoriesOptions
{
    /// <summary>
    /// Gets or sets the absolute path of the directory that holds the repositories. Must be set, must be on a local file system and must exist.
    /// </summary>
    public string? Directory { get; set; }
}
