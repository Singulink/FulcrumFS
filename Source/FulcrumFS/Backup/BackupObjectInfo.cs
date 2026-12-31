namespace FulcrumFS.Backup;

/// <summary>
/// Describes an object of a chain.
/// </summary>
/// <param name="Key">The key, relative to the chain.</param>
/// <param name="Length">The length of the whole content in bytes.</param>
/// <param name="Tag">An opaque value that changes when the content of the object changes, for <see cref="BackupCondition.MustMatch"/>. It is always there for
/// an object that is put by a commit, except in a listing, where a target may leave it out. For the others it is <see langword="null"/> unless a target has one
/// anyway. Writing the same content again may leave it as it was.</param>
/// <param name="Crc32C">The CRC-32C of the whole content, if the target keeps it.</param>
internal sealed record BackupObjectInfo(string Key, long Length, string? Tag, uint? Crc32C)
{
    /// <summary>
    /// Gets a value indicating whether <see cref="Crc32C"/> is missing because the target has more than one checksum for the content and cannot tell which is its
    /// own. Always <see langword="false"/> for a target that keeps the checksum with the object.
    /// </summary>
    public bool HasUnclearChecksum { get; init; }
}
