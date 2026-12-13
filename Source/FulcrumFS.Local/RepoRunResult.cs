namespace FulcrumFS;

/// <summary>
/// How a housekeeping run ended (the plan's 7.8). The public result takes these names at the change-over of the public types.
/// </summary>
internal enum RepoRunOutcome
{
    /// <summary>
    /// Every step that applies to the repository was made. Records the time of the run, and resets the count of runs in a row that did not
    /// complete.
    /// </summary>
    Completed,

    /// <summary>
    /// A backup policy is attached and there was something to report, but no change set was committed. Nothing produces it before the backup
    /// policy is built (phase 3). Records the time of the run, and is not counted as a run that did not complete.
    /// </summary>
    NotSealed,

    /// <summary>
    /// A backup policy is attached and the instance has no backup services. The run made the steps that apply to that case and stopped. Records
    /// the time of the run, and is not counted as a run that did not complete.
    /// </summary>
    BackupNotConfigured,

    /// <summary>
    /// A scheduled run did not start, because the instance did not hold the repository lock. A scheduled run never takes it. Neither records the
    /// time of the run nor counts as a run that did not complete.
    /// </summary>
    NotOwner,

    /// <summary>
    /// The run stopped because an ownership check failed, its own or another operation's, whatever the reason, which ended the session; or a
    /// called run found the session ended after it had made sure of the lock. It changed nothing after that and took nothing back. Counts as a
    /// run that did not complete.
    /// </summary>
    OwnershipLost,

    /// <summary>
    /// A called run could not start: the repository could not be opened, or the take of the lock, a session start included, was not complete
    /// within the access wait. <see cref="RepoRunResult.Failure"/> holds the failure of a take that failed outright, and a
    /// <see cref="TimeoutException"/> for one that was not complete within the access wait, with the last failure of the take inside it if
    /// there was one. Counts as a run that did not complete.
    /// </summary>
    Unavailable,

    /// <summary>
    /// Every caller of a called run cancelled it after its turn had come. Counts as a run that did not complete.
    /// </summary>
    Canceled,

    /// <summary>
    /// The run stopped inside its steps because the instance was disposed. Nothing follows it.
    /// </summary>
    Disposed,

    /// <summary>
    /// The run ended with an exception it did not expect, or its session ended for a fault other than a failed ownership check: a failed append,
    /// a failed flush, or damage in the run's input. A file of the input that could not be read ends the run this way too if its session is
    /// still alive, and <see cref="RepoRunResult.UnreadableInputFile"/> names it; if the session has ended as well, the run ends as a run whose
    /// session has ended does. <see cref="RepoRunResult.Failure"/> holds the failure. Counts as a run that did not complete.
    /// </summary>
    Failed,
}

/// <summary>
/// Who started a housekeeping run.
/// </summary>
internal enum RepoRunTrigger
{
    /// <summary>
    /// The run was called (see <see cref="RepoHousekeeping.RunAsync(RepoRunCutOff?, CancellationToken)"/>).
    /// </summary>
    Called,

    /// <summary>
    /// The instance's schedule started the run (see <see cref="RepoHousekeeping.TryRunScheduledAsync"/>).
    /// </summary>
    Scheduled,
}

/// <summary>
/// Why a housekeeping run resolved no indeterminate file (the plan's 5.6 and 7.8).
/// </summary>
internal enum RepoResolutionSkipReason
{
    /// <summary>
    /// The run resolved something.
    /// </summary>
    None,

    /// <summary>
    /// The run did not come to resolve: it did not start, it stopped before its second step or inside it, or the instance has a backup policy.
    /// </summary>
    NotReached,

    /// <summary>
    /// Every lost file that was old enough waits: on a transaction that is still adding one of its files, on another lost file that is not old
    /// enough, or for the next run, which a group that could not be looked at or a late commit that crossed the resolution leaves it to.
    /// </summary>
    Waiting,

    /// <summary>
    /// No lost file was old enough to be resolved.
    /// </summary>
    NothingDue,

    /// <summary>
    /// The instance has no resolver.
    /// </summary>
    NoResolver,

    /// <summary>
    /// A lost file was there and could not be read, or is damaged while it is not yet old enough to be resolved, so nothing was resolved: a lost
    /// file left out of the map of unresolved files, or one whose lines are not all there, could be the one that shows that a file is not safe to
    /// ask about.
    /// </summary>
    LostFileUnreadable,

