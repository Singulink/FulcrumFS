namespace FulcrumFS.Backup;

/// <summary>
/// What a trim that came to its end has done, and what kept it from doing more (see <see cref="BackupChainTrim"/>).
/// </summary>
internal sealed record BackupTrimResult
{
    /// <summary>
    /// Gets the content of <c>chain.info</c> as the trim has left it. If <see cref="IsChainRemoved"/> is set, it is the last that there was.
    /// </summary>
    public required BackupChainInfoFile Chain { get; init; }

    /// <summary>
    /// Gets a value indicating whether the chain was removed whole, since it was closed and has aged out, or its removal had begun before.
    /// </summary>
    public bool IsChainRemoved { get; init; }

    /// <summary>
    /// Gets a value indicating whether the current time was not validated as the chain asks for. Nothing has expired then, and no more was done than to finish what an
    /// interrupted trim had left. The trim counts as skipped and is still due.
    /// </summary>
    public bool IsSkipped { get; init; }

    /// <summary>
    /// Gets why the current time was not validated, if <see cref="IsSkipped"/> is set and the look at the clock has said so.
    /// </summary>
    public TimeNotValidated? NotValidated { get; init; }

    /// <summary>
    /// Gets a value indicating whether the caller has ended the trim (see <see cref="BackupTrimOptions.CanGoOn"/>).
    /// </summary>
    public bool IsEndedByCaller { get; init; }

    /// <summary>
    /// Gets how many manifests have expired and were trimmed, those not counted that an earlier trim had left.
    /// </summary>
    public int TrimmedManifests { get; init; }

    /// <summary>
    /// Gets by how many bytes the total of the chain has gone down.
    /// </summary>
    public long TrimmedBytes { get; init; }

    /// <summary>
    /// Gets how many manifests an earlier trim had left whose groups and which themselves are gone now.
    /// </summary>
    public long FinishedManifests { get; init; }

    /// <summary>
    /// Gets how many groups were there and were deleted whole, those that an earlier trim had left included. The removal of a chain counts none.
    /// </summary>
    public long DeletedGroups { get; init; }

    /// <summary>
    /// Gets the runs of the manifests that cannot be used, in ascending order, each with the reason. Nothing expires from the first of them on that is after
    /// the run that the chain is trimmed through, until it is repaired or taken out. One up to that run was left by an interrupted trim: what it names cannot
    /// be deleted, and the trim goes on.
    /// </summary>
    public IReadOnlyList<BackupUnreadableRun> DamagedRuns { get; init; } = [];

    /// <summary>
    /// Gets the first run that has expired and was not trimmed, since the plan of an apply that was interrupted cannot be read, or <see langword="null"/>.
    /// Nothing tells then what that apply has noted of the chain. It is trimmed once the plan can be read, or the next apply has replaced or completed it. If
    /// there is no such run, it is the one whose own apply was interrupted after its manifest, once it is old enough (see
    /// <see cref="BackupTrimEnd.UnfinishedRun"/>).
    /// </summary>
    public long? RunHeldByApply { get; init; }

    /// <summary>
    /// Gets how many keys could not be deleted. The manifests that name them stay, and the next trim tries again.
    /// </summary>
    public int FailedDeletions { get; init; }

    /// <summary>
    /// Gets the first key that could not be deleted, with the reason, or <see langword="null"/> if there is none.
    /// </summary>
    public BackupDeleteFailure? FirstFailedDeletion { get; init; }

    /// <summary>
    /// Gets the time of a run that keeps a closed chain (see <see cref="BackupTrimEnd.TimeThatKeepsChain"/>, which also says when that is to be reported).
    /// </summary>
    public DateTime? TimeThatKeepsChain { get; init; }

    /// <summary>
    /// Gets a value indicating whether the current time is before one that the chain has, which is to be reported as a warning (see
    /// <see cref="BackupTrimEnd.IsTimeBeforeNewestRun"/>).
    /// </summary>
    public bool IsTimeBeforeNewestRun { get; init; }
}
