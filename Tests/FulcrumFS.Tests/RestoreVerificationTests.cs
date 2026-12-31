using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// Verification of the fixes that the review of the slices R1 and R2 led to, by a model that shares nothing with RestoreModelReviewTests: every short history of one
// file, in a chain that was trimmed, has a hole, was merged, or has lost its groups, at the end or before a later apply that brought some of them back.
[PrefixTestClass]
public sealed class RestoreVerificationTests
{
    public required TestContext TestContext { get; set; }

    // Run once with five runs for each, which takes ten minutes.
    [TestMethod]
    [DataRow(1, 4, false)]
    [DataRow(2, 4, false)]
    [DataRow(1, 4, true)]
    [DataRow(2, 4, true)]
    public async Task Model(int baseRun, int runs, bool isDeletedOnly)
    {
        var tally = new Tally();
        var histories = History.All(runs);

        // The groups that the chain loses: none, all of them once everything was applied, or all of them right after the apply of a run.
        for (int lostAfter = -1; lostAfter <= runs; lostAfter++)
        {
            if (lostAfter >= 0 && lostAfter < baseRun)
                continue;

            var files = histories.ConvertAll(h => new Applied(h, baseRun, isDeletedOnly, lostAfter));
            string loss = lostAfter < 0 ? "no loss" : lostAfter == runs ? "every group lost" : "lost, and later applies";

            for (int trimmed = 0; trimmed <= runs; trimmed++)
            {
                if (trimmed > 0 && trimmed < baseRun)
                    continue;

                foreach (bool isInterrupted in (bool[])[false, true])
                {
                    if (isInterrupted && trimmed is 0)
                        continue;

                    // Without a hole, and with each one, but for a chain whose groups came back, where the trim is enough.
                    for (int hole = 0; hole <= (lostAfter < 0 || lostAfter == runs ? runs : 0); hole++)
                    {
                        if (hole > 0 && hole < Math.Max(baseRun, trimmed + 1))
                            continue;

                        await EvaluateAsync(tally, files, new Chain(baseRun, runs, trimmed, isInterrupted, hole, isDeletedOnly), loss + (hole > 0 ? ", hole" : string.Empty));
                    }
                }
            }
        }

        foreach (var (kind, (count, first)) in tally.Counts)
            TestContext.WriteLine($"{kind}: {count}, such as {first}");

        TestContext.WriteLine($"{histories.Count} histories, {tally.Cases} cases.");

        tally.Of("not asked").ShouldBe(0);
        tally.Of("said to be a possible loss without a deletion").ShouldBe(0);

        // Nothing is said to be lost that is not, holes or not, and what the trimmed run proves is not called possible.
        tally.Of("a loss that is none", "no loss").ShouldBe(0);
        tally.Of("with the trimmed run: proven").ShouldBe(0);
        tally.Of("said to be in the base, which has no such file", "no loss:").ShouldBe(0);
        tally.Of("no loss: with the trimmed run").ShouldBe(0);
        tally.Of("no loss, hole: with the trimmed run").ShouldBe(0);

        foreach (string loss in (string[])["no loss", "every group lost"])
        {
            foreach (string kind in (string[])["LEFT OUT IN SILENCE", "left out, though its group is there"])
            {
                // Never in a chain of all files. In one of deleted files only for an add that is reported again some runs later, and next to a hole for more.
                if (isDeletedOnly)
                    tally.Of(kind, loss + ":").ShouldBe(tally.Of(kind + " (late T)", loss + ":"));
                else
                    tally.Of(kind, loss).ShouldBe(0);
            }
        }

        // With the rule that in such a chain an A after the span makes a file indeterminate, there is none.
        tally.Of("still left out with the proposed rule").ShouldBe(0);
    }

