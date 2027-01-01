namespace FulcrumFS.Backup;

/// <summary>
/// What a <see cref="BackupTrimDecision"/> says once every manifest of the chain was added.
/// </summary>
internal sealed record BackupTrimEnd
{
    /// <summary>
    /// Gets the last run that has expired by the record of <c>chain.info</c>, with the time to record with it, or <see langword="null"/> if none has that
    /// <see cref="BackupTrimDecision.Add"/> had not returned. It means the same as what that method returns.
    /// </summary>
    public BackupRunBound? Expired { get; init; }

    /// <summary>
    /// Gets the first run after the one that the chain is as of, if it is old enough to have expired otherwise, or <see langword="null"/>. Its apply ended
    /// before the commit of <c>chain.info</c>, and it never expires before the next apply has put that right.
    /// </summary>
    public long? UnfinishedRun { get; init; }

    /// <summary>
    /// Gets the record that <c>chain.info</c> has to get (<see cref="BackupChainInfoFile.SealedBefore"/>), in place of one that it has, or
    /// <see langword="null"/> if it stays as it is. It is written after every run that has expired was trimmed.
    /// </summary>
    public BackupRunBound? NewSealedBefore { get; init; }

    /// <summary>
    /// Gets the time that the close of the chain has to get, since it has none yet, or <see langword="null"/> if there is nothing to record. The retention of
    /// the chain counts from it.
    /// </summary>
    public DateTime? NewCloseTime { get; init; }

    /// <summary>
    /// Gets a value indicating whether the chain is to be removed whole: it is closed and has aged out, or its removal has begun already. A closed chain is not removed by
    /// its age while one of its manifests is damaged that was not trimmed.
    /// </summary>
    public bool IsChainExpired { get; init; }

    /// <summary>
    /// Gets the time of a run that keeps a closed chain which would have expired by the time of its close, or <see langword="null"/> if there is none. The
    /// close came after every run, so one of the two times is wrong, or the service received the run later. The chain is kept until this time has the age of
    /// the retention as well. If the clock was far ahead at that run, that can be decades.
    /// </summary>
    /// <remarks>
    /// Only a time well after that of the close is to be reported. Both can be wrong by the largest offset that a policy can have
    /// (<see cref="BackupPolicy.MaxAllowedClockOffset"/>, an hour), in opposite directions, so up to two hours between them are ordinary and keep the chain for
    /// no longer than that.
    /// </remarks>
    public DateTime? TimeThatKeepsChain { get; init; }

    /// <summary>
    /// Gets a value indicating whether the current time is before one that counts, of a run or of <c>chain.info</c>, or before that of the run that the chain
    /// is trimmed through, also where that is ignored. One of the clocks is or was wrong. It is a warning: a time that is too early only makes backups expire
    /// later.
    /// </summary>
    public bool IsTimeBeforeNewestRun { get; init; }
}
