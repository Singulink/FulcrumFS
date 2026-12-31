namespace FulcrumFS;

/// <summary>
/// The settings of a <see cref="RepoOwner"/>, which the repository takes from its public options (see <see cref="FileRepoOptions.ToRepoOwnerOptions"/>).
/// </summary>
internal sealed class RepoOwnerOptions
{
    /// <summary>
    /// Gets the removal rule of the instance: what removes a deleted whole file while no backup policy is attached (the plan's 7.4; see
    /// <see cref="DeletedFileRemoval"/>). It is required and has no default, as the public option has none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a setting of the instance and not of one of the things over the owner, because two of them go by it and must go by the same value:
    /// every housekeeping run takes its cut-off from it (see <see cref="RepoHousekeeping"/>), and under <see cref="DeletedFileRemoval.AtCommit"/> a
    /// commit removes its own deletions (see <see cref="RepoTransaction"/>). The owner holds it for both (<see cref="RepoOwner.RemovalRule"/>).
    /// </para>
    /// <para>
    /// The public option is <see cref="FileRepoOptions.DeletedFileRemoval"/>, which <see cref="FileRepoOptions.ToRepoOwnerOptions"/> passes here.</para>
    /// </remarks>
    public required DeletedFileRemoval RemovalRule { get; init; }

    /// <summary>
    /// Gets the housekeeping schedule of the instance: whether it makes its own runs, and the shortest time between two (the plan's 7.7; see
    /// <see cref="HousekeepingSchedule"/>). It is required here; the public option has a default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a setting of the instance beside the removal rule, for the same reason: the owner holds it (<see cref="RepoOwner.Schedule"/>) for the
    /// housekeeping over it, which makes the runs, and for what watches the lines that no run has consumed under
    /// <see cref="HousekeepingSchedule.Manual"/>.</para>
    /// <para>
    /// The public option is <see cref="FileRepoOptions.Housekeeping"/>, whose default is <c>Every(15 minutes)</c>
    /// (<see cref="HousekeepingSchedule.DefaultInterval"/>), and which <see cref="FileRepoOptions.ToRepoOwnerOptions"/> passes here.</para>
    /// </remarks>
    public required HousekeepingSchedule Schedule { get; init; }

