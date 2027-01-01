namespace FulcrumFS;

/// <summary>
/// Describes what one housekeeping run of a repository did and the state it left the repository in.
/// </summary>
/// <remarks>
/// <para>
/// Every housekeeping run that starts has a result, whether it was called or scheduled and however it ended.
/// <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/> returns the result of its run, the repository keeps the result of its last run in
/// <see cref="FileRepo.LastRun"/>, and its <see cref="FileRepo.HousekeepingRunCompleted"/> event reports each result.</para>
/// <para>
/// <b>A run that stopped part way</b> counts what it did up to there, except a run that ended as <see cref="FileRepoRunOutcome.Failed"/> with an
/// exception that the library did not expect, which counts nothing of what its steps did. What the instance keeps track of itself, such as the lost
/// transactions, the stuck files and the length of the journal, is as the instance knows it when the run ends, also for a run that made none of its
/// steps.</para>
/// <para>
/// <b>Terms.</b> A <i>lost transaction</i> is one whose outcome the repository does not know, such as a transaction that was staged when the session
/// of the instance ended, or that stayed staged for longer than the longest database commit time (<see cref="FileRepoOptions.MaxDatabaseCommitTime"/>).
/// Its files are indeterminate until the resolver of indeterminate files has decided about them (see <see cref="IIndeterminateFileResolver"/>). The
/// repository's journal holds a <i>lost file</i> for each lost transaction, and holds the deletions that wait for the
/// <see cref="FileRepoOptions.DeletedFileRemoval"/> setting to allow their removal in <i>waiting files</i>, which it files by the day on which the
/// deletions were recorded.</para>
/// <para>
/// The result does not change once the run has ended, except <see cref="EventHandlerExceptions"/>, which is filled after the run has raised the events
/// of what it found and before the <see cref="FileRepo.HousekeepingRunCompleted"/> event is raised.</para>
/// </remarks>
public sealed class FileRepoRunResult
{
    internal FileRepoRunResult(FileRepoRunTrigger trigger, DateTimeOffset startedAt)
    {
        Trigger = trigger;
        StartedAt = startedAt;
    }

    // The run.

