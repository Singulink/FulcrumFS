using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// Review of the slices R1 and R2: every short history of one file, turned into the manifests that an apply writes by the rules of the plan's 10.3 (and 10.12), and
// read back by the evaluator for every span. Each history is a file of one large chain, so that one evaluation reads all of them. The history itself says what
// is right, without looking at a record.
[PrefixTestClass]
public sealed class RestoreModelReviewTests
{
    private const char None = '.';

    public required TestContext TestContext { get; set; }

    private enum State
    {
        Absent,
        Live,
        Unresolved,
        Deleted,
    }

    // What the records of a chain can say more or less than the history does.
    private enum Difference
    {
        None,

        // The database is asked about a file that the history says is live. Costs a question.
        LiveButAsked,

        // Restored although it was deleted before the span or came after it. Costs an orphan.
        LeftOutButLive,
        LeftOutButAsked,

        // The same, and the chain has no group of it, which the evaluator's documentation calls a lost group.
        LeftOutButLostGroup,

        // The two that lose something: a file that the database can reference is missing, or a change in the span is not put to the database.
        // A missing file whose group the chain has lost, and that the result says can be a loss, is not one of them.
        PossibleLossSaid,
        MissingFile,
        NotAsked,
    }

    [TestMethod]

    // Run once with 6, 6 and 7 runs, which is 53 million cases and takes ten minutes.
    [DataRow(1, 5, false)]
    [DataRow(2, 5, false)]
    [DataRow(3, 6, false)]
    [DataRow(1, 5, true)]
    [DataRow(2, 5, true)]
    [DataRow(3, 6, true)]
    public async Task EveryHistory_InEverySpan_AfterEveryTrim(int baseRun, int runs, bool isDeletedOnly)
    {
        var files = MakeHistories(baseRun, runs, isDeletedOnly);
        var differences = new Dictionary<Difference, (long Count, string First)>();
        long cases = 0;
        long changedByResolvedRule = 0;

        for (int trimmed = 0; trimmed <= runs; trimmed++)
        {
            if (trimmed > 0 && trimmed < baseRun)
                continue;

            // The last manifest that an interrupted trim left, with half of its groups.
            foreach (bool isInterrupted in (bool[])[false, true])
            {
                if (isInterrupted && trimmed is 0)
                    continue;

                var h = MakeChain(files, baseRun, runs, trimmed, isInterrupted);
                var groups = h.Groups.ToHashSet();

                foreach (var span in GetSpans(baseRun, runs, trimmed))
                {
                    var results = (await h.EvaluateAsync(span)).ToDictionary(r => r.FileGuid);

                    foreach (var file in files)
                    {
                        cases++;
                        bool isGiven = results.TryGetValue(file.File, out var result);
                        bool isInChain = groups.Contains(file.File);
                        var lines = file.Lines.Where(l => l.Run > trimmed || (isInterrupted && l.Run == trimmed)).ToList();

                        // Given exactly if the chain has anything of it, and what is given is what the table says.
                        if (isGiven != (isInChain || lines.Count > 0 || file.IsMarked))
                            false.ShouldBeTrue($"{file}: given {isGiven}");

                        if (!isGiven)
                            continue;

                        if (result != ResultByTable(file.File, lines, file.IsMarked, isInChain, h.TrimmedThrough, span))
                            false.ShouldBeTrue($"{file}, span {span.FirstRun}-{span.LastRun}, trimmed {trimmed}: {result}");

                        if (IsAddedAfter(lines, span, countsResolved: true) != IsAddedAfter(lines, span, countsResolved: false))
                            changedByResolvedRule++;

                        // Nothing is lost here, so nothing may be taken for a loss. Of a chain of deleted files only the base has the others.
                        if (!isInChain && result.Outcome is not RestoreOutcome.LeftOut && (!isDeletedOnly || result.HasDeletion))
                            false.ShouldBeTrue($"{file}, span {span.FirstRun}-{span.LastRun}, trimmed {trimmed}: taken for a lost group");

                        var difference = Compare(file.GetOutcome(span), result);

                        if (difference is Difference.None)
                            continue;

                        string text = $"{file}, span {span.FirstRun}-{span.LastRun}, trimmed {trimmed}: history {file.GetOutcome(span)}, evaluator {result.Outcome}";
                        var (count, first) = differences.GetValueOrDefault(difference, (0, text));

                        // The first with repeats only right after the line that they repeat, as an interrupted run leaves them, if there is one.
                        if (first.Contains("odd") && !text.Contains("odd"))
                            first = text;

                        differences[difference] = (count + 1, first);
                    }
                }
            }
        }

        TestContext.WriteLine($"{files.Count} histories, {cases} cases. An R before the A decides {changedByResolvedRule}.");

        foreach (var (difference, (count, first)) in differences.OrderBy(d => d.Key))
            TestContext.WriteLine($"{difference}: {count}, such as {first}");

        // Nothing that changed in the span is kept from the database.
        differences.ShouldNotContainKey(Difference.NotAsked);

        // A file that is missing: never in a chain of all files. In one of deleted files only it takes a repeat that no interrupted run makes.
        if (!isDeletedOnly)
            differences.ShouldNotContainKey(Difference.MissingFile);
        else if (differences.TryGetValue(Difference.MissingFile, out var missing))
            missing.First.ShouldContain("odd");

        // An R before the A never decides in a chain of all files, which records an add only for a group that it does not have.
        if (!isDeletedOnly)
            changedByResolvedRule.ShouldBe(0);

        if (!isDeletedOnly)
            differences.ShouldNotContainKey(Difference.LeftOutButLostGroup);

        // A chain of all files brings back as live nothing that was gone, but for a repeat that no interrupted run makes.
        if (!isDeletedOnly && differences.TryGetValue(Difference.LeftOutButLive, out var live))
            live.First.ShouldContain("odd");
    }

