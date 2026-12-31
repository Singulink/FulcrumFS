using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// What a manifest has in common with a change set is tested with the change set. This is what is its own.
[PrefixTestClass]
public sealed class ManifestTests
{
    private const string HeaderText =
        "FULCRUMFS MANIFEST 1\n" +
        "chain 2f6a1d08-94c7-4b3e-8a15-c0d7e95b6f21\n" +
        $"id {BackupTestSupport.IdText}\n" +
        "runs 0000000042 0000000042\n" +
        $"previous 0000000041 {BackupTestSupport.PreviousIdText}\n" +
        "read-from 2026-11-11T01:59:51Z\n" +
        "read-to 2026-11-11T01:59:58Z\n" +
        "sealed-at 2026-11-11T02:00:00Z\n" +
        "time-validated yes reference-source\n";

    private const string BytesText = "bytes 1834211\n";

    private static readonly Guid _chainId = new("2f6a1d08-94c7-4b3e-8a15-c0d7e95b6f21");
    private static readonly ManifestHeader _header = new(_chainId, BackupTestSupport.Reference, 42, BackupTestSupport.Previous, BackupTestSupport.Times);
    private static readonly Guid _file = BackupTestSupport.MakeFile(0x0102, 3);

    [TestMethod]
    public void Write_GivesTheTextOfTheFormat()
    {
        const string body = HeaderText +
            "A 0000000042 00000003-0102-7000-8000-000000000000 1024\n" +
            "D 0000000042 00000003-0102-7000-8000-000000000000 1024\n" +
            "R 0000000042 00000003-0102-7000-8000-000000000000\n" +
            "D 0000000042 00000000-0103-7000-8000-000000000000 0\n" +
            BytesText;

        ManifestLine[] lines =
        [
            ManifestLine.Added(42, _file, 1024),
            ManifestLine.Deleted(42, _file, 1024),
            ManifestLine.Resolved(42, _file),
            ManifestLine.Deleted(42, BackupTestSupport.MakeFile(0x0103), 0),
        ];

        byte[] content = Write(_header, 1834211, lines);
        Encoding.ASCII.GetString(content).ShouldBe(Encoding.ASCII.GetString(BackupTestSupport.WithTrailer(body, 4)));

        var read = Read(content);
        read.Header.ShouldBe(_header);
        read.Lines.ShouldBe(lines);
        read.BytesChange.ShouldBe(1834211);
    }

    [TestMethod]
    public void RoundTrip_MergedManifest_WhoseLinesComeFromSeveralRuns()
    {
        var header = new ManifestHeader(_chainId, BackupTestSupport.Reference, 7, new ChangeSetReference(6, Guid.NewGuid()), BackupTestSupport.Times);
        header.LastRun.ShouldBe(42);

        // By file and then by run, so the first deletion of a file that is read is the earliest.
        ManifestLine[] lines =
        [
            ManifestLine.Added(7, _file, 10),
            ManifestLine.Resolved(9, _file),
            ManifestLine.Deleted(12, _file, 11),
            ManifestLine.Deleted(42, _file, 11),
            ManifestLine.Added(8, BackupTestSupport.MakeFile(0x0103), 12),
        ];

        lines.Reverse().Order().ShouldBe(lines);

        var read = Read(Write(header, -5, lines));
        read.Header.ShouldBe(header);
        read.Lines.ShouldBe(lines);
        read.BytesChange.ShouldBe(-5);
    }

    [TestMethod]
    public void RoundTrip_LargestAndSmallestValues()
    {
        var id = Guid.NewGuid();

        foreach (long bytes in (long[])[0, 1, -1, long.MaxValue, long.MinValue])
        {
            // The manifest of a base, which has no line and nothing before it.
            var first = new ManifestHeader(_chainId, new(1, id), 1, null, BackupTestSupport.Times);
            var read = Read(Write(first, bytes));
            read.Header.ShouldBe(first);
            read.Lines.ShouldBeEmpty();
            read.BytesChange.ShouldBe(bytes);

            var last = new ManifestHeader(_chainId, new(9_999_999_999, id), 1, null, BackupTestSupport.Times);
            ManifestLine[] lines = [ManifestLine.Added(1, _file, 0), ManifestLine.Deleted(9_999_999_999, _file, long.MaxValue)];
            read = Read(Write(last, bytes, lines));
            read.Header.ShouldBe(last);
            read.Lines.ShouldBe(lines);
            read.BytesChange.ShouldBe(bytes);
        }
    }

