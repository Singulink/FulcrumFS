using System.Diagnostics;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;
using static FulcrumFS.RepoReportTestHarness;

namespace FulcrumFS;

// The independent review of slice P2: the merge of a report against a table of the rules of the plan's 7.2 that was written before the code was read, over
// every sequence of candidates of one file and every split of it into pieces; the sort around its thresholds; faults at every place; and what a run makes of
// a piece that could not be written. What a report that has failed says, and how each such run backs off, is in RepoReportFailureTests.
[PrefixTestClass]
public sealed class RepoReportReviewTests
{
    private const int SymbolCount = 8;

    private static readonly RepoReportGroup[] _groups = Enum.GetValues<RepoReportGroup>();

    public TestContext TestContext { get; set; } = null!;

    // Which lost files list the file: none, one, one that is gone, or one that is gone and one that is not, in either order.
    private enum Listing
    {
        None,
        Listed,
        Gone,
        GoneThenListed,
        ListedThenGone,
    }

    // Every sequence of up to four candidates (up to FULCRUMFS_REVIEW_LENGTH if that is set) out of the six kinds about a file and two variants, which is every
    // multiset of them in every order of arrival; each cut in every way into pieces; for each place of the group and each listing; merged at once, in rounds
    // of two, and in memory.
    [TestMethod]
    public void EverySequenceOfCandidates_InEverySplitIntoPieces_ComesToTheLinesOfThePlansTable()
    {
        int maxLength = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_REVIEW_LENGTH"), out int set) ? set : 4;
        long cases = 0;
        long multisets = 0;
        var random = new Random(1);

        for (int length = 1; length <= maxLength; length++)
        {
            int sequences = (int)Math.Pow(SymbolCount, length);
            multisets += CountMultisets(length);

            foreach (var group in _groups)
            {
                foreach (var listing in Enum.GetValues<Listing>())
                {
                    var h = new RepoReportTestHarness();
                    var files = new Guid[sequences];
                    var expected = new Dictionary<Guid, string>(sequences);

                    for (int s = 0; s < sequences; s++)
                    {
                        files[s] = NewGuid(random);
                        List(h, files[s], listing);
                        expected.Add(files[s], ExpectByThePlan(Symbols(s, length), group, listing is not (Listing.None or Listing.Gone)));
                    }

                    // A set bit is a cut between two candidates.
                    for (int cuts = 0; cuts < 1 << (length - 1); cuts++)
                    {
                        var pieces = Split(files, length, cuts, NewGuid(random), out int pieceSize);
                        var optionsOfCuts = new List<RepoReportOptions>();

                        if (cuts is 0)
                        {
                            optionsOfCuts.Add(new() { MaxBufferedCandidates = pieceSize });
                        }
                        else
                        {
                            optionsOfCuts.Add(new() { MaxBufferedCandidates = pieceSize, MaxOpenPieces = 2 });
                            optionsOfCuts.Add(new() { MaxBufferedCandidates = pieceSize, MaxOpenPieces = 16 });
                        }

                        foreach (var options in optionsOfCuts)
                        {
                            Check(h, pieces, options, group, expected);
                            cases += sequences;
                        }
                    }
                }
            }
        }

        TestContext.WriteLine($"{cases:N0} cases, {multisets:N0} multisets of candidates, up to {maxLength} candidates");
    }

    private static void Check(
        RepoReportTestHarness h, List<RepoReportCandidate> candidates, RepoReportOptions options, RepoReportGroup group, Dictionary<Guid, string> expected)
    {
        using var report = new RepoReport(h.Directory, options, CancellationToken.None);
        int writes = 0;
        report.WritingHook = _ => writes++;

        foreach (var candidate in candidates)
            report.Add(candidate);

        report.Complete(h.UnresolvedFiles, _ => group);
        (writes > 0).ShouldBe(candidates.Count > options.MaxBufferedCandidates);

        var actual = new Dictionary<Guid, string>();
        ChangeSetLine? previous = null;

        while (report.TryRead(out var line))
        {
            if (previous is { } last && !ChangeSetFormat.CanFollow(last, line))
                throw new InvalidOperationException($"{line} cannot follow {last}");

            previous = line;
            actual[line.FileGuid] = actual.GetValueOrDefault(line.FileGuid, string.Empty) + (char)line.Kind + line.VariantId;
        }

        foreach (var (file, letters) in expected)
        {
            if (actual.GetValueOrDefault(file, string.Empty) != letters)
            {
                string arrival = string.Join(", ", candidates.Where(c => c.FileGuid == file).Select(c => $"{c.Kind} {c.VariantId}"));
                throw new InvalidOperationException($"{arrival}; {group}: '{actual.GetValueOrDefault(file)}' and not '{letters}'");
            }
        }

        actual.Keys.ShouldAllBe(f => expected.ContainsKey(f));
        h.FileNames().ShouldBeEmpty();
    }

