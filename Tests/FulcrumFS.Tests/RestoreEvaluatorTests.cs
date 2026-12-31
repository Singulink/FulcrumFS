using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// What becomes of each file in a restore: the rules, the merging of the manifests in rounds, and what is left when an evaluation fails or ends early.
[PrefixTestClass]
public sealed class RestoreEvaluatorTests
{
    private static readonly RestoreSpan _span = new(10, 20);

    public required TestContext TestContext { get; set; }

    // Lines as their kind and run, and an M for the indeterminate marker. The span is 10 to 20.
    [TestMethod]

    // Each row of the table alone, at both ends of the span.
    [DataRow("", nameof(RestoreOutcome.Live))]
    [DataRow("D9", nameof(RestoreOutcome.LeftOut))]
    [DataRow("D10", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("D20", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("D21", nameof(RestoreOutcome.Live))]
    [DataRow("A9", nameof(RestoreOutcome.Live))]
    [DataRow("A10", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("A20", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("A21", nameof(RestoreOutcome.LeftOut))]
    [DataRow("R9", nameof(RestoreOutcome.Live))]
    [DataRow("R10", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("R20", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("R21", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("M", nameof(RestoreOutcome.Indeterminate))]

    // The first row wins over every other.
    [DataRow("A5 D9 M", nameof(RestoreOutcome.LeftOut))]
    [DataRow("D9 R9", nameof(RestoreOutcome.LeftOut))]
    [DataRow("D9 A15 D15", nameof(RestoreOutcome.LeftOut))]
    [DataRow("D9 R25", nameof(RestoreOutcome.LeftOut))]

    // The second over those after it.
    [DataRow("A21 D21", nameof(RestoreOutcome.LeftOut))]
    [DataRow("A21 R25", nameof(RestoreOutcome.LeftOut))]
    [DataRow("A21 M", nameof(RestoreOutcome.LeftOut))]
    [DataRow("A21 R21", nameof(RestoreOutcome.LeftOut))]

    // An add does not count if the file was resolved in an earlier run.
    [DataRow("R9 A21", nameof(RestoreOutcome.Live))]
    [DataRow("R15 A21", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("R21 A22", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("R21 A22 A23", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("A21 R22 A23", nameof(RestoreOutcome.LeftOut))]

    // The others.
    [DataRow("A5 D15", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("A15 D25", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("A5 D25", nameof(RestoreOutcome.Live))]
    [DataRow("A5 R9 D25", nameof(RestoreOutcome.Live))]
    [DataRow("D25 R25", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("D25 M", nameof(RestoreOutcome.Indeterminate))]

    // Of several deletions the earliest counts.
    [DataRow("D9 D15", nameof(RestoreOutcome.LeftOut))]
    [DataRow("D9 D25", nameof(RestoreOutcome.LeftOut))]
    [DataRow("D15 D25", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("D21 D25", nameof(RestoreOutcome.Live))]

    // Of several adds as well: the file was there from the first.
    [DataRow("A5 A25", nameof(RestoreOutcome.Live))]
    [DataRow("A15 A25", nameof(RestoreOutcome.Indeterminate))]
    [DataRow("A5 A15", nameof(RestoreOutcome.Indeterminate))]
    public async Task Outcome_IsThatOfTheFirstRuleThatApplies(string records, string expected)
    {
        var h = new RestoreTestHarness();
        var file = Guid.NewGuid();
        string[] parts = records.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        h.Groups.Add(file);
        h.AddManifests([.. parts.Where(p => p is not "M").Select(p => Line(p, file))]);

        if (parts.Contains("M"))
            h.Markers.Add(file);

        (await h.EvaluateAsync(_span)).ShouldBe(
            [new RestoreFileResult(file, Enum.Parse<RestoreOutcome>(expected), true) { HasDeletion = parts.Any(p => p[0] is 'D') }]);
    }

    // Every set of lines with a kind before, in and after the span, with and without a marker, and in and not in the chain.
    [TestMethod]
    public async Task EveryCombination_ComesToWhatTheTableSays()
    {
        string[] all = ["A5", "A15", "A25", "D5", "D15", "D25", "R5", "R15", "R25"];

        var h = new RestoreTestHarness();
        var lines = new List<ManifestLine>();
        var expected = new List<RestoreFileResult>();

        for (int set = 0; set < 1 << (all.Length + 2); set++)
        {
            var file = Guid.NewGuid();
            var own = all.Where((_, i) => (set & (1 << i)) is not 0).Select(t => Line(t, file)).ToList();
            bool isMarked = (set & (1 << all.Length)) is not 0;
            bool isInChain = (set & (1 << (all.Length + 1))) is not 0;

            lines.AddRange(own);

            if (isMarked)
                h.Markers.Add(file);

            if (isInChain)
                h.Groups.Add(file);

            // Nothing names the one that is left.
            if (own.Count > 0 || isMarked || isInChain)
                expected.Add(GetResult(file, own, isMarked, isInChain, trimmedThrough: 4, _span));
        }

        h.TrimmedThrough = 4;
        h.AddManifests(lines);

        expected.Count(r => r.IsLossPossible).ShouldBe(3);
        expected.Count.ShouldBe((1 << 11) - 1);
        (await h.EvaluateAsync(_span)).ShouldBe(expected.OrderBy(r => PathOf(r.FileGuid), StringComparer.Ordinal));
    }

    [TestMethod]
    [DataRow("", nameof(RestoreOutcome.Live))]
    [DataRow("A20", nameof(RestoreOutcome.Live))]
    [DataRow("R20", nameof(RestoreOutcome.Live))]
    [DataRow("D20", nameof(RestoreOutcome.LeftOut))]
    [DataRow("M", nameof(RestoreOutcome.Indeterminate))]
    public async Task EmptySpan_GivesBackWhatTheChainHolds_AndOnlyWhatWasBackedUpUnresolvedIsIndeterminate(string records, string expected)
    {
        var h = new RestoreTestHarness();
        var file = Guid.NewGuid();

        h.Groups.Add(file);

        if (records is "M")
            h.Markers.Add(file);
        else if (records is not "")
            h.AddManifests([Line(records, file)]);

        (await h.EvaluateAsync(new RestoreSpan(21, 20))).ShouldBe(
            [new RestoreFileResult(file, Enum.Parse<RestoreOutcome>(expected), true) { HasDeletion = records is "D20" }]);
    }

    [TestMethod]
    public async Task GroupsWithoutRecords_AndRecordsWithoutGroups_AreBothGiven_AndToldApart()
    {
        var h = new RestoreTestHarness();
        Guid[] files = [.. Enumerable.Range(0, 7).Select(i => BackupTestSupport.MakeFile((ushort)i))];

        // The first and the last of the walk are not in the chain, which has not been trimmed.
        h.AddManifests([Line("A15", files[0]), Line("D15", files[2]), Line("A25", files[3]), Line("D25", files[6])]);
        h.Groups.AddRange([files[1], files[2], files[5]]);
        h.Markers.AddRange([files[5], files[4]]);

        (await h.EvaluateAsync(_span)).ShouldBe(
        [
            new(files[0], RestoreOutcome.Indeterminate, false),
            new(files[1], RestoreOutcome.Live, true),
            new(files[2], RestoreOutcome.Indeterminate, true) { HasDeletion = true },
            new(files[3], RestoreOutcome.LeftOut, false),
            new(files[4], RestoreOutcome.Indeterminate, false) { IsMarkerOnly = true },
            new(files[5], RestoreOutcome.Indeterminate, true),
            new(files[6], RestoreOutcome.Live, false) { HasDeletion = true },
        ]);
    }

    // Such a chain has the group of a file from the run that deleted it, and an A line for a file that it does not hold.
    [TestMethod]
    public async Task ChainOfDeletedFilesOnly_ListsWhatWasAddedInTheSpan_ThoughItsDataIsNotThere()
    {
        var h = new RestoreTestHarness();
        Guid[] files = [.. Enumerable.Range(0, 6).Select(i => BackupTestSupport.MakeFile((ushort)i))];

        var addedInSpan = files[0];
        var addedBefore = files[1];
        var addedAfter = files[2];
        var deletedBefore = files[3];
        var deletedInSpan = files[4];
        var deletedAfter = files[5];

        h.Manifests.Add(Write(Header(1), []));
        h.AddManifests(
        [
            ManifestLine.Added(15, addedInSpan, 0),
            ManifestLine.Added(5, addedBefore, 0),
            ManifestLine.Added(25, addedAfter, 0),
            Line("D5", deletedBefore),
            Line("D15", deletedInSpan),
            Line("D25", deletedAfter),
        ]);

        h.Groups.AddRange([deletedBefore, deletedInSpan, deletedAfter]);

        (await h.EvaluateAsync(_span)).ShouldBe(
        [
            new(addedInSpan, RestoreOutcome.Indeterminate, false),
            new(addedBefore, RestoreOutcome.Live, false),
            new(addedAfter, RestoreOutcome.LeftOut, false),
            new(deletedBefore, RestoreOutcome.LeftOut, true) { HasDeletion = true },
            new(deletedInSpan, RestoreOutcome.Indeterminate, true) { HasDeletion = true },
            new(deletedAfter, RestoreOutcome.Live, true) { HasDeletion = true },
        ]);
    }

    [TestMethod]
    public async Task ChainWithoutManifestsOrGroups_GivesNothingButWhatThereIs()
    {
        var h = new RestoreTestHarness();
        (await h.EvaluateAsync(_span)).ShouldBeEmpty();

        h.Groups.Add(Guid.NewGuid());
        (await h.EvaluateAsync(_span)).ShouldBe([new RestoreFileResult(h.Groups[0], RestoreOutcome.Live, true)]);
    }

    [TestMethod]
    public async Task MergedManifests_ComeToTheSame_AlsoWhereTheyStraddleTheSpan_OrStandBesideTheirMembers()
    {
        var single = MakeChain(files: 400, runs: 30, seed: 1, out var lines);
        var expected = await single.EvaluateAsync(_span);
        expected.Select(r => r.Outcome).Distinct().Count().ShouldBe(3);

        foreach (var (firstRun, lastRun) in ((long, long)[])[(5, 15), (15, 25), (5, 25), (10, 20), (1, 30)])
        {
            var merged = new RestoreTestHarness();
            var interrupted = new RestoreTestHarness();

            foreach (var h in (RestoreTestHarness[])[merged, interrupted])
            {
                h.Groups.AddRange(single.Groups);
                h.Markers.AddRange(single.Markers);
                h.AddManifest(firstRun, lastRun, lines);
            }

            merged.AddManifests([.. lines.Where(l => l.Run < firstRun || l.Run > lastRun)]);

            // The merged manifest takes the place of its newest member, and any of the others can be left.
            interrupted.AddManifests([.. lines.Where(l => l.Run < firstRun || l.Run > lastRun || (l.Run < lastRun && l.Run % 3 is 0))]);

            (await merged.EvaluateAsync(_span)).ShouldBe(expected);
            (await interrupted.EvaluateAsync(_span)).ShouldBe(expected);
            (await interrupted.EvaluateAsync(_span, Smallest)).ShouldBe(expected);
        }
    }

    [TestMethod]
    [DataRow(2, BackupLineFormat.MinBufferSize)]
    [DataRow(3, BackupLineFormat.MinBufferSize)]
    [DataRow(16, BackupLineFormat.DefaultBufferSize)]
    public async Task ManyManifests_AreMergedInRounds_WithABoundedNumberOpen(int maxOpen, int bufferSize)
    {
        const int Runs = 700;

        var span = new RestoreSpan(300, 500);
        var h = MakeChain(files: 5000, runs: Runs, seed: 2, out var lines);
        var expected = GetExpected(h, lines, span);

        // In no order.
        var random = new Random(3);
        var manifests = h.Manifests.OrderBy(_ => random.Next()).ToList();
        manifests.Count.ShouldBe(Runs);

        int written = 0;
        int open = 0;
        int mostOpen = 0;

        var options = new RestoreEvaluatorOptions { MaxOpenManifests = maxOpen, BufferSize = bufferSize };
        using var evaluator = h.NewEvaluator(span, options, TestContext.CancellationToken);

        evaluator.WritingHook = stream =>
        {
            written++;
            return stream;
        };

        foreach (byte[] manifest in manifests)
        {
            evaluator.AddManifest("test", new HookStream(manifest) { Disposed = () => open-- });
            mostOpen = Math.Max(mostOpen, ++open);
        }

        // The added manifests come to one file for each full set and one for the rest. Each merge of files puts one in the place of those that it merged.
        int firstPieces = (Runs + maxOpen - 1) / maxOpen;
        written.ShouldBe(firstPieces - 1);
        mostOpen.ShouldBe(maxOpen);

        var results = await evaluator.EvaluateAsync(h.Walk()).ToListAsync(TestContext.CancellationToken);

        results.ShouldBe(expected);
        written.ShouldBe(firstPieces + (firstPieces <= maxOpen ? 0 : (firstPieces - 2) / (maxOpen - 1)));
        written.ShouldBeGreaterThan(firstPieces);
        open.ShouldBe(0);
        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ManifestsThatCanBeOpenAtOnce_WriteNoFile_AndOneMoreDoes()
    {
        foreach (int count in (int[])[1, 3, 4])
        {
            var h = MakeChain(files: 50, runs: count, seed: 4, out var lines);
            int written = 0;

            using var evaluator = h.NewEvaluator(new RestoreSpan(1, 2), new RestoreEvaluatorOptions { MaxOpenManifests = 3 });

            evaluator.WritingHook = stream =>
            {
                written++;
                return stream;
            };

            foreach (byte[] manifest in h.Manifests)
                evaluator.AddManifest("test", new MemoryStream(manifest));

            var results = await evaluator.EvaluateAsync(h.Walk()).ToListAsync(TestContext.CancellationToken);

            results.ShouldBe(GetExpected(h, lines, new RestoreSpan(1, 2)));
            written.ShouldBe(count > 3 ? 2 : 0);
        }
    }

    [TestMethod]
    public async Task WriteThatFails_WhicheverItIs_FailsTheEvaluation_AndLeavesNothing()
    {
        var h = MakeChain(files: 300, runs: 12, seed: 5, out var lines);
        int failures = 0;

        for (int failing = 1; ; failing++)
        {
            int writes = 0;
            int open = 0;

            // Not disposed, so that what is gone afterwards was removed by the call that failed.
            var evaluator = h.NewEvaluator(_span, Smallest);

            evaluator.WritingHook = stream => new FailingStream(stream, () =>
            {
                if (++writes == failing)
                    throw new IOException("The volume is full.");
            });

            List<RestoreFileResult> results;

            try
            {
                foreach (byte[] manifest in h.Manifests)
                {
                    open++;
                    evaluator.AddManifest("test", new HookStream(manifest) { Disposed = () => open-- });
                }

                results = await evaluator.EvaluateAsync(h.Walk()).ToListAsync(TestContext.CancellationToken);
            }
            catch (IOException ex) when (ex.Message is "The volume is full.")
            {
                failures++;
                open.ShouldBe(0, $"write {failing}");
                h.FileNames().ShouldBeEmpty($"write {failing}");
                Should.Throw<ObjectDisposedException>(() => evaluator.AddManifest("test", new MemoryStream(h.Manifests[0])));

                continue;
            }

            results.ShouldBe(GetExpected(h, lines, _span));
            writes.ShouldBe(failing - 1);
            open.ShouldBe(0);

            break;
        }

        // At least one write for each of the six files of the first round and the four of those after it.
        failures.ShouldBeGreaterThan(10);
        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Cancellation_StopsTheAdding_TheMergingAndTheReading_AndLeavesNothing()
    {
        var h = MakeChain(files: 300, runs: 12, seed: 6, out _);

        // While manifests are added.
        using (var cancellation = new CancellationTokenSource())
        {
            int open = 0;
            var evaluator = AddAll(cancellation, () => open--, () => open++);

            h.FileNames().ShouldNotBeEmpty();
            await cancellation.CancelAsync();

            open++;
            Should.Throw<OperationCanceledException>(() => evaluator.AddManifest("test", new HookStream(h.Manifests[0]) { Disposed = () => open-- }));
            open.ShouldBe(0);
            h.FileNames().ShouldBeEmpty();
        }

        // In the middle of a merge of files: six are written before it, the last of them when the results are asked for.
        using (var cancellation = new CancellationTokenSource())
        {
            int written = 0;
            var evaluator = AddAll(cancellation);

            evaluator.WritingHook = stream =>
            {
                if (++written is 2)
                    cancellation.Cancel();

                return stream;
            };

            await Should.ThrowAsync<OperationCanceledException>(async () => await evaluator.EvaluateAsync(h.Walk()).ToListAsync());
            written.ShouldBe(2);
            h.FileNames().ShouldBeEmpty();
        }

        // While the results are read.
        using (var cancellation = new CancellationTokenSource())
        {
            var evaluator = AddAll(cancellation);
            int count = 0;

            await Should.ThrowAsync<OperationCanceledException>(async () =>
            {
                await foreach (var result in evaluator.EvaluateAsync(h.Walk()))
                {
                    count++;
                    h.FileNames().ShouldNotBeEmpty();
                    await cancellation.CancelAsync();
                }
            });

            count.ShouldBe(1);
            h.FileNames().ShouldBeEmpty();
        }

        RestoreEvaluator AddAll(CancellationTokenSource cancellation, Action? disposed = null, Action? opened = null)
        {
            var evaluator = h.NewEvaluator(_span, Smallest, cancellation.Token);

            foreach (byte[] manifest in h.Manifests)
            {
                opened?.Invoke();
                evaluator.AddManifest("test", new HookStream(manifest) { Disposed = disposed });
            }

            return evaluator;
        }
    }

    [TestMethod]
    public async Task EvaluationThatIsGivenUp_LeavesNothing()
    {
        var h = MakeChain(files: 300, runs: 12, seed: 7, out _);

        // Before the results are asked for.
        var evaluator = AddAll();
        h.FileNames().ShouldNotBeEmpty();
        evaluator.Dispose();
        evaluator.Dispose();
        h.FileNames().ShouldBeEmpty();

        // While they are read, by the reader.
        await foreach (var result in AddAll().EvaluateAsync(h.Walk()))
        {
            h.FileNames().ShouldNotBeEmpty();
            break;
        }

        h.FileNames().ShouldBeEmpty();

        // And by a dispose, after which the reading does not go on as if the manifests had no more lines.
        evaluator = AddAll();

        await Should.ThrowAsync<ObjectDisposedException>(async () =>
        {
            await foreach (var result in evaluator.EvaluateAsync(h.Walk()))
                evaluator.Dispose();
        });

        h.FileNames().ShouldBeEmpty();

        RestoreEvaluator AddAll()
        {
            var evaluator = h.NewEvaluator(_span, Smallest);

            foreach (byte[] manifest in h.Manifests)
                evaluator.AddManifest("test", new MemoryStream(manifest));

            return evaluator;
        }
    }

    [TestMethod]
    [DataRow(16)]
    [DataRow(2)]
    public async Task DamagedManifest_IsNamed_AndFailsTheReading_AtItsEndAtTheLatest(int maxOpen)
    {
        var h = MakeChain(files: 300, runs: 6, seed: 8, out _);
        var options = new RestoreEvaluatorOptions { MaxOpenManifests = maxOpen };

        // The checksum of the third, a line of it, and its end.
        byte[] checksum = [.. h.Manifests[2]];
        checksum[^2] = checksum[^2] is (byte)'0' ? (byte)'1' : (byte)'0';

        byte[] line = [.. h.Manifests[2]];
        line[line.Length / 2] = (byte)'x';

        foreach (byte[] damaged in (byte[][])[checksum, line, h.Manifests[2][..^30]])
        {
            var evaluator = h.NewEvaluator(_span, options);

            var ex = await Should.ThrowAsync<InvalidDataException>(async () =>
            {
                for (int i = 0; i < h.Manifests.Count; i++)
                    evaluator.AddManifest($"number {i}", new MemoryStream(i is 2 ? damaged : h.Manifests[i]));

                await evaluator.EvaluateAsync(h.Walk()).ToListAsync(TestContext.CancellationToken);
            });

            ex.Message.ShouldStartWith("The manifest 'number 2' cannot be read. ");
            h.FileNames().ShouldBeEmpty();
        }

        // One that is no manifest is found when it is added, and one of a newer version says so.
        Should.Throw<InvalidDataException>(() => h.NewEvaluator(_span).AddManifest("x", new MemoryStream("FULCRUMFS CHANGE SET 1\n"u8.ToArray())))
            .Message.ShouldContain("'x'");
        Should.Throw<NotSupportedException>(() => h.NewEvaluator(_span).AddManifest("x", new MemoryStream("FULCRUMFS MANIFEST 2\n"u8.ToArray())));
    }

    // The manifests of two chains of one repository have the same runs and the same change sets, and only their first line tells them apart.
    [TestMethod]
    public void ManifestOfAnotherChain_IsRefusedAndNamed()
    {
        var h = new RestoreTestHarness();
        var other = Guid.NewGuid();
        byte[] manifest = Write(new ManifestHeader(other, Reference(2), 2, Reference(1), Times(2)), []);

        var ex = Should.Throw<InvalidDataException>(() => h.NewEvaluator(_span).AddManifest("x", new MemoryStream(manifest)));
        ex.Message.ShouldContain("'x'");
        ex.Message.ShouldContain($"{other}");
    }

    [TestMethod]
    public async Task GroupsThatAreNotInOrder_FailTheReading()
    {
        var h = new RestoreTestHarness();
        Guid[] files = [.. Enumerable.Range(0, 3).Select(i => BackupTestSupport.MakeFile((ushort)i, (uint)(9 - i)))];

        foreach (var groups in (Guid[][])[[files[1], files[0]], [files[0], files[2], files[1]], [files[0], files[0]]])
        {
            var evaluator = h.NewEvaluator(_span);

            await Should.ThrowAsync<InvalidDataException>(
                async () => await evaluator.EvaluateAsync(groups.ToAsyncEnumerable()).ToListAsync(TestContext.CancellationToken));
        }

        // Neither do they have to come by ID, which is another order.
        h.Groups.AddRange(files);
        (await h.EvaluateAsync(_span)).Select(r => r.FileGuid).ShouldBe(files);
    }

    [TestMethod]
    public async Task Walk_StandsAtTheGroup_WhenItsResultIsGiven()
    {
        var h = MakeChain(files: 50, runs: 5, seed: 9, out _);
        var current = Guid.Empty;
        int inChain = 0;

        using var evaluator = h.NewEvaluator(_span);

        foreach (byte[] manifest in h.Manifests)
            evaluator.AddManifest("test", new MemoryStream(manifest));

        await foreach (var result in evaluator.EvaluateAsync(WalkAsync()))
        {
            if (result.IsInChain)
            {
                result.FileGuid.ShouldBe(current);
                inChain++;
            }
        }

        inChain.ShouldBe(h.Groups.Count);

        async IAsyncEnumerable<Guid> WalkAsync()
        {
            await foreach (var file in h.Walk())
            {
                await Task.Yield();
                current = file;
                yield return file;
            }
        }
    }

    [TestMethod]
    public async Task Misuse_IsRefused()
    {
        var h = new RestoreTestHarness();

        Should.Throw<ArgumentException>(() => h.NewEvaluator(default));
        Should.Throw<ArgumentException>(() => new RestoreTestHarness { TrimmedThrough = 10 }.NewEvaluator(_span)).Message.ShouldContain("trimmed through run 10");
        new RestoreTestHarness { TrimmedThrough = 9 }.NewEvaluator(_span).Dispose();
        Should.Throw<ArgumentOutOfRangeException>(() => h.NewEvaluator(_span, new() { MaxOpenManifests = 1 }));
        Should.Throw<ArgumentOutOfRangeException>(() => h.NewEvaluator(_span, new() { BufferSize = BackupLineFormat.MinBufferSize - 1 }));

        using var evaluator = h.NewEvaluator(_span);
        var results = evaluator.EvaluateAsync(h.Walk());
        bool isDisposed = false;

        Should.Throw<InvalidOperationException>(() => evaluator.AddManifest("test", new HookStream([]) { Disposed = () => isDisposed = true }));
        isDisposed.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => evaluator.EvaluateAsync(h.Walk()));

        (await results.ToListAsync(TestContext.CancellationToken)).ShouldBeEmpty();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await results.ToListAsync(TestContext.CancellationToken));
    }

    // The outcome by the table, unless the group is not there and its deletion can be the repeat of one that was trimmed.
    private static RestoreFileResult GetResult(
        Guid file, IReadOnlyCollection<ManifestLine> lines, bool isMarked, bool isInChain, long? trimmedThrough, RestoreSpan span)
    {
        var outcome = OutcomeByTable(lines, isMarked, span);
        bool hasDeletion = lines.Any(l => l.Kind is ManifestLineKind.Deleted);
        bool isPossible = outcome is not RestoreOutcome.LeftOut && !isInChain && !isMarked && trimmedThrough is not null && hasDeletion &&
            lines.All(l => l.Kind is ManifestLineKind.Deleted || l.Run <= trimmedThrough);

        return new RestoreFileResult(file, isPossible ? RestoreOutcome.LeftOut : outcome, isInChain)
        {
            HasDeletion = hasDeletion,
            IsLossPossible = isPossible,
            IsMarkerOnly = isMarked && !isInChain && lines.Count is 0,
        };
    }

    // The table of the plan as it is written, with the earliest D and the earliest A, which does not count if there is an R in an earlier run.
    private static RestoreOutcome OutcomeByTable(IReadOnlyCollection<ManifestLine> lines, bool isMarked, RestoreSpan span)
    {
        long? deleted = lines.Where(l => l.Kind is ManifestLineKind.Deleted).Min(l => (long?)l.Run);
        long? added = lines.Where(l => l.Kind is ManifestLineKind.Added).Min(l => (long?)l.Run);

        (bool Applies, RestoreOutcome Outcome)[] table =
        [
            (deleted < span.FirstRun, RestoreOutcome.LeftOut),
            (added > span.LastRun && !lines.Any(l => l.Kind is ManifestLineKind.Resolved && l.Run < added), RestoreOutcome.LeftOut),
            (lines.Any(l => l.Run >= span.FirstRun && l.Run <= span.LastRun), RestoreOutcome.Indeterminate),
            (isMarked || lines.Any(l => l.Kind is ManifestLineKind.Resolved && l.Run > span.LastRun), RestoreOutcome.Indeterminate),
            (true, RestoreOutcome.Live),
        ];

        return table.First(r => r.Applies).Outcome;
    }

    private static List<RestoreFileResult> GetExpected(RestoreTestHarness h, IEnumerable<ManifestLine> lines, RestoreSpan span)
    {
        var byFile = lines.ToLookup(l => l.FileGuid);
        var groups = h.Groups.ToHashSet();
        var markers = h.Markers.ToHashSet();

        return
        [
            .. byFile.Select(f => f.Key).Union(groups).Union(markers)
                .OrderBy(PathOf, StringComparer.Ordinal)
                .Select(f => GetResult(f, [.. byFile[f]], markers.Contains(f), groups.Contains(f), trimmedThrough: null, span)),
        ];
    }

    // A chain with a manifest for each run from 1 on, and files with up to four lines, most of which it holds.
    private static RestoreTestHarness MakeChain(int files, int runs, int seed, out List<ManifestLine> lines)
    {
        var h = new RestoreTestHarness();
        var random = new Random(seed);
        var all = new List<ManifestLine>();

        for (int i = 0; i < files; i++)
        {
            // Few shards, so that the ID decides as well.
            var file = BackupTestSupport.MakeFile((ushort)random.Next(40), (uint)i);

            if (random.Next(4) > 0)
                h.Groups.Add(file);

            if (random.Next(20) is 0)
                h.Markers.Add(file);

            all.AddRange(
                Enumerable.Range(0, random.Next(5)).Select(_ => $"{"ADR"[random.Next(3)]}{random.Next(runs) + 1}").Distinct().Select(t => Line(t, file)));
        }

        for (int run = 1; run <= runs; run++)
            h.AddManifest(run, run, all);

        lines = all;
        return h;
    }

    private sealed class HookStream(byte[] content) : MemoryStream(content)
    {
        private bool _isDisposed;

        public Action? Disposed { get; init; }

        protected override void Dispose(bool disposing)
        {
            if (!_isDisposed)
                Disposed?.Invoke();

            _isDisposed = true;
            base.Dispose(disposing);
        }
    }

    // Writes to another stream and calls back before each write.
    private sealed class FailingStream(Stream stream, Action writing) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            writing();
            stream.Write(buffer, offset, count);
        }

        public override void Flush() => stream.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
