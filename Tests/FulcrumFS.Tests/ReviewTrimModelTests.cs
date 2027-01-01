using System.Globalization;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// A model of a review: the passes of the library and trims of the same chain in any order, each of which can end at any of its calls, over a repository that reclaims
// what the target has. BackupChainTrimHistoryTests makes the applies of its chains itself, and never has one end in the middle.
[PrefixTestClass]
public sealed class ReviewTrimModelTests
{
    private const int MaxRuns = 9;
    private const int Histories = 8;

    private static readonly string[] _kinds = ["crash", "lease", "unreachable", "lost answer", "late", "lease afterwards", "space", "denied"];

    public required TestContext TestContext { get; set; }

    private static DateTime DueOf(long run) => Times(run).SealedAt + Policy.Retention;

    // A larger pass takes the number of histories from the environment, and where they begin.
    private static (int First, int Count) GetHistories()
    {
        string? text = Environment.GetEnvironmentVariable("FULCRUMFS_REVIEW_TRIM_HISTORIES");
        int[] parts = text is null ? [1, Histories] : [.. text.Split(',').Select(p => int.Parse(p, CultureInfo.InvariantCulture))];

        return (parts[0], parts[1]);
    }

    [TestMethod]
    public async Task AppliesAndTrimsThatEndAnywhere_LeaveAChainThatEveryRestoreReadsAsTheRepositoryWas()
    {
        var counts = new Counts();
        var (firstSeed, histories) = GetHistories();

        for (int seed = firstSeed; seed < firstSeed + histories; seed++)
        {
            var random = new Random(seed);
            await using var h = await CreateAsync();
            h.MaxBatchGroups = 1 + (seed % 3);
            var world = new World(h, random);
            var steps = new List<string>();

            await h.MakeBaseAsync(new FakeBackupTarget(seed) { PageLength = 1 + (seed % 4), RepeatsPuts = seed % 2 is 0 });
            await h.OpenOwnerAsync();

            for (int step = 0; step < 24; step++)
            {
                string at = $"seed {seed}: {string.Join("; ", steps)}";

                switch (random.Next(8))
                {
                    case < 3 when world.Newest < MaxRuns:
                        steps.Add(world.Run());
                        continue;
                    case 3:
                        steps.Add(world.Reclaim(h.ReadCursor().AsOf.Run));
                        continue;
                    case < 6:
                        if (world.Newest is 1)
                            continue;

                        string passEnd = Arm(h, random, steps, 30);
                        var status = await h.PassAsync(world.Newest);
                        h.Fake.Calling = null;
                        status.State.ShouldNotBe(BackupTargetState.Stopped, $"{at}; {status.Failure}");
                        counts.Passes++;
                        counts.FailedPasses += status.State is BackupTargetState.Failed ? 1 : 0;
                        steps.Add($"pass to {world.Newest}{passEnd}: {status.State}");
                        break;
                    default:
                        var now = DueOf(random.NextInt64(0, world.Newest + 1));
                        world.Latest = now > world.Latest ? now : world.Latest;
                        string trimEnd = Arm(h, random, steps, 16);
                        counts.Trims++;

                        try
                        {
                            var result = await TrimAsync(h, now);
                            steps.Add($"trim at {now:s}{trimEnd}: {result.TrimmedManifests}, held {result.RunHeldByApply}");
                            counts.Held += result.RunHeldByApply is null ? 0 : 1;
                        }
                        catch (Exception ex) when (ex is BackupTargetException or FakeBackupCrashException)
                        {
                            steps.Add($"trim at {now:s}{trimEnd}: {ex.GetType().Name}");
                            counts.FailedTrims++;
                        }
                        finally
                        {
                            h.Fake.Calling = null;
                        }

                        break;
                }

                await CheckAsync(h, world, counts, $"seed {seed}: {string.Join("; ", steps)}");
            }

            string history = $"seed {seed}: {string.Join("; ", steps)}";

            if (world.Newest > 1)
                await h.ShouldSucceedAsync(world.Newest, history);

            await TrimAsync(h, DueOf(world.Newest));
            var chain = await h.ReadChainAsync();

            // A chain with nothing but its base is left as it is.
            BackupsOf(chain).ShouldBe(world.Newest > 1 ? [] : ["0000000001.manifest"], history);
            GroupsOf(chain).Keys.ShouldBe(world.Live, ignoreOrder: true, history);
            (await h.ReadInfoAsync()).Bytes.ShouldBe(GroupsOf(chain).Values.Sum(Size), history);
        }

        TestContext.WriteLine($"{counts}");
        counts.Leftovers.ShouldBeGreaterThan(0);
        counts.FailedTrims.ShouldBeGreaterThan(histories / 3);
        counts.FailedPasses.ShouldBeGreaterThan(histories / 3);
    }

