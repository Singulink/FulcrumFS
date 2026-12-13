namespace FulcrumFS;

/// <summary>
/// The fetches of a format version 3 repository over the reader of its groups (<see cref="RepoGroupReader"/>): what a fetch of a main file, of a variant
/// or of a whole group returns or throws, and the open of a file with the second read that follows an open that failed. Like the reader it needs no owner,
/// no lock and no journal, so that an instance that never takes the repository lock fetches as the owner does: the owner's fetches
/// (<see cref="FileRepo"/>) make sure of the lock before these and raise the damage that they collect, and an instance without a lock can raise it in
/// its own way.
/// </summary>
/// <remarks>
/// <para>
/// <b>What each answers</b>, as format version 2 answers it (the plan's 7.3, 8.3 and section 12; see <see cref="RepoGroupDamage"/>):</para>
/// <list type="bullet">
/// <item>A file whose group is not there, has the whole-file delete marker or has no main file is not found, and has no variants:
/// <see cref="RepoFileNotFoundException"/>. A main file that has two entries cannot be read: <see cref="RepoCorruptedException"/>.</item>
/// <item>A variant that is missing or retired, or whose slot holds a malformed alias, is not found: <see cref="RepoFileNotFoundException"/>. One whose
/// alias is dangling is not found as such: <see cref="DanglingAliasException"/>. One whose slot holds two entries cannot be read:
/// <see cref="RepoCorruptedException"/>. An alias is given by the data file that it resolves to.</item>
/// <item>A group lists every variant that exists, and its dangling aliases apart (<see cref="RepoFileGroupInfo.DanglingAliases"/>). A slot that holds
/// any other damage is left out.</item>
/// </list>
/// <para>
/// <b>The damage</b> that a read finds is added to a list that the caller gives, each once, whatever the fetch comes to: the caller raises it as its own
/// corruption event once its work is done (the plan's 15.1 rule 4), and throws what the fetch throws.</para>
/// <para>
/// Thread-safe, as the reader is.</para>
/// </remarks>
internal static class RepoFileFetch
{
    /// <summary>
    /// Fetches the main file of a file.
    /// </summary>
    /// <param name="reader">The reader of the groups.</param>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="found">The damage that the fetch has found, to which what it finds now is added once.</param>
    /// <exception cref="RepoFileNotFoundException">The file does not exist.</exception>
    /// <exception cref="RepoCorruptedException">The file has two main files.</exception>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public static RepoFileInfo GetMain(RepoGroupReader reader, FileId fileId, List<RepoGroupDamage> found)
    {
        var read = reader.ReadMain(fileId);
        Note(found, read.Damage);

        if (read.IsFound)
            return new RepoFileInfo(fileId, null, read.Path);

        // Two main files are the only damage of a main file's slot.
        if (read.Damage is { } damage)
            throw damage.CreateException();

        throw CreateFileNotFoundException(fileId);
    }

    /// <summary>
    /// Fetches a variant of a file.
    /// </summary>
    /// <param name="reader">The reader of the groups.</param>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The variant ID, which is normalized.</param>
    /// <param name="found">The damage that the fetch has found, to which what it finds now is added once.</param>
    /// <exception cref="ArgumentException">The variant ID is not valid.</exception>
    /// <exception cref="RepoFileNotFoundException">The file or the variant does not exist.</exception>
    /// <exception cref="DanglingAliasException">The variant is an alias whose data file is missing.</exception>
    /// <exception cref="RepoCorruptedException">The variant has two entries in the group.</exception>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public static RepoFileInfo GetVariant(RepoGroupReader reader, FileId fileId, string variantId, List<RepoGroupDamage> found)
    {
        var read = reader.ReadVariant(fileId, variantId);
        Note(found, read.Damage);

        if (read.IsFound)
            return new RepoFileInfo(fileId, read.VariantId, read.Path);

        if (read.Damage is { Kind: RepoGroupDamageKind.DanglingAlias } dangling)
            throw new DanglingAliasException(fileId, dangling.VariantId!, dangling.SourceVariantId, dangling.SourceExtension!);

        if (read.Damage is { Kind: RepoGroupDamageKind.DuplicateEntry } duplicate)
            throw duplicate.CreateException();

        // Missing, retired, or a malformed alias, which is a variant that is not there.
        throw new RepoFileNotFoundException($"File ID '{fileId}' or its variant '{read.VariantId}' was not found.");
    }

