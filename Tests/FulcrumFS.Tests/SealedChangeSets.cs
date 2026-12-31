using FulcrumFS.Backup;

namespace FulcrumFS;

// The change sets that the runs of a repository have sealed, as they are on disk, read with the reader that an apply reads them with. A restart of the
// repository changes nothing here.
internal sealed class SealedChangeSets(RepoLayout layout)
{
    public SealedChangeSets(RepoHousekeepingTestHarness h) : this(h.Layout)
    {
    }

    // Every change set that is there, in the order of their numbers.
    public List<SealedChangeSet> All => [.. FileNames(layout).Where(n => n.EndsWith(".changes", StringComparison.Ordinal)).Select(Read)];

    // The lines of the last one.
    public List<ChangeSetLine> Last => All[^1].Lines;

    public ChangeSetHeader LastHeader => All[^1].Header;

    // The number and the ID that backup/seq names, or null if there is no such file.
    public ChangeSetReference? InSequenceFile
    {
        get {
            var file = layout.Backup.SequenceFile;
            return file.Exists ? BackupSequenceFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull().Last : null;
        }
    }

    // The names in the directory of the change sets, in order: a directory that is not there has none.
    public static List<string> FileNames(RepoLayout layout)
    {
        var directory = layout.Backup.ChangesDirectory;
        return directory.Exists ? [.. directory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)] : [];
    }

    public static List<string> FileNames(RepoHousekeepingTestHarness h) => FileNames(h.Layout);

    // Each change set names the one before it, and the last is the one that backup/seq names.
    public void ShouldMakeOneRow()
    {
        var all = All;

        for (int i = 1; i < all.Count; i++)
            all[i].Header.Previous.ShouldBe(all[i - 1].Header.Reference);

        InSequenceFile.ShouldBe(all[^1].Header.Reference);
    }

    private SealedChangeSet Read(string name)
    {
        using var stream = File.OpenRead(layout.Backup.ChangesDirectory.CombineFile(name, PathOptions.None).PathExport);
        using var reader = ChangeSetReader.Open(stream);
        var lines = new List<ChangeSetLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        name.ShouldBe($"{reader.Header.Reference.Run:D10}.changes");
        return new SealedChangeSet(reader.Header, lines);
    }

    public sealed record SealedChangeSet(ChangeSetHeader Header, List<ChangeSetLine> Lines);
}
