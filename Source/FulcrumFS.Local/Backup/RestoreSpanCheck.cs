namespace FulcrumFS.Backup;

/// <summary>
/// Checks the runs that a restore was asked for against a chain: the preconditions of the plan's section 11 that <c>chain.info</c> and the headers of the
/// manifests decide. What a restore requires of a live repository is not among them.
/// </summary>
/// <remarks>
/// A merged manifest that covers the first or the last run of the span and others outside it is no problem: each of its lines has the number of its own run.
/// Numbers can have gaps, so the first run does not have to be one that the chain has.
/// </remarks>
internal static class RestoreSpanCheck
{
    /// <summary>
    /// Returns why the chain cannot be restored with the runs, or <see cref="RestoreSpanProblem.None"/> if it can.
    /// </summary>
    /// <param name="chain">The content of the chain's <c>chain.info</c>.</param>
    /// <param name="manifests">The headers of all committed manifests of the chain, in any order. The plan of an apply is not one.</param>
    /// <param name="firstRun">The first run of the span, or one above the newest run of the chain for an empty span.</param>
    /// <param name="lastRun">The last run of the span.</param>
    public static RestoreSpanProblem Check(BackupChainInfoFile chain, IEnumerable<ManifestHeader> manifests, long firstRun, long lastRun)
    {
        if (chain.IsBeingDeleted)
            return RestoreSpanProblem.BeingDeleted;

        if (chain is not { AsOf: { } asOf, FirstRestorableRun: { } firstRestorableRun })
            return RestoreSpanProblem.BaseNotCompleted;

        // The newest manifest is one ahead of chain.info after an interruption, and is gone once it was trimmed.
        long newestRun = asOf.Run;
        bool isLastRunCovered = false;

        foreach (var manifest in manifests)
        {
            if (manifest.ChainId != chain.ChainId)
                return RestoreSpanProblem.ManifestOfAnotherChain;

            newestRun = Math.Max(newestRun, manifest.LastRun);
            isLastRunCovered |= lastRun >= manifest.FirstRun && lastRun <= manifest.LastRun;
        }

        if (lastRun > newestRun)
            return RestoreSpanProblem.LastRunAfterNewest;

        if (lastRun != newestRun && !isLastRunCovered)
            return RestoreSpanProblem.LastRunNotInChain;

        // Only what the chain holds as of its newest run can be restored with an empty span.
        if (firstRun > lastRun && (lastRun != newestRun || firstRun != newestRun + 1))
            return RestoreSpanProblem.FirstRunAfterLast;

        if (firstRun < firstRestorableRun)
            return RestoreSpanProblem.BeforeFirstRestorableRun;

        return firstRun <= chain.TrimmedThrough?.Run ? RestoreSpanProblem.Trimmed : RestoreSpanProblem.None;
    }
}

/// <summary>
/// Why a chain cannot be restored with a span of runs, or why <see cref="RestoreSpanFinder"/> has none to suggest.
/// </summary>
internal enum RestoreSpanProblem : byte
{
    /// <summary>
    /// There is no problem.
    /// </summary>
    None,

    /// <summary>
    /// The base of the chain has not completed, so there is nothing that it can be restored to.
    /// </summary>
    BaseNotCompleted,

    /// <summary>
    /// The first run is before the first one that the chain can be restored to. A span that began later would leave out deletions that have to be put to the
    /// database.
    /// </summary>
    BeforeFirstRestorableRun,

    /// <summary>
    /// The first run is at or before the run that the chain has been trimmed through, so files that were deleted in the span are gone.
    /// </summary>
    Trimmed,

    /// <summary>
    /// The first run is after the last, and the two are not those of the empty span at the end of the chain.
    /// </summary>
    FirstRunAfterLast,

    /// <summary>
    /// The last run is after the newest run of the chain.
    /// </summary>
    LastRunAfterNewest,

    /// <summary>
    /// The last run is in a gap between the runs of the chain.
    /// </summary>
    LastRunNotInChain,

    /// <summary>
    /// The chain is being deleted, so some of what it held can be gone.
    /// </summary>
    BeingDeleted,

    /// <summary>
    /// A manifest names another chain, so it was put there by mistake. Its runs and times say nothing about this chain, and one of the chain's own can be
    /// missing for it.
    /// </summary>
    ManifestOfAnotherChain,

    /// <summary>
    /// The restore point less the margin is before every time that can be written, so no run could be known to have finished reading by then. Only
    /// <see cref="RestoreSpanFinder"/> gives it.
    /// </summary>
    RestorePointTooEarly,
}
