namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that is thrown when a file or a variant cannot be added because the free space of the repository's volume is below the minimum
/// that the repository keeps free.
/// </summary>
/// <remarks>
/// <para>
/// Nothing was written, and the transaction of an add of a file is as it was: the add can be made again once space has been freed.</para>
/// <para>
/// The minimum keeps room for what the repository itself has to write, so that commits, deletions and housekeeping go on working when adds have
/// used the volume up. This exception is a type of its own so that a caller can tell a volume that is short of space from every other failure of
/// an add, without reading a message or an error code.</para>
/// </remarks>
public sealed class RepoInsufficientFreeSpaceException : IOException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoInsufficientFreeSpaceException"/> class.
    /// </summary>
    /// <param name="availableFreeSpace">The free space of the repository's volume, in bytes, by the reading that the add went by.</param>
    /// <param name="minimumFreeSpace">The minimum free space, in bytes.</param>
    public RepoInsufficientFreeSpaceException(long availableFreeSpace, long minimumFreeSpace)
        : base(
            $"The volume of the repository has {availableFreeSpace:N0} bytes of free space, which is below the minimum of {minimumFreeSpace:N0} " +
            "bytes that adding a file requires. Nothing was added.")
    {
        AvailableFreeSpace = availableFreeSpace;
        MinimumFreeSpace = minimumFreeSpace;
    }

    /// <summary>
    /// Gets the free space of the repository's volume, in bytes, by the reading that the add went by, which can be slightly older than the add.
    /// </summary>
    public long AvailableFreeSpace { get; }

    /// <summary>
    /// Gets the minimum free space that the repository keeps, in bytes.
    /// </summary>
    public long MinimumFreeSpace { get; }
}
