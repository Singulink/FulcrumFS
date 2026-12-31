namespace FulcrumFS;

/// <summary>
/// What is live in a group, what backs something live and what is leftover, by the plan's 8.3. This is the one statement of those rules: the tidy removes by
/// them (see <see cref="RepoGroupTidy"/>), and the copy of a group to a backup leaves out by them (see <see cref="BackupGroupCopyPlan"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Leftover</b> is a data file or an alias, malformed or not, of a generation below the highest of its variant, or of the highest if a delete marker
/// has it. An entry that is not leftover is live.</item>
/// <item><b>A backing file</b> is a data file that an alias names which is not itself leftover. It is needed for as long as that alias is, leftover or not
/// (decision 30).</item>
/// <item><b>A delete marker</b> is neither: it is needed while it hides something (see <see cref="IsHidingAny"/>; decision 176).</item>
/// </list>
/// <para>
/// It says nothing about damage: two entries at the highest generation of a variant are both live to it, and so is an alias whose name does not parse or
/// whose data file is missing (see <see cref="RepoGroupListing.GetSlot"/>).</para>
/// </remarks>
internal sealed class RepoGroupLiveness
{
    // The highest generation of each variant that has an entry, and whether a delete marker has it: the generation that the rule of the plan's 8.3 reads.
    private readonly Dictionary<string, (int Generation, bool IsRetired)> _highest = new(StringComparer.Ordinal);

    // The data files that the aliases name which are not leftover themselves, the main file among them.
    private readonly HashSet<string>? _backing;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoGroupLiveness"/> class from the entries of a group.
    /// </summary>
    /// <param name="entries">The entries of the group. They are not kept.</param>
    /// <param name="variantsLeftOut">Variants whose aliases keep no backing file, or <see langword="null"/> for none: a copy leaves out the aliases of a
    /// variant that is damaged, and with them what only they name.</param>
    public RepoGroupLiveness(IReadOnlyList<RepoGroupEntry> entries, IReadOnlySet<string>? variantsLeftOut = null)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry.VariantId is not { } variantId)
                continue;

            bool isMarker = entry.Kind is RepoGroupEntryKind.DeleteMarker;

            if (!_highest.TryGetValue(variantId, out var known) || entry.Generation > known.Generation)
                _highest[variantId] = (entry.Generation, isMarker);
            else if (entry.Generation == known.Generation && isMarker)
                _highest[variantId] = (known.Generation, true);
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry.Kind is RepoGroupEntryKind.Alias && !IsLeftover(entry) && variantsLeftOut?.Contains(entry.VariantId!) is not true)
                (_backing ??= new(StringComparer.Ordinal)).Add(entry.AliasTarget!);
        }
    }

    /// <summary>
    /// Returns whether a delete marker hides something among the entries of its group: a data file or an alias of its variant, malformed or not, at or below
    /// its generation and above that of the next lower marker, which hides what is below it.
    /// </summary>
    public static bool IsHidingAny(RepoGroupEntry marker, IReadOnlyList<RepoGroupEntry> entries)
    {
        int nextLower = -1;
        int highestHidden = -1;

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry.VariantId != marker.VariantId || entry.Generation > marker.Generation)
                continue;

            if (entry.Kind is not RepoGroupEntryKind.DeleteMarker)
                highestHidden = Math.Max(highestHidden, entry.Generation);
            else if (entry.Generation < marker.Generation)
                nextLower = Math.Max(nextLower, entry.Generation);
        }

        return highestHidden > nextLower;
    }

    /// <summary>
    /// Returns whether an entry of the group is leftover. An entry that belongs to no variant never is, and nor is a delete marker, which has a rule of its
    /// own.
    /// </summary>
    public bool IsLeftover(RepoGroupEntry entry)
    {
        if (entry.Kind is RepoGroupEntryKind.DeleteMarker || entry.VariantId is not { } variantId)
            return false;

        var (generation, isRetired) = _highest[variantId];
        return entry.Generation < generation || isRetired;
    }

    /// <summary>
    /// Returns whether an entry of the group is a data file, or the main file, that an alias names which is not leftover.
    /// </summary>
    public bool IsBackingFile(RepoGroupEntry entry)
    {
        return entry.Kind is RepoGroupEntryKind.Data or RepoGroupEntryKind.Main && _backing?.Contains(entry.Name) is true;
    }

    /// <summary>
    /// Returns whether an entry of the group is live or backs something live: whether it is anything but a leftover that no alias needs.
    /// </summary>
    public bool IsNeeded(RepoGroupEntry entry) => !IsLeftover(entry) || IsBackingFile(entry);
}