    // The same histories in a chain that has lost every group: wherever the database can reference the file, the result says that its group is lost or that it can
    // be. A file that is left out without a word would be a loss that nobody hears of.
    [TestMethod]
    [DataRow(1, 5, false)]
    [DataRow(2, 5, false)]
    [DataRow(3, 6, false)]
    [DataRow(1, 5, true)]
    [DataRow(2, 5, true)]
    [DataRow(3, 6, true)]
    public async Task GroupThatIsLost_IsNeverLeftOutInSilence(int baseRun, int runs, bool isDeletedOnly)
    {
        var files = MakeHistories(baseRun, runs, isDeletedOnly);
        var counts = new SortedDictionary<string, (long Count, string First)>(StringComparer.Ordinal);

        for (int trimmed = 0; trimmed <= runs; trimmed++)
        {
            if (trimmed > 0 && trimmed < baseRun)
                continue;

            foreach (bool isInterrupted in (bool[])[false, true])
            {
                if (isInterrupted && trimmed is 0)
                    continue;

                var h = MakeChain(files, baseRun, runs, trimmed, isInterrupted);
                var lost = h.Groups.ToHashSet();
                h.Groups.Clear();

                foreach (var span in GetSpans(baseRun, runs, trimmed))
                {
                    var results = (await h.EvaluateAsync(span)).ToDictionary(r => r.FileGuid);

                    foreach (var file in files.Where(f => lost.Contains(f.File) && f.GetOutcome(span) is not RestoreOutcome.LeftOut))
                    {
                        string kind = (results.TryGetValue(file.File, out var result), result) switch
                        {
                            (false, _) => "no line, so not given",
                            (_, { IsLossPossible: true }) => "said to be possible",
                            (_, { Outcome: RestoreOutcome.LeftOut }) => file.IsOdd ? "left out in silence, odd" : "left out in silence",
                            (_, { HasDeletion: false }) when isDeletedOnly => "taken for a file of the base",
                            _ => "proven",
                        };

                        var (count, first) = counts.GetValueOrDefault(kind, (0, $"{file}, span {span.FirstRun}-{span.LastRun}, trimmed {trimmed}"));
                        counts[kind] = (count + 1, first);
                    }
                }
            }
        }

        foreach (var (kind, (count, first)) in counts)
            TestContext.WriteLine($"{kind}: {count}, such as {first}");

        counts.ShouldContainKey("proven");
        counts.ShouldContainKey("said to be possible");
        counts.ShouldNotContainKey("left out in silence");

        // Such a chain holds a group only from the deletion on, and the record of that is trimmed with the group.
        counts.ShouldNotContainKey("taken for a file of the base");

        if (!isDeletedOnly)
            counts.ShouldNotContainKey("left out in silence, odd");
        else
            counts.ShouldNotContainKey("no line, so not given");
    }

