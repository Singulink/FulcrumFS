using FulcrumFS.Backup;

namespace FulcrumFS;

// The checks of a copy that is carried out against a chain in memory and stopped wherever it can stop.
internal static class BackupGroupCopyCheck
{
    public static readonly Guid File = BackupTestSupport.MakeFile(0x0102);

    // As the apply decides on a target that keeps checksums: the files on which the plan turns are compared.
    public static BackupGroupCopyPlan Decide(BackupGroupModel source, BackupGroupModel chain, params string[] changed)
    {
        var plan = DecideWithoutChecksums(source, chain, changed);

        return plan.FilesToCompare.Count is 0
            ? plan
            : BackupGroupCopyPlan.Create(
                source.List(File, RepoGroupPlace.Files), chain.List(File), changed, [.. plan.FilesToCompare.Where(n => source.Files[n] == chain.Files[n])]);
    }

    public static BackupGroupCopyPlan DecideWithoutChecksums(BackupGroupModel source, BackupGroupModel chain, params string[] changed)
    {
        return BackupGroupCopyPlan.Create(source.List(File, RepoGroupPlace.Files), chain.List(File), changed);
    }

    // The operations as text: M, D and A for a marker that goes first, a data file, and an alias or another marker, and + or - for a put or a deletion. a- is
    // the deletion of an alias before the data files.
    public static string[] Describe(BackupGroupCopyPlan plan) => [.. plan.Operations.Select(o => $"{Prefix(o.Stage)} {o.Name}")];

    // Decides a copy, carries it out and returns what the chain holds then. On the way it stops the copy at every point at which it can stop, which is after
    // each stage with any part of the operations of the next one, checks what the chain holds there, and checks that the copy goes on from there to the same
    // end.
    public static BackupGroupModel Run(BackupGroupModel source, BackupGroupModel chain, IReadOnlyCollection<string> changed, Random? random = null)
    {
        var plan = Decide(source, chain, [.. changed]);
        var stages = plan.Operations.GroupBy(o => o.Stage).ToList();
        var end = CarryOut(plan, source, chain);
        string because = $"source: {Show(source)}; chain: {Show(chain)}; changed: {string.Join(' ', changed)}; plan: {string.Join(", ", Describe(plan))}";

        plan.Operations.Select(o => o.Stage).ShouldBeInOrder();
        plan.Damage.ShouldBe(ExpectedDamage(source, chain), because);
        (plan.BytesAdded - plan.BytesRemoved).ShouldBe(Size(end) - Size(chain), because);
        plan.ChainBytes.ShouldBe(Size(end), because);
        plan.Outcome.ShouldBe(plan.Operations.Count is 0 ? BackupGroupCopyOutcome.UpToDate : BackupGroupCopyOutcome.Copy, because);

        var damaged = plan.Damage.Where(d => d.VariantId is not null).Select(d => d.VariantId).ToHashSet();
        var absent = source.Variants().Union(chain.Variants()).Where(v => !damaged.Contains(v) && !source.Slot(v).Exists).ToList();
        var stillShown = absent.Where(v => IsShown(chain, v)).ToHashSet();
        var state = chain.Clone();

        foreach (var stage in stages)
        {
            foreach (var part in Parts([.. stage], random))
            {
                var stopped = state.Clone();

                foreach (var operation in part)
                    stopped.Apply(operation, source);

                string at = $"{because}; stopped in {stage.Key} after {string.Join(", ", part.Select(o => o.Name))}; chain then: {Show(stopped)}";

                CheckStop(stopped, source, chain, absent, stillShown, at);
                CarryOut(Decide(source, stopped, [.. changed]), source, stopped).Files.ShouldBe(end.Files, at);
            }

            foreach (var operation in stage)
                state.Apply(operation, source);

            // What the source does not have and the chain has lost does not come back at a later stop.
            stillShown.RemoveWhere(v => !IsShown(state, v));
        }

        stillShown.ShouldBeEmpty(because);
        CheckAliases(end, because);

        // A damaged variant reads as it did at the start or not at all, and any other as in the source, by the main files that the chain has.
        var wanted = BackupGroupView.WithMainFilesOf(source.Files, chain.Files);

        foreach (string variantId in source.Variants().Union(end.Variants()))
        {
            var got = BackupGroupView.See(end.Files, variantId);

            if (!damaged.Contains(variantId))
                got.ShouldBe(BackupGroupView.See(wanted, variantId), $"{variantId}; {because}");
            else if (got.Kind is Seen.Live)
                got.ShouldBe(BackupGroupView.See(chain.Files, variantId), $"{variantId}; {because}");
        }

        foreach (string name in source.Names.Where(BackupGroupView.IsMain))
            end.Files[name].ShouldBe(wanted[name], because);

        Decide(source, end).Outcome.ShouldBe(BackupGroupCopyOutcome.UpToDate, $"{because}; chain at the end: {Show(end)}");
        return end;
    }

