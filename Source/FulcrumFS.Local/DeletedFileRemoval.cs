namespace FulcrumFS;

/// <summary>
/// Says what removes a file from a repository once its deletion has committed, while the repository has no backup policy.
/// </summary>
/// <remarks>
/// <para>
/// A file that a transaction deletes is not necessarily removed from the repository when the deletion commits: until it is removed it stays there,
/// and a database that is restored to an earlier point in time still finds it. This setting says when deleted files are removed. It has no default:
/// choose <see cref="After(TimeSpan)"/>, <see cref="OnceBackedUp"/>, <see cref="AtCommit"/> or <see cref="Manual"/>.</para>
/// <para>
/// <b>Every member but <see cref="AtCommit"/> gives a housekeeping run a cut-off:</b> the run removes the deleted files whose deletion was recorded
/// before it. A deletion is recorded at the commit that deleted the file; for an indeterminate file that the resolver answered
/// <see cref="IndeterminateResolution.Delete"/> for, at the answer; and for a deletion that was pending in a repository of an earlier format version
/// when it was upgraded, at the upgrade. Times are recorded to the second, and a deletion counts from the end of the second it was recorded in.</para>
/// <para>
/// <b>One setting governs every run of an instance,</b> scheduled or called. Only under <see cref="Manual"/> can the caller of a run give it a
/// cut-off (see <see cref="FileRepo.RunHousekeepingAsync(DateTimeOffset?, CancellationToken)"/>); anywhere else that call throws an
/// <see cref="InvalidOperationException"/>, so that a schedule and the application's own calls never remove by two rules.</para>
/// <para>
/// The setting applies to whole files. A variant that is deleted is removed by the call that deletes it, and what that call cannot remove by the
/// next housekeeping run. Under a backup policy the setting removes nothing.</para>
/// </remarks>
public sealed class DeletedFileRemoval
{
    // How a run uses the rule. Every member but AtCommit gives a run one thing: a cut-off (see RepoRunCutOff). After gives now less the delay.
    // OnceBackedUp gives what its callback answers, or, with a minimum age, the earlier of that and now less the minimum age; no answer gives no
    // cut-off. Manual gives what the caller of a run passes, or none. AtCommit makes every deletion due for a run, with no comparison of times, and
    // a run files nothing. The run works its cut-off out from the rule before its cut (see RepoHousekeeping).
    //
    // Under a backup policy the rule does nothing: a deleted file leaves the files directory at the first run after its deletion commits, and the
    // gate and the retention keep it.
    //
    // The schedule works out from the rule when deletions that wait make a run due (see RepoHousekeeping): under After when the oldest becomes due,
    // under OnceBackedUp one interval later, and under Manual never, since no scheduled run can release them. Under AtCommit a commit that left
    // something it could not remove makes a run due at once.
    private DeletedFileRemoval(
        DeletedFileRemovalKind kind, TimeSpan age = default, Func<CancellationToken, ValueTask<DateTimeOffset?>>? getLastBackupStart = null)
    {
        Kind = kind;
        Age = age;
        GetLastBackupStart = getLastBackupStart;
    }

    /// <summary>
    /// Gets the setting under which the commit that deletes a file removes it. What a commit cannot remove stays readable until the next housekeeping
    /// run removes it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No protection is kept: a database that is restored to a point before the commit does not find the files it deleted. Choose it when space, or
    /// erasure, matters more.</para>
    /// <para>
    /// A commit removes only what it can remove at once. A file that another operation of the repository is working on and a file that another
    /// transaction is still adding stay readable after the commit returns. So do most of the files of a transaction that deletes more than 1,000: such
    /// a transaction records its deletions in batches of about 1,000 as they are made, and its commit removes only the files of the last batch, which
    /// it has not recorded yet. A housekeeping run is then due at once, though not sooner than a minute after the last run, and removes what the
    /// commit left. With the housekeeping schedule set to <see cref="HousekeepingSchedule.Manual"/> those files stay until the application runs
    /// housekeeping (see <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/>).</para>
    /// </remarks>
    public static DeletedFileRemoval AtCommit { get; } = new(DeletedFileRemovalKind.AtCommit);

    /// <summary>
    /// Gets the setting under which only a housekeeping run that is called with a cut-off removes deleted files. Scheduled runs remove none.
    /// </summary>
    /// <remarks>
    /// A run is called with a cut-off through <see cref="FileRepo.RunHousekeepingAsync(DateTimeOffset?, CancellationToken)"/>. A run that is called
    /// without a cut-off, or with a cut-off of <see langword="null"/>, does everything else a run does and removes no deleted file. Choose it when
    /// the application decides each time what may be removed, or keeps a backup policy attached and wants nothing removed outside it. Deleted files
    /// stay in the repository until such a call is made.
    /// </remarks>
    public static DeletedFileRemoval Manual { get; } = new(DeletedFileRemovalKind.Manual);

    /// <summary>
    /// Gets which member of the rule this is.
    /// </summary>
    internal DeletedFileRemovalKind Kind { get; }

    /// <summary>
    /// Gets a value indicating whether a run can be told a cut-off: only under <see cref="Manual"/>.
    /// </summary>
    internal bool TakesCutOff => Kind is DeletedFileRemovalKind.Manual;

    /// <summary>
    /// Gets the delay of <see cref="After"/>, or the minimum age of <see cref="OnceBackedUp"/>; zero for the other members.
    /// </summary>
    internal TimeSpan Age { get; }

