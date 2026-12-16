#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS;

/// <summary>
/// What a read of one file of a group found, the main file or a variant (see <see cref="RepoGroupReader"/>).
/// </summary>
/// <param name="State">What the listing found where the group would be.</param>
/// <param name="VariantId">The normalized variant ID, or <see langword="null"/> for the main file.</param>
/// <param name="Slot">What the slot holds, by the rule of the plan's 8.3. <see cref="RepoVariantSlotKind.Missing"/> for a file that is not there: a
/// group that is not <see cref="RepoGroupState.Live"/>, or one without a main file.</param>
/// <param name="Path">The data file that a reader gets: the main file, the variant's own data file, or the one its alias names; <see langword="null"/>
/// if it gets none.</param>
/// <param name="Damage">The damage that the slot holds, which the call that read it raises as its own corruption event; <see langword="null"/> if it
/// holds none.</param>
internal readonly record struct RepoFileRead(
    RepoGroupState State, string? VariantId, RepoVariantSlot Slot, IAbsoluteFilePath? Path, RepoGroupDamage? Damage)
{
    /// <summary>
    /// Gets a value indicating whether the read found a data file for the reader.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Path))]
    public bool IsFound => Path is not null;
}

/// <summary>
/// A variant of a file that exists, as a read of the whole group found it (see <see cref="RepoGroupReader.ReadGroup"/>).
/// </summary>
/// <param name="VariantId">The normalized variant ID.</param>
/// <param name="Slot">What its slot holds: <see cref="RepoVariantSlotKind.Data"/> or <see cref="RepoVariantSlotKind.Alias"/>.</param>
/// <param name="Path">The data file it resolves to.</param>
internal readonly record struct RepoGroupVariant(string VariantId, RepoVariantSlot Slot, IAbsoluteFilePath Path);

/// <summary>
/// What a read of the whole group of a file found (see <see cref="RepoGroupReader.ReadGroup"/>).
/// </summary>
/// <param name="State">What the listing found where the group would be.</param>
/// <param name="Main">What the slot of the main file holds: <see cref="RepoVariantSlotKind.Data"/>, <see cref="RepoVariantSlotKind.Missing"/> for a
/// file that is not there, or <see cref="RepoVariantSlotKind.Duplicate"/>, which cannot be read.</param>
/// <param name="MainPath">The main file, or <see langword="null"/> unless <paramref name="Main"/> is <see cref="RepoVariantSlotKind.Data"/>.</param>
/// <param name="Variants">Every variant that exists, in ordinal order of their IDs; none unless the main file is read.</param>
/// <param name="Damage">What the group holds that is damage, in the order of the listing; for a main file that cannot be read, that alone.</param>
internal sealed record RepoGroupRead(
    RepoGroupState State,
    RepoVariantSlot Main,
    IAbsoluteFilePath? MainPath,
    IReadOnlyList<RepoGroupVariant> Variants,
    IReadOnlyList<RepoGroupDamage> Damage)
{
    /// <summary>
    /// Gets a value indicating whether the read found the file: a group with its main file, which a reader can read.
    /// </summary>
    [MemberNotNullWhen(true, nameof(MainPath))]
    public bool IsFound => MainPath is not null;
}