    public static BackupGroupModel CarryOut(BackupGroupCopyPlan plan, BackupGroupModel source, BackupGroupModel chain)
    {
        var state = chain.Clone();

        foreach (var operation in plan.Operations)
            state.Apply(operation, source);

        return state;
    }

    public static string Show(BackupGroupModel model) => string.Join(' ', model.Files.Select(f => f.Value.Length is 0 ? f.Key : $"{f.Key}={f.Value}"));

    private static void CheckStop(
        BackupGroupModel stopped, BackupGroupModel source, BackupGroupModel start, List<string> absent, HashSet<string> stillShown, string at)
    {
        CheckAliases(stopped, at);

        // Nothing replaces or removes a main file, or a name that the repository does not know.
        foreach (var (name, content) in start.Files.Where(f => BackupGroupView.VariantOf(f.Key) is null))
            stopped.Files.ShouldContainKeyAndValue(name, content, at);

        var wanted = BackupGroupView.WithMainFilesOf(source.Files, start.Files);

        foreach (string variantId in stopped.Variants())
            BackupGroupView.FindProblemAtStop(wanted, start.Files, stopped.Files, variantId).ShouldBeNull($"{variantId}; {at}");

        foreach (string variantId in absent.Where(v => IsShown(stopped, v)))
        {
            // It can be there only as it was at the start, for as long as it has not gone.
            stillShown.ShouldContain(variantId, at);
            stopped.Slot(variantId).ShouldBe(start.Slot(variantId), $"{variantId}; {at}");
        }
    }

    // What a reader finds of a variant, damaged or not.
    private static bool IsShown(BackupGroupModel model, string variantId)
    {
        return model.Slot(variantId).Kind is not (RepoVariantSlotKind.Missing or RepoVariantSlotKind.Retired);
    }

    private static void CheckAliases(BackupGroupModel model, string at)
    {
        foreach (var alias in model.Files.Keys.Select(RepoGroupEntry.Parse).Where(e => e.Kind is RepoGroupEntryKind.Alias))
            model.Files.ShouldContainKey(alias.AliasTarget!, at);
    }

    // Every part of the operations of a stage if there are few of them, and otherwise each number of the first ones, in the order given and in a mixed one.
    private static IEnumerable<BackupGroupOperation[]> Parts(BackupGroupOperation[] operations, Random? random)
    {
        if (operations.Length <= 5)
        {
            for (int mask = 0; mask < 1 << operations.Length; mask++)
                yield return [.. operations.Where((_, i) => (mask & (1 << i)) is not 0)];

            yield break;
        }

        for (int count = 0; count <= operations.Length; count++)
            yield return operations[..count];

        (random ?? new Random(1)).Shuffle(operations);

        for (int count = 1; count < operations.Length; count++)
            yield return operations[..count];
    }

    private static List<RepoGroupDamage> ExpectedDamage(BackupGroupModel source, BackupGroupModel chain)
    {
        var fileId = new FileId(File);
        var entries = source.List(File).Entries;
        var damage = new List<RepoGroupDamage>();

        if (RepoGroupDamage.FromSlot(fileId, null, entries.GetMainSlot()) is { } main)
            damage.Add(main);

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry is { Kind: RepoGroupEntryKind.MalformedAlias, VariantId: null })
                damage.Add(new(RepoGroupDamageKind.MalformedAlias, fileId, null, entry.Name));
            else if (entries.IsFirstOfItsVariant(i) && RepoGroupDamage.FromSlot(fileId, entry.VariantId, entries.GetSlot(entry.VariantId!)) is { } found)
                damage.Add(found);
        }

        foreach (var (name, content) in chain.Files.Where(f => BackupGroupView.IsMain(f.Key)))
        {
            long? length = source.Files.TryGetValue(name, out string? found) ? found.Length : null;

            if (length != content.Length)
                damage.Add(RepoGroupDamage.ForBackupMismatch(fileId, name, length, content.Length));
        }

        return damage;
    }

    // A name that nobody knows is not among the bytes of a chain.
    private static long Size(BackupGroupModel model) => model.Files.Where(f => BackupChainBytes.Counts(f.Key)).Sum(f => f.Value.Length);

    private static string Prefix(BackupGroupCopyStage stage) => stage switch
    {
        BackupGroupCopyStage.PutLeadingMarkers => "M+",
        BackupGroupCopyStage.DeleteLeadingAliases => "a-",
        BackupGroupCopyStage.PutDataFiles => "D+",
        BackupGroupCopyStage.PutAliasesAndMarkers => "A+",
        BackupGroupCopyStage.DeleteAliases => "A-",
        BackupGroupCopyStage.DeleteDataFiles => "D-",
        _ => "M-",
    };
}