    private static string Arm(BackupApplyTestHarness h, Random random, List<string> steps, int calls)
    {
        if (random.Next(5) is 0)
            return string.Empty;

        int end = random.Next(1, calls);
        string what = _kinds[random.Next(_kinds.Length)];

        h.Fake.Calling = call =>
        {
            // A key that cannot be deleted does not end anything: the trim goes on, and the next pass finds what it has left.
            if (what is "denied")
            {
                if (--end <= 0 && call.Operation is FakeBackupOperation.Delete)
                {
                    steps.Add("a key denied");
                    h.Fake.Fail(new(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied));
                    end = int.MaxValue;
                }
            }
            else if (--end is 0)
            {
                steps.Add($"{what} at {call.Operation} {call.Key}");
                BackupChainInterruptionTests.End(h, call, what);
            }

            return Task.CompletedTask;
        };

        return $", {what} at the call {end}";
    }

    private static async Task<BackupTrimResult> TrimAsync(BackupApplyTestHarness h, DateTime now)
    {
        var options = new BackupTrimOptions { LookAtTime = (_, _) => new(new CheckedTime(now, 0, BackupTimeValidation.SystemClock)) };

        return (await BackupChainTrim.TrimChainAsync(
            h.Fake, h.Address, options, waitsForLease: false, TimeProvider.System, workDirectory: null, default)).ShouldNotBeNull();
    }

