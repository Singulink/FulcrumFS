namespace FulcrumFS;

/// <summary>
/// Finds the groups in the files directory of a repository, or in the retained directory, by the names of the directories.
/// </summary>
internal static class RepoGroupWalk
{
    /// <summary>
    /// Returns <see langword="true"/> if a name is one of a shard directory, of either level: two lowercase hex digits.
    /// </summary>
    public static bool IsShardName(string name) => name.Length is 2 && char.IsAsciiHexDigitLower(name[0]) && char.IsAsciiHexDigitLower(name[1]);

    /// <summary>
    /// Parses the name of a directory in a second-level shard, and returns <see langword="false"/> if it is not a group that is exactly where the repository
    /// looks for it: a lowercase file ID in the shards that its ID maps to. No operation of the repository finds a group that is anywhere else.
    /// </summary>
    public static bool TryParseGroupName(string name, string shard1Name, string shard2Name, [MaybeNullWhen(false)] out FileId fileId)
    {
        return FileId.TryParseUnsafe(name, out fileId) && name.AsSpan(9, 2).SequenceEqual(shard1Name) && name.AsSpan(11, 2).SequenceEqual(shard2Name);
    }

    /// <summary>
    /// Lists every group for a full backup, one second-level shard after another, in the order of <see cref="BackupFileOrder"/>. A shard is listed when its
    /// turn comes.
    /// </summary>
    /// <param name="layout">The layout of the repository.</param>
    /// <returns>The <see cref="FileId.Guid"/> of each file that has a group, in a list for each shard that is used again for the next one.</returns>
    /// <remarks>
    /// Nothing is passed over: nothing in the library removes the directory of a shard, so one that was listed and is not there any more is a volume that does
    /// not answer. A backup that took it for an empty one would be complete without its files.
    /// </remarks>
    /// <exception cref="IOException">A directory could not be listed, or has gone.</exception>
    public static IEnumerable<IReadOnlyList<Guid>> ListForBackup(RepoLayout layout) => List(layout.FilesDirectory);

    /// <summary>
    /// Lists every group in the retained directory, as <see cref="ListForBackup"/> lists those in the files directory.
    /// </summary>
    /// <exception cref="IOException">A directory could not be listed, or has gone.</exception>
    public static IEnumerable<IReadOnlyList<Guid>> ListRetained(RepoLayout layout) => List(layout.RetainedDirectory);

    private static IEnumerable<IReadOnlyList<Guid>> List(IAbsoluteDirectoryPath directory)
    {
        var files = new List<Guid>();

        foreach (var shard1 in ListShards(directory))
        {
            foreach (var shard2 in ListShards(shard1))
            {
                files.Clear();

                foreach (var group in shard2.GetChildDirectories())
                {
                    if (TryParseGroupName(group.Name, shard1.Name, shard2.Name, out var fileId))
                        files.Add(fileId.Guid);
                }

                files.Sort();
                yield return files;
            }
        }
    }

    private static List<IAbsoluteDirectoryPath> ListShards(IAbsoluteDirectoryPath parent)
    {
        return [.. parent.GetChildDirectories().Where(d => IsShardName(d.Name)).OrderBy(d => d.Name, StringComparer.Ordinal)];
    }
}
