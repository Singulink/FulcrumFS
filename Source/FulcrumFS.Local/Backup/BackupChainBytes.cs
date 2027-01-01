namespace FulcrumFS.Backup;

/// <summary>
/// Says what the byte total of a chain counts, which is the same for an apply, a base, a trim and the comparison of a restore (the plan's 10.8).
/// </summary>
internal static class BackupChainBytes
{
    /// <summary>
    /// Returns <see langword="true"/> if an object of a group is among the bytes of its chain. An entry with a name that no backup puts is not, such as what a file
    /// browser leaves in a directory.
    /// </summary>
    public static bool Counts(BackupObjectInfo groupObject) => Counts(RestoreSource.GetEntryName(groupObject));

    /// <summary>
    /// Returns <see langword="true"/> if an entry with the name is among the bytes of its chain.
    /// </summary>
    public static bool Counts(string entryName) => RepoGroupEntry.Parse(entryName).Kind is not RepoGroupEntryKind.Other;
}
