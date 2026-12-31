namespace FulcrumFS.Backup;

/// <summary>
/// Finds the holes in the manifests of a chain (the plan's section 11): each manifest names the change set of the one before it, and <c>chain.info</c> that of
/// the newest run whose apply has finished, so one that is not there shows. One that is there and cannot be used is a hole as well.
/// </summary>
/// <remarks>
/// A change set that is named is accounted for if a manifest has it as its newest, under the same ID; if the chain was trimmed through its run, since then its
/// manifest is gone for good reason; or if it is one of the older runs of a merged manifest, which has only the ID of its newest. Members that an interrupted
/// merge left beside the merged manifest are therefore no hole, whichever of them are gone or damaged. A damaged manifest of a run that the chain was trimmed
/// through is one: it is there only after a trim that was interrupted, and then it alone said which of the groups that are left are deleted.
/// </remarks>
internal static class RestoreHoleFinder
{
    /// <summary>
    /// Returns the holes, in the order of their runs.
    /// </summary>
    /// <param name="chain">The content of the chain's <c>chain.info</c>.</param>
    /// <param name="manifests">The headers of all committed manifests of the chain that can be used, in any order. The plan of an apply is not one.</param>
    /// <param name="damagedRuns">The runs that the chain has a manifest or a pending plan of that cannot be used, by its name.</param>
    public static List<RestoreHole> Find(
        BackupChainInfoFile chain, IReadOnlyCollection<ManifestHeader> manifests, IReadOnlyCollection<long> damagedRuns)
    {
        var newest = manifests.ToLookup(m => m.LastRun, m => m.Newest);
        var merged = manifests.Where(m => m.FirstRun < m.LastRun).ToList();
        long trimmedThrough = chain.TrimmedThrough?.Run ?? 0;

        long[] runs =
        [
            .. manifests.Select(m => m.Previous).Append(chain.AsOf).OfType<ChangeSetReference>().Where(r => !IsAccountedFor(r)).Select(r => r.Run)
                .Concat(damagedRuns.Where(r => !IsMerged(r))).Distinct().Order(),
        ];

        return [.. runs.Select(run => new RestoreHole(GetRunBefore(run), run) { IsDamaged = damagedRuns.Contains(run) })];

        bool IsAccountedFor(ChangeSetReference reference)
        {
            return reference.Run <= trimmedThrough || newest[reference.Run].Contains(reference) || IsMerged(reference.Run);
        }

        bool IsMerged(long run) => merged.Exists(m => run >= m.FirstRun && run < m.LastRun);

        long GetRunBefore(long run) => manifests.Select(m => m.LastRun).Concat(runs).Append(trimmedThrough).Where(r => r < run).DefaultIfEmpty().Max();
    }
}