    /// <summary>
    /// The resolver threw or left an answer unspecified.
    /// </summary>
    ResolverFailed,
}

/// <summary>
/// What one housekeeping run did and what state it left the repository in (the plan's 7.8). Every run that started has one: it is kept as the last
/// run (see <see cref="RepoHousekeeping.LastRun"/>) and handed to the event that reports the run (see
/// <see cref="RepoEvents.HousekeepingRunCompleted"/>).
/// </summary>
/// <remarks>
/// <para>
/// The names are those the public result takes at the change-over of the public types, and that a later status snapshot reuses (the plan's
/// section 15). The groups are those of the plan: the run, deleted files, indeterminate files, transactions, backup and handlers. A field that a
/// later slice fills says so.</para>
/// <para>
/// A run that stopped part way says how far it got, with one exception: a run that ended as <see cref="RepoRunOutcome.Failed"/> with an
/// exception that its steps did not expect, which is a defect of the library, counts nothing of what it did up to there. What is counted in
/// memory and not by the run, such as the groups that are stuck and the size of the journal, is as the instance knows it when the result is made,
/// also for a run that did not get to its steps.</para>
/// <para>
/// The result is filled before it is kept as the last run and does not change afterwards, except for <see cref="EventHandlerExceptions"/>, which
/// is filled once the run has raised what was queued, before the event that reports the run is raised.</para>
/// </remarks>
internal sealed class RepoRunResult
{
    internal RepoRunResult(RepoRunTrigger trigger, DateTimeOffset startedAt)
    {
        Trigger = trigger;
        StartedAt = startedAt;
    }

    // The run.

    /// <summary>
    /// Gets or sets the ID of the repository, or the empty GUID if the instance has never opened it.
    /// </summary>
    public Guid RepositoryId { get; internal set; }

    /// <summary>
    /// Gets whether the run was called or scheduled.
    /// </summary>
    public RepoRunTrigger Trigger { get; }

    /// <summary>
    /// Gets when the run started: when its turn came, after the run before it had returned.
    /// </summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Gets or sets how long the run's steps in the repository took, by the monotonic clock; zero if it did not enter them.
    /// </summary>
    public TimeSpan Duration { get; internal set; }

    /// <summary>
    /// Gets or sets how the run ended.
    /// </summary>
    public RepoRunOutcome Outcome { get; internal set; }

    /// <summary>
    /// Gets or sets the cause, for an outcome that has one: the failure of <see cref="RepoRunOutcome.Failed"/> and of
    /// <see cref="RepoRunOutcome.Unavailable"/>, and what ended the session for <see cref="RepoRunOutcome.OwnershipLost"/> where that is known.
    /// </summary>
    public Exception? Failure { get; internal set; }

