using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// What a sequence of applies has written, read back as a restore reads it (the plan's section 11): the manifests, the markers and the groups of the chain,
// through the evaluator. What it says of each file has to be what the history of the file says, which the test knows without the chain.
[PrefixTestClass]
public sealed class BackupChainRestoreTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(3, false)]
    [DataRow(4, false)]
    [DataRow(5, true)]
    [DataRow(6, true)]
    public async Task Chain_ReadBackWithTheEvaluator_SaysOfEachFileWhatItsHistorySays(int seed, bool isFileSystem)
    {
        const int Runs = 9;

        await using var h = await CreateAsync(isFileSystem);
        var random = new Random(seed);
        var files = new List<History>();

        for (ushort i = 1; i <= 6; i++)
            files.Add(new History(h.AddToBase(i, $"$main.txt={new string('b', i)}")));

        await h.MakeBaseAsync(isFileSystem ? null : new FakeBackupTarget(seed));
        h.MaxBatchGroups = 4;

        // The groups that the chain has to hold after everything.
        var model = files.ToDictionary(f => f.File, f => h.Base[f.File]);
        ushort next = 100;

        for (long run = 2; run <= Runs; run++)
            h.Seal(MakeRun(run));

        // Each run is applied by itself or with the one after it, with an interruption here and there.
        await h.OpenOwnerAsync();

        for (long run = 2; run <= Runs; run++)
        {
            if (run < Runs && random.Next(3) is 0)
                continue;

            if (!isFileSystem && random.Next(2) is 0)
            {
                int calls = random.Next(5, 40);
                h.Fake.Calling = _ =>
                {
                    if (--calls is 0)
                        h.Fake.CrashWriter(h.Address);

                    return Task.CompletedTask;
                };

                await h.PassAsync(run);
                h.Fake.Calling = null;
            }

            await h.ShouldSucceedAsync(run);
        }

        var chain = await h.ReadChainAsync();
        var groups = GroupsOf(chain);
        groups.Keys.ShouldBe(model.Keys, ignoreOrder: true);

        foreach (var (file, group) in model)
            groups[file].Files.ShouldBe(group.Files);

        (await h.ReadInfoAsync()).Bytes.ShouldBe(groups.Values.Sum(Size));

        // Every span that a restore can have.
        for (long last = 2; last <= Runs; last++)
        {
            for (long first = 2; first <= last + 1; first++)
            {
                var span = new RestoreSpan(first, last);
                var results = await EvaluateAsync(h, chain, span);

                results.Select(r => r.FileGuid).ShouldBe(groups.Keys.OrderBy(BackupChainLayout.GetGroupKey, StringComparer.Ordinal));

                foreach (var result in results)
                {
                    result.IsInChain.ShouldBeTrue();
                    var history = files.Single(f => f.File == result.FileGuid);
                    result.Outcome.ShouldBe(history.GetOutcome(span), $"seed {seed}, span {first} to {last}, {history}");
                }
            }
        }

        // One run, from the state that the run before it left.
        List<ChangeSetLine> MakeRun(long run)
        {
            var lines = new List<ChangeSetLine>();

            foreach (var history in files.Where(f => f.DeletedIn is null).ToList())
            {
                var file = history.File;

                switch (random.Next(6))
                {
                    case 0:
                        lines.Add(ChangeSetLine.Deleted(file));
                        history.DeletedIn = run;
                        history.End(run);
                        break;
                    case 1 when history.IsUnresolved:
                        lines.Add(random.Next(2) is 0 ? ChangeSetLine.Resolved(file) : ChangeSetLine.Added(file));
                        history.End(run);
                        break;
                    case 2 when !history.IsUnresolved:
                        // A database commit that somebody lost sight of only later cannot be: a file is reported as unresolved in the run that brings it, or
                        // again while it stays so.
                        break;
                    case 3 when history.IsUnresolved:
                        lines.Add(ChangeSetLine.Indeterminate(file));
                        break;
                    case 4:
                        // The group is as it was in all runs, so the variant is on disk from the first apply on.
                        lines.Add(ChangeSetLine.VariantChanged(file, "thumb"));
                        break;
                }
            }

            for (int i = random.Next(3); i >= 0; i--)
            {
                var history = new History(BackupTestSupport.MakeFile(next, next)) { AddedIn = run };
                next += 7;
                string[] group = ["$main.txt=" + new string('n', next % 50), "thumb.png=1", RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".png")];
                model.Add(history.File, BackupGroupModel.Create(group));
                files.Add(history);

                int kind = random.Next(4);
                h.SetGroup(history.File, kind is 3 ? RepoGroupPlace.Retained : RepoGroupPlace.Files, group);

                if (kind is 3)
                    history.DeletedIn = run;
                else if (kind is 2)
                    history.UnresolvedFrom = run;

                lines.Add(kind switch
                {
                    3 => ChangeSetLine.Deleted(history.File),
                    2 => ChangeSetLine.Indeterminate(history.File),
                    1 => ChangeSetLine.Resolved(history.File),
                    _ => ChangeSetLine.Added(history.File),
                });

                if (kind is 1)
                    history.ResolvedIn = run;
            }

            return lines;
        }
    }

    internal static Task<List<RestoreFileResult>> EvaluateAsync(BackupApplyTestHarness h, SortedDictionary<string, string> chain, RestoreSpan span)
    {
        return EvaluateAsync(h.Address.ChainId, h.Repo.Root.CombineDirectory("restore", PathOptions.None), chain, span);
    }

    internal static async Task<List<RestoreFileResult>> EvaluateAsync(
        Guid chainId, IAbsoluteDirectoryPath directory, SortedDictionary<string, string> chain, RestoreSpan span)
    {
        directory.Create();

        using var evaluator = new RestoreEvaluator(
            chainId, span, ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]).TrimmedThrough?.Run, MarkersOf(chain), directory,
            new RestoreEvaluatorOptions { MaxOpenManifests = 3 }, CancellationToken.None);

        foreach (var (key, text) in chain.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)))
            evaluator.AddManifest(key, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));

        var walk = GroupsOf(chain).Keys.OrderBy(BackupChainLayout.GetGroupKey, StringComparer.Ordinal);
        return await evaluator.EvaluateAsync(walk.ToAsyncEnumerable()).ToListAsync();
    }

    // What happened to a file, and what a restore makes of it by the table of section 11.
    private sealed class History(Guid file)
    {
        public Guid File => file;

        // Null for a file of the base.
        public long? AddedIn { get; init; }

        public long? DeletedIn { get; set; }

        public long? UnresolvedFrom { get; set; }

        public long? ResolvedIn { get; set; }

        public bool IsUnresolved => UnresolvedFrom is not null && ResolvedIn is null;

        public void End(long run)
        {
            if (IsUnresolved)
                ResolvedIn = run;
        }

        public RestoreOutcome GetOutcome(RestoreSpan span)
        {
            if (DeletedIn < span.FirstRun || AddedIn > span.LastRun)
                return RestoreOutcome.LeftOut;

            if (IsIn(AddedIn) || IsIn(DeletedIn) || IsIn(ResolvedIn))
                return RestoreOutcome.Indeterminate;

            return IsUnresolved || ResolvedIn > span.LastRun ? RestoreOutcome.Indeterminate : RestoreOutcome.Live;

            bool IsIn(long? run) => run is { } number && span.Contains(number);
        }

        public override string ToString()
        {
            return $"{file}: added in {AddedIn}, unresolved from {UnresolvedFrom}, resolved in {ResolvedIn}, deleted in {DeletedIn}";
        }
    }
}