    // The table, from 7.2 alone. Each row: what has to be among the sources, where the group has to be, and the line; the first that applies wins.
    //
    //   | a transaction that no run reported is adding the file          | anywhere                | nothing at all, no V either
    //   | a deletion (D, A of a B, P)                                    | files/ or retained/     | D
    //   | a deletion that is reported (Q)                                | anywhere                | no line
    //   | unresolved: listed as I; or A, K, D of a B, and in the map     | files/, with main file  | I
    //   | unresolved                                                     | anywhere else           | no line
    //   | kept (K, D of a B)                                             | files/                  | R
    //   | added (A)                                                      | files/                  | T
    //   and beside it, for each variant touched                          | files/ or retained/     | V
    private static string ExpectByThePlan(int[] symbols, RepoReportGroup group, bool isInMap)
    {
        bool Has(int symbol) => symbols.Contains(symbol);
        bool isInFiles = group is RepoReportGroup.InFiles or RepoReportGroup.InFilesWithoutMainFile;
        bool isSomewhere = isInFiles || group is RepoReportGroup.Retained;
        bool isUnresolved = Has(3) || (isInMap && (Has(4) || Has(5)));

        (bool Applies, string Line)[] rows =
        [
            (Has(1) && isSomewhere, "D"),
            (Has(2), string.Empty),
            (isUnresolved && group is RepoReportGroup.InFiles, "I"),
            (isUnresolved, string.Empty),
            (Has(4) && isInFiles, "R"),
            (Has(5) && isInFiles, "T"),
            (true, string.Empty),
        ];

        if (Has(0))
            return string.Empty;

        return rows.First(r => r.Applies).Line + (Has(6) && isSomewhere ? "Va" : string.Empty) + (Has(7) && isSomewhere ? "Vb" : string.Empty);
    }

    private static RepoReportCandidate Create(int symbol, Guid file) => symbol switch
    {
        0 => BeingAdded(file),
        1 => Deleted(file),
        2 => DeletionReported(file),
        3 => Indeterminate(file),
        4 => Kept(file),
        5 => Added(file),
        6 => Variant(file, "a"),
        _ => Variant(file, "b"),
    };

    private static int[] Symbols(int sequence, int length) => [.. Enumerable.Range(0, length).Select(i => (sequence >> (3 * i)) & 7)];

    private static long CountMultisets(int length)
    {
        long count = 1;

        for (int i = 1; i <= length; i++)
            count = count * (SymbolCount + i - 1) / i;

        return count;
    }

    // The candidates of every sequence, each cut in the same way: the parts with the same number come together, filled up with candidates of a file that is
    // left out, so that the report writes each as one piece.
    private static List<RepoReportCandidate> Split(Guid[] files, int length, int cuts, Guid filler, out int pieceSize)
    {
        var parts = new List<List<int>> { new() { 0 } };

        for (int i = 1; i < length; i++)
        {
            if ((cuts & (1 << (i - 1))) is not 0)
                parts.Add([]);

            parts[^1].Add(i);
        }

        pieceSize = parts.Max(p => p.Count) * files.Length;
        var candidates = new List<RepoReportCandidate>(pieceSize * parts.Count);

        for (int p = 0; p < parts.Count; p++)
        {
            for (int s = 0; s < files.Length; s++)
            {
                foreach (int position in parts[p])
                    candidates.Add(Create((s >> (3 * position)) & 7, files[s]));
            }

            while (p < parts.Count - 1 && candidates.Count < pieceSize * (p + 1))
                candidates.Add(BeingAdded(filler));
        }

        return candidates;
    }

    private static void List(RepoReportTestHarness h, Guid file, Listing listing)
    {
        if (listing is Listing.Listed or Listing.ListedThenGone)
            h.ListInLostFile(file);

        if (listing is Listing.Gone or Listing.GoneThenListed or Listing.ListedThenGone)
        {
            int index = h.ListInLostFile(file);
            h.UnresolvedFiles.LostFiles[index].IsGone = true;
        }

        if (listing is Listing.GoneThenListed)
            h.ListInLostFile(file);
    }

