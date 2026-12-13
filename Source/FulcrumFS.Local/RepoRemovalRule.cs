namespace FulcrumFS;

/// <summary>
/// The members of the removal rule (see <see cref="RepoRemovalRule"/>).
/// </summary>
internal enum RepoRemovalRuleKind
{
    /// <summary>
    /// A run removes a deleted file once its deletion is as old as a delay (see <see cref="RepoRemovalRule.After"/>).
    /// </summary>
    After,

    /// <summary>
    /// A run removes a deleted file once a backup that started after its deletion has completed (see <see cref="RepoRemovalRule.OnceBackedUp"/>).
    /// </summary>
    OnceBackedUp,

    /// <summary>
    /// The commit that deletes a file removes it, and a run removes what a commit could not (see <see cref="RepoRemovalRule.AtCommit"/>).
    /// </summary>
    AtCommit,

    /// <summary>
    /// Only a run that is called with a cut-off removes deleted files (see <see cref="RepoRemovalRule.Manual"/>).
    /// </summary>
    Manual,
}

/// <summary>
/// The removal rule of an instance: what removes a deleted whole file while no backup policy is attached (the plan's 7.4, decision 67). It is required
/// and has no default. The public option <c>DeletedFileRemoval</c> takes these members, with these names and arguments, at the change-over of the
/// public types.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every member but <see cref="AtCommit"/> gives a run one thing: a cut-off</b> (see <see cref="RepoRunCutOff"/>). <see cref="After"/> gives now
/// less the delay. <see cref="OnceBackedUp"/> gives what its callback answers, or, with a minimum age, the earlier of that and now less the minimum
/// age; no answer gives no cut-off. <see cref="Manual"/> gives what the caller of a run passes, or none. <see cref="AtCommit"/> makes every deletion
/// due for a run, with no comparison of times, and a run files nothing. The run works its cut-off out from the rule before its cut (see
/// <see cref="RepoHousekeeping"/>).</para>
/// <para>
/// <b>One rule governs every run of an instance.</b> A scheduled run and a call without a cut-off use it. A run can be told a cut-off only where the
/// rule is <see cref="Manual"/>; anywhere else that call throws, whether or not a policy is attached, so that a schedule and a host's own calls can
/// never remove by two rules, of which the more destructive would win.</para>
/// <para>
/// Under a backup policy the rule does nothing: a deleted file leaves the files directory at the first run after its deletion commits, and the gate
/// and the retention keep it. Variants have no rule.</para>
/// <para>
/// The schedule works out from the rule when deletions that wait make a run due (see <see cref="RepoHousekeeping"/>): under <see cref="After"/> when
/// the oldest becomes due, under <see cref="OnceBackedUp"/> one interval later, and under <see cref="Manual"/> never, since no scheduled run can
/// release them. Under <see cref="AtCommit"/> a commit that left something it could not remove makes a run due at once.</para>
/// </remarks>
internal sealed class RepoRemovalRule
{
    private RepoRemovalRule(
        RepoRemovalRuleKind kind, TimeSpan age = default, Func<CancellationToken, ValueTask<DateTimeOffset?>>? getLastBackupStart = null)
    {
        Kind = kind;
        Age = age;
        GetLastBackupStart = getLastBackupStart;
    }

    /// <summary>
    /// Gets the rule under which the commit that deletes a file removes it. What a commit cannot remove stays readable until the next run, for
    /// which every deletion is due: a run is given <see cref="RepoRunCutOff.Everything"/>, compares no times, and files nothing.
    /// </summary>
    /// <remarks>
    /// A commit removes only while no backup policy is attached, and only the deletions that its transaction still holds in memory, once its
    /// commit line is confirmed; it waits for no file's lock, and a file whose lock it did not have is left as it was, with no marker (see
    /// <see cref="RepoTransaction"/>). What it removed is still listed in the journal, and the run that reads those lines finds those groups gone.
    /// </remarks>
    public static RepoRemovalRule AtCommit { get; } = new(RepoRemovalRuleKind.AtCommit);

    /// <summary>
    /// Gets the rule under which only a run that is called with a cut-off removes deleted files. A scheduled run, and a call without a cut-off or
    /// with <see cref="RepoRunCutOff.None"/>, removes none and does everything else. A host that keeps a backup policy attached chooses it, so
    /// that nothing is removed at an attach or after a detach unless it says so.
    /// </summary>
    public static RepoRemovalRule Manual { get; } = new(RepoRemovalRuleKind.Manual);

    /// <summary>
    /// Gets which member of the rule this is.
    /// </summary>
    public RepoRemovalRuleKind Kind { get; }

