using FulcrumFS.Journal;
using static FulcrumFS.Journal.JournalSegmentLine;
using static FulcrumFS.JournalReaderTestHarness;

namespace FulcrumFS;

// The rule of the plan's section 13 as the reader of the flags of an enumeration applies it to the files of a journal written as they stand: which
// line, in which state of its transaction and in which file, gives which flag; that the flags of one file add up; and what damage does to them.
[PrefixTestClass]
public sealed class JournalFileFlagsReaderTests
{
    private const JournalFileFlags None = JournalFileFlags.None;
    private const JournalFileFlags Pending = JournalFileFlags.PendingDeletion;
    private const JournalFileFlags Indeterminate = JournalFileFlags.Indeterminate;

    private static readonly DateTime T = Time(0);

    public required TestContext TestContext { get; set; }

    // The input

    [TestMethod]
    public void Input_AddLine_IsIndeterminateUntilItsTransactionHasFinished_AndPendingDeletionAfterARollbackThatFollowedAReport()
    {
        var j = new Journal();
        var files = NewFiles(7);

        j.Input.WriteSegment(1,
            Add(Tx(1), files[0]),
            Add(Tx(2), files[1]), Staged(Tx(2)),
            Add(Tx(3), files[2]), Staged(Tx(3)), Committed(Tx(3), T),
            Add(Tx(4), files[3]), Staged(Tx(4)), Lost(Tx(4), T),
            Add(Tx(5), files[4]), RollingBack(Tx(5)),
            Add(Tx(6), files[5]), RollingBack(Tx(6)), Ended(Tx(6)),
            Add(Tx(7), files[6]), Staged(Tx(7)), RolledBackAfterReport(Tx(7), T));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, files).ShouldBe([Indeterminate, Indeterminate, None, Indeterminate, Indeterminate, None, Pending]);
    }

    [TestMethod]
    public void Input_DeleteLine_IsPendingDeletionOnceCommitted_IndeterminateWhileStagedOrLost_AndIgnoredOtherwise()
    {
        var j = new Journal();
        var files = NewFiles(7);

        j.Input.WriteSegment(1,
            Delete(Tx(1), files[0]),
            Delete(Tx(2), files[1]), Staged(Tx(2)),
            Delete(Tx(3), files[2]), Staged(Tx(3)), Committed(Tx(3), T),
            Delete(Tx(4), files[3]), Staged(Tx(4)), Lost(Tx(4), T),
            Delete(Tx(5), files[4]), RollingBack(Tx(5)),
            Delete(Tx(6), files[5]), RollingBack(Tx(6)), Ended(Tx(6)),
            Delete(Tx(7), files[6]), Staged(Tx(7)), RolledBackAfterReport(Tx(7), T));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, files).ShouldBe([None, Indeterminate, Pending, Indeterminate, None, None, None]);
        flags.Count.ShouldBe(3);
    }

    [TestMethod]
    public void Input_LineIsRead_ByTheStateThatTheWholeInputGivesItsTransaction()
    {
        var j = new Journal();
        var (added, deleted, later) = (NewFile(), NewFile(), NewFile());

        // The carry holds a staged transaction, and the segment above it its commit, and a deletion of a transaction that commits there too.
        j.Input.WriteCarry(1, Add(Tx(1), added), Delete(Tx(1), deleted), Staged(Tx(1)));
        j.Input.WriteSegment(2, Delete(Tx(2), later), Staged(Tx(2)));
        j.Input.WriteSegment(3, Committed(Tx(1), T), Committed(Tx(2), T));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, added, deleted, later).ShouldBe([None, Pending, Pending]);
    }

    [TestMethod]
    public void Input_FilesThatAreNotInput_AreNotRead()
    {
        var j = new Journal();
        var (leftOver, counted) = (NewFile(), NewFile());

        // A segment at or below the carry that counts is left over: what it held is in the carry.
        j.Input.WriteSegment(1, Delete(Tx(1), leftOver), Staged(Tx(1)), Committed(Tx(1), T));
        j.Input.WriteCarry(2, ReleasedDeletion(counted));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, leftOver, counted).ShouldBe([None, Pending]);
    }

    [TestMethod]
    public void Carry_ReleasedAndReportedDeletions_ArePendingDeletion()
    {
        var j = new Journal();
        var (released, reported) = (NewFile(), NewFile());

        j.Input.WriteCarry(1, ReleasedDeletion(released), ReportedDeletion(reported, 3));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, released, reported).ShouldBe([Pending, Pending]);
    }

    [TestMethod]
    public void Flags_OfOneFile_AddUp()
    {
        var j = new Journal();
        var file = NewFile();

        // A committed deletion whose removal waits, and a second deletion of the same file that is staged.
        j.Input.WriteSegment(1, Delete(Tx(1), file), Staged(Tx(1)), Committed(Tx(1), T), Delete(Tx(2), file), Staged(Tx(2)));

        j.Read(TestContext.CancellationToken)[file].ShouldBe(Pending | Indeterminate);
    }

    [TestMethod]
    public void Input_ThatHoldsDamage_MakesTheDeletionsOfTransactionsThatAreNotStaged_Indeterminate_AndIsListed()
    {
        var j = new Journal();
        var (notStaged, committed, rolledBack) = (NewFile(), NewFile(), NewFile());

        j.Input.WriteSegment(1, Delete(Tx(1), notStaged), Delete(Tx(2), committed), Staged(Tx(2)), Committed(Tx(2), T));
        j.Input.WriteSegment(2, [.. Content(Delete(Tx(3), rolledBack), RollingBack(Tx(3))), .. "garbage\n"u8]);

        using var reader = new JournalFileFlagsReader(j.Directory);
        var table = new JournalFileFlagsTable();

        reader.Read(table, TestContext.CancellationToken);
        var flags = Complete(table);

        // Damage can hide the S of a transaction that reads as not staged, which the next session start makes lost.
        Get(flags, notStaged, committed, rolledBack).ShouldBe([Indeterminate, Pending, None]);
        reader.DamagedJournalFiles.ShouldBe([JournalFileName.Segment(2)]);
    }

    // Lost files

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LostFile_GivesIndeterminate_ToEveryFileItLists_UnderEitherExtension(bool isReported)
    {
        var j = new Journal();
        var (added, deleted) = (NewFile(), NewFile());

        j.WriteLost(Tx(1), isReported, JournalLine.Add(added), JournalLine.Delete(deleted));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, added, deleted).ShouldBe([Indeterminate, Indeterminate]);
    }

    [TestMethod]
    public void LostFile_OfALateCommit_IsReadAsCommitted()
    {
        var j = new Journal();
        var (added, deleted, other) = (NewFile(), NewFile(), NewFile());

        // A C and no other line of the transaction in the input: the commit arrived after a run had written the lost file.
        j.WriteLost(Tx(1), isReported: false, JournalLine.Add(added), JournalLine.Delete(deleted));
        j.WriteLost(Tx(2), isReported: false, JournalLine.Delete(other));
        j.Input.WriteSegment(1, Committed(Tx(1), T));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, added, deleted, other).ShouldBe([None, Pending, Indeterminate]);
    }

    [TestMethod]
    public void LostFile_OfATransactionWhoseCommitFollowedItsLostLine_IsReadAsCommitted()
    {
        var j = new Journal();
        var (added, deleted) = (NewFile(), NewFile());

        // A run that was interrupted after it wrote the lost file left the lines in the input, and the commit arrived after the L.
        j.WriteLost(Tx(1), isReported: false, JournalLine.Add(added), JournalLine.Delete(deleted));
        j.Input.WriteSegment(1, Add(Tx(1), added), Delete(Tx(1), deleted), Staged(Tx(1)), Lost(Tx(1), T), Committed(Tx(1), T));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, added, deleted).ShouldBe([None, Pending]);
    }

    [TestMethod]
    public void LostFile_ThatHoldsDamage_GivesIndeterminate_ToEveryLineItHolds_EvenForALateCommit_AndIsListed()
    {
        var j = new Journal();
        var (first, second) = (NewFile(), NewFile());

        j.WriteLost(Tx(1), isReported: false, Damaged(first, second));

        j.Input.WriteSegment(1, Committed(Tx(1), T));

        using var reader = new JournalFileFlagsReader(j.Directory);
        var table = new JournalFileFlagsTable();

        reader.Read(table, TestContext.CancellationToken);
        var flags = Complete(table);

        Get(flags, first, second).ShouldBe([Indeterminate, Indeterminate]);
        reader.DamagedLostFiles.ShouldBe([new JournalLostFileName(Tx(1), T)]);
    }

    // Waiting files

    [TestMethod]
    public void WaitingFile_DeleteAndStuckLines_ArePendingDeletion_AndAKeepLineGivesNothing()
    {
        var j = new Journal();
        var (deleted, stuck, kept, later) = (NewFile(), NewFile(), NewFile(), NewFile());

        j.WriteWaiting(JournalWaitingFileName.ForRun(T, 4), JournalLine.Delete(deleted), JournalLine.Stuck(stuck, 3), JournalLine.Keep(kept));
        j.WriteWaiting(JournalWaitingFileName.ForRun(T.AddDays(3), 9), JournalLine.Delete(later));

        var flags = j.Read(TestContext.CancellationToken);

        Get(flags, deleted, stuck, kept, later).ShouldBe([Pending, Pending, None, Pending]);
    }

    [TestMethod]
    public void WaitingFile_ThatHoldsDamage_GivesIndeterminate_ToEveryLineItHolds_AndIsListed()
    {
        var j = new Journal();
        var (first, second) = (NewFile(), NewFile());
        var name = JournalWaitingFileName.ForRun(T, 4);

        j.WriteWaiting(name, Damaged(first, second));

        using var reader = new JournalFileFlagsReader(j.Directory);
        var table = new JournalFileFlagsTable();

        reader.Read(table, TestContext.CancellationToken);
        var flags = Complete(table);

        // A run writes every line of a damaged waiting file into a lost file.
        Get(flags, first, second).ShouldBe([Indeterminate, Indeterminate]);
        reader.DamagedWaitingFiles.ShouldBe([name]);
    }

    [TestMethod]
    public void DayFolder_WithAForeignName_IsPassedOver()
    {
        var j = new Journal();
        var deleted = NewFile();

        j.WriteWaiting(JournalWaitingFileName.ForRun(T, 4), JournalLine.Delete(deleted));
        j.Directory.WaitingDirectory.CombineDirectory("not-a-day", PathOptions.None).Create();
        File.WriteAllText(j.Directory.GetWaitingDayFolder(T).CombineFile("notes.txt", PathOptions.None).PathExport, "not a waiting file");

        j.Read(TestContext.CancellationToken).ShouldBe(new Dictionary<Guid, JournalFileFlags> { [deleted] = Pending });
    }

    // The reading as a whole

    [TestMethod]
    public void Reading_AddsToWhatTheTableHolds()
    {
        var j = new Journal();
        var (both, unfinished, deleted) = (NewFile(), NewFile(), NewFile());

        j.Input.WriteSegment(1, Delete(Tx(1), both), Delete(Tx(1), deleted), Staged(Tx(1)), Committed(Tx(1), T));

        // The files of unfinished transactions, which the owner adds before it reads.
        using var reader = new JournalFileFlagsReader(j.Directory);
        var table = new JournalFileFlagsTable();

        table.Add(both, Indeterminate);
        table.Add(unfinished, Indeterminate);

        reader.Read(table, TestContext.CancellationToken);
        var flags = Complete(table);

        Get(flags, both, unfinished, deleted).ShouldBe([Pending | Indeterminate, Indeterminate, Pending]);
        flags.Count.ShouldBe(3);
    }

    [TestMethod]
    public void EmptyJournal_GivesNoFlag()
    {
        var j = new Journal();
        j.Input.WriteSegment(1);

        j.Read(TestContext.CancellationToken).ShouldBeEmpty();
    }

    [TestMethod]
    public void Reading_ObservesTheToken()
    {
        var j = new Journal();
        j.Input.WriteSegment(1, Add(Tx(1), NewFile()));

        using var reader = new JournalFileFlagsReader(j.Directory);

        Should.Throw<OperationCanceledException>(() => reader.Read(new JournalFileFlagsTable(), new CancellationToken(canceled: true)));
    }

    // A listing made before, as a read-only instance reads it

    [TestMethod]
    public void ReadingOfAListing_GivesTheFlagsThatTheOwnersReadingGives()
    {
        var j = new Journal();
        var files = NewFiles(4);

        j.Input.WriteCarry(1, ReleasedDeletion(files[0]));
        j.Input.WriteSegment(2, Delete(Tx(1), files[1]), Staged(Tx(1)), Committed(Tx(1), T));
        j.WriteLost(Tx(2), isReported: false, JournalLine.Add(files[2]));
        j.WriteWaiting(JournalWaitingFileName.ForRun(T.AddDays(1), 4), JournalLine.Delete(files[3]));

        var listing = new JournalFilesListing();
        listing.Read(j.Directory);

        j.ReadListing(listing, TestContext.CancellationToken).ShouldBe(j.Read(TestContext.CancellationToken), ignoreOrder: true);
        Get(j.Read(TestContext.CancellationToken), files).ShouldBe([Pending, Pending, Indeterminate, Pending]);
    }

    [TestMethod]
    public void ReadingOfAListing_ReadsOnlyWhatItListed_PassesOverALostOrWaitingFileThatIsGone_AndFailsForAnInputFileThatIsGone()
    {
        var j = new Journal();
        var (lost, waiting, later) = (NewFile(), NewFile(), NewFile());
        var waitingName = JournalWaitingFileName.ForRun(T, 4);

        j.Input.WriteSegment(1);
        j.WriteLost(Tx(1), isReported: false, JournalLine.Add(lost));
        j.WriteWaiting(waitingName, JournalLine.Delete(waiting));

        var listing = new JournalFilesListing();
        listing.Read(j.Directory);

        // What is created after the listing is not read, and what is gone since is passed over.
        j.WriteLost(Tx(2), isReported: false, JournalLine.Add(later));
        new JournalLostFileName(Tx(1), T).GetFile(j.Directory.LostDirectory).Delete();
        j.Directory.GetWaitingDayFolder(T).Delete(recursive: true);

        j.ReadListing(listing, TestContext.CancellationToken).ShouldBeEmpty();

        // A file of the input that is gone fails the reading, as a run that consumed it makes it.
        JournalFileName.Segment(1).GetFile(j.Input.Directory).Delete();
        Should.Throw<IOException>(() => j.ReadListing(listing, TestContext.CancellationToken));
    }

    [TestMethod]
    public void Listing_IsTheSame_UntilAFileThatIsReadIsCreatedRenamedOrDeleted_AndAnAppendIsNotAChange()
    {
        var j = new Journal();

        j.Input.WriteSegment(1, Add(Tx(1), NewFile()));
        j.WriteLost(Tx(1), isReported: false, JournalLine.Add(NewFile()));
        j.WriteWaiting(JournalWaitingFileName.ForRun(T, 4), JournalLine.Delete(NewFile()));

        var first = Listing(j);

        // An append to a segment, and a file that is not read, change nothing that is compared.
        File.AppendAllText(JournalFileName.Segment(1).GetFile(j.Input.Directory).PathExport, "x");
        File.WriteAllText(j.Directory.LostDirectory.CombineFile("notes.txt", PathOptions.None).PathExport, "not a lost file");
        Listing(j).IsSameAs(first).ShouldBeTrue();

        // A new segment, a lost file renamed as reported, and a waiting file in another day folder each do.
        j.Input.WriteSegment(2);
        Listing(j).IsSameAs(first).ShouldBeFalse();

        first = Listing(j);
        var lostFile = new JournalLostFileName(Tx(1), T).GetFile(j.Directory.LostDirectory);
        lostFile.MoveTo(new JournalLostFileName(Tx(1), T, isReported: true).GetFile(j.Directory.LostDirectory));
        Listing(j).IsSameAs(first).ShouldBeFalse();

        first = Listing(j);
        j.WriteWaiting(JournalWaitingFileName.ForRun(T.AddDays(1), 4), JournalLine.Delete(NewFile()));
        Listing(j).IsSameAs(first).ShouldBeFalse();

        first = Listing(j);
        j.Directory.GetWaitingDayFolder(T).Delete(recursive: true);
        Listing(j).IsSameAs(first).ShouldBeFalse();

        Should.Throw<InvalidOperationException>(() => new JournalFilesListing().IsSameAs(first));
    }

    private static JournalFilesListing Listing(Journal j)
    {
        var listing = new JournalFilesListing();
        listing.Read(j.Directory);

        return listing;
    }

    // A record that holds a deletion of each file with damage between them.
    private static byte[] Damaged(Guid first, Guid second)
    {
        byte[] head = RepoHousekeepingTestHarness.RecordContent(JournalLine.Delete(first));
        byte[] tail = RepoHousekeepingTestHarness.RecordContent(JournalLine.Delete(second))[^39..];

        return [.. head, .. "garbage\n"u8, .. tail];
    }

    private static Guid[] NewFiles(int count) => [.. Enumerable.Range(0, count).Select(_ => NewFile())];

    private static JournalFileFlags[] Get(Dictionary<Guid, JournalFileFlags> flags, params Guid[] files)
    {
        return [.. files.Select(f => flags.GetValueOrDefault(f))];
    }

    // Ends the filling of a table, and gives every file in it with its flags.
    private static Dictionary<Guid, JournalFileFlags> Complete(JournalFileFlagsTable table)
    {
        table.Complete();
        var flags = new Dictionary<Guid, JournalFileFlags>();

        foreach (var file in table.Files)
            flags.Add(file, table.Get(file));

        return flags;
    }

    // A journal directory as a repository has it: the segments and the carry, and the directories of the lost files and of the waiting files.
    private sealed class Journal
    {
        public Journal()
        {
            Input = new JournalReaderTestHarness();
            Directory = new JournalDirectory(Input.Directory.ParentDirectory!);
            Directory.Create();
        }

        public JournalReaderTestHarness Input { get; }

        public JournalDirectory Directory { get; }

        public void WriteLost(JournalTransactionId id, bool isReported, params JournalLine[] lines)
        {
            WriteLost(id, isReported, RepoHousekeepingTestHarness.RecordContent(lines));
        }

        public void WriteLost(JournalTransactionId id, bool isReported, byte[] content)
        {
            var file = new JournalLostFileName(id, T, isReported).GetFile(Directory.LostDirectory);
            File.WriteAllBytes(file.PathExport, content);
        }

        public void WriteWaiting(JournalWaitingFileName name, params JournalLine[] lines) => WriteWaiting(name, RepoHousekeepingTestHarness.RecordContent(lines));

        public void WriteWaiting(JournalWaitingFileName name, byte[] content)
        {
            var folder = Directory.GetWaitingDayFolder(name.Time);

            folder.Create();
            File.WriteAllBytes(name.GetFile(folder).PathExport, content);
        }

        public Dictionary<Guid, JournalFileFlags> Read(CancellationToken cancellationToken)
        {
            using var reader = new JournalFileFlagsReader(Directory);
            var table = new JournalFileFlagsTable();

            reader.Read(table, cancellationToken);

            reader.DamagedJournalFiles.ShouldBeEmpty();
            reader.DamagedLostFiles.ShouldBeEmpty();
            reader.DamagedWaitingFiles.ShouldBeEmpty();

            return Complete(table);
        }

        public Dictionary<Guid, JournalFileFlags> ReadListing(JournalFilesListing listing, CancellationToken cancellationToken)
        {
            using var reader = new JournalFileFlagsReader(Directory);
            var table = new JournalFileFlagsTable();

            reader.Read(table, listing, cancellationToken);
            return Complete(table);
        }
    }
}
