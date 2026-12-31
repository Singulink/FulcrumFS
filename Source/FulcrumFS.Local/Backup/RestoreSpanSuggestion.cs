using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// What <see cref="RestoreSpanFinder"/> found: a span for a restore, or why the chain cannot serve the restore point.
/// </summary>
internal sealed record RestoreSpanSuggestion
{
    /// <summary>
    /// Gets why there is no span, or <see cref="RestoreSpanProblem.None"/> if there is one. The finder gives no other problems than
    /// <see cref="RestoreSpanProblem.BaseNotCompleted"/>, <see cref="RestoreSpanProblem.BeforeFirstRestorableRun"/> and
    /// <see cref="RestoreSpanProblem.Trimmed"/>.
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
