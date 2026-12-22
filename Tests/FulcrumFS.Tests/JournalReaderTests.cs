using System.Text;
using FulcrumFS.Journal;
using FulcrumFS.Utilities;
using static FulcrumFS.JournalReaderTestHarness;

namespace FulcrumFS;

// The reader of the journal: the two passes, where a file ends, damage, a reading that does not finish, and the bound on what is held in memory.
[PrefixTestClass]
public sealed class JournalReaderTests
{
    // The smallest buffer, one that no line boundary falls on evenly, sizes around those of a few lines, and the one that is used.
    private static readonly int[] _bufferSizes = [JournalReader.MinBufferSize, 65, 77, 100, 128, 257, JournalReader.DefaultBufferSize];

    [TestMethod]
    public void EveryLine_IsGivenInOrder_WithTheStateThatAllOfTheInputGivesItsTransaction()
    {
        var h = new JournalReaderTestHarness();
        Guid a = NewFile(), b = NewFile(), c = NewFile(), d = NewFile();

        JournalSegmentLine[] lines =
        [
            JournalSegmentLine.Add(Tx(1), a),
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Delete(Tx(1), c),
            JournalSegmentLine.Staged(Tx(1)),
            JournalSegmentLine.Add(Tx(3), d),
            JournalSegmentLine.Committed(Tx(1), Time(5)),
            JournalSegmentLine.RollingBack(Tx(2)),
            JournalSegmentLine.Delete(Tx(4), a),
            JournalSegmentLine.Staged(Tx(4)),
            JournalSegmentLine.Ended(Tx(2)),
        ];

        h.WriteSegment(1, lines);

        foreach (int bufferSize in _bufferSizes)
        {
            var reading = h.Read(bufferSize);

            reading.IsDamaged.ShouldBeFalse();
            reading.DamagedFiles.ShouldBeEmpty();
            reading.Lines.ShouldBe(lines);

            reading.Transactions.Count.ShouldBe(4);
            reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Committed);
            reading.Transactions[Tx(1)].Time.ShouldBe(Time(5));
            reading.StateOf(Tx(2)).ShouldBe(JournalReadState.Ended);
            reading.StateOf(Tx(3)).ShouldBe(JournalReadState.NotStaged);
            reading.StateOf(Tx(4)).ShouldBe(JournalReadState.Staged);

            // Every line comes with what became of its transaction, also the lines that stand before the line that decided it.
            for (int i = 0; i < lines.Length; i++)
                reading.Statuses[i].ShouldBe(reading.Transactions[lines[i].Transaction], $"line {i}");
        }
    }

    [TestMethod]
    public void NoteOfATransaction_ComesWithItsStatus_AndWithEachOfItsLines()
    {
        var h = new JournalReaderTestHarness();
        var lines = GetSeveralTransactions();
        h.WriteSegment(1, lines);

        using var reader = new JournalReader(h.List());

        Should.Throw<InvalidOperationException>(() => reader.SetNote(Tx(1), 1));
        reader.ReadStates();

        var before = reader.Transactions.ToDictionary();
        var notes = new Dictionary<JournalTransactionId, byte>();

        // Noted while the transactions are enumerated, which gives each of them once all the same. The last is left without a note.
        foreach (var (id, status) in reader.Transactions)
        {
            byte note = (byte)notes.Count;

            notes.Add(id, note);
            status.Note.ShouldBe((byte)0);

            if (note > 0)
                reader.SetNote(id, note);
        }

        notes.Keys.ShouldBe(before.Keys);
        reader.Transactions.Keys.ShouldBe(before.Keys);
        Should.Throw<ArgumentException>(() => reader.SetNote(Tx(99), 1));

        foreach (var (id, status) in reader.Transactions)
            status.ShouldBe(before[id].WithNote(notes[id]));

        int count = 0;

        while (reader.TryReadLine(out var line, out var status))
        {
            line.ShouldBe(lines[count++]);
            status.ShouldBe(before[line.Transaction].WithNote(notes[line.Transaction]));
        }

        count.ShouldBe(lines.Length);

        // A reader that has finished its reading goes on answering, and takes a note as well.
        reader.SetNote(Tx(1), 200);
        reader.Transactions[Tx(1)].ShouldBe(before[Tx(1)].WithNote(200));
    }

    [TestMethod]
    public void FileCutAtEveryOffset_IsNeverDamage_AndGivesTheLinesThatAreWhole()
    {
        var h = new JournalReaderTestHarness();
        var lines = GetSeveralTransactions();
        byte[] content = Content(lines);

        var listing = JournalListing.FromFileNames(h.Directory, ["0000000001.log"]);

        // The file is cut back through one handle that stays open, from its full length down to nothing.
        using var file = h.WriteSegment(1, content).OpenStream(FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        for (int length = content.Length; length >= 0; length--)
        {
            file.SetLength(length);
            var whole = GetWholeLines(lines, length);

            foreach (int bufferSize in (int[])[JournalReader.MinBufferSize, JournalReader.DefaultBufferSize])
            {
                var reading = JournalReaderTestHarness.Read(listing, bufferSize);
                string what = $"cut at {length} of {content.Length}, buffer of {bufferSize} bytes";

                reading.IsDamaged.ShouldBeFalse(what);
                reading.Lines.ShouldBe(whole, what);
                reading.Transactions.ShouldBe(Fold(whole), ignoreOrder: true, what);
            }
        }

        // The whole file was among them, and every transaction of it came out differently.
        var states = Fold(lines).Values.Select(s => s.State).ToList();
        states.Distinct().Count().ShouldBe(states.Count);
    }

    [TestMethod]
    public void ZeroBytesToTheEndOfTheFile_AtEveryOffset_AreTheEndAndNotDamage()
    {
        var h = new JournalReaderTestHarness();
        var lines = GetSeveralTransactions();
        byte[] content = Content(lines);

        var listing = JournalListing.FromFileNames(h.Directory, ["0000000001.log"]);

        // The file is cut back through one handle that stays open, from its full length down to nothing, and made longer again at each length,
        // which is how a file system leaves a tail of zero bytes.
        using var file = h.WriteSegment(1, content).OpenStream(FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        for (int length = content.Length; length >= 0; length--)
        {
            var whole = GetWholeLines(lines, length);

            // One zero byte, and more of them than a buffer of the smallest size holds, read through that buffer; and a few, read through a buffer
            // that holds the whole file.
            foreach (var (zeros, bufferSize) in ((int Zeros, int BufferSize)[])[(1, 64), (300, 64), (7, JournalReader.DefaultBufferSize)])
            {
                file.SetLength(length);
                file.SetLength(length + zeros);

                var reading = JournalReaderTestHarness.Read(listing, bufferSize);
                string what = $"{zeros} zero bytes at {length} of {content.Length}, buffer of {bufferSize} bytes";

                reading.IsDamaged.ShouldBeFalse(what);
                reading.Lines.ShouldBe(whole, what);
                reading.Transactions.ShouldBe(Fold(whole), ignoreOrder: true, what);
            }
        }

        // At the last length, which is none, the file was the zero bytes of the last case and nothing else.
        file.Length.ShouldBe(7);
    }

    [TestMethod]
    public void ZeroBytesFollowedByALine_AreDamage_AndTheLinesAroundThemAreUsed()
    {
        var h = new JournalReaderTestHarness();
        var before = JournalSegmentLine.Add(Tx(1), NewFile());
        var after = JournalSegmentLine.Staged(Tx(1));

        foreach (int zeros in (int[])[1, 19, 56, 300])
        {
            // After a whole line, and after a line that was cut short.
            foreach (int cut in (int[])[0, 20])
            {
                h.WriteSegment(1, [.. Content(before), .. Bytes(before).AsSpan(0, cut), .. new byte[zeros], .. Bytes(after)]);

                foreach (int bufferSize in _bufferSizes)
                {
                    var reading = h.Read(bufferSize);
                    string what = $"{zeros} zero bytes after {cut} bytes of a line, buffer of {bufferSize} bytes";

                    reading.IsDamaged.ShouldBeTrue(what);
                    reading.DamagedFiles.ShouldBe([JournalFileName.Segment(1)], what);
                    reading.Lines.ShouldBe([before, after], what);
                    reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Staged, what);
                }
            }
        }
    }

    [TestMethod]
    public void MalformedLineInTheMiddle_IsDamage_AndTheLinesAroundItAreUsed()
    {
        var h = new JournalReaderTestHarness();

        // One with letters in it, so that it is not the same in upper case.
        var file = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

        JournalSegmentLine[] before = [JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.Staged(Tx(1))];
        JournalSegmentLine[] after = [JournalSegmentLine.Committed(Tx(1), Time(3)), JournalSegmentLine.Delete(Tx(2), file)];

        byte[] add = Bytes(JournalSegmentLine.Add(Tx(9), file));
        byte[] staged = Bytes(JournalSegmentLine.Staged(Tx(9)));

        (string What, byte[] Bytes)[] malformed =
        [
            ("text that is no line", "this is not a line\n"u8.ToArray()),
            ("an empty line", "\n"u8.ToArray()),
            ("a kind the journal does not have", [(byte)'K', .. add.AsSpan(1)]),
            ("a line in upper case", Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(add).ToUpperInvariant())),
            ("a line that lost a byte", [.. add.AsSpan(0, 30), .. add.AsSpan(31)]),
            ("a line that gained a byte", [.. add.AsSpan(0, 30), (byte)'0', .. add.AsSpan(30)]),
            ("a line that was cut short and has its line feed", [.. add.AsSpan(0, 30), (byte)'\n']),
            ("a line whose line feed is gone, so that it runs into the next", [.. add.AsSpan(0, add.Length - 1), .. staged]),
            ("a line with a carriage return", [.. staged.AsSpan(0, staged.Length - 1), (byte)'\r', (byte)'\n']),
            ("a second header", [.. JournalSegment.Header]),
            ("a stretch far longer than a buffer", [.. Enumerable.Repeat((byte)'x', 5000), (byte)'\n']),
            ("a stretch that ends where a line would", [.. Enumerable.Repeat((byte)'A', 55), (byte)'\n']),
            ("a line of a transaction ID that is all zeros", "S 0000000000000000\n"u8.ToArray()),
            ("a line with a time that does not exist", "C 0000000000000009 20261311T020004Z\n"u8.ToArray()),
        ];

        foreach (var (what, bytes) in malformed)
        {
            h.WriteSegment(1, [.. Content(before), .. bytes, .. Bytes(after)]);

            foreach (int bufferSize in _bufferSizes)
            {
                var reading = h.Read(bufferSize);
                string where = $"{what}, buffer of {bufferSize} bytes";

                reading.IsDamaged.ShouldBeTrue(where);
                reading.Lines.ShouldBe([.. before, .. after], where);
                reading.Transactions.Count.ShouldBe(2, where);
                reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Committed, where);
                reading.StateOf(Tx(2)).ShouldBe(JournalReadState.NotStaged, where);
            }
        }
    }

    [TestMethod]
    public void DamageInACarryAndInASegment_IsReportedWithTheFilesThatHoldIt_AndEveryOtherLineIsUsed()
    {
        var h = new JournalReaderTestHarness();
        Guid a = NewFile(), b = NewFile();

        // The damage in the carry hides a released deletion and the staging of a transaction.
        h.WriteCarry(
            3,
            [
                .. Content(JournalSegmentLine.Add(Tx(1), a)),
                .. "P 0f8fad5b-d9cb-469f-a165\n"u8,
                .. "S ????????????????\n"u8,
                .. Bytes(JournalSegmentLine.ReleasedDeletion(b)),
            ]);

        h.WriteSegment(4, JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2)));
        h.WriteSegment(5, [.. Content(JournalSegmentLine.Committed(Tx(2), Time(1))), 0, 0, 0, .. Bytes(JournalSegmentLine.Add(Tx(3), a))]);
        h.WriteSegment(6, JournalSegmentLine.RollingBack(Tx(3)));

        foreach (int bufferSize in _bufferSizes)
        {
            var reading = h.Read(bufferSize);

            reading.IsDamaged.ShouldBeTrue();
            reading.DamagedFiles.ShouldBe([JournalFileName.Carry(3), JournalFileName.Segment(5)]);

            reading.Lines.ShouldBe(
            [
                JournalSegmentLine.Add(Tx(1), a),
                JournalSegmentLine.ReleasedDeletion(b),
                JournalSegmentLine.Add(Tx(2), b),
                JournalSegmentLine.Staged(Tx(2)),
                JournalSegmentLine.Committed(Tx(2), Time(1)),
                JournalSegmentLine.Add(Tx(3), a),
                JournalSegmentLine.RollingBack(Tx(3)),
            ]);

            // The states are those of the lines that can be read. What the caller makes of a transaction that they leave unfinished is its own
            // decision: the reader says only that the input holds damage.
            reading.StateOf(Tx(1)).ShouldBe(JournalReadState.NotStaged);
            reading.StateOf(Tx(2)).ShouldBe(JournalReadState.Committed);
            reading.StateOf(Tx(3)).ShouldBe(JournalReadState.RollingBack);
        }
    }

    [TestMethod]
    public void MalformedEndOfAFile_ThatIsNotALineCutShort_IsDamage()
    {
        var h = new JournalReaderTestHarness();
        var line = JournalSegmentLine.Add(Tx(1), NewFile());
        byte[] add = Bytes(line);

        (string What, byte[] Tail)[] tails =
        [
            ("text with no line feed", "xyz"u8.ToArray()),
            ("the start of a line that holds what no line holds", "A 0000000000000001 0f8fad5b!"u8.ToArray()),
            ("a kind the journal does not have", "K 0000000000000001"u8.ToArray()),
            ("a line of its full length whose line feed is not one", [.. add.AsSpan(0, add.Length - 1), (byte)'0']),
            ("more than a line holds, with no line feed", Enumerable.Repeat((byte)'0', 200).ToArray()),
            ("text followed by zero bytes to the end", [.. "xyz"u8, 0, 0, 0, 0]),
            ("a malformed line and then zero bytes to the end", [.. "not a line\n"u8, 0, 0, 0, 0]),
        ];

        foreach (var (what, tail) in tails)
        {
            h.WriteSegment(1, [.. Content(line), .. tail]);

            foreach (int bufferSize in _bufferSizes)
            {
                var reading = h.Read(bufferSize);

                reading.IsDamaged.ShouldBeTrue($"{what}, buffer of {bufferSize} bytes");
                reading.Lines.ShouldBe([line], what);
            }
        }
    }

    [TestMethod]
    public void LineCutShortAndThenZeroBytesToTheEnd_IsTheEndAndNotDamage()
    {
        var h = new JournalReaderTestHarness();
        var line = JournalSegmentLine.Add(Tx(1), NewFile());
        byte[] cutShort = Bytes(JournalSegmentLine.Committed(Tx(1), Time(1)))[..25];

        foreach (int zeros in (int[])[1, 11, 4096])
        {
            h.WriteSegment(1, [.. Content(line), .. cutShort, .. new byte[zeros]]);

            foreach (int bufferSize in _bufferSizes)
            {
                var reading = h.Read(bufferSize);

                reading.IsDamaged.ShouldBeFalse($"{zeros} zero bytes, buffer of {bufferSize} bytes");
                reading.Lines.ShouldBe([line]);
                reading.StateOf(Tx(1)).ShouldBe(JournalReadState.NotStaged);
            }
        }
    }

    [TestMethod]
    public void Header_Incomplete_IsAnEmptyFile_AndAnyOtherHeaderIsDamageWhoseLinesAreUsed()
    {
        var h = new JournalReaderTestHarness();
        JournalSegmentLine[] lines = [JournalSegmentLine.Add(Tx(1), NewFile()), JournalSegmentLine.Staged(Tx(1))];
        byte[] header = [.. JournalSegment.Header];

        // No header at all, and every start of one: an empty file. So is a start of one that is followed by zero bytes to the end.
        for (int length = 0; length < header.Length; length++)
        {
            h.WriteSegment(1, header[..length]);
            var empty = h.Read(JournalReader.MinBufferSize);
            empty.IsDamaged.ShouldBeFalse($"{length} bytes of the header");
            empty.Lines.ShouldBeEmpty();

            h.WriteSegment(1, [.. header.AsSpan(0, length), .. new byte[100]]);
            h.Read(JournalReader.MinBufferSize).IsDamaged.ShouldBeFalse($"{length} bytes of the header and zero bytes");
        }

        // The header alone.
        h.WriteSegment(1, header);
        h.Read().IsDamaged.ShouldBeFalse();
        h.Read().Lines.ShouldBeEmpty();

        (string What, byte[] Content)[] damaged =
        [
            ("no header before the lines", Bytes(lines)),
            ("the header of another version", [.. "FULCRUMFS JOURNAL 2\n"u8, .. Bytes(lines)]),
            ("the header of a record", [.. JournalRecordFormat.Header, .. Bytes(lines)]),
            ("an incomplete header before the lines", [.. header.AsSpan(0, 12), .. Bytes(lines)]),
            ("an incomplete header with a line feed before the lines", [.. header.AsSpan(0, 12), (byte)'\n', .. Bytes(lines)]),
            ("zero bytes where the header is, before the lines", [.. new byte[header.Length], .. Bytes(lines)]),
            ("an incomplete header, zero bytes, and then the lines", [.. header.AsSpan(0, 12), 0, 0, 0, .. Bytes(lines)]),
        ];

        foreach (var (what, content) in damaged)
        {
            h.WriteSegment(1, content);

            foreach (int bufferSize in _bufferSizes)
            {
                var reading = h.Read(bufferSize);
                string where = $"{what}, buffer of {bufferSize} bytes";

                // A line that an incomplete header runs into, with no line feed between them, is not a line.
                List<JournalSegmentLine> expected = what is "an incomplete header before the lines" ? [lines[1]] : [.. lines];

                reading.IsDamaged.ShouldBeTrue(where);
                reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Staged, where);
                reading.Lines.ShouldBe(expected, where);
            }
        }
    }

    [TestMethod]
    public void LinesOfACarry_AreGivenFromACarry_AndAreDamageInASegment()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        JournalSegmentLine[] carried =
        [
            JournalSegmentLine.ReleasedDeletion(file),
            JournalSegmentLine.Add(Tx(1), file),
            JournalSegmentLine.ReportedDeletion(NewFile(), 42),
            JournalSegmentLine.Staged(Tx(1)),
        ];

        h.WriteCarry(3, carried);

        var reading = h.Read();
        reading.IsDamaged.ShouldBeFalse();
        reading.Lines.ShouldBe(carried);

        // A line of no transaction comes with the default status, and is no entry of the first pass.
        reading.Statuses[0].ShouldBe(default);
        reading.Statuses[2].ShouldBe(default);
        reading.Statuses[1].State.ShouldBe(JournalReadState.Staged);
        reading.Transactions.Keys.ShouldBe([Tx(1)]);

        // Nothing appends such a line to a segment, so in a segment it is not a line of the journal.
        h.WriteSegment(4, carried);

        reading = h.Read();
        reading.IsDamaged.ShouldBeTrue();
        reading.DamagedFiles.ShouldBe([JournalFileName.Segment(4)]);
        reading.Lines.ShouldBe([.. carried, carried[1], carried[3]]);
    }

    [TestMethod]
    public void LineOfACarryCutShortAtTheEndOfASegment_IsDamage_AndAtTheEndOfACarryItIsTheEnd()
    {
        var segments = new JournalReaderTestHarness();
        var carries = new JournalReaderTestHarness();

        var line = JournalSegmentLine.Staged(Tx(1));
        Guid file = NewFile();

        var segmentListing = JournalListing.FromFileNames(segments.Directory, ["0000000001.log"]);
        var carryListing = JournalListing.FromFileNames(carries.Directory, ["0000000001.carry"]);

        foreach (byte[] carried in (byte[][])[Bytes(JournalSegmentLine.ReleasedDeletion(file)), Bytes(JournalSegmentLine.ReportedDeletion(file, 42))])
        {
            // Every start of the line, with nothing after it and with zero bytes to the end of the file.
            for (int length = 1; length < carried.Length; length++)
            {
                foreach (int zeros in (int[])[0, length % 7 is 0 ? 100 : 1])
                {
                    byte[] content = [.. Content(line), .. carried.AsSpan(0, length), .. new byte[zeros]];
                    string what = $"{length} bytes of a {(char)carried[0]} line and {zeros} zero bytes";

                    // Nothing appends such a line to a segment, so not even its start is what an append left there.
                    segments.WriteSegment(1, content);

                    var inSegment = JournalReaderTestHarness.Read(segmentListing, JournalReader.MinBufferSize);
                    inSegment.IsDamaged.ShouldBeTrue(what);
                    inSegment.DamagedFiles.ShouldBe([JournalFileName.Segment(1)], what);
                    inSegment.Lines.ShouldBe([line], what);

                    // In a carry it is a last line that was cut short, as any other.
                    carries.WriteCarry(1, content);

                    var inCarry = JournalReaderTestHarness.Read(carryListing, JournalReader.MinBufferSize);
                    inCarry.IsDamaged.ShouldBeFalse(what);
                    inCarry.Lines.ShouldBe([line], what);
                }
            }
        }

        // The start of a line that is appended to a segment is still the end of the segment and not damage.
        segments.WriteSegment(1, [.. Content(line), .. Bytes(JournalSegmentLine.Add(Tx(2), file)).AsSpan(0, 30)]);
        JournalReaderTestHarness.Read(segmentListing).IsDamaged.ShouldBeFalse();
    }

    [TestMethod]
    public void Carry_WithAnIncompleteHeader_IsDamage_WhereSuchASegmentIsEmpty()
    {
        var h = new JournalReaderTestHarness();
        byte[] header = [.. JournalSegment.Header];
        var above = JournalSegmentLine.Staged(Tx(1));

        h.WriteSegment(4, above);

        // No byte at all, every start of the header, and each of them followed by zero bytes to the end of the file.
        for (int length = 0; length < header.Length; length++)
        {
            foreach (int zeros in (int[])[0, 100])
            {
                byte[] content = [.. header.AsSpan(0, length), .. new byte[zeros]];
                string what = $"{length} bytes of the header and {zeros} zero bytes";

                // A carry is flushed before it is moved into place, so no interruption leaves one like this. What it held is not known, and
                // reading it as empty would drop it without a word.
                h.WriteCarry(3, content);

                foreach (int bufferSize in (int[])[JournalReader.MinBufferSize, JournalReader.DefaultBufferSize])
                {
                    var reading = h.Read(bufferSize);

                    reading.IsDamaged.ShouldBeTrue(what);
                    reading.DamagedFiles.ShouldBe([JournalFileName.Carry(3)], what);

                    // The segments above it are read all the same.
                    reading.Lines.ShouldBe([above], what);
                }

                // The same bytes as a segment are a segment that a crash left before its header was written: empty, and not damage.
                h.WriteSegment(5, content);

                var withSegment = h.Read();
                withSegment.DamagedFiles.ShouldBe([JournalFileName.Carry(3)], what);
                withSegment.Lines.ShouldBe([above], what);

                h.Directory.CombineFile("0000000005.log", PathOptions.None).Delete();
            }
        }

        // A carry that is its header and nothing else is a carry that holds nothing.
        h.WriteCarry(3, header);

        var empty = h.Read();
        empty.IsDamaged.ShouldBeFalse();
        empty.Lines.ShouldBe([above]);

        // And a last line of a carry that was cut short is still the end of it, as the plan has it for every file.
        h.WriteCarry(3, [.. header, .. Bytes(above).AsSpan(0, 10)]);
        h.Read().IsDamaged.ShouldBeFalse();
    }

    [TestMethod]
    public void CommitInTheCarry_WhoseTransactionHasOtherLinesInALaterFile_IsNotALateCommit()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        // The commit of transaction 1 is the only line of it in the carry, and its other lines follow in a segment. So it has other lines in the
        // input, and its commit was a state line where none was legal: the later lines decide.
        h.WriteCarry(
            2,
            JournalSegmentLine.Committed(Tx(1), Time(1)),
            JournalSegmentLine.Committed(Tx(2), Time(1)),
            JournalSegmentLine.Committed(Tx(3), Time(1)));

        h.WriteSegment(3, JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.Staged(Tx(1)), JournalSegmentLine.Lost(Tx(2), Time(5)));

        var reading = h.Read();

        reading.IsDamaged.ShouldBeFalse();
        reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Staged);

        // A commit and then a line that says lost reads as lost. A caller that writes such a line for every unfinished transaction of a damaged
        // input must therefore not write one for a late commit, which is finished.
        reading.StateOf(Tx(2)).ShouldBe(JournalReadState.Lost);
        reading.Transactions[Tx(2)].Time.ShouldBe(Time(5));

        reading.StateOf(Tx(3)).ShouldBe(JournalReadState.LateCommit);

        // The commit line itself comes with what all of the input made of its transaction.
        reading.Statuses[0].State.ShouldBe(JournalReadState.Staged);
        reading.Statuses[1].State.ShouldBe(JournalReadState.Lost);
        reading.Statuses[2].State.ShouldBe(JournalReadState.LateCommit);
    }

    [TestMethod]
    public void TransactionSpreadOverTheCarryAndSeveralSegments_HasTheStateOfAllItsLines()
    {
        var h = new JournalReaderTestHarness();
        Guid a = NewFile(), b = NewFile(), c = NewFile();

        JournalSegmentLine[] carry = [JournalSegmentLine.ReleasedDeletion(c), JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), a)];
        JournalSegmentLine[] first = [JournalSegmentLine.Add(Tx(1), b), JournalSegmentLine.Delete(Tx(2), b), JournalSegmentLine.Add(Tx(3), c)];
        JournalSegmentLine[] second = [JournalSegmentLine.Delete(Tx(1), c), JournalSegmentLine.Staged(Tx(1)), JournalSegmentLine.Staged(Tx(3))];
        JournalSegmentLine[] third = [JournalSegmentLine.Committed(Tx(1), Time(9)), JournalSegmentLine.RollingBack(Tx(2))];

        h.WriteCarry(10, carry);
        h.WriteSegment(11, first);
        h.WriteSegment(12, second);
        h.WriteSegment(15, third);

        // Left over, and never read: a segment at the carry's number, an older carry, and a segment below it, with lines that would change everything.
        h.WriteSegment(10, JournalSegmentLine.Lost(Tx(1), Time(1)), JournalSegmentLine.Lost(Tx(2), Time(1)), JournalSegmentLine.Lost(Tx(3), Time(1)));
        h.WriteCarry(8, JournalSegmentLine.RollingBack(Tx(1)), JournalSegmentLine.Add(Tx(4), a));
        h.WriteSegment(9, JournalSegmentLine.RollingBack(Tx(3)));

        foreach (int bufferSize in _bufferSizes)
        {
            var reading = h.Read(bufferSize);

            reading.IsDamaged.ShouldBeFalse();
            reading.Lines.ShouldBe([.. carry, .. first, .. second, .. third]);

            reading.Transactions.Count.ShouldBe(3);
            reading.StateOf(Tx(1)).ShouldBe(JournalReadState.Committed);
            reading.StateOf(Tx(2)).ShouldBe(JournalReadState.RollingBack);
            reading.StateOf(Tx(3)).ShouldBe(JournalReadState.Staged);

            // The add in the carry comes with the state that a line three files later gave its transaction.
            reading.Statuses[1].State.ShouldBe(JournalReadState.Committed);
            reading.Statuses[1].Time.ShouldBe(Time(9));
            reading.Statuses[2].State.ShouldBe(JournalReadState.RollingBack);
        }
    }

    [TestMethod]
    public void StateLines_AreTakenInTheOrderOfTheFiles_TheCarryFirstAndThenTheSegmentsByNumber()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        // Lost in one segment and committed in a later one: committed. Segment 100 is read after segment 20, whatever the order of a listing.
        h.WriteCarry(5, JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.Staged(Tx(1)));
        h.WriteSegment(20, JournalSegmentLine.Lost(Tx(1), Time(1)));
        h.WriteSegment(100, JournalSegmentLine.Committed(Tx(1), Time(2)));

        var committed = h.Read().Transactions[Tx(1)];
        committed.State.ShouldBe(JournalReadState.Committed);
        committed.WasLost.ShouldBeTrue();
        committed.Time.ShouldBe(Time(2));

        // The same lines the other way round: the commit of a transaction that is staged stands, and the line that says it is lost is no legal change.
        h.WriteSegment(20, JournalSegmentLine.Committed(Tx(1), Time(2)));
        h.WriteSegment(100, JournalSegmentLine.Lost(Tx(1), Time(1)));

        committed = h.Read().Transactions[Tx(1)];
        committed.State.ShouldBe(JournalReadState.Committed);
        committed.WasLost.ShouldBeFalse();

        // A state line in the carry counts before one in any segment.
        h.WriteCarry(5, JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.RollingBack(Tx(1)));
        h.Read().StateOf(Tx(1)).ShouldBe(JournalReadState.RollingBack);
    }

    [TestMethod]
    public void CommitOfATransactionWithNoOtherLineInTheInput_IsALateCommit()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        var late = JournalSegmentLine.Committed(Tx(1), Time(4));

        h.WriteCarry(2, JournalSegmentLine.Add(Tx(2), file), JournalSegmentLine.Staged(Tx(2)));
        h.WriteSegment(3, late, JournalSegmentLine.Committed(Tx(2), Time(5)));

        // The lines of transaction 1 were in a segment that an earlier carry was written from. They are left over, and are not in the input.
        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.Staged(Tx(1)), JournalSegmentLine.Lost(Tx(1), Time(1)));

        var reading = h.Read();

        reading.IsDamaged.ShouldBeFalse();
        reading.StateOf(Tx(1)).ShouldBe(JournalReadState.LateCommit);
        reading.Transactions[Tx(1)].Time.ShouldBe(Time(4));
        reading.StateOf(Tx(2)).ShouldBe(JournalReadState.Committed);

        // The second pass gives the line itself, so that a run can copy it into its carry.
        reading.Lines[2].ShouldBe(late);
        reading.Statuses[2].State.ShouldBe(JournalReadState.LateCommit);
    }

    [TestMethod]
    public void InputFileThatIsGone_FailsTheReading_InEitherPass()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(1, JournalSegmentLine.Add(Tx(1), NewFile()));
        var segment = h.WriteSegment(2, JournalSegmentLine.Staged(Tx(1)));

        // Gone between the listing and the first pass.
        var listing = h.List();
        segment.Delete();

        using (var reader = new JournalReader(listing))
        {
            Should.Throw<FileNotFoundException>(reader.ReadStates);

            // Nothing is decided from a reading that did not finish.
            ShouldAnswerNothing(reader);
        }

        // Gone between the two passes.
        segment = h.WriteSegment(2, JournalSegmentLine.Staged(Tx(1)));

        using (var reader = new JournalReader(h.List()))
        {
            reader.ReadStates();
            reader.TryReadLine(out _, out _).ShouldBeTrue();
            segment.Delete();

            // Until here the reader answered from its first pass, which had finished.
            reader.HasReadStates.ShouldBeTrue();
            reader.IsCompleted.ShouldBeFalse();
            reader.Transactions.Count.ShouldBe(1);

            Should.Throw<FileNotFoundException>(() => reader.TryReadLine(out _, out _));

            // The second pass failed, so what the first pass found is not to be used either, and the reader no longer gives it.
            ShouldAnswerNothing(reader);
        }
    }

    [TestMethod]
    public void ReaderThatIsDisposedBeforeItsSecondPassHasGivenItsLastLine_AnswersNothing()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(1, JournalSegmentLine.Add(Tx(1), NewFile()));
        h.WriteSegment(2, JournalSegmentLine.Staged(Tx(1)));

        // Before any pass, after the first pass, and in the middle of the second: the files that the second pass did not go through were not
        // compared with what the first pass found of them.
        for (int linesRead = -1; linesRead <= 2; linesRead++)
        {
            var reader = new JournalReader(h.List());

            if (linesRead >= 0)
                reader.ReadStates();

            for (int i = 0; i < linesRead; i++)
                reader.TryReadLine(out _, out _).ShouldBeTrue();

            reader.IsCompleted.ShouldBeFalse();
            reader.Dispose();

            ShouldAnswerNothing(reader);
            Should.Throw<InvalidOperationException>(reader.ReadStates);
        }

        // One that has given its last line has finished, and goes on answering once it is disposed.
        var finished = new JournalReader(h.List());
        finished.ReadStates();

        finished.TryReadLine(out _, out _).ShouldBeTrue();
        finished.TryReadLine(out _, out _).ShouldBeTrue();
        finished.IsCompleted.ShouldBeFalse();
        finished.TryReadLine(out _, out _).ShouldBeFalse();
        finished.IsCompleted.ShouldBeTrue();

        finished.Dispose();

        finished.IsCompleted.ShouldBeTrue();
        finished.HasReadStates.ShouldBeTrue();
        finished.IsDamaged.ShouldBeFalse();
        finished.LineCount.ShouldBe(2);
        finished.Transactions[Tx(1)].State.ShouldBe(JournalReadState.Staged);
        finished.TryReadLine(out _, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void InputFileThatCannotBeRead_FailsTheReading_UntilItCanBe()
    {
        var h = new JournalReaderTestHarness();
        h.WriteCarry(1, JournalSegmentLine.Add(Tx(1), NewFile()));
        var segment = h.WriteSegment(2, JournalSegmentLine.Staged(Tx(1)));

        // A scanner holds the segment without sharing reads.
        using (segment.OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var reader = new JournalReader(h.List());

            Should.Throw<IOException>(reader.ReadStates);
            reader.HasReadStates.ShouldBeFalse();
        }

        using (var reader = new JournalReader(h.List()))
        {
            reader.ReadStates();

            using (segment.OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // The carry is read, and then the segment cannot be opened for the second pass.
                reader.TryReadLine(out _, out _).ShouldBeTrue();
                Should.Throw<IOException>(() => reader.TryReadLine(out _, out _));
            }
        }

        h.Read().StateOf(Tx(1)).ShouldBe(JournalReadState.Staged);
    }

    [TestMethod]
    public void InputFileThatIsNotInTheSecondPassWhatItWasInTheFirst_FailsTheReading()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        JournalSegmentLine[] lines = [JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.Delete(Tx(1), file), JournalSegmentLine.Staged(Tx(1))];
        byte[] content = Content(lines);

        (string What, byte[] Changed)[] changes =
        [
            ("shorter, in the middle of a line", content[..^30]),
            ("shorter by a line", content[..^JournalSegmentFormat.StateLineLength]),
            ("empty", []),
            ("of the same length, with a line that is no longer one", [.. content.AsSpan(0, 25), (byte)'!', .. content.AsSpan(26)]),
            ("of the same length, with a line of a transaction that was not there", [.. content.AsSpan(0, 22), (byte)'7', .. content.AsSpan(23)]),
        ];

        foreach (var (what, changed) in changes)
        {
            var segment = h.WriteSegment(1, content);

            using var reader = new JournalReader(h.List(), JournalReader.MinBufferSize);
            reader.ReadStates();

            File.WriteAllBytes(segment.PathExport, changed);

            Should.Throw<IOException>(
                () =>
                {
                    while (reader.TryReadLine(out _, out _))
                    {
                    }
                },
                what);
        }
    }

    [TestMethod]
    public void SecondPass_ReadsNoFurtherThanTheFirst_WhenASegmentGrowsBetweenTheTwo()
    {
        var h = new JournalReaderTestHarness();
        Guid file = NewFile();

        JournalSegmentLine[] lines = [JournalSegmentLine.Add(Tx(1), file), JournalSegmentLine.Staged(Tx(1)), JournalSegmentLine.Add(Tx(2), file)];
        JournalSegmentLine[] appended = [JournalSegmentLine.Committed(Tx(1), Time(1)), JournalSegmentLine.Staged(Tx(2)), JournalSegmentLine.Add(Tx(3), file)];

        // Whole lines, and a line of which only a part was in the file when its length was fixed.
        foreach (int cut in (int[])[0, 20])
        {
            foreach (int bufferSize in _bufferSizes)
            {
                // The segment is one that its writer still appends to, as an instance that has lost the lock does.
                using var segment = JournalSegment.Create(h.Directory, h.List().NextSegmentNumber);

                byte[] first = [.. Bytes(lines), .. Bytes(appended).AsSpan(0, cut)];
                RandomAccess.Write(segment.Handle, first, segment.Length);

                using var reader = new JournalReader(h.List(), bufferSize);
                reader.ReadStates();

                RandomAccess.Write(segment.Handle, Bytes(appended).AsSpan(cut), segment.Length + first.Length);

                var read = new List<JournalSegmentLine>();

                while (reader.TryReadLine(out var line, out var status))
                {
                    read.Add(line);
                    status.ShouldBe(reader.Transactions[line.Transaction]);
                }

                string what = $"{cut} bytes of the next line, buffer of {bufferSize} bytes";

                read.ShouldBe([.. lines], what);
                reader.IsDamaged.ShouldBeFalse(what);
                reader.Length.ShouldBe(JournalSegment.Header.Length + first.Length, what);
                reader.Transactions.Count.ShouldBe(2, what);
                reader.Transactions[Tx(1)].State.ShouldBe(JournalReadState.Staged, what);
                reader.Transactions[Tx(2)].State.ShouldBe(JournalReadState.NotStaged, what);

                // A reading that begins now reads all of it.
                var later = h.Read(bufferSize);
                later.Lines.ShouldBe([.. lines, .. appended], what);
                later.StateOf(Tx(1)).ShouldBe(JournalReadState.Committed, what);

                segment.Dispose();
                segment.File.Delete();
            }
        }
    }

    [TestMethod]
    public void Reader_NeverKeepsTheWriterOfASegmentFromAppendingFlushingOrRemovingIt()
    {
        var h = new JournalReaderTestHarness();
        var line = JournalSegmentLine.Add(Tx(1), NewFile());

        using var segment = JournalSegment.Create(h.Directory, 1);
        RandomAccess.Write(segment.Handle, Bytes(line), segment.Length);

        using var reader = new JournalReader(h.List());
        reader.ReadStates();
        reader.TryReadLine(out var read, out _).ShouldBeTrue();
        read.ShouldBe(line);

        // The reader has the segment open here, in the middle of its second pass.
        RandomAccess.Write(segment.Handle, Bytes(line), segment.Length + JournalSegmentFormat.FileLineLength);
        DurableIO.FlushFile(segment.Handle, segment.File);
        segment.File.TryDelete().Status.ShouldBeOneOf(FileDeleteStatus.Deleted, FileDeleteStatus.DeletePending);

        reader.TryReadLine(out _, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void Reader_IsUsedInItsOrder()
    {
        var h = new JournalReaderTestHarness();
        h.WriteSegment(1, JournalSegmentLine.Staged(Tx(1)));

        Should.Throw<ArgumentOutOfRangeException>(() => new JournalReader(h.List(), JournalReader.MinBufferSize - 1));

        var reader = new JournalReader(h.List());

        reader.HasReadStates.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => reader.TryReadLine(out _, out _));
        Should.Throw<InvalidOperationException>(() => reader.IsDamaged);
        Should.Throw<InvalidOperationException>(() => reader.LineCount);
        Should.Throw<InvalidOperationException>(() => reader.Length);
        Should.Throw<InvalidOperationException>(() => reader.GetDamagedFiles());

        reader.ReadStates();
        reader.HasReadStates.ShouldBeTrue();
        reader.LineCount.ShouldBe(1);
        reader.Length.ShouldBe(JournalSegment.Header.Length + JournalSegmentFormat.StateLineLength);
        Should.Throw<InvalidOperationException>(reader.ReadStates);

        // The reading is complete when the second pass has said that it has no more lines, and not when it has given the last one.
        reader.IsCompleted.ShouldBeFalse();
        reader.TryReadLine(out _, out _).ShouldBeTrue();
        reader.IsCompleted.ShouldBeFalse();
        reader.TryReadLine(out _, out _).ShouldBeFalse();
        reader.IsCompleted.ShouldBeTrue();
        reader.TryReadLine(out _, out _).ShouldBeFalse();

        // What a reading that finished found stays known once the reader is disposed.
        reader.Dispose();
        reader.Dispose();
        reader.IsCompleted.ShouldBeTrue();
        reader.IsDamaged.ShouldBeFalse();
        reader.Transactions[Tx(1)].State.ShouldBe(JournalReadState.Staged);
        reader.TryReadLine(out _, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void LargeInput_IsReadInBothPasses()
    {
        const int Transactions = 1000;
        const int LinesPerTransaction = 300;

        var h = new JournalReaderTestHarness();

        // 300,000 lines, in a carry and two segments: about 16 MB. Every transaction has its lines in all three, and its state line in the last.
        var files = new List<Guid>();

        for (int i = 0; i < 64; i++)
            files.Add(NewFile());

        Span<byte> buffer = stackalloc byte[JournalSegmentFormat.MaxLineLength];
        long expectedHash = 0;
        long inputLength = 0;

        for (int part = 0; part < 3; part++)
        {
            var name = part is 0 ? JournalFileName.Carry(1) : JournalFileName.Segment(1 + part);

            using var content = name.GetFile(h.Directory).OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024);
            content.Write(JournalSegment.Header);

            for (int index = 0; index < LinesPerTransaction / 3; index++)
            {
                for (int tx = 1; tx <= Transactions; tx++)
                {
                    bool isStateLine = part is 2 && index == (LinesPerTransaction / 3) - 1;

                    var file = files[(tx + index) % files.Count];

                    var line = isStateLine
                        ? JournalSegmentLine.Staged(Tx(tx))
                        : (index % 2 is 0 ? JournalSegmentLine.Add(Tx(tx), file) : JournalSegmentLine.Delete(Tx(tx), file));

                    content.Write(buffer[..JournalSegmentFormat.Write(buffer, line)]);
                    expectedHash = Mix(expectedHash, line);
                }
            }

            inputLength += content.Length;
        }

        inputLength.ShouldBeGreaterThan(16_000_000);

        var listing = h.List();
        long hash = 0;
        long lineCount = 0;
        long notStaged = 0;

        using (var reader = new JournalReader(listing))
        {
            reader.ReadStates();

            while (reader.TryReadLine(out var line, out var status))
            {
                hash = Mix(hash, line);
                lineCount++;

                if (status.State is not JournalReadState.Staged)
                    notStaged++;
            }

            reader.IsDamaged.ShouldBeFalse();
            reader.Length.ShouldBe(inputLength);
            reader.LineCount.ShouldBe(Transactions * LinesPerTransaction);
            reader.Transactions.Count.ShouldBe(Transactions);
        }

        lineCount.ShouldBe(Transactions * LinesPerTransaction);
        hash.ShouldBe(expectedHash);

        // Every line came with the state that the last line of its transaction gave it, at the very end of the input.
        notStaged.ShouldBe(0);
    }

    // A segment of several transactions that come out differently, with a line of every kind that is appended to a segment, and with the lines of
    // the transactions mixed as concurrent transactions mix them.
    private static JournalSegmentLine[] GetSeveralTransactions()
    {
        Guid a = NewFile(), b = NewFile();

        return
        [
            JournalSegmentLine.Add(Tx(1), a),
            JournalSegmentLine.Delete(Tx(2), b),
            JournalSegmentLine.Staged(Tx(1)),
            JournalSegmentLine.Add(Tx(3), b),
            JournalSegmentLine.Committed(Tx(1), Time(1)),
            JournalSegmentLine.RollingBack(Tx(3)),
            JournalSegmentLine.Staged(Tx(2)),
            JournalSegmentLine.Add(Tx(4), a),
            JournalSegmentLine.Ended(Tx(3)),
            JournalSegmentLine.Lost(Tx(2), Time(2)),
            JournalSegmentLine.Staged(Tx(4)),
            JournalSegmentLine.RolledBackAfterReport(Tx(4), Time(3)),
            JournalSegmentLine.Committed(Tx(5), Time(4)),
        ];
    }

    // A reader whose reading did not finish says so, and every member that answers from the reading refuses.
    private static void ShouldAnswerNothing(JournalReader reader)
    {
        reader.HasReadStates.ShouldBeFalse();
        reader.IsCompleted.ShouldBeFalse();

        Should.Throw<InvalidOperationException>(() => reader.IsDamaged);
        Should.Throw<InvalidOperationException>(() => reader.LineCount);
        Should.Throw<InvalidOperationException>(() => reader.Length);
        Should.Throw<InvalidOperationException>(() => reader.Transactions);
        Should.Throw<InvalidOperationException>(() => reader.SetNote(Tx(1), 1));
        Should.Throw<InvalidOperationException>(() => reader.GetDamagedFiles());
        Should.Throw<InvalidOperationException>(() => reader.TryReadLine(out _, out _));
    }

    // The lines that are whole in the first bytes of a segment that holds the lines.
    private static List<JournalSegmentLine> GetWholeLines(JournalSegmentLine[] lines, int length)
    {
        var whole = new List<JournalSegmentLine>();
        int end = JournalSegment.Header.Length;

        foreach (var line in lines)
        {
            end += JournalSegmentFormat.GetLineLength(line.Kind);

            if (end > length)
                break;

            whole.Add(line);
        }

        return whole;
    }

    // An order-sensitive hash of lines, made with plain arithmetic so that it allocates nothing.
    private static long Mix(long hash, in JournalSegmentLine line) => (hash * 31) + line.GetHashCode();
}
