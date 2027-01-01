namespace FulcrumFS;

/// <summary>
/// Describes what a trim of a chain of backups did, and what kept it from doing more (see <see cref="FileRepoBackup.TrimChainAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Look at <see cref="IsComplete"/> first.</b> If it is <see langword="true"/>, everything that has expired is gone, which can be nothing. Otherwise at
/// least one of these says why, and what to do about it. More than one can apply:</para>
/// <list type="bullet">
/// <item><see cref="TimeNotValidated"/>: the system clock could not be validated, so nothing was allowed to expire.</item>
/// <item><see cref="UnreadableRuns"/>: the record of a run cannot be used, and nothing expires from there on.</item>
/// <item><see cref="RunHeldByUnfinishedBackup"/>: a backup did not finish and keeps a run from expiring.</item>
/// <item><see cref="FailedDeletions"/>: something has expired and could not be deleted.</item>
/// <item><see cref="UnreadableLeftovers"/>: an earlier trim was interrupted, and the record of what it was deleting cannot be used.</item>
/// </list>
/// <para>
/// <see cref="IsClockBehindChain"/> and <see cref="TimeThatKeepsChain"/> are warnings. They say that a clock is or was wrong, which keeps backups for
/// longer.</para>
/// </remarks>
public sealed class BackupChainTrimResult
{
    // Up to this, the time of a close and that of a run can be apart without one of them being wrong: both can be off by the largest offset that is allowed.
    private static readonly TimeSpan _ordinaryTimeAfterClose = 2 * BackupPolicy.MaxAllowedClockOffset;

    internal BackupChainTrimResult(BackupTrimResult result)
    {
        Chain = new BackupChainInfo(result.Chain);
        IsChainRemoved = result.IsChainRemoved;
        TrimmedRuns = result.TrimmedManifests;
        DeletedFiles = result.DeletedGroups;
        TrimmedBytes = result.TrimmedBytes;
        FinishedLeftovers = result.FinishedManifests;

        // Whatever had to stay went with the chain.
        if (result.IsChainRemoved)
            return;

        if (result.IsSkipped)
            TimeNotValidated = new BackupTimeNotValidated(result.NotValidated!);

        // Nothing is trimmed from the first record on that cannot be used, so the chain is trimmed through a run before it unless an earlier trim had left the
        // record.
        long trimmedThrough = result.Chain.TrimmedThrough?.Run ?? 0;
        UnreadableRuns = [.. result.DamagedRuns.Where(r => r.Run > trimmedThrough)];
        UnreadableLeftovers = [.. result.DamagedRuns.Where(r => r.Run <= trimmedThrough)];

        RunHeldByUnfinishedBackup = result.RunHeldByApply;
        FailedDeletions = result.FailedDeletions;

        if (result.FirstFailedDeletion is { } failure)
        {
            FirstDeletionFailure = new BackupTargetException(
                failure.Exception.Kind, $"'{failure.Key}' could not be deleted from the chain. {failure.Exception.Message}", failure.Exception);
        }

        if (result.TimeThatKeepsChain is { } time && time - result.Chain.Closing?.Time > _ordinaryTimeAfterClose)
            TimeThatKeepsChain = time;

        IsClockBehindChain = result.IsTimeBeforeNewestRun;
    }

    /// <summary>
    /// Gets the chain as the trim has left it. If the chain was removed (see <see cref="IsChainRemoved"/>), it is described as it was when its removal began.
    /// </summary>
    /// <remarks>
    /// <see cref="BackupChainInfo.TrimmedThroughRun"/> says how far the chain is trimmed, and <see cref="BackupChainInfo.ClosedAt"/> from when the retention of a closed chain
    /// counts. If the chain was closed without a time, the first trim with a validated time records one, which shows here.
    /// </remarks>
    public BackupChainInfo Chain { get; }

    /// <summary>
    /// Gets a value indicating whether nothing kept the trim from removing what has expired.
    /// </summary>
    /// <remarks>
    /// What has not expired yet can have been deleted from the repository longer ago than the retention: see <see cref="FileRepoBackup.TrimChainAsync"/> for
    /// runs without a validated time.
    /// </remarks>
    public bool IsComplete => TimeNotValidated is null && RunHeldByUnfinishedBackup is null && FailedDeletions is 0
        && UnreadableRuns.Count is 0 && UnreadableLeftovers.Count is 0;

    /// <summary>
    /// Gets a value indicating whether the whole chain was removed: it has been closed for its retention, or an earlier trim had begun to remove it. Nothing is left to be
    /// trimmed, and a later call fails with <see cref="BackupTargetErrorKind.NotFound"/>.
    /// </summary>
    public bool IsChainRemoved { get; }

    /// <summary>
    /// Gets the number of runs that have expired and were trimmed. Runs whose records the chain keeps as one count as one. Those of a chain that was removed whole
    /// are not counted.
    /// </summary>
    public long TrimmedRuns { get; }

    /// <summary>
    /// Gets the number of files that were deleted from the chain, each with its variants: the files that the repository had deleted in the runs that have expired, and
    /// those that an interrupted trim had left. The files of a chain that was removed whole are not counted.
    /// </summary>
    public long DeletedFiles { get; }

