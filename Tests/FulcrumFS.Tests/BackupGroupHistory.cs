namespace FulcrumFS;

// Changes a group in memory as the variant operations and the tidy change one on the disk, with the numbering of 8.3, and damages it as something outside the
// repository would.
internal static class BackupGroupHistory
{
    private static readonly string[] VariantIds = ["a", "b", "c"];
    private static readonly string[] Extensions = [".png", ".jpg"];

    public static void Change(BackupGroupModel group, HashSet<string> changed, Random random, bool withDamage)
    {
        string variantId = Pick(VariantIds, random);
        var slot = group.Slot(variantId);

        switch (random.Next(withDamage ? 9 : 7))
        {
            case 0 or 1:
                // An add or a replacement by a data file. The lengths are few, so that a name often comes back at the same length.
                group.Files[RepoGroupEntryName.Data(variantId, NextGeneration(slot), Pick(Extensions, random))] = $"{random.Next(100, 1200)}";
                changed.Add(variantId);
                break;

            case 2 or 3:
                AddAlias(group, variantId, NextGeneration(slot), changed, random);
                break;

            case 4 or 5:
                if (slot.Kind is not (RepoVariantSlotKind.Missing or RepoVariantSlotKind.Retired))
                {
                    group.Files[RepoGroupEntryName.DeleteMarker(variantId, slot.Generation)] = string.Empty;
                    changed.Add(variantId);
                }

                break;

            case 6:
                // Most operations tidy, and some leave that to a run.
                var tidied = Tidied(group);
                group.Files.Clear();

                foreach (var (name, content) in tidied.Files)
                    group.Files.Add(name, content);

                break;

            case 7:
                // A file that is lost.
                string lost = Pick(group.Names, random);

                if (RepoGroupEntry.Parse(lost).Kind is not RepoGroupEntryKind.Main)
                    group.Files.Remove(lost);

                break;

            default:
                // An entry beside what the slot has, or an alias that names nothing.
                string stem = RepoGroupEntryName.Data(variantId, slot.Generation, string.Empty);
                group.Files[random.Next(2) is 0 ? $"{stem}.x.alias" : $"{stem}.gif"] = string.Empty;
                break;
        }
    }

    // The group as a tidy that can remove everything leaves it.
    public static BackupGroupModel Tidied(BackupGroupModel group)
    {
        var tidied = group.Clone();
        var entries = tidied.List(default).Entries.Entries;
        var liveness = new RepoGroupLiveness(entries);

        foreach (var entry in entries.Where(e => !liveness.IsNeeded(e)))
            tidied.Files.Remove(entry.Name);

        entries = tidied.List(default).Entries.Entries;

        foreach (var entry in entries.Where(e => e.Kind is RepoGroupEntryKind.DeleteMarker && !RepoGroupLiveness.IsHidingAny(e, entries)))
            tidied.Files.Remove(entry.Name);

        return tidied;
    }

    private static void AddAlias(BackupGroupModel group, string variantId, int generation, HashSet<string> changed, Random random)
    {
        string? sourceId = random.Next(4) is 0 ? null : Pick(VariantIds, random);

        if (sourceId == variantId)
            return;

        // An alias names the data file that its source resolves to.
        string target = "$main.txt";

        if (sourceId is not null)
        {
            if (group.Slot(sourceId) is not { Exists: true } source)
                return;

            target = source.DataName!;
        }

        var entry = RepoGroupEntry.Parse(target);
        group.Files[RepoGroupEntryName.Alias(variantId, generation, entry.VariantId, entry.Generation, Path.GetExtension(target))] = string.Empty;
        changed.Add(variantId);
    }

    private static int NextGeneration(RepoVariantSlot slot) => slot.Kind is RepoVariantSlotKind.Missing ? 0 : slot.Generation + 1;

    private static T Pick<T>(T[] values, Random random) => values[random.Next(values.Length)];
}
