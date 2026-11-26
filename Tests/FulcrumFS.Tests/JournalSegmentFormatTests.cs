using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The lines of the journal: what each kind is on disk, that it parses back, and that nothing but exactly what is written is taken for a line.
[PrefixTestClass]
public sealed class JournalSegmentFormatTests
{
    private static readonly JournalTransactionId _tx = new(0x4f9c2a7d31b8e605);
    private static readonly Guid _file = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly DateTime _time = new(2026, 11, 11, 2, 0, 4, DateTimeKind.Utc);

    [TestMethod]
    public void TransactionId_IsSixteenLowercaseHexDigits_AndParsesBack()
    {
        _tx.ToString().ShouldBe("4f9c2a7d31b8e605");
        new JournalTransactionId(1).ToString().ShouldBe("0000000000000001");

        Span<byte> bytes = stackalloc byte[JournalTransactionId.Length];
        _tx.TryFormat(bytes, out int written).ShouldBeTrue();
        written.ShouldBe(16);
        Encoding.ASCII.GetString(bytes).ShouldBe("4f9c2a7d31b8e605");

        JournalTransactionId.TryParse("4f9c2a7d31b8e605", out var fromText).ShouldBeTrue();
        fromText.ShouldBe(_tx);

        JournalTransactionId.TryParse("4f9c2a7d31b8e605"u8, out var fromBytes).ShouldBeTrue();
        fromBytes.ShouldBe(_tx);

        default(JournalTransactionId).IsDefault.ShouldBeTrue();
        _tx.IsDefault.ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalTransactionId(0));
    }

    [TestMethod]
    public void TransactionId_Created_IsNeverTheDefaultValue_AndNeverTheSameTwice()
    {
        var ids = new HashSet<JournalTransactionId>();

        for (int i = 0; i < 1000; i++)
        {
            var id = JournalTransactionId.Create();

            id.IsDefault.ShouldBeFalse();
            ids.Add(id).ShouldBeTrue();
            JournalTransactionId.TryParse(id.ToString(), out var parsed).ShouldBeTrue();
            parsed.ShouldBe(id);
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("4f9c2a7d31b8e60")]
    [DataRow("4f9c2a7d31b8e6050")]
    [DataRow("4F9C2A7D31B8E605")]
    [DataRow("4f9c2a7d31b8e60g")]
    [DataRow(" f9c2a7d31b8e605")]
    [DataRow("+f9c2a7d31b8e605")]
    [DataRow("0x9c2a7d31b8e605")]
    [DataRow("0000000000000000")]
    public void TransactionId_AnythingButWhatIsWritten_IsNotParsed(string text)
    {
        JournalTransactionId.TryParse(text, out _).ShouldBeFalse();
        JournalTransactionId.TryParse(Encoding.ASCII.GetBytes(text), out _).ShouldBeFalse();
    }

    [TestMethod]
    public void EveryKindOfLine_IsWrittenAsThePlanHasIt_AndParsesBack()
    {
        (JournalSegmentLine Line, string Text)[] cases =
        [
            (JournalSegmentLine.Add(_tx, _file), "A 4f9c2a7d31b8e605 0f8fad5b-d9cb-469f-a165-70867728950e\n"),
            (JournalSegmentLine.Delete(_tx, _file), "D 4f9c2a7d31b8e605 0f8fad5b-d9cb-469f-a165-70867728950e\n"),
            (JournalSegmentLine.Staged(_tx), "S 4f9c2a7d31b8e605\n"),
            (JournalSegmentLine.Committed(_tx, _time), "C 4f9c2a7d31b8e605 20261111T020004Z\n"),
            (JournalSegmentLine.RollingBack(_tx), "U 4f9c2a7d31b8e605\n"),
            (JournalSegmentLine.RolledBackAfterReport(_tx, _time), "B 4f9c2a7d31b8e605 20261111T020004Z\n"),
            (JournalSegmentLine.Ended(_tx), "E 4f9c2a7d31b8e605\n"),
            (JournalSegmentLine.Lost(_tx, _time), "L 4f9c2a7d31b8e605 20261111T020004Z\n"),
            (JournalSegmentLine.ReleasedDeletion(_file), "P 0f8fad5b-d9cb-469f-a165-70867728950e\n"),
            (JournalSegmentLine.ReportedDeletion(_file, 42), "Q 0f8fad5b-d9cb-469f-a165-70867728950e 0000000042\n"),
        ];

        foreach (var (line, text) in cases)
        {
            byte[] buffer = new byte[JournalSegmentFormat.MaxLineLength];
            int length = JournalSegmentFormat.Write(buffer, line);

            Encoding.ASCII.GetString(buffer, 0, length).ShouldBe(text);
            length.ShouldBe(JournalSegmentFormat.GetLineLength(line.Kind));
            line.ToString().ShouldBe(text[..^1]);

            JournalSegmentFormat.TryParseLine(buffer.AsSpan(0, length), out var parsed).ShouldBeTrue(text);
            parsed.ShouldBe(line);
            parsed.Kind.ShouldBe(line.Kind);
            parsed.Transaction.ShouldBe(line.Transaction);
            parsed.FileGuid.ShouldBe(line.FileGuid);
            parsed.Time.ShouldBe(line.Time);
            parsed.Run.ShouldBe(line.Run);
        }

        // An add or a deletion is 56 bytes, so a deletion of a million files is 56 MB of journal.
        JournalSegmentFormat.FileLineLength.ShouldBe(56);
        JournalSegmentFormat.StateLineLength.ShouldBe(19);
        JournalSegmentFormat.TimedStateLineLength.ShouldBe(36);
        JournalSegmentFormat.ReleasedDeletionLineLength.ShouldBe(39);
        JournalSegmentFormat.ReportedDeletionLineLength.ShouldBe(50);
        JournalSegmentFormat.MaxLineLength.ShouldBe(56);
    }

    [TestMethod]
    public void Line_SaysWhatItCarries()
    {
        var add = JournalSegmentLine.Add(_tx, _file);
        add.IsStateLine.ShouldBeFalse();
        add.HasFile.ShouldBeTrue();
        add.GetFileId().Guid.ShouldBe(_file);
        add.Time.ShouldBe(default);
        add.Run.ShouldBe(0);

        var committed = JournalSegmentLine.Committed(_tx, _time);
        committed.IsStateLine.ShouldBeTrue();
        committed.HasFile.ShouldBeFalse();
        committed.FileGuid.ShouldBe(Guid.Empty);
        committed.Time.ShouldBe(_time);
        committed.Time.Kind.ShouldBe(DateTimeKind.Utc);
        Should.Throw<InvalidOperationException>(() => committed.GetFileId());

        var reported = JournalSegmentLine.ReportedDeletion(_file, JournalSegmentFormat.MaxRun);
        reported.IsStateLine.ShouldBeFalse();
        reported.HasFile.ShouldBeTrue();
        reported.Transaction.IsDefault.ShouldBeTrue();
        reported.Run.ShouldBe(9_999_999_999);
        reported.Time.ShouldBe(default);

        JournalSegmentLine.ReleasedDeletion(_file).Transaction.IsDefault.ShouldBeTrue();

        foreach (var kind in Enum.GetValues<JournalSegmentLineKind>())
            JournalSegmentFormat.IsKind((byte)kind).ShouldBeTrue();

        JournalSegmentFormat.IsKind((byte)'K').ShouldBeFalse();
        JournalSegmentFormat.IsKind(0).ShouldBeFalse();
        JournalSegmentFormat.IsKind((byte)'a').ShouldBeFalse();
    }

    [TestMethod]
    public void Line_KeepsItsTimeToTheSecond_InUtc()
    {
        var withFraction = new DateTime(2026, 11, 11, 2, 0, 4, 987, DateTimeKind.Utc).AddTicks(6543);

        JournalSegmentLine.Committed(_tx, withFraction).Time.ShouldBe(_time);
        JournalSegmentLine.Lost(_tx, withFraction).ShouldBe(JournalSegmentLine.Lost(_tx, _time));
        JournalSegmentLine.RolledBackAfterReport(_tx, _time.ToLocalTime()).Time.ShouldBe(_time);

        // A time of unspecified kind is taken to be UTC already, as elsewhere in the journal.
        JournalSegmentLine.Committed(_tx, DateTime.SpecifyKind(_time, DateTimeKind.Unspecified)).Time.ShouldBe(_time);
    }

    [TestMethod]
    public void Line_ThatCannotBeWritten_IsNotCreated()
    {
        Should.Throw<ArgumentException>(() => JournalSegmentLine.Add(default, _file));
        Should.Throw<ArgumentException>(() => JournalSegmentLine.Staged(default));
        Should.Throw<ArgumentException>(() => JournalSegmentLine.Lost(default, _time));

        // Not the GUID of a file ID.
        Should.Throw<ArgumentException>(() => JournalSegmentLine.Add(_tx, Guid.Empty));
        Should.Throw<ArgumentException>(() => JournalSegmentLine.Delete(_tx, Guid.Empty));
        Should.Throw<ArgumentException>(() => JournalSegmentLine.ReleasedDeletion(Guid.Empty));

        Should.Throw<ArgumentOutOfRangeException>(() => JournalSegmentLine.ReportedDeletion(_file, -1));
        Should.Throw<ArgumentOutOfRangeException>(() => JournalSegmentLine.ReportedDeletion(_file, JournalSegmentFormat.MaxRun + 1));

        // The default value is no line.
        Should.Throw<ArgumentException>(() => JournalSegmentFormat.Write(new byte[64], default(JournalSegmentLine)));
        default(JournalSegmentLine).ToString().ShouldBe(string.Empty);

        // A buffer that is too short for the line.
        Should.Throw<ArgumentException>(() => JournalSegmentFormat.Write(new byte[55], JournalSegmentLine.Add(_tx, _file)));
    }

    [TestMethod]
    public void SeveralLines_AreWrittenOneAfterAnother()
    {
        JournalSegmentLine[] lines = [JournalSegmentLine.Delete(_tx, _file), JournalSegmentLine.Staged(_tx), JournalSegmentLine.Committed(_tx, _time)];
        byte[] buffer = new byte[JournalSegmentFormat.GetLength(lines)];

        buffer.Length.ShouldBe(56 + 19 + 36);
        JournalSegmentFormat.Write(buffer, lines).ShouldBe(buffer.Length);

        Encoding.ASCII.GetString(buffer).ShouldBe(
            "D 4f9c2a7d31b8e605 0f8fad5b-d9cb-469f-a165-70867728950e\nS 4f9c2a7d31b8e605\nC 4f9c2a7d31b8e605 20261111T020004Z\n");
    }

    [TestMethod]
    public void MalformedLine_OfEveryKind_IsNotALine()
    {
        int cases = 0;

        foreach (byte[] line in GetWellFormedLines())
        {
            string what = Encoding.ASCII.GetString(line).TrimEnd();

            // Any one byte that is not what belongs there. None of these can stand anywhere in a line.
            for (int i = 0; i < line.Length; i++)
            {
                foreach (byte wrong in "!xG\0\r"u8.ToArray())
                {
                    byte[] changed = [.. line];
                    changed[i] = wrong;

                    JournalSegmentFormat.TryParseLine(changed, out _).ShouldBeFalse($"byte {i} of '{what}' as {wrong}");
                    cases++;
                }
            }

            // Upper case, which the parsers of the framework accept and the repository never writes.
            byte[] upper = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(line).ToUpperInvariant());

            if (!upper.SequenceEqual(line))
                JournalSegmentFormat.TryParseLine(upper, out _).ShouldBeFalse(what);

            // Too short and too long, with and without the line feed.
            JournalSegmentFormat.TryParseLine(line.AsSpan(0, line.Length - 1), out _).ShouldBeFalse(what);
            JournalSegmentFormat.TryParseLine(line.AsSpan(1), out _).ShouldBeFalse(what);
            JournalSegmentFormat.TryParseLine([.. line.AsSpan(0, line.Length - 2), (byte)'\n'], out _).ShouldBeFalse(what);
            JournalSegmentFormat.TryParseLine([.. line.AsSpan(0, line.Length - 1), (byte)'0', (byte)'\n'], out _).ShouldBeFalse(what);
            JournalSegmentFormat.TryParseLine([.. line, (byte)'\n'], out _).ShouldBeFalse(what);

            // The line of one kind under the letter of each other kind is a line only where the two kinds are written alike.
            foreach (var kind in Enum.GetValues<JournalSegmentLineKind>())
            {
                byte[] relabelled = [.. line];
                relabelled[0] = (byte)kind;

                bool isAlike = Shape(kind) == Shape((JournalSegmentLineKind)line[0]);
                JournalSegmentFormat.TryParseLine(relabelled, out var parsed).ShouldBe(isAlike, $"'{what}' as {kind}");

                if (isAlike)
                    parsed.Kind.ShouldBe(kind);
            }

            // A kind of the record format that the journal does not have.
            byte[] keep = [.. line];
            keep[0] = (byte)'K';
            JournalSegmentFormat.TryParseLine(keep, out _).ShouldBeFalse(what);
        }

        JournalSegmentFormat.TryParseLine(default, out _).ShouldBeFalse();
        JournalSegmentFormat.TryParseLine("\n"u8, out _).ShouldBeFalse();
        JournalSegmentFormat.TryParseLine("FULCRUMFS JOURNAL 1\n"u8, out _).ShouldBeFalse();

        cases.ShouldBeGreaterThan(1500);
    }

    [TestMethod]
    [DataRow("S 0000000000000000\n", DisplayName = "A transaction ID that is all zeros")]
    [DataRow("A 4f9c2a7d31b8e605 00000000-0000-0000-0000-000000000000\n", DisplayName = "A file ID that is not one")]
    [DataRow("A 4f9c2a7d31b8e605 0f8fad5b-d9cb-169f-a165-70867728950e\n", DisplayName = "A file ID of another version")]
    [DataRow("A 4f9c2a7d31b8e605 0f8fad5bd9cb469fa16570867728950e0000\n", DisplayName = "A file ID without its dashes")]
    [DataRow("P {0f8fad5b-d9cb-469f-a165-7086772895}\n", DisplayName = "A file ID in braces")]
    [DataRow("C 4f9c2a7d31b8e605 20261311T020004Z\n", DisplayName = "A month that does not exist")]
    [DataRow("C 4f9c2a7d31b8e605 20260230T020004Z\n", DisplayName = "A day that does not exist")]
    [DataRow("L 4f9c2a7d31b8e605 20261111T240004Z\n", DisplayName = "An hour that does not exist")]
    [DataRow("B 4f9c2a7d31b8e605 20261111T020060Z\n", DisplayName = "A second that does not exist")]
    [DataRow("C 4f9c2a7d31b8e605 20261111 020004Z\n", DisplayName = "A time without its T")]
    [DataRow("C 4f9c2a7d31b8e605 20261111T020004z\n", DisplayName = "A time with a lowercase z")]
    [DataRow("C 4f9c2a7d31b8e605 2026-11-11T02:00\n", DisplayName = "A time in another form")]
    [DataRow("Q 0f8fad5b-d9cb-469f-a165-70867728950e        42\n", DisplayName = "A run number padded with spaces")]
    [DataRow("Q 0f8fad5b-d9cb-469f-a165-70867728950e +000000042\n", DisplayName = "A run number with a sign")]
    [DataRow("Q 0f8fad5b-d9cb-469f-a165-70867728950e 00000000-1\n", DisplayName = "A negative run number")]
    [DataRow("Q 0f8fad5b-d9cb-469f-a165-70867728950e 000000004a\n", DisplayName = "A run number in hex")]
    [DataRow("A  4f9c2a7d31b8e60 0f8fad5b-d9cb-469f-a165-70867728950e\n", DisplayName = "A transaction ID shifted by a space")]
    [DataRow("S 4f9c2a7d31b8e605\r\n", DisplayName = "A carriage return before the line feed")]
    public void MalformedLine_ThatHasTheLengthAndTheCharactersOfALine_IsNotALine(string text)
    {
        JournalSegmentFormat.TryParseLine(Encoding.ASCII.GetBytes(text), out _).ShouldBeFalse();
    }

    [TestMethod]
    public void CutShortLine_IsEveryStartOfALine_AndNothingElse()
    {
        foreach (byte[] line in GetWellFormedLines())
        {
            for (int length = 1; length < line.Length; length++)
                JournalSegmentFormat.IsCutShortLine(line.AsSpan(0, length)).ShouldBeTrue($"{length} bytes of '{Encoding.ASCII.GetString(line).TrimEnd()}'");

            // As long as a line of its kind, or longer, and without its line feed: not the start of one.
            JournalSegmentFormat.IsCutShortLine([.. line.AsSpan(0, line.Length - 1), (byte)'0']).ShouldBeFalse();
            JournalSegmentFormat.IsCutShortLine([.. line.AsSpan(0, line.Length - 1), (byte)'0', (byte)'0']).ShouldBeFalse();
        }

        JournalSegmentFormat.IsCutShortLine(default).ShouldBeFalse();
        JournalSegmentFormat.IsCutShortLine("K 4f9c"u8).ShouldBeFalse();
        JournalSegmentFormat.IsCutShortLine("FULCRUMFS"u8).ShouldBeFalse();
        JournalSegmentFormat.IsCutShortLine("A 4f9c!"u8).ShouldBeFalse();
        JournalSegmentFormat.IsCutShortLine("a 4f9c"u8).ShouldBeFalse();
    }

    // One well-formed line of each kind.
    private static List<byte[]> GetWellFormedLines() =>
    [
        JournalReaderTestHarness.Bytes(JournalSegmentLine.Add(_tx, _file)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.Delete(_tx, _file)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.Staged(_tx)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.Committed(_tx, _time)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.RollingBack(_tx)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.RolledBackAfterReport(_tx, _time)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.Ended(_tx)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.Lost(_tx, _time)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.ReleasedDeletion(_file)),
        JournalReaderTestHarness.Bytes(JournalSegmentLine.ReportedDeletion(_file, 42)),
    ];

    // The kinds that are written alike but for their letter.
    private static int Shape(JournalSegmentLineKind kind) => kind switch
    {
        JournalSegmentLineKind.Add or JournalSegmentLineKind.Delete => 1,
        JournalSegmentLineKind.Staged or JournalSegmentLineKind.RollingBack or JournalSegmentLineKind.Ended => 2,
        JournalSegmentLineKind.Committed or JournalSegmentLineKind.RolledBackAfterReport or JournalSegmentLineKind.Lost => 3,
        JournalSegmentLineKind.ReleasedDeletion => 4,
        _ => 5,
    };
}