    private static async Task EvaluateAsync(Tally tally, List<Applied> files, Chain chain, string loss)
    {
        var h = new RestoreTestHarness { TrimmedThrough = chain.Trimmed is 0 ? null : chain.Trimmed };
        var lines = files.SelectMany(f => f.Lines).ToLookup(l => l.Run);
        var headers = new List<ManifestHeader>();

        for (int run = Math.Max(chain.BaseRun, chain.IsInterrupted ? chain.Trimmed : chain.Trimmed + 1); run <= chain.Runs; run++)
        {
            if (run == chain.Hole)
                continue;

            var header = new ManifestHeader(ChainId, Reference(run), run, run == chain.BaseRun ? null : Reference(run - 1), Times(run));
            headers.Add(header);
            h.Manifests.Add(Write(header, lines[run]));
        }

        foreach (var file in files)
        {
            // A trim reads the records that it has. That of an interrupted one is through with every other group.
            bool isTrimmed = file.Lines.Exists(l => l.Kind is ManifestLineKind.Deleted && (l.Run < chain.Trimmed ||
                (l.Run == chain.Trimmed && !(chain.IsInterrupted && file.History.Index % 2 is 0))));

            file.IsInChain = file.IsHeld && !isTrimmed;
            file.IsTrimmed = isTrimmed;

            if (file.IsInChain)
                h.Groups.Add(file.History.File);

            if (file.IsMarked)
                h.Markers.Add(file.History.File);
        }

        // Pairs of manifests above the base, in the place of their newest member, with the oldest member's first run and predecessor.
        var merged = new RestoreTestHarness { TrimmedThrough = h.TrimmedThrough };
        merged.Groups.AddRange(h.Groups);
        merged.Markers.AddRange(h.Markers);

        for (int i = 0; i < headers.Count; i++)
        {
            var (header, last) = (headers[i], headers[i]);

            if (header.LastRun > chain.BaseRun && chain.Hole is 0 && i + 1 < headers.Count)
                last = headers[++i];

            merged.Manifests.Add(Write(
                new ManifestHeader(ChainId, last.Newest, header.FirstRun, header.Previous, last.Times),
                Enumerable.Range((int)header.FirstRun, (int)(last.LastRun - header.FirstRun) + 1).SelectMany(r => lines[r])));
        }

        var info = RestoreTestHarness.Chain(chain.Runs, chain.BaseRun + 1) with { TrimmedThrough = chain.Trimmed is 0 ? null : new BackupRunBound(chain.Trimmed, Hour(chain.Trimmed)) };

        for (int last = 1; last <= chain.Runs; last++)
        {
            for (int first = 1; first <= last + 1; first++)
            {
                if (RestoreSpanCheck.Check(info, headers, first, last) is not RestoreSpanProblem.None)
                    continue;

                var span = new RestoreSpan(first, last);
                var results = (await h.EvaluateAsync(span)).ToDictionary(r => r.FileGuid);
                var ofMerged = await merged.EvaluateAsync(span, Smallest);

                if (ofMerged.Count != results.Count || ofMerged.Exists(r => results[r.FileGuid] != r))
                    false.ShouldBeTrue($"{chain}, {span}: merged manifests give something else");

                // The trimmed run changes one thing alone: a file that is not in the chain is left out and flagged, in place of being given as one that is lost.
                if (chain.Trimmed > 0)
                {
                    h.TrimmedThrough = null;

                    foreach (var without in await h.EvaluateAsync(span))
                    {
                        var with = results[without.FileGuid];

                        if (with != without && (with != without with { Outcome = RestoreOutcome.LeftOut, IsLossPossible = true } ||
                            without is not { IsInChain: false, HasDeletion: true, Outcome: not RestoreOutcome.LeftOut }))
                        {
                            false.ShouldBeTrue($"{chain}, {span}: {with} with the trimmed run, and {without} without it");
                        }
                    }

                    h.TrimmedThrough = chain.Trimmed;
                }

                foreach (var file in files)
                {
                    tally.Cases++;
                    Judge(tally, file, results.TryGetValue(file.History.File, out var result) ? result : null, chain, span, loss);
                }
            }
        }
    }

