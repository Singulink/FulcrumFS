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
    /// The data file of a variant at a generation, <c>{variant}[@{g}]{ext}</c>.
    /// </summary>
    Data,

    /// <summary>
    /// The alias of a variant at a generation, <c>{variant}[@{g}].{source}[@{sg}].{sourceExt}.alias</c>, which names the exact data file it resolves
    /// to.
    /// </summary>
    Alias,

    /// <summary>
    /// A name that ends as an alias's does and does not parse as one. <see cref="RepoGroupEntry.VariantId"/> and <see cref="RepoGroupEntry.Generation"/>
    /// are read from the part before its first dot if that is <c>{variant}[@{g}]</c>, so that the slot of that variant holds it at that generation, as
    /// format version 2 reads it at generation 0.
    /// </summary>
    MalformedAlias,

    /// <summary>
    /// The delete marker of a variant at a generation, <c>{variant}[@{g}].del</c>: the generations of the variant up to <c>g</c> are retired.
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
/// What the slot of a variant, or of the main file, holds in a listing of its group (see <see cref="RepoGroupListing.GetSlot"/> and
/// <see cref="RepoGroupListing.GetMainSlot"/>). For a variant it is what the highest generation among all its entries holds, its delete marker included
/// (the plan's 8.3).
/// </summary>
internal enum RepoVariantSlotKind : byte
{
    /// <summary>
    /// Nothing of the variant is in the listing: the variant does not exist, and an add gives it generation 0.
    /// </summary>
    Missing,

    /// <summary>
    /// A delete marker has the highest generation of the variant: it is retired, whatever else of it is still in the group, and does not exist.
    /// </summary>
    Retired,

    /// <summary>
    /// A data file, or the main file.
    /// </summary>
    Data,

    /// <summary>
    /// An alias whose data file is in the same listing.
    /// </summary>
    Alias,

    /// <summary>
    /// An alias whose name does not parse. The variant does not exist to a reader. Damage (see <see cref="RepoGroupDamageKind.MalformedAlias"/>).
    /// </summary>
    MalformedAlias,

    /// <summary>
    /// An alias whose data file is not in the listing. After a steady read (<see cref="RepoGroupListing.ReadSteady"/>) it is dangling: the same alias
    /// was without its data file in the listing before. The variant does not exist to a reader. Damage (see
    /// <see cref="RepoGroupDamageKind.DanglingAlias"/>).
    /// </summary>
    DanglingAlias,

