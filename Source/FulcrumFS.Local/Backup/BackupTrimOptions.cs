namespace FulcrumFS.Backup;

/// <summary>
/// What a trim gets from whoever makes it: a run, a chain-level call or a service (see <see cref="BackupChainTrim"/>).
/// </summary>
internal sealed record BackupTrimOptions
{
    /// <summary>
    /// Gets or initializes the look at the clock. It is called at most once, with the lease held, and is given the content of <c>chain.info</c>, by whose values the
    /// time is to be validated: see <see cref="ReferenceTimeValidation.LookForTrimAsync"/> and
    /// <see cref="RepoOwner.LookAtTimeForTrimAsync"/>.
    /// </summary>
    public required Func<BackupChainInfoFile, CancellationToken, ValueTask<CheckedTime>> LookAtTime { get; init; }

    /// <summary>
    /// Gets or initializes what a service adds to what the chain says.
    /// </summary>
    public BackupTrimLimits Limits { get; init; } = BackupTrimLimits.None;

    /// <summary>
    /// Gets or initializes what gives the latest time at which a service received one of the runs that a manifest covers, in UTC, or <see langword="null"/> if it has
    /// none (see <see cref="BackupTrimDecision.Add"/>). <see langword="null"/> for a trim that is not made by a service.
    /// </summary>
    public Func<ManifestHeader, DateTime?>? GetTimeReceived { get; init; }

    /// <summary>
    /// Gets or initializes what is asked before each step that is committed to <c>chain.info</c>, and says whether the trim is to go on.
    /// <see langword="null"/> if it always is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A run says no once the values of the chain are not those of the policy any more, or the instance has lost the repository. The trim then ends and is no
    /// failure: what was trimmed before that is.</para>
    /// <para>
    /// A service writes its own record of the run that the chain is trimmed through here, <b>before</b> the chain says so. The groups of a run are deleted only after
    /// both, and whatever ends the trim in between, the next one decides about the run again (see <see cref="BackupTrimLimits.TrimmedThroughRun"/>).</para>
    /// <para>
    /// The removal of a chain that has begun goes on without a question, and so does the deletion of what an interrupted trim has left.</para>
    /// </remarks>
    public Func<BackupTrimStep, CancellationToken, ValueTask<bool>>? CanGoOn { get; init; }
}

/// <summary>
/// A step of a trim that is about to be committed (see <see cref="BackupTrimOptions.CanGoOn"/>).
/// </summary>
/// <param name="Kind">What the step does.</param>
/// <param name="Expired">For <see cref="BackupTrimStepKind.TrimRun"/> the run that the chain is to be trimmed through, with the time that is recorded with it, and
/// otherwise <see langword="null"/>.</param>
internal readonly record struct BackupTrimStep(BackupTrimStepKind Kind, BackupRunBound? Expired);

/// <summary>
/// The steps of a trim that are committed.
/// </summary>
internal enum BackupTrimStepKind
{
    /// <summary>
    /// The chain is trimmed through a run, and the groups of the files that were deleted in it are deleted after that.
    /// </summary>
    TrimRun,

    /// <summary>
    /// The chain gets the record "sealed before", the time of its close, or both. Nothing is deleted.
    /// </summary>
    RecordTimes,

    /// <summary>
    /// The chain is marked as being deleted, and is removed whole after that.
    /// </summary>
    RemoveChain,
}