    // The sort: every number of candidates around every threshold, against a sort by the text of the group's path

    [TestMethod]
    public void Sort_AroundEveryThreshold_IsASortByTheTextOfThePath()
    {
        var h = new RepoReportTestHarness();
        var random = new Random(2);
        int runs = 0;

        foreach (int buffered in (int[])[1, 2, 8])
        {
            foreach (int open in (int[])[2, 3, 4])
            {
                foreach (int bufferSize in (int[])[RepoReportPiece.MaxRecordLength, 1000])
                {
                    var counts = new SortedSet<int> { 0, 1 };

                    foreach (int pieces in (int[])[1, 2, open, open + 1, (2 * open) - 1, 2 * open, open * open, (open * open) + 1])
                    {
                        for (int d = -1; d <= 1; d++)
                            counts.Add(Math.Max(0, (pieces * buffered) + d));
                    }

                    foreach (int count in counts)
                    {
                        var candidates = MakeCandidates(count, random);
                        var options = new RepoReportOptions { MaxBufferedCandidates = buffered, MaxOpenPieces = open, PieceBufferSize = bufferSize };
                        using var sort = new RepoReportSort(h.Directory, options, CancellationToken.None);

                        foreach (var candidate in candidates)
                            sort.Add(candidate);

                        sort.Complete();
                        h.FileNames().Count.ShouldBeLessThanOrEqualTo(open);
                        Read(sort).ShouldBe(SortByText(candidates), $"{count} by {buffered}, {open} open");
                        h.FileNames().ShouldBeEmpty();
                        runs++;
                    }
                }
            }
        }

        TestContext.WriteLine($"{runs:N0} sorts");
    }

    // Faults

    // A cancellation before any call, a report given up after any call, and a group that cannot be looked for, at any file: no further line comes as if the report
    // were whole, and no file is left.
    [TestMethod]
    [DataRow("cancelled")]
    [DataRow("disposed")]
    [DataRow("no answer for a group")]
    public void ReportThatStopsAtAnyPlace_NeverSaysThatItHasEnded_AndLeavesNoFile(string how)
    {
        var h = new RepoReportTestHarness();
        var candidates = MakeCandidates(60, new Random(3));
        var options = new RepoReportOptions { MaxBufferedCandidates = 7, MaxOpenPieces = 2, PieceBufferSize = RepoReportPiece.MaxRecordLength };
        List<ChangeSetLine> expected;
        int stops = 0;

        using (var whole = new RepoReport(h.Directory, new RepoReportOptions(), CancellationToken.None))
        {
            foreach (var candidate in candidates)
                whole.Add(candidate);

            whole.Complete(h.UnresolvedFiles, static _ => RepoReportGroup.InFiles);
            expected = [];

            while (whole.TryRead(out var line))
                expected.Add(line);
        }

        for (int at = 0; ; at++)
        {
            using var cancellation = new CancellationTokenSource();
            var report = new RepoReport(h.Directory, options, cancellation.Token);
            int place = 0;
            int looks = 0;
            var lines = new List<ChangeSetLine>();

            // Every write of a piece is a place as well.
            report.WritingHook = _ => Pass(isInside: true);

            void Pass(bool isInside = false)
            {
                if (place++ != at || how is "no answer for a group")
                    return;

                if (how is "cancelled")
                    cancellation.Cancel();
                else if (!isInside)
                    report.Dispose();
            }

            Exception? error = null;

            try
            {
                foreach (var candidate in candidates)
                {
                    Pass();
                    report.Add(candidate);
                }

                Pass();

                report.Complete(
                    h.UnresolvedFiles,
                    _ => how is "no answer for a group" && looks++ == at ? throw new IOException("No answer.") : RepoReportGroup.InFiles);

                Pass();

                while (report.TryRead(out var line))
                {
                    lines.Add(line);
                    Pass();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                error = ex;
            }

            h.FileNames().ShouldBeEmpty($"place {at}");

            if (error is null)
            {
                // Whatever happened, happened behind the last candidate: nothing is missing.
                lines.ShouldBe(expected, $"place {at}");

                if (at >= Math.Max(place, looks))
                    break;

                continue;
            }

            stops++;
            Should.Throw<InvalidOperationException>(() => report.TryRead(out _));
            Should.Throw<InvalidOperationException>(() => report.Add(candidates[0]));
        }

        TestContext.WriteLine($"{how}: {stops} places");
        stops.ShouldBeGreaterThan(10);
    }

    // Something holds a piece, as a scanner does, so that it cannot be opened again: the report fails, and what it had not opened is removed too.
    [TestMethod]
    public void PieceThatCannotBeOpened_FailsTheReport_AndIsRemovedWithTheOthers()
    {
        for (int held = 0; held < 4; held++)
        {
            var h = new RepoReportTestHarness();
            var report = new RepoReport(h.Directory, new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 }, CancellationToken.None);

            for (int i = 0; i < 5; i++)
                report.Add(Deleted(h.NewFile()));

            string path = h.Directory.CombineFile(h.FileNames()[held], PathOptions.None).PathExport;

            // What keeps another from opening the file, and not from deleting it, depends on the platform.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None))
                Should.Throw<IOException>(() => report.Complete(h.UnresolvedFiles, h.FindGroup));

            h.FileNames().ShouldBeEmpty();
        }
    }

