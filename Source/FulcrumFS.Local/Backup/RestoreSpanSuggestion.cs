using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// What <see cref="RestoreSpanFinder"/> found: a span for a restore, or why the chain cannot serve the restore point.
/// </summary>
internal sealed record RestoreSpanSuggestion
{
    /// <summary>
    /// Gets why there is no span, or <see cref="RestoreSpanProblem.None"/> if there is one. The finder gives no other problems than
    /// <see cref="RestoreSpanProblem.BeingDeleted"/>, <see cref="RestoreSpanProblem.BaseNotCompleted"/>,
    /// <see cref="RestoreSpanProblem.RestorePointTooEarly"/>, <see cref="RestoreSpanProblem.BeforeFirstRestorableRun"/>,
    /// <see cref="RestoreSpanProblem.Trimmed"/> and <see cref="RestoreSpanProblem.ManifestOfAnotherChain"/>.
    /// </summary>
    public RestoreSpanProblem Problem { get; init; }

    /// <summary>
    /// Gets the span, which ends at the newest run of the chain and is empty if every run finished reading early enough. <see langword="null"/> if there is a
    /// problem.
    /// </summary>
    public RestoreSpan? Span { get; init; }

    /// <summary>
    /// Gets the runs whose own times did not count and that made the span begin earlier, or end in a refusal, in their order: those after the last run that is
    /// known to have finished reading early enough, up to the first that is known not to have.
    /// </summary>
    public EquatableArray<RestoreSteppedOverRuns> SteppedOver { get; init; } = [];

    /// <summary>
    /// Gets the holes in the manifests of the chain, in the order of their runs, wherever they are. They do not change the span: what the missing manifests
    /// recorded is gone whichever span is taken, so files that were deleted in those runs can come back, and none that the chain holds is left out for it.
    /// Only given with a span or with <see cref="RestoreSpanProblem.BeforeFirstRestorableRun"/>.
    /// </summary>
    public EquatableArray<RestoreHole> Holes { get; init; } = [];
}

/// <summary>
/// Runs whose manifest is missing from a chain, which shows because the next manifest or <c>chain.info</c> names the last of them, or cannot be used.
/// </summary>
/// <param name="AfterRun">The newest run before the hole that a manifest covers or that the chain was trimmed through, or the last run of the hole before this
/// one. Zero if there is none.</param>
/// <param name="ThroughRun">The last run of the hole, whose manifest is certainly missing or cannot be used. Which of the runs between the two the chain
/// had cannot be said, as run numbers can have gaps.</param>
internal readonly record struct RestoreHole(long AfterRun, long ThroughRun)
{
    /// <summary>
    /// Gets a value indicating whether the chain has a manifest or a pending plan of <see cref="ThroughRun"/> that is damaged, and not none.
    /// </summary>
    public bool IsDamaged { get; init; }
}

/// <summary>
/// The runs of a manifest whose times did not count when a span was looked for.
/// </summary>
/// <param name="FirstRun">The first run that the manifest covers, which is before the last only in a merged one.</param>
/// <param name="LastRun">The last run that the manifest covers, whose times it has.</param>
/// <param name="Reason">Why the times did not count.</param>
internal readonly record struct RestoreSteppedOverRuns(long FirstRun, long LastRun, RestoreStepOverReason Reason);

/// <summary>
/// Why the times of a run did not count when a span was looked for.
/// </summary>
internal enum RestoreStepOverReason : byte
{
    /// <summary>
    /// The clock was not validated when the run sealed.
    /// </summary>
    NotValidated,

    /// <summary>
    /// The run says that it finished reading before a validated time of an earlier run, so one of the two is wrong.
    /// </summary>
    OutOfOrder,

    /// <summary>
    /// The chain says that it has the run and holds no manifest of it.
    /// </summary>
    NoManifest,
}
