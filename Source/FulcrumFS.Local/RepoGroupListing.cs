namespace FulcrumFS;

/// <summary>
/// What an entry of a group is, by its name (see <see cref="RepoGroupEntry"/>).
/// </summary>
internal enum RepoGroupEntryKind : byte
{
    /// <summary>
    /// The main file, <c>$main{ext}</c>.
    /// </summary>
    Main,

    /// <summary>
    /// The data file of a variant, <c>{variant}{ext}</c>.
    /// </summary>
    Data,

    /// <summary>
    /// The alias of a variant, <c>{variant}.{source}.{sourceExt}.alias</c>, which names the data file it resolves to.
    /// </summary>
    Alias,

    /// <summary>
    /// A name that ends as an alias's does and does not parse as one. <see cref="RepoGroupEntry.VariantId"/> is the part before its first dot if
    /// that is a variant ID, so that the slot of that variant holds it, as format version 2 reads it.
    /// </summary>
    MalformedAlias,

    /// <summary>
    /// The delete marker of a variant, <c>{variant}.del</c>: the variant is retired.
    /// </summary>
    DeleteMarker,

    /// <summary>
    /// A rebase marker that a format version 2 retirement left, <c>{source}.{chosen}.rebase</c>. Nothing in format version 3 reads it; the tidy removes
    /// it (decision 30).
    /// </summary>
    RebaseMarker,

    /// <summary>
    /// Anything else. It is not read and not removed.
    /// </summary>
    Other,
}

/// <summary>
/// What the slot of a variant holds in a listing of its group (see <see cref="RepoGroupListing.GetSlot"/>).
/// </summary>
internal enum RepoVariantSlotKind : byte
{
    /// <summary>
    /// Nothing: the variant does not exist.
    /// </summary>
    Missing,

    /// <summary>
    /// The variant has a delete marker: it is retired, whatever else of it is still in the group, and does not exist.
    /// </summary>
    Retired,

    /// <summary>
    /// A data file.
    /// </summary>
    Data,

    /// <summary>
    /// An alias whose data file is in the same listing.
    /// </summary>
    Alias,

    /// <summary>
    /// An alias whose name does not parse. The variant does not exist to a reader.
    /// </summary>
    MalformedAlias,

    /// <summary>
    /// An alias whose data file is not in the listing. After a steady read (<see cref="RepoGroupListing.ReadSteady"/>) it is dangling: the same alias
    /// was without its data file in the listing before. The variant does not exist to a reader.
    /// </summary>
    DanglingAlias,
}

/// <summary>
/// An entry of a group, read from its name.
/// </summary>
/// <param name="Kind">What the entry is.</param>
/// <param name="Name">The name of the entry in the group.</param>
/// <param name="VariantId">The variant the entry belongs to; <see langword="null"/> for the main file, for a rebase marker, for an alias whose name gives
/// no variant, and for anything else.</param>
/// <param name="AliasSourceVariantId">For an alias, the variant whose data file it names, or <see langword="null"/> for the main file.</param>
/// <param name="AliasSourceExtension">For an alias, the extension of the data file it names, with its dot, or empty.</param>
/// <param name="AliasTarget">For an alias, the name of the data file it names: <c>{source}{ext}</c>.</param>
internal readonly record struct RepoGroupEntry(
    RepoGroupEntryKind Kind,
    string Name,
    string? VariantId = null,
    string? AliasSourceVariantId = null,
    string? AliasSourceExtension = null,
    string? AliasTarget = null)
{
    /// <summary>
    /// Reads an entry from its name. The main file is known by its stem, whatever its extension. Every other name is classified by its extension
    /// first, as format version 2 classifies them: an alias, a delete marker and a rebase marker are never the data file of a variant, and no variant
    /// is added with such an extension (see <see cref="IsMarkerExtension"/>).
    /// </summary>
    public static RepoGroupEntry Parse(string name)
    {
        int dot = name.LastIndexOf('.');
        var stem = dot < 0 ? name.AsSpan() : name.AsSpan(0, dot);
        var extension = dot < 0 ? default : name.AsSpan(dot);

        if (stem.SequenceEqual(FileRepoPaths.MainFileName) && (extension.Length is 0 || Utilities.FileExtension.IsValidAndNormalized(extension)))
            return new(RepoGroupEntryKind.Main, name);

        if (extension.SequenceEqual(FileRepoPaths.AliasMarkerExtension))
        {
            if (RepoFileSystem.TryParseAliasMarkerName(stem, out string? variantId, out string? sourceVariantId, out string? sourceExtension))
            {
                string target = (sourceVariantId ?? FileRepoPaths.MainFileName) + sourceExtension;
                return new(RepoGroupEntryKind.Alias, name, variantId, sourceVariantId, sourceExtension, target);
            }

            int firstDot = stem.IndexOf('.');
            var prefix = firstDot < 0 ? stem : stem[..firstDot];

            return new(RepoGroupEntryKind.MalformedAlias, name, Utilities.VariantId.IsValidAndNormalized(prefix) ? prefix.ToString() : null);
        }

        if (extension.SequenceEqual(FileRepoPaths.DeleteMarkerExtension))
        {
            return Utilities.VariantId.IsValidAndNormalized(stem)
                ? new(RepoGroupEntryKind.DeleteMarker, name, stem.ToString())
                : new(RepoGroupEntryKind.Other, name);
        }

        if (extension.SequenceEqual(FileRepoPaths.RebaseMarkerExtension))
        {
            return RepoFileSystem.TryParseRebaseMarkerName(stem, out _, out _)
                ? new(RepoGroupEntryKind.RebaseMarker, name)
                : new(RepoGroupEntryKind.Other, name);
        }

        if (extension.Length is not 0 && !Utilities.FileExtension.IsValidAndNormalized(extension))
            return new(RepoGroupEntryKind.Other, name);

        return Utilities.VariantId.IsValidAndNormalized(stem) ? new(RepoGroupEntryKind.Data, name, stem.ToString()) : new(RepoGroupEntryKind.Other, name);
    }

    /// <summary>
    /// Returns whether an extension is one that the repository gives its own entries of a group: an alias, a delete marker or a rebase marker. A data
    /// file of a variant with such an extension would be read as one of those.
    /// </summary>
    public static bool IsMarkerExtension(ReadOnlySpan<char> extension)
    {
        return extension.SequenceEqual(FileRepoPaths.AliasMarkerExtension) || extension.SequenceEqual(FileRepoPaths.DeleteMarkerExtension) ||
            extension.SequenceEqual(FileRepoPaths.RebaseMarkerExtension);
    }
}