    // Most of these changes leave a valid record in order, so only the checksum of the piece shows them.
    [TestMethod]
    public void PieceWithOneByteChanged_IsNeverReadAsIfItWereWhole()
    {
        var h = new RepoReportTestHarness();
        var files = Enumerable.Range(0, 6).Select(_ => h.NewFile()).ToList();
        List<RepoReportCandidate> candidates = [.. files.Select(Deleted), Kept(files[0]), Added(files[1]), Variant(files[2], "thumb")];
        var expected = h.Report(candidates);
        var options = new RepoReportOptions { MaxBufferedCandidates = 6 };
        int changes = 0;
        var unnoticed = new Dictionary<string, int>();

        for (int position = 0; position < 6 * 18; position++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                using var report = new RepoReport(h.Directory, options, CancellationToken.None);

                foreach (var candidate in candidates)
                    report.Add(candidate);

                string path = h.Directory.CombineFile(h.FileNames().ShouldHaveSingleItem(), PathOptions.None).PathExport;
                byte[] content = File.ReadAllBytes(path);
                content[position] ^= (byte)(1 << bit);
                File.WriteAllBytes(path, content);
                changes++;

                try
                {
                    report.Complete(h.UnresolvedFiles, _ => RepoReportGroup.InFiles);
                    var lines = new List<ChangeSetLine>();

                    while (report.TryRead(out var line))
                        lines.Add(line);

                    if (lines.SequenceEqual(expected))
                        continue;

                    string where = (position % 18) switch { 0 => "the kind", 17 => "the length", _ => "the file ID" };
                    unnoticed[where] = unnoticed.GetValueOrDefault(where) + 1;
                }
                catch (InvalidDataException)
                {
                }
            }
        }

