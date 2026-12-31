using FulcrumFS.Journal;
using static FulcrumFS.RepoReportTestHarness;

namespace FulcrumFS;

// The sort on disk behind the report of a run: pieces in the journal directory that are merged in rounds, and what becomes of them when the sort ends, fails,
// is cancelled or is interrupted.
[PrefixTestClass]
public sealed class RepoReportSortTests
{
    private static readonly RepoReportOptions _small =
        new() { MaxBufferedCandidates = 10, MaxOpenPieces = 3, PieceBufferSize = RepoReportPiece.MaxRecordLength };

    [TestMethod]
    [DataRow(10, 3, RepoReportPiece.MaxRecordLength)]
    [DataRow(7, 2, 300)]
    [DataRow(100, 16, 1000)]
    [DataRow(1000, 4, 64 * 1024)]
    public void CandidatesOfManyPieces_AreGivenAsASortInMemoryGivesThem(int maxBuffered, int maxOpen, int bufferSize)
    {
        var h = new RepoReportTestHarness();
        var options = new RepoReportOptions { MaxBufferedCandidates = maxBuffered, MaxOpenPieces = maxOpen, PieceBufferSize = bufferSize };
        var candidates = MakeCandidates(3000, seed: maxBuffered);
        var pieces = new HashSet<string>();
        int mostFiles = 0;

        using var sort = new RepoReportSort(h.Directory, options, CancellationToken.None);

        sort.WritingHook = file =>
        {
            if (pieces.Add(file.Name))
                mostFiles = Math.Max(mostFiles, h.FileNames().Count);
        };

        foreach (var candidate in candidates)
            sort.Add(candidate);

        int firstPieces = (candidates.Count + maxBuffered - 1) / maxBuffered;

        sort.Complete();

        // One piece for each full buffer and one for the rest. Each merge into one takes the place of the pieces that it merged, which are deleted, and no more
        // are left than can be open at once.
        int merges = firstPieces <= maxOpen ? 0 : (firstPieces - maxOpen + maxOpen - 2) / (maxOpen - 1);

        pieces.Count.ShouldBe(firstPieces + merges);
        pieces.ShouldAllBe(n => JournalTemporaryFile.IsName(n));
        mostFiles.ShouldBeLessThanOrEqualTo(firstPieces + 1);
        h.FileNames().Count.ShouldBeInRange(2, maxOpen);

        ReadAll(sort).ShouldBe(Sorted(candidates));
        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public void LargeReport_IsTheSameWhateverIsHeldInMemory()
    {
        var h = new RepoReportTestHarness();
        var candidates = new List<RepoReportCandidate>();
        var random = new Random(1);

        for (int i = 0; i < 1500; i++)
        {
            var file = h.NewFile((RepoReportGroup)random.Next(4));

            if (random.Next(4) is 0)
                h.ListInLostFile(file);

            for (int count = random.Next(1, 6); count > 0; count--)
                candidates.Add(MakeCandidate(file, random));
        }

        candidates = [.. candidates.OrderBy(_ => random.Next())];

        // The options of a run hold all of it in memory.
        var expected = h.Report(candidates);

        expected.Count.ShouldBeGreaterThan(500);
        h.Report(candidates, _small).ShouldBe(expected);
        h.Report(candidates, new RepoReportOptions { MaxBufferedCandidates = 97 }).ShouldBe(expected);
    }

    [TestMethod]
    public void CandidatesThatFitInMemory_WriteNoFile_AndOneMoreDoes()
    {
        var h = new RepoReportTestHarness();
        var candidates = MakeCandidates(11, seed: 1);

        foreach (int count in (int[])[0, 1, 10, 11])
        {
            int writes = 0;

            using var sort = new RepoReportSort(h.Directory, _small, CancellationToken.None);
            sort.WritingHook = _ => writes++;

            foreach (var candidate in candidates[..count])
                sort.Add(candidate);

            sort.Complete();
            (writes > 0).ShouldBe(count > 10);
            ReadAll(sort).ShouldBe(Sorted(candidates[..count]));
        }

        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public void PiecesThatAnInterruptedRunLeft_AreTemporaryFilesOfTheJournal_AndGoWithThem()
    {
        var h = new RepoReportTestHarness();
        var candidates = MakeCandidates(95, seed: 2);

        // A process that ended here disposes nothing.
        var interrupted = new RepoReportSort(h.Directory, _small, CancellationToken.None);

        foreach (var candidate in candidates)
            interrupted.Add(candidate);

        var left = h.FileNames();
        left.Count.ShouldBe(9);

        // The next run finds them in its listing of the journal, before it writes a piece of its own, and takes none of them for input.
        var listing = h.List();

        listing.TemporaryFiles.ShouldBe(left, ignoreOrder: true);
        listing.IsEmpty.ShouldBeTrue();

        using (var next = new RepoReportSort(h.Directory, _small, CancellationToken.None))
        {
            foreach (var candidate in candidates)
                next.Add(candidate);

            listing.DeleteTemporaryFiles().ShouldBe(0);
            h.FileNames().Count.ShouldBe(9);
            h.FileNames().ShouldNotContain(n => left.Contains(n));

            next.Complete();
            ReadAll(next).ShouldBe(Sorted(candidates));
        }

        h.FileNames().ShouldBeEmpty();

        // A run whose pieces another instance has removed fails, and does not report what is left.
        Should.Throw<IOException>(interrupted.Complete);
        Should.Throw<ObjectDisposedException>(() => interrupted.TryRead(out _));
        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public void WriteThatFails_WhicheverItIs_FailsTheSort_AndLeavesNoFile()
    {
        var h = new RepoReportTestHarness();
        var candidates = MakeCandidates(60, seed: 3);

        for (int failing = 1; ; failing++)
        {
            int writes = 0;
            var pieces = new HashSet<string>();

            // Not disposed, so that what is gone afterwards was removed by the call that failed.
            var sort = new RepoReportSort(h.Directory, _small, CancellationToken.None);

            sort.WritingHook = file =>
            {
                pieces.Add(file.Name);

                if (++writes == failing)
                    throw new IOException("The volume is full.");
            };

            try
            {
                foreach (var candidate in candidates)
                    sort.Add(candidate);

                sort.Complete();
            }
            catch (IOException ex) when (ex.Message is "The volume is full.")
            {
                h.FileNames().ShouldBeEmpty($"write {failing}");
                Should.Throw<ObjectDisposedException>(() => sort.Add(candidates[0]));
                Should.Throw<ObjectDisposedException>(sort.Complete);

                continue;
            }

            // Every write has failed once by now: those of the six pieces that the buffer was written to, and of the two that others were merged into.
            pieces.Count.ShouldBe(8);
            writes.ShouldBe(failing - 1);
            ReadAll(sort).ShouldBe(Sorted(candidates));

            break;
        }

        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public void Cancellation_StopsTheAdding_TheMergingAndTheReading_AndLeavesNoFile()
    {
        var h = new RepoReportTestHarness();
        var candidates = MakeCandidates(60, seed: 4);

        // While candidates are added.
        using (var cancellation = new CancellationTokenSource())
        {
            var sort = new RepoReportSort(h.Directory, _small, cancellation.Token);

            foreach (var candidate in candidates)
                sort.Add(candidate);

            h.FileNames().ShouldNotBeEmpty();
            cancellation.Cancel();

            Should.Throw<OperationCanceledException>(() => sort.Add(candidates[0]));
            h.FileNames().ShouldBeEmpty();
        }

        // In the middle of a merge into one: after the pieces of the buffer have been written.
        using (var cancellation = new CancellationTokenSource())
        {
            var sort = new RepoReportSort(h.Directory, _small, cancellation.Token);
            var pieces = new HashSet<string>();

            sort.WritingHook = file =>
            {
                if (pieces.Add(file.Name) && pieces.Count is 7)
                    cancellation.Cancel();
            };

            foreach (var candidate in candidates)
                sort.Add(candidate);

            Should.Throw<OperationCanceledException>(sort.Complete);
            pieces.Count.ShouldBe(7);
            h.FileNames().ShouldBeEmpty();
        }

        // While the lines of a report are read.
        using (var cancellation = new CancellationTokenSource())
        {
            var report = new RepoReport(h.Directory, _small, cancellation.Token);

            foreach (var candidate in candidates)
                report.Add(candidate);

            report.Complete(h.UnresolvedFiles, static _ => RepoReportGroup.InFiles);
            report.TryRead(out _).ShouldBeTrue();
            h.FileNames().ShouldNotBeEmpty();
            cancellation.Cancel();

            Should.Throw<OperationCanceledException>(() => ReadAll(report));
            Should.Throw<ObjectDisposedException>(() => report.TryRead(out _));
            h.FileNames().ShouldBeEmpty();
        }
    }

    [TestMethod]
    public void ReportThatIsGivenUpInTheMiddle_LeavesNoFile()
    {
        var h = new RepoReportTestHarness();

        var report = new RepoReport(h.Directory, _small, CancellationToken.None);

        foreach (var candidate in MakeCandidates(60, seed: 5))
            report.Add(candidate);

        report.Complete(h.UnresolvedFiles, static _ => RepoReportGroup.InFiles);
        report.TryRead(out _).ShouldBeTrue();
        h.FileNames().ShouldNotBeEmpty();

        report.Dispose();
        report.Dispose();

        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow("cut short inside a record")]
    [DataRow("cut short after a record")]
    [DataRow("no kind")]
    [DataRow("no file ID")]
    [DataRow("another file")]
    [DataRow("a variant ID where there is none")]
    public void PieceThatDoesNotHoldWhatWasWritten_FailsTheSort_AndLeavesNoFile(string damage)
    {
        const int RecordLength = 18;

        var h = new RepoReportTestHarness();
        var sort = new RepoReportSort(h.Directory, _small, CancellationToken.None);

        for (int i = 0; i < 25; i++)
            sort.Add(Added(Guid.NewGuid()));

        string path = h.Directory.CombineFile(h.FileNames()[0], PathOptions.None).PathExport;
        byte[] content = File.ReadAllBytes(path);
        content.Length.ShouldBe(10 * RecordLength);

        const int Record = 5 * RecordLength;

        switch (damage)
        {
            case "cut short inside a record":
                content = content[..^1];
                break;

            case "cut short after a record":
                content = content[..^RecordLength];
                break;

            case "no kind":
                content[Record] = 0;
                break;

            case "no file ID":
                content.AsSpan(Record + 1, 16).Clear();
                break;

            case "another file":
                // One that comes before the file of the record before it.
                content.AsSpan(Record + 1, 6).Clear();
                break;

            default:
                content[Record + RecordLength - 1] = 3;
                break;
        }

        File.WriteAllBytes(path, content);

        Should.Throw<InvalidDataException>(() =>
        {
            sort.Complete();
            ReadAll(sort);
        });

        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public void Options_OutOfRange_AreRefused()
    {
        var h = new RepoReportTestHarness();

        RepoReportOptions[] refused =
        [
            new() { MaxBufferedCandidates = 0 },
            new() { MaxOpenPieces = 1 },
            new() { PieceBufferSize = RepoReportPiece.MaxRecordLength - 1 },
        ];

        foreach (var options in refused)
            Should.Throw<ArgumentOutOfRangeException>(() => new RepoReportSort(h.Directory, options, CancellationToken.None));
    }

    private static List<RepoReportCandidate> ReadAll(RepoReportSort sort)
    {
        var candidates = new List<RepoReportCandidate>();

        while (sort.TryRead(out var candidate))
            candidates.Add(candidate);

        sort.TryRead(out _).ShouldBeFalse();

        // One that was added more than once can come more than once, next to itself.
        return [.. candidates.Where((c, i) => i is 0 || c != candidates[i - 1])];
    }

    private static void ReadAll(RepoReport report)
    {
        while (report.TryRead(out _))
        {
        }
    }

    // By the text of the shard and of the ID, which is not how the sort compares.
    private static List<RepoReportCandidate> Sorted(IEnumerable<RepoReportCandidate> candidates)
    {
        return
        [
            .. candidates.Distinct()
                .OrderBy(c => c.FileGuid.ToString("D")[9..13], StringComparer.Ordinal)
                .ThenBy(c => c.FileGuid.ToString("D"), StringComparer.Ordinal)
                .ThenBy(c => c.Kind)
                .ThenBy(c => c.VariantId, StringComparer.Ordinal),
        ];
    }

    // Candidates of every kind, several for many of the files and some more than once.
    private static List<RepoReportCandidate> MakeCandidates(int count, int seed)
    {
        var random = new Random(seed);
        var files = Enumerable.Range(0, (count / 3) + 1).Select(_ => Guid.NewGuid()).ToList();

        return [.. Enumerable.Range(0, count).Select(_ => MakeCandidate(files[random.Next(files.Count)], random))];
    }

    private static RepoReportCandidate MakeCandidate(Guid file, Random random)
    {
        var kind = (RepoReportCandidateKind)random.Next((int)RepoReportCandidateKind.BeingAdded, (int)RepoReportCandidateKind.VariantChanged + 1);

        if (kind is not RepoReportCandidateKind.VariantChanged)
            return RepoReportCandidate.ForFile(kind, file);

        int length = random.Next(3) is 0 ? random.Next(1, TouchMarker.MaxVariantIdLength + 1) : 1;
        return Variant(file, new string((char)random.Next('a', 'e'), length));
    }
}
