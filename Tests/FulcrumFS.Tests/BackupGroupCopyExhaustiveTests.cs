using System.Collections.Concurrent;
using System.Globalization;
using FulcrumFS.Backup;
using static FulcrumFS.BackupGroupView;

namespace FulcrumFS;

// Review of slice T2: every small state of a group and of the chain's copy of it, with the plan carried out on a model of the chain and stopped at every point at
// which it can stop. What a reader sees is worked out by BackupGroupView and not by RepoGroupListing, so that the rule is stated twice. FULCRUMFS_EXHAUSTIVE
// makes the searches larger than they are in an ordinary run: some ten minutes and more in place of less than one.
[PrefixTestClass]
public sealed class BackupGroupCopyExhaustiveTests
{
    private static readonly bool _isLarge = Environment.GetEnvironmentVariable("FULCRUMFS_EXHAUSTIVE") is "1";
    private static readonly ParallelOptions _parallel = new() { MaxDegreeOfParallelism = 6 };

    public required TestContext TestContext { get; set; }

    // Every pair of states that the operations of a repository can lead to, in every order of them up to a length, with applies and stopped applies among them.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EveryHistory_WithEveryStop(bool withDamage) => CheckEveryHistory(withDamage, ["a", "b"], (withDamage ? 4 : 6) + (_isLarge ? 2 : 0));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EveryHistoryOfThreeVariants_WithEveryStop(bool withDamage)
    {
        CheckEveryHistory(withDamage, ["a", "b", "c"], (withDamage ? 3 : 4) + (_isLarge ? 1 : 0));
    }

    private void CheckEveryHistory(bool withDamage, string[] variants, int depth)
    {
        var seen = new ConcurrentDictionary<string, bool>();
        var report = new Report();
        var start = new Pair(Group("$main.txt=M"), [], []);
        seen.TryAdd(start.Key, true);
        List<Pair> frontier = [start];

        for (int step = 0; step <= depth && frontier.Count > 0; step++)
        {
            var next = new ConcurrentBag<Pair>();

            Parallel.ForEach(frontier, _parallel, pair =>
            {
                var stops = Check(pair, report);

                if (step == depth)
                    return;

                foreach (var follower in Follow(pair, variants, withDamage).Concat(stops))
                {
                    var canonical = follower.Canonical();

                    if (seen.TryAdd(canonical.Key, true))
                        next.Add(canonical);
                }
            });

            TestContext.WriteLine($"after {step} steps: {seen.Count} states");
            frontier = [.. next];
        }

        report.Assert(TestContext);
    }

    // Every set of names against every set of names, whether anything leads to it or not: a chain with leftovers, newer than the source, or not of it at all.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void EverySourceAgainstEveryChain_WithEveryStop(bool withDamage, bool isOtherContent)
    {
        CheckEverySourceAgainstEveryChain(withDamage, isOtherContent, isNamed: isOtherContent);
    }

    // The same content on both sides, and V lines that say that it has changed.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EverySourceAgainstEveryChain_WithVLinesForWhatHasNotChanged(bool withDamage)
    {
        CheckEverySourceAgainstEveryChain(withDamage, isOtherContent: false, isNamed: true);
    }

    private void CheckEverySourceAgainstEveryChain(bool withDamage, bool isOtherContent, bool isNamed)
    {
        string[] names = withDamage
            ? ["a.png", "a.jpg", "a.del", "a@1.png", "a.x.alias", "b.png", "b.a.png.alias", "b@1.a@1.png.alias", "b@1.del", "a@1.b.png.alias"]
            : ["a.png", "a.del", "a@1.png", "a@1.del", "b.png", "b.del", "b.a.png.alias", "b@1.a@1.png.alias", "b@1.a.png.alias", "a@2.$main.txt.alias"];

        CheckEveryPair(names[..(_isLarge ? names.Length : 7)], withDamage, isOtherContent, isNamed);
    }

