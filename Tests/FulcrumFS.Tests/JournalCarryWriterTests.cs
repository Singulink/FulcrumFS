using FulcrumFS.Journal;
using FulcrumFS.Utilities;
using static FulcrumFS.JournalReaderTestHarness;

namespace FulcrumFS;

// The carry of the journal: written from a reading that finished, to a temporary file that is flushed, moved into place by a call of its
// own, and read back as the lines that were written. And the two sequences of calls that the reader and the carry are for: a session start and a
// run, with the orders that must not be possible.
[PrefixTestClass]
public sealed class JournalCarryWriterTests
{
    [TestMethod]
    [DoNotParallelize] // DurableIO.Observer is process-wide.
    public void Carry_IsWrittenAndFlushed_ThenMoved_AndReadsBackAsTheSameLines()
    {
        var h = new JournalReaderTestHarness();
        Guid a = NewFile(), b = NewFile();

        // What a carry can hold: the lines of unfinished transactions as they are, state lines the caller decided, the lines of a run, and the
        // commit of a late commit.
        JournalSegmentLine[] lines =
        [
            JournalSegmentLine.ReleasedDeletion(a),
            JournalSegmentLine.ReportedDeletion(b, 17),
            JournalSegmentLine.Add(Tx(1), a),
            JournalSegmentLine.Delete(Tx(1), b),
            JournalSegmentLine.Staged(Tx(1)),
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Committed(Tx(3), Time(1)),
            JournalSegmentLine.Lost(Tx(1), Time(2)),
            JournalSegmentLine.RollingBack(Tx(2)),
            JournalSegmentLine.Add(Tx(4), a),
            JournalSegmentLine.Staged(Tx(4)),
            JournalSegmentLine.RolledBackAfterReport(Tx(4), Time(3)),
            JournalSegmentLine.Add(Tx(5), a),
            JournalSegmentLine.RollingBack(Tx(5)),
            JournalSegmentLine.Ended(Tx(5)),
        ];

        h.WriteSegment(6, Content());

        using var reader = ReadToEnd(h.List());
        var flushed = new List<string>();

        DurableIO.Observer = flushed.Add;

        try
        {
            using var carry = JournalCarryWriter.Create(reader);
            var temporaryFile = carry.TemporaryFile;

            JournalTemporaryFile.IsName(temporaryFile.Name).ShouldBeTrue();
            temporaryFile.ParentDirectory.PathExport.ShouldBe(h.Directory.PathExport);
            temporaryFile.Exists.ShouldBeTrue();

            // The carry takes the highest number of the files it is written from, and the caller hands it none.
            carry.Number.ShouldBe(6);
            carry.Listing.ShouldBeSameAs(reader.Listing);

            foreach (var line in lines)
                carry.Write(line);

            carry.LineCount.ShouldBe(lines.Length);
            carry.Length.ShouldBe(Content(lines).Length);
            carry.IsCompleted.ShouldBeFalse();
            flushed.ShouldBeEmpty();

            carry.Complete();

            // Everything is on disk in the temporary file, and nothing has a name yet: the caller's ownership check comes here.
            carry.IsCompleted.ShouldBeTrue();
            carry.File.ShouldBeNull();
            flushed.ShouldBe([temporaryFile.PathExport]);
            h.ReadBytes(temporaryFile.Name).ShouldBe(Content(lines));
            h.FileNames().ShouldBe(["0000000006.log", temporaryFile.Name], ignoreOrder: true);
            h.List().HasCarry.ShouldBeFalse();
            h.List().TemporaryFiles.ShouldBe([temporaryFile.Name]);

            carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);

            // The move, and then the directory, which is what makes the move durable on Unix.
            carry.File!.Name.ShouldBe("0000000006.carry");
            flushed.ShouldBe([temporaryFile.PathExport, h.Directory.PathExport]);
            h.FileNames().ShouldBe(["0000000006.carry", "0000000006.log"]);
            carry.DeleteTemporaryFile().ShouldBe(FileDeleteStatus.NotFound);
        }
        finally
        {
            DurableIO.Observer = null;
        }

        h.ReadBytes("0000000006.carry").ShouldBe(Content(lines));

        var listing = h.List();
        listing.CarryNumber.ShouldBe(6);
        listing.IsCarryOnly.ShouldBeTrue();
        listing.Leftovers.ShouldBe([JournalFileName.Segment(6)]);
        listing.TemporaryFiles.ShouldBeEmpty();

