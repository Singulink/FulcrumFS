using FulcrumFS.Backup;

namespace FulcrumFS;

// A group in memory, as names with their contents, which stands for a group of the repository or for a chain's copy of one.
internal sealed class BackupGroupModel
{
    private BackupGroupModel(IDictionary<string, string> files) => Files = new(files, StringComparer.Ordinal);

    public SortedDictionary<string, string> Files { get; }

    public string[] Names => [.. Files.Keys];

    // Files given as "name=content", or as a name alone for one that is empty.
    public static BackupGroupModel Create(params string[] files)
    {
        return new(files.Select(f => f.Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : string.Empty));
    }

    public BackupGroupModel Clone() => new(Files);

    public BackupGroupListing List(Guid file, RepoGroupPlace place = RepoGroupPlace.None)
    {
        var listing = new BackupGroupListing();

        // Backwards, since no order is promised to a listing.
        listing.Load(file, Files.Reverse().Select(f => new RepoGroupFile(f.Key, f.Value.Length)), place);
        return listing;
    }

    public RepoVariantSlot Slot(string variantId) => List(default).Entries.GetSlot(variantId);

    // The content that a reader gets for a variant, or null if it does not exist or cannot be read.
    public string? Read(string variantId) => Slot(variantId) is { Exists: true } slot ? Files[slot.DataName!] : null;

    public List<string> Variants()
    {
        var entries = List(default).Entries;
        return [.. Enumerable.Range(0, entries.Count).Where(entries.IsFirstOfItsVariant).Select(i => entries[i].VariantId!)];
    }

    public void Apply(BackupGroupOperation operation, BackupGroupModel source)
    {
        if (!operation.IsPut)
        {
            string deleted = Files[operation.Name];

            Files.Remove(operation.Name).ShouldBeTrue();
            deleted.Length.ShouldBe((int)operation.Length);
            return;
        }

        string content = operation.IsFromSource ? source.Files[operation.Name] : string.Empty;

        content.Length.ShouldBe((int)operation.Length);
        Files[operation.Name] = content;
    }
}
