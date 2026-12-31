using System.Globalization;
using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class JournalRecordTests
{
    private const string Header = "FULCRUMFS RECORD 1\n";
    private const int LineLength = 39;

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly DateTimeOffset _time = new(2026, 11, 11, 2, 0, 0, 123, TimeSpan.Zero);

    private static int _counter;

    // The format and its parser

    [TestMethod]
    public void Format_WritesHeaderAndFixedLengthLines()
    {
        var added = FileId.CreateSequential();
        var deleted = FileId.CreateSecure();
        var kept = FileId.CreateSecure();

        byte[] content = Format([JournalLine.Add(added), JournalLine.Delete(deleted), JournalLine.Keep(kept)], includeHeader: true);

        Encoding.ASCII.GetString(content).ShouldBe($"{Header}A {added}\nD {deleted}\nK {kept}\n");
        content.Length.ShouldBe(Header.Length + (3 * LineLength));

        Format([JournalLine.Add(added)], includeHeader: false).Length.ShouldBe(LineLength);
        Format([], includeHeader: true).ShouldBe(Encoding.ASCII.GetBytes(Header));
    }

    [TestMethod]
    public void Parse_WellFormed_ReturnsLinesInOrder()
    {
        var lines = CreateLines(7);
        byte[] content = Format(lines, includeHeader: true);

        var record = Parse(content);

        record.Lines.ShouldBe(lines);
        record.IsDamaged.ShouldBeFalse();
        record.HasTornTail.ShouldBeFalse();
        record.CompleteLength.ShouldBe(content.Length);
    }

    [TestMethod]
    public void Parse_Empty_IsAnEmptyRecord()
    {
        var record = Parse([]);

        record.Lines.ShouldBeEmpty();
        record.IsDamaged.ShouldBeFalse();
        record.HasTornTail.ShouldBeFalse();
        record.CompleteLength.ShouldBe(0);
    }

    [TestMethod]
    public void Parse_CutShortAtAnyByte_KeepsTheCompleteLinesAndIgnoresTheRest()
    {
        var lines = CreateLines(5);
        byte[] content = Format(lines, includeHeader: true);

        // The offsets at which the content is complete: after the header and after each line.
        var boundaries = new List<int> { Header.Length };

        foreach (var _ in lines)
            boundaries.Add(boundaries[^1] + LineLength);

        for (int length = 0; length <= content.Length; length++)
        {
            var record = Parse(content.AsSpan(0, length));
            int completeLines = boundaries.Count(b => b <= length) - 1;
            string because = $"length {length}";

            record.IsDamaged.ShouldBeFalse(because);

            if (completeLines < 0)
            {
                // The header is not complete, so the record is empty.
                record.Lines.ShouldBeEmpty(because);
                record.CompleteLength.ShouldBe(0, because);
                record.HasTornTail.ShouldBe(length > 0, because);
            }
            else
            {
                record.Lines.ShouldBe(lines.Take(completeLines), because);
                record.CompleteLength.ShouldBe(boundaries[completeLines], because);
                record.HasTornTail.ShouldBe(length != boundaries[completeLines], because);
            }
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(38)]
    [DataRow(39)]
    [DataRow(40)]
    [DataRow(4096)]
    public void Parse_ZeroBytesAfterTheLastLine_IsATornTail(int zeroCount)
    {
        var lines = CreateLines(2);
        byte[] valid = Format(lines, includeHeader: true);

        var record = Parse([.. valid, .. new byte[zeroCount]]);

        record.IsDamaged.ShouldBeFalse();
        record.HasTornTail.ShouldBeTrue();
        record.Lines.ShouldBe(lines);
        record.CompleteLength.ShouldBe(valid.Length);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(1, 100)]
    [DataRow(20, 5)]
    [DataRow(38, 1)]
    [DataRow(38, 200)]
    public void Parse_StartOfALineThenZeroBytes_IsATornTail(int writtenLength, int zeroCount)
    {
        var lines = CreateLines(2);
        byte[] valid = Format(lines, includeHeader: true);
        byte[] next = Format(CreateLines(1), includeHeader: false);

        var record = Parse([.. valid, .. next.AsSpan(0, writtenLength), .. new byte[zeroCount]]);

        record.IsDamaged.ShouldBeFalse();
        record.HasTornTail.ShouldBeTrue();
        record.Lines.ShouldBe(lines);
        record.CompleteLength.ShouldBe(valid.Length);
    }

    [TestMethod]
    [DataRow(5, 0)]
    [DataRow(5, 30)]
    [DataRow(19, 0)]
    public void Parse_StartOfTheHeaderThenZeroBytes_IsAnEmptyRecord(int writtenLength, int zeroCount)
    {
        byte[] header = Encoding.ASCII.GetBytes(Header);

        // A whole header followed by zero bytes is a record with no lines and a torn tail.
        var record = Parse([.. header.AsSpan(0, writtenLength), .. new byte[zeroCount + (writtenLength == header.Length ? 1 : 0)]]);

        record.IsDamaged.ShouldBeFalse();
        record.HasTornTail.ShouldBeTrue();
        record.Lines.ShouldBeEmpty();
        record.CompleteLength.ShouldBe(writtenLength == header.Length ? header.Length : 0);
    }

    [TestMethod]
    [DataRow("wrong header")]
    [DataRow("header of another version")]
    [DataRow("unknown kind")]
    [DataRow("no space after the kind")]
    [DataRow("upper case ID")]
    [DataRow("changed character")]
    [DataRow("version 1 ID")]
    [DataRow("CRLF line endings")]
    [DataRow("blank line")]
    [DataRow("zeroed block")]
    [DataRow("zero bytes then a line")]
    [DataRow("line with no line feed then a line")]
    [DataRow("reported deletion of an earlier revision of the format")]
    [DataRow("line with a run number")]
    [DataRow("garbage after the last line")]
    public void Parse_Damaged_SalvagesTheWellFormedLines(string damage)
    {
        var lines = CreateLines(4);
        string[] text = [.. lines.Select(l => l.ToString())];
        string valid = Header + string.Concat(text.Select(t => t + "\n"));
        string extraId = FileId.CreateSecure().ToString();

        // The undamaged record is accepted, so a rejection below is caused by the damage alone.
        Parse(Encoding.ASCII.GetBytes(valid)).IsDamaged.ShouldBeFalse();

        (string content, int salvaged) = damage switch
        {
            "wrong header" => ("FULCRUMFS RECORD X\n" + valid[Header.Length..], 4),
            "header of another version" => ("FULCRUMFS RECORD 2\n" + valid[Header.Length..], 4),
            "unknown kind" => (Header + Lines(text[0], "X" + text[1][1..], text[2], text[3]), 3),
            "no space after the kind" => (Header + Lines(text[0], "A_" + text[1][2..], text[2], text[3]), 3),
            "upper case ID" => (Header + Lines(text[0], "A " + UpperCaseHexLetters(text[1][2..]), text[2], text[3]), 3),
            "changed character" => (Header + Lines(text[0], text[1][..10] + "x" + text[1][11..], text[2], text[3]), 3),
            "version 1 ID" => (Header + Lines(text[0], "A a1b2c3d4-e5f6-1789-8abc-def012345678", text[2], text[3]), 3),
            "CRLF line endings" => (valid.Replace("\n", "\r\n", StringComparison.Ordinal), 0),
            "blank line" => (Header + Lines(text[0], string.Empty, text[1], text[2], text[3]), 4),
            "zeroed block" => (Header + Lines(text[0]) + new string('\0', LineLength) + Lines(text[2], text[3]), 2),
            "zero bytes then a line" => (valid + "\0\0\0" + Lines("A " + extraId), 4),
            "line with no line feed then a line" => (Header + Lines(text[0]) + text[1] + Lines(text[2], text[3]), 2),
            "reported deletion of an earlier revision of the format" => (Header + Lines(text[0], $"S {extraId} 0000000042", text[2], text[3]), 3),
            "line with a run number" => (Header + Lines(text[0], $"A {extraId} 0000000042", text[2], text[3]), 3),
            "garbage after the last line" => (valid + "not a line at all, and longer than one could ever be\n", 4),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };

        var record = Parse(Encoding.ASCII.GetBytes(content));

        record.IsDamaged.ShouldBeTrue();
        record.HasTornTail.ShouldBeFalse();
        record.Lines.Count.ShouldBe(salvaged);
        record.Lines.ShouldAllBe(line => lines.Contains(line));
    }

    [TestMethod]
    public void Read_ReadsARecordThatAWriterHasOpen()
    {
        var lines = CreateLines(3);
        var file = CreateRecordPath();
        File.WriteAllBytes(file.PathExport, Format(lines, includeHeader: true));

        using var held = file.OpenStream(FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);

        Read(file).Lines.ShouldBe(lines);
    }

    // The writer of a lost file or a waiting file

    [TestMethod]
    public void FileWriter_CreatesNothingBeforeItsFirstLine_ThenWritesTheHeader_AndLaterAppendsAddLinesInOrder()
    {
        var directory = CreateRecordPath().ParentDirectory!;
        var writer = new JournalRecordFileWriter(directory);
        var lines = CreateLines(5);

        (writer.IsCreated, writer.TemporaryFile.Exists).ShouldBe((false, false));
        JournalTemporaryFile.IsName(writer.TemporaryFile.Name).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(writer.Flush);

        writer.Append([]);
        writer.TemporaryFile.Exists.ShouldBeFalse();

        writer.Append(lines.AsSpan(0, 2));
        (writer.IsCreated, writer.LineCount).ShouldBe((true, 2));
        File.ReadAllBytes(writer.TemporaryFile.PathExport).ShouldBe(Format(lines.AsSpan(0, 2), includeHeader: true));

        writer.Append(lines.AsSpan(2));
        writer.Flush();

        writer.LineCount.ShouldBe(5);
        Read(writer.TemporaryFile).ShouldBe(new ParsedRecord(lines, false, false, Header.Length + (5 * LineLength)), ParsedRecordComparer.Instance);
    }

    [TestMethod]
    public void FileWriter_MovesItsFileIntoPlace_AndReplacesNothing()
    {
        var directory = CreateRecordPath().ParentDirectory!;
        var destination = directory.CombineFile("placed.lost", PathOptions.None);
        var first = new JournalRecordFileWriter(directory);
        var second = new JournalRecordFileWriter(directory);
        var lines = CreateLines(3);

        first.Append(lines);
        first.Flush();
        second.Append(lines.AsSpan(0, 1));
        second.Flush();

        first.TryMoveTo(destination).Status.ShouldBe(FileMoveStatus.Moved);
        first.TemporaryFile.Exists.ShouldBeFalse();
        Read(destination).Lines.ShouldBe(lines);

        // A name that is taken is refused, and the temporary file stays for its caller to delete. One that was moved is not deleted.
        second.TryMoveTo(destination).Status.ShouldBe(FileMoveStatus.DestinationExists);
        Read(destination).Lines.ShouldBe(lines);
        second.TemporaryFile.Exists.ShouldBeTrue();

        second.DeleteTemporaryFile();
        first.DeleteTemporaryFile();

        (second.TemporaryFile.Exists, destination.Exists).ShouldBe((false, true));
    }

    // The volume has room for the entry of the file and not for what goes into it.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void FileWriter_WhoseAppendFails_DeletesItsFile_AlsoIfThatAppendCreatedIt(int failing)
    {
        var directory = CreateRecordPath().ParentDirectory!;
        var writer = new JournalRecordFileWriter(directory);
        int writes = 0;

        writer.WritingHook = file =>
        {
            file.Exists.ShouldBeTrue();

            if (++writes == failing)
                throw new IOException("The volume is full.");
        };

        for (int i = 1; i < failing; i++)
            writer.Append(CreateLines(1));

        Should.Throw<IOException>(() => writer.Append(CreateLines(1))).Message.ShouldBe("The volume is full.");
        (writer.IsCreated, writer.LineCount, writer.TemporaryFile.Exists).ShouldBe((failing > 1, failing - 1, true));

        writer.DeleteTemporaryFile();
        writer.TemporaryFile.Exists.ShouldBeFalse();
    }

    // Allocations

    [TestMethod]
    public void Content_ReadsThroughAPooledBuffer()
    {
        var lines = CreateLines(3);
        var file = CreateRecordPath();
        File.WriteAllBytes(file.PathExport, Format(lines, includeHeader: true));

        using var content = JournalRecordContent.Read(file);
        var reader = content.CreateReader();

        content.Span.SequenceEqual(Format(lines, includeHeader: true)).ShouldBeTrue();
        reader.LineCount.ShouldBe(3);
        reader.IsDamaged.ShouldBeFalse();
    }

    private sealed record ParsedRecord(IReadOnlyList<JournalLine> Lines, bool IsDamaged, bool HasTornTail, int CompleteLength);

    private static byte[] Format(ReadOnlySpan<JournalLine> lines, bool includeHeader)
    {
        byte[] content = new byte[JournalRecordFormat.GetLength(lines, includeHeader)];
        JournalRecordFormat.Write(content, lines, includeHeader).ShouldBe(content.Length);
        return content;
    }

    private static ParsedRecord Parse(ReadOnlySpan<byte> content)
    {
        var reader = new JournalRecordReader(content);
        var lines = new List<JournalLine>();

        foreach (var line in reader)
            lines.Add(line);

        lines.Count.ShouldBe(reader.LineCount);
        return new ParsedRecord(lines, reader.IsDamaged, reader.HasTornTail, reader.CompleteLength);
    }

    private static ParsedRecord Read(IAbsoluteFilePath file)
    {
        using var content = JournalRecordContent.Read(file);
        return Parse(content.Span);
    }

    private static JournalLine[] CreateLines(int count)
    {
        return [
            .. Enumerable.Range(0, count).Select(i => (i % 3) switch
            {
                0 => JournalLine.Add(FileId.CreateSequential()),
                1 => JournalLine.Delete(FileId.CreateSecure()),
                _ => JournalLine.Keep(FileId.CreateSecure()),
            }),
        ];
    }

    private static string Lines(params string[] lines) => string.Concat(lines.Select(line => line + "\n"));

    private static string UpperCaseHexLetters(string id)
    {
        string upper = id.ToUpperInvariant();

        // An ID with no hex letter would not be changed by the damage.
        return upper == id ? "A" + id[1..] : upper;
    }

    private static IAbsoluteFilePath CreateRecordPath()
    {
        var dir = _appDir.CombineDirectory(
            "JournalRecord_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture), PathOptions.None);

        if (dir.Exists)
            dir.Delete(true);

        dir.Create();

        // A record is a lost file or a waiting file. The name means nothing to the format or to its readers.
        return dir.CombineFile(new JournalLostFileName(JournalTransactionId.Create(), _time.UtcDateTime).ToString(), PathOptions.None);
    }

    private sealed class ParsedRecordComparer : IEqualityComparer<ParsedRecord>
    {
        public static ParsedRecordComparer Instance { get; } = new();

        public bool Equals(ParsedRecord? x, ParsedRecord? y)
        {
            return x is not null && y is not null && x.Lines.SequenceEqual(y.Lines) && x.IsDamaged == y.IsDamaged && x.HasTornTail == y.HasTornTail &&
                x.CompleteLength == y.CompleteLength;
        }

        public int GetHashCode(ParsedRecord obj) => obj.CompleteLength;
    }
}