    /// <summary>
    /// Gets the callback of <see cref="OnceBackedUp"/>, or <see langword="null"/> for the other members.
    /// </summary>
    internal Func<CancellationToken, ValueTask<DateTimeOffset?>>? GetLastBackupStart { get; }

    /// <summary>
    /// Returns the setting under which a housekeeping run removes a file once its deletion is as old as the specified delay.
    /// </summary>
    /// <param name="delay">How old a deletion must be before a run removes its file. Must not be negative. With zero, a run removes every deletion
    /// that is a second old.</param>
    /// <remarks>
    /// Choose it for a repository that is not backed up by other means. The delay is how far back the application's database can be restored and
    /// still find the files it references.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    public static DeletedFileRemoval After(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return new(DeletedFileRemovalKind.After, delay);
    }

    /// <summary>
    /// Returns the setting under which a housekeeping run removes a file once a backup that started after its deletion has completed, and the
    /// deletion is as old as the minimum age.
    /// </summary>
    /// <param name="getLastBackupStart">Returns when the last backup that completed successfully began to read the repository, by this host's clock,
    /// or <see langword="null"/> if that is not known. A <see langword="null"/> answer removes nothing.</param>
    /// <param name="minimumAge">How old a deletion must be as well. Must not be negative. Default is zero.</param>
    /// <remarks>
    /// <para>
    /// Choose it for a repository that is backed up by other means. Until a deleted file is removed it is still in the repository, so a backup that
    /// started after its deletion holds it. Every deleted file is then in at least one completed backup, and a database that is restored to an
    /// earlier point finds its files in the first backup that started after that point. A minimum age keeps deleted files in the repository as well,
    /// for at least that long.</para>
    /// <para>
    /// <b>The time that the callback answers</b> must be:</para>
    /// <list type="bullet">
    /// <item>no later than the moment the backup began to read the repository; for a backup of a volume snapshot, the moment of the snapshot. An
    /// earlier time is always safe and only delays removal;</item>
    /// <item>by the clock of the host that owns the repository, because it is compared with times that host recorded;</item>
    /// <item>the start of a backup that has completed successfully: one that is still running does not count;</item>
    /// <item>the start of a backup of the whole repository directory, not of a part of it.</item>
    /// </list>
    /// <para>
    /// <b>When the callback is called.</b> At most once in a housekeeping run, and only when deleted files may be waiting. It is awaited on the run,
    /// so it must observe the cancellation token it is given. If it throws, or answers a time later than the time of the run, the run removes no
    /// deleted file, reports the failure in its result, and makes its other steps. Running the repository's housekeeping from inside the callback
    /// throws, and disposing the repository from inside it returns at once. That holds for the callback's own flow of execution only: a callback
    /// that waits for other work, such as another thread or a queued job, which runs the housekeeping or disposes the repository, waits forever.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumAge"/> is negative.</exception>
    public static DeletedFileRemoval OnceBackedUp(Func<CancellationToken, ValueTask<DateTimeOffset?>> getLastBackupStart, TimeSpan minimumAge = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumAge, TimeSpan.Zero);
        return new(DeletedFileRemovalKind.OnceBackedUp, minimumAge, getLastBackupStart);
    }

    /// <summary>
    /// Returns a short text that names the setting, with its delay or minimum age, such as <c>After(7.00:00:00)</c>.
    /// </summary>
    public override string ToString() => Kind switch
    {
        DeletedFileRemovalKind.After => $"After({Age:c})",
        DeletedFileRemovalKind.OnceBackedUp when Age > TimeSpan.Zero => $"OnceBackedUp(minimumAge: {Age:c})",
        _ => Kind.ToString(),
    };

    /// <summary>
    /// Returns the cut-off that the rule gives a run at the specified time, for every member but <see cref="OnceBackedUp"/>, whose cut-off comes
    /// from its callback (see <see cref="GetBackupCutOff"/>).
    /// </summary>
    /// <param name="utcNow">The time of the run, in UTC.</param>
    /// <param name="given">The cut-off that the caller of the run gave, which only <see cref="Manual"/> takes, or <see langword="null"/> if none
    /// was given. An instant later than the time of the run is taken as that time.</param>
    internal RepoRunCutOff GetCutOff(DateTime utcNow, RepoRunCutOff? given) => Kind switch
    {
        DeletedFileRemovalKind.After => RepoRunCutOff.At(Earlier(utcNow, Age)),
        DeletedFileRemovalKind.AtCommit => RepoRunCutOff.Everything,
        DeletedFileRemovalKind.Manual => (given ?? RepoRunCutOff.None).NotAfter(utcNow),
        _ => throw new InvalidOperationException("The cut-off of the removal rule for an external backup comes from its callback."),
    };

    /// <summary>
    /// Returns the cut-off that <see cref="OnceBackedUp"/> gives a run from the answer of its callback: the start of the last backup, or, with a
    /// minimum age, the earlier of that and now less the minimum age.
    /// </summary>
    /// <param name="lastBackupStart">What the callback answered, in UTC, which is not later than the time of the run.</param>
    /// <param name="utcNow">The time of the run, in UTC.</param>
    internal RepoRunCutOff GetBackupCutOff(DateTime lastBackupStart, DateTime utcNow)
    {
        var oldEnough = Earlier(utcNow, Age);
        return RepoRunCutOff.At(lastBackupStart < oldEnough ? lastBackupStart : oldEnough);
    }

    // A time less a span, or the earliest time there is if the span reaches back further: a delay so long that no deletion can be as old as it.
    private static DateTime Earlier(DateTime utcTime, TimeSpan span)
    {
        return span.Ticks < utcTime.Ticks ? utcTime - span : DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
    }
}
