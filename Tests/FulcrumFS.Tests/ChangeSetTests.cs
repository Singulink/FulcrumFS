using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class ChangeSetTests
{
    private const string HeaderText =
        "FULCRUMFS CHANGE SET 1\n" +
        $"id {BackupTestSupport.IdText}\n" +
        "seq 0000000042\n" +
        $"previous 0000000041 {BackupTestSupport.PreviousIdText}\n" +
        "read-from 2026-11-11T01:59:51Z\n" +
        "read-to 2026-11-11T01:59:58Z\n" +
        "sealed-at 2026-11-11T02:00:00Z\n" +
        "time-validated yes reference-source\n";

    private static readonly ChangeSetHeader _header = new(BackupTestSupport.Reference, BackupTestSupport.Previous, BackupTestSupport.Times);

    // One of each kind, and a file that has V lines beside its own.
    private static readonly ChangeSetLine[] _lines =
    [
        ChangeSetLine.Added(BackupTestSupport.MakeFile(0x0001, 9)),
        ChangeSetLine.Indeterminate(BackupTestSupport.MakeFile(0x0002, 1)),
        ChangeSetLine.Resolved(BackupTestSupport.MakeFile(0x0002, 2)),
        ChangeSetLine.Deleted(BackupTestSupport.MakeFile(0x00ff, 0)),
        ChangeSetLine.VariantChanged(BackupTestSupport.MakeFile(0x00ff, 0), "large"),
        ChangeSetLine.VariantChanged(BackupTestSupport.MakeFile(0x00ff, 0), "thumb"),
        ChangeSetLine.VariantChanged(BackupTestSupport.MakeFile(0xffff, uint.MaxValue), "a"),
    ];

    [TestMethod]
    public void Write_GivesTheTextOfTheFormat()
    {
        const string body = HeaderText +
            "T 00000009-0001-7000-8000-000000000000\n" +
            "I 00000001-0002-7000-8000-000000000000\n" +
            "R 00000002-0002-7000-8000-000000000000\n" +
            "D 00000000-00ff-7000-8000-000000000000\n" +
            "V 00000000-00ff-7000-8000-000000000000 large\n" +
            "V 00000000-00ff-7000-8000-000000000000 thumb\n" +
            "V ffffffff-ffff-7000-8000-000000000000 a\n";

        Encoding.ASCII.GetString(Write(_header, _lines)).ShouldBe(Encoding.ASCII.GetString(BackupTestSupport.WithTrailer(body, 7)));
    }

    [TestMethod]
    public void RoundTrip_EveryKindOfHeader()
    {
        var smallest = new ChangeSetReference(1, Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var largest = new ChangeSetReference(9_999_999_999, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        var firstTime = new BackupRunTimes(DateTime.SpecifyKind(default, DateTimeKind.Utc), DateTime.SpecifyKind(default, DateTimeKind.Utc),
            DateTime.SpecifyKind(default, DateTimeKind.Utc), null);
        var last = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        ChangeSetHeader[] headers =
        [
            _header,
            new(smallest, null, firstTime),
            new(largest, new ChangeSetReference(9_999_999_998, smallest.Id), new BackupRunTimes(last, last, last, BackupTimeValidation.SystemClock)),
        ];

        foreach (var header in headers)
        {
            var (read, lines) = Read(Write(header, _lines));
            read.ShouldBe(header);
            lines.ShouldBe(_lines);
        }
    }

    [TestMethod]
    public void RoundTrip_NoLines()
    {
        byte[] content = Write(_header, []);

        Encoding.ASCII.GetString(content).ShouldBe(HeaderText + $"END 0 {Utilities.Crc32C.Compute(Encoding.ASCII.GetBytes(HeaderText)):x8}\n");
        Read(content).Lines.ShouldBeEmpty();
    }

    [TestMethod]
    public void RoundTrip_LongestVariantId()
    {
        ChangeSetLine[] lines = [ChangeSetLine.VariantChanged(BackupTestSupport.MakeFile(1), new string('v', TouchMarker.MaxVariantIdLength))];

        Read(Write(_header, lines)).Lines.ShouldBe(lines);
        Should.Throw<ArgumentException>(() => ChangeSetLine.VariantChanged(BackupTestSupport.MakeFile(1), new string('v', TouchMarker.MaxVariantIdLength + 1)));
    }

    [TestMethod]
    public void Read_InPiecesOfAnySize_GivesTheSame()
    {
        // Enough for several buffers of the smallest size, and lines whose lengths let their ends fall anywhere in them.
        ChangeSetLine[] lines = [.. Enumerable.Range(0, 300).Select(i => i % 3 is 0
            ? ChangeSetLine.VariantChanged(BackupTestSupport.MakeFile((ushort)i), new string('v', 1 + (i % 100)))
            : ChangeSetLine.Added(BackupTestSupport.MakeFile((ushort)i))),];

        byte[] content = Write(_header, lines, BackupLineFormat.MinBufferSize);
        content.ShouldBe(Write(_header, lines));

        foreach (int pieceLength in (int[])[1, 2, 7, 38, 39, 40, 511, 512, 513, 5000])
        {
            foreach (int bufferSize in (int[])[BackupLineFormat.MinBufferSize, BackupLineFormat.MinBufferSize + 1, 4096])
            {
                using var reader = ChangeSetReader.Open(new BackupTestSupport.PieceStream(content, pieceLength), bufferSize);
                ReadLines(reader).SequenceEqual(lines).ShouldBeTrue($"pieces of {pieceLength} and a buffer of {bufferSize} bytes");
                reader.IsCompleted.ShouldBeTrue();
                reader.LineCount.ShouldBe(lines.Length);
            }
        }
    }

    [TestMethod]
    public void LargeChangeSet_IsWrittenAndReadOneLineAtATimeFromAFile()
    {
        const int Count = 400_000;
        var file = DirectoryPath.GetAppBase().CombineFile($"ChangeSet_{Guid.NewGuid():N}.changes", PathOptions.None);

        try
        {
            using (var stream = file.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0))
            using (var writer = new ChangeSetWriter(stream, _header, BackupLineFormat.MinBufferSize))
            {
                for (int i = 0; i < Count; i++)
                    writer.Write(MakeLine(i));

                writer.Complete();
            }

            file.Length.ShouldBeGreaterThan(Count * 39);

            using (var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0))
            using (var reader = ChangeSetReader.Open(stream, BackupLineFormat.MinBufferSize))
            {
                reader.Verify();
                int index = 0;

                while (reader.TryRead(out var line))
                {
                    if (line != MakeLine(index))
                        line.ShouldBe(MakeLine(index), $"line {index}");

                    index++;
                }

                index.ShouldBe(Count);
            }
        }
        finally
        {
            file.Delete();
        }

        // Eight files in a shard, in ascending order.
        static ChangeSetLine MakeLine(int i) => ChangeSetLine.Deleted(BackupTestSupport.MakeFile((ushort)(i / 8), (uint)i));
    }

    [TestMethod]
    public void AnyByteChangedOrLeftOut_IsRefused()
    {
        byte[] content = Write(_header, _lines);

        for (int i = 0; i < content.Length; i++)
        {
            foreach (byte change in (byte[])[1, 2, 0x20, 0x80])
            {
                byte[] changed = [.. content];
                changed[i] ^= change;
                AssertRefused(changed, $"byte {i} changed by {change:x2}");
            }

            AssertRefused([.. content[..i], .. content[(i + 1)..]], $"byte {i} left out");
            AssertRefused(content[..i], $"cut off at {i}");
        }

        static void AssertRefused(byte[] content, string what)
        {
            try
            {
                Read(content);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                return;
            }

            throw new ShouldAssertException($"The change set was read: {what}.");
        }
    }

    [TestMethod]
    [DataRow("X 00000009-0001-7000-8000-000000000000\n", "kind")]
    [DataRow("Z 00000009-0001-7000-8000-000000000000 a\n", "kind")]
    [DataRow("A 0000000042 00000009-0001-7000-8000-000000000000 5\n", "kind")]
    [DataRow("\n", "not a line")]
    [DataRow("T\n", "not a line")]
    [DataRow("T 00000009-0001-7000-8000-000000000000\r\n", "not a line")]
    [DataRow("T 00000009-0001-7000-8000-000000000000 \n", "not a line")]
    [DataRow("T 00000009-0001-7000-8000-000000000000 thumb\n", "not a line")]
    [DataRow("T  00000009-0001-7000-8000-000000000000\n", "not a line")]
    [DataRow("t 00000009-0001-7000-8000-000000000000\n", "not a line")]
    [DataRow("T 0000000A-0001-7000-8000-000000000000\n", "not a line")]
    [DataRow("T 00000009-0001-1000-8000-000000000000\n", "not a line")]
    [DataRow("T 00000009000170008000000000000000\n", "not a line")]
    [DataRow("V 00000009-0001-7000-8000-000000000000\n", "not a line")]
    [DataRow("V 00000009-0001-7000-8000-000000000000 \n", "not a line")]
    [DataRow("V 00000009-0001-7000-8000-000000000000 Thumb\n", "not a line")]
    [DataRow("V 00000009-0001-7000-8000-000000000000 th umb\n", "not a line")]
    [DataRow("V 00000009-0001-7000-8000-000000000000 th\u00FCmb\n", "not a line")]
    [DataRow("# comment\n", "not a line")]
    [DataRow("bytes 5\n", "not a line")]
    public void Read_LineItDoesNotKnow_IsRefusedAndNamed(string line, string problem)
    {
        var ex = Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer(HeaderText + line, 1)));

        ex.Message.ShouldStartWith("Line 9 ('");
        ex.Message.ShouldContain(problem);
    }

    [TestMethod]
    public void Order_IsByShardThenFileThenVariant()
    {
        ChangeSetLine[] shuffled = [.. _lines];
        new Random(3).Shuffle(shuffled);
        shuffled.Order().ShouldBe(_lines);

        // By the paths of the groups, whatever the files are.
        var madeFiles = Enumerable.Range(0, 1000).Select(i => BackupTestSupport.MakeFile((ushort)(i * 7919), (uint)(i * 104729)));
        Guid[] files = [.. madeFiles, .. Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid())];
        string[] expected = [.. files.Select(GetPath).Order(StringComparer.Ordinal)];
        files.Order(Comparer<Guid>.Create(BackupFileOrder.Compare)).Select(GetPath).ShouldBe(expected);

        static string GetPath(Guid file) => new FileId(file).RelativeDirectory.PathDisplay.Replace('\\', '/');
    }

    [TestMethod]
    public void LinesOutOfOrder_AreRefusedByTheReaderAndTheWriter()
    {
        var file = BackupTestSupport.MakeFile(5, 5);

        ChangeSetLine[][] pairs =
        [
            // An earlier shard with a later ID, an earlier ID in a shard, and the same line twice.
            [ChangeSetLine.Added(BackupTestSupport.MakeFile(2, 1)), ChangeSetLine.Added(BackupTestSupport.MakeFile(1, 2))],
            [ChangeSetLine.Added(BackupTestSupport.MakeFile(1, 2)), ChangeSetLine.Added(BackupTestSupport.MakeFile(1, 1))],
            [ChangeSetLine.Added(file), ChangeSetLine.Added(file)],

            // Two lines of one file that are not of a variant, in either order of their letters.
            [ChangeSetLine.Deleted(file), ChangeSetLine.Added(file)],
            [ChangeSetLine.Added(file), ChangeSetLine.Deleted(file)],

            // Variants out of order, twice, and before the line of their file.
            [ChangeSetLine.VariantChanged(file, "b"), ChangeSetLine.VariantChanged(file, "a")],
            [ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "a")],
            [ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.Deleted(file)],
        ];

        foreach (var pair in pairs)
        {
            string what = $"{pair[0]}, {pair[1]}";
            var ex = Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer($"{HeaderText}{pair[0]}\n{pair[1]}\n", 2)), what);
            ex.Message.ShouldStartWith("Line 10 ('");
            ex.Message.ShouldContain("order");

            using var stream = new MemoryStream();
            using var writer = new ChangeSetWriter(stream, _header);
            writer.Write(pair[0]);
            Should.Throw<ArgumentException>(() => writer.Write(pair[1]), what);

            // The line was not written, and the writer goes on.
            writer.LineCount.ShouldBe(1);
            writer.Complete();
            Read(stream.ToArray()).Lines.ShouldBe([pair[0]]);
        }
    }

    [TestMethod]
    [DataRow("END 0 00000000\n")]
    [DataRow("END 2 {crc}\n")]
    [DataRow("END 01 {crc}\n")]
    [DataRow("END 1 {CRC}\n")]
    [DataRow("END 1\n")]
    [DataRow("END \n")]
    [DataRow("END 1 {crc} \n")]
    [DataRow("END 1 {crc}\r\n")]
    [DataRow("END 1 {crc}\n\n")]
    [DataRow("END 1 {crc}\nEND 1 {crc}\n")]
    [DataRow("END 1 {crc}")]
    [DataRow("")]
    public void Read_TrailerThatDoesNotMatch_IsRefused(string trailer)
    {
        // A checksum with a letter in it, so that its upper case is not the same.
        string content = HeaderText + "T 00000009-0001-7000-8000-000000000000\n";
        string crc = Utilities.Crc32C.Compute(Encoding.ASCII.GetBytes(content)).ToString("x8");
        crc.ShouldNotBe(crc.ToUpperInvariant());

        Read(Encoding.ASCII.GetBytes(content + $"END 1 {crc}\n")).Lines.Count.ShouldBe(1);

        trailer = trailer.Replace("{crc}", crc, StringComparison.Ordinal).Replace("{CRC}", crc.ToUpperInvariant(), StringComparison.Ordinal);
        Should.Throw<InvalidDataException>(() => Read(Encoding.ASCII.GetBytes(content + trailer)));
    }

    [TestMethod]
    [DataRow("id ", "id 00000000-0000-0000-0000-000000000000")]
    [DataRow("id ", "id 7C1E0A52-3F5B-4A86-9D0E-2B6C8F1A4E73")]
    [DataRow("id ", "")]
    [DataRow("seq ", "seq 42")]
    [DataRow("seq ", "seq 0000000000")]
    [DataRow("seq ", "seq 00000000042")]
    [DataRow("seq ", "run 0000000042")]
    [DataRow("previous ", "previous")]
    [DataRow("previous ", "previous None")]
    [DataRow("previous ", "previous 0000000041")]
    [DataRow("previous ", "previous 0000000042 5b0d93c4-8e17-4f2a-b6d3-90c1e7a2f458")]
    [DataRow("previous ", "previous 0000000043 5b0d93c4-8e17-4f2a-b6d3-90c1e7a2f458")]
    [DataRow("read-from ", "read-from 2026-11-11T01:59:59Z")]
    [DataRow("read-from ", "read-from 2026-11-11T01:59:51")]
    [DataRow("read-from ", "read-from 2026-11-11T01:59:51.0Z")]
    [DataRow("read-from ", "read-from 2026-02-30T01:59:51Z")]
    [DataRow("read-to ", "read-to 2026-11-11T02:00:01Z")]
    [DataRow("sealed-at ", "sealed-at 2026-11-11 02:00:00Z")]
    [DataRow("time-validated ", "time-validated yes")]
    [DataRow("time-validated ", "time-validated no reference-source")]
    [DataRow("time-validated ", "time-validated reference-source")]
    [DataRow("time-validated ", "time-validated yes ntp")]
    [DataRow("time-validated ", "time-validated yes sundial")]
    public void Read_HeaderThatIsNotAsWritten_IsRefused(string name, string replacement)
    {
        string[] lines = HeaderText.Split('\n');
        int index = Array.FindIndex(lines, l => l.StartsWith(name, StringComparison.Ordinal));
        lines[index] = replacement;

        Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer(string.Join('\n', lines), 0))).Message.ShouldStartWith("Line ");
    }

    [TestMethod]
    public void Read_AnotherFileOrVersion_IsRefused()
    {
        string rest = HeaderText[HeaderText.IndexOf('\n')..];

        foreach (string title in (string[])[string.Empty, "FULCRUMFS CHANGE SET", "FULCRUMFS CHANGE SET ", "FULCRUMFS CHANGE SET 0", "FULCRUMFS CHANGE SET 01",
            "FULCRUMFS CHANGE SET x", "FULCRUMFS CHANGE SETS 1", "FULCRUMFS MANIFEST 1", "\uFEFFFULCRUMFS CHANGE SET 1",])
        {
            Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(title + rest)), title).Message.ShouldBe("The file is not a change set.");
        }

        Should.Throw<NotSupportedException>(() => Read(Encoding.ASCII.GetBytes("FULCRUMFS CHANGE SET 2\nanything"))).Message.ShouldContain("version 2");
        Should.Throw<InvalidDataException>(() => Read([]));
        Should.Throw<InvalidDataException>(() => Read(new byte[10_000]));
        Should.Throw<InvalidDataException>(() => Read(Encoding.ASCII.GetBytes(HeaderText + new string('T', 10_000) + "\n"))).Message.ShouldContain("longer");
    }

    [TestMethod]
    public void Verify_FindsDamageBeforeALineIsRead_AndGoesBackToTheFirst()
    {
        byte[] content = Write(_header, _lines);

        // From where the stream stands, which need not be its start.
        using var stream = new MemoryStream([1, 2, 3, .. content]) { Position = 3 };
        using var reader = ChangeSetReader.Open(stream);
        reader.Verify();

        reader.Header.ShouldBe(_header);
        reader.LineCount.ShouldBe(0);
        reader.IsCompleted.ShouldBeFalse();
        ReadLines(reader).ShouldBe(_lines);
        Should.Throw<InvalidOperationException>(reader.Verify);

        content[^3] ^= 1;
        using var damaged = ChangeSetReader.Open(new MemoryStream(content));
        Should.Throw<InvalidDataException>(damaged.Verify);
        Should.Throw<InvalidOperationException>(() => damaged.TryRead(out _));

        using var unseekable = ChangeSetReader.Open(new BackupTestSupport.PieceStream(Write(_header, _lines), 100));
        Should.Throw<InvalidOperationException>(unseekable.Verify);
        ReadLines(unseekable).ShouldBe(_lines);
    }

    [TestMethod]
    public void Reader_GivesNothingMoreAfterARefusal()
    {
        byte[] content = BackupTestSupport.WithTrailer(HeaderText + "X\nT 00000009-0001-7000-8000-000000000000\n", 2);
        using var reader = ChangeSetReader.Open(new MemoryStream(content));

        Should.Throw<InvalidDataException>(() => reader.TryRead(out _));
        Should.Throw<InvalidOperationException>(() => reader.TryRead(out _));
    }

    [TestMethod]
    public void Writer_ThatIsNotCompleted_LeavesAFileThatIsRefused()
    {
        var stream = new MemoryStream();

        using (var writer = new ChangeSetWriter(stream, _header, BackupLineFormat.MinBufferSize))
        {
            for (int i = 0; i < 100; i++)
                writer.Write(ChangeSetLine.Added(BackupTestSupport.MakeFile((ushort)i)));
        }

        stream.Length.ShouldBeGreaterThan(0);
        Should.Throw<InvalidDataException>(() => Read(stream.ToArray())).Message.ShouldContain("before its trailer");
    }

    [TestMethod]
    public void Writer_WritesNothingMore_AfterItWasCompletedOrFailed()
    {
        var writer = new ChangeSetWriter(new MemoryStream(), _header);
        Should.Throw<ArgumentException>(() => writer.Write(default));
        writer.Complete();
        Should.Throw<InvalidOperationException>(() => writer.Write(_lines[0]));
        Should.Throw<InvalidOperationException>(writer.Complete);

        var failing = new ChangeSetWriter(new BackupTestSupport.PieceStream([], 1), _header);
        failing.Write(_lines[0]);
        Should.Throw<IOException>(failing.Complete);
        failing.IsCompleted.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(failing.Complete);
    }

    [TestMethod]
    public void Values_ThatCannotBe_AreRefused()
    {
        var id = Guid.NewGuid();

        Should.Throw<ArgumentException>(() => new ChangeSetReference(0, id));
        Should.Throw<ArgumentException>(() => new ChangeSetReference(10_000_000_000, id));
        Should.Throw<ArgumentException>(() => new ChangeSetReference(1, Guid.Empty));
        Should.Throw<ArgumentException>(() => new ChangeSetHeader(default, null, BackupTestSupport.Times));
        Should.Throw<ArgumentException>(() => new ChangeSetHeader(new(5, id), default(ChangeSetReference), BackupTestSupport.Times));
        Should.Throw<ArgumentException>(() => new ChangeSetHeader(new(5, id), new ChangeSetReference(5, Guid.NewGuid()), BackupTestSupport.Times));
        Should.Throw<ArgumentException>(() => ChangeSetLine.Added(Guid.Empty));
        Should.Throw<ArgumentException>(() => ChangeSetLine.VariantChanged(id, "Thumb"));
        Should.Throw<ArgumentException>(() => ChangeSetLine.VariantChanged(id, string.Empty));
    }

    [TestMethod]
    public void Times_AreRoundedToTheSideOnWhichTheyStayTrue()
    {
        var time = new DateTime(2026, 11, 11, 1, 59, 59, DateTimeKind.Utc);
        var times = new BackupRunTimes(time.AddMilliseconds(1), time.AddMilliseconds(2), time.AddTicks(9_999_999), null);

        times.ReadFrom.ShouldBe(time);
        times.ReadTo.ShouldBe(time.AddSeconds(1));
        times.SealedAt.ShouldBe(time.AddSeconds(1));
        times.ShouldBe(new BackupRunTimes(time, time.AddSeconds(1), time.AddSeconds(1), null));

        Should.Throw<ArgumentException>(() => new BackupRunTimes(time.AddTicks(1), time, time, null));
        Should.Throw<ArgumentException>(() => new BackupRunTimes(time, time.AddTicks(1), time, null));
        Should.Throw<ArgumentException>(() => new BackupRunTimes(time, time, DateTime.SpecifyKind(time, DateTimeKind.Unspecified), null));
        Should.Throw<ArgumentException>(() => new BackupRunTimes(time, time, time, (BackupTimeValidation)5));
    }

    [TestMethod]
    public void Times_LastSecondOfTheCalendar_CannotBeRoundedUp()
    {
        var last = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        BackupTime.CanRoundUp(last).ShouldBeTrue();
        BackupTime.RoundUp(last).ShouldBe(last);
        BackupTime.RoundUp(last.AddTicks(-1)).ShouldBe(last);
        BackupTime.RoundDown(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)).ShouldBe(last);

        BackupTime.CanRoundUp(last.AddTicks(1)).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => BackupTime.RoundUp(last.AddTicks(1)));
    }

    private static byte[] Write(ChangeSetHeader header, ChangeSetLine[] lines, int bufferSize = BackupLineFormat.DefaultBufferSize)
    {
        var stream = new MemoryStream();
        using var writer = new ChangeSetWriter(stream, header, bufferSize);

        foreach (var line in lines)
            writer.Write(line);

        writer.Complete();
        writer.LineCount.ShouldBe(lines.Length);
        return stream.ToArray();
    }

    private static (ChangeSetHeader Header, List<ChangeSetLine> Lines) Read(byte[] content)
    {
        using var reader = ChangeSetReader.Open(new MemoryStream(content));
        return (reader.Header, ReadLines(reader));
    }

    private static List<ChangeSetLine> ReadLines(ChangeSetReader reader)
    {
        var lines = new List<ChangeSetLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        return lines;
    }
}
