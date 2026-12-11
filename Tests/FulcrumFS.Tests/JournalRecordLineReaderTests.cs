using System.Globalization;
using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The reader that goes through a record with a buffer of a fixed size. It has to say of every content what the reader of a whole record says of it, and
// give the same lines, whatever the size of its buffer.
[PrefixTestClass]
public sealed class JournalRecordLineReaderTests
{
    // The smallest buffer, one that no line boundary falls on evenly, and sizes around those of a line and of a few lines.
    private static readonly int[] _bufferSizes = [JournalRecordLineReader.MinBufferSize, 65, 77, 100, 128, 257, 4096];

    private static readonly IAbsoluteDirectoryPath _directory = CreateDirectory();

    private static int _counter;

    [ClassCleanup]
    public static void DeleteDirectory()
    {
        try
        {
            _directory.Delete(recursive: true);
        }
        catch (IOException)
        {
            // Something is still looking at it. It is in the output directory of the tests, and goes with that.
        }
    }

    [TestMethod]
    public void EveryContent_IsReadAsTheReaderOfAWholeRecordReadsIt()
    {
        int cases = 0;

        foreach (byte[] content in GetContents())
        {
            var file = WriteFile(content);
            var expected = ReadWhole(content);

            foreach (int bufferSize in _bufferSizes)
            {
                var actual = ReadBounded(file, bufferSize);
                string what = $"buffer of {bufferSize} bytes over {Describe(content)}";

                actual.IsDamaged.ShouldBe(expected.IsDamaged, what);
                actual.HasTornTail.ShouldBe(expected.HasTornTail, what);
                actual.CompleteLength.ShouldBe(expected.CompleteLength, what);
                actual.LineCount.ShouldBe(expected.LineCount, what);
                actual.Lines.ShouldBe(expected.Lines, what);
            }

            file.Delete();
            cases++;
        }

        cases.ShouldBeGreaterThan(500);
    }

    [TestMethod]
    public void RecordFarLargerThanTheBuffer_IsReadLineForLine()
    {
        var lines = MakeLines(20_000);
        var file = WriteFile(JournalTestSupport.GetContent(lines));

        using var reader = new JournalRecordLineReader(JournalRecordLineReader.MinBufferSize);
        reader.Open(file);

        reader.IsDamaged.ShouldBeFalse();
        reader.HasTornTail.ShouldBeFalse();
        reader.LineCount.ShouldBe(lines.Length);
        reader.CompleteLength.ShouldBe(file.Length);

        int index = 0;

        while (reader.TryRead(out var line))
            line.ShouldBe(lines[index++]);

        index.ShouldBe(lines.Length);
        reader.TryRead(out _).ShouldBeFalse();
    }

    [TestMethod]
    public void LargeRecordThatIsDamagedAtItsEnd_IsKnownToBeDamagedBeforeALineIsRead()
    {
        var lines = MakeLines(500);
        byte[] content = [.. JournalTestSupport.GetContent(lines), .. "this is not a line\n"u8];
        var file = WriteFile(content);

        using var reader = new JournalRecordLineReader(JournalRecordLineReader.MinBufferSize);
        reader.Open(file);

        // The whole record has been inspected, though it is many times the buffer.
        reader.IsDamaged.ShouldBeTrue();
        reader.CompleteLength.ShouldBe(0);
        reader.LineCount.ShouldBe(lines.Length);

        var salvaged = new List<JournalLine>();

        while (reader.TryRead(out var line))
            salvaged.Add(line);

        salvaged.ShouldBe(lines);
    }

    [TestMethod]
    public void StretchWithNoLineFeedThatIsLongerThanTheBuffer_IsPassedOver_AndTheLinesAfterItAreSalvaged()
    {
        var before = MakeLines(3);
        var after = MakeLines(4);

        byte[] content =
        [
            .. JournalTestSupport.GetContent(before),
            .. Enumerable.Repeat((byte)'x', 5000),
            JournalRecordFormat.LineFeed,
            .. JournalTestSupport.GetContent(after).AsSpan(JournalRecordFormat.Header.Length),
        ];

        var file = WriteFile(content);
        var expected = ReadWhole(content);

        expected.IsDamaged.ShouldBeTrue();
        expected.Lines.ShouldBe([.. before, .. after]);

        foreach (int bufferSize in _bufferSizes)
            ReadBounded(file, bufferSize).Lines.ShouldBe(expected.Lines, $"buffer of {bufferSize} bytes");
    }