    /// <summary>
    /// Gets the usual access wait: the longest time an operation waits for the take of the repository lock, a session start that the take causes
    /// included. An open waits as long (see <see cref="RepoOwner.OpenAsync"/>). The repository passes
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>, which is between 1 second and 1 minute.
    /// </summary>
    public TimeSpan AccessWait { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The part of <see cref="AccessWait"/> that a session start may spend waiting when <see cref="SessionStartWait"/> is not set: one eighth.
    /// </summary>
    public const int SessionStartWaitFraction = 8;

    /// <summary>
    /// Gets the longest time a whole session start goes on waiting for the locks of the files whose groups it removes, as a total and not for
    /// each file. <see langword="null"/>, the default, is one eighth of <see cref="AccessWait"/>: one second with the default access wait. Zero
    /// takes a file's lock only if it is free.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The access wait bounds the whole take for the operation that asked for it, a session start included. If the start itself waited that long for
    /// the lock of one file, the first operation after an open would time out every time. So the start waits a small part of it, and once that is
    /// spent takes each remaining file's lock only if it is free. What it could not do is left to the runs: a rollback that could not be finished
    /// stays in memory with the files that are left, the first step of each run tries again, and the start makes a run due sooner for it.</para>
    /// <para>
    /// An eighth leaves the rest of the access wait for what a take cannot shorten: opening the lock file, which can itself be tried again within
    /// the bound, reading the journal and writing its carry, and removing the groups of the transactions that are rolled back.</para>
    /// </remarks>
    public TimeSpan? SessionStartWait { get; init; }

    /// <summary>
    /// The part of <see cref="AccessWait"/>, counted from the beginning of a take, after which a session start stops deleting what it has moved out
    /// of the way, when <see cref="SessionStartCleanupWait"/> is not set: one half.
    /// </summary>
    public const int SessionStartCleanupFraction = 2;

    /// <summary>
    /// Gets how long after a take began its session start goes on deleting things that are already out of the way: the groups it has moved out of
    /// the files directory, and what else is in the working directory. <see langword="null"/>, the default, is one half of
    /// <see cref="AccessWait"/>. Zero means that a session start deletes nothing and leaves it all to the runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The access wait bounds the whole take for the operation that asked for it, a session start included. A start that finds the lines of a
    /// large batch of adds to roll back, or a working directory that a crash left full, could spend far longer than that deleting, and the first
    /// operation after an open would time out. Deleting is not what makes a file go: a group is gone for every reader once it has been moved out
    /// of the files directory, which a session start does for every group whatever the time. So the deleting stops at this point, and the next
    /// run, which a session start makes due and which this brings forward, deletes the rest.</para>
    /// <para>
    /// A half leaves the other half of the access wait for the moves themselves, which are not limited, and for the caller to hear of the lock.
    /// </para>
    /// </remarks>
    public TimeSpan? SessionStartCleanupWait { get; init; }

    /// <summary>
    /// Gets the time between two takes when one has failed because the repository could not be reached or another instance holds the lock.
    /// </summary>
    public TimeSpan TakeRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets the time between two health checks while the repository is being used. The repository passes
    /// <see cref="FileRepoOptions.HealthCheckInterval"/>, which is between 1 second and 1 day. An instance that has not been used for this long stops
    /// checking, and the next operation checks before it goes on.
    /// </summary>
    public TimeSpan HealthCheckInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets the settings of the journal, or <see langword="null"/> for the defaults.
    /// </summary>
    public JournalEngineOptions? Journal { get; init; }

    /// <summary>
    /// Gets what answers, for the files of a lost transaction that is old enough, whether each is kept or deleted (the plan's 5.6), or
    /// <see langword="null"/> if the instance has none: its lost files are then never resolved, and are counted for the warning about
    /// indeterminate files.
    /// </summary>
    /// <remarks>
    /// It is a setting of the instance rather than of its housekeeping: the warning that a session start raises says whether one is set, before
    /// any housekeeping run is made.
    /// </remarks>
    public IIndeterminateFileResolver? IndeterminateFileResolver { get; init; }

    /// <summary>
    /// Gets the backup services of the instance: what provides the targets of a backup policy, and the reference time source (the plan's decision 84), or
    /// <see langword="null"/> if it has none. A repository that has a policy is opened all the same by an instance without them.
    /// </summary>
    /// <remarks>
    /// The public option is <see cref="FileRepoOptions.BackupServices"/>, which <see cref="FileRepoOptions.ToRepoOwnerOptions"/> passes here.
    /// </remarks>
    public FileRepoBackupServices? BackupServices { get; init; }

    /// <summary>
    /// Gets what does the work on a backup target in place of <see cref="Backup.BackupTargetWork"/>, or <see langword="null"/> in all production use: the owner
    /// then does the work itself if it has <see cref="BackupServices"/>, and makes no backups if it has none, whatever policy the repository has.
    /// </summary>
    public IBackupTargetWork? BackupTargetWork { get; init; }

    /// <summary>
    /// Gets the validation of the system clock that the instance shares with others in place of <see cref="ReferenceTimeValidation.Shared"/>, which must be on the
    /// clock of the owner, or <see langword="null"/> in all production use.
    /// </summary>
    public ReferenceTimeValidation? ReferenceTime { get; init; }

    /// <summary>
    /// Gets what looks at the chains of the targets before something is destroyed that they are to have, in place of
    /// <see cref="FulcrumFS.BackupChainCheck"/>, or <see langword="null"/> in all production use.
    /// </summary>
    public IBackupChainCheck? BackupChainCheck { get; init; }

    /// <summary>
    /// The floor of free space when none is set: 256 MB.
    /// </summary>
    public const long DefaultMinimumFreeSpace = 256L * 1024 * 1024;

    /// <summary>
    /// Gets the floor of free space: the free space of the repository's volume, in bytes, below which an add is refused with an error of its own,
    /// before its pipeline writes anything (see <see cref="RepoOwner.EnsureFreeSpaceForAdd"/>). The default is 256 MB. Zero turns the check off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The floor keeps room for what the journal itself has to write, so that commits, deletions and runs go on when adds have used the volume
    /// up. 256 MB covers the lines of about two million deletions between two runs.</para>
    /// <para>
    /// The public option is <see cref="FileRepoOptions.MinimumFreeSpace"/>, with the same default and range, which
    /// <see cref="FileRepoOptions.ToRepoOwnerOptions"/> passes here.</para>
    /// </remarks>
    public long MinimumFreeSpace { get; init; } = DefaultMinimumFreeSpace;

    /// <summary>
    /// Gets a value indicating whether the owner upgrades a repository of format version 1 or 2 that it opens to format version 3, in place (see
    /// <see cref="RepoUpgrade"/>). The default is <see langword="false"/>: such a repository is refused, and nothing in it is changed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An upgrade that is under way is always carried on, whatever this says: the repository is of format version 3 already, no library of an earlier
    /// format opens it, and only finishing the upgrade makes it usable by an instance that is not allowed to upgrade.</para>
    /// <para>
    /// It is what <see cref="FileRepoOptions.MinimumFormatVersion"/> says. That option takes only format version 3 and the latest, so that the host says
    /// once that it no longer needs the repository to stay readable by FulcrumFS 2.x, and <see cref="FileRepoOptions.ToRepoOwnerOptions"/> sets this to
    /// <see langword="true"/>: with the public options the refusal is never met, and the options report the option that is not set instead. The refusal
    /// guards the owners that leave this unset, and its message names that option.</para>
    /// </remarks>
    public bool AllowUpgrade { get; init; }

    /// <summary>
    /// Throws if a setting is out of range.
    /// </summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(AccessWait, TimeSpan.Zero);

        if (SessionStartWait is { } sessionStartWait)
            ArgumentOutOfRangeException.ThrowIfLessThan(sessionStartWait, TimeSpan.Zero, nameof(SessionStartWait));

        if (SessionStartCleanupWait is { } sessionStartCleanupWait)
            ArgumentOutOfRangeException.ThrowIfLessThan(sessionStartCleanupWait, TimeSpan.Zero, nameof(SessionStartCleanupWait));

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(TakeRetryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TakeRetryDelay, TimeSpan.FromMilliseconds(int.MaxValue));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HealthCheckInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(MinimumFreeSpace);
    }
}
