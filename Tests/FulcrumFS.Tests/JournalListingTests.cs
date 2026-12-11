using FulcrumFS.Journal;

namespace FulcrumFS;

// The numbering of the journal: which carry counts, what is input and what is left over, the numbers the next segment and the next carry
// take, the names that are and are not the journal's, and the three deletions.
[PrefixTestClass]
public sealed class JournalListingTests
{
    private static readonly byte[] _empty = JournalReaderTestHarness.Content();

    [TestMethod]
    public void FileName_IsTheNumberAsTenDigitsAndTheExtension_AndParsesBack()
    {
        var h = new JournalReaderTestHarness();

        JournalFileName.Segment(42).ToString().ShouldBe("0000000042.log");
        JournalFileName.Carry(41).ToString().ShouldBe("0000000041.carry");
        JournalFileName.Carry(JournalSegment.MaxNumber).ToString().ShouldBe("9999999999.carry");

        JournalFileName.TryParse("0000000042.log", out var segment).ShouldBeTrue();
        segment.ShouldBe(JournalFileName.Segment(42));
        segment.Kind.ShouldBe(JournalFileKind.Segment);
        segment.Number.ShouldBe(42);

        JournalFileName.TryParse("0000000041.carry", out var carry).ShouldBeTrue();
        carry.ShouldBe(JournalFileName.Carry(41));
        carry.Kind.ShouldBe(JournalFileKind.Carry);
        carry.ShouldNotBe(JournalFileName.Segment(41));

        // The name of a segment is the one its writer gives it.
        JournalFileName.Segment(7).GetFile(h.Directory).PathExport.ShouldBe(JournalSegment.GetFile(h.Directory, 7).PathExport);
        JournalFileName.Carry(7).GetFile(h.Directory).Name.ShouldBe("0000000007.carry");

        Should.Throw<ArgumentOutOfRangeException>(() => JournalFileName.Segment(0));
        Should.Throw<ArgumentOutOfRangeException>(() => JournalFileName.Carry(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => JournalFileName.Carry(JournalSegment.MaxNumber + 1));
        Should.Throw<InvalidOperationException>(() => default(JournalFileName).ToString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("42.log")]
    [DataRow("000000042.log")]
    [DataRow("00000000042.log")]
    [DataRow("0000000000.log")]
    [DataRow("0000000000.carry")]
    [DataRow("0000000042.LOG")]
    [DataRow("0000000042.Carry")]
    [DataRow("0000000042.log ")]
    [DataRow(" 000000042.log")]
    [DataRow("+000000042.log")]
    [DataRow("-000000042.log")]
    [DataRow("000000004a.log")]
    [DataRow("0000000042.log.bak")]
    [DataRow("0000000042.carry2")]
    [DataRow("0000000042.tmp")]
    [DataRow("0000000042")]
    [DataRow("0000000042.")]
    [DataRow(".log")]
    public void FileName_ThatTheRepositoryDidNotWrite_IsNotParsed(string name)
    {
        JournalFileName.TryParse(name, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void FileName_WithDigitsOfAnotherScript_IsNotParsed()
    {
        // Ten Arabic-Indic digits that spell 42: digits, and not what the repository writes.
        string digits = new string((char)0x0660, 8) + (char)0x0664 + (char)0x0662;

        digits.All(char.IsDigit).ShouldBeTrue();
        JournalFileName.TryParse(digits + ".log", out _).ShouldBeFalse();
        JournalFileName.TryParse(digits + ".carry", out _).ShouldBeFalse();
    }

    [TestMethod]
    public void TemporaryFileName_IsSixteenRandomHexDigits_AndIsRecognisedStrictly()
    {
        var h = new JournalReaderTestHarness();
        var names = new HashSet<string>();

        for (int i = 0; i < 100; i++)
        {
            var file = JournalTemporaryFile.GetNewFile(h.Directory);

            file.ParentDirectory.PathExport.ShouldBe(h.Directory.PathExport);
            file.Name.Length.ShouldBe(JournalTemporaryFile.NameLength);
            file.Name.ShouldMatch("^[0-9a-f]{16}\\.tmp$");
            JournalTemporaryFile.IsName(file.Name).ShouldBeTrue();
            names.Add(file.Name).ShouldBeTrue();
        }

        // Nothing is created by asking for a name.
        h.FileNames().ShouldBeEmpty();

        JournalTemporaryFile.IsName("4f9c2a7d31b8e605.tmp").ShouldBeTrue();

        string[] others =
        [
            "4f9c2a7d31b8e605.TMP", "4F9C2A7D31B8E605.tmp", "4f9c2a7d31b8e60.tmp", "4f9c2a7d31b8e6050.tmp", "4f9c2a7d31b8e60g.tmp",
            "4f9c2a7d31b8e605.tmp2", "4f9c2a7d31b8e605", "0000000000000000.tmp", "carry.tmp", "0000000042.tmp", string.Empty,

            // The name of a temporary record of the journal as it was before the journal.
            "20261111T020000123Z-4f9c2a7d31b8e605.tmp",
        ];

        foreach (string other in others)
            JournalTemporaryFile.IsName(other).ShouldBeFalse(other);
    }

    [TestMethod]
    public void EmptyJournal_HasNoCarryAndNoInput_AndTheFirstSegmentTakesTheNumberOne()
    {
        var h = new JournalReaderTestHarness();

        // What a repository that was just created has in its journal directory.
        h.Directory.CombineDirectory("lost", PathOptions.None).Create();
        h.Directory.CombineDirectory("waiting", PathOptions.None).Create();

        var listing = h.List();

        listing.IsEmpty.ShouldBeTrue();
        listing.HasCarry.ShouldBeFalse();
        listing.CarryNumber.ShouldBe(0);
        listing.HighestNumber.ShouldBe(0);
        listing.IsCarryOnly.ShouldBeFalse();
        listing.Input.ShouldBeEmpty();
        listing.Leftovers.ShouldBeEmpty();
        listing.TemporaryFiles.ShouldBeEmpty();
        listing.NextSegmentNumber.ShouldBe(1);
        listing.Directory.PathExport.ShouldBe(h.Directory.PathExport);

        // There is nothing to read and no number for a carry to take, so no carry is written from it, and trying creates nothing.
        Should.Throw<InvalidOperationException>(() => listing.NextCarryNumber);

        using (var reader = JournalReaderTestHarness.ReadToEnd(listing))
            Should.Throw<InvalidOperationException>(() => JournalCarryWriter.Create(reader));

        h.FileNames().ShouldBeEmpty();
        listing.DeleteLeftovers().ShouldBe(0);
        listing.DeleteTemporaryFiles().ShouldBe(0);

        var reading = JournalReaderTestHarness.Read(listing);
        reading.IsDamaged.ShouldBeFalse();
        reading.Lines.ShouldBeEmpty();
        reading.Transactions.ShouldBeEmpty();

        using var first = JournalSegment.Create(h.Directory, listing.NextSegmentNumber);
        first.File.Name.ShouldBe("0000000001.log");
    }

    [TestMethod]
    public void SegmentsAndNoCarry_AreAllInput_AndTheCarryTakesTheHighestNumber()
    {
        var h = new JournalReaderTestHarness();
        h.WriteSegment(3, _empty);
        h.WriteSegment(1, _empty);
        h.WriteSegment(2, _empty);

        var listing = h.List();

        listing.IsEmpty.ShouldBeFalse();
        listing.HasCarry.ShouldBeFalse();
        listing.IsCarryOnly.ShouldBeFalse();
        listing.Input.ShouldBe([JournalFileName.Segment(1), JournalFileName.Segment(2), JournalFileName.Segment(3)]);
        listing.Leftovers.ShouldBeEmpty();
        listing.HighestNumber.ShouldBe(3);
        listing.NextCarryNumber.ShouldBe(3);
        listing.NextSegmentNumber.ShouldBe(4);
    }

    [TestMethod]
    public void CarryThatCounts_IsTheHighest_AndWhatIsNumberedAtOrBelowItIsLeftOver()
    {
        var h = new JournalReaderTestHarness();

        foreach (long segment in (long[])[2, 5, 6, 8])
            h.WriteSegment(segment, _empty);

        h.WriteCarry(3, _empty);
        h.WriteCarry(5, _empty);

        var listing = h.List();

        listing.HasCarry.ShouldBeTrue();
        listing.CarryNumber.ShouldBe(5);

        // The carry first, and then the segments above it by number. Segment 8 is numbered above the one that was active, whichever that was: a
        // cut that stopped before its switch leaves such a segment, and it is input like any other.
        listing.Input.ShouldBe([JournalFileName.Carry(5), JournalFileName.Segment(6), JournalFileName.Segment(8)]);

        // The segment of the same number as the carry is at the carry, and so is left over: the carry was written from it.
        listing.Leftovers.ShouldBe([JournalFileName.Segment(2), JournalFileName.Carry(3), JournalFileName.Segment(5)]);

        listing.IsCarryOnly.ShouldBeFalse();
        listing.HighestNumber.ShouldBe(8);
        listing.NextCarryNumber.ShouldBe(8);
        listing.NextSegmentNumber.ShouldBe(9);
    }

    [TestMethod]
    public void OneCarryWithNothingAboveIt_IsRecognised_AndNoCarryIsWrittenFromIt()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(4, _empty);

        // What the start that wrote the carry had read, and did not get to delete.
        h.WriteSegment(3, _empty);
        h.WriteSegment(4, _empty);
        h.WriteCarry(2, _empty);

        var listing = h.List();

        listing.IsCarryOnly.ShouldBeTrue();
        listing.IsEmpty.ShouldBeFalse();
        listing.Input.ShouldBe([JournalFileName.Carry(4)]);
        listing.Leftovers.ShouldBe([JournalFileName.Carry(2), JournalFileName.Segment(3), JournalFileName.Segment(4)]);
        listing.NextSegmentNumber.ShouldBe(5);

        // The carry holds its start's decisions already and is used as it is: a carry written from it would take its number. So none is, and
        // without one there is nothing to delete the input with.
        Should.Throw<InvalidOperationException>(() => listing.NextCarryNumber);

        using (var reader = JournalReaderTestHarness.ReadToEnd(listing))
            Should.Throw<InvalidOperationException>(() => JournalCarryWriter.Create(reader));

        h.FileNames().Count.ShouldBe(4);

        listing.DeleteLeftovers().ShouldBe(0);
        h.FileNames().ShouldBe(["0000000004.carry"]);

        // With a segment above it, it is a carry like any other.
        h.WriteSegment(5, _empty);
        h.List().IsCarryOnly.ShouldBeFalse();
        h.List().NextCarryNumber.ShouldBe(5);
    }

    [TestMethod]
    public void NamesThatAreNotJournalFiles_AreInNoPartOfTheListing_AndAreNeverDeleted()
    {
        var h = new JournalReaderTestHarness();

        string[] others =
        [
            "42.log", "0000000000.log", "00000000042.log", "000000004a.log", "0000000042.log.bak", "0000000042.carry2", "0000000042.tmp",
            "0000000099.txt", "carry", "journal.log", "4f9c2a7d31b8e605.tmp2", "4f9c2a7d31b8e60.tmp", "20261111T020000123Z-4f9c2a7d31b8e605.tmp",
            "4f9c2a7d31b8e605.20261111T020004Z.lost",
        ];

        foreach (string other in others)
            h.Write(other, _empty);

        // Directories, whatever their names: the lost files and the waiting files are in two of them.
        foreach (string directory in (string[])["lost", "waiting", "0000000077.log", "0000000078.carry", "aaaaaaaaaaaaaaaa.tmp"])
            h.Directory.CombineDirectory(directory, PathOptions.None).Create();

        h.WriteCarry(10, _empty);
        h.WriteSegment(9, _empty);
        h.WriteSegment(11, _empty);
        h.Write("4f9c2a7d31b8e605.tmp", [1, 2, 3]);

        var listing = h.List();

        listing.Input.ShouldBe([JournalFileName.Carry(10), JournalFileName.Segment(11)]);
        listing.Leftovers.ShouldBe([JournalFileName.Segment(9)]);
        listing.TemporaryFiles.ShouldBe(["4f9c2a7d31b8e605.tmp"]);
        listing.HighestNumber.ShouldBe(11);

        using var carry = JournalReaderTestHarness.PutCarryInPlace(listing);

        listing.DeleteInput(carry).ShouldBe(0);
        listing.DeleteLeftovers().ShouldBe(0);
        listing.DeleteTemporaryFiles().ShouldBe(0);

        // What is left is the new carry and everything that is not the journal's.
        h.FileNames().ShouldBe(others.Append("0000000011.carry").Order(StringComparer.Ordinal));
        h.Directory.GetChildDirectories().Count().ShouldBe(5);
    }

    [TestMethod]
    public void ListingFromNames_IsTheListingOfADirectoryThatHoldsThem()
    {
        var h = new JournalReaderTestHarness();
        string[] names = ["0000000007.log", "0000000005.carry", "0000000005.log", "0000000004.carry", "4f9c2a7d31b8e605.tmp", "notes.txt", "42.log"];

        foreach (string name in names)
            h.Write(name, _empty);

        var read = h.List();
        var fromNames = JournalListing.FromFileNames(h.Directory, names);

        fromNames.Input.ShouldBe([JournalFileName.Carry(5), JournalFileName.Segment(7)]);
        fromNames.Leftovers.ShouldBe([JournalFileName.Carry(4), JournalFileName.Segment(5)]);
        fromNames.TemporaryFiles.ShouldBe(["4f9c2a7d31b8e605.tmp"]);

        read.Input.ShouldBe(fromNames.Input);
        read.Leftovers.ShouldBe(fromNames.Leftovers);
        read.TemporaryFiles.ShouldBe(fromNames.TemporaryFiles);
        read.CarryNumber.ShouldBe(fromNames.CarryNumber);
        read.NextSegmentNumber.ShouldBe(fromNames.NextSegmentNumber);
        read.NextCarryNumber.ShouldBe(fromNames.NextCarryNumber);
    }

    [TestMethod]
    public void TemporaryFiles_AreListedAndDeleted_AndWhatIsWrittenAfterTheListingIsNot()
    {
        var h = new JournalReaderTestHarness();
        h.WriteSegment(1, _empty);
        h.Write("4f9c2a7d31b8e605.tmp", [1]);
        h.Write("00000000000000a1.tmp", []);

        var listing = h.List();
        listing.TemporaryFiles.Order().ShouldBe(["00000000000000a1.tmp", "4f9c2a7d31b8e605.tmp"]);

        // What the caller itself writes after it listed is its own.
        using var reader = new JournalReader(listing);
        reader.ReadStates();

        using var carry = JournalCarryWriter.Create(reader);

        listing.DeleteTemporaryFiles().ShouldBe(0);
        h.FileNames().ShouldBe(["0000000001.log", carry.TemporaryFile.Name], ignoreOrder: true);

        // One that is gone already counts as deleted.
        listing.DeleteTemporaryFiles().ShouldBe(0);
    }

    [TestMethod]
    public void DeleteInput_DeletesTheOldCarryAndTheSegmentsRead_AndNothingElse()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(4, _empty);
        h.WriteSegment(2, _empty);
        h.WriteSegment(5, _empty);
        h.WriteSegment(6, _empty);

        var listing = h.List();

        // The new carry is in place, and a segment was created since the listing, as a run's cut creates one.
        using var carry = JournalReaderTestHarness.PutCarryInPlace(listing);
        h.WriteSegment(listing.NextSegmentNumber, _empty);

        carry.Number.ShouldBe(6);
        listing.DeleteInput(carry).ShouldBe(0);
        h.FileNames().ShouldBe(["0000000002.log", "0000000006.carry", "0000000007.log"]);

        listing.DeleteLeftovers().ShouldBe(0);
        h.FileNames().ShouldBe(["0000000006.carry", "0000000007.log"]);

        // Files that are gone already count as deleted.
        listing.DeleteInput(carry).ShouldBe(0);
        listing.DeleteLeftovers().ShouldBe(0);

        var next = h.List();
        next.Input.ShouldBe([JournalFileName.Carry(6), JournalFileName.Segment(7)]);
        next.Leftovers.ShouldBeEmpty();
    }

    [TestMethod]
    public void DeleteInput_WithoutACarryInPlace_IsRefused_AndDeletesNothing()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(4, JournalSegmentLine.Staged(JournalReaderTestHarness.Tx(1)));
        h.WriteSegment(5, _empty);

        var listing = h.List();

        using var reader = JournalReaderTestHarness.ReadToEnd(listing);
        using var carry = JournalCarryWriter.Create(reader);

        // Before the carry is complete, and once it is complete and has not been moved.
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));
        carry.Complete();
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));

        // After a move that found the name taken: the carry of another instance is there, and this one is not in place.
        h.WriteCarry(5, _empty);
        carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.DestinationExists);
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));

        // With the carry of another listing, though that one is in place.
        var other = new JournalReaderTestHarness();
        other.WriteSegment(5, _empty);

        using var otherCarry = JournalReaderTestHarness.PutCarryInPlace(other.List());
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(otherCarry));

        // With the carry of a later listing of the same directory: it was not written from this input.
        h.WriteSegment(6, _empty);
        var later = h.List();

        using var laterCarry = JournalReaderTestHarness.PutCarryInPlace(later);
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(laterCarry));

        // Nothing was deleted by any of them: the carry that counted and the segment above it are there.
        h.FileNames().ShouldBe(
            ["0000000004.carry", "0000000005.carry", "0000000005.log", "0000000006.carry", "0000000006.log", carry.TemporaryFile.Name],
            ignoreOrder: true);

        // The listing that the carry in place was written from deletes its own input, which leaves what the first listing held left over.
        later.DeleteInput(laterCarry).ShouldBe(0);
        h.FileNames().ShouldBe(["0000000004.carry", "0000000005.log", "0000000006.carry", carry.TemporaryFile.Name], ignoreOrder: true);
    }

    [TestMethod]
    public void FileThatCannotBeDeleted_IsCounted_AndIsLeftOverByItsNumber()
    {
        if (!OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("Only on Windows does an open handle keep a file from being deleted.");

        var h = new JournalReaderTestHarness();
        h.WriteCarry(4, _empty);
        h.WriteSegment(5, _empty);
        h.WriteSegment(6, _empty);

        var listing = h.List();
        using var carry = JournalReaderTestHarness.PutCarryInPlace(listing);

        // A scanner holds a segment without sharing deletion.
        using (JournalSegment.GetFile(h.Directory, 5).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            listing.DeleteInput(carry).ShouldBe(1);
            h.FileNames().ShouldBe(["0000000005.log", "0000000006.carry"]);

            // It is numbered below the carry that counts now, so whoever lists next finds it left over and never reads it.
            var held = h.List();
            held.Input.ShouldBe([JournalFileName.Carry(6)]);
            held.Leftovers.ShouldBe([JournalFileName.Segment(5)]);
            held.DeleteLeftovers().ShouldBe(1);
        }

        h.List().DeleteLeftovers().ShouldBe(0);
        h.FileNames().ShouldBe(["0000000006.carry"]);
    }

    [TestMethod]
    public void NameThatWindowsKeepsForADeletedFile_IsLeftOverByItsNumber_AndItsDeletionIsDone()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(4, JournalSegmentLine.Staged(JournalReaderTestHarness.Tx(1)));
        var deleted = h.WriteSegment(3, _empty);

        // A segment that was deleted while a scanner had it open: its name stays, and is listed, until the scanner lets go.
        using (JournalTestSupport.DeleteAndKeepPending(deleted))
        {
            var listing = h.List();

            // Such a name is always numbered at or below the carry that counts, so it is never input.
            listing.Input.ShouldBe([JournalFileName.Carry(4)]);
            listing.Leftovers.ShouldBe([JournalFileName.Segment(3)]);
            JournalReaderTestHarness.Read(listing).Lines.Count.ShouldBe(1);

            // Nothing is left to do about it: the deletion completes by itself.
            listing.DeleteLeftovers().ShouldBe(0);
        }

        h.FileNames().ShouldBe(["0000000004.carry"]);
    }

    [TestMethod]
    public void Read_JournalDirectoryIsNotThere_Fails()
    {
        var h = new JournalReaderTestHarness();
        var nowhere = h.Directory.CombineDirectory("nowhere", PathOptions.None);

        Should.Throw<DirectoryNotFoundException>(() => JournalListing.Read(nowhere));
    }
}