    private static void Judge(Tally tally, Applied file, RestoreFileResult? found, Chain chain, RestoreSpan span, string loss)
    {
        var truth = file.History.GetOutcome(span);
        string text = $"{file}, {chain}, span {span.FirstRun}-{span.LastRun}, history {truth}, result {found}";
        string late = file.History.HasLateAdd ? " (late T)" : file.History.HasLateDeletion ? " (late D)" : string.Empty;

        if (found is not { } result)
        {
            // Of a chain of deleted files only the base has it.
            if (truth is not RestoreOutcome.LeftOut && !chain.IsDeletedOnly)
                tally.Add($"{loss}: lost, and named by nothing", text);

            return;
        }

        bool isLeftOut = result.Outcome is RestoreOutcome.LeftOut;

        if (result is { IsLossPossible: true, HasDeletion: false })
            tally.Add($"{loss}: said to be a possible loss without a deletion", text);

        // What the run that the chain is trimmed through says of a group that is not there.
        if (!result.IsInChain && !file.IsMarked && result.HasDeletion && (!isLeftOut || result.IsLossPossible))
        {
            bool canBeTrimmed = chain.Trimmed > 0 && file.Lines.TrueForAll(l => l.Kind is ManifestLineKind.Deleted || l.Run <= chain.Trimmed || l.Run == chain.Hole);
            bool isLost = file.WasHeld && !file.IsTrimmed;

            if (!canBeTrimmed && !isLost)
                tally.Add($"{loss}: with the trimmed run: a loss that is none", text);

            if (isLost && result.IsLossPossible)
                tally.Add($"{loss}: with the trimmed run: {(canBeTrimmed ? "still only possible" : "proven")}", text);
        }

        if (!isLeftOut && !result.IsInChain)
        {
            // What the chain should hold and does not: it held it, and no trim removed it.
            bool isLost = file.WasHeld && !file.IsInChain && !file.IsTrimmed;

            if ((!chain.IsDeletedOnly || result.HasDeletion) && !isLost)
                tally.Add($"{loss}: a loss that is none{late}", text);

            if (chain.IsDeletedOnly && !result.HasDeletion && file.History.IsDeletedInTheEnd)
                tally.Add($"{loss}: said to be in the base, which has no such file{late}", text);
        }

        if (truth is RestoreOutcome.LeftOut)
        {
            if (result.IsLossPossible)
                tally.Add($"{loss}: said to be a possible loss, and is none{late}", text);

            return;
        }

        if (truth is RestoreOutcome.Indeterminate && result.Outcome is RestoreOutcome.Live)
            tally.Add($"{loss}: not asked{(chain.Hole > 0 ? ", for want of the record" : string.Empty)}", text);

        if (!isLeftOut)
            return;

        if (result.IsInChain)
            tally.Add($"{loss}: left out, though its group is there{late}", text);
        else if (result.IsLossPossible)
            tally.Add($"{loss}: left out and flagged{late}", text);
        else
            tally.Add($"{loss}: LEFT OUT IN SILENCE{late}", text);

        // The proposed rule: the first row alone leaves a file out of a restore from a chain of deleted files only.
        bool isDeletedBefore = file.Lines.Exists(l => l.Kind is ManifestLineKind.Deleted && l.Run < span.FirstRun && l.Run != chain.Hole &&
            (l.Run > chain.Trimmed || (chain.IsInterrupted && l.Run == chain.Trimmed)));

        if (chain.IsDeletedOnly && !result.IsLossPossible && isDeletedBefore)
            tally.Add("still left out with the proposed rule", text);
    }