    // Three variants: one whose file the others can name, one that can be named or name it, and one that names either.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void ThreeVariants_EverySourceAgainstEveryChain_WithEveryStop(bool withDamage, bool isOtherContent)
    {
        string[] names = withDamage
            ? ["a.png", "b.png", "b.a.png.alias", "c.a.png.alias", "c@1.b.png.alias", "c@1.x.alias", "b.x.alias", "a.jpg", "a@1.png"]
            : ["a.png", "b.png", "b@1.a.png.alias", "c.a.png.alias", "c@1.b.png.alias", "a.del", "a@1.png", "b.del", "c.png"];

        CheckEveryPair(names[..(_isLarge ? names.Length : 6)], withDamage, isOtherContent, isNamed: isOtherContent);
    }

    private void CheckEveryPair(string[] names, bool withDamage, bool isOtherContent, bool isNamed)
    {
        var report = new Report();
        string[] changed = isNamed ? [.. names.Select(VariantOf).OfType<string>().Distinct()] : [];

        Parallel.For(0, 1 << names.Length, _parallel, s =>
        {
            var source = Pick(names, s, "$main.txt=M", 'S');

            if (!withDamage && source.Keys.Select(VariantOf).Distinct().Any(v => v is not null && See(source, v).Kind is Seen.Damaged))
                return;

            for (int c = 0; c < 1 << names.Length; c++)
            {
                var chain = Pick(names, c, "$main.txt=M", isOtherContent ? 'C' : 'S');

                // A chain never holds an alias without its file.
                if (HasDanglingAlias(chain))
                    continue;

                Check(new Pair(source, chain, changed), report);
            }
        });

        report.Assert(TestContext);
    }