    /// <summary>
    /// Gets the ID of the repository, or <see cref="Guid.Empty"/> if the instance has never opened it.
    /// </summary>
    public Guid RepositoryId { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the run was called or scheduled.
    /// </summary>
    public FileRepoRunTrigger Trigger { get; }

    /// <summary>
    /// Gets when the run started, by the system clock. A run that is called while another run of the instance is under way starts once that run has
    /// ended.
    /// </summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Gets how long the run's steps in the repository took, by a monotonic clock; <see cref="TimeSpan.Zero"/> if the run made none of them. It does
    /// not include the time that a called run took to open the repository or to take its lock, or that a run waited for the answers of new backup targets
    /// before its steps.
    /// </summary>
    public TimeSpan Duration { get; internal set; }

    /// <summary>
    /// Gets how the run ended.
    /// </summary>
    public FileRepoRunOutcome Outcome { get; internal set; }

    /// <summary>
    /// Gets the cause of the outcome, for an outcome that has one: the failure of <see cref="FileRepoRunOutcome.Failed"/>, of
    /// <see cref="FileRepoRunOutcome.NotSealed"/> and of <see cref="FileRepoRunOutcome.Unavailable"/>, and the failure that a run that ended as
    /// <see cref="FileRepoRunOutcome.OwnershipLost"/> met, if it met one; <see langword="null"/> otherwise.
    /// </summary>
    public Exception? Failure { get; internal set; }

    /// <summary>
    /// Gets the number of runs of the instance in a row, this one included, that did not complete (see <see cref="FileRepoRunOutcome"/>); zero
    /// after a run that completed.
    /// </summary>
    public long ConsecutiveFailures { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether a scheduled run took longer than the interval of the housekeeping schedule, or longer than an hour if the
    /// interval is longer. The run went on to its end all the same. Always <see langword="false"/> for a called run.
    /// </summary>
    public bool Overran { get; internal set; }

    /// <summary>
    /// Gets when the next scheduled run is due, by the system clock, as this run left it; or <see langword="null"/> if no run is due until
    /// something changes: under <see cref="HousekeepingSchedule.Manual"/>, after a run that ended as <see cref="FileRepoRunOutcome.Disposed"/>,
    /// and after one that ended as <see cref="FileRepoRunOutcome.NotOwner"/>, whose run follows the next take of the repository's lock.
    /// </summary>
    /// <remarks>
    /// It is worked out once, when the run ends. What happens afterwards, such as a commit that leaves something for a run, can make a run due
    /// sooner.
    /// </remarks>
    public DateTimeOffset? NextRunDue { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the repository had a backup policy when the run looked.
    /// </summary>
    /// <remarks>
    /// A policy whose removal is not finished still counts as one (see <see cref="FileRepo.RemoveBackupPolicyAsync"/>). The run finishes the removal before it does
    /// anything else, and this is <see langword="false"/> if it could. It is <see langword="true"/> for a run that failed at it, while
    /// <see cref="FileRepo.BackupPolicy"/> is <see langword="null"/>.
    /// </remarks>
    public bool HasBackupPolicy { get; internal set; }

    /// <summary>
    /// Gets or sets what the run's steps did, in detail, or <see langword="null"/> if the run did not get to them.
    /// </summary>
    internal RepoRunStepsResult? Steps { get; set; }

    // Deleted files.

    /// <summary>
    /// Gets the cut-off that the run removed deleted files by: under every setting but <see cref="DeletedFileRemoval.AtCommit"/> it removed the
    /// files whose deletion was recorded before it. <see langword="null"/> if the run had none, and removed no deleted file that readers could still
    /// find.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Times are compared in whole seconds: a deletion that was recorded at any moment of a second counts as recorded at the end of that second. The
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/> setting of the instance gives the cut-off:</para>
    /// <list type="bullet">
    /// <item><see cref="DeletedFileRemoval.After(TimeSpan)"/>: the time of the run less the delay.</item>
    /// <item><see cref="DeletedFileRemoval.OnceBackedUp"/>: the start of the last backup that its callback answered, or the time of the run less
    /// the minimum age if that is earlier; <see langword="null"/> if the callback answered none, failed (see <see cref="RemovalCutoffFailure"/>),
    /// or was not asked because the run had nothing that a cut-off could remove.</item>
    /// <item><see cref="DeletedFileRemoval.Manual"/>: the cut-off that <see cref="FileRepo.RunHousekeepingAsync(DateTimeOffset?, CancellationToken)"/>
    /// gave, or the time of the run if that is earlier; <see langword="null"/> for a call that gave none and for a scheduled run.</item>
    /// <item><see cref="DeletedFileRemoval.AtCommit"/>: the run removes every deleted file it reads, whenever its deletion was recorded, and the
    /// cut-off is given as <see cref="StartedAt"/>. That time stands for "everything" and is not a bound: a deletion that was recorded after it, as
    /// one recorded in the same second or one recorded before the clock was set back, is removed too.</item>
    /// </list>
    /// <para>
    /// While the repository has a backup policy the setting does not count: the run takes every deleted file away from readers, and the cut-off is given as
    /// under <see cref="DeletedFileRemoval.AtCommit"/>.</para>
    /// <para>
    /// It is also <see langword="null"/> when the run stopped before it had worked it out.</para>
    /// </remarks>
    public DateTimeOffset? RemovalCutoff
    {
        get {
            var cutOff = CutOff;

            if (cutOff.IsEverything)
                return StartedAt;

            return cutOff.Instant is { } instant ? new DateTimeOffset(instant, TimeSpan.Zero) : null;
        }
    }

    /// <summary>
    /// Gets the cut-off that the run went by, as the steps know it, or <see cref="RepoRunCutOff.None"/> if it had none or did not get to work it out.
    /// </summary>
    internal RepoRunCutOff CutOff => Steps?.CutOff ?? default;

    /// <summary>
    /// Gets the failure of the callback of <see cref="DeletedFileRemoval.OnceBackedUp"/>, if it threw, or an
    /// <see cref="InvalidOperationException"/> if it answered a time later than the time of the run; <see langword="null"/> otherwise. The run then
    /// had no cut-off, and made its other steps.
    /// </summary>
    public Exception? RemovalCutoffFailure => Steps?.CutOffFailure;

    /// <summary>
    /// Gets the number of deleted files that the run removed from the repository's storage; zero if it removed none.
    /// </summary>
    /// <remarks>
    /// While the repository has a backup policy a run removes none. It takes a deleted file away from readers and keeps it in the repository's storage for the
    /// backup targets. <see cref="FilesReclaimed"/> counts those that were removed once every target had the changes of the run that
    /// reported their deletion.
    /// </remarks>
    public long FilesRemoved => Steps?.FilesRemoved ?? 0;

    /// <summary>
    /// Gets the number of days whose deletions wait in waiting files for the <see cref="FileRepoOptions.DeletedFileRemoval"/> setting to allow
    /// their removal, as the repository holds them once the run is over; zero if none waits. It counts days and not files: a run does not read the
    /// deletions of a day that cannot be due.
    /// </summary>
    public long DeletionDaysWaiting { get; internal set; }

    /// <summary>
    /// Gets the oldest of the days of <see cref="DeletionDaysWaiting"/>, a date in UTC, or <see langword="null"/> if no deletion waits.
    /// </summary>
    public DateOnly? OldestDeletionDayWaiting { get; internal set; }

    /// <summary>
    /// Gets the number of deleted files that are stuck: the repository could not remove them because something holds them open. No reader finds a
    /// stuck file, and a later run removes it once nothing holds it. Zero if none is stuck.
    /// </summary>
    /// <remarks>
    /// It is the number that the last run that went through all of its deletions found, which is this run or an earlier one.
    /// </remarks>
    public long StuckFileCount { get; internal set; }

    /// <summary>
    /// Gets the number of runs in a row that each went through all of their deletions and found the oldest stuck file stuck, the last of them
    /// included; zero if no file is stuck.
    /// </summary>
    /// <remarks>
    /// The count is kept in memory from the moment the instance was created, and starts again with a new instance. A file that a run did not find
    /// stuck, because it was not looked at, is counted again from the next run that finds it stuck.
    /// </remarks>
    public long OldestStuckRuns { get; internal set; }

    // Indeterminate files.

    /// <summary>
    /// Gets the number of lost files in the repository's journal; zero if there is none, or if the instance has not counted them.
    /// </summary>
    /// <remarks>
    /// It is not a count of unresolved files: a lost file can list files that have gone since. A transaction that has just become lost is counted
    /// once a run has written its lost file. It is this run's count, if the run made one, and otherwise the last count of the instance, which the
    /// run before it or the start of the instance's session made.
    /// </remarks>
    public long LostFileCount { get; internal set; }

    /// <summary>
    /// Gets how long the oldest lost transaction has been lost, by the time in the name of its lost file and the system clock when
    /// <see cref="LostFileCount"/> was counted, with the time since then added where that count was made before this run; or
    /// <see langword="null"/> if there is no lost file, or the instance has not counted them. Zero if that time is ahead of the system clock.
    /// </summary>
    public TimeSpan? OldestLostFileAge { get; internal set; }

    /// <summary>
    /// Gets why the run resolved no indeterminate file, or <see cref="ResolutionSkipReason.None"/> if it resolved the files of at least one lost
    /// transaction.
    /// </summary>
    public ResolutionSkipReason ResolutionSkipped { get; internal set; }

    /// <summary>
    /// Gets the number of files that the resolver answered <see cref="IndeterminateResolution.Keep"/> for, in the lost transactions that the run
    /// resolved; zero if it resolved none.
    /// </summary>
    public long FilesResolvedKept => Steps?.FilesResolvedKept ?? 0;

    /// <summary>
    /// Gets the number of files that the resolver answered <see cref="IndeterminateResolution.Delete"/> for, in the lost transactions that the run
    /// resolved; zero if it resolved none.
    /// </summary>
    public long FilesResolvedDeleted => Steps?.FilesResolvedDeleted ?? 0;

    /// <summary>
    /// Gets the failure of the resolver in this run, or <see langword="null"/> if it did not fail or was not asked: what it threw, or an
    /// <see cref="InvalidOperationException"/> for an answer that it left unspecified or that is not an answer, or for a block size below one.
    /// </summary>
    public Exception? ResolverFailure => Steps?.ResolverFailure;

    /// <summary>
    /// Gets how long, by a monotonic clock, the oldest open transaction that keeps a lost transaction from being resolved has been open: one that is
    /// still adding a file that the lost transaction lists, so that the resolver is not asked about it yet. <see langword="null"/> if no lost
    /// transaction that had been lost long enough waited on one, or the run did not get to resolving.
    /// </summary>
    public TimeSpan? OldestBlockingTransactionAge => Steps?.OldestBlockingTransactionAge;

    // Transactions.

    /// <summary>
    /// Gets the number of rollbacks that are still unfinished after the run's first step, because a file group could not be removed; zero if none
    /// is. A later run tries them again.
    /// </summary>
    public long RollbacksUnfinished => Steps?.RollbacksUnfinished ?? 0;

    /// <summary>
    /// Gets the number of transactions that the run ended as lost because they had stayed staged for longer than the longest database commit time
    /// (<see cref="FileRepoOptions.MaxDatabaseCommitTime"/>); zero if it ended none.
    /// </summary>
    public long TransactionsEndedAsLost => Steps?.EndedOverAge ?? 0;

    /// <summary>
    /// Gets the number of transactions that the run rolled back because they were not staged and had been idle for longer than the longest idle time
    /// (<see cref="FileRepoOptions.MaxTransactionIdleTime"/>); zero if it rolled back none. A number that keeps coming back means that the application
    /// begins transactions which it never ends. A transaction through which nothing was added or deleted since it began, or since its last commit, held
    /// nothing in the repository and is not counted.
    /// </summary>
    public long TransactionsRolledBackAsIdle => Steps?.RolledBackAsIdle ?? 0;

    /// <summary>
    /// Gets the number of times that the classifier of database commit failures (<see cref="FileRepoOptions.IsDefiniteDatabaseCommitFailure"/>)
    /// threw instead of answering since the previous result of the instance was made; zero if it did not.
    /// </summary>
    public long ClassifierFailureCount { get; internal set; }

    /// <summary>
    /// Gets the last exception that the classifier of database commit failures threw since the previous result of the instance was made, or
    /// <see langword="null"/> if it threw none.
    /// </summary>
    public Exception? LastClassifierFailure { get; internal set; }

    /// <summary>
    /// Gets the number of commits that the repository could not record after their database commit had returned, since the previous result of the
    /// instance was made; zero if there was none. The repository's <see cref="FileRepo.TransactionCompletionFailed"/> event reported each. Each such
    /// transaction stays lost until the resolver has decided about its files.
    /// </summary>
    public long LateCommitsFailed { get; internal set; }

    /// <summary>
    /// Gets the number of lost files that the run found damaged; zero if it found none. No line of such a file is acted on as it stands: it stays,
    /// and its transaction is resolved by its well-formed lines; or the run deletes it, if the transaction has committed and the journal still has lines of
    /// it. The repository reports each through its <see cref="FileRepo.CorruptionDetected"/>
    /// event.
    /// </summary>
    public long DamagedLostFiles => Steps?.DamagedLostFiles ?? 0;

    /// <summary>
    /// Gets the number of lost files that the run had to read and could not, because of an input or output error; zero if there was none. They are
    /// left as they are, and the next run reads them again. They are not reported as damage.
    /// </summary>
    public long UnreadableLostFiles => Steps?.UnreadableLostFiles ?? 0;

    /// <summary>
    /// Gets the number of waiting files that were due and that the run found damaged; zero if it found none. None of their deletions was carried
    /// out as it stands: the files that their well-formed lines name were made indeterminate, as a new lost transaction. The repository reports
    /// each through its <see cref="FileRepo.CorruptionDetected"/> event.
    /// </summary>
    public long DamagedWaitingFiles => Steps?.DamagedWaitingFiles ?? 0;

    /// <summary>
    /// Gets the number of waiting files that were due and that the run could not read, because of an input or output error; zero if there was
    /// none. They are left as they are, and the next run reads them again. They are not reported as damage.
    /// </summary>
    public long UnreadableWaitingFiles => Steps?.UnreadableWaitingFiles ?? 0;

    /// <summary>
    /// Gets the path of the first lost file or waiting file that the run had to read and could not (see <see cref="UnreadableLostFiles"/> and
    /// <see cref="UnreadableWaitingFiles"/>), relative to the base directory of the repository and with <c>/</c> as the separator, such as
    /// <c>journal/lost/0123456789abcdef.20261111T020004Z.lost</c>; <see langword="null"/> if there was none. A file that cannot be read is not
    /// reported as damage, so this and <see cref="FirstUnreadableFileFailure"/> are what says which file it is and why. A lost file that stays
    /// unreadable keeps every run from resolving anything (see <see cref="ResolutionSkipReason.LostFileUnreadable"/>).
    /// </summary>
    public string? FirstUnreadableFile => Steps?.FirstUnreadableFile;

    /// <summary>
    /// Gets the failure that kept <see cref="FirstUnreadableFile"/> from being read, or <see langword="null"/> if there was none.
    /// </summary>
    public Exception? FirstUnreadableFileFailure => Steps?.FirstUnreadableFileError;

    /// <summary>
    /// Gets the length, in bytes, of the records of the repository's journal that no run has consumed, once this run is over; or
    /// <see langword="null"/> if the instance has never started a session. Opening the repository, and a run, read all of them, so a large value
    /// makes both take long.
    /// </summary>
    public long? UnconsumedJournalLength { get; internal set; }

    /// <summary>
    /// Gets the path of the file of the repository's journal that the run had to read as its input and could not, relative to the base directory
    /// of the repository and with <c>/</c> as the separator, such as <c>journal/0000000042.log</c>, for a run that ended as
    /// <see cref="FileRepoRunOutcome.Failed"/> because of it; <see langword="null"/> otherwise. Such a run consumed nothing, and the next run reads the
    /// file again.
    /// </summary>
    public string? UnreadableInputFile => Steps?.UnreadableInputFile is { } name ? JournalDirectory.GetRelativePath(name) : null;

    // Backup.
    //
    // SEAM (the plan's 7.8 and 10.5, phase 5): what a trim adds to the status of a target.

    /// <summary>
    /// Gets the number under which the run reported its changes to the backup, or <see langword="null"/> if it reported none: it had nothing to report, or did
    /// not get that far, or the repository has no backup policy. <see cref="FileRepo.WaitForTargetsAsync"/> takes it, to wait until the targets have the
    /// changes.
    /// </summary>
    /// <remarks>
    /// The numbers of a repository rise from run to run, and can have gaps. A run that starts the first full backup of a target has a number even if nothing
    /// has changed, since the backup is as of that number.
    /// </remarks>
    public long? SealedRun => Steps?.Sealed?.Run;

    /// <summary>
    /// Gets why the run reported nothing to the backup although it had something to report, or could not go on with a target, for a run that ended as
    /// <see cref="FileRepoRunOutcome.NotSealed"/>; <see cref="NotSealedReason.None"/> otherwise.
    /// </summary>
    public NotSealedReason NotSealed => Steps?.NotSealed ?? NotSealedReason.None;

    /// <summary>
    /// Gets the status of each target of the backup policy when the run's steps were over, ordered by ID; empty if the repository has no backup policy.
    /// </summary>
    /// <remarks>
    /// The work on the targets goes on after a run, which only starts it, so a target seldom has the changes of the run already.
    /// <see cref="FileRepo.WaitForTargetsAsync"/> waits for them.
    /// </remarks>
    public IReadOnlyList<BackupTargetStatus> Targets { get; internal set; } = [];

    /// <summary>
    /// Gets the number of deleted files that were removed from the repository's storage since the previous result of the instance was made, because every
    /// target of the backup policy had applied the changes of the run that reported their deletion, or had begun its backups after that run; zero if none was.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The backups hold such a file from then on, if it was in the repository while they were made. The exception is a file that no backup can hold, because its
    /// extension cannot be written there: it was left out of every backup and reported as <see cref="RepoCorruptionKind.FileNotBackedUp"/>, and once it is
    /// deleted its only copy is removed like that of any other.</para>
    /// <para>
    /// The work on the targets removes them, which a run only starts and which goes on after it. So the files that a run made it possible to remove are counted
    /// by the result of a later run as a rule.</para>
    /// </remarks>
    public long FilesReclaimed { get; internal set; }

    /// <summary>
    /// Gets what kept the last attempt to remove such files (see <see cref="FilesReclaimed"/>) from removing them all, or <see langword="null"/> if it removed
    /// them or there was none: a file that something holds open, a target that could not be asked whether it still has its backups or does not answer within
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>, targets that were at work for so long that their backups could not be checked together, backups that
    /// something else has had in use for the third run in a row, or a file of the repository's <c>backup/changes/</c> that is damaged, of another history or
    /// lost, whose deleted files are kept, or two targets whose backups are of different histories. A later run tries again.
    /// </summary>
    /// <remarks>
    /// While a target lacks the changes of a run, or is <see cref="BackupTargetState.Stopped"/> or without a complete first backup, nothing is removed on its
    /// account and nothing is reported here: its status in <see cref="Targets"/> says so. The first result after the backup policy was removed names every
    /// file of <c>backup/changes/</c> here that the removal could not use, because it was damaged or is not one of the repository. The deleted files that such a
    /// file alone names are kept for good.
    /// </remarks>
    public Exception? ReclaimFailure { get; internal set; }

    // Handlers.

    /// <summary>
    /// Gets the exceptions that the repository's event handlers threw and that did not come out of a call of the application: those of the
    /// handlers of the events that this run raised once it was over, and those that waited for a result; empty if there were none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What waits for a result.</b> An exception from a handler of an event that an operation of the application raised and that is not that
    /// operation's own, of an event that a dispose raised, of the <see cref="FileRepo.HousekeepingRunCompleted"/> event of a run, and of the call's
    /// own event of a call that failed with an exception of its own. It is listed in the next result to be filled after it was caught, with every
    /// other that waits, so each exception is listed in exactly one result. The reports of two runs can overlap, so the next result to be filled is
    /// not always that of the next run. At most 1,024 exceptions wait; more are dropped, and what waits when the instance is disposed is not listed.
    /// </para>
    /// <para>
    /// <b>When it is filled.</b> After the run has raised the events of what it found and their handlers have returned, and before the
    /// <see cref="FileRepo.HousekeepingRunCompleted"/> event is raised, so an exception from a handler of that event is listed in a later result. The
    /// callers of the run, and the handlers of that event, always get it filled; the repository's last result can be read with it still empty while
    /// those handlers run.</para>
    /// </remarks>
    public IReadOnlyList<Exception> EventHandlerExceptions { get; internal set; } = [];
}