    // The chain has lost the group of a file of its base, and a later run reports the file, here as deleted. The apply finds that the chain lacks
    // the group, copies it again, and records it as added in that run. A restore that ends before that run leaves the file out in silence, although it was there
    // and the chain has its group again.
    [TestMethod]
    [Ignore("Waits for the owner's decision on files added after the restore's last run.")]
    [DataRow('D')]
    [DataRow('T')]
    [DataRow('R')]
    [DataRow('I')]
    public async Task ChainOfAllFiles_GroupThatWasLostAndCopiedAgain_IsNotLeftOutInSilence(char report)
    {
        await using var h = await BackupApplyTestHarness.CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main");
        var other = h.AddToBase(2, "$main.txt=other");
        await h.MakeBaseAsync();

        // Run 2 has something else, and the group is lost after it.
        h.Seal(ChangeSetLine.VariantChanged(other, "thumb"), ChangeSetLine.Resolved(other));
        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(2);

        await using (var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, default))
        {
            await writer.DeleteAsync([$"{BackupChainLayout.GetGroupKey(file)}/$main.txt"], default);
            await writer.FlushAsync(default);
        }

        if (report is 'D')
            h.SetGroup(file, RepoGroupPlace.Retained, "$main.txt=main");

        h.Seal(report switch
        {
            'D' => ChangeSetLine.Deleted(file),
            'T' => ChangeSetLine.Added(file),
            'R' => ChangeSetLine.Resolved(file),
            _ => ChangeSetLine.Indeterminate(file),
        });

        await h.OpenOwnerAsync();
        await h.ShouldSucceedAsync(3);

