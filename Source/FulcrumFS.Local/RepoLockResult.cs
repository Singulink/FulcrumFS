namespace FulcrumFS;

/// <summary>
/// What an operation's request for the repository lock came to.
/// </summary>
internal enum RepoLockStatus
{
    /// <summary>
    /// The instance holds the lock and has a session. The operation goes on.
    /// </summary>
    Held,

    /// <summary>
    /// The take was not complete within the caller's bound. <see cref="RepoLockResult.IsTakeInProgress"/> says whether a take that has the lock file
    /// was under way at that moment: it goes on by itself, to a session. <see cref="RepoLockResult.Error"/> holds the failure of the last take that
    /// failed, if one did.
    /// </summary>
    TimedOut,

    /// <summary>
    /// The take failed in a way that trying again does not mend: the directory is not a repository that this library can own.
    /// <see cref="RepoLockResult.Error"/> holds the failure.
    /// </summary>
    Failed,

    /// <summary>
    /// The instance has been disposed.
    /// </summary>
    Disposed,
}

/// <summary>
/// The outcome of an operation's request for the repository lock (see <see cref="RepoOwner.TryEnsureLockAsync(CancellationToken)"/>).
/// </summary>
/// <remarks>
/// What an operation does with an outcome other than <see cref="RepoLockStatus.Held"/> is the operation's to decide: a commit after its database commit
/// goes pending, a rollback or a dispose of a staged transaction goes on to the journal without the lock, a called run ends as unavailable, and every
/// other operation throws (<see cref="RepoOwner.EnsureLockAsync"/> does that for it).
/// </remarks>
internal readonly struct RepoLockResult
{
    internal RepoLockResult(RepoLockStatus status, Exception? error = null, bool isTakeInProgress = false)
    {
        Status = status;
        Error = error;
        IsTakeInProgress = isTakeInProgress;
    }

    /// <summary>
    /// Gets what the request came to.
    /// </summary>
    public RepoLockStatus Status { get; }

    /// <summary>
    /// Gets a value indicating whether the instance holds the lock and has a session.
    /// </summary>
    public bool IsHeld => Status is RepoLockStatus.Held;

    /// <summary>
    /// Gets the failure of the last take, for <see cref="RepoLockStatus.Failed"/> and, where a take failed, for <see cref="RepoLockStatus.TimedOut"/>;
    /// <see langword="null"/> otherwise.
    /// </summary>
    public Exception? Error { get; }

    /// <summary>
    /// Gets a value indicating whether a take that has the lock file was under way when the caller's bound ran out. It goes on without its caller,
    /// and what a session start in it finds is kept for the next operation that finishes its work. A take that was still trying to open the lock file
    /// does not count: it ends by itself if it fails, and the next operation makes another.
    /// </summary>
    public bool IsTakeInProgress { get; }
}