    [TestMethod]
    [DataRow("A 0000000041 00000003-0102-7000-8000-000000000000 1024\n", "does not cover")]
    [DataRow("R 0000000043 00000003-0102-7000-8000-000000000000\n", "does not cover")]
    [DataRow("T 00000003-0102-7000-8000-000000000000\n", "kind")]
    [DataRow("X 0000000042 00000003-0102-7000-8000-000000000000\n", "kind")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000\n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000 \n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000 -1\n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000 +1\n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000 01\n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000 1 \n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-000000000000 9223372036854775808\n", "not a line")]
    [DataRow("A 42 00000003-0102-7000-8000-000000000000 1024\n", "not a line")]
    [DataRow("A 0000000000 00000003-0102-7000-8000-000000000000 1024\n", "not a line")]
    [DataRow("A 0000000042 00000003-0102-7000-8000-00000000000 1024\n", "not a line")]
    [DataRow("R 0000000042 00000003-0102-7000-8000-000000000000 1024\n", "not a line")]
    public void Read_LineItDoesNotKnow_IsRefusedAndNamed(string line, string problem)
    {
        var ex = Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer(HeaderText + line + BytesText, 1)));

        ex.Message.ShouldStartWith("Line 10 ('");
        ex.Message.ShouldContain(problem);
    }

    [TestMethod]
    [DataRow("chain ", "id 2f6a1d08-94c7-4b3e-8a15-c0d7e95b6f21")]
    [DataRow("chain ", "chain none")]
    [DataRow("chain ", "chain 00000000-0000-0000-0000-000000000000")]
    [DataRow("runs ", "runs 0000000042")]
    [DataRow("runs ", "runs 0000000043 0000000042")]
    [DataRow("runs ", "runs 0000000041 0000000042")]
    [DataRow("runs ", "runs 0000000000 0000000042")]
    public void Read_HeaderThatIsNotAsWritten_IsRefused(string name, string replacement)
    {
        string[] lines = HeaderText.Split('\n');
        lines[Array.FindIndex(lines, l => l.StartsWith(name, StringComparison.Ordinal))] = replacement;

        Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer(string.Join('\n', lines) + BytesText, 0))).Message.ShouldStartWith("Line ");
    }

    // The byte change stands directly before the trailer, once.
    [TestMethod]
    [DataRow("{line}", "'bytes'")]
    [DataRow("{line}bytes\n", "not a line")]
    [DataRow("{line}bytes \n", "valid value")]
    [DataRow("{line}bytes -0\n", "valid value")]
    [DataRow("{line}bytes +1\n", "valid value")]
    [DataRow("{line}bytes 01\n", "valid value")]
    [DataRow("{line}bytes 1,834,211\n", "valid value")]
    [DataRow("{line}bytes 9223372036854775808\n", "valid value")]
    [DataRow("{line}Bytes 1\n", "not a line")]
    [DataRow("{line}bytes 1\nbytes 1\n", "not the trailer")]
    [DataRow("bytes 1\n{line}", "not the trailer")]
    [DataRow("bytes 1\n{line}bytes 1\n", "not the trailer")]
    public void Read_ByteChangeThatIsNotAsWritten_IsRefused(string end, string problem)
    {
        const string line = "R 0000000042 00000003-0102-7000-8000-000000000000\n";
        byte[] content = BackupTestSupport.WithTrailer(HeaderText + end.Replace("{line}", line, StringComparison.Ordinal), 1);

        var ex = Should.Throw<InvalidDataException>(() => Read(content));
        ex.Message.ShouldStartWith("Line ");
        ex.Message.ShouldContain(problem);
    }

    [TestMethod]
    public void Read_CountThatIncludesTheByteChange_IsRefused()
    {
        const string content = HeaderText + "R 0000000042 00000003-0102-7000-8000-000000000000\n" + BytesText;

        Read(BackupTestSupport.WithTrailer(content, 1)).Lines.Count.ShouldBe(1);
        Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer(content, 2))).Message.ShouldContain("1 lines");
    }

    [TestMethod]
    public void ByteChange_IsKnownOnlyAtTheEnd()
    {
        using var reader = ManifestReader.Open(new MemoryStream(Write(_header, 7, ManifestLine.Resolved(42, _file))));

        Should.Throw<InvalidOperationException>(() => reader.BytesChange);
        reader.Verify();
        reader.TryRead(out _).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => reader.BytesChange);
        reader.TryRead(out _).ShouldBeFalse();
        reader.BytesChange.ShouldBe(7);
    }

    // The two files differ in one line, whose number means something else in each.
    [TestMethod]
    public void Plan_HasTheBytesBefore_AndIsNotReadAsAManifest_NorTheOtherWayAround()
    {
        var line = ManifestLine.Added(42, _file, 5);
        byte[] manifest = Write(_header, 7, line);
        byte[] plan = RestoreTestHarness.Write(_header, [line], isPlan: true);

        string manifestText = Encoding.ASCII.GetString(manifest);
        string body = manifestText[..manifestText.IndexOf("bytes 7", StringComparison.Ordinal)];
        plan.ShouldBe(BackupTestSupport.WithTrailer(body + "bytes-before 0\n", 1));

        using var reader = ManifestReader.Open(new MemoryStream(plan), isPlan: true);
        Should.Throw<InvalidOperationException>(() => reader.BytesBefore);
        reader.Verify();
        reader.TryRead(out var read).ShouldBeTrue();
        read.ShouldBe(line);
        reader.TryRead(out _).ShouldBeFalse();
        reader.BytesBefore.ShouldBe(0);
        Should.Throw<InvalidOperationException>(() => reader.BytesChange);

        Should.Throw<InvalidDataException>(() => Read(plan));
        Should.Throw<InvalidDataException>(() => VerifyPlan(manifest));
        Should.Throw<InvalidDataException>(() => VerifyPlan(BackupTestSupport.WithTrailer(body + "bytes-before -1\n", 1))).Message.ShouldContain("negative");

        using var writer = new ManifestWriter(new MemoryStream(), _header, isPlan: true);
        Should.Throw<ArgumentOutOfRangeException>(() => writer.Complete(-1));

        static void VerifyPlan(byte[] content)
        {
            using var reader = ManifestReader.Open(new MemoryStream(content), isPlan: true);
            reader.Verify();
        }
    }

    // Whatever room the lines leave in the buffer, the end of the file fits behind them.
    [TestMethod]
    public void Write_WithTheSmallestBuffer_GivesTheSame()
    {
        for (int count = 0; count < 60; count++)
        {
            var files = Enumerable.Range(0, count).Select(i => BackupTestSupport.MakeFile((ushort)i));
            ManifestLine[] lines = [.. files.Select((file, i) => ManifestLine.Added(42, file, long.MaxValue >> i))];

            using var stream = new MemoryStream();
            using var writer = new ManifestWriter(stream, _header, BackupLineFormat.MinBufferSize);

            foreach (var line in lines)
                writer.Write(line);

            writer.Complete(long.MinValue);
            stream.ToArray().ShouldBe(Write(_header, long.MinValue, lines));
        }
    }

    [TestMethod]
    public void Read_AnotherFileOrVersion_IsRefused()
    {
        Should.Throw<InvalidDataException>(() => Read("FULCRUMFS CHANGE SET 1\n"u8.ToArray())).Message.ShouldBe("The file is not a manifest.");
        Should.Throw<NotSupportedException>(() => Read("FULCRUMFS MANIFEST 2\n"u8.ToArray()));
    }

    [TestMethod]
    public void LinesOutOfOrder_AreRefusedByTheReaderAndTheWriter()
    {
        var header = new ManifestHeader(_chainId, BackupTestSupport.Reference, 40, null, BackupTestSupport.Times);
        string headerText = Encoding.ASCII.GetString(Write(header, 0));
        headerText = headerText[..headerText.IndexOf("bytes ", StringComparison.Ordinal)];

        ManifestLine[][] pairs =
        [
            [ManifestLine.Added(40, BackupTestSupport.MakeFile(2, 1), 1), ManifestLine.Added(41, BackupTestSupport.MakeFile(1, 2), 1)],
            [ManifestLine.Added(41, _file, 1), ManifestLine.Deleted(40, _file, 1)],
            [ManifestLine.Deleted(41, _file, 1), ManifestLine.Added(41, _file, 1)],
            [ManifestLine.Resolved(41, _file), ManifestLine.Resolved(41, _file)],

            // One kind twice for a file and a run, which a different size does not make another line.
            [ManifestLine.Deleted(41, _file, 1), ManifestLine.Deleted(41, _file, 2)],
        ];

        foreach (var pair in pairs)
        {
            string what = $"{pair[0]}, {pair[1]}";
            Should.Throw<InvalidDataException>(() => Read(BackupTestSupport.WithTrailer($"{headerText}{pair[0]}\n{pair[1]}\n{BytesText}", 2)), what)
                .Message.ShouldContain("order");
            Should.Throw<ArgumentException>(() => Write(header, 0, pair), what);
        }

        Should.Throw<ArgumentException>(() => Write(header, 0, ManifestLine.Resolved(39, _file)));
        Should.Throw<ArgumentException>(() => Write(header, 0, default(ManifestLine)));
    }

    [TestMethod]
    public void AnyByteChanged_IsRefused()
    {
        byte[] content = Write(_header, 12, ManifestLine.Added(42, _file, 10), ManifestLine.Resolved(42, _file));

        for (int i = 0; i < content.Length; i++)
        {
            byte[] changed = [.. content];
            changed[i] ^= 1;

            bool isRefused = false;

            try
            {
                Read(changed);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                isRefused = true;
            }

            isRefused.ShouldBeTrue($"byte {i}");
        }
    }

    [TestMethod]
    public void LargeManifest_IsWrittenAndReadOneLineAtATimeFromAFile()
    {
        const int Count = 200_000;
        var header = new ManifestHeader(_chainId, BackupTestSupport.Reference, 1, null, BackupTestSupport.Times);
        var file = DirectoryPath.GetAppBase().CombineFile($"Manifest_{Guid.NewGuid():N}.manifest", PathOptions.None);

        try
        {
            using (var stream = file.OpenStream(FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0))
            using (var writer = new ManifestWriter(stream, header, BackupLineFormat.MinBufferSize))
            {
                for (int i = 0; i < Count; i++)
                    writer.Write(MakeLine(i));

                writer.Complete(long.MinValue);
            }

            using (var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0))
            using (var reader = ManifestReader.Open(stream, BackupLineFormat.MinBufferSize))
            {
                int index = 0;

                while (reader.TryRead(out var line))
                {
                    if (line != MakeLine(index))
                        line.ShouldBe(MakeLine(index), $"line {index}");

                    index++;
                }

                index.ShouldBe(Count);
                reader.BytesChange.ShouldBe(long.MinValue);
            }
        }
        finally
        {
            file.Delete();
        }

        static ManifestLine MakeLine(int i) => ManifestLine.Added(1 + (i % 42), BackupTestSupport.MakeFile((ushort)(i / 4), (uint)i), i);
    }

    [TestMethod]
    public void Values_ThatCannotBe_AreRefused()
    {
        var times = BackupTestSupport.Times;

        Should.Throw<ArgumentException>(() => new ManifestHeader(_chainId, default, 1, null, times));
        Should.Throw<ArgumentException>(() => new ManifestHeader(Guid.Empty, BackupTestSupport.Reference, 1, null, times));
        Should.Throw<ArgumentException>(() => new ManifestHeader(_chainId, BackupTestSupport.Reference, 0, null, times));
        Should.Throw<ArgumentException>(() => new ManifestHeader(_chainId, BackupTestSupport.Reference, 43, null, times));
        Should.Throw<ArgumentException>(() => new ManifestHeader(_chainId, BackupTestSupport.Reference, 41, BackupTestSupport.Previous, times));
        Should.Throw<ArgumentException>(() => ManifestLine.Added(0, _file, 0));
        Should.Throw<ArgumentException>(() => ManifestLine.Added(1, _file, -1));
        Should.Throw<ArgumentException>(() => ManifestLine.Resolved(1, Guid.Empty));
    }

    private static byte[] Write(ManifestHeader header, long bytesChange, params ManifestLine[] lines)
    {
        var stream = new MemoryStream();
        using var writer = new ManifestWriter(stream, header);

        foreach (var line in lines)
            writer.Write(line);

        writer.Complete(bytesChange);
        return stream.ToArray();
    }

    private static (ManifestHeader Header, List<ManifestLine> Lines, long BytesChange) Read(byte[] content)
    {
        using var reader = ManifestReader.Open(new MemoryStream(content));
        var lines = new List<ManifestLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        return (reader.Header, lines, reader.BytesChange);
    }
}
