using System.Globalization;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The directories of the journal: the journal itself, the lost files, and the waiting files in a folder for each day.
[PrefixTestClass]
public sealed class JournalDirectoryTests
{
    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly DateTime _time = new(2026, 11, 11, 2, 0, 4, DateTimeKind.Utc);

    private static int _counter;

    [TestMethod]
    public void Create_MakesTheJournalWithTheDirectoriesOfTheLostFilesAndTheWaitingFiles_AndNothingElse()
    {
        var journal = CreateJournal(create: false);

        journal.Directory.Exists.ShouldBeFalse();

        journal.Create();
        journal.Create();

        journal.Directory.PathDisplay.ShouldEndWith("journal" + Path.DirectorySeparatorChar);
        journal.LostDirectory.ParentDirectory!.PathDisplay.ShouldBe(journal.Directory.PathDisplay);
        journal.WaitingDirectory.ParentDirectory!.PathDisplay.ShouldBe(journal.Directory.PathDisplay);
        journal.Directory.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(["lost", "waiting"]);
    }

    [TestMethod]
    public void GetWaitingDayFolder_IsTheFolderOfTheDate_WhateverTheTimeOfDay()
    {
        var journal = CreateJournal();

        journal.GetWaitingDayFolder(_time).PathDisplay.ShouldBe(journal.WaitingDirectory.CombineDirectory("20261111").PathDisplay);
        journal.GetWaitingDayFolder(_time.Date.AddDays(1).AddTicks(-1)).PathDisplay.ShouldBe(journal.GetWaitingDayFolder(_time).PathDisplay);
        journal.GetWaitingDayFolder(_time.Date.AddDays(1)).Name.ShouldBe("20261112");
    }

    [TestMethod]
    public void ListWaitingDays_ReturnsTheDatesOfTheDayFoldersAndNothingElse()
    {
        var journal = CreateJournal();
        var days = new List<DateTime>();

        journal.ListWaitingDays(days);
        days.ShouldBeEmpty();

        journal.CreateWaitingDayFolder(_time);
        journal.CreateWaitingDayFolder(_time.AddDays(-400));
        journal.CreateWaitingDayFolder(_time.AddDays(1));

        // Names that are not exactly a date as the repository writes it, and a file whose name is one.
        foreach (string name in new[] { "2026111", "202611111", "20261311", "20260230", "2026-11-11", "today", "20261111.bak" })
            journal.WaitingDirectory.CombineDirectory(name, PathOptions.None).Create();

        WriteEmpty(journal.WaitingDirectory.CombineFile("20261109", PathOptions.None));

        // A day folder in the journal directory, or in the directory of the lost files, is not one.
        journal.Directory.CombineDirectory("20261110", PathOptions.None).Create();
        journal.LostDirectory.CombineDirectory("20261110", PathOptions.None).Create();

        journal.ListWaitingDays(days);

        days.Order().ShouldBe([_time.Date.AddDays(-400), _time.Date, _time.Date.AddDays(1)]);
        days.ShouldAllBe(d => d.Kind == DateTimeKind.Utc);

        // The list is added to, so that a caller can use one list again.
        journal.ListWaitingDays(days);
        days.Count.ShouldBe(6);
    }

    [TestMethod]
    public void ListWaitingDays_WhenTheDirectoryCannotBeListed_Throws_AndDoesNotSayThatThereAreNone()
    {
        var journal = CreateJournal();

        journal.WaitingDirectory.Delete(recursive: true);

        Should.Throw<IOException>(() => journal.ListWaitingDays([]));
    }

    [TestMethod]
    public void ListWaitingFiles_ReturnsTheWaitingFilesOfOneDay_AndCountsWhatElseTheFolderHolds()
    {
        var journal = CreateJournal();
        var names = new List<JournalWaitingFileName>();

        // A folder that is not there has neither.
        journal.ListWaitingFiles(_time, names).ShouldBe(0);
        names.ShouldBeEmpty();

        var folder = journal.CreateWaitingDayFolder(_time);
        var ofRun = JournalWaitingFileName.ForRun(_time, 12);
        var ofTransaction = JournalWaitingFileName.ForTransaction(_time.AddHours(3), NewId());
        var ofAnotherDay = JournalWaitingFileName.ForRun(_time.AddDays(1), 13);

        WriteEmpty(folder.CombineFile(ofRun.ToString(), PathOptions.None));
        WriteEmpty(folder.CombineFile(ofTransaction.ToString(), PathOptions.None));

        // What the repository did not write there: a name of another day, a name that is none, a temporary file, and a directory.
        WriteEmpty(folder.CombineFile(ofAnotherDay.ToString(), PathOptions.None));
        WriteEmpty(folder.CombineFile("notes.txt", PathOptions.None));
        WriteEmpty(folder.CombineFile(ofRun + ".tmp", PathOptions.None));
        folder.CombineDirectory("more", PathOptions.None).Create();

        journal.CreateWaitingDayFolder(_time.AddDays(1));
        WriteEmpty(journal.GetWaitingDayFolder(_time.AddDays(1)).CombineFile(ofAnotherDay.ToString(), PathOptions.None));

        // Any time of the day names the folder.
        journal.ListWaitingFiles(_time.Date.AddHours(23), names).ShouldBe(4);
        names.ShouldBe([ofRun, ofTransaction], ignoreOrder: true);

        names.Clear();
        journal.ListWaitingFiles(_time.AddDays(1), names).ShouldBe(0);
        names.ShouldBe([ofAnotherDay]);
    }

