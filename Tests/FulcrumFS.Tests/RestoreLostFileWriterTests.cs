using FulcrumFS.Backup;

namespace FulcrumFS;

// The lost files of a restored repository: how the indeterminate files are divided among them, and what each says.
[PrefixTestClass]
public sealed class RestoreLostFileWriterTests
{
    [TestMethod]
    [DataRow(0, new int[0])]
    [DataRow(1, new[] { 1 })]
    [DataRow(999, new[] { 999 })]
    [DataRow(1000, new[] { 1000 })]
    [DataRow(1001, new[] { 1000, 1 })]
    [DataRow(3000, new[] { 1000, 1000, 1000 })]
    public void Files_AreDividedAmongLostFiles(int count, int[] expected)
    {
        var h = new RepoOwnerTestHarness();
        h.Layout.CreateDirectories();
        var journal = h.Layout.Journal;

        Guid[] files = [.. Enumerable.Range(0, count).Select(_ => FileId.CreateSecure().Guid)];
        var placed = new List<string>();
        var writer = new RestoreLostFileWriter(journal, TimeSpan.Zero) { PlacedHook = placed.Add };

        foreach (var file in files)
            writer.Add(file);

        writer.Complete();

        var listed = placed.ConvertAll(n => RestoreWriterTestHarness.ReadLostFile(journal.LostDirectory.CombineFile(n, PathOptions.None)));
        listed.Select(l => l.Count).ShouldBe(expected);
        listed.SelectMany(l => l).SequenceEqual(files).ShouldBeTrue();

        placed.ShouldAllBe(n => n.EndsWith(".00010101T000000Z.lost", StringComparison.Ordinal));
        journal.LostDirectory.GetChildFiles().Select(f => f.Name).ShouldBe(placed, ignoreOrder: true);
        journal.Directory.GetChildFiles().ShouldBeEmpty();
    }
}
