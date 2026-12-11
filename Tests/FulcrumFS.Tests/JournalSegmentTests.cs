using FulcrumFS.Journal;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// A segment of the journal as a file: its name, its creation with a create that fails if the name exists, its header, and how it is shared.
[PrefixTestClass]
public sealed class JournalSegmentTests
{
    [TestMethod]
    public void GetFile_NameIsTheNumberAsTenDigitsAndTheExtension()
    {
        var h = new JournalSessionTestHarness();

        JournalSegment.GetFile(h.Directory, 1).Name.ShouldBe("0000000001.log");
        JournalSegment.GetFile(h.Directory, 42).Name.ShouldBe("0000000042.log");
        JournalSegment.GetFile(h.Directory, JournalSegment.MaxNumber).Name.ShouldBe("9999999999.log");
        JournalSegment.GetFile(h.Directory, 42).ParentDirectory.PathExport.ShouldBe(h.Directory.PathExport);

        Should.Throw<ArgumentOutOfRangeException>(() => JournalSegment.GetFile(h.Directory, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => JournalSegment.GetFile(h.Directory, JournalSegment.MaxNumber + 1));
    }

    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public void Create_WritesTheHeader_AndFlushesTheFileAndThenTheJournalDirectory()
    {
        var h = new JournalSessionTestHarness();
        var flushed = new List<string>();
        JournalSegment segment;

        DurableIO.Observer = flushed.Add;

        try
        {
            segment = JournalSegment.Create(h.Directory, 7);
        }
        finally
        {
            DurableIO.Observer = null;
        }

        using (segment)
        {
            segment.Number.ShouldBe(7);
            segment.File.Name.ShouldBe("0000000007.log");
            segment.Length.ShouldBe(JournalSegment.Header.Length);
            h.Read(7).ShouldBe("FULCRUMFS JOURNAL 1\n");

            // The file through its own handle, and then the directory, which is what makes the creation durable on Unix.
            flushed.ShouldBe([segment.File.PathExport, h.Directory.PathExport]);
        }
    }

    [TestMethod]
    public void Create_NameTaken_FailsAndLeavesWhatIsThereAsItWas()
    {
        var h = new JournalSessionTestHarness();
        var taken = JournalSegment.GetFile(h.Directory, 5);

        // Another instance created the segment first, and has appended to it.
        File.WriteAllText(taken.PathExport, "FULCRUMFS JOURNAL 1\nsomebody else's line\n");

        Should.Throw<IOException>(() => JournalSegment.Create(h.Directory, 5));

        File.ReadAllText(taken.PathExport).ShouldBe("FULCRUMFS JOURNAL 1\nsomebody else's line\n");

        // Nothing was left open on it.
        using (taken.OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    [TestMethod]
    public void Create_TwoCreatesOfTheSameNumber_OneFails()
    {
        var h = new JournalSessionTestHarness();

        using var first = JournalSegment.Create(h.Directory, 2);

        // While the first is open, and once it is closed: a number is never used twice.
        Should.Throw<IOException>(() => JournalSegment.Create(h.Directory, 2));
        first.Dispose();
        Should.Throw<IOException>(() => JournalSegment.Create(h.Directory, 2));

        h.Read(2).ShouldBe(JournalSessionTestHarness.HeaderText);

        using var next = JournalSegment.Create(h.Directory, 3);
        next.Number.ShouldBe(3);
    }

    [TestMethod]
    public void Create_JournalDirectoryIsNotThere_Fails()
    {
        var h = new JournalSessionTestHarness();
        var nowhere = h.Directory.CombineDirectory("nowhere", PathOptions.None);

        Should.Throw<IOException>(() => JournalSegment.Create(nowhere, 1));
        nowhere.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void OpenSegment_CanBeReadAndRemovedByAnotherInstance_AndNotWritten()
    {
        var h = new JournalSessionTestHarness();
        h.Append('A', 1);

        var file = h.First.File;

        // A reader of a journal file shares reads, writes and deletion, and so never makes an append or a flush fail.
        using (file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            h.Append('A', 2);
        }

        // On Windows nothing else can open the segment for writing while its writer has it. Elsewhere the sharing of a file is advisory and only
        // tells an exclusive open from the others.
        if (OperatingSystem.IsWindows())
            Should.Throw<IOException>(() => file.OpenStream(FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());

        // A later session, of this process or another, removes a segment that is still open here.
        file.TryDelete().Status.ShouldBeOneOf(FileDeleteStatus.Deleted, FileDeleteStatus.DeletePending);
    }
}
