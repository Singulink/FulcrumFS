namespace FulcrumFS;

/// <summary>
/// Represents the configuration of an area for backups: a directory that holds the backup chains of any number of repositories, and the keys that reach it.
/// </summary>
public sealed class RemoteServerBackupAreaOptions
{
    /// <summary>
    /// Gets or sets the absolute path of the directory that holds the chains of the area. Must be set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The directory must exist. It is never created, so that a volume that is not there is told from an area that holds nothing yet. On Linux and macOS the
    /// directory that a volume is mounted at exists without the volume too, so give a directory inside the volume and not its mount point.</para>
    /// <para>
    /// It must be on a local file system, as the directory of a <see cref="FileSystemBackupTarget"/> must. A UNC path and a network drive of Windows are
    /// refused. A network file system that is mounted on Linux or macOS is not supported either, and is not detected.</para>
    /// <para>
    /// The directories of two areas cannot be the same, and none can be inside another, whether by their paths or by a symbolic link or a junction anywhere in
    /// them. The links are followed when the application starts, and the short names of Windows, such as <c>PROGRA~1</c>, count as the long ones. A directory
    /// that is reached in two ways without either, such as a volume that is mounted twice or a drive of <c>subst</c>, is not detected.</para>
    /// <para>
    /// The service needs access to this directory and not to its parents. If it cannot read one of those, it does not follow a link there, and logs a warning
    /// that says so.</para>
    /// <para>
    /// It cannot be the directory of a repository or of a backup chain, or be inside one.</para>
    /// </remarks>
    public string? Directory { get; set; }

    /// <summary>
    /// Gets or sets the least time that the service keeps the deleted files of a chain in the area, whatever retention the chain asks for, or
    /// <see langword="null"/> for none. Must be positive. Default is <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <b>The limit is not available in this version.</b> An application that sets it fails to start.
    /// </remarks>
    public TimeSpan? MinimumRetention { get; set; }

    /// <summary>
    /// Gets or sets the most bytes that the chains of the area can have together, or <see langword="null"/> for no limit. Must be positive. Default is
    /// <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <b>The limit is not available in this version.</b> An application that sets it fails to start.
    /// </remarks>
    public long? QuotaBytes { get; set; }

    /// <summary>
    /// Gets the keys that reach the area. No client reaches an area without keys.
    /// </summary>
    /// <remarks>
    /// <b>A key that is removed or replaced works until the application is started again</b> (see <see cref="RemoteServerOptions"/>).
    /// </remarks>
    public IList<RemoteServerKeyOptions> Keys { get; } = [];
}
