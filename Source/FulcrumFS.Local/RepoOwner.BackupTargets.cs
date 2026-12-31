namespace FulcrumFS;

/// <content>
/// The workers of the backup targets (see <see cref="RepoBackupTargets"/>), as the runs and the public repository reach them.
/// </content>
internal sealed partial class RepoOwner
{
    /// <summary>
    /// Gets or sets what knows which files of the journal the runs of this session have acted on and could not delete, which the housekeeping of the instance sets
    /// itself as; <see langword="null"/> if the owner has none.
    /// </summary>
    public IRepoActedOnFiles? ActedOnFiles { get; set; }

    /// <summary>
    /// Gets or sets the test hook that the reading of the journal for the base of a backup calls once runs are held off and before anything is read (see
    /// <see cref="BackupBaseJournal"/>). <see langword="null"/> in all production use.
    /// </summary>
    internal Action? BaseJournalReadingHook { get; set; }

    /// <summary>
    /// Gets the workers of the targets of the backup policy. There are none while no policy is attached.
    /// </summary>
    /// <remarks>
    /// <b>What the owner does to them.</b> The take that comes to hold the lock lets them work, once it has loaded the policy and read how far each target is.
    /// The moment the owner forgets its hold, for whatever reason, every pass is cancelled and the gate is closed to it, without a wait. The session start that
    /// follows waits until nothing is inside the gate, and never for a pass. A dispose does the same, and waits for the gate no longer than the usual access
    /// wait, before it gives the lock up. A change of the policy does it for the targets that it takes away alone.
    /// </remarks>
    public RepoBackupTargets BackupTargets { get; }

    /// <summary>
    /// Makes step 8 of a run, the work on the targets (the plan's 7.1): the one call by which a run hands over to the workers. It returns at once.
    /// </summary>
    /// <param name="run">The entry of the run.</param>
    /// <param name="newest">The newest change set that the repository has sealed: that of this run, or the last one before it if this run had nothing to
    /// report.</param>
    /// <param name="basesStarted">The IDs of the targets whose base this run starts. The run asked for their highest numbers before it entered its steps
    /// (<see cref="RepoBackupTargets.AskHighestRunsAsync"/>), counted them in the number of its change set, and sealed one even if it was empty.</param>
    /// <remarks>
    /// <para>
    /// <b>It is called once the steps 1 to 7 have all been made,</b> and never by a run that stopped before, whose change set is left for the next run's passes. It
    /// is the last thing a run does inside its entry: a change of the policy and a session start wait for that entry, so the targets are still those that the run
    /// went by. The work itself goes on after the entry is left.</para>
    /// <para>
    /// A run that sealed calls it always. One that did not calls it if <see cref="RepoBackupTargets.IsWorkDue"/> says that there is something to do. A repository
    /// that has never sealed a change set has nothing to call it with.</para>
    /// </remarks>
    public void StartTargetWork(RepoRun run, ChangeSetReference newest, IReadOnlyCollection<string> basesStarted)
    {
        // The session has ended. The workers of the next one start after its first run.
        if (run.CancellationToken.IsCancellationRequested)
            return;

        BackupTargets.StartWork(newest, basesStarted);
    }

    /// <summary>
    /// Waits for the backup targets, as the public call does (see <see cref="FileRepo.WaitForTargetsAsync"/>). It takes the lock as every operation does.
    /// </summary>
    /// <exception cref="InvalidOperationException">The policy does not name the target; or the call is made from inside a call of the provider, of a target or of the
    /// reference time source, or from inside a callback of a run.</exception>
    /// <exception cref="IOException">The session ended while the call waited.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait.</exception>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<IReadOnlyList<BackupTargetStatus>> WaitForTargetsAsync(long? throughRun, string? targetId, CancellationToken cancellationToken)
    {
        if (BackupTargets.IsInsideTargetCall || IsInsideTimeSourceCall)
        {
            throw new InvalidOperationException(
                "The backup targets cannot be waited for from inside the backup target provider, a backup target or the reference time source: the work on the " +
                "targets waits for that call, and the call would wait for the work.");
        }

        // A base waits for the run that is inside its steps (see BackupBaseJournal), and the run waits for its callback.
        if (IsInsideRunCallback)
        {
            throw new InvalidOperationException(
                "The backup targets cannot be waited for from inside a callback of a housekeeping run, such as the resolver: the run waits for the callback, and " +
                "the first full backup of a target waits for the run.");
        }

        while (true)
        {
            await EnsureLockAsync(cancellationToken).ConfigureAwait(false);

            // Null if the session ended in between.
            if (await BackupTargets.TryWaitAsync(throughRun, targetId, cancellationToken).ConfigureAwait(false) is { } statuses)
                return statuses;
        }
    }
}
