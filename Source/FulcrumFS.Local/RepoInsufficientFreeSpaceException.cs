namespace FulcrumFS;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// The exception that an add throws while the free space of the repository's volume is below the floor (see
/// <see cref="RepoOwner.EnsureFreeSpaceForAdd"/>). Nothing was written, and the transaction is as it was: the add can be made again once space
/// has been freed, which deleting through the repository does.
/// </summary>
/// <remarks>
/// <para>
/// It is an error of its own so that a call site can tell "the volume is short of space" from every other failure of an add, without reading a
/// message or an error code.</para>
/// <para>
/// <b>Internal until the change-over of the public types,</b> which makes this type public and settles its name.</para>
/// </remarks>
internal sealed class RepoInsufficientFreeSpaceException : IOException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoInsufficientFreeSpaceException"/> class.
    /// </summary>
    /// <param name="availableFreeSpace">The free space of the repository's volume, in bytes, by the reading that the add went by.</param>
    /// <param name="minimumFreeSpace">The floor, in bytes.</param>
    public RepoInsufficientFreeSpaceException(long availableFreeSpace, long minimumFreeSpace)
        : base(
            $"The volume of the repository has {availableFreeSpace:N0} bytes of free space, which is below the minimum of {minimumFreeSpace:N0} " +
            "bytes that adding a file requires. Nothing was added.")
    {
        AvailableFreeSpace = availableFreeSpace;
        MinimumFreeSpace = minimumFreeSpace;
    }

    /// <summary>
    /// Gets the free space of the repository's volume, in bytes, by the reading that the add went by, which can be up to a second old.
    /// </summary>
    public long AvailableFreeSpace { get; }

    /// <summary>
    /// Gets the floor, in bytes.
    /// </summary>
    public long MinimumFreeSpace { get; }
}