        var result = (await EvaluateAsync(h, new RestoreSpan(2, 2))).Single(r => r.FileGuid == file);
        result.IsInChain.ShouldBeTrue();
        (result.Outcome is RestoreOutcome.LeftOut && !result.IsLossPossible).ShouldBeFalse($"{result}: the file is one of the base, and was there in run 2.");
    }

    // The chain was trimmed through run 9, and one manifest of the span is missing. Where that is the first of it, the first manifest that is left names a run in
    // the span, so that the headers do not show the trim.
    [TestMethod]
    [DataRow(10)]
    [DataRow(11)]
    public async Task TrimBehindAHole_IsSeen(int hole)
    {
        var h = new RestoreTestHarness { TrimmedThrough = 9 };
        var file = BackupTestSupport.MakeFile(1, 1);

        for (int run = 10; run <= 13; run++)
        {
            if (run != hole)
                h.AddManifest(run, run, [Line("D12", file)]);
        }

        var result = (await h.EvaluateAsync(new RestoreSpan(10, 13))).Single();
        result.IsLossPossible.ShouldBeTrue("The chain was trimmed through run 9, and the deletion can be a repeat.");
    }

    // The housekeeping does report an add again some runs later: the lost file of a late commit that something holds is carried out once more after a restart.
    // What a chain of deleted files only records of that (10.12) leaves the file out, once the first reports have been trimmed.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true, IgnoreMessage = "Waits for the restore of chains of deleted files only.")]
    public async Task AddOfALateCommit_IsReportedAgainAfterARestart(bool isTrimmed)
    {
        var reports = new List<List<ChangeSetLine>>();
        var h = await RepoHousekeepingTestHarness.CreateUnderPolicyAsync();

        try
        {
            Take(h);
            var tx = await h.LostAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            await h.CommitLateAsync(tx);
            Hold(h);
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesNotDeleted.ShouldBe(1);

            // Runs of the same session that have something else to report do not repeat it.
            for (int i = 0; i < 2; i++)
            {
                await h.CommittedAsync(adds: 1);
                await h.RunToCompletionAsync(RepoRunCutOff.None);
            }

            h = await h.RestartAsync();
            Take(h);
            Hold(h);
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);

            string history = string.Concat(reports.Select(r => r.Where(l => l.FileGuid == tx.File).Select(l => (char)l.Kind).DefaultIfEmpty('.').Single()));
            TestContext.WriteLine($"The file in the reports of the runs: {history}");
            history.ShouldBe("IT..T");

            // The runs are 2 to 6, after a base at 1. By 10.12: I2 puts the marker, T3 ends it with an R, and T6 has no marker and gets an A.
            var chain = new RestoreTestHarness { TrimmedThrough = isTrimmed ? 3 : null };

            for (int run = isTrimmed ? 4 : 1; run <= 6; run++)
                chain.AddManifest(run, run, [Line("R3", tx.File), ManifestLine.Added(6, tx.File, 0)]);

            var result = (await chain.EvaluateAsync(new RestoreSpan(4, 5))).Single();
            result.Outcome.ShouldNotBe(RestoreOutcome.LeftOut, "The file was there from run 2 on.");
        }
        finally
        {
            await h.DisposeAsync();
        }

        void Take(RepoHousekeepingTestHarness harness) => harness.Run.ReportCommitter = (report, _) =>
        {
            var lines = new List<ChangeSetLine>();

            while (report.TryRead(out var line))
                lines.Add(line);

            reports.Add(lines);
            return true;
        };

        static void Hold(RepoHousekeepingTestHarness harness) => harness.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.LostFileDeleting)
                throw new IOException("Something holds the file.");
        };
    }

    // A merge that was interrupted: a member that names the first run of the merged manifest, and one that names the same missing run as the merged manifest does.
    // Both hold, and nothing else tests them.
    [TestMethod]
    public void Holes_BesideTheMembersOfAnInterruptedMerge()
    {
        Find([Header(1), Header(3), Header(2, 8), Header(9)]).ShouldBeEmpty();
        Find([Header(1), Header(5), Header(5, 8), Header(9)]).ShouldBe([new RestoreHole(1, 4)]);

        static IEnumerable<RestoreHole> Find(ManifestHeader[] manifests) => RestoreSpanFinder.Find(RestoreTestHarness.Chain(9), manifests, Hour(100), TimeSpan.Zero).Holes;
    }

    // Without any late repeat: reported as unresolved in run 2, as added in run 3, and again in run 4, as run 3 was interrupted. The manifest of
    // run 3 with the R is missing, so nothing says that the file was there before the A.
    [TestMethod]
    [Ignore("Waits for the restore of chains of deleted files only.")]
    public async Task ChainOfDeletedFilesOnly_AddReportedTwice_BesideAHole_IsNotLeftOut()
    {
        var h = new RestoreTestHarness();
        var file = BackupTestSupport.MakeFile(1, 1);

        foreach (int run in (int[])[1, 2, 4, 5])
            h.AddManifest(run, run, [ManifestLine.Added(4, file, 0)]);

        var result = (await h.EvaluateAsync(new RestoreSpan(2, 2))).Single();
        result.Outcome.ShouldNotBe(RestoreOutcome.LeftOut, "The file was there in run 2, and its data is in the base of the restore.");
    }

    // The evaluator takes the span exactly where the check does not call it trimmed: the empty span after the last run that was trimmed, and any in a chain that
    // was never trimmed.
    [TestMethod]
    public void SpanAndTrimmedRun_AreTakenAsTheCheckTakesThem()
    {
        for (int trimmed = 0; trimmed <= 4; trimmed++)
        {
            var h = new RestoreTestHarness { TrimmedThrough = trimmed is 0 ? null : trimmed };
            var chain = RestoreTestHarness.Chain(4, firstRestorableRun: 1) with { TrimmedThrough = trimmed is 0 ? null : new BackupRunBound(trimmed, Hour(trimmed)) };

            for (int first = 1; first <= 5; first++)
            {
                bool isTrimmed = RestoreSpanCheck.Check(chain, [Header(4)], first, 4) is RestoreSpanProblem.Trimmed;
                isTrimmed.ShouldBe(first <= trimmed);

                if (isTrimmed)
                    Should.Throw<ArgumentException>(() => h.NewEvaluator(new RestoreSpan(first, 4)));
                else
                    h.NewEvaluator(new RestoreSpan(first, 4)).Dispose();
            }
        }
    }

    // An interrupted trim left its last manifest, which says that the file was there in that run and not that it was deleted. The loss is real and is only called
    // possible, never kept quiet; from the next run on it is proven.
    [TestMethod]
    [DataRow("A9 D12", true)]
    [DataRow("R9 D12", true)]
    [DataRow("A10 D12", false)]
    public async Task RecordOfTheLastTrimmedRun(string records, bool isPossible)
    {
        var h = new RestoreTestHarness { TrimmedThrough = 9 };
        var file = BackupTestSupport.MakeFile(1, 1);

        for (int run = 9; run <= 13; run++)
            h.AddManifest(run, run, records.Split(' ').Select(r => Line(r, file)));

        (await h.EvaluateAsync(new RestoreSpan(11, 13))).ShouldBe(
        [
            new RestoreFileResult(file, isPossible ? RestoreOutcome.LeftOut : RestoreOutcome.Indeterminate, false) { HasDeletion = true, IsLossPossible = isPossible },
        ]);
    }

    // Two runs before the span are missing, a trimmed one and one in a hole: the trimmed one alone counts, as no group is removed for a hole. And a file that
    // nothing says was deleted is no possible repeat.
    [TestMethod]
    [DataRow("D10", true)]
    [DataRow("A5 D10", false)]
    [DataRow("A8 D10", false)]
    [DataRow("A5", false)]
    public async Task GroupThatIsNotThere_AfterATrimAndAHole(string records, bool isPossible)
    {
        var h = new RestoreTestHarness { TrimmedThrough = 3 };
        var file = BackupTestSupport.MakeFile(1, 1);

        // Trimmed through 3, and 7 is missing.
        foreach (int run in (int[])[4, 5, 6, 8, 9, 10, 11])
            h.AddManifest(run, run, records.Split(' ').Select(r => Line(r, file)));

        var result = (await h.EvaluateAsync(new RestoreSpan(9, 11))).Single();
        (result.IsLossPossible, result.Outcome is RestoreOutcome.LeftOut).ShouldBe((isPossible, isPossible));
    }

    private static async Task<List<RestoreFileResult>> EvaluateAsync(BackupApplyTestHarness h, RestoreSpan span)
    {
        var chain = await h.ReadChainAsync();
        var directory = h.Repo.Root.CombineDirectory("restore", PathOptions.None);
        directory.Create();

        using var evaluator = new RestoreEvaluator(
            h.Address.ChainId, span, (await h.ReadInfoAsync()).TrimmedThrough?.Run, BackupApplyTestHarness.MarkersOf(chain), directory,
            new RestoreEvaluatorOptions(), CancellationToken.None);

        foreach (var (key, text) in chain.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)))
            evaluator.AddManifest(key, new MemoryStream(Encoding.UTF8.GetBytes(text)));

        var walk = BackupApplyTestHarness.GroupsOf(chain).Keys.OrderBy(BackupChainLayout.GetGroupKey, StringComparer.Ordinal);
        return await evaluator.EvaluateAsync(walk.ToAsyncEnumerable()).ToListAsync();
    }

    private sealed record Chain(int BaseRun, int Runs, int Trimmed, bool IsInterrupted, int Hole, bool IsDeletedOnly)
    {
        public override string ToString() => $"base {BaseRun}, trimmed {Trimmed}{(IsInterrupted ? " (interrupted)" : string.Empty)}, hole {Hole}";
    }

    private sealed class Tally
    {
        public SortedDictionary<string, (long Count, string First)> Counts { get; } = new(StringComparer.Ordinal);

        public long Cases { get; set; }

        public void Add(string kind, string text)
        {
            var (count, first) = Counts.GetValueOrDefault(kind, (0, text));
            Counts[kind] = (count + 1, first);
        }

        public long Of(string kind, string loss = "")
        {
            return Counts.Where(c => c.Key.StartsWith(loss, StringComparison.Ordinal) && c.Key.Contains(kind) && !c.Key.EndsWith("for want of the record")).Sum(c => c.Value.Count);
        }
    }

    // What is reported of one file in each run from 1 on, and its state before: absent (-), there (L) or there and unresolved (U).
    private sealed class History
    {
        private readonly string _states;
        private readonly string _events;

        private History(int index, string states, string events)
        {
            Index = index;
            File = BackupTestSupport.MakeFile((ushort)(index % 239), (uint)index);
            _states = states;
            _events = events;

            // A repeat that some run without it lies before.
            for (int run = 2; run <= events.Length; run++)
            {
                bool isAgain = events[run - 1] != events[run - 2];
                HasLateAdd |= isAgain && events[run - 1] is 'T' && states[run - 1] is 'L';
                HasLateDeletion |= isAgain && events[run - 1] is 'D' && states[run - 1] is 'D';
            }

            HasLateAdd |= events[0] is 'T' && states[0] is 'L';
        }

        public int Index { get; }

        public Guid File { get; }

        public bool HasLateAdd { get; }

        public bool HasLateDeletion { get; }

        public bool IsDeletedInTheEnd => _states[^1] is 'D';

        public static List<History> All(int runs)
        {
            var all = new List<History>();

            foreach (char start in "-LU")
                Extend($"{start}", string.Empty);

            return all;

            void Extend(string states, string events)
            {
                if (events.Length == runs)
                {
                    all.Add(new History(all.Count, states, events));
                    return;
                }

                foreach (char e in states[^1] switch { '-' => ".TIRD", 'D' => ".D", _ => ".TIRDV" })
                    Extend(states + e switch { 'T' or 'R' => 'L', 'I' => 'U', 'D' => 'D', _ => states[^1] }, events + e);
            }
        }

        public char EventIn(int run) => _events[run - 1];

        public char StateAfter(int run) => _states[run];

        public RestoreOutcome GetOutcome(RestoreSpan span)
        {
            var (first, last) = ((int)span.FirstRun, (int)span.LastRun);

            if (_states[first - 1] is 'D' || _states[last] is '-')
                return RestoreOutcome.LeftOut;

            for (int run = first; run <= last; run++)
            {
                // The state changed, or an R says that it did between two runs, unless it repeats that of the run before.
                if (_states[run] != _states[run - 1] && !(_states[run - 1] is 'L' && _states[run] is 'U'))
                    return RestoreOutcome.Indeterminate;

                if (EventIn(run) is 'R' && (run is 1 || EventIn(run - 1) is not 'R'))
                    return RestoreOutcome.Indeterminate;
            }

            return _states[last] is 'U' ? RestoreOutcome.Indeterminate : RestoreOutcome.Live;
        }

        public override string ToString() => $"{_states[0]} {_events}";
    }

    // What the applies make of a history, by 10.3 and 10.12.
    private sealed class Applied
    {
        public Applied(History history, int baseRun, bool isDeletedOnly, int lostAfter)
        {
            History = history;
            IsHeld = !isDeletedOnly && history.StateAfter(baseRun) is 'L' or 'U';
            IsMarked = history.StateAfter(baseRun) is 'U';

            for (int run = baseRun; ; run++)
            {
                if (run > baseRun)
                    Apply(run, history.EventIn(run), isDeletedOnly);

                WasHeld |= IsHeld;

                if (run == lostAfter)
                    IsHeld = false;

                if (run == history.ToString().Length - 2)
                    break;
            }
        }

        public History History { get; }

        public List<ManifestLine> Lines { get; } = [];

        public bool IsHeld { get; private set; }

        public bool WasHeld { get; private set; }

        public bool IsMarked { get; private set; }

        public bool IsInChain { get; set; }

        public bool IsTrimmed { get; set; }

        public override string ToString() => $"{History} [{string.Join(' ', Lines.Select(l => $"{(char)l.Kind}{l.Run}"))}{(IsMarked ? " M" : string.Empty)}]";

        private void Apply(int run, char e, bool isDeletedOnly)
        {
            if (e is '.')
                return;

            if (e is not 'V')
            {
                if (isDeletedOnly ? e is 'T' && !IsMarked : !IsHeld)
                    Lines.Add(ManifestLine.Added(run, History.File, 1));

                if (e is 'D')
                    Lines.Add(ManifestLine.Deleted(run, History.File, 1));

                if (e is 'R' || (IsMarked && e is 'T' or 'D'))
                    Lines.Add(ManifestLine.Resolved(run, History.File));

                IsMarked = e is 'I';
            }

            IsHeld |= !isDeletedOnly || e is 'D';
        }
    }
}
