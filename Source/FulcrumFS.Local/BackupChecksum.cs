namespace FulcrumFS;

/// <summary>
/// Specifies whether a backup target keeps a checksum of each data file that is copied to it (see <see cref="FileSystemBackupTarget"/>).
/// </summary>
public enum BackupChecksum
{
    /// <summary>
    /// No checksum is kept. Use this if the file system of the target has checksums of its own.
    /// </summary>
    None,

    /// <summary>
    /// The CRC-32C of each data file is computed while it is copied, and kept beside it in the name of an empty file.
    /// </summary>
    Crc32C,
}
