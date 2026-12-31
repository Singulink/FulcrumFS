namespace FulcrumFS;

/// <summary>
/// Represents the configuration of a key, with which a client proves who it is. <see cref="RemoteServerKey.Create"/> makes a key and its configuration.
/// </summary>
public sealed class RemoteServerKeyOptions
{
    /// <summary>
    /// Gets or sets the ID of the key, which is the part of it that is not secret. Must be set.
    /// </summary>
    /// <remarks>
    /// It has 1 to 64 ASCII letters, digits, hyphens and underscores, and its case does not matter. No other key of the service can have the same ID, also not
    /// one of another area. The ID is written to the log, so one that has the form of a secret is refused.
    /// </remarks>
    public string? Id { get; set; }

    /// <summary>
    /// Gets or sets the hash of the secret of the key: <c>sha256:</c> and the SHA-256 hash of its text in hexadecimal digits. Must be set.
    /// </summary>
    public string? SecretHash { get; set; }

    /// <summary>
    /// Gets the names of the rights of the key. There must be at least one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rights in an area for backups are <c>backup-read</c>, for a restore, and <c>backup-write</c>, for a repository that is backed up, which includes the
    /// right to read.</para>
    /// <para>
    /// <b>Have the rights of a key in one file.</b> .NET merges the lists of several configuration files by the position of their entries, so a second file that
    /// lists fewer rights does not take one away. The application fails to start in that case, unless it gives the service only a section of its configuration,
    /// which hides that there are several files (see <see cref="RemoteServerServiceCollectionExtensions"/>). The log of the start has each key with its
    /// rights.</para>
    /// </remarks>
    public IList<string> Rights { get; } = [];
}