/// <summary>
/// The reader of the groups of a format version 3 repository: what a reader gets of the main file, of a variant or of the whole group of a file, by the
/// rule of the plan's 8.3 as <see cref="RepoGroupListing"/> applies it. It needs only the layout: no owner, no lock of any kind and no journal, so that
/// an instance that never takes the repository lock reads as the owner does.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it reads.</b> A file is there if its group is in the files directory with its main file and without the whole-file delete marker
/// (<see cref="RepoGroups"/>): a file that is not there has no variants. The journal is not read: a file whose deletion is committed and not yet
/// carried out is there until a run moves its group out (the plan's 7.3), and a group that a run could not move, which has the marker, is not. The
/// states that format version 2 leaves in a group are read as they stand (see <see cref="RepoGroupListing"/>).</para>
/// <para>
/// <b>It raises nothing and throws for no damage.</b> What it finds wrong comes back as data, <see cref="RepoGroupDamage"/>, which the call that read
/// raises as its own corruption event once its own work is done, and which says what the call answers, as the fetch of format version 2 does: a
/// dangling alias is a variant that is not found (<see cref="DanglingAliasException"/>), a malformed alias one that is not there, and two entries a
/// slot that cannot be read (<see cref="RepoGroupDamage.CreateException"/>). The only exception is an <see cref="IOException"/> for a group that is
/// there and could not be listed.</para>
/// <para>
/// <b>What it races, and what each race can make it see.</b> It takes no lock, so each of these can change the group while it lists it. Every
/// change of a group takes the file's lock, so no two of them overlap, and each is one of these. The answer is one that held at some moment during
/// the call, but in the one window said with the retirement and the replacement.</para>
/// <list type="bullet">
/// <item><b>An add of a variant that moves its files in.</b> Each file takes one more than the highest generation of its variant in the group, so
/// a listing reads the place of the new entry before its move, and the variant as it was, or after it, and the variant as added: nothing of the
/// variant is renamed or removed to make the add. An add moves a data file in before the aliases that name it, though, so a listing can read an
/// alias after its move and the place of its data file before that file's move: an alias without its data file. The steady read lists the group
/// again (<see cref="RepoGroupListing.ReadSteady"/>), which by then shows the data file. So a variant is read as missing or retired, as damaged as it
/// was, or as added, each of which it was at some moment, and damage is reported only when two listings in a row hold it, which no add makes.</item>
/// <item><b>A replacement</b> moves its files in as an add does, each at one more than the highest generation of its variant, so a listing reads the
/// variant as it was, or as replaced, and a variant of the tree whose move came first as replaced beside one whose move has not come yet, each whole.
/// An alias of the tree that a listing reads after its move, and whose new data file it read the place of before that file's move, is listed again
/// as above. The entries that the replacement superseded stay below the new ones until the tidy that follows removes them (below).</item>
/// <item><b>A retirement, and the tidy that follows it.</b> The delete marker is written at the highest generation of the variant before anything
/// of the variant is removed, and the tidy removes a marker only once nothing that it hides is left (see
/// <see cref="RepoGroupTidy"/>). A listing that sees the marker reads the variant as retired, from the moment the marker is there. One that does not
/// see it read the marker's place before the marker was written, when the variant was there with everything a listing found of it, or after the
/// tidy, when nothing that the marker hid is left to find. The one case that is not so: a listing that reads an entry of the variant before the
/// tidy removes it, and the marker's place after the tidy has removed it, spans the removals of the tidy and the listing it makes between them, which a
/// group of the usual size, listed in one call of the file system, does not allow. It can read as there a variant that was retired before the listing
/// started. If that entry is its data file, the file is gone when it is opened, and the caller reads again (below); if it is an alias, the data file it
/// names is there to open, unless the same tidy removed that too. The plan's 8.3 accepts this window (decision 143), and format version 2.3 has the same.</item>
/// <item><b>The tidy that follows an add or a replacement, and a tidy that a run makes,</b> remove leftovers by the same rule and in the same order,
/// and rebase markers, which are not read: as above. The entries of a superseded generation are below the highest of their variant, which the add
/// or the replacement put there before the tidy and which the tidy never removes, so a listing that reads the new entry reads the variant as added
/// or replaced. One that read the place of the new entry before the move reads the variant as it was before: an add makes only a variant that does
/// not exist, and a replacement leaves the entry that it supersedes in place until its tidy. The one window above is the only exception, in two
/// forms. After an add: a listing that reads the place of the new entry before the move, an entry of a retired generation before the tidy removes
/// it, and the place of the marker that hides it after the tidy removed that. After a replacement: a listing that reads the place of the new entry
/// before the move and the place of the superseded entry after the tidy removed it misses both, and reads the variant as not there, or as an older
/// generation that an alias keeps if one is left below them; the plan's 8.3 accepts this too (decision 143).</item>
/// <item><b>A run that removes the group</b> moves it out of the files directory by one rename, under the file's lock, so the group does not change
/// while it moves: a listing reads it as it was, or finds no group. A group that cannot be moved gets the whole-file delete marker. A listing that
/// sees the marker reads the file as not there; one that does not see it read the group before the marker was written, and a deletion that is
/// concurrent with a read may be served either way (see <see cref="RepoGroups.List(Guid, List{string})"/>).</item>
/// <item><b>An add of a file</b> creates the group and moves the main file in before anything else: a group without its main file is a file that
/// is not there yet. An add whose ID another process has given a file already moves its main file into that file's group and takes it back at once:
/// a listing between the two reads two main files, and the steady read lists the group again, which by then shows the one.</item>
/// </list>
/// <para>
/// <b>A file that was read and is gone when it is opened.</b> A path that a read returns is valid when it is returned and not a name to keep (the
/// plan's 8.1): a retirement, a replacement, a tidy or the removal of the group can take the file away at any moment after the read, and only a
/// handle that is already open goes on reading. The caller that fails to open the file reads it again once and goes by the second read: a file that
/// is not there any more is not found, a variant that resolves to another data file is opened there, and one that resolves to the same path again is
/// opened again, which fails with what that open throws. <see cref="RepoFileFetch"/> does that for the opens of a file and of a variant, and the file
/// service of the plan's 8.2 is to do the same.</para>
/// <para>
/// Thread-safe: each read lists into a listing of its own.</para>
/// </remarks>
internal sealed class RepoGroupReader
{
    private readonly RepoLayout _layout;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoGroupReader"/> class over the layout of a repository. Nothing is read.
    /// </summary>
    public RepoGroupReader(RepoLayout layout) => _layout = layout;