    /// <summary>
    /// Two entries of the variant's highest generation that are not its delete marker, or two main files: a data file and an alias, two aliases, or two
    /// data files with different extensions. Nothing of format version 2 or 3 writes that, since every add takes a generation of its own, so after a
    /// steady read it is damage (see <see cref="RepoGroupDamageKind.DuplicateEntry"/>), and the slot cannot be read: which of the two a reader is to get
    /// is not known. Two entries of a lower generation are leftover, which no reader reads.
    /// </summary>
    Duplicate,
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
/// <param name="AliasTarget">For an alias, the name of the data file it names: <c>{source}[@{sg}]{ext}</c>.</param>
/// <param name="Generation">The generation of the entry of a variant: of a data file, an alias, a delete marker, or a malformed alias whose name gives
/// a variant. 0 for anything else.</param>
/// <param name="AliasSourceGeneration">For an alias, the generation of the data file it names; 0 for the main file, which has none.</param>
internal readonly record struct RepoGroupEntry(
    RepoGroupEntryKind Kind,
    string Name,
    string? VariantId = null,
    string? AliasSourceVariantId = null,
    string? AliasSourceExtension = null,
    string? AliasTarget = null,
    int Generation = 0,
    int AliasSourceGeneration = 0)
{
    /// <summary>
    /// Reads an entry from its name (see <see cref="RepoGroupEntryName"/>). The main file is known by its stem, whatever its extension. Every other name
    /// is classified by its extension first, as format version 2 classifies them: an alias, a delete marker and a rebase marker are never the data file
    /// of a variant, and no variant is added with such an extension (see <see cref="IsMarkerExtension"/>). A name that does not parse as the kind its
    /// extension gives is <see cref="RepoGroupEntryKind.MalformedAlias"/> for the extension of an alias, and <see cref="RepoGroupEntryKind.Other"/>
    /// otherwise, a generation that is not spelled as the repository writes it included.
    /// </summary>
    public static RepoGroupEntry Parse(string name)
    {
        int dot = name.LastIndexOf('.');
        var stem = dot < 0 ? name.AsSpan() : name.AsSpan(0, dot);
        var extension = dot < 0 ? default : name.AsSpan(dot);

        if (stem.SequenceEqual(FileRepoPaths.MainFileName) && (extension.Length is 0 || Utilities.FileExtension.IsValidAndNormalized(extension)))
            return new(RepoGroupEntryKind.Main, name);

        string? variantId;
        int generation;

        if (extension.SequenceEqual(FileRepoPaths.AliasMarkerExtension))
        {
            if (RepoGroupEntryName.TryParseAlias(
                stem, out variantId, out generation, out string? sourceVariantId, out int sourceGeneration, out string? sourceExtension))
            {
                string target = sourceVariantId is null
                    ? FileRepoPaths.MainFileName + sourceExtension
                    : RepoGroupEntryName.Data(sourceVariantId, sourceGeneration, sourceExtension);

                return new(RepoGroupEntryKind.Alias, name, variantId, sourceVariantId, sourceExtension, target, generation, sourceGeneration);
            }

            int firstDot = stem.IndexOf('.');
            var prefix = firstDot < 0 ? stem : stem[..firstDot];

            return RepoGroupEntryName.TryParseStem(prefix, out variantId, out generation)
                ? new(RepoGroupEntryKind.MalformedAlias, name, variantId, Generation: generation)
                : new(RepoGroupEntryKind.MalformedAlias, name);
        }

        if (extension.SequenceEqual(FileRepoPaths.DeleteMarkerExtension))
        {
            return RepoGroupEntryName.TryParseStem(stem, out variantId, out generation)
                ? new(RepoGroupEntryKind.DeleteMarker, name, variantId, Generation: generation)
                : new(RepoGroupEntryKind.Other, name);
        }

        if (extension.SequenceEqual(FileRepoPaths.RebaseMarkerExtension))
        {
            return RepoGroupEntryName.IsRebase(stem)
                ? new(RepoGroupEntryKind.RebaseMarker, name)
                : new(RepoGroupEntryKind.Other, name);
        }

        if (extension.Length is not 0 && !Utilities.FileExtension.IsValidAndNormalized(extension))
            return new(RepoGroupEntryKind.Other, name);

        return RepoGroupEntryName.TryParseStem(stem, out variantId, out generation)
            ? new(RepoGroupEntryKind.Data, name, variantId, Generation: generation)
            : new(RepoGroupEntryKind.Other, name);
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
/// The slot of a variant, or of the main file, in a listing of its group (see <see cref="RepoGroupListing.GetSlot"/> and
/// <see cref="RepoGroupListing.GetMainSlot"/>).
/// </summary>
/// <param name="Kind">What the slot holds.</param>
/// <param name="Name">The name of the data file or alias in the slot; <see langword="null"/> if it holds neither. For a duplicate, the first of the
/// two entries in ordinal order. For a retired variant, the data file or alias of its highest generation if it has one.</param>
/// <param name="DataName">The name of the data file the variant resolves to: its own, or the one its alias names, for a variant that exists;
/// <see langword="null"/> otherwise.</param>
/// <param name="SourceVariantId">For an alias, the variant whose data file it names, or <see langword="null"/> for the main file.</param>
/// <param name="SourceExtension">For an alias, the extension of the data file it names.</param>
/// <param name="OtherName">For a duplicate, the second of the two entries in ordinal order; <see langword="null"/> otherwise.</param>
/// <param name="Generation">The highest generation of the variant among all its entries, its delete marker included: the generation of what the slot
/// holds. 0 for a variant that is missing and for the main file.</param>
/// <param name="SourceGeneration">For an alias, the generation of the data file it names; 0 for the main file and otherwise.</param>
internal readonly record struct RepoVariantSlot(
    RepoVariantSlotKind Kind,
    string? Name = null,
    string? DataName = null,
    string? SourceVariantId = null,
    string? SourceExtension = null,
    string? OtherName = null,
    int Generation = 0,
    int SourceGeneration = 0)
{
    /// <summary>
    /// Gets a value indicating whether the variant exists: a data file, or an alias whose data file is there.
    /// </summary>
    public bool Exists => Kind is RepoVariantSlotKind.Data or RepoVariantSlotKind.Alias;
}

/// <summary>
/// One listing of a group of a format version 3 repository, read by the rule of the plan's 8.3.
/// </summary>
/// <remarks>
/// <para>
/// <b>The names</b> are those of <see cref="RepoGroupEntryName"/>: the data file <c>{variant}[@{g}]{ext}</c>, the alias
/// <c>{variant}[@{g}].{source}[@{sg}].{sourceExt}.alias</c>, which names the exact data file it resolves to, and the delete marker
/// <c>{variant}[@{g}].del</c>, where <c>@{g}</c> is a generation and generation 0 is written without it. The source of an alias is <c>$main</c>,
/// which has no generation, or a variant ID, and an alias never names another alias.</para>
/// <para>
/// <b>The rule.</b> A group that has the whole-file delete marker does not exist (see <see cref="RepoGroups.List(RepoLayout, Guid, List{string})"/>).
/// Otherwise, of the entries of a variant, its delete markers included, the highest generation decides. If a delete marker has it, the variant does
/// not exist. Otherwise the variant is the data file or the alias of that generation. Every entry of a lower generation, and everything of a retired
/// generation, is leftover, which the tidy removes (see <see cref="RepoGroupTidy"/>) and no reader reads; so is a format version 2 rebase marker. A
/// leftover data file stays for as long as an alias that is not itself leftover names it, and is then that alias's backing file and nothing else's
/// (decision 30). The rule needs nothing to have been tidied: an add gives a variant one more than the highest generation present, markers included,
/// so the leftovers of a retired or superseded generation never stand in its way.</para>
/// <para>
/// <b>What format version 2 leaves in a group is read as it stands</b> (the plan's section 12): its names are the generation 0 forms; a delete marker
/// whose data file is still there is a retired variant; a retired source whose aliases were never promoted is the backing file of those aliases, hidden
/// by its delete marker; a rebase marker, at any point of an interrupted promotion, is not read; and an alias that holds the bytes of a copy that a
/// crash cut short is still an alias, since an alias is known by its name and not by its length. Format version 2 never leaves a data file and an alias
/// of one variant, so every promotion that it left unfinished reads as one of those states.</para>
/// <para>
/// <b>A reader lists the whole group once</b> and applies the rule to that listing, so it sees a delete marker without a second look. A listing is
/// not one moment, though: it reads the entries one after another while the group can change. So a slot that looks damaged in one listing, an alias
/// whose data file is not in it or two entries of one generation of a variant, is damage only if the next listing shows the same, as the fetch of
/// format version 2.3 reads a slot until it is steady (see <see cref="ReadSteady"/>). An add or a replacement makes a listing show an alias without
/// its data file: it moves a data file in before the aliases that name it, so a listing can read the place of the data file before its move and the
/// alias after its own. The next listing starts after both were read, and shows the data file. Neither makes two entries of one generation, since each move
/// takes a generation that nothing of the variant has, and with no promotion in format version 3 nothing renames or removes the data file of an alias
/// that is not leftover. So otherwise only damage, or another instance's change across a change of owner, makes two listings differ. A read-only
/// instance also reads a repository of format version 2 beside the 2.x library that owns it, whose promotion does rename and remove such files; the
/// steady read settles that as it settles an add. This was checked once, at the last commit that held the 2.x code (aee98db; the plan's
/// implementation log has the numbers), and cannot be checked again from this repository: about 60,000 fetches and opens beside a 2.x owner that
/// added, promoted, retired and deleted, in both of its delete modes, read no wrong content and reported no damage. The 2.x library deletes a group's
/// directory in place, though, so on Windows a fetch made while that directory is pending deletion fails with an access-denied I/O error rather than
/// finding the file not there; format version 3 moves a group out with one rename and never deletes it in place, so that does not happen beside an
/// owner of format version 3.</para>
/// <para>
/// <b>Nothing here throws for damage or raises anything:</b> a slot says what it holds, and the caller decides what to make of it and reports it (see
/// <see cref="RepoGroupDamage"/>).</para>
/// <para>
/// One instance is reused for the listings of one operation, so that its lists are not allocated again. Not thread-safe.</para>
/// </remarks>
internal sealed class RepoGroupListing
{
    private readonly List<string> _names = [];
    private readonly List<RepoGroupEntry> _entries = [];

    // The slots that a steady read cannot take a listing for steady on, in the listing before and in this one: aliases whose data file is not in the
    // listing, and duplicates.
    private HashSet<RepoVariantSlot> _previousUnsteady = [];
    private HashSet<RepoVariantSlot> _unsteady = [];

    /// <summary>
    /// Gets the <see cref="FileId.Guid"/> of the file whose group was listed last.
    /// </summary>
    public Guid FileGuid { get; private set; }

    /// <summary>
    /// Gets or sets the test hook that is called with the file's GUID after each listing, so that a test can change the group between the listings of
    /// a steady read as an operation that is under way would. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<Guid>? ListedHook { get; set; }

    /// <summary>
    /// Gets what the last listing found where the group would be. Its entries are there only if it is <see cref="RepoGroupState.Live"/>.
    /// </summary>
    public RepoGroupState State { get; private set; }

    /// <summary>
    /// Gets the number of entries in the last listing.
    /// </summary>
    public int Count => _entries.Count;

    /// <summary>
    /// Gets the entries of the last listing. The list is the same object after the next one, with the entries of that one.
    /// </summary>
    public IReadOnlyList<RepoGroupEntry> Entries => _entries;

    /// <summary>
    /// Gets an entry of the last listing.
    /// </summary>
    public RepoGroupEntry this[int index] => _entries[index];

    /// <summary>
    /// Lists the group of a file once, through <see cref="RepoGroups.List(RepoLayout, Guid, List{string})"/>, and reads its entries.
    /// </summary>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoGroupState Read(RepoLayout layout, Guid fileGuid)
    {
        FileGuid = fileGuid;
        _names.Clear();
        _entries.Clear();

        State = RepoGroups.List(layout, fileGuid, _names);

        foreach (string name in _names)
            _entries.Add(RepoGroupEntry.Parse(name));

        ListedHook?.Invoke(fileGuid);
        return State;
    }

    /// <summary>
    /// Reads the entries of a group that the caller has listed itself, so that the rule can be asked about them: a group that is copied to a backup, or a
    /// chain's copy of one (see <see cref="BackupGroupListing"/>). Nothing is looked at on the disk, and <see cref="State"/> is
    /// <see cref="RepoGroupState.Live"/> whatever the names say. The entries are in the order of the files.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="files">The files of the group.</param>
    public void Load(Guid fileGuid, IReadOnlyList<RepoGroupFile> files)
    {
        FileGuid = fileGuid;
        State = RepoGroupState.Live;
        _names.Clear();
        _entries.Clear();

        for (int i = 0; i < files.Count; i++)
            _entries.Add(RepoGroupEntry.Parse(files[i].Name));
    }

    /// <summary>
    /// Lists the group of a file until the slot of the main file and the slots of the specified variants are steady: until every one of them that
    /// holds an alias whose data file is not in the listing, or two entries, held the same in the listing before. A listing in which none of them does
    /// is the result at once.
    /// </summary>
    /// <param name="layout">The layout of the repository.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="variantIds">The normalized IDs of the variants, or <see langword="null"/> for every variant that has an entry in the group.</param>
    /// <remarks>
    /// <para>
    /// Every repeat means that the group changed between two listings, so there is no bound on them: only something that changes the group without
    /// end keeps this going. After it, <see cref="GetSlot"/> answers <see cref="RepoVariantSlotKind.DanglingAlias"/> or
    /// <see cref="RepoVariantSlotKind.Duplicate"/> for a slot of those variants only if the listing before held the same, and so does
    /// <see cref="GetMainSlot"/> for two main files.</para>
    /// <para>
    /// The slot of the main file is read the same way because a listing can show two main files for a moment: the add of a file whose ID another
    /// process has given a file already moves its main file into that file's group, and removes it again as soon as the move has succeeded (see
    /// <see cref="RepoFileAdd"/>).</para>
    /// </remarks>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoGroupState ReadSteady(RepoLayout layout, Guid fileGuid, IEnumerable<string>? variantIds)
    {
        _previousUnsteady.Clear();

        while (true)
        {
            if (Read(layout, fileGuid) is not RepoGroupState.Live || CollectUnsteady(variantIds))
                return State;

            (_previousUnsteady, _unsteady) = (_unsteady, _previousUnsteady);
        }
    }

    /// <summary>
    /// Returns what the slot of the main file holds in the last listing: <see cref="RepoVariantSlotKind.Data"/> with its name,
    /// <see cref="RepoVariantSlotKind.Missing"/>, or <see cref="RepoVariantSlotKind.Duplicate"/> with the two main files of the listing whose names
    /// come first in ordinal order. A listing of a group that is not <see cref="RepoGroupState.Live"/> holds nothing.
    /// </summary>
    public RepoVariantSlot GetMainSlot()
    {
        int found = -1;
        int other = -1;

        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Kind is RepoGroupEntryKind.Main)
                NoteEntry(i, ref found, ref other);
        }

        if (found < 0)
            return new(RepoVariantSlotKind.Missing);

        string name = _entries[found].Name;
        return other >= 0 ? new(RepoVariantSlotKind.Duplicate, name, OtherName: _entries[other].Name) : new(RepoVariantSlotKind.Data, name, name);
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
    /// Returns what the slot of a variant holds in the last listing, by the rule of the plan's 8.3: what the highest generation among all the entries of
    /// the variant holds, its delete markers included. A listing of a group that is not <see cref="RepoGroupState.Live"/> holds nothing. A delete marker
    /// of that generation makes the variant <see cref="RepoVariantSlotKind.Retired"/> whatever else of it is in the listing, two entries of that
    /// generation included. Of more entries than one of that generation, the slot names the two whose names come first in ordinal order, whatever the
    /// order in which the file system lists them.
    /// </summary>
    /// <param name="variantId">The normalized variant ID.</param>
    public RepoVariantSlot GetSlot(string variantId)
    {
        int highest = -1;
        bool isRetired = false;
        int found = -1;
        int other = -1;

        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];

            if (!string.Equals(entry.VariantId, variantId, StringComparison.Ordinal) || entry.Generation < highest)
                continue;

            // An entry of a higher generation than any before it: what was noted of the lower one is leftover.
            if (entry.Generation > highest)
            {
                highest = entry.Generation;
                isRetired = false;
                found = -1;
                other = -1;
            }

            if (entry.Kind is RepoGroupEntryKind.DeleteMarker)
                isRetired = true;
            else
                NoteEntry(i, ref found, ref other);
        }

        if (highest < 0)
            return new(RepoVariantSlotKind.Missing);

        if (isRetired)
            return new(RepoVariantSlotKind.Retired, found < 0 ? null : _entries[found].Name, Generation: highest);

        if (other >= 0)
            return new(RepoVariantSlotKind.Duplicate, _entries[found].Name, OtherName: _entries[other].Name, Generation: highest);

        var slot = _entries[found];

        return slot.Kind switch
        {
            RepoGroupEntryKind.Data => new(RepoVariantSlotKind.Data, slot.Name, slot.Name, Generation: highest),
            RepoGroupEntryKind.Alias when HasDataFile(slot.AliasTarget!) => new(
                RepoVariantSlotKind.Alias,
                slot.Name,
                slot.AliasTarget,
                slot.AliasSourceVariantId,
                slot.AliasSourceExtension,
                Generation: highest,
                SourceGeneration: slot.AliasSourceGeneration),
            RepoGroupEntryKind.Alias => new(
                RepoVariantSlotKind.DanglingAlias,
                slot.Name,
                null,
                slot.AliasSourceVariantId,
                slot.AliasSourceExtension,
                Generation: highest,
                SourceGeneration: slot.AliasSourceGeneration),
            _ => new(RepoVariantSlotKind.MalformedAlias, slot.Name, Generation: highest),
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> if the entry at the specified index is the first of the listing that belongs to its variant, so that a caller
    /// that goes through the entries reads each variant once. An entry that belongs to no variant is never the first.
    /// </summary>
    public bool IsFirstOfItsVariant(int index)
    {
        if (_entries[index].VariantId is not { } variantId)
            return false;

        for (int i = 0; i < index; i++)
        {
            if (string.Equals(_entries[i].VariantId, variantId, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    // Keeps, of the entries of one slot, the two whose names come first in ordinal order: the first of them in found and the second in other.
    private void NoteEntry(int index, ref int found, ref int other)
    {
        string name = _entries[index].Name;

        if (found < 0)
        {
            found = index;
        }
        else if (string.CompareOrdinal(name, _entries[found].Name) < 0)
        {
            other = found;
            found = index;
        }
        else if (other < 0 || string.CompareOrdinal(name, _entries[other].Name) < 0)
        {
            other = index;
        }
    }

    // Notes the slots of the last listing that it cannot be taken for steady on, and returns true if each of them was the same in the listing before.
    private bool CollectUnsteady(IEnumerable<string>? variantIds)
    {
        _unsteady.Clear();
        bool isSteady = NoteIfUnsteady(GetMainSlot());

        if (variantIds is not null)
        {
            foreach (string variantId in variantIds)
                isSteady &= NoteIfUnsteady(GetSlot(variantId));
        }
        else
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (IsFirstOfItsVariant(i))
                    isSteady &= NoteIfUnsteady(GetSlot(_entries[i].VariantId!));
            }
        }

        return isSteady;
    }

    private bool NoteIfUnsteady(RepoVariantSlot slot)
    {
        if (slot.Kind is not (RepoVariantSlotKind.DanglingAlias or RepoVariantSlotKind.Duplicate))
            return true;

        _unsteady.Add(slot);
        return _previousUnsteady.Contains(slot);
    }
}