/// <summary>
/// The slot of a variant in a listing of its group (see <see cref="RepoGroupListing.GetSlot"/>).
/// </summary>
/// <param name="Kind">What the slot holds.</param>
/// <param name="Name">The name of the data file or alias in the slot; <see langword="null"/> if it holds neither.</param>
/// <param name="DataName">The name of the data file the variant resolves to: its own, or the one its alias names, for a variant that exists;
/// <see langword="null"/> otherwise.</param>
/// <param name="SourceVariantId">For an alias, the variant whose data file it names, or <see langword="null"/> for the main file.</param>
/// <param name="SourceExtension">For an alias, the extension of the data file it names.</param>
internal readonly record struct RepoVariantSlot(
    RepoVariantSlotKind Kind,
    string? Name = null,
    string? DataName = null,
    string? SourceVariantId = null,
    string? SourceExtension = null)
{
    /// <summary>
    /// Gets a value indicating whether the variant exists: a data file, or an alias whose data file is there.
    /// </summary>
    public bool Exists => Kind is RepoVariantSlotKind.Data or RepoVariantSlotKind.Alias;
}

/// <summary>
/// One listing of a group of a format version 3 repository, read by the rule of the plan's 8.3 as it stands in phase 1, which has no generations: the
/// names that format version 2 writes, which are the generation 0 names.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule.</b> A group that has the whole-file delete marker does not exist (see <see cref="RepoGroups.List"/>). A variant that has a delete
/// marker, <c>{variant}.del</c>, does not exist. Otherwise the variant is its data file <c>{variant}{ext}</c> or its alias
/// <c>{variant}.{source}.{sourceExt}.alias</c>, which names the data file it resolves to; the source is <c>$main</c> or a variant ID, and an alias
/// never names another alias. A data file that a retired variant left stays for as long as an alias names it, and is then that alias's backing
/// file and nothing else's (decision 30). Everything else of a retired variant, its delete marker last, and a format version 2 rebase marker, is
/// leftover, which the tidy removes (see <see cref="RepoGroupTidy"/>).</para>
/// <para>
/// <b>A reader lists the whole group once</b> and applies the rule to that listing, so it sees a delete marker without a second look. An alias whose
/// data file is not in the listing is dangling only if a second listing shows the same alias with its data file still missing, as the fetch of
/// format version 2.3 reads a slot until it is steady (see <see cref="ReadSteady"/>). With no promotion in format version 3 nothing renames an alias
/// during a retirement, so only damage or another instance's change across a change of owner makes that second listing differ.</para>
/// <para>
/// Two data files or aliases of one variant are damage, and reading that slot throws, as format version 2 does.</para>
/// <para>
/// One instance is reused for the listings of one operation, so that its lists are not allocated again. Not thread-safe.</para>
/// </remarks>
internal sealed class RepoGroupListing
{
    private readonly List<string> _names = [];
    private readonly List<RepoGroupEntry> _entries = [];

    // The names of the aliases that the listing before could not resolve, of the variants that a steady read was asked for.
    private readonly HashSet<string> _previousUnresolved = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file whose group was listed last.
    /// </summary>
    public Guid FileGuid { get; private set; }

    /// <summary>
    /// Gets what the last listing found where the group would be. Its entries are there only if it is <see cref="RepoGroupState.Live"/>.
    /// </summary>
    public RepoGroupState State { get; private set; }