    // A run that was interrupted after its seal reports a deletion again in the next change set (7.2, 7.6). Once the chain is trimmed through the first of the
    // two, the group is gone and the second record is left.
    [TestMethod]
    public async Task DeletionReportedTwice_AndTrimmedThroughTheFirst_IsLeftOut_AndIsNoLostGroup()
    {
        var h = new RestoreTestHarness();
        var file = BackupTestSupport.MakeFile(1, 1);
        ManifestLine[] lines = [Line("D9", file), Line("D10", file)];

        // Before the trim.
        h.Groups.Add(file);
        h.AddManifests(lines);
        (await h.EvaluateAsync(new RestoreSpan(10, 12))).ShouldBe([new RestoreFileResult(file, RestoreOutcome.LeftOut, true) { HasDeletion = true }]);

        // The trim deletes the groups of the D records of run 9, and its manifest.
        h.Groups.Clear();
        h.Manifests.RemoveAt(0);
        h.TrimmedThrough = 9;
        var result = (await h.EvaluateAsync(new RestoreSpan(10, 12))).Single();

        result.Outcome.ShouldBe(RestoreOutcome.LeftOut, "The file was deleted in run 9, before the span, and nothing of the chain was lost.");
        result.ShouldBe(new RestoreFileResult(file, RestoreOutcome.LeftOut, false) { HasDeletion = true, IsLossPossible = true });
    }

    // What shows that the group was not trimmed, so that a file whose group is gone is not left out. The chain has the runs 8 to 12 and was trimmed through 7,
    // or has all of its runs.
    [TestMethod]
    [DataRow("D10", 8, 8, true)]
    [DataRow("D9 D10", 8, 8, true)]
    [DataRow("D12", 8, 10, true)]
    [DataRow("D9", 8, 10, true)]

    // It was there after the last run that was trimmed.
    [DataRow("A10 D10", 8, 8, false)]
    [DataRow("A8 D10", 8, 9, false)]
    [DataRow("R9 D10", 8, 8, false)]
    [DataRow("D10 R10", 8, 8, false)]
    [DataRow("A9", 8, 9, false)]

    // Nothing was trimmed.
    [DataRow("D10", 1, 8, false)]
    [DataRow("D10", 1, 10, false)]
    public async Task GroupThatIsNotThere_IsALoss_UnlessItsDeletionCanBeARepeat(string records, int firstManifest, long firstRun, bool isPossible)
    {
        var h = new RestoreTestHarness { TrimmedThrough = firstManifest is 1 ? null : firstManifest - 1 };
        var file = BackupTestSupport.MakeFile(1, 1);
        List<ManifestLine> lines = [.. records.Split(' ').Select(r => Line(r, file))];

        for (int run = firstManifest; run <= 12; run++)
            h.AddManifest(run, run, lines);

        var result = (await h.EvaluateAsync(new RestoreSpan(firstRun, 12))).Single();
        bool isDeletedBefore = lines.Exists(l => l.Kind is ManifestLineKind.Deleted && l.Run < firstRun);

        result.ShouldBe(new RestoreFileResult(file, isPossible || isDeletedBefore ? RestoreOutcome.LeftOut : RestoreOutcome.Indeterminate, false)
        {
            HasDeletion = lines.Exists(l => l.Kind is ManifestLineKind.Deleted),
            IsLossPossible = isPossible && !isDeletedBefore,
        });

        // In rounds it is the same.
        (await h.EvaluateAsync(new RestoreSpan(firstRun, 12), Smallest)).ShouldBe([result]);
    }