    private static async Task CheckAsync(BackupApplyTestHarness h, World world, Counts counts, string because)
    {
        var chain = await h.ReadChainAsync();
        var info = ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]);
        string[] backups = BackupsOf(chain);
        long trimmed = info.TrimmedThrough?.Run ?? 0;

        long newest = backups.Where(b => b.EndsWith(".manifest", StringComparison.Ordinal)).Select(b => long.Parse(b.Split('.')[0], CultureInfo.InvariantCulture))
            .Append(info.AsOf!.Value.Run).Max();

        bool isPending = backups.Any(b => b.EndsWith(".plan", StringComparison.Ordinal) && long.Parse(b.Split('.')[0], CultureInfo.InvariantCulture) > newest);

        // Nothing has gone whose retention is not over.
        if (trimmed > 0)
            DueOf(trimmed).ShouldBeLessThanOrEqualTo(world.Latest, because);

        long lowest = Math.Max(2, trimmed + 1);

        // A trim has left the manifest of a run that it has trimmed.
        if (backups.Any(b => b.EndsWith(".manifest", StringComparison.Ordinal) && long.Parse(b.Split('.')[0], CultureInfo.InvariantCulture) <= trimmed))
            counts.Leftovers++;

        // From the lowest run, and sometimes from a later one or at the end.
        foreach (long first in new[] { lowest, lowest + (counts.Restores % (newest + 2 - lowest)) }.Distinct())
        {
            string at = $"{because}; restored from {first} to {newest}";
            var destination = h.Repo.Root.CombineDirectory("restored", PathOptions.None);
            var (live, indeterminate) = world.Restore(first, newest);
            RestoreResult result;

            try
            {
                result = await new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(newest), RestoreIdentity.Replace, destination).RunAsync(default);
            }
            catch (Exception ex) when (ex is BackupTargetException or InvalidOperationException)
            {
                throw new ShouldAssertException(at, ex);
            }

            counts.Restores++;
            result.MissingFiles.ShouldBeEmpty(at);
            result.Gaps.ShouldBeEmpty(at);
            result.SizeCheck.ShouldBe(isPending ? RestoreSizeCheck.NotCheckedUnfinishedBackup : RestoreSizeCheck.Passed, $"{at}: {result.MissingBytes}");

            var layout = new RepoLayout(destination);
            var all = Directory.EnumerateDirectories(layout.FilesDirectory.PathExport, "*", SearchOption.AllDirectories).Select(d => Path.GetFileName(d)!)
                .Where(n => n.Length is BackupText.IdLength).Select(Guid.Parse).ToHashSet();

            var open = layout.Journal.LostDirectory.GetChildFiles().SelectMany(RestoreWriterTestHarness.ReadLostFile).ToHashSet();

            live.Except(all).ShouldBeEmpty($"{at}: a live file is missing");
            indeterminate.Except(open).ShouldBeEmpty($"{at}: a file of the span is missing");
            all.Except(open).Except(live).ShouldBeEmpty($"{at}: a file is live that is not");

            // A deletion that two runs report is in the span as well if the second of them is. The database is asked about the file, and does not know it.
            open.Except(indeterminate).ShouldBeSubsetOf(world.DeletedIn(first, newest), at);

            destination.Delete(recursive: true);
        }
    }

    private sealed class Counts
    {
        public int Passes { get; set; }

        public int FailedPasses { get; set; }

        public int Trims { get; set; }

        public int FailedTrims { get; set; }

        public int Held { get; set; }

        public int Restores { get; set; }

        public int Leftovers { get; set; }

        public override string ToString()
        {
            return $"{Passes} passes, {FailedPasses} of them failed; {Trims} trims, {FailedTrims} of them failed and {Held} held by an apply, {Leftovers} times with a manifest left over; {Restores} restores.";
        }
    }

    // What the runs of a repository did to its files, and the groups that it has.
    private sealed class World
    {
        private readonly BackupApplyTestHarness _h;
        private readonly Random _random;
        private readonly Dictionary<Guid, (long Added, List<long> Deleted)> _files = [];
        private ushort _count;

        public World(BackupApplyTestHarness h, Random random)
        {
            (_h, _random) = (h, random);

            for (int i = 0; i < 4; i++)
                _files.Add(h.AddToBase(++_count, $"$main.txt=main {_count}", $"thumb.txt={new string('t', _count)}"), (1, []));
        }

        public long Newest { get; private set; } = 1;

        public DateTime Latest { get; set; }

        public Guid[] Live => [.. _files.Where(f => f.Value.Deleted.Count is 0).Select(f => f.Key)];

        public IEnumerable<Guid> DeletedIn(long first, long last) => _files.Where(f => f.Value.Deleted.Exists(r => r >= first && r <= last)).Select(f => f.Key);

        // Seals the change set of the next run. One after an interrupted run reports its deletions again, also more than once.
        public string Run()
        {
            Newest++;
            var lines = new List<ChangeSetLine>();

            foreach (var (file, (_, deleted)) in _files.ToArray())
            {
                if (deleted.Count is 0 ? _random.Next(4) is 0 : deleted[^1] == Newest - 1 && _random.Next(2) is 0 && _h.Groups.ContainsKey(file))
                {
                    if (deleted.Count is 0)
                        _h.SetGroup(file, RepoGroupPlace.Retained, _h.Groups[file]);

                    deleted.Add(Newest);
                    lines.Add(ChangeSetLine.Deleted(file));
                }
                else if (deleted.Count > 0 && _random.Next(3) is 0)
                {
                    // As of a run that could not list its touches, or that ended before it had removed them.
                    lines.Add(ChangeSetLine.VariantChanged(file, "thumb"));
                }
                else if (deleted.Count is 0 && _random.Next(4) is 0)
                {
                    var group = _h.Groups[file].Clone();
                    group.Files["thumb.txt"] = new string('v', _random.Next(1, 40));
                    _h.SetGroup(file, RepoGroupPlace.Files, group);
                    lines.Add(ChangeSetLine.VariantChanged(file, "thumb"));
                }
            }

            for (int i = _random.Next(3); i > 0; i--)
            {
                var file = BackupTestSupport.MakeFile(++_count, _count);
                bool isDeletedAtOnce = _random.Next(5) is 0;
                _files.Add(file, (Newest, isDeletedAtOnce ? [Newest] : []));

                _h.SetGroup(
                    file, isDeletedAtOnce ? RepoGroupPlace.Retained : RepoGroupPlace.Files, $"$main.txt=main {_count}", $"thumb.txt={new string('t', _count)}");

                lines.Add(isDeletedAtOnce ? ChangeSetLine.Deleted(file) : ChangeSetLine.Added(file));
            }

            _h.Seal(lines);
            return $"run {Newest}: {string.Join(", ", lines.Select(l => $"{(char)l.Kind} {l.FileGuid.ToString()[6..8]}"))}";
        }

        // Destroys some of the groups whose deletion the target has.
        public string Reclaim(long cursor)
        {
            var groups = _files.Where(f => f.Value.Deleted.Count > 0 && f.Value.Deleted[0] <= cursor && _h.Groups.ContainsKey(f.Key) && _random.Next(2) is 0)
                .Select(f => f.Key).ToList();

            groups.ForEach(_h.RemoveGroup);
            return $"reclaim {string.Join(' ', groups.Select(f => f.ToString()[6..8]))}";
        }

        // The table of the plan's section 11.
        public (Guid[] Live, Guid[] Indeterminate) Restore(long first, long last)
        {
            var kept = _files.Where(f => f.Value.Added <= last && !(f.Value.Deleted.Count > 0 && f.Value.Deleted[0] < first)).ToList();

            var indeterminate = kept.Where(f => f.Value.Added >= first || f.Value.Deleted.Exists(r => r >= first && r <= last)).Select(f => f.Key).ToArray();
            return ([.. kept.Select(f => f.Key).Except(indeterminate)], indeterminate);
        }
    }
}