    private static SortedDictionary<string, string> Pick(string[] names, int mask, string mains, char content)
    {
        var group = Group(mains.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        for (int i = 0; i < names.Length; i++)
        {
            if ((mask & (1 << i)) is not 0)
                group[names[i]] = VariantOf(names[i]) is not null && IsData(names[i]) ? $"{content}:{names[i]}" : string.Empty;
        }

        return group;
    }

    // Main files that are not the same on both sides, and names that the repository does not know, with variants that are read from them.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EveryMainFileAgainstEveryOther_IsNeverReplacedOrRemoved(bool isOtherContent)
    {
        string[] sourceMains = ["$main.txt=M", "$main.jpg=J", "$main.txt=M $main.jpg=J"];
        string[] chainMains =
        [
            string.Empty, "$main.txt=M", "$main.txt=long", "$main.jpg=J", "$main.jpg=long", "$main.txt=long $main.jpg=J", "$main=N", "$main.txt=M $main=N",
        ];

        string[] sourceNames = ["a.$main.txt.alias", "a@1.$main.jpg.alias", "a.x.alias", "b.png", "a@1.b.png.alias"];
        string[] chainNames = ["a.$main.txt.alias", "a@1.$main.jpg.alias", "b.png", "b.del", "a@1.b.png.alias", "$deleted", "a.b.rebase", "Thumbs.db"];
        var report = new Report();

        foreach (string sourceMain in sourceMains)
        {
            foreach (string chainMain in chainMains)
            {
                Parallel.For(0, 1 << sourceNames.Length, _parallel, s =>
                {
                    var source = Pick(sourceNames, s, sourceMain, 'S');

                    for (int c = 0; c < 1 << chainNames.Length; c++)
                    {
                        var chain = Pick(chainNames, c, chainMain, isOtherContent ? 'C' : 'S');

                        if (!HasDanglingAlias(chain))
                            Check(new Pair(source, chain, isOtherContent ? ["a", "b"] : []), report);
                    }
                });
            }
        }

        report.Assert(TestContext);
    }

    // The rules of the tidy as they were before the slice, against those that it shares with the copy now: every set of names, in two orders.
    [TestMethod]
    public void Liveness_DecidesAsTheTidyDidBefore()
    {
        string[] names =
        [
            "$main.txt", "$main.jpg", "a.png", "a.jpg", "a.del", "a@1.png", "a@1.del", "a.x.alias", "a@1.x.alias", "a@2.b.png.alias", "b.png", "b.del",
            "b.a.png.alias", "b@1.a@1.png.alias", "b@1.$main.txt.alias", "b@2.del", "A.x.alias", "a.b.rebase", "Thumbs.db",
        ];

        long cases = 0;

        Parallel.For(0, 1 << names.Length, _parallel, mask =>
        {
            var files = names.Where((_, i) => (mask & (1 << i)) is not 0).Select(n => new RepoGroupFile(n, 0)).ToList();

            for (int order = 0; order < 2; order++)
            {
                var listing = new RepoGroupListing();
                listing.Load(default, files);
                var highest = TidyBefore.GetHighestGenerations(listing);
                var named = TidyBefore.GetNamedDataFiles(listing, highest);
                var liveness = new RepoGroupLiveness(listing.Entries);

                foreach (var entry in listing.Entries)
                {
                    if (TidyBefore.IsUnnamedLeftover(entry, highest, named) != !liveness.IsNeeded(entry))
                        throw new InvalidOperationException($"{entry.Name} in {string.Join(' ', files.Select(f => f.Name))}");

                    if (entry.Kind is RepoGroupEntryKind.DeleteMarker &&
                        TidyBefore.IsHidingAny(entry, listing) != RepoGroupLiveness.IsHidingAny(entry, listing.Entries))
                    {
                        throw new InvalidOperationException($"{entry.Name} in {string.Join(' ', files.Select(f => f.Name))}");
                    }
                }

                files.Reverse();
                Interlocked.Increment(ref cases);
            }
        });

        TestContext.WriteLine($"{cases} listings");
    }

    // --- The checks of one pair ---

    // Returns the pairs that the plan carried out leads to, whole and stopped. Where the plan turns on the content of files, it is checked with the answer and
    // without, as for a target that keeps no checksums.
    private static List<Pair> Check(Pair pair, Report report)
    {
        report.CountPair();
        var after = Check(pair, report, compares: true);

        if (Decide(pair.Source, pair.Chain, pair.Changed, compares: false).FilesToCompare.Count > 0)
        {
            report.CountCompared();
            after.AddRange(Check(pair, report, compares: false));
        }

        return after;
    }

    private static List<Pair> Check(Pair pair, Report report, bool compares)
    {
        var (source, chain, changed) = pair;
        var plan = Decide(source, chain, changed, compares);
        var after = new List<Pair>();
        var state = new SortedDictionary<string, string>(chain, StringComparer.Ordinal);
        var end = new SortedDictionary<string, string>(chain, StringComparer.Ordinal);

        foreach (var operation in plan.Operations)
            Apply(end, operation, source);

        string[] variants = [.. source.Keys.Concat(chain.Keys).Concat(end.Keys).Select(VariantOf).OfType<string>().Distinct()];

        // What is read through an alias of the main file is what the chain has of it, which is never replaced.
        var wanted = WithMainFilesOf(source, chain);
        var sourceSeen = variants.ToDictionary(v => v, v => See(wanted, v));
        var startSeen = variants.ToDictionary(v => v, v => See(chain, v));
        var hidden = variants.Where(v => startSeen[v].Kind is Seen.Missing).ToHashSet();
        string[] kept = [.. chain.Keys.Where(n => VariantOf(n) is null)];

        CheckEnd();

        foreach (var stage in plan.Operations.GroupBy(o => o.Stage))
        {
            var operations = stage.ToArray();

            for (int mask = 0; mask < 1 << operations.Length; mask++)
            {
                var stopped = new SortedDictionary<string, string>(state, StringComparer.Ordinal);

                for (int i = 0; i < operations.Length; i++)
                {
                    if ((mask & (1 << i)) is not 0)
                        Apply(stopped, operations[i], source);
                }

                CheckStop(stopped, stage.Key);
                after.Add(new(source, stopped, changed));
            }

            foreach (var operation in operations)
                Apply(state, operation, source);

            hidden.UnionWith(variants.Where(v => See(state, v).Kind is Seen.Missing));
        }

        after.Add(new(source, end, []));
        return after;

        void CheckEnd()
        {
            foreach (string v in variants)
            {
                var was = startSeen[v];
                var want = sourceSeen[v];
                var got = See(end, v);

                if (want.Kind is not Seen.Damaged)
                {
                    if (got != want)
                        Add($"END: a variant does not read as in the source ({want.Kind} read as {got.Kind})", $"{v}");
                }
                else if (got.Kind is Seen.Live && got != was)
                {
                    Add($"END: a damaged variant reads as what the chain did not show of it (was {was.Kind})", $"{v}: {got.Content}");
                }
                else if (was.Kind is Seen.Live && got.Kind is not Seen.Live)
                {
                    bool isRetiredInSource = source.Keys.Any(n => VariantOf(n) == v && n.EndsWith(".del", StringComparison.Ordinal));

                    // The file is there with the content that it had, is that of a live variant or of none, and has nothing above it that another alias needs:
                    // nothing took it from the damaged one.
                    int generation = chain.Keys.Where(n => VariantOf(n) == v).Max(GenerationOf);
                    bool isInTheWay = (VariantOf(was.DataName!) is { } owner && owner != v && See(source, owner).DataName != was.DataName) ||
                        end.Keys.Any(n => VariantOf(n) == v && IsData(n) && GenerationOf(n) > generation);
                    bool isKept = end.TryGetValue(was.DataName!, out string? content) && content == was.Content;

                    if (compares && isKept && !isRetiredInSource && !isInTheWay && got.Kind is Seen.Missing)
                        Add("END: the chain loses a damaged variant whose file it still has", v);
                    else
                        Add($"NOTE end: the chain loses a damaged variant that it showed (source has a marker: {isRetiredInSource}, compared: {compares})", v);
                }
            }

            if (HasDanglingAlias(end))
                Add("END: an alias without its data file", string.Empty);

            foreach (string name in source.Keys.Where(n => IsMain(n) && !kept.Contains(n)))
            {
                if (!end.TryGetValue(name, out string? content) || content != source[name])
                    Add("END: main file", name);
            }

            if (!sourceSeen.Values.Any(s => s.Kind is Seen.Damaged) &&
                !end.Keys.SequenceEqual(TidiedNames(source).Where(n => IsMain(n) || VariantOf(n) is not null).Union(kept).Order(StringComparer.Ordinal)))
            {
                Add("END: not the names of the tidied source", string.Empty);
            }

            if (plan.ChainBytes != Size(end) || plan.BytesAdded - plan.BytesRemoved != Size(end) - Size(chain) ||
                plan.BytesAdded != plan.Operations.Where(o => o.IsPut).Sum(o => o.Length))
            {
                Add("END: bytes", $"{plan.BytesAdded} {plan.BytesRemoved} {plan.ChainBytes}");
            }

            // A main file that is not as in the source is reported, and nothing else of the chain is.
            int mismatches = chain.Count(f => IsMain(f.Key) && (!source.TryGetValue(f.Key, out string? content) || LengthOf(content) != LengthOf(f.Value)));

            if (plan.Damage.Count(d => d.Kind is RepoGroupDamageKind.BackupMismatch) != mismatches)
                Add("END: the main files that differ are not those that are reported", $"{mismatches}");

            if (plan.IsHeldByChain != chain.Keys.Any(IsMain))
                Add("END: whether the chain holds the group", string.Empty);

            if (Decide(source, end, [], compares).Outcome is not BackupGroupCopyOutcome.UpToDate)
                Add("END: the next plan is not empty", string.Empty);

            if (Decide(source, end, changed, compares).Operations.Any(o => o.Stage is not BackupGroupCopyStage.PutDataFiles))
                Add("END: the next plan with the same V lines does more than put data files", string.Empty);
        }

        void CheckStop(SortedDictionary<string, string> stopped, BackupGroupCopyStage stage)
        {
            report.CountStop();

            if (HasDanglingAlias(stopped))
                Add($"STOP in {stage}: an alias without its data file", Show(stopped));

            if (kept.Any(n => !stopped.TryGetValue(n, out string? content) || content != chain[n]))
                Add($"STOP in {stage}: a main file or a name that is not known was replaced or removed", Show(stopped));

            foreach (string v in variants)
            {
                var got = See(stopped, v);

                if (FindProblemAtStop(wanted, chain, stopped, v) is { } problem)
                    Add($"STOP in {stage}: {problem} ({sourceSeen[v].Kind} in the source)", $"{v}: {got.Content}; {Show(stopped)}");

                if (sourceSeen[v].Kind is not Seen.Live && got.Kind is Seen.Live && hidden.Contains(v))
                    Add($"STOP in {stage}: a variant that is not live in the source comes back", $"{v}; {Show(stopped)}");

                if (sourceSeen[v].Kind is Seen.Live && got.Kind is Seen.Live && got != sourceSeen[v] && got != startSeen[v])
                    Add("NOTE stop: a live variant reads as an older generation of its own", $"{v}: {got.Content}; {Show(stopped)}");

                if (sourceSeen[v].Kind is Seen.Live && startSeen[v].Kind is Seen.Live && got.Kind is not Seen.Live)
                    Add($"NOTE stop: a variant that is live before and after reads as {got.Kind}", $"{v}; {Show(stopped)}");
            }

            // It is gone on with to the same end.
            var again = new SortedDictionary<string, string>(stopped, StringComparer.Ordinal);

            foreach (var operation in Decide(source, stopped, changed, compares).Operations)
                Apply(again, operation, source);

            if (!again.SequenceEqual(end))
                Add($"STOP in {stage}: gone on with to another end", $"{Show(stopped)} => {Show(again)}");
        }

        void Add(string what, string detail) => report.Add(what, () =>
            $"source: {Show(source)} | chain: {Show(chain)} | V: {string.Join(' ', changed)} | plan: {string.Join(", ", BackupGroupCopyCheck.Describe(plan))} " +
            $"| end: {Show(end)} | {detail}");
    }

    // As the apply decides, which compares the files on which the plan turns if the target keeps checksums.
    private static BackupGroupCopyPlan Decide(
        SortedDictionary<string, string> source, SortedDictionary<string, string> chain, string[] changed, bool compares)
    {
        var (sourceListing, chainListing) = (List(source, RepoGroupPlace.Files), List(chain, RepoGroupPlace.None));
        var plan = BackupGroupCopyPlan.Create(sourceListing, chainListing, changed);

        return compares && plan.FilesToCompare.Count > 0
            ? BackupGroupCopyPlan.Create(sourceListing, chainListing, changed, [.. plan.FilesToCompare.Where(n => source[n] == chain[n])])
            : plan;

        static BackupGroupListing List(SortedDictionary<string, string> group, RepoGroupPlace place)
        {
            var listing = new BackupGroupListing();
            listing.Load(BackupGroupCopyCheck.File, group.Reverse().Select(f => new RepoGroupFile(f.Key, LengthOf(f.Value))), place);
            return listing;
        }
    }

    private static void Apply(SortedDictionary<string, string> group, BackupGroupOperation operation, SortedDictionary<string, string> source)
    {
        if (operation.IsPut)
            group[operation.Name] = operation.IsFromSource ? source[operation.Name] : string.Empty;
        else if (!group.Remove(operation.Name))
            throw new InvalidOperationException($"{operation.Name} is deleted and not there");
    }

    // Every content of a variant has the same length, so that nothing but a V line tells one from another. A main file can be of another length.
    private static long LengthOf(string content) => content.Length is 0 ? 0 : content is "long" ? 2 : 1;

    private static long Size(SortedDictionary<string, string> group) => group.Values.Sum(LengthOf);

    // --- The operations of a repository ---

    private static IEnumerable<Pair> Follow(Pair pair, string[] variants, bool withDamage)
    {
        var (source, chain, changed) = pair;

        foreach (string v in variants)
        {
            int highest = source.Keys.Where(n => VariantOf(n) == v).Select(GenerationOf).DefaultIfEmpty(-1).Max();
            string stem = Stem(v, highest + 1);
            string[] changedToo = [.. changed.Append(v).Distinct().Order(StringComparer.Ordinal)];

            yield return With(changedToo, (stem + ".png", "new"));
            yield return With(changedToo, (stem + ".$main.txt.alias", string.Empty));

            // An alias names the data file that its source resolves to.
            foreach (string other in variants.Where(o => o != v))
            {
                if (See(source, other) is { Kind: Seen.Live, DataName: { } target } && target is not "$main.txt")
                    yield return With(changedToo, ($"{stem}.{target}.alias", string.Empty));
            }

            if (See(source, v).Kind is not Seen.Missing)
                yield return With(changedToo, (Stem(v, highest) + ".del", string.Empty));

            if (withDamage && highest >= 0 && See(source, v).Kind is not Seen.Missing)
            {
                yield return With(changed, (Stem(v, highest) + ".x.alias", string.Empty));

                // Not over one that is there: that would be other content of the same length, which nothing can tell.
                if (!source.ContainsKey(Stem(v, highest) + ".gif"))
                    yield return With(changed, (Stem(v, highest) + ".gif", "new"));
            }
        }

        var tidied = Group([.. TidiedNames(source).Select(n => $"{n}={source[n]}")]);
        yield return new(tidied, chain, changed);

        if (!withDamage)
            yield break;

        foreach (string lost in source.Keys.Where(n => n is not "$main.txt"))
        {
            var group = new SortedDictionary<string, string>(source, StringComparer.Ordinal);
            group.Remove(lost);
            yield return new(group, chain, changed);
        }

        Pair With(string[] nowChanged, (string Name, string Content) file)
        {
            return new(new(source, StringComparer.Ordinal) { [file.Name] = file.Content }, chain, nowChanged);
        }
    }

    // What the tidy leaves, by the plan's 8.3 and decisions 30 and 176, stated without RepoGroupLiveness.
    private static List<string> TidiedNames(SortedDictionary<string, string> group)
    {
        var live = group.Keys.Where(n => VariantOf(n) is not { } v || (!n.EndsWith(".del", StringComparison.Ordinal) && IsLive(n, v))).ToList();
        var kept = live.Concat(live.Select(TargetOf).OfType<string>().Where(group.ContainsKey)).ToHashSet();

        foreach (string marker in group.Keys.Where(n => n.EndsWith(".del", StringComparison.Ordinal)))
        {
            string v = VariantOf(marker)!;
            int lower = group.Keys.Where(n => n.EndsWith(".del", StringComparison.Ordinal) && VariantOf(n) == v).Select(GenerationOf)
                .Where(g => g < GenerationOf(marker)).DefaultIfEmpty(-1).Max();

            if (kept.Any(n => VariantOf(n) == v && !n.EndsWith(".del", StringComparison.Ordinal) && GenerationOf(n) > lower && GenerationOf(n) <= GenerationOf(marker)))
                kept.Add(marker);
        }

        return [.. kept.Order(StringComparer.Ordinal)];

        bool IsLive(string name, string v)
        {
            int highest = group.Keys.Where(n => VariantOf(n) == v).Max(GenerationOf);
            return GenerationOf(name) == highest && !group.ContainsKey(Stem(v, highest) + ".del");
        }
    }

    private static string Stem(string v, int generation) => generation is 0 ? v : string.Create(CultureInfo.InvariantCulture, $"{v}@{generation}");

    private static SortedDictionary<string, string> Group(params string[] files)
    {
        return new(files.Select(f => f.Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : string.Empty), StringComparer.Ordinal);
    }

    private static string Show(SortedDictionary<string, string> group) => string.Join(' ', group.Select(f => f.Value.Length is 0 ? f.Key : $"{f.Key}={f.Value}"));

    private sealed record Pair(SortedDictionary<string, string> Source, SortedDictionary<string, string> Chain, string[] Changed)
    {
        public string Key => $"{Show(Source)}|{Show(Chain)}|{string.Join(' ', Changed)}";

        // The contents numbered in the order in which they are met, so that states that differ only in what the contents are called are one.
        public Pair Canonical()
        {
            var numbers = new Dictionary<string, string>(StringComparer.Ordinal) { [string.Empty] = string.Empty, ["M"] = "M" };
            var source = Rename(Source);
            return new(source, Rename(Chain), Changed);

            SortedDictionary<string, string> Rename(SortedDictionary<string, string> group)
            {
                var renamed = new SortedDictionary<string, string>(StringComparer.Ordinal);

                foreach (var (name, content) in group)
                {
                    if (!numbers.TryGetValue(content, out string? number))
                        numbers.Add(content, number = $"c{numbers.Count - 1}");

                    renamed.Add(name, number);
                }

                return renamed;
            }
        }
    }

    // How often each kind of thing was found, with the shortest example.
    private sealed class Report
    {
        private readonly ConcurrentDictionary<string, (long Count, string Example)> _found = new();
        private long _pairs;
        private long _stops;
        private long _compared;

        public void CountPair() => Interlocked.Increment(ref _pairs);

        public void CountCompared() => Interlocked.Increment(ref _compared);

        public void CountStop() => Interlocked.Increment(ref _stops);

        public void Add(string what, Func<string> getExample)
        {
            string example = getExample();

            _found.AddOrUpdate(what, (1, example), (_, known) =>
                (known.Count + 1, example.Length < known.Example.Length ? example : known.Example));
        }

        // What begins with NOTE is what the plan accepts, or what is to be judged.
        public void Assert(TestContext context)
        {
            string text = $"{_pairs} pairs, {_stops} stops, {_compared} pairs with files to compare\n" +
                string.Join('\n', _found.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Value.Count} x {f.Key}\n    {f.Value.Example}"));

            context.WriteLine(text);

            if (Environment.GetEnvironmentVariable("FULCRUMFS_EXHAUSTIVE_REPORT") is { } path)
                File.AppendAllText(path, $"=== {context.TestDisplayName}\n{text}\n");

            _found.Keys.Where(k => !k.StartsWith("NOTE", StringComparison.Ordinal)).ShouldBeEmpty(text);
        }
    }

    // As they were in RepoGroupTidy before acdeeb6.
    private static class TidyBefore
    {
        public static Dictionary<string, (int Generation, bool IsRetired)> GetHighestGenerations(RepoGroupListing listing)
        {
            var highest = new Dictionary<string, (int Generation, bool IsRetired)>(StringComparer.Ordinal);

            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.VariantId is not { } variantId)
                    continue;

                bool isMarker = entry.Kind is RepoGroupEntryKind.DeleteMarker;

                if (!highest.TryGetValue(variantId, out var known) || entry.Generation > known.Generation)
                    highest[variantId] = (entry.Generation, isMarker);
                else if (entry.Generation == known.Generation && isMarker)
                    highest[variantId] = (known.Generation, true);
            }

            return highest;
        }