    [TestMethod]
    public void EndOfAStretchThatIsTooLongToBeALine_IsNotTakenForALine_WhenTheBufferBeginsThere()
    {
        var file = JournalLine.Delete(NewFile());
        byte[] line = JournalTestSupport.GetContent(file)[JournalRecordFormat.Header.Length..];

        foreach (int bufferSize in _bufferSizes)
        {
            // Something with no line feed that runs to the very end of the first buffer, and then, with no line feed between them, what would be a
            // well-formed line if it stood alone. It is the end of one long stretch, and the buffer that is filled next begins exactly at it.
            byte[] content =
            [
                .. JournalRecordFormat.Header,
                .. Enumerable.Repeat((byte)'x', bufferSize - JournalRecordFormat.Header.Length),
                .. line,
            ];

            var expected = ReadWhole(content);
            var actual = ReadBounded(WriteFile(content), bufferSize);

            expected.Lines.ShouldBeEmpty();
            actual.IsDamaged.ShouldBeTrue();
            actual.LineCount.ShouldBe(0, $"buffer of {bufferSize} bytes");
            actual.Lines.ShouldBeEmpty($"buffer of {bufferSize} bytes");
        }
    }

    [TestMethod]
    public void TailOfZeroBytesThatIsLongerThanTheBuffer_IsATornTail_UnlessSomethingFollowsIt()
    {
        var lines = MakeLines(5);
        byte[] complete = JournalTestSupport.GetContent(lines);
        byte[] zeros = new byte[10_000];

        var torn = WriteFile([.. complete, .. zeros]);
        var damaged = WriteFile([.. complete, .. zeros, (byte)'A']);

        foreach (int bufferSize in _bufferSizes)
        {
            var tornRead = ReadBounded(torn, bufferSize);

            tornRead.IsDamaged.ShouldBeFalse();
            tornRead.HasTornTail.ShouldBeTrue();
            tornRead.CompleteLength.ShouldBe(complete.Length);
            tornRead.Lines.ShouldBe(lines);

            ReadBounded(damaged, bufferSize).IsDamaged.ShouldBeTrue();
        }
    }

    [TestMethod]
    public void Reader_IsOpenedOnOneRecordAfterAnother()
    {
        var first = MakeLines(300);
        var second = MakeLines(2);
        var firstFile = WriteFile(JournalTestSupport.GetContent(first));
        var secondFile = WriteFile(JournalTestSupport.GetContent(second));
        var damagedFile = WriteFile("garbage\n"u8);

        using var reader = new JournalRecordLineReader(128);

        // The first is left half read, and the damaged one in the middle of its lines.
        reader.Open(firstFile);
        reader.TryRead(out _).ShouldBeTrue();

        reader.Open(damagedFile);
        reader.IsDamaged.ShouldBeTrue();
        reader.LineCount.ShouldBe(0);
        reader.TryRead(out _).ShouldBeFalse();

        reader.Open(secondFile);
        reader.IsDamaged.ShouldBeFalse();
        reader.LineCount.ShouldBe(2);
        ReadAll(reader).ShouldBe(second);

        reader.Open(firstFile);
        ReadAll(reader).ShouldBe(first);

        reader.Close();
        reader.IsOpen.ShouldBeFalse();
    }

