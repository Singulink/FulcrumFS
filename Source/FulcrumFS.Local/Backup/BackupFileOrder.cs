using System.Buffers.Binary;

namespace FulcrumFS.Backup;

/// <summary>
/// The order of files in a change set and a manifest: by shard, then by file ID, which is the order of the paths <c>{shard}/{shard}/{file-id}</c> of their
/// groups (see <see cref="RepoLayout.GetGroupDirectory(Guid)"/>). So a sorted file can be read in step with a walk of the tree, or with a listing of a chain:
/// these paths are ASCII, for which every order of text that this library uses is the same (see <see cref="BackupKeyOrder"/>).
/// </summary>
internal static class BackupFileOrder
{
    /// <summary>
    /// Compares two files by the text of their group paths, without producing it.
    /// </summary>
    /// <param name="x">The <see cref="FileId.Guid"/> of a file.</param>
    /// <param name="y">The <see cref="FileId.Guid"/> of the other file.</param>
    public static int Compare(Guid x, Guid y)
    {
        int result = GetShard(x).CompareTo(GetShard(y));

        // GUIDs compare as their text does.
        return result is not 0 ? result : x.CompareTo(y);
    }

    // The two shard levels as one number: the four hex digits after the first hyphen of the ID.
    private static ushort GetShard(Guid fileGuid)
    {
        Span<byte> bytes = stackalloc byte[16];
        fileGuid.TryWriteBytes(bytes);

        return BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
    }
}