    /// <summary>
    /// Fetches a file with every variant that it has, and its dangling aliases apart.
    /// </summary>
    /// <param name="reader">The reader of the groups.</param>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="found">The damage that the fetch has found, to which every damage of the group is added once.</param>
    /// <exception cref="RepoFileNotFoundException">The file does not exist.</exception>
    /// <exception cref="RepoCorruptedException">The file has two main files.</exception>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public static RepoFileGroupInfo GetGroup(RepoGroupReader reader, FileId fileId, List<RepoGroupDamage> found)
    {
        var read = reader.ReadGroup(fileId);

        foreach (var damage in read.Damage)
            Note(found, damage);

        if (!read.IsFound)
        {
            // Two main files are the only damage of a group whose main file cannot be read.
            if (read.Main.Kind is RepoVariantSlotKind.Duplicate)
                throw read.Damage[0].CreateException();

            throw CreateFileNotFoundException(fileId);
        }

        var variants = new RepoFileInfo[read.Variants.Count];

        for (int i = 0; i < variants.Length; i++)
        {
            var variant = read.Variants[i];
            variants[i] = new RepoFileInfo(fileId, variant.VariantId, variant.Path);
        }

        List<DanglingAliasInfo>? danglingAliases = null;

        foreach (var damage in read.Damage)
        {
            if (damage.Kind is RepoGroupDamageKind.DanglingAlias)
                (danglingAliases ??= []).Add(new DanglingAliasInfo(damage.VariantId!, damage.SourceVariantId, damage.SourceExtension!));
        }

        return new RepoFileGroupInfo(new RepoFileInfo(fileId, null, read.MainPath), variants, danglingAliases);
    }

    /// <summary>
    /// Opens the main file of a file, as <see cref="GetMain"/> fetches it, reading it again once if the open fails (see <see cref="Open"/>).
    /// </summary>
    /// <param name="reader">The reader of the groups.</param>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="accessPattern">How the caller is going to read the stream.</param>
    /// <param name="found">The damage that the fetch has found, to which what it finds now is added once.</param>
    /// <exception cref="RepoFileNotFoundException">The file does not exist.</exception>
    /// <exception cref="RepoCorruptedException">The file has two main files.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="accessPattern"/> is not defined.</exception>
    /// <exception cref="IOException">The group is there and could not be listed, or the file could not be opened.</exception>
    public static FileStream OpenMain(RepoGroupReader reader, FileId fileId, FileAccessPattern accessPattern, List<RepoGroupDamage> found)
    {
        return Open(GetMain(reader, fileId, found), accessPattern) ?? GetMain(reader, fileId, found).Open(accessPattern);
    }

    /// <summary>
    /// Opens a variant of a file, as <see cref="GetVariant"/> fetches it, reading it again once if the open fails (see <see cref="Open"/>).
    /// </summary>
    /// <param name="reader">The reader of the groups.</param>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The variant ID, which is normalized.</param>
    /// <param name="accessPattern">How the caller is going to read the stream.</param>
    /// <param name="found">The damage that the fetch has found, to which what it finds now is added once.</param>
    /// <exception cref="ArgumentException">The variant ID is not valid.</exception>
    /// <exception cref="RepoFileNotFoundException">The file or the variant does not exist.</exception>
    /// <exception cref="DanglingAliasException">The variant is an alias whose data file is missing.</exception>
    /// <exception cref="RepoCorruptedException">The variant has two entries in the group.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="accessPattern"/> is not defined.</exception>
    /// <exception cref="IOException">The group is there and could not be listed, or the file could not be opened.</exception>
    public static FileStream OpenVariant(
        RepoGroupReader reader, FileId fileId, string variantId, FileAccessPattern accessPattern, List<RepoGroupDamage> found)
    {
        return Open(GetVariant(reader, fileId, variantId, found), accessPattern) ?? GetVariant(reader, fileId, variantId, found).Open(accessPattern);
    }

    private static RepoFileNotFoundException CreateFileNotFoundException(FileId fileId) => new($"File ID '{fileId}' was not found.");

    // Adds a damage that a read found to what the fetch has found, unless the fetch has found it already: an open reads again after an open that failed,
    // and the second read can find what the first found.
    private static void Note(List<RepoGroupDamage> found, RepoGroupDamage? damage)
    {
        if (damage is { } value && !found.Contains(value))
            found.Add(value);
    }

    // Opens a file that a read found, or returns null if the file system failed the open. A path that a read returns is valid when it is returned and
    // not a name to keep (see RepoGroupReader): a retirement, a tidy or the removal of the group can take the file away at any moment after the read.
    // So the caller reads again once and goes by the second read: a file that is not there any more is not found, a variant that resolves to another data
    // file now is opened there, and one that resolves to the same file again is opened again, which throws what that open throws.
    private static FileStream? Open(RepoFileInfo file, FileAccessPattern accessPattern)
    {
        try
        {
            return file.Open(accessPattern);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