        var reading = JournalReaderTestHarness.Read(listing);
        reading.IsDamaged.ShouldBeFalse();
        reading.Lines.ShouldBe(lines);
        reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Lost);
        reading.StateOf(Tx(2)).ShouldBe(JournalReadState.RollingBack);
        reading.StateOf(Tx(3)).ShouldBe(JournalReadState.LateCommit);
        reading.StateOf(Tx(4)).ShouldBe(JournalReadState.RolledBackAfterReport);
        reading.StateOf(Tx(5)).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public void Carry_WithNoLine_IsAHeader_AndReadsBackAsEmpty()
    {
        var h = new JournalReaderTestHarness();
        h.WriteSegment(3, Content());

        using (var reader = ReadToEnd(h.List()))
        using (var carry = JournalCarryWriter.Create(reader))
        {
            carry.Length.ShouldBe(JournalSegment.Header.Length);
            carry.Complete();
            carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);
        }

        h.ReadBytes("0000000003.carry").ShouldBe(JournalSegment.Header.ToArray());

        var reading = h.Read();
        reading.IsDamaged.ShouldBeFalse();
        reading.Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public void Complete_BeforeTheSecondPassHasGivenItsLastLine_IsRefused_AndNoCarryCanBePutInPlace()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), file));
        h.WriteSegment(3, JournalSegmentLine.Staged(Tx(1)));
        h.WriteSegment(4, JournalSegmentLine.Committed(Tx(1), Time(1)));

        var listing = h.List();

        using var reader = new JournalReader(listing);
        reader.ReadStates();

        using var carry = JournalCarryWriter.Create(reader);

        // The caller has what it wants after two of the three files, and stops reading. The third has not been compared with the first pass.
        for (int i = 0; i < 2; i++)
        {
            reader.TryReadLine(out var line, out _).ShouldBeTrue();
            carry.Write(line);
        }

        reader.IsCompleted.ShouldBeFalse();

        Should.Throw<InvalidOperationException>(carry.Complete);
        carry.IsCompleted.ShouldBeFalse();

        // And so nothing that follows a completion can be reached.
        Should.Throw<InvalidOperationException>(() => carry.TryMoveIntoPlace());
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));
        h.List().Input.ShouldBe(listing.Input);
        h.List().HasCarry.ShouldBeTrue();
        h.List().CarryNumber.ShouldBe(2);

        // Once the reader has given its last line, the same writer goes on.
        reader.TryReadLine(out var last, out _).ShouldBeTrue();
        carry.Write(last);
        reader.IsCompleted.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(carry.Complete);

        reader.TryReadLine(out _, out _).ShouldBeFalse();
        reader.IsCompleted.ShouldBeTrue();

        carry.Complete();
        carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);
        listing.DeleteInput(carry).ShouldBe(0);

        h.FileNames().ShouldBe(["0000000004.carry"]);
        h.Read().StateOf(Tx(1)).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public void Complete_AfterAReadingThatFailedOrWasGivenUp_IsRefused()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), NewFile()));
        var segment = h.WriteSegment(3, JournalSegmentLine.Staged(Tx(1)));

        // A second pass that fails: the segment is gone when it comes to it.
        var listing = h.List();

        using (var reader = new JournalReader(listing))
        {
            reader.ReadStates();

            using var carry = JournalCarryWriter.Create(reader);

            reader.TryReadLine(out var line, out _).ShouldBeTrue();
            carry.Write(line);

            segment.Delete();
            Should.Throw<FileNotFoundException>(() => reader.TryReadLine(out _, out _));

            // A caller that caught the failure and went on gets no further.
            Should.Throw<InvalidOperationException>(carry.Complete);
            Should.Throw<InvalidOperationException>(() => carry.TryMoveIntoPlace());
            Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));

            carry.DeleteTemporaryFile().ShouldBe(FileDeleteStatus.Deleted);
        }

        h.FileNames().ShouldBe(["0000000002.carry"]);

        // A reader that was disposed in the middle of its second pass.
        h.WriteSegment(3, JournalSegmentLine.Staged(Tx(1)));

        var abandoned = new JournalReader(h.List());
        abandoned.ReadStates();

        using (var carry = JournalCarryWriter.Create(abandoned))
        {
            abandoned.TryReadLine(out _, out _).ShouldBeTrue();
            abandoned.Dispose();

            Should.Throw<InvalidOperationException>(carry.Complete);
            carry.DeleteTemporaryFile().ShouldBe(FileDeleteStatus.Deleted);
        }

        // No carry is begun from a reader that has not made its first pass, or from one whose reading did not finish, and nothing is created.
        using (var unread = new JournalReader(h.List()))
            Should.Throw<InvalidOperationException>(() => JournalCarryWriter.Create(unread));

        Should.Throw<InvalidOperationException>(() => JournalCarryWriter.Create(abandoned));

        h.FileNames().ShouldBe(["0000000002.carry", "0000000003.log"]);
    }

    [TestMethod]
    public void MoveOntoANameThatIsTaken_DoesNotOverwrite_AndReportsIt_AndTheInputStays()
    {
        var h = new JournalReaderTestHarness();
        var theirs = JournalSegmentLine.Add(Tx(1), NewFile());
        var ours = JournalSegmentLine.Add(Tx(2), NewFile());

        h.WriteSegment(9, JournalSegmentLine.Staged(Tx(2)));

        var listing = h.List();

        using var reader = ReadToEnd(listing);
        using var carry = JournalCarryWriter.Create(reader);

        carry.Write(ours);
        carry.Complete();

        // Another instance put its carry in place under the number first.
        h.WriteCarry(9, theirs);

        carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.DestinationExists);

        carry.File.ShouldBeNull();
        h.ReadBytes("0000000009.carry").ShouldBe(Content(theirs));
        h.ReadBytes(carry.TemporaryFile.Name).ShouldBe(Content(ours));

        // The caller's take or run has failed, and it cannot delete its input: its carry is not in place.
        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));
        h.FileNames().ShouldBe(["0000000009.carry", "0000000009.log", carry.TemporaryFile.Name], ignoreOrder: true);

        // While it is the owner it removes what it wrote, and otherwise the next start or run does.
        carry.DeleteTemporaryFile().ShouldBe(FileDeleteStatus.Deleted);
        h.FileNames().ShouldBe(["0000000009.carry", "0000000009.log"]);
        carry.DeleteTemporaryFile().ShouldBe(FileDeleteStatus.NotFound);
    }

    [TestMethod]
    public void TemporaryFileThatAnotherInstanceRemoved_IsReportedByTheMove_AndNoCarryAppears_AndTheInputStays()
    {
        var h = new JournalReaderTestHarness();
        h.WriteSegment(4, Content());

        var listing = h.List();

        using var reader = ReadToEnd(listing);
        using var carry = JournalCarryWriter.Create(reader);

        carry.Write(JournalSegmentLine.Staged(Tx(1)));
        carry.Complete();

        // The session start of an instance that took the lock meanwhile removes the temporary files it finds.
        h.List().DeleteTemporaryFiles().ShouldBe(0);

        carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.SourceNotFound);
        carry.File.ShouldBeNull();

        Should.Throw<InvalidOperationException>(() => listing.DeleteInput(carry));
        h.FileNames().ShouldBe(["0000000004.log"]);
    }

    [TestMethod]
    public void InterruptedWrite_LeavesOnlyATemporaryFile_WhichTheNextListingFindsAndRemoves()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), NewFile()));
        h.WriteSegment(3, JournalSegmentLine.Staged(Tx(1)));

        string temporaryName;

        // More lines than the buffer holds, so that a part of the carry is in the file when the writing stops.
        using (var reader = ReadToEnd(h.List()))
        using (var carry = JournalCarryWriter.Create(reader, JournalCarryWriter.MinBufferSize))
        {
            temporaryName = carry.TemporaryFile.Name;

            for (int i = 0; i < 10; i++)
                carry.Write(JournalSegmentLine.Add(Tx(1), NewFile()));
        }

        h.ReadBytes(temporaryName).Length.ShouldBeInRange(1, Content().Length + (10 * JournalSegmentFormat.FileLineLength) - 1);

        // Nothing that counts has changed: the input is what it was.
        var listing = h.List();
        listing.Input.ShouldBe([JournalFileName.Carry(2), JournalFileName.Segment(3)]);
        listing.Leftovers.ShouldBeEmpty();
        listing.TemporaryFiles.ShouldBe([temporaryName]);
        JournalReaderTestHarness.Read(listing).StateOf(Tx(1)).ShouldBe(JournalReadState.Staged);

        listing.DeleteTemporaryFiles().ShouldBe(0);
        h.FileNames().ShouldBe(["0000000002.carry", "0000000003.log"]);
    }

    [TestMethod]
    public void Writer_IsUsedInItsOrder()
    {
        var h = new JournalReaderTestHarness();
        var line = JournalSegmentLine.Staged(Tx(1));

        h.WriteSegment(1, Content());

        using var reader = ReadToEnd(h.List());

        Should.Throw<ArgumentOutOfRangeException>(() => JournalCarryWriter.Create(reader, JournalCarryWriter.MinBufferSize - 1));
        h.FileNames().ShouldBe(["0000000001.log"]);

        var carry = JournalCarryWriter.Create(reader);

        // Not before it is complete.
        Should.Throw<InvalidOperationException>(() => carry.TryMoveIntoPlace());

        carry.Write(line);
        carry.Complete();

        Should.Throw<InvalidOperationException>(() => carry.Write(line));
        Should.Throw<InvalidOperationException>(carry.Complete);

        carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);
        Should.Throw<InvalidOperationException>(() => carry.TryMoveIntoPlace());

        carry.Dispose();
        carry.Dispose();
        h.FileNames().ShouldBe(["0000000001.carry", "0000000001.log"]);

        // A writer that was closed before it was complete writes nothing more and is never moved.
        h.WriteSegment(2, Content());

        using var second = ReadToEnd(h.List());

        var abandoned = JournalCarryWriter.Create(second);
        abandoned.Dispose();

        Should.Throw<InvalidOperationException>(() => abandoned.Write(line));
        Should.Throw<InvalidOperationException>(abandoned.Complete);
        Should.Throw<InvalidOperationException>(() => abandoned.TryMoveIntoPlace());
        abandoned.DeleteTemporaryFile().ShouldBe(FileDeleteStatus.Deleted);

        // No carry is begun from a listing that holds nothing, or from a reading that failed because the journal directory has gone.
        var nowhere = new JournalReaderTestHarness().Directory.CombineDirectory("nowhere", PathOptions.None);

        using var none = ReadToEnd(JournalListing.FromFileNames(nowhere, []));
        Should.Throw<InvalidOperationException>(() => JournalCarryWriter.Create(none));

        using var unreadable = new JournalReader(JournalListing.FromFileNames(nowhere, ["0000000001.log"]));
        Should.Throw<IOException>(unreadable.ReadStates);
        Should.Throw<InvalidOperationException>(() => JournalCarryWriter.Create(unreadable));

        nowhere.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void LargeCarry_IsWrittenThroughABufferOfAnySize()
    {
        var lines = new List<JournalSegmentLine>();
        Guid file = NewFile();

        for (int i = 1; i <= 2000; i++)
        {
            lines.Add(JournalSegmentLine.Add(Tx(i), file));
            lines.Add(i % 3 is 0 ? JournalSegmentLine.Lost(Tx(i), Time(i)) : JournalSegmentLine.RollingBack(Tx(i)));

            if (i % 5 is 0)
                lines.Add(JournalSegmentLine.ReleasedDeletion(file));
        }

        byte[] expected = Content([.. lines]);

        foreach (int bufferSize in (int[])[JournalCarryWriter.MinBufferSize, 65, 100, 257, 4096, JournalCarryWriter.DefaultBufferSize])
        {
            // The lines are read from one carry and written into the next, each through a buffer of the size.
            var h = new JournalReaderTestHarness();
            h.WriteCarry(1, expected);
            h.WriteSegment(2, Content());

            using var reader = new JournalReader(h.List(), bufferSize);
            reader.ReadStates();

            using var carry = JournalCarryWriter.Create(reader, bufferSize);

            while (reader.TryReadLine(out var line, out _))
                carry.Write(line);

            carry.Length.ShouldBe(expected.Length);
            carry.Complete();
            carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);

            h.ReadBytes("0000000002.carry").ShouldBe(expected, $"buffer of {bufferSize} bytes");
        }
    }

    [TestMethod]
    public void SessionStart_ReadsTheInput_WritesItsDecisionsIntoACarry_AndLeavesOneCarryAndANewSegment()
    {
        var h = new JournalReaderTestHarness();
        Guid a = NewFile(), b = NewFile(), c = NewFile(), d = NewFile();

        // What a session left that ended at a fault: an old carry with a released deletion and a transaction that was open, and two segments, the
        // second of them from a cut. Transaction 1 was not staged, 2 was staged, 3 committed and no run has acted on it, and 4 had been rolled back.
        h.WriteCarry(7, JournalSegmentLine.ReleasedDeletion(d), JournalSegmentLine.Add(Tx(1), a));

        h.WriteSegment(
            8,
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Staged(Tx(2)),
            JournalSegmentLine.Delete(Tx(3), c),
            JournalSegmentLine.Add(Tx(4), c),
            JournalSegmentLine.RollingBack(Tx(4)));

        h.WriteSegment(9, JournalSegmentLine.Staged(Tx(3)), JournalSegmentLine.Committed(Tx(3), Time(1)), JournalSegmentLine.Ended(Tx(4)));

        // Left over from before, and a temporary file that an interrupted start left.
        h.WriteSegment(6, JournalSegmentLine.Lost(Tx(1), Time(0)));
        h.Write("00000000000000aa.tmp", [1, 2, 3]);

        var now = Time(30);

        // Step 4: list and read.
        var listing = h.List();
        listing.IsEmpty.ShouldBeFalse();
        listing.IsCarryOnly.ShouldBeFalse();

        using (var reader = new JournalReader(listing))
        {
            reader.ReadStates();
            reader.IsDamaged.ShouldBeFalse();

            // Step 5.1: the carry holds everything that is not finished, with the start's decisions as state lines.
            using var carry = JournalCarryWriter.Create(reader);

            while (reader.TryReadLine(out var line, out var status))
            {
                if (line.Transaction.IsDefault || status.State is not JournalReadState.Ended)
                    carry.Write(line);
            }

            foreach (var (transaction, status) in reader.Transactions.OrderBy(t => t.Key.ToString(), StringComparer.Ordinal))
            {
                if (status.State is JournalReadState.NotStaged)
                    carry.Write(JournalSegmentLine.RollingBack(transaction));
                else if (status.State is JournalReadState.Staged)
                    carry.Write(JournalSegmentLine.Lost(transaction, now));
            }

            carry.Complete();

            // Step 5.2 is the caller's ownership check. Until it has passed, nothing has been moved, deleted or removed.
            h.FileNames().Count.ShouldBe(6);
            h.List().Input.ShouldBe(listing.Input);

            // Steps 5.3 to 5.5: the carry under the highest number of the listing, the input deleted, and the next segment.
            carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);
            listing.DeleteInput(carry).ShouldBe(0);
            listing.DeleteLeftovers().ShouldBe(0);
        }

        using var segment = JournalSegment.Create(h.Directory, listing.NextSegmentNumber);

        // Step 6 ends with the temporary files that the listing found.
        listing.DeleteTemporaryFiles().ShouldBe(0);

        h.FileNames().ShouldBe(["0000000009.carry", "0000000010.log"]);

        var next = h.Read();

        next.IsDamaged.ShouldBeFalse();
        next.Lines.ShouldBe(
        [
            JournalSegmentLine.ReleasedDeletion(d),
            JournalSegmentLine.Add(Tx(1), a),
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Staged(Tx(2)),
            JournalSegmentLine.Delete(Tx(3), c),
            JournalSegmentLine.Staged(Tx(3)),
            JournalSegmentLine.Committed(Tx(3), Time(1)),
            JournalSegmentLine.RollingBack(Tx(1)),
            JournalSegmentLine.Lost(Tx(2), now),
        ]);

        next.StateOf(Tx(1)).ShouldBe(JournalReadState.RollingBack);
        next.StateOf(Tx(2)).ShouldBe(JournalReadState.Lost);
        next.Transactions[Tx(2)].Time.ShouldBe(now);
        next.StateOf(Tx(3)).ShouldBe(JournalReadState.Committed);
        next.Transactions.ContainsKey(Tx(4)).ShouldBeFalse();
    }

    [TestMethod]
    public void SessionStart_ThatFindsOneCarryWithNothingAboveIt_UsesItAsItIs()
    {
        var h = new JournalReaderTestHarness();
        Guid a = NewFile();

        // An earlier start wrote its carry, with its decisions, and stopped before it deleted its input and created its segment.
        JournalSegmentLine[] decided = [JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.RollingBack(Tx(1))];

        h.WriteCarry(5, decided);
        h.WriteSegment(5, JournalSegmentLine.Add(Tx(1), a));
        h.WriteCarry(3, Content());

        var listing = h.List();
        listing.IsCarryOnly.ShouldBeTrue();

        var reading = JournalReaderTestHarness.Read(listing);
        reading.Lines.ShouldBe(decided);
        reading.StateOf(Tx(1)).ShouldBe(JournalReadState.RollingBack);

        // No carry is written. What is left over goes, and the next segment takes the number above the carry.
        listing.DeleteLeftovers().ShouldBe(0);

        using var segment = JournalSegment.Create(h.Directory, listing.NextSegmentNumber);

        h.FileNames().ShouldBe(["0000000005.carry", "0000000006.log"]);
        h.ReadBytes("0000000005.carry").ShouldBe(Content(decided));
    }

    [TestMethod]
    public async Task Run_CutsTheJournal_ReadsWhatTheCutClosed_AndWritesACarryNumberedBelowTheActiveSegment()
    {
        var s = new JournalSessionTestHarness();
        Guid a = NewFile(), b = NewFile();

        // The session's first segment is number 1. A transaction commits a deletion in it, and another is still open at the cut.
        JournalSegmentLine[] before =
        [
            JournalSegmentLine.Delete(Tx(1), a),
            JournalSegmentLine.Staged(Tx(1)),
            JournalSegmentLine.Committed(Tx(1), Time(1)),
            JournalSegmentLine.Add(Tx(2), b),
        ];

        s.TryAppend(Bytes(before), out _).ShouldBeTrue();

        // Step 3.1: list, and create the next segment outside the journal lock.
        var listing = JournalListing.Read(s.Directory);
        listing.Input.ShouldBe([JournalFileName.Segment(1)]);

        var next = JournalSegment.Create(s.Directory, listing.NextSegmentNumber);

        // Step 3.2: the cut, under the journal lock.
        using (var journal = s.Session.EnterLock())
            journal.TrySwitchSegment(next).ShouldBeTrue();

        // A line that is appended after the cut is in the new segment, which the listing does not hold.
        s.TryAppend(Bytes(JournalSegmentLine.Staged(Tx(2))), out _).ShouldBeTrue();

        // Step 3.3: the flush of the closed segment.
        (await JournalSessionTestHarness.ResultAsync(s.Session.FlushAsync())).ShouldBe(JournalFlushResult.Confirmed);

        // Step 3.5: read twice. The released deletion goes to step 4, and what is unfinished goes into the new carry as it is.
        var released = new List<Guid>();
        long carryNumber;

        using (var reader = new JournalReader(listing))
        {
            reader.ReadStates();
            reader.IsDamaged.ShouldBeFalse();
            reader.Transactions[Tx(2)].State.ShouldBe(JournalReadState.NotStaged);

            using var carry = JournalCarryWriter.Create(reader);

            while (reader.TryReadLine(out var line, out var status))
            {
                if (status.State is JournalReadState.Committed && line.Kind is JournalSegmentLineKind.Delete)
                    released.Add(line.FileGuid);
                else if (status.State is JournalReadState.NotStaged)
                    carry.Write(line);
            }

            // The group of the deletion could not be moved yet.
            carry.Write(JournalSegmentLine.ReleasedDeletion(released[0]));

            // Step 6: complete, the first ownership check, the move, the second check, and the input.
            carry.Complete();
            s.Session.ConfirmOwnership().ShouldBeTrue();

            carryNumber = carry.Number;
            carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);

            s.Session.ConfirmOwnership().ShouldBeTrue();
            listing.DeleteInput(carry).ShouldBe(0);
        }

        released.ShouldBe([a]);

        // The carry takes the highest number of its input, which is below the segment that the cut made the active one.
        carryNumber.ShouldBe(1);
        next.Number.ShouldBe(2);

        var after = JournalListing.Read(s.Directory);
        after.Input.ShouldBe([JournalFileName.Carry(1), JournalFileName.Segment(2)]);
        after.Leftovers.ShouldBeEmpty();

        var reading = JournalReaderTestHarness.Read(after);
        reading.Lines.ShouldBe([JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.ReleasedDeletion(a), JournalSegmentLine.Staged(Tx(2))]);
        reading.StateOf(Tx(2)).ShouldBe(JournalReadState.Staged);

        s.Session.End(JournalSessionEndReason.LockGivenUp);
    }
}