    [TestMethod]
    public void ListWaitingFiles_WhenTheJournalCannotBeReached_Throws_AndDoesNotSayThatTheFolderIsEmpty()
    {
        var journal = CreateJournal();

        journal.CreateWaitingDayFolder(_time);
        journal.Directory.Delete(recursive: true);

        Should.Throw<DirectoryNotFoundException>(() => journal.ListWaitingFiles(_time, []));
    }

    [TestMethod]
    public void ListLostFiles_ReturnsTheLostFilesUnderEitherExtensionAndNothingElse_AndOnlyThoseOfTheTransactionsAskedFor()
    {
        var journal = CreateJournal();
        var names = new List<JournalLostFileName>();

        journal.ListLostFiles(names);
        names.ShouldBeEmpty();

        var lost = new JournalLostFileName(NewId(), _time);
        var reported = new JournalLostFileName(NewId(), _time.AddSeconds(5), isReported: true);
        var other = new JournalLostFileName(NewId(), _time.AddDays(-3));

        foreach (var name in new[] { lost, reported, other })
            WriteEmpty(journal.LostDirectory.CombineFile(name.ToString(), PathOptions.None));

        // Names that are not exactly ones the repository writes, a directory whose name is one, and a lost file in the journal directory.
        WriteEmpty(journal.LostDirectory.CombineFile(lost + ".tmp", PathOptions.None));
        WriteEmpty(journal.LostDirectory.CombineFile("x" + lost, PathOptions.None));
        WriteEmpty(journal.LostDirectory.CombineFile("notes.txt", PathOptions.None));
        journal.LostDirectory.CombineDirectory(new JournalLostFileName(NewId(), _time).ToString(), PathOptions.None).Create();
        WriteEmpty(journal.Directory.CombineFile(new JournalLostFileName(NewId(), _time).ToString(), PathOptions.None));

        journal.ListLostFiles(names);
        names.ShouldBe([lost, reported, other], ignoreOrder: true);

        names.Clear();
        journal.ListLostFiles(names, [reported.Transaction, other.Transaction, NewId()]);
        names.ShouldBe([reported, other], ignoreOrder: true);

        names.Clear();
        journal.ListLostFiles(names, []);
        names.ShouldBeEmpty();
    }

    [TestMethod]
    public void ListLostFiles_WhenTheDirectoryCannotBeListed_Throws_AndDoesNotSayThatThereAreNone()
    {
        var journal = CreateJournal();

        journal.LostDirectory.Delete(recursive: true);

        Should.Throw<IOException>(() => journal.ListLostFiles([]));
    }

    [TestMethod]
    public void CreateWaitingDayFolder_CreatesTheFolderOnce_AndNotAJournalThatIsGone()
    {
        var journal = CreateJournal();

        journal.CreateWaitingDayFolder(_time).PathDisplay.ShouldBe(journal.GetWaitingDayFolder(_time).PathDisplay);
        journal.CreateWaitingDayFolder(_time);

        journal.GetWaitingDayFolder(_time).Exists.ShouldBeTrue();

        // Creating a folder creates every directory above it. A journal that is gone must not come back empty that way, because every waiting
        // file and every segment would then look as if it had never been there.
        journal.Directory.Delete(recursive: true);

        Should.Throw<DirectoryNotFoundException>(() => journal.CreateWaitingDayFolder(_time));
        journal.Directory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void TryRemoveWaitingDayFolder_RemovesOnlyAnEmptyFolder()
    {
        var journal = CreateJournal();
        var name = JournalWaitingFileName.ForRun(_time, 1);

        // A folder that is not there counts as removed.
        journal.TryRemoveWaitingDayFolder(_time).ShouldBeTrue();

        var file = journal.CreateWaitingDayFolder(_time).CombineFile(name.ToString(), PathOptions.None);
        WriteEmpty(file);

        journal.TryRemoveWaitingDayFolder(_time).ShouldBeFalse();
        file.Exists.ShouldBeTrue();

        file.Delete();

        journal.TryRemoveWaitingDayFolder(_time).ShouldBeTrue();
        journal.GetWaitingDayFolder(_time).Exists.ShouldBeFalse();
        journal.WaitingDirectory.Exists.ShouldBeTrue();
    }

    private static JournalDirectory CreateJournal(bool create = true)
    {
        string name = "JournalDirectory_" + Guid.NewGuid().ToString("N")[..8] + "_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);
        var journal = new JournalDirectory(_appDir.CombineDirectory(name, PathOptions.None));

        if (create)
            journal.Create();

        return journal;
    }

    private static JournalTransactionId NewId() => JournalTransactionId.Create();

    private static void WriteEmpty(IAbsoluteFilePath file) => File.WriteAllBytes(file.PathExport, []);
}
