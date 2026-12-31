#pragma warning disable SA1649 // File name should match first type name

using System.Globalization;

namespace FulcrumFS;

// What a reader finds of a variant in a group in memory.
internal enum Seen
{
    Missing,
    Live,
    Damaged,
}

// What a reader sees in a group in memory, worked out from the names by the plan's 8.3 without RepoGroupListing, so that the rule is stated twice. Two views are
// equal if they have the same content, whichever file has it.
internal readonly record struct BackupGroupView(Seen Kind, string? Content = null, string? DataName = null)
{
    public bool Equals(BackupGroupView other) => Kind == other.Kind && Content == other.Content;

    public override int GetHashCode() => HashCode.Combine(Kind, Content);

    public static BackupGroupView See(IReadOnlyDictionary<string, string> group, string v)
    {
        string[] own = [.. group.Keys.Where(n => VariantOf(n) == v)];

        if (own.Length is 0)
            return new(Seen.Missing);

        int highest = own.Max(GenerationOf);
        string[] top = [.. own.Where(n => GenerationOf(n) == highest)];

        if (Array.Exists(top, n => n.EndsWith(".del", StringComparison.Ordinal)))
            return new(Seen.Missing);

        if (top.Length > 1)
            return new(Seen.Damaged);

        string? data = IsData(top[0]) ? top[0] : TargetOf(top[0]);
        return data is not null && group.TryGetValue(data, out string? content) ? new(Seen.Live, content, data) : new(Seen.Damaged);
    }

    // What is wrong with what a reader gets of a variant from a chain in which the copy of a group was stopped, or null. The source is to have the main files
    // of the chain, which are never replaced. A live variant can be read as an older generation of its own while its numbering begins again, and nothing else
    // can be read as anything but what it was at the start.
    public static string? FindProblemAtStop(
        IReadOnlyDictionary<string, string> source, IReadOnlyDictionary<string, string> start, IReadOnlyDictionary<string, string> stopped, string v)
    {
        var got = See(stopped, v);

        if (got.Kind is not Seen.Live || got == See(start, v) || got == See(source, v))
            return null;

        if (!HasOwnContent(start, v, got.Content!) && !HasOwnContent(source, v, got.Content!))
            return "content that was never that of the variant";

        return See(source, v).Kind is Seen.Live ? null : "a variant that is not live in the source has other content than at the start";
    }

    // The group with the main files that a chain has in place of its own.
    public static SortedDictionary<string, string> WithMainFilesOf(IReadOnlyDictionary<string, string> group, IReadOnlyDictionary<string, string> chain)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, content) in group)
            result.Add(name, IsMain(name) && chain.TryGetValue(name, out string? held) ? held : content);

        return result;
    }

    // Whether an entry of the variant, of whatever generation, gives the content in the group as it is.
    public static bool HasOwnContent(IReadOnlyDictionary<string, string> group, string v, string content)
    {
        return group.Keys.Where(n => VariantOf(n) == v)
            .Any(n => (IsData(n) ? n : TargetOf(n)) is { } data && group.TryGetValue(data, out string? found) && found == content);
    }

    public static bool HasDanglingAlias(IReadOnlyDictionary<string, string> group)
    {
        return group.Keys.Any(n => TargetOf(n) is { } target && !group.ContainsKey(target));
    }

    public static bool IsMain(string name) => name.StartsWith("$main", StringComparison.Ordinal);

    public static bool IsData(string name) => !name.EndsWith(".alias", StringComparison.Ordinal) && !name.EndsWith(".del", StringComparison.Ordinal);

    // Null for the main file and for a name that the repository does not know.
    public static string? VariantOf(string name)
    {
        return !char.IsAsciiLetterLower(name[0]) || name.EndsWith(".rebase", StringComparison.Ordinal) ? null : name.Split('.')[0].Split('@')[0];
    }

    public static int GenerationOf(string name)
    {
        string[] parts = name.Split('.')[0].Split('@');
        return parts.Length is 1 ? 0 : int.Parse(parts[1], CultureInfo.InvariantCulture);
    }

    // Of an alias, the file that it names; null for one that does not say it.
    public static string? TargetOf(string name) => name.Split('.') is [_, var stem, var extension, "alias"] ? $"{stem}.{extension}" : null;
}