    // Runs that are missing. Only a trim removes groups, whatever else is missing beside it.
    [TestMethod]
    [DataRow("a hole in the span", false)]
    [DataRow("a hole before the span", false)]
    [DataRow("a trim, and a hole after it", true)]
    [DataRow("a manifest that a trim left, and the next ones gone", true)]
    [DataRow("a merge that was interrupted", false)]
    public async Task GroupThatIsNotThere_AndRunsThatAreMissing(string missing, bool isPossible)
    {
        var h = new RestoreTestHarness();
        var file = BackupTestSupport.MakeFile(1, 1);
        ManifestLine[] lines = [Line("D10", file)];

        (long First, long Last)[] ranges = missing switch
        {
            "a hole in the span" => [(1, 7), (8, 8), (10, 10), (11, 11)],
            "a hole before the span" => [(1, 5), (7, 7), (8, 8), (9, 9), (10, 10), (11, 11)],
            "a trim, and a hole after it" => [(5, 5), (7, 7), (9, 9), (10, 10), (11, 11)],
            "a manifest that a trim left, and the next ones gone" => [(4, 4), (7, 7), (8, 8), (9, 9), (10, 10), (11, 11)],

            // The members 5 and 6 are deleted already, and 7 names 6.
            _ => [(11, 11), (10, 10), (9, 9), (7, 7), (1, 8)],
        };

        foreach (var (first, last) in ranges)
            h.AddManifest(first, last, lines);

        h.TrimmedThrough = missing switch
        {
            "a trim, and a hole after it" => 4,
            "a manifest that a trim left, and the next ones gone" => 6,
            _ => null,
        };

        var result = (await h.EvaluateAsync(new RestoreSpan(8, 11))).Single();
        result.IsLossPossible.ShouldBe(isPossible);
        result.Outcome.ShouldBe(isPossible ? RestoreOutcome.LeftOut : RestoreOutcome.Indeterminate);
    }

    // A chain of deleted files only (10.12) writes an A for a T whose file has no marker. The file here was reported as unresolved in run 2
    // and as added in run 5, which ends the marker, and the interrupted run 5 reported it again in run 6: then it has no marker, and gets an A.
    [TestMethod]
    [DataRow(3, 4)]
    [DataRow(3, 5)]
    public async Task ChainOfDeletedFilesOnly_AddReportedTwiceAfterItWasUnresolved_IsNotLeftOut(long firstRun, long lastRun)
    {
        var h = new RestoreTestHarness();
        var file = BackupTestSupport.MakeFile(1, 1);

        for (int run = 1; run <= 6; run++)
            h.AddManifest(run, run, [Line("R5", file), ManifestLine.Added(6, file, 0)]);

        var result = (await h.EvaluateAsync(new RestoreSpan(firstRun, lastRun))).Single();
        result.Outcome.ShouldBe(RestoreOutcome.Indeterminate, "The file was there from run 2 on, and was resolved in run 5.");
    }

    // That an apply does write what the test of the deletion that is reported twice begins with.
    [TestMethod]
    public async Task Apply_OfADeletionReportedTwice_RecordsItInBothManifests()
    {
        await using var h = await BackupApplyTestHarness.CreateAsync();
        var file = BackupTestSupport.MakeFile(1, 1);

        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main");
        h.Seal(ChangeSetLine.Added(file));
        h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main");
        h.Seal(ChangeSetLine.Deleted(file));
        h.Seal(ChangeSetLine.Deleted(file));

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(4);

        var chain = await h.ReadChainAsync();
        chain[BackupChainLayout.GetManifestKey(3)].ShouldContain($"D 0000000003 {file}");
        chain[BackupChainLayout.GetManifestKey(4)].ShouldContain($"D 0000000004 {file}");
    }

    // Every way to merge the runs into coarser manifests, with and without members that are left beside them, in rounds of every small size.
    [TestMethod]
    public async Task EveryPartitionIntoMergedManifests_InRoundsOfEverySize()
    {
        const int Runs = 6;

        var files = MakeHistories(1, Runs, false).Where((_, i) => i % 7 is 0).ToList();
        var lines = files.SelectMany(f => f.Lines).ToList();
        var single = MakeChain(files, 1, Runs, 0, false);
        RestoreSpan[] spans = [new(2, 6), new(4, 4), new(3, 5), new(7, 6), new(6, 6)];
        var expected = new List<List<RestoreFileResult>>();
        int count = 0;

        foreach (var span in spans)
            expected.Add(await single.EvaluateAsync(span, new() { MaxOpenManifests = 100 }));

        for (int cuts = 0; cuts < 1 << (Runs - 1); cuts++)
        {
            foreach (bool withMembers in (bool[])[false, true])
            {
                var h = new RestoreTestHarness();
                h.Groups.AddRange(single.Groups);
                h.Markers.AddRange(single.Markers);
                int first = 1;

                for (int run = 1; run <= Runs; run++)
                {
                    if (run < Runs && (cuts & (1 << (run - 1))) is 0)
                    {
                        if (withMembers)
                            h.AddManifest(run, run, lines);

                        continue;
                    }

                    h.AddManifest(first, run, lines);
                    first = run + 1;
                }

                // Ranges that overlap and one that is there twice.
                if (withMembers)
                {
                    h.AddManifest(2, 5, lines);
                    h.AddManifest(3, 6, lines);
                    h.AddManifest(3, 6, lines);
                }

                for (int i = 0; i < spans.Length; i++)
                {
                    int maxOpen = 2 + ((cuts + i) % 4);
                    var results = await h.EvaluateAsync(spans[i], new() { MaxOpenManifests = maxOpen, BufferSize = BackupLineFormat.MinBufferSize });
                    results.SequenceEqual(expected[i]).ShouldBeTrue($"cuts {cuts}, members {withMembers}, span {spans[i]}, {maxOpen} open");
                    count++;
                }
            }
        }

        TestContext.WriteLine($"{files.Count} histories, {count} evaluations.");
    }