    /// <summary>
    /// Gets by how many bytes <see cref="BackupChainInfo.Bytes"/> of the chain went down. What an interrupted trim had left is not counted again, and what
    /// could not be deleted is counted already. For a chain that was removed whole, <see cref="BackupChainInfo.Bytes"/> of <see cref="Chain"/> says what it held, and this
    /// does not include it.
    /// </summary>
    public long TrimmedBytes { get; }

    /// <summary>
    /// Gets the number of runs that an earlier trim had begun to trim and was interrupted in, or could not delete everything of, and that this one has
    /// finished. This needs no validated time. The removal of a chain that was interrupted shows in <see cref="IsChainRemoved"/> alone.
    /// </summary>
    public long FinishedLeftovers { get; }

    /// <summary>
    /// Gets why the system clock could not be validated as the chain asks for, or <see langword="null"/> if it was validated or the trim did not need the time.
    /// If it is set, nothing has expired and no time was recorded. All that was done is to finish what an earlier trim had left. Make the call again once the
    /// reason is gone.
    /// </summary>
    public BackupTimeNotValidated? TimeNotValidated { get; }

    /// <summary>
    /// Gets the runs whose records cannot be used, in ascending order, each with the reason. Empty if there are none. Nothing expires from the first of them
    /// on, and a closed chain is not removed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What to do depends on the reason,</b> and most of them pass or can be put right. See <see cref="BackupUnreadableRun.Failure"/>, which also says when
    /// a record is damaged for good.</para>
    /// <para>
    /// <b>For a record that is damaged for good</b> the way out is to move its file out of the chain. What the run recorded is lost with it: the files that the
    /// repository had deleted in the run stay in the chain until the whole chain is removed, and a restore brings them back. If nobody needs the chain any
    /// more, delete all of it instead. <b>Never move a record away for any other reason.</b> That loses the same of a record that is in order.</para>
    /// </remarks>
    public IReadOnlyList<BackupUnreadableRun> UnreadableRuns { get; } = [];

    /// <summary>
    /// Gets the runs that an earlier trim had begun to trim and whose records cannot be used, in ascending order, each with the reason. Empty if there are
    /// none. They do not keep later runs from being trimmed or a closed chain from being removed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What is left of the files that were deleted in such a run is not known, so it stays. Once the record can be read, the next trim deletes it. What to do
    /// depends on the reason, as with <see cref="UnreadableRuns"/>.</para>
    /// <para>
    /// <b>A record that is damaged for good</b> is named here at every trim until its file is moved out of the chain. Files that the earlier trim had not come
    /// to then stay until the whole chain is removed. A restore brings them back, and <see cref="BackupChainInfo.Bytes"/> does not count them, so the restore
    /// finds more than the chain records (<see cref="RestoreSizeCheck.MoreThanRecorded"/>).</para>
    /// <para>
    /// A record that the target cannot reach is not among these. It fails the call (see <see cref="FileRepoBackup.TrimChainAsync"/>).</para>
    /// </remarks>
    public IReadOnlyList<BackupUnreadableRun> UnreadableLeftovers { get; } = [];

    /// <summary>
    /// Gets the first run that is old enough and was not trimmed because a backup did not finish, or <see langword="null"/>. Either that backup came after the
    /// run and its plan cannot be read, which says what it had counted. Or it is the backup of the run itself, which ended before its last step: such a run
    /// never expires.
    /// </summary>
    /// <remarks>
    /// If the repository still backs up to the chain, its next backup puts that right. Otherwise make the call again, since a target can fail for a moment. If
    /// that does not help, close the chain if it is still open (see <see cref="FileRepoBackup.CloseChainAsync"/>): a closed chain is removed whole after its
    /// retention, with what the backup has left.
    /// </remarks>
    public long? RunHeldByUnfinishedBackup { get; }

    /// <summary>
    /// Gets the number of objects, such as files, that have expired and could not be deleted. Each later trim tries again. <see cref="FirstDeletionFailure"/>
    /// says why.
    /// </summary>
    /// <remarks>
    /// The removal of a whole chain is not counted here: it fails the call if it cannot delete something (see <see cref="FileRepoBackup.TrimChainAsync"/>).
    /// </remarks>
    public long FailedDeletions { get; }

    /// <summary>
    /// Gets the failure of the first deletion that failed, or <see langword="null"/> if none did. Its message names the object. On a file-system target the cause is often a
    /// program that has the file open, or a missing right.
    /// </summary>
    public BackupTargetException? FirstDeletionFailure { get; }

    /// <summary>
    /// Gets the time of a run that keeps a closed chain which would otherwise have been removed, if it is later than the close by more than clocks are allowed to be off, or
    /// <see langword="null"/>. No run comes after the close, so a clock was wrong at one of the two.
    /// </summary>
    /// <remarks>
    /// The chain is removed once this time is as old as the retention too. If it lies far in the future, that can take years. Look at the chain then, and delete it by
    /// hand if nobody needs it.
    /// </remarks>
    public DateTimeOffset? TimeThatKeepsChain { get; }

    /// <summary>
    /// Gets a value indicating whether the current time is before a time that the chain has recorded, so that the system clock is behind now or was ahead then. The trim
    /// went on, since a clock that is behind only makes backups expire later.
    /// </summary>
    public bool IsClockBehindChain { get; }
}