    /// <summary>
    /// Gets a value indicating whether a run can be told a cut-off: only under <see cref="Manual"/>.
    /// </summary>
    public bool TakesCutOff => Kind is RepoRemovalRuleKind.Manual;

    /// <summary>
    /// Gets the delay of <see cref="After"/>, or the minimum age of <see cref="OnceBackedUp"/>; zero for the other members.
    /// </summary>
    public TimeSpan Age { get; }

    /// <summary>
    /// Gets the callback of <see cref="OnceBackedUp"/>, or <see langword="null"/> for the other members.
    /// </summary>
    public Func<CancellationToken, ValueTask<DateTimeOffset?>>? GetLastBackupStart { get; }

    /// <summary>
    /// Returns the rule under which a run removes a deleted file once its deletion is as old as the specified delay: the run's cut-off is now less
    /// the delay. For a stand-alone repository, where the delay is how far back a database can be restored and still find its files.
    /// </summary>
    /// <param name="delay">The delay. Must not be negative. Zero makes every deletion that is a second old due.</param>
    public static RepoRemovalRule After(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return new(RepoRemovalRuleKind.After, delay);
    }

    /// <summary>
    /// Returns the rule under which a run removes a deleted file once a backup that started after its deletion has completed, and the deletion is
    /// as old as the minimum age. For a repository that is backed up by other means.
    /// </summary>
    /// <param name="getLastBackupStart">Returns when the last backup that completed successfully began to read the repository, by this host's
    /// clock, or <see langword="null"/> if that is not known, which removes nothing. It is asked at most once in a run, before the cut, and only
    /// when the journal holds something that a cut-off could release. It is awaited on the run, so it has to observe the token it is given; an
    /// answer that is later than the time of the run, and an exception, remove nothing and are reported in the result of the run, which makes
    /// its other steps. A housekeeping call made from inside it throws, and a dispose made from inside it returns at once.</param>
    /// <param name="minimumAge">How old a deletion must be as well. Must not be negative. Default is zero.</param>
    public static RepoRemovalRule OnceBackedUp(Func<CancellationToken, ValueTask<DateTimeOffset?>> getLastBackupStart, TimeSpan minimumAge = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumAge, TimeSpan.Zero);
        return new(RepoRemovalRuleKind.OnceBackedUp, minimumAge, getLastBackupStart);
    }

    /// <summary>
    /// Returns the cut-off that the rule gives a run at the specified time, for every member but <see cref="OnceBackedUp"/>, whose cut-off comes
    /// from its callback (see <see cref="GetBackupCutOff"/>).
    /// </summary>
    /// <param name="utcNow">The time of the run, in UTC.</param>
    /// <param name="given">The cut-off that the caller of the run gave, which only <see cref="Manual"/> takes, or <see langword="null"/> if none
    /// was given. An instant later than the time of the run is taken as that time.</param>
    public RepoRunCutOff GetCutOff(DateTime utcNow, RepoRunCutOff? given) => Kind switch
    {
        RepoRemovalRuleKind.After => RepoRunCutOff.At(Earlier(utcNow, Age)),
        RepoRemovalRuleKind.AtCommit => RepoRunCutOff.Everything,
        RepoRemovalRuleKind.Manual => (given ?? RepoRunCutOff.None).NotAfter(utcNow),
        _ => throw new InvalidOperationException("The cut-off of the removal rule for an external backup comes from its callback."),
    };

    /// <summary>
    /// Returns the cut-off that <see cref="OnceBackedUp"/> gives a run from the answer of its callback: the start of the last backup, or, with a
    /// minimum age, the earlier of that and now less the minimum age.
    /// </summary>
    /// <param name="lastBackupStart">What the callback answered, in UTC, which is not later than the time of the run.</param>
    /// <param name="utcNow">The time of the run, in UTC.</param>
    public RepoRunCutOff GetBackupCutOff(DateTime lastBackupStart, DateTime utcNow)
    {
        var oldEnough = Earlier(utcNow, Age);
        return RepoRunCutOff.At(lastBackupStart < oldEnough ? lastBackupStart : oldEnough);
    }

    /// <summary>
    /// Returns the rule as the public option would be written, such as <c>After(7.00:00:00)</c>, for messages.
    /// </summary>
    public override string ToString() => Kind switch
    {
        RepoRemovalRuleKind.After => $"After({Age:c})",
        RepoRemovalRuleKind.OnceBackedUp when Age > TimeSpan.Zero => $"OnceBackedUp(minimumAge: {Age:c})",
        _ => Kind.ToString(),
    };

    // A time less a span, or the earliest time there is if the span reaches back further: a delay so long that no deletion can be as old as it.
    private static DateTime Earlier(DateTime utcTime, TimeSpan span)
    {
        return span.Ticks < utcTime.Ticks ? utcTime - span : DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
    }
}