    // The lines that come out of the merge in rounds, for any number of manifests with any ranges: overlapping, with holes, repeated and empty.
    [TestMethod]
    public void MergeOfAnyManifests_GivesEachLineOnce_InOrder_WithAHeaderThatCoversThem()
    {
        for (int seed = 0; seed < 3000; seed++)
        {
            var random = new Random(seed);
            var all = Enumerable.Range(0, random.Next(1, 40))
                .Select(_ => Line($"{"ADR"[random.Next(3)]}{random.Next(1, 30)}", BackupTestSupport.MakeFile((ushort)random.Next(3), (uint)random.Next(6))))
                .Distinct().ToList();

            var ranges = Enumerable.Range(0, random.Next(1, 20)).Select(_ => random.Next(1, 30)).Select(f => (First: f, Last: random.Next(f, 31))).ToList();
            using var merge = new ManifestMerge(ChainId, BackupLineFormat.MinBufferSize);

            foreach (var (first, last) in ranges)
                merge.Add("x", new MemoryStream(Write(Header(first, last), all.Where(l => l.Run >= first && l.Run <= last))));

            merge.Header.FirstRun.ShouldBe(ranges.Min(r => r.First));
            merge.Header.LastRun.ShouldBe(ranges.Max(r => r.Last));
            merge.Header.Times.ShouldBe(Times(ranges.Max(r => r.Last)));
            merge.Header.Previous.ShouldBe(Header(ranges.Min(r => r.First), 31).Previous);

            var lines = new List<ManifestLine>();

            while (merge.TryRead(out var line))
                lines.Add(line);

            lines.SequenceEqual(all.Where(l => ranges.Any(r => l.Run >= r.First && l.Run <= r.Last)).Order()).ShouldBeTrue($"seed {seed}");
        }
    }