        unnoticed.ShouldBeEmpty($"of {changes} changes of one bit: {string.Join(", ", unnoticed.Select(p => $"{p.Value} in {p.Key}"))}");
    }

    [TestMethod]
    public void ReportWhoseCallFailed_SaysThatItIsDisposed()
    {
        var h = new RepoReportTestHarness();
        using var report = new RepoReport(h.Directory, Smallest, CancellationToken.None);
        report.WritingHook = _ => throw new IOException("The volume is full.");
        report.Add(Added(h.NewFile()));

        Should.Throw<IOException>(() => report.Add(Added(h.NewFile())));
        Should.Throw<ObjectDisposedException>(() => report.TryRead(out _));
    }

    // Through a run

    // The control: a piece that cannot be written while the journal itself is read.
    [TestMethod]
    public async Task PieceThatCannotBeWritten_WhileTheJournalIsRead_FailsTheRunWithThatError()
    {
        await using var h = await CreateUnderPolicyAsync(OneCandidate());
        await h.CommittedAsync(adds: 0, h.CreateFile(), h.CreateFile(), h.CreateFile());
        FillTheVolumeAt(h, RepoHousekeepingStep.StatesRead);

        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.Error?.Message, SealedLines(h).Count).ShouldBe((RepoRunStepsOutcome.Failed, "The volume is full.", 0));
        TemporaryFiles(h).ShouldBeEmpty();
    }

    // The failure is not taken for one of the waiting file, and no further call is made on the report.
    [TestMethod]
    public async Task PieceThatCannotBeWritten_WhileAWaitingFileIsRead_FailsTheRunWithThatError()
    {
        await using var h = await CreateUnderPolicyAsync(OneCandidate());
        h.WriteWaiting(
            JournalWaitingFileName.ForRun(h.UtcNow, 7),
            RecordContent([JournalLine.Delete(h.CreateFile()), JournalLine.Delete(h.CreateFile()), JournalLine.Delete(h.CreateFile())]));
        h.NoteWaitingDays();
        FillTheVolumeAt(h, RepoHousekeepingStep.WaitingFileOpening);

        RepoRunStepsResult? result = null;
        Exception? thrown = null;

        try
        {
            result = await h.RunAsync(RepoRunCutOff.None);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        var left = TemporaryFiles(h);
        string found = $"outcome {result?.Outcome}, thrown {thrown?.GetType().Name}: {thrown?.Message}, {left.Count} temporary files left";

        thrown.ShouldBeNull(found);
        result!.Outcome.ShouldBe(RepoRunStepsOutcome.Failed, found);
        result.Error?.Message.ShouldBe("The volume is full.");
        result.UnreadableWaitingFiles.ShouldBe(0);
        left.ShouldBeEmpty();
    }

    // What it costs: nothing is lost, and the next run reports all of it.
    [TestMethod]
    public async Task PieceThatCannotBeWritten_WhileAWaitingFileIsRead_LosesNothing_AndTheNextRunReportsEverything()
    {
        await using var h = await CreateUnderPolicyAsync(OneCandidate());
        Guid[] files = [h.CreateFile(), h.CreateFile(), h.CreateFile()];
        h.WriteWaiting(JournalWaitingFileName.ForRun(h.UtcNow, 7), RecordContent([.. files.Select(JournalLine.Delete)]));
        h.NoteWaitingDays();
        FillTheVolumeAt(h, RepoHousekeepingStep.WaitingFileOpening);

        await h.RunAsync(RepoRunCutOff.None);

        (SealedLines(h).Count, h.WaitingFiles().Count).ShouldBe((0, 1));
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        SealedLines(h).ShouldBe(files.Select(ChangeSetLine.Deleted), ignoreOrder: true);
        TemporaryFiles(h).ShouldBeEmpty();
        h.WaitingFiles().ShouldBeEmpty();
    }

    // The run does not end as one whose lost file could not be read.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PieceThatCannotBeWritten_WhileALostFileIsRead_IsNotBlamedOnTheLostFile(bool isOfALateCommit)
    {
        await using var h = await CreateUnderPolicyAsync(OneCandidate());

        if (isOfALateCommit)
        {
            var tx = await h.LostAsync(adds: 3);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            await h.CommitLateAsync(tx);
        }
        else
        {
            h.WriteLost(
                JournalTransactionId.Create(), h.UtcNow, isReported: false,
                JournalLine.Add(h.CreateFile()), JournalLine.Add(h.CreateFile()), JournalLine.Add(h.CreateFile()));
            await h.CommittedAsync(adds: 1);
        }

        FillTheVolumeAt(h, isOfALateCommit ? RepoHousekeepingStep.LostFileOpening : RepoHousekeepingStep.LostFileMapping);
        var result = await h.RunAsync(RepoRunCutOff.None);

        (result.Outcome, result.UnreadableLostFiles, result.Error?.Message).ShouldBe((RepoRunStepsOutcome.Failed, 0, "The volume is full."));
    }

    // Memory and time

    // A measurement, with no bound on the time. Three candidates in four are about a file of their own and one names a variant.
    [TestMethod]
    [DoNotParallelize]
    public void LargeReport_HoldsNoMoreThanASmallOne()
    {
        long most = 0;
        int largest = int.TryParse(Environment.GetEnvironmentVariable("FULCRUMFS_REVIEW_CANDIDATES"), out int set) ? set : 500_000;

        for (int count = largest / 8; count <= largest; count *= 2)
        {
            var h = new RepoReportTestHarness();
            var random = new Random(4);
            long before = GC.GetTotalMemory(forceFullCollection: true);
            long held = 0;
            long written = 0;
            int pieces = 0;
            string last = string.Empty;

            void Look() => held = Math.Max(held, GC.GetTotalMemory(forceFullCollection: true) - before);

            using var report = new RepoReport(h.Directory, new RepoReportOptions(), CancellationToken.None);

            report.WritingHook = file =>
            {
                written++;

                if (file.Name != last)
                {
                    last = file.Name;

                    if (++pieces % 16 is 0)
                        Look();
                }
            };

            var clock = Stopwatch.StartNew();
            var id = Guid.Empty;

            for (int i = 0; i < count; i++)
            {
                if (i % 4 is not 3)
                    id = NewGuid(random);

                report.Add(i % 4 is 3 ? Variant(id, "thumbnail-large") : Deleted(id));
            }

            Look();
            var added = clock.Elapsed;
            report.Complete(h.UnresolvedFiles, static _ => RepoReportGroup.Retained);
            Look();
            var completed = clock.Elapsed;
            int lines = 0;

            while (report.TryRead(out _))
            {
                if (++lines == count / 2)
                    Look();
            }

            lines.ShouldBe(count);
            most = Math.Max(most, held);

            TestContext.WriteLine(
                $"{count,10:N0}: {held / 1024.0:N0} KB held at most, {pieces} pieces, {written} writes; adding {added.TotalSeconds:N2} s, " +
                $"merging {(completed - added).TotalSeconds:N2} s, reading {(clock.Elapsed - completed).TotalSeconds:N2} s");
        }

        most.ShouldBeLessThan(8 * 1024 * 1024);
    }

    private static RepoHousekeepingOptions OneCandidate() => new() { Report = new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 } };

    private static List<string> TemporaryFiles(RepoHousekeepingTestHarness h) => [.. h.JournalFiles().Where(n => JournalTemporaryFile.IsName(n))];

    // The lines of every change set that the runs have sealed.
    private static List<ChangeSetLine> SealedLines(RepoHousekeepingTestHarness h) => [.. new SealedChangeSets(h).All.SelectMany(c => c.Lines)];

    // From that step of the run on, no piece of its report can be written. Everything else can, as on a volume where a piece is what no longer fits.
    private static void FillTheVolumeAt(RepoHousekeepingTestHarness h, RepoHousekeepingStep step) => h.At(step, () =>
    {
        GetReport(h.Run).ShouldNotBeNull().WritingHook = _ => throw new IOException("The volume is full.");
    });

    private static List<RepoReportCandidate> Read(RepoReportSort sort)
    {
        var candidates = new List<RepoReportCandidate>();

        while (sort.TryRead(out var candidate))
        {
            if (candidates.Count is 0 || candidates[^1] != candidate)
                candidates.Add(candidate);
        }

        return candidates;
    }

    private static List<RepoReportCandidate> SortByText(List<RepoReportCandidate> candidates)
    {
        return
        [
            .. candidates.Distinct()
                .OrderBy(c => $"{c.FileGuid.ToString("D")[9..11]}/{c.FileGuid.ToString("D")[11..13]}/{c.FileGuid:D}", StringComparer.Ordinal)
                .ThenBy(c => c.Kind).ThenBy(c => c.VariantId ?? string.Empty, StringComparer.Ordinal),
        ];
    }

    // Few files, so that keys are equal, the smallest and the largest file IDs among them, and variant IDs of every length up to the longest.
    private static List<RepoReportCandidate> MakeCandidates(int count, Random random)
    {
        List<Guid> files =
        [
            Guid.Parse("00000000-0000-4000-0000-000000000000"), Guid.Parse("ffffffff-ffff-7fff-ffff-ffffffffffff"),
            Guid.Parse("ffffffff-0000-4000-0000-000000000000"), Guid.Parse("00000000-ffff-7fff-ffff-ffffffffffff"),
            Guid.Parse("80000000-00ff-4000-8000-000000000000"), Guid.Parse("7fffffff-ff00-7000-8000-000000000000"),
        ];

        for (int i = 0; i < count / 4; i++)
            files.Add(NewGuid(random));

        var candidates = new List<RepoReportCandidate>(count);

        for (int i = 0; i < count; i++)
        {
            var file = files[random.Next(files.Count)];
            int symbol = random.Next(SymbolCount);
            candidates.Add(symbol < 6 ? Create(symbol, file) : Variant(file, new string((char)('a' + random.Next(3)), random.Next(1, TouchMarker.MaxVariantIdLength + 1))));
        }

        return candidates;
    }

    private static Guid NewGuid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);

        return new Guid(bytes, bigEndian: true);
    }
}
