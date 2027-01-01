using FulcrumFS.Backup;

namespace FulcrumFS;

// Random histories of one chain: runs that add and delete files and report deletions again, merges that are interrupted or not, trims at any time that end at any
// call, and a close. What a restore has to give is worked out from what the runs did, and from nothing of the chain.
[PrefixTestClass]
public sealed class BackupChainTrimHistoryTests
{
    private const long MaxRuns = 9;
    private const int Histories = 12;

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task RandomHistories_AreReadByARestoreAsTheyWere_AndEndWithNothingThatHasExpired()
    {
        string[] kinds = ["crash", "lease", "unreachable", "lost answer", "late", "lease afterwards"];
        int trims = 0;
        int interrupted = 0;
        int merges = 0;
        int removed = 0;
        int restores = 0;

        for (int seed = 1; seed <= Histories; seed++)
        {
            var random = new Random(seed);
            var target = new FakeBackupTarget(seed) { PageLength = 1 + (seed % 5) };
            await using var h = new BackupTrimTestHarness(new FakeBackupTargetTestHost(target, null));
            var world = new World();
            var merged = new HashSet<long>();
            var steps = new List<string>();

            await h.Chain.BaseAsync(1, world.Live);

            while (world.Newest < MaxRuns || steps.Count < 20)
            {
                int choice = random.Next(10);

                if (choice < 5 && world.Newest < MaxRuns)
                {
                    string changes = world.Run(random);
                    steps.Add($"run {world.Newest}: {changes}");
                    await h.Chain.ApplyAsync(world.Newest, changes);
                }
                else if (choice is 5)
                {
                    long trimmed = h.Chain.Info.TrimmedThrough?.Run ?? 0;
                    long first = Math.Max(2, trimmed + 1) + random.Next(4);
                    long last = first + random.Next(1, 3);

                    if (last > world.Newest || merged.Any(r => r >= first && r <= last))
                        continue;

                    bool isInterrupted = random.Next(2) is 0;
                    steps.Add($"merge {first} to {last}, interrupted: {isInterrupted}");
                    await h.Chain.MergeAsync(first, last, isInterrupted);

                    for (long run = first; run <= last; run++)
                        merged.Add(run);

                    merges++;
                }
                else
                {
                    // Between nothing and all of the runs so far have expired.
                    h.Now = BackupTrimTestHarness.DueOf(random.NextInt64(0, world.Newest + 1));
                    string what = random.Next(3) is 0 ? "nothing" : kinds[random.Next(kinds.Length)];
                    int end = random.Next(1, 14);
                    int calls = 0;

                    if (what is not "nothing")
                    {
                        target.Calling = call =>
                        {
                            if (++calls == end)
                                BackupChainInterruptionTests.End(target, h.Chain.Address, call, what);

                            return Task.CompletedTask;
                        };
                    }

                    steps.Add($"trim at {h.Now:s}, {what} at the call {end}");
                    trims++;

                    try
                    {
                        await h.TryTrimAsync();
                    }
                    catch (Exception ex) when (ex is BackupTargetException or FakeBackupCrashException)
                    {
                        interrupted++;
                    }

                    target.Calling = null;
                    await h.Chain.RefreshAsync();
                }

                // A run alone changes nothing of what a trim is about.
                if (!steps[^1].StartsWith("run", StringComparison.Ordinal))
                    await CheckAsync(h, world, random, $"seed {seed}: {string.Join("; ", steps)}");
            }

            restores += h.Restores;
            string history = $"seed {seed}: {string.Join("; ", steps)}";

            if (seed % 2 is 0)
            {
                await h.TrimAsync(BackupTrimTestHarness.DueOf(MaxRuns));
                var chain = await h.ReadAsync();
                BackupTrimTestHarness.ManifestRuns(chain).ShouldBeEmpty(history);
                h.NamesOfGroups(chain).ShouldBe(world.Live, history);
                BackupApplyTestHarness.GroupsOf(chain).Values.Sum(BackupApplyTestHarness.Size).ShouldBe((await h.ReadInfoAsync()).Bytes, history);
                continue;
            }

            await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(MaxRuns, RestoreTestHarness.Hour(MaxRuns + 1)) });
            (await h.TrimAsync(BackupTrimTestHarness.DueOf(MaxRuns + 1))).IsChainRemoved.ShouldBeTrue(history);
            (await h.ReadAsync()).ShouldBeEmpty(history);
            removed++;
        }

        TestContext.WriteLine($"{trims} trims, {interrupted} of them interrupted, {merges} merges, {removed} chains removed, {restores} restores.");
        interrupted.ShouldBeGreaterThan(Histories);
        merges.ShouldBeGreaterThan(Histories / 4);
    }

    private static async Task CheckAsync(BackupTrimTestHarness h, World world, Random random, string because)
    {
        var chain = await h.ReadAsync();
        var info = BackupApplyTestHarness.ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]);
        long trimmed = info.TrimmedThrough?.Run ?? 0;

        // No run that has not expired by the last trim, and nothing of the others without a manifest that says so.
        if (trimmed > 0)
            BackupTrimTestHarness.DueOf(trimmed).ShouldBeLessThanOrEqualTo(h.Latest, because);

        var named = BackupTrimTestHarness.ManifestRuns(chain).SelectMany(r => BackupApplyTestHarness.ManifestOf(chain, r).Lines)
            .Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => h.Chain.NameOf(l.FileGuid));

        h.NamesOfGroups(chain).Except(world.Live).Except(named).ShouldBeEmpty(because);

        // From the first run that the chain still accepts, and from any later one or the empty span at the end.
        long lowest = Math.Max(2, trimmed + 1);

        foreach (long first in new[] { lowest, random.NextInt64(lowest, world.Newest + 2) }.Distinct())
            (await h.TryRestoreAsync(first, world.Newest, because)).ShouldBe(world.Restore(first, world.Newest), because);

        if (trimmed > 1)
            (await h.TryRestoreAsync(trimmed, world.Newest, because)).ShouldBeNull(because);
    }

    // What the runs of a repository did to its files.
    private sealed class World
    {
        private readonly Dictionary<string, (long Added, List<long> Deleted)> _files = new[] { "a", "b", "c", "d" }.ToDictionary(f => f, _ => (1L, new List<long>()));

        public long Newest { get; private set; } = 1;

        public string[] Live => [.. _files.Where(f => f.Value.Deleted.Count is 0).Select(f => f.Key).Order(StringComparer.Ordinal)];

        // Makes the next run and returns what it reports. Some runs report the deletions of the one before them again.
        public string Run(Random random)
        {
            Newest++;
            var changes = new List<string>();

            foreach (var (name, (_, deleted)) in _files.ToArray())
            {
                if (deleted.Count is 0 ? random.Next(4) is 0 : deleted[^1] == Newest - 1 && random.Next(3) is 0)
                {
                    deleted.Add(Newest);
                    changes.Add($"D {name}");
                }
            }

            for (int i = random.Next(3); i > 0; i--)
            {
                string name = $"f{_files.Count}";
                _files.Add(name, (Newest, []));
                changes.Add($"A {name}");
            }

            return string.Join(", ", changes);
        }

        // The table of the plan's section 11, for files that are never unresolved.
        public string Restore(long first, long last)
        {
            var kept = _files.Where(f => f.Value.Added <= last && !(f.Value.Deleted.Count > 0 && f.Value.Deleted[0] < first)).ToList();
            var indeterminate = kept.Where(f => f.Value.Added >= first || f.Value.Deleted.Exists(r => r >= first && r <= last)).Select(f => f.Key).ToList();

            return BackupTrimTestHarness.ShowOutcome(kept.Select(f => f.Key).Except(indeterminate), indeterminate);
        }
    }
}
