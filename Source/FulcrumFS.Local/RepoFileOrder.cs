namespace FulcrumFS;

/// <summary>
/// The order of a change set and of a manifest (the plan's 9.2): by shard, and within a shard by file ID. It is the order in which a walk of the files
/// directory meets the groups if it takes the names of each directory in ordinal order.
/// </summary>
internal static class RepoFileOrder
{
    // The two shards of a file are the ninth to twelfth hex digit of its ID, which are two whole bytes of the GUID as it is spelled.
    private const int ShardStart = 4;
    private const int ShardLength = 2;

    private const int GuidLength = 16;

    /// <summary>
    /// Compares two files, given as the <see cref="FileId.Guid"/> of their IDs.
    /// </summary>
    public static int Compare(Guid x, Guid y)
    {
        Span<byte> xBytes = stackalloc byte[GuidLength];
        Span<byte> yBytes = stackalloc byte[GuidLength];

        x.TryWriteBytes(xBytes, bigEndian: true, out _);
        y.TryWriteBytes(yBytes, bigEndian: true, out _);

        int result = xBytes.Slice(ShardStart, ShardLength).SequenceCompareTo(yBytes.Slice(ShardStart, ShardLength));

        // The bytes in the order in which they are spelled compare as the text of the IDs does.
        return result is not 0 ? result : xBytes.SequenceCompareTo(yBytes);
    }
}