    /// <summary>
    /// Gets or sets the number of runs of the instance in a row, this one included, that did not complete. A run that completed, or ended as
    /// <see cref="RepoRunOutcome.NotSealed"/> or <see cref="RepoRunOutcome.BackupNotConfigured"/>, starts it again at zero; one that ended as
    /// <see cref="RepoRunOutcome.NotOwner"/> or <see cref="RepoRunOutcome.Disposed"/> leaves it as it was.
    /// </summary>
    public int ConsecutiveFailures { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether a scheduled run gave its place up because it took longer than its interval or an hour, whichever is
    /// shorter (the plan's 7.7). It went on to its end all the same. Always <see langword="false"/> for a called run, which takes no place.
    /// </summary>
    public bool Overran { get; internal set; }

    /// <summary>
    /// Gets or sets when the next scheduled run is due by what this run found and how it ended, by the system clock (the plan's 7.7); or
    /// <see langword="null"/> if nothing is due until something changes, under the manual schedule, after a run that ended as
    /// <see cref="RepoRunOutcome.Disposed"/>, and after one that ended as <see cref="RepoRunOutcome.NotOwner"/>, whose run is made once a take
    /// has started a session.
    /// </summary>
    /// <remarks>
    /// It is worked out once, when the run ends: what is noted afterwards can make a run due sooner, and the check for staged transactions that
    /// are over age, which is not a run, is not counted.
    /// </remarks>
    public DateTimeOffset? NextRunDue { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether a backup policy was attached when the run looked.
    /// </summary>
    public bool HasBackupPolicy { get; internal set; }

    /// <summary>
    /// Gets or sets what the run's steps did, in detail, or <see langword="null"/> if the run did not get to them.
    /// </summary>
    public RepoRunStepsResult? Steps { get; internal set; }

    // Deleted files.

    /// <summary>
    /// Gets the cut-off the run went by, which the removal rule gave it (see <see cref="DeletedFileRemoval"/>): the deletions it released are those
    /// recorded up to it. <see cref="RepoRunCutOff.None"/> if it had none or did not get to work it out.
    /// </summary>
    public RepoRunCutOff RemovalCutoff => Steps?.CutOff ?? default;

    /// <summary>
    /// Gets the failure of the callback that gives the cut-off under the removal rule for an external backup, if it threw or answered a time later
    /// than the time of the run. The run then removed nothing and made its other steps.
    /// </summary>
    public Exception? RemovalCutoffFailure => Steps?.CutOffFailure;

    /// <summary>
    /// Gets the number of deleted files whose group the run destroyed.
    /// </summary>
    public long FilesRemoved => Steps?.FilesRemoved ?? 0;

    /// <summary>
    /// Gets or sets the number of day folders of waiting files that hold deletions which the run did not release: the folders that the journal holds
    /// once the run is over. It is not a count of files, since a run does not open a folder that cannot hold a file that is due.
    /// </summary>
    public int DeletionDaysWaiting { get; internal set; }

    /// <summary>
    /// Gets or sets the date of the oldest day folder of <see cref="DeletionDaysWaiting"/>, or <see langword="null"/> if there is none.
    /// </summary>
    public DateTime? OldestDeletionDayWaiting { get; internal set; }

    /// <summary>
    /// Gets or sets the number of groups that are stuck: deleted, with the whole-file delete marker, and not yet moved out of the files directory
    /// because something holds them. It is what the last run that went through all of its deletions found.
    /// </summary>
    public long StuckFileCount { get; internal set; }

    /// <summary>
    /// Gets or sets for how many runs the oldest stuck group has been stuck: the runs in a row that went through all of their deletions and each found
    /// it so, the last of them included. Zero if no group is stuck.
    /// </summary>
    /// <remarks>
    /// Without a backup policy no line numbers the runs, so the count is kept in memory from the moment the instance was made (the plan's 7.3).
    /// It starts again when the process does. A group that a run did not find stuck, because it was not looked at, is counted again from the
    /// next run that finds it stuck.
    /// </remarks>
    public int OldestStuckRuns { get; internal set; }

    // Indeterminate files.

    /// <summary>
    /// Gets or sets the number of lost files, a count of the names in the directory of the lost files, which is not a count of unresolved files:
    /// a lost file can list files that have gone since.
    /// </summary>
    /// <remarks>
    /// It is the last count of the instance: the run's own, made when it listed that directory or changed what is in it, or else the one of the
    /// session start or the run before it. Only a run and a session start change what is in the directory.
    /// </remarks>
    public int LostFileCount { get; internal set; }

    /// <summary>
    /// Gets or sets how long the oldest lost file has been lost, or <see langword="null"/> if there is none or it is not known: by the time in its name
    /// at the last count, and by the monotonic clock since.
    /// </summary>
    public TimeSpan? OldestLostFileAge { get; internal set; }

    /// <summary>
    /// Gets or sets why the run resolved no indeterminate file, if it resolved none: <see cref="RepoResolutionSkipReason.NoResolver"/> for an
    /// instance without a resolver, and <see cref="RepoResolutionSkipReason.None"/> for one with a resolver if the run did not get to the step.
    /// </summary>
    public RepoResolutionSkipReason ResolutionSkipped { get; internal set; }

    /// <summary>
    /// Gets the number of files the resolver kept in this run.
    /// </summary>
    public int FilesResolvedKept => Steps?.FilesResolvedKept ?? 0;

    /// <summary>
    /// Gets the number of files the resolver deleted in this run.
    /// </summary>
    public int FilesResolvedDeleted => Steps?.FilesResolvedDeleted ?? 0;

    /// <summary>
    /// Gets the failure of the resolver in this run, if it threw, left an answer unspecified, gave one that is no answer, or said that it accepts
    /// fewer than one file at a time.
    /// </summary>
    public Exception? ResolverFailure => Steps?.ResolverFailure;

    /// <summary>
    /// Gets how long the oldest open transaction that a lost file waits on has been open: a transaction that is still adding a file which a lost
    /// file lists, so that the file is not asked about. <see langword="null"/> if no lost file waits on one.
    /// </summary>
    public TimeSpan? OldestBlockingTransactionAge => Steps?.OldestBlockingTransactionAge;

    // Transactions.

    /// <summary>
    /// Gets the number of rollbacks that are still unfinished after the first step of the run, because a group could not be removed.
    /// </summary>
    public int RollbacksUnfinished => Steps?.RollbacksUnfinished ?? 0;

    /// <summary>
    /// Gets the number of transactions the run ended as lost because they had been staged for longer than the longest database commit.
    /// </summary>
    public int TransactionsEndedAsLost => Steps?.EndedOverAge ?? 0;

    /// <summary>
    /// Gets or sets the number of times the classifier threw instead of answering since the result before this one was made.
    /// </summary>
    public int ClassifierFailureCount { get; internal set; }

    /// <summary>
    /// Gets or sets the last exception the classifier threw since the result before this one was made, or <see langword="null"/> if it threw none.
    /// </summary>
    public Exception? LastClassifierFailure { get; internal set; }

    /// <summary>
    /// Gets or sets the number of late commits that failed since the result before this one was made. Each such transaction stays lost and is
    /// settled by a resolution against the database, which holds its commit.
    /// </summary>
    public int LateCommitsFailed { get; internal set; }

    /// <summary>
    /// Gets the number of lost files of late commits that hold damage, which the run left as lost files.
    /// </summary>
    public int DamagedLostFiles => Steps?.DamagedLostFiles ?? 0;

    /// <summary>
    /// Gets the number of lost files of late commits that the run could not read, which are left for the next run.
    /// </summary>
    public int UnreadableLostFiles => Steps?.UnreadableLostFiles ?? 0;

    /// <summary>
    /// Gets the number of waiting files that were due and hold damage, whose well-formed lines the run wrote as a lost file.
    /// </summary>
    public int DamagedWaitingFiles => Steps?.DamagedWaitingFiles ?? 0;

    /// <summary>
    /// Gets the number of waiting files that were due and that the run could not read, which are left for the next run.
    /// </summary>
    public int UnreadableWaitingFiles => Steps?.UnreadableWaitingFiles ?? 0;

    /// <summary>
    /// Gets or sets the length, in bytes, of the lines of the journal that no run has consumed once this run is over: those of the active segment
    /// and of the segments that a cut closed and no carry has been written from yet. <see langword="null"/> if the instance has never had a
    /// session.
    /// </summary>
    /// <remarks>
    /// It is what makes an open and a run's reading take long. The carry is not counted: every run reads it whole, and it holds only what the
    /// runs before it could not finish.
    /// </remarks>
    public long? UnconsumedJournalLength { get; internal set; }

    /// <summary>
    /// Gets the file of the run's input that could not be read, for a run that ended as <see cref="RepoRunOutcome.Failed"/> because of it, with
    /// its session alive and nothing consumed; <see langword="null"/> otherwise. The next run reads it again.
    /// </summary>
    public JournalFileName? UnreadableInputFile => Steps?.UnreadableInputFile;

    // Backup.
    //
    // SEAM (the plan's 7.8 and sections 9 and 10, phase 3): the change set the run sealed, or why it sealed none although it had something to
    // report, and for each target of the policy its state, the run it has applied through and when, the size of its chain, when it was last
    // trimmed and whether a trim that was due was skipped for want of a validated time, and its last failure.

    // Handlers.

    /// <summary>
    /// Gets or sets the exceptions that event handlers threw during the run, and outside a run since the previous one (the plan's 15.1): those that
    /// waited, and then those of the handlers of what the run raised as queued.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>During the run</b> means while the run raised what was queued, once it had passed its turn on. <b>Outside a run</b> means a handler of an
    /// event that an operation or a dispose raised as queued, and of the event that reports a run. Such an exception waits, and the first run that
    /// fills this list after it was caught takes it, with every other that waits: each is listed in exactly one result. The list is filled before
    /// the event that reports the run is raised, so an exception from a handler of that event is listed in a later result.</para>
    /// <para>
    /// <b>"The next run" is the next to fill its list,</b> which is not always the next in the order of the runs: the reports of two runs can
    /// overlap (see <see cref="RepoEvents.HousekeepingRunCompleted"/>). At most <see cref="RepoEvents.MaxWaitingExceptions"/> wait. An instance
    /// that has been disposed makes no run, so what waits after its last run is not listed.</para>
    /// </remarks>
    public IReadOnlyList<Exception> EventHandlerExceptions { get; internal set; } = [];
}