    /// <summary>
    /// Gets or sets the test hook that is called with the file's GUID after each listing that a read makes (see
    /// <see cref="RepoGroupListing.ListedHook"/>). <see langword="null"/> in all production use.
    /// </summary>
    internal Action<Guid>? ListedHook { get; set; }

    /// <summary>
    /// Reads the main file of a file, with one listing of its group, or more until its slot is steady (see <see cref="RepoGroupListing.ReadSteady"/>).
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoFileRead ReadMain(FileId fileId)
    {
        var listing = new RepoGroupListing { ListedHook = ListedHook };
        var state = listing.ReadSteady(_layout, fileId.Guid, []);
        var main = listing.GetMainSlot();

        return main.Kind switch
        {
            RepoVariantSlotKind.Data => new(state, null, main, GetPath(fileId, main.DataName!), null),
            RepoVariantSlotKind.Duplicate => new(state, null, main, null, RepoGroupDamage.FromSlot(fileId, null, main)),
            _ => new(state, null, default, null, null),
        };
    }

    /// <summary>
    /// Reads a variant of a file, with one listing of its group, or more until its slot is steady (see <see cref="RepoGroupListing.ReadSteady"/>).
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="variantId">The variant ID, which is normalized.</param>
    /// <exception cref="ArgumentException">The variant ID is not valid.</exception>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoFileRead ReadVariant(FileId fileId, string variantId)
    {
        variantId = Utilities.VariantId.Normalize(variantId);

        var listing = new RepoGroupListing { ListedHook = ListedHook };
        var state = listing.ReadSteady(_layout, fileId.Guid, [variantId]);

        if (listing.GetMainSlot().Kind is RepoVariantSlotKind.Missing)
            return new(state, variantId, default, null, null);

        var slot = listing.GetSlot(variantId);
        var path = slot.Exists ? GetPath(fileId, slot.DataName!) : null;

        return new(state, variantId, slot, path, RepoGroupDamage.FromSlot(fileId, variantId, slot));
    }

    /// <summary>
    /// Reads the whole group of a file: its main file, every variant that exists and the damage it holds, with one listing, or more until every slot
    /// in it is steady (see <see cref="RepoGroupListing.ReadSteady"/>).
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <remarks>
    /// The damage is every slot that holds some, and every malformed alias whose name gives no variant. The leftovers of a retired variant are not
    /// damage, whatever they are, and nor is an entry of no kind that the rule knows, which is not read. A file that is not there holds none.
    /// </remarks>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public RepoGroupRead ReadGroup(FileId fileId)
    {
        var listing = new RepoGroupListing { ListedHook = ListedHook };
        var state = listing.ReadSteady(_layout, fileId.Guid, null);
        var main = listing.GetMainSlot();

        if (main.Kind is RepoVariantSlotKind.Missing)
            return new(state, default, null, [], []);

        if (main.Kind is RepoVariantSlotKind.Duplicate)
            return new(state, main, null, [], [RepoGroupDamage.FromSlot(fileId, null, main)!.Value]);

        var group = _layout.GetGroupDirectory(fileId.Guid);
        var variants = new List<RepoGroupVariant>();
        List<RepoGroupDamage>? damage = null;

        for (int i = 0; i < listing.Count; i++)
        {
            var entry = listing[i];

            if (entry is { Kind: RepoGroupEntryKind.MalformedAlias, VariantId: null })
            {
                (damage ??= []).Add(new(RepoGroupDamageKind.MalformedAlias, fileId, null, entry.Name));
            }
            else if (listing.IsFirstOfItsVariant(i))
            {
                string variantId = entry.VariantId!;
                var slot = listing.GetSlot(variantId);

                if (slot.Exists)
                    variants.Add(new(variantId, slot, group.CombineFile(slot.DataName!, PathOptions.None)));
                else if (RepoGroupDamage.FromSlot(fileId, variantId, slot) is { } found)
                    (damage ??= []).Add(found);
            }
        }

        variants.Sort(static (x, y) => string.CompareOrdinal(x.VariantId, y.VariantId));

        return new(state, main, group.CombineFile(main.DataName!, PathOptions.None), variants, damage ?? (IReadOnlyList<RepoGroupDamage>)[]);
    }

    private IAbsoluteFilePath GetPath(FileId fileId, string name) => _layout.GetGroupDirectory(fileId.Guid).CombineFile(name, PathOptions.None);
}
