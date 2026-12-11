using System.Globalization;
using FulcrumFS.Journal;

namespace FulcrumFS;

// A journal directory of its own, with what a test of the reader and the carry needs: lines, the bytes of a segment or a carry, files written as they
// stand, and a reading of the input in both passes.
internal sealed class JournalReaderTestHarness
{
    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly string _run = Guid.NewGuid().ToString("N")[..8];

    private static int _counter;

    public JournalReaderTestHarness()
    {
        string name = "JournalReader_" + _run + "_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);

        Directory = _appDir.CombineDirectory(name, PathOptions.None).CombineDirectory("journal", PathOptions.None);
        Directory.Create();
    }

    public IAbsoluteDirectoryPath Directory { get; }

    // The transaction whose ID spells the number.
    public static JournalTransactionId Tx(int number) => new((ulong)number);

    public static Guid NewFile() => Guid.NewGuid();

    // A time to the second, as a line holds one.
    public static DateTime Time(int seconds) => new DateTime(2026, 11, 11, 2, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);

    // The bytes of lines, as they stand in a segment or a carry after its header.
    public static byte[] Bytes(params JournalSegmentLine[] lines)
    {
        byte[] bytes = new byte[JournalSegmentFormat.GetLength(lines)];
        JournalSegmentFormat.Write(bytes, lines).ShouldBe(bytes.Length);

        return bytes;
    }

    // The whole content of a segment or a carry that holds the lines.
    public static byte[] Content(params JournalSegmentLine[] lines) => [.. JournalSegment.Header, .. Bytes(lines)];

    // What the state lines among the lines give each transaction, in the order they stand.
    public static Dictionary<JournalTransactionId, JournalReadStatus> Fold(IEnumerable<JournalSegmentLine> lines)
    {
        var transactions = new Dictionary<JournalTransactionId, JournalReadStatus>();

        foreach (var line in lines)
        {
            if (line.Transaction.IsDefault)
                continue;

            transactions[line.Transaction] = transactions.TryGetValue(line.Transaction, out var status) ? status.Apply(line) : JournalReadStatus.Start(line);
        }

        return transactions;
    }

    public IAbsoluteFilePath WriteSegment(long number, byte[] content) => Write(JournalFileName.Segment(number), content);

    public IAbsoluteFilePath WriteSegment(long number, params JournalSegmentLine[] lines) => WriteSegment(number, Content(lines));

    public IAbsoluteFilePath WriteCarry(long number, byte[] content) => Write(JournalFileName.Carry(number), content);

    public IAbsoluteFilePath WriteCarry(long number, params JournalSegmentLine[] lines) => WriteCarry(number, Content(lines));

    public IAbsoluteFilePath Write(string fileName, byte[] content)
    {
        var file = Directory.CombineFile(fileName, PathOptions.None);
        File.WriteAllBytes(file.PathExport, content);

        return file;
    }

    // The names of the files in the journal directory, in order.
    public List<string> FileNames() => [.. Directory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];

    public byte[] ReadBytes(string fileName) => File.ReadAllBytes(Directory.CombineFile(fileName, PathOptions.None).PathExport);

    public JournalListing List() => JournalListing.Read(Directory);

    // Lists the directory and reads its input in both passes.
    public Reading Read(int bufferSize = JournalReader.DefaultBufferSize) => Read(List(), bufferSize);

    public static Reading Read(JournalListing listing, int bufferSize = JournalReader.DefaultBufferSize)
    {
        using var reader = new JournalReader(listing, bufferSize);
        reader.ReadStates();

        var lines = new List<JournalSegmentLine>();
        var statuses = new List<JournalReadStatus>();

        while (reader.TryReadLine(out var line, out var status))
        {
            lines.Add(line);
            statuses.Add(status);
        }

        reader.TryReadLine(out _, out _).ShouldBeFalse();
        reader.LineCount.ShouldBe(lines.Count);

        return new Reading(reader.IsDamaged, lines, statuses, new(reader.Transactions), reader.GetDamagedFiles());
    }

    // A reader of the listing's input that has made both passes, as a caller has one when it completes its carry.
    public static JournalReader ReadToEnd(JournalListing listing, int bufferSize = JournalReader.DefaultBufferSize)
    {
        var reader = new JournalReader(listing, bufferSize);
        reader.ReadStates();

        while (reader.TryReadLine(out _, out _))
        {
        }

        reader.IsCompleted.ShouldBeTrue();
        return reader;
    }

    // Writes a carry that holds the specified lines from the listing's input, completes it and moves it into place, which is what a session start
    // and a run have done before they delete their input.
    public static JournalCarryWriter PutCarryInPlace(JournalListing listing, params JournalSegmentLine[] lines)
    {
        using var reader = ReadToEnd(listing);
        var carry = JournalCarryWriter.Create(reader);

        foreach (var line in lines)
            carry.Write(line);

        carry.Complete();
        carry.TryMoveIntoPlace().Status.ShouldBe(FileMoveStatus.Moved);

        return carry;
    }

    private IAbsoluteFilePath Write(JournalFileName name, byte[] content) => Write(name.ToString(), content);

    // What a reading of the input came to: whether it holds damage, the lines of the second pass in order, the status each came with, and the
    // status of every transaction of the first pass.
    public sealed record Reading(
        bool IsDamaged,
        List<JournalSegmentLine> Lines,
        List<JournalReadStatus> Statuses,
        Dictionary<JournalTransactionId, JournalReadStatus> Transactions,
        List<JournalFileName> DamagedFiles)
    {
        public JournalReadState StateOf(JournalTransactionId transaction) => Transactions[transaction].State;
    }
}
