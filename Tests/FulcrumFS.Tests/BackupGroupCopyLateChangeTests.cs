using System.Collections.Concurrent;
using System.Globalization;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;
using static FulcrumFS.BackupGroupView;

namespace FulcrumFS;

// Verification of the fixes of slice T2: a copy whose source has changed in a way that the change set does not say, since a later one has it, and a source that changes between its listing and its copy. A variant can be late in the chain: it can
// be read as what the chain showed of it before. It must not be read as another variant, and one that had gone must not come back as it was before that.
//
// FULCRUMFS_EXHAUSTIVE makes the search larger.
[PrefixTestClass]
public sealed class BackupGroupCopyLateChangeTests
{
    private const string AliasOfA = "b.a.png.alias";

    private static readonly bool _isLarge = Environment.GetEnvironmentVariable("FULCRUMFS_EXHAUSTIVE") is "1";
    private static readonly ParallelOptions _parallel = new() { MaxDegreeOfParallelism = 6 };

    public required TestContext TestContext { get; set; }

    // --- A change that a later change set reports ---

    // Nothing runs at the same time here: the target is two change sets behind, as after any time in which it could not be reached. The first one names "z" and the
    // second one the change of "a" and "b". The pass ends once the chain is as of the first.
    [TestMethod]
    [DataRow("b is new", "a.png=old", "a.png=new b.a.png.alias", "b", null, "new")]
    [DataRow("b had content of its own", "a.png=old b.png=bbb", "a.png=new b@1.a.png.alias", "b", "bbb", "new")]
    [DataRow("a is retired again", "a.png=old", "a.png=new a.del b.a.png.alias", "b", null, "new")]
    [DataRow("a was retired and comes back", "a.png=old a.del c.a.png.alias", "a.png=new", "a", null, "new")]
    [DataRow("a had a later generation", "a.png=old a@1.png=two c.a.png.alias", "a.png=new", "a", "two", "new")]
    [DataRow("b was that alias before: only late", "a.png=old b.a.png.alias", "a.png=new b.a.png.alias", "b", "old", "new")]
    [DataRow("a alone: only late", "a.png=old", "a.png=new", "a", "old", "new")]
    public async Task ChangeOfALaterChangeSet_NeverGivesAVariantWhatItIsNot(
        string what, string chain, string source, string variantId, string? before, string after)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, ["$main.txt=main", .. chain.Split(' ')]);
        await h.MakeBaseAsync();
        h.SetGroup(file, RepoGroupPlace.Files, ["$main.txt=main", "z.png=z", .. source.Split(' ')]);
        h.Seal(ChangeSetLine.VariantChanged(file, "z"));
        h.Seal(
            ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"), ChangeSetLine.VariantChanged(file, "c"));

        h.Fake.Calling = call =>
        {
            if (call.Key == BackupChainLayout.GetPlanKey(3))
                h.Fake.CrashWriter(h.Address);

            return Task.CompletedTask;
        };

        await h.OpenOwnerAsync();
        (await h.PassAsync()).State.ShouldBe(BackupTargetState.Failed);
        h.Fake.Calling = null;
        (await h.ReadInfoAsync()).AsOf.ShouldBe(Reference(2));

        var group = GroupsOf(await h.ReadChainAsync())[file];
        string shown = BackupGroupCopyCheck.Show(group);

        // The second change set mends it, whatever it was.
        await h.ShouldSucceedAsync();
        GroupsOf(await h.ReadChainAsync())[file].Read(variantId).ShouldBe(after, what);

        new[] { before, after, null }.ShouldContain(group.Read(variantId), $"{what}: {shown}");
    }

    // --- A change between the listing and the copy ---

    // The numbering of "a" begins again while the apply is on the way to its file, which has the same name and the same length then. Every change has its touch.
    [TestMethod]
    [DataRow("b is retired", "a.png=two", false)]
    [DataRow("b gets content of its own", "a.png=two b@1.png=bbb", false)]
    [DataRow("b is retired, on a target that keeps checksums", "a.png=two", true)]
    public async Task ChangeBetweenTheListingAndTheCopy_NeverGivesAVariantWhatItIsNot(string what, string later, bool keepsChecksums)
    {
        await using var h = await CreateAsync();
        var file = h.AddToBase(1, "$main.txt=main");
        await h.MakeBaseAsync(new FakeBackupTarget(1) { KeepsChecksums = keepsChecksums });
        h.SetGroup(file, RepoGroupPlace.Files, "$main.txt=main", "a.png=one", AliasOfA);
        h.Seal(ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "b"));

        h.Fake.Calling = call =>
        {
            if (call.Operation is FakeBackupOperation.Put && call.Key!.EndsWith("/a.png", StringComparison.Ordinal))
            {
                // The times of two files that a repository gets one after another differ.
                h.Touch(file, "a", "b");
                h.SetGroup(file, RepoGroupPlace.Files, ["$main.txt=main", .. later.Split(' ')]);
                File.SetLastWriteTimeUtc(h.Layout.GetGroupDirectory(file).CombineFile("a.png").PathExport, DateTime.UtcNow.AddSeconds(5));
                h.Fake.Calling = null;
            }

            return Task.CompletedTask;
        };

        await h.ApplyAllAsync();
        var group = GroupsOf(await h.ReadChainAsync())[file];
        new[] { "one", "bbb", null }.ShouldContain(group.Read("b"), $"{what}: {BackupGroupCopyCheck.Show(group)}");
    }

    // --- Every history ---

    // The changes after some point are those of a later change set, and nothing says them to the apply. Every plan is stopped everywhere, and what a stop leaves
    // goes on with other changes and applies.
    //
    // The target can be any number of change sets behind: of the changes that are said later, the next change set can have any part.
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public void EveryHistory_WithChangesThatALaterChangeSetReports(bool withDamage, bool keepsChecksums)
    {
        CheckEveryHistory(["a", "b"], withDamage, keepsChecksums, (withDamage ? 5 : 7) + (_isLarge ? 2 : 0));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public void EveryHistoryOfThreeVariants_WithChangesThatALaterChangeSetReports(bool withDamage, bool keepsChecksums)
    {
        CheckEveryHistory(["a", "b", "c"], withDamage, keepsChecksums, (withDamage ? 4 : 5) + (_isLarge ? 1 : 0));
    }

    private void CheckEveryHistory(string[] variants, bool withDamage, bool keepsChecksums, int depth)
    {
        var seen = new ConcurrentDictionary<string, bool>();
        var found = new ConcurrentDictionary<string, (long Count, string Example)>();
        var start = new State(new(StringComparer.Ordinal) { ["$main.txt"] = "M" }, new(StringComparer.Ordinal), [], [], false, []);
        List<State> frontier = [start];
        seen.TryAdd(start.Key, true);
        long states = 0;
        long stops = 0;

        for (int step = 0; step <= depth && frontier.Count > 0; step++)
        {
            var next = new ConcurrentBag<State>();

            Parallel.ForEach(frontier, _parallel, state =>
            {
                Interlocked.Increment(ref states);
                var followers = Apply(state);

                if (step == depth)
                    return;

                foreach (var follower in followers.Concat(Change(state, variants)).Concat(withDamage ? Damage(state, variants) : []))
                {
                    var canonical = follower.Canonical();

                    if (seen.TryAdd(canonical.Key, true))
                        next.Add(canonical);
                }
            });

            frontier = [.. next];
        }

        string text = $"{states} states, {stops} stops\n" + string.Join('\n', found.OrderBy(f => f.Key).Select(f => $"{f.Value.Count} x {f.Key}\n    {f.Value.Example}"));
        TestContext.WriteLine(text);
        found.Keys.Where(k => !k.StartsWith("NOTE", StringComparison.Ordinal)).ShouldBeEmpty(text);

        List<State> Apply(State state)
        {
            var plan = Decide(state.Source, state.Chain, state.Named, keepsChecksums);
            var chain = new SortedDictionary<string, string>(state.Chain, StringComparer.Ordinal);
            var after = new List<State>();

            foreach (var stage in plan.Operations.GroupBy(o => o.Stage))
            {
                var operations = stage.ToArray();

                for (int mask = 0; mask < (1 << operations.Length) - 1; mask++)
                {
                    var stopped = new SortedDictionary<string, string>(chain, StringComparer.Ordinal);

                    for (int i = 0; i < operations.Length; i++)
                    {
                        if ((mask & (1 << i)) is not 0)
                            Carry(stopped, operations[i], state.Source);
                    }

                    Interlocked.Increment(ref stops);
                    Look(state, plan, stopped, "STOP");
                    after.Add(state with { Chain = stopped, HasBegun = true });
                }

                foreach (var operation in operations)
                    Carry(chain, operation, state.Source);
            }

            Look(state, plan, chain, "END");

            // What was copied once more because it could have changed is not copied at every apply from then on.
            if (Decide(state.Source, chain, [], keepsChecksums).Outcome is not BackupGroupCopyOutcome.UpToDate)
                Add("END: the next apply does something again that nothing asks for", state, plan, chain, string.Empty);

            for (int part = 0; part < 1 << state.Late.Length; part++)
            {
                after.Add(state with
                {
                    Chain = chain,
                    HasBegun = false,
                    Named = [.. state.Late.Where((_, i) => (part & (1 << i)) is not 0)],
                    Late = [.. state.Late.Where((_, i) => (part & (1 << i)) is 0)],
                });
            }

            return after;
        }

        void Look(State state, BackupGroupCopyPlan plan, SortedDictionary<string, string> chain, string where)
        {
            foreach (string v in variants)
            {
                var got = See(chain, v);

                if (got.Kind is not Seen.Live || got == See(state.Source, v) || got == See(state.Chain, v))
                    continue;

                // An older generation of its own that the source has for an alias is what a stop can show of a live variant (the plan's 10.3).
                bool isAccepted = where is "STOP" && See(state.Source, v).Kind is Seen.Live && HasOwnContent(state.Source, v, got.Content!);

                string what;

                if (isAccepted)
                    what = "NOTE STOP: an older generation that the source has";
                else if (!state.Own.Contains($"{v}:{got.Content}"))
                    what = $"{where}: a variant has content that it never had";
                else if (See(state.Chain, v).Kind is Seen.Missing)
                    what = $"{where}: a variant that the chain did not show comes back as it once was";
                else
                    what = $"{(where is "END" ? string.Empty : "NOTE ")}{where}: a variant goes back to what it was before what the chain showed";

                Add(what, state, plan, chain, $"{v}: {got.Content}");
            }
        }

        void Add(string what, State state, BackupGroupCopyPlan plan, SortedDictionary<string, string> chain, string detail)
        {
            string example = $"source: {Show(state.Source)} | chain: {Show(state.Chain)} | V: {string.Join(' ', state.Named)} | said later: " +
                $"{string.Join(' ', state.Late)} | plan: {string.Join(", ", BackupGroupCopyCheck.Describe(plan))} | then: {Show(chain)} | {detail}";

            found.AddOrUpdate(what, (1, example), (_, known) => (known.Count + 1, example.Length < known.Example.Length ? example : known.Example));
        }
    }

    // The operations of a repository. Those that come after the apply has begun, or after another one that this change set does not have, are said later.
    private static IEnumerable<State> Change(State state, string[] variants)
    {
        foreach (string v in variants)
        {
            int highest = state.Source.Keys.Where(n => VariantOf(n) == v).Select(GenerationOf).DefaultIfEmpty(-1).Max();

            foreach (var next in With(v, Stem(v, highest + 1) + ".png", "new"))
                yield return next;

            foreach (string other in variants.Where(o => o != v))
            {
                if (See(state.Source, other) is not { Kind: Seen.Live, DataName: { } target })
                    continue;

                foreach (var next in With(v, $"{Stem(v, highest + 1)}.{target}.alias", string.Empty))
                    yield return next;
            }

            if (See(state.Source, v).Kind is Seen.Live)
            {
                foreach (var next in With(v, Stem(v, highest) + ".del", string.Empty))
                    yield return next;
            }
        }

        // The tidy is the one of the repository, which follows each operation where nothing is in its way.
        IEnumerable<State> With(string v, string name, string content)
        {
            var changed = BackupGroupModel.Create([.. state.Source.Append(new(name, content)).Select(f => $"{f.Key}={f.Value}")]);
            var source = BackupGroupHistory.Tidied(changed).Files;
            string[] own = [.. state.Own.Concat(variants.Where(o => See(source, o).Kind is Seen.Live).Select(o => $"{o}:{See(source, o).Content}")).Distinct()];

            if (!state.HasBegun && state.Late.Length is 0)
                yield return state with { Source = source, Own = own, Named = [.. state.Named.Append(v).Distinct().Order(StringComparer.Ordinal)] };

            yield return state with { Source = source, Own = own, Late = [.. state.Late.Append(v).Distinct().Order(StringComparer.Ordinal)] };
        }
    }

    // An alias that names nothing, beside what a variant has or in place of it. No change set and no touch ever says so.
    private static IEnumerable<State> Damage(State state, string[] variants)
    {
        foreach (string v in variants)
        {
            if (See(state.Source, v) is not { Kind: Seen.Live, DataName: { } data })
                continue;

            string alias = Stem(v, state.Source.Keys.Where(n => VariantOf(n) == v).Max(GenerationOf)) + ".x.alias";
            yield return state with { Source = new(state.Source, StringComparer.Ordinal) { [alias] = string.Empty } };

            if (VariantOf(data) == v)
            {
                var source = new SortedDictionary<string, string>(state.Source, StringComparer.Ordinal) { [alias] = string.Empty };
                source.Remove(data);
                yield return state with { Source = source };
            }
        }
    }

    private static BackupGroupCopyPlan Decide(SortedDictionary<string, string> source, SortedDictionary<string, string> chain, string[] named, bool keepsChecksums)
    {
        var (from, to) = (List(source, RepoGroupPlace.Files), List(chain, RepoGroupPlace.None));
        var plan = BackupGroupCopyPlan.Create(from, to, named);

        return plan.FilesToCompare.Count is 0 || !keepsChecksums
            ? plan
            : BackupGroupCopyPlan.Create(from, to, named, [.. plan.FilesToCompare.Where(n => source[n] == chain[n])]);

        static BackupGroupListing List(SortedDictionary<string, string> group, RepoGroupPlace place)
        {
            var listing = new BackupGroupListing();
            listing.Load(BackupGroupCopyCheck.File, group.Select(f => new RepoGroupFile(f.Key, f.Value.Length is 0 ? 0 : 1)), place);
            return listing;
        }
    }

    private static void Carry(SortedDictionary<string, string> chain, BackupGroupOperation operation, SortedDictionary<string, string> source)
    {
        if (operation.IsPut)
            chain[operation.Name] = operation.IsFromSource ? source[operation.Name] : string.Empty;
        else
            chain.Remove(operation.Name).ShouldBeTrue();
    }

    private static string Stem(string v, int generation) => generation is 0 ? v : string.Create(CultureInfo.InvariantCulture, $"{v}@{generation}");

    private static string Show(SortedDictionary<string, string> group) => string.Join(' ', group.Select(f => f.Value.Length is 0 ? f.Key : $"{f.Key}={f.Value}"));

    // Own has every content that each variant has had, as "variant:content".
    private sealed record State(
        SortedDictionary<string, string> Source, SortedDictionary<string, string> Chain, string[] Named, string[] Late, bool HasBegun, string[] Own)
    {
        public string Key => $"{Show(Source)}|{Show(Chain)}|{string.Join(' ', Named)}|{string.Join(' ', Late)}|{HasBegun}|{string.Join(' ', Own)}";

        public State Canonical()
        {
            var numbers = new Dictionary<string, string>(StringComparer.Ordinal) { [string.Empty] = string.Empty, ["M"] = "M" };
            var (source, chain) = (Rename(Source), Rename(Chain));

            // A content that is nowhere any more cannot come back.
            string[] own = [.. Own.Select(o => o.Split(':')).Where(o => numbers.ContainsKey(o[1])).Select(o => $"{o[0]}:{numbers[o[1]]}").Order(StringComparer.Ordinal)];
            return this with { Source = source, Chain = chain, Own = own };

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
}