    /// <summary>
    /// Gets the number of entries in the last listing.
    /// </summary>
    public int Count => _entries.Count;

    /// <summary>
    /// Gets an entry of the last listing.
    /// </summary>
    public RepoGroupEntry this[int index] => _entries[index];

    /// <summary>
    /// Lists the group of a file once, through <see cref="RepoGroups.List"/>, and reads its entries.
    /// </summary>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoGroupState Read(RepoGroups groups, Guid fileGuid)
    {
        FileGuid = fileGuid;
        _names.Clear();
        _entries.Clear();

        State = groups.List(fileGuid, _names);

        foreach (string name in _names)
            _entries.Add(RepoGroupEntry.Parse(name));

        return State;
    }

    /// <summary>
    /// Lists the group of a file until the slots of the specified variants are steady: until every alias among them whose data file is not in a
    /// listing was without it, under the same name, in the listing before. A listing in which every such alias resolves is the result at once.
    /// </summary>
    /// <remarks>
    /// Every repeat means that the group changed between two listings, so there is no bound on them: only something that changes the group without
    /// end keeps this going. After it, <see cref="GetSlot"/> answers <see cref="RepoVariantSlotKind.DanglingAlias"/> for an alias of those variants
    /// whose data file is missing.
    /// </remarks>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoGroupState ReadSteady(RepoGroups groups, Guid fileGuid, IEnumerable<string> variantIds)
    {
        _previousUnresolved.Clear();
        bool hasPrevious = false;

        while (true)
        {
            if (Read(groups, fileGuid) is not RepoGroupState.Live)
                return State;

            bool isSteady = true;

            foreach (string variantId in variantIds)
            {
                var slot = GetSlot(variantId);

                if (slot.Kind is RepoVariantSlotKind.DanglingAlias && !(hasPrevious && _previousUnresolved.Contains(slot.Name!)))
                {
                    isSteady = false;
                    break;
                }
            }

            if (isSteady)
                return State;

            _previousUnresolved.Clear();
            hasPrevious = true;

            foreach (string variantId in variantIds)
            {
                if (GetSlot(variantId) is { Kind: RepoVariantSlotKind.DanglingAlias } slot)
                    _previousUnresolved.Add(slot.Name!);
            }
        }
    }

    /// <summary>
    /// Returns the name of the main file in the last listing, or <see langword="null"/> if there is none.
    /// </summary>
    public string? GetMainName()
    {
        foreach (var entry in _entries)
        {
            if (entry.Kind is RepoGroupEntryKind.Main)
                return entry.Name;
        }

        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the last listing holds a data file or the main file under the specified name: the file that an alias with
    /// that target resolves to.
    /// </summary>
    public bool HasDataFile(string name)
    {
        foreach (var entry in _entries)
        {
            if (entry.Kind is RepoGroupEntryKind.Main or RepoGroupEntryKind.Data && entry.Name.Equals(name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns what the slot of a variant holds in the last listing, by the rule of the plan's 8.3. A listing of a group that is not
    /// <see cref="RepoGroupState.Live"/> holds nothing.
    /// </summary>
    /// <param name="variantId">The normalized variant ID.</param>
    /// <exception cref="RepoCorruptedException">The variant has two data files or aliases in the listing.</exception>
    public RepoVariantSlot GetSlot(string variantId)
    {
        bool isRetired = false;
        int found = -1;

        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];

            if (!string.Equals(entry.VariantId, variantId, StringComparison.Ordinal))
                continue;

            if (entry.Kind is RepoGroupEntryKind.DeleteMarker)
            {
                isRetired = true;
            }
            else if (found < 0)
            {
                found = i;
            }
            else
            {
                // SEAM (the change-over of the public types): format version 2 raises the corruption event for a duplicate entry of a variant here. It
                // is the call's own event (see RepoEvents).
                throw new RepoCorruptedException(
                    $"Multiple data files found for '{variantId}' in file group of file ID '{FileGuid:D}': '{_entries[found].Name}', '{entry.Name}'. " +
                    $"This indicates repository corruption.");
            }
        }

        string? name = found < 0 ? null : _entries[found].Name;

        if (isRetired)
            return new(RepoVariantSlotKind.Retired, name);

        if (found < 0)
            return new(RepoVariantSlotKind.Missing);

        var slot = _entries[found];

        return slot.Kind switch
        {
            RepoGroupEntryKind.Data => new(RepoVariantSlotKind.Data, slot.Name, slot.Name),
            RepoGroupEntryKind.Alias when HasDataFile(slot.AliasTarget!) => new(
                RepoVariantSlotKind.Alias, slot.Name, slot.AliasTarget, slot.AliasSourceVariantId, slot.AliasSourceExtension),
            RepoGroupEntryKind.Alias => new(RepoVariantSlotKind.DanglingAlias, slot.Name, null, slot.AliasSourceVariantId, slot.AliasSourceExtension),
            _ => new(RepoVariantSlotKind.MalformedAlias, slot.Name),
        };
    }
}