    // One small manifest among others, with each byte changed, cut short at each length, and with each kind of content that a right checksum covers.
    [TestMethod]
    [DataRow(16)]
    [DataRow(2)]
    public async Task DamagedManifest_NeverComesToAnEnd(int maxOpen)
    {
        var files = Enumerable.Range(1, 3).Select(i => BackupTestSupport.MakeFile((ushort)i)).ToList();
        ManifestLine[] lines = [Line("A3", files[0]), Line("D4", files[0]), Line("R3", files[1]), Line("A4", files[2])];
        byte[] good = Write(Header(3, 4), lines);
        var bad = new List<byte[]>();

        for (int i = 0; i < good.Length; i++)
        {
            bad.Add(good[..i]);

            foreach (int change in (int[])[1, 2, 0x20, 0x80])
            {
                byte[] changed = [.. good];
                changed[i] ^= (byte)change;
                bad.Add(changed);
            }

            // A byte that is not there, and one that is there twice.
            bad.Add([.. good[..i], .. good[(i + 1)..]]);
            bad.Add([.. good[..i], good[i], .. good[i..]]);
        }

        bad.Add([.. good, (byte)'\n']);
        bad.Add([.. good, .. good]);

        // With a trailer that fits.
        string text = System.Text.Encoding.ASCII.GetString(good);
        text = text[..text.LastIndexOf("END", StringComparison.Ordinal)];
        string first = lines[0] + "\n";
        string second = lines[1] + "\n";

        string[] contents =
        [
            text.Replace(first + second, second + first, StringComparison.Ordinal),
            text.Replace(first, first + first, StringComparison.Ordinal),
            text.Replace("A 0000000003", "A 0000000002", StringComparison.Ordinal),
            text.Replace("D 0000000004", "D 0000000005", StringComparison.Ordinal),
            text.Replace(first, first.Replace(" 10\n", " -10\n", StringComparison.Ordinal), StringComparison.Ordinal),
            text.Replace(first, first.Replace(" 10\n", " 99999999999999999999\n", StringComparison.Ordinal), StringComparison.Ordinal),
            text.Replace($"{ChainId}", $"{Guid.NewGuid()}", StringComparison.Ordinal),
        ];

        foreach (string content in contents)
        {
            content.ShouldNotBe(text);
            bad.Add(BackupTestSupport.WithTrailer(content, content.Split('\n').Count(l => l.Length > 1 && l[1] is ' ')));
        }

        for (int i = 0; i < bad.Count; i++)
        {
            // A byte that is there twice can come to the same file.
            if (bad[i].AsSpan().SequenceEqual(good))
                continue;

            var h = new RestoreTestHarness();
            h.Groups.AddRange(files);
            using var evaluator = h.NewEvaluator(new RestoreSpan(2, 6), new() { MaxOpenManifests = maxOpen, BufferSize = BackupLineFormat.MinBufferSize });
            bool isRefused = false;

            try
            {
                foreach (byte[] manifest in (byte[][])[Write(Header(2), []), bad[i], Write(Header(5), [Line("D5", files[1])]), Write(Header(6), [])])
                    evaluator.AddManifest("test", new MemoryStream(manifest));

                await evaluator.EvaluateAsync(h.Walk()).ToListAsync(TestContext.CancellationToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                isRefused = true;
            }

            isRefused.ShouldBeTrue($"number {i}");
            h.FileNames().ShouldBeEmpty();
            h.Directory.Delete();
        }

        TestContext.WriteLine($"{bad.Count} damaged manifests.");
    }

    // 60 manifests of 30,000 lines each. What is held is a buffer for each open manifest, and nothing for each line.
    [TestMethod]
    [DoNotParallelize] // What it measures is the memory of the process, and so that of a test beside it too.
    public async Task Memory_DoesNotGrowWithTheLines()
    {
        const int Manifests = 60;
        const int Lines = 30_000;

        var h = new RestoreTestHarness();
        var source = h.Directory.CombineDirectory("source", PathOptions.None);
        source.Create();

        for (int run = 1; run <= Manifests; run++)
        {
            using var stream = source.CombineFile($"{run}", PathOptions.None).OpenStream(FileMode.CreateNew, FileAccess.Write);
            using var writer = new ManifestWriter(stream, Header(run));

            for (int i = 0; i < Lines; i++)
                writer.Write(ManifestLine.Added(run, BackupTestSupport.MakeFile((ushort)i, (uint)(run + (i << 8))), i));

            writer.Complete(0);
        }

        long before = GC.GetTotalMemory(forceFullCollection: true);
        long most = 0;
        int count = 0;

        using var evaluator = h.NewEvaluator(new RestoreSpan(1, Manifests));

        for (int run = 1; run <= Manifests; run++)
            evaluator.AddManifest($"{run}", source.CombineFile($"{run}", PathOptions.None).OpenStream(FileMode.Open, FileAccess.Read));

        await foreach (var result in evaluator.EvaluateAsync(AsyncEnumerable.Empty<Guid>()))
        {
            if (++count % 200_000 is 1)
                most = Math.Max(most, GC.GetTotalMemory(forceFullCollection: true) - before);
        }

        TestContext.WriteLine($"{count} files, at most {most / 1024} KB held.");
        count.ShouldBe(Manifests * Lines);
        most.ShouldBeLessThan(4 * 1024 * 1024);
        source.Delete(recursive: true);
    }

    private static Difference Compare(RestoreOutcome truth, RestoreFileResult result) => (truth, result.Outcome) switch
    {
        var (t, o) when t == o => Difference.None,
        (RestoreOutcome.LeftOut, RestoreOutcome.Live) when result.IsInChain => Difference.LeftOutButLive,
        (RestoreOutcome.LeftOut, _) => result.IsInChain ? Difference.LeftOutButAsked : Difference.LeftOutButLostGroup,
        (_, RestoreOutcome.LeftOut) => result.IsLossPossible ? Difference.PossibleLossSaid : Difference.MissingFile,
        (RestoreOutcome.Live, _) => Difference.LiveButAsked,
        _ => Difference.NotAsked,
    };

    // The spans that the chain can serve, by the plan.
    private static IEnumerable<RestoreSpan> GetSpans(int baseRun, int runs, int trimmed)
    {
        for (int last = baseRun; last <= runs; last++)
        {
            for (int first = Math.Max(baseRun, trimmed) + 1; first <= (last == runs ? last + 1 : last); first++)
                yield return new RestoreSpan(first, last);
        }
    }

    private static RestoreFileResult ResultByTable(
        Guid file, List<ManifestLine> lines, bool isMarked, bool isInChain, long? trimmedThrough, RestoreSpan span)
    {
        var outcome = OutcomeByTable(lines, isMarked, span);
        bool hasDeletion = lines.Any(l => l.Kind is ManifestLineKind.Deleted);

        // Nothing says that the file was there after the last run that was trimmed.
        bool isPossible = outcome is not RestoreOutcome.LeftOut && !isInChain && !isMarked && hasDeletion && trimmedThrough is not null &&
            !lines.Any(l => l.Kind is not ManifestLineKind.Deleted && l.Run > trimmedThrough);

        return new RestoreFileResult(file, isPossible ? RestoreOutcome.LeftOut : outcome, isInChain)
        {
            HasDeletion = hasDeletion,
            IsLossPossible = isPossible,
            IsMarkerOnly = isMarked && !isInChain && lines.Count is 0,
        };
    }

    private static RestoreOutcome OutcomeByTable(List<ManifestLine> lines, bool isMarked, RestoreSpan span)
    {
        if (lines.Any(l => l.Kind is ManifestLineKind.Deleted && l.Run < span.FirstRun))
            return RestoreOutcome.LeftOut;

        if (IsAddedAfter(lines, span, countsResolved: true))
            return RestoreOutcome.LeftOut;

        if (lines.Any(l => l.Run >= span.FirstRun && l.Run <= span.LastRun))
            return RestoreOutcome.Indeterminate;

        return isMarked || lines.Any(l => l.Kind is ManifestLineKind.Resolved && l.Run > span.LastRun) ? RestoreOutcome.Indeterminate : RestoreOutcome.Live;
    }

    // The second row of the table, with and without the rule that an A does not count if the file has an R in an earlier run.
    private static bool IsAddedAfter(List<ManifestLine> lines, RestoreSpan span, bool countsResolved)
    {
        long added = lines.Where(l => l.Kind is ManifestLineKind.Added).Select(l => l.Run).DefaultIfEmpty(0).Min();
        return added > span.LastRun && !(countsResolved && lines.Any(l => l.Kind is ManifestLineKind.Resolved && l.Run < added));
    }

    private static RestoreTestHarness MakeChain(List<FileHistory> files, int baseRun, int runs, int trimmed, bool isInterrupted)
    {
        var h = new RestoreTestHarness { TrimmedThrough = trimmed is 0 ? null : trimmed };

        foreach (var file in files)
        {
            bool isGone = file.Lines.Any(l => l.Kind is ManifestLineKind.Deleted && (l.Run < trimmed || (l.Run == trimmed && !(isInterrupted && file.Index % 2 is 0))));

            if (file.IsHeld && !isGone)
                h.Groups.Add(file.File);

            if (file.IsMarked)
                h.Markers.Add(file.File);
        }

        var lines = files.SelectMany(f => f.Lines).ToLookup(l => l.Run);

        for (int run = Math.Max(baseRun, isInterrupted ? trimmed : trimmed + 1); run <= runs; run++)
            h.Manifests.Add(Write(run == baseRun ? new ManifestHeader(ChainId, Reference(run), run, null, Times(run)) : Header(run), lines[run]));

        return h;
    }

    private static List<FileHistory> MakeHistories(int baseRun, int runs, bool isDeletedOnly)
    {
        var files = new List<FileHistory>();

        foreach (var start in (State[])[State.Absent, State.Live, State.Unresolved])
            Extend(string.Empty, start, start);

        return files;

        void Extend(string events, State start, State state)
        {
            if (events.Length == runs)
            {
                files.Add(new FileHistory(files.Count, start, events, baseRun, isDeletedOnly));
                return;
            }

            // T, I, R and D as a run reports them, V for a variant alone. A file that is there can be reported as added again, and a deleted one as deleted.
            string next = state switch
            {
                State.Absent => ".TIRD",
                State.Deleted => ".D",
                _ => ".TIRDV",
            };

            foreach (char e in next)
            {
                Extend(events + e, start, e switch
                {
                    'T' or 'R' => State.Live,
                    'I' => State.Unresolved,
                    'D' => State.Deleted,
                    _ => state,
                });
            }
        }
    }

    // One history: what is reported of the file in each run from 1 on.
    private sealed class FileHistory
    {
        private readonly State _start;
        private readonly string _events;
        private readonly int _baseRun;
        private readonly State[] _states;

        public FileHistory(int index, State start, string events, int baseRun, bool isDeletedOnly)
        {
            Index = index;
            File = BackupTestSupport.MakeFile((ushort)(index % 251), (uint)index);
            _start = start;
            _events = events;
            _baseRun = baseRun;
            _states = new State[events.Length + 1];
            _states[0] = start;

            for (int run = 1; run <= events.Length; run++)
            {
                char e = events[run - 1];
                _states[run] = e switch { 'T' or 'R' => State.Live, 'I' => State.Unresolved, 'D' => State.Deleted, _ => _states[run - 1] };

                // A repeat that does not come right after what it repeats.
                bool isRepeat = (e is 'T' && _states[run - 1] is State.Live) || (e is 'D' && _states[run - 1] is State.Deleted);
                IsOdd |= isRepeat && (run is 1 || events[run - 2] != e);
            }

            // The base copies what is there after its run, and what is deleted already it does not. A chain of deleted files only copies nothing.
            IsHeld = !isDeletedOnly && _states[baseRun] is (State.Live or State.Unresolved);
            IsMarked = _states[baseRun] is State.Unresolved;

            for (int run = baseRun + 1; run <= events.Length; run++)
                Apply(run, events[run - 1], isDeletedOnly);
        }

        public int Index { get; }

        public bool IsOdd { get; }

        public Guid File { get; }

        public List<ManifestLine> Lines { get; } = [];

        public bool IsHeld { get; private set; }

        public bool IsMarked { get; private set; }

        // By the history alone.
        public RestoreOutcome GetOutcome(RestoreSpan span)
        {
            int last = (int)span.LastRun;

            if (_states[span.FirstRun - 1] is State.Deleted || _states[last] is State.Absent)
                return RestoreOutcome.LeftOut;

            for (int run = (int)span.FirstRun; run <= last; run++)
            {
                char e = _events[run - 1];
                var before = _states[run - 1];

                // Added, deleted, or resolved, also where it was unresolved between two runs only. A line that repeats the one before it changes nothing.
                bool isChange = e switch
                {
                    'T' => before is not State.Live,
                    'I' => before is State.Absent,
                    'R' => run is 1 || _events[run - 2] is not 'R',
                    'D' => before is not State.Deleted,
                    _ => false,
                };

                if (isChange)
                    return RestoreOutcome.Indeterminate;
            }

            return _states[last] is State.Unresolved ? RestoreOutcome.Indeterminate : RestoreOutcome.Live;
        }

        public override string ToString() => $"history {_start} {_events} (base {_baseRun}{(IsOdd ? ", odd repeat" : string.Empty)}, records {string.Join(" ", Lines.Select(l => $"{(char)l.Kind}{l.Run}"))}, {(IsMarked ? "marked" : "no marker")})";

        // The rules of 10.3, and for a chain of deleted files only those of 10.12.
        private void Apply(int run, char e, bool isDeletedOnly)
        {
            if (e is None)
                return;

            // A variant alone copies the group where it is lacking, and has no record.
            if (e is 'V')
            {
                IsHeld |= !isDeletedOnly;
                return;
            }

            if (isDeletedOnly ? e is 'T' && !IsMarked : !IsHeld)
                Lines.Add(ManifestLine.Added(run, File, isDeletedOnly ? 0 : 10));

            if (e is 'D')
                Lines.Add(ManifestLine.Deleted(run, File, 10));

            if (e is 'R' || (e is not 'I' && IsMarked))
                Lines.Add(ManifestLine.Resolved(run, File));

            IsHeld |= !isDeletedOnly || e is 'D';
            IsMarked = e is 'I';
        }
    }
}
