namespace FulcrumFS.Remote;

/// <summary>
/// The rights of a key. Those of each role are values of their own, so that a key of one role has none in the other.
/// </summary>
[Flags]
internal enum RemoteServerRights
{
    /// <summary>
    /// No right.
    /// </summary>
    None = 0,

    /// <summary>
    /// List and read the chains of an area, and hold the lease of one.
    /// </summary>
    BackupRead = 1,

    /// <summary>
    /// Write the chains of an area. A key that has this right has <see cref="BackupRead"/> too.
    /// </summary>
    BackupWrite = 2,
}