    [TestMethod]
    public void RecordThatIsNotThere_ThrowsAndLeavesTheReaderClosed()
    {
        var missing = _directory.CombineFile("missing.done", PathOptions.None);
        using var reader = new JournalRecordLineReader();

        Should.Throw<FileNotFoundException>(() => reader.Open(missing));

        reader.IsOpen.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => reader.TryRead(out _));
    }

    [TestMethod]
    public void RecordWhoseDeletionIsPending_ThrowsThatItIs()
    {
        var file = WriteFile(JournalTestSupport.GetContent(MakeLines(1)));

        using (JournalTestSupport.DeleteAndKeepPending(file))
        {
            using var reader = new JournalRecordLineReader();
            Should.Throw<FileDeletePendingException>(() => reader.Open(file));
            reader.IsOpen.ShouldBeFalse();
        }
    }

    [TestMethod]
    public void RecordThatGotShorterAfterItWasInspected_IsAnIOFailure_AndIsNeverReadShort()
    {
        var lines = MakeLines(400);
        var file = WriteFile(JournalTestSupport.GetContent(lines));

        using var reader = new JournalRecordLineReader(JournalRecordLineReader.MinBufferSize);
        reader.Open(file);
        reader.LineCount.ShouldBe(400);

        using (var stream = new FileStream(file.PathExport, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            stream.SetLength(JournalRecordFormat.Header.Length + (10 * JournalRecordFormat.ShortLineLength) + 5);

        int read = 0;

        Should.Throw<IOException>(() =>
        {
            while (reader.TryRead(out _))
                read++;
        });

        // The lines that are still there are read, and the reader does not say that the record ends where it now does.
        read.ShouldBeLessThanOrEqualTo(10);
    }

    [TestMethod]
    public void OpenReader_BlocksNoAppendNoRenameAndNoDeletion()
    {
        var file = WriteFile(JournalTestSupport.GetContent(MakeLines(3)));
        var renamed = _directory.CombineFile(file.Name + ".renamed", PathOptions.None);

        using var reader = new JournalRecordLineReader();
        reader.Open(file);

        using (var handle = file.OpenHandle(FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            RandomAccess.Write(handle, "x"u8, RandomAccess.GetLength(handle));

        file.TryMoveToExclusive(renamed).Status.ShouldBe(FileMoveStatus.Moved);
        renamed.TryDelete().Status.ShouldBeOneOf(FileDeleteStatus.Deleted, FileDeleteStatus.DeletePending);

        // The record is read as it was when it was opened.
        ReadAll(reader).Count.ShouldBe(3);
    }

    [TestMethod]
    public void BufferSmallerThanTheSmallest_IsRefused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalRecordLineReader(JournalRecordLineReader.MinBufferSize - 1));
    }

    [TestMethod]
    public void DisposedReader_CannotBeOpened()
    {
        var file = WriteFile(JournalTestSupport.GetContent(MakeLines(1)));
        var reader = new JournalRecordLineReader();

        reader.Dispose();
        reader.Dispose();

        Should.Throw<ObjectDisposedException>(() => reader.Open(file));
    }

    private static List<JournalLine> ReadAll(JournalRecordLineReader reader)
    {
        var lines = new List<JournalLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        return lines;
    }

    private static Reading ReadWhole(ReadOnlySpan<byte> content)
    {
        var reader = new JournalRecordReader(content);
        var lines = new List<JournalLine>();

        var reading = new Reading(reader.IsDamaged, reader.HasTornTail, reader.CompleteLength, reader.LineCount, lines);

        foreach (var line in reader)
            lines.Add(line);

        return reading;
    }

    private static Reading ReadBounded(IAbsoluteFilePath file, int bufferSize)
    {
        using var reader = new JournalRecordLineReader(bufferSize);
        reader.Open(file);

        return new Reading(reader.IsDamaged, reader.HasTornTail, reader.CompleteLength, reader.LineCount, ReadAll(reader));
    }

    private static JournalLine[] MakeLines(int count)
    {
        var lines = new JournalLine[count];

        for (int i = 0; i < count; i++)
        {
            var file = FileId.CreateSequential().Guid;

            lines[i] = (i % 4) switch
            {
                0 => JournalLine.Delete(file),
                1 => JournalLine.Add(file),
                2 => JournalLine.Stuck(file, 1_000_000_000L + i),
                _ => JournalLine.Keep(file),
            };
        }

        return lines;
    }

    // What a crash, a power loss and damage make of records, and a few hundred contents made by changing and cutting well-formed ones at random.
    private static IEnumerable<byte[]> GetContents()
    {
        byte[] header = JournalRecordFormat.Header.ToArray();

        yield return [];
        yield return header;

        // A header that a crash cut short, alone and followed by zero bytes, and one that is not a header.
        for (int length = 1; length < header.Length; length++)
        {
            yield return header[..length];
            yield return [.. header[..length], .. new byte[3]];
            yield return [.. header[..length], .. new byte[200]];
        }

        yield return new byte[1];
        yield return new byte[500];
        yield return "FULCRUMFS RECORD 2\n"u8.ToArray();
        yield return "fulcrumfs record 1\n"u8.ToArray();

        foreach (int count in (int[])[0, 1, 2, 3, 7, 40, 200])
        {
            var lines = MakeLines(count);
            byte[] complete = JournalTestSupport.GetContent(lines);
            byte[] withoutHeader = complete[header.Length..];

            yield return complete;
            yield return withoutHeader;

            // Zero bytes after the last complete line, which an append that was not flushed can leave.
            foreach (int zeros in (int[])[1, 10, 63, 64, 65, 1000])
            {
                yield return [.. complete, .. new byte[zeros]];
                yield return [.. complete, .. new byte[zeros], (byte)'D'];
                yield return [.. complete, .. new byte[zeros], JournalRecordFormat.LineFeed];
            }

            // A line that a crash cut short, of each kind, at each length, alone and followed by zero bytes.
            foreach (var tornLine in (JournalLine[])[JournalLine.Delete(NewFile()), JournalLine.Stuck(NewFile(), 42)])
            {
                byte[] bytes = JournalTestSupport.GetContent(tornLine)[header.Length..];

                for (int length = 1; length < bytes.Length; length += count is 3 ? 1 : 7)
                {
                    yield return [.. complete, .. bytes[..length]];
                    yield return [.. complete, .. bytes[..length], .. new byte[5]];
                    yield return [.. complete, .. bytes[..length], .. new byte[300]];
                }

                // A line with everything but its line feed, and one with something in place of it.
                yield return [.. complete, .. bytes[..^1], (byte)' '];
                yield return [.. complete, .. bytes[..^1], (byte)'\r', JournalRecordFormat.LineFeed];
            }

            // Damage: something that is not a line between two lines, at the start and at the end.
            foreach (byte[] damage in (byte[][])["not a line\n"u8.ToArray(), "\n"u8.ToArray(), "X\n"u8.ToArray(), new byte[40], [.. new byte[40], (byte)'\n']])
            {
                yield return [.. complete, .. damage, .. withoutHeader];
                yield return [.. damage, .. complete];
                yield return [.. complete, .. damage];
                yield return [.. header, .. damage, .. withoutHeader];
            }

            // A line that is well formed but for its file ID.
            yield return [.. complete, .. Encoding.ASCII.GetBytes($"D {Guid.NewGuid().ToString("D").ToUpperInvariant()}\n"), .. withoutHeader];
            yield return [.. complete, .. Encoding.ASCII.GetBytes($"D {Guid.Empty:D}\n"), .. withoutHeader];
            yield return [.. complete, .. Encoding.ASCII.GetBytes($"S {NewFile():D} 12345\n"), .. withoutHeader];
            yield return [.. complete, .. Encoding.ASCII.GetBytes($"Z {NewFile():D}\n"), .. withoutHeader];
        }

        // Well-formed records with bytes changed and with their ends cut off, from a fixed seed.
        var random = new Random(20261113);

        for (int i = 0; i < 300; i++)
        {
            byte[] content = JournalTestSupport.GetContent(MakeLines(random.Next(1, 30)));
            int changes = random.Next(0, 4);

            for (int change = 0; change < changes; change++)
            {
                content[random.Next(content.Length)] = random.Next(6) switch
                {
                    0 => 0,
                    1 => JournalRecordFormat.LineFeed,
                    2 => (byte)'A',
                    3 => (byte)' ',
                    _ => (byte)random.Next(256),
                };
            }

            yield return random.Next(3) is 0 ? content[..random.Next(content.Length + 1)] : content;
        }
    }

    private static Guid NewFile() => FileId.CreateSequential().Guid;

    private static string Describe(byte[] content)
    {
        string text = Encoding.Latin1.GetString(content, 0, Math.Min(content.Length, 120)).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\0", "\\0", StringComparison.Ordinal);
        return $"{content.Length} bytes: {text}";
    }

    private static IAbsoluteFilePath WriteFile(ReadOnlySpan<byte> content)
    {
        var file = _directory.CombineFile("record" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture), PathOptions.None);
        File.WriteAllBytes(file.PathExport, content);

        return file;
    }

    private static IAbsoluteDirectoryPath CreateDirectory()
    {
        var directory = DirectoryPath.GetAppBase().CombineDirectory("JournalRecordLineReader_" + Guid.NewGuid().ToString("N")[..8], PathOptions.None);
        directory.Create();

        return directory;
    }

    private sealed record Reading(bool IsDamaged, bool HasTornTail, long CompleteLength, long LineCount, List<JournalLine> Lines);
}