        public static HashSet<string>? GetNamedDataFiles(RepoGroupListing listing, Dictionary<string, (int Generation, bool IsRetired)> highest)
        {
            HashSet<string>? named = null;

            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.Kind is RepoGroupEntryKind.Alias && !IsLeftover(entry, highest))
                    (named ??= new(StringComparer.Ordinal)).Add(entry.AliasTarget!);
            }

            return named;
        }

        public static bool IsUnnamedLeftover(RepoGroupEntry entry, Dictionary<string, (int Generation, bool IsRetired)> highest, HashSet<string>? named)
        {
            return IsLeftover(entry, highest) && (entry.Kind is not RepoGroupEntryKind.Data || named?.Contains(entry.Name) is not true);
        }

        private static bool IsLeftover(RepoGroupEntry entry, Dictionary<string, (int Generation, bool IsRetired)> highest)
        {
            if (entry.Kind is RepoGroupEntryKind.DeleteMarker || entry.VariantId is not { } variantId)
                return false;

            var (generation, isRetired) = highest[variantId];
            return entry.Generation < generation || isRetired;
        }

        public static bool IsHidingAny(RepoGroupEntry marker, RepoGroupListing listing)
        {
            int nextLower = -1;
            int highestHidden = -1;

            for (int i = 0; i < listing.Count; i++)
            {
                var entry = listing[i];

                if (entry.VariantId != marker.VariantId || entry.Generation > marker.Generation)
                    continue;

                if (entry.Kind is not RepoGroupEntryKind.DeleteMarker)
                    highestHidden = Math.Max(highestHidden, entry.Generation);
                else if (entry.Generation < marker.Generation)
                    nextLower = Math.Max(nextLower, entry.Generation);
            }

            return highestHidden > nextLower;
        }
    }
}
