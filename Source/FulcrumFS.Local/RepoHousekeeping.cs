using System.Buffers;

namespace FulcrumFS;

/// <summary>
/// A point in the steps of a housekeeping run at which a test may observe progress, run something as a concurrent operation would, or throw from
/// <see cref="RepoHousekeeping.StepHook"/> to leave exactly what a crash or a failure at that point leaves. The hook is never set in production
/// use.
/// </summary>
/// <remarks>
/// A step whose name says that something is about to be done is raised with the name of the file concerned, and an <see cref="IOException"/>
/// thrown from the hook is taken for a failure of that one thing. Every other step is raised with <see langword="null"/>.
/// </remarks>
internal enum RepoHousekeepingStep
{
    /// <summary>
    /// The first step, "check and finish", is done, and the working directory has not been cleared yet.
    /// </summary>
    CheckedAndFinished,

    /// <summary>
    /// The working directory has been cleared. Whether the run cuts has not been decided yet.
    /// </summary>
    TempCleared,

    /// <summary>
    /// The second step, resolve, has listed the directory of the lost files, which a run makes only if the instance has a resolver. No lost file
    /// has been renamed or read yet.
    /// </summary>
    LostListed,

    /// <summary>
    /// A lost file whose name is dated ahead of the clock is about to be renamed to the current time.
    /// </summary>
    LostFileRenamingFromAhead,

    /// <summary>
    /// A lost file is about to be opened, to be read into the map of unresolved files: at the second step, or when the map is built again after
    /// the reading of the third.
    /// </summary>
    LostFileMapping,

    /// <summary>
    /// The second step has read every lost file into the map of unresolved files, and has asked the resolver nothing yet.
    /// </summary>
    LostFilesMapped,

    /// <summary>
    /// A lost file that is due and waits for nothing is about to be opened, to be resolved.
    /// </summary>
    LostFileResolving,

    /// <summary>
    /// The answers of the resolution of a lost file have been flushed in their temporary file, if it has any line, and the move that ends the
    /// resolution, together with the deletion of the lost file, is about to be made.
    /// </summary>
    ResolutionMoving,

    /// <summary>
    /// The second step has resolved what it could. Whether the run cuts has not been decided yet.
    /// </summary>
    Resolved,

    /// <summary>
    /// The run has worked out its cut-off and found that it has nothing to consume. It makes no cut and has done no I/O for the journal.
    /// </summary>
    NothingToConsume,

    /// <summary>
    /// The run has worked out its cut-off and found that it has something to consume. Nothing has been listed or created yet.
    /// </summary>
    CutOffWorkedOut,

    /// <summary>
    /// Under a backup policy, a lost file that the second step has not read is about to be opened, to see before the cut that it can be read.
    /// </summary>
    LostFileTesting,

    /// <summary>
    /// Under a backup policy, every lost file could be read, and the staged transactions have not been noted yet.
    /// </summary>
    LostFilesTested,

    /// <summary>
    /// Under a backup policy, the staged transactions have been noted and waited for, and nothing has been created for the cut yet.
    /// </summary>
    StagedAwaited,

    /// <summary>
    /// The journal directory has been listed, the temporary files and what was left over have been removed, and the next segment has not been
    /// created yet.
    /// </summary>
    JournalListed,

    /// <summary>
    /// The next segment has been created and flushed, and the cut has not been made yet.
    /// </summary>
    SegmentCreated,

    /// <summary>
    /// The cut has been made: the new segment is the active one. The flush of the closed segment has not been asked for yet.
    /// </summary>
    Cut,

    /// <summary>
    /// The closed segment has been flushed and its handle closed. Nothing has been read yet.
    /// </summary>
    ClosedSegmentFlushed,

    /// <summary>
    /// A waiting file of a day folder that is dated ahead of the clock is about to be moved to today's folder.
    /// </summary>
    WaitingFileMovingFromAhead,

    /// <summary>
    /// The day folders of the waiting files have been listed, and no file of the input has been read yet.
    /// </summary>
    WaitingListed,

    /// <summary>
    /// The first pass over the input is done: every transaction has its state. Nothing has been written yet.
    /// </summary>
    StatesRead,

    /// <summary>
    /// A lost file of a late commit is about to be opened, to be read as a committed transaction.
    /// </summary>
    LostFileOpening,

    /// <summary>
    /// The second pass over the input is done: the lines of the new carry, the lost files and the waiting files are in temporary files, and
    /// nothing has been acted on or moved into place.
    /// </summary>
    InputRead,

    /// <summary>
    /// The map of unresolved files has been built again, because the run has deletions to carry out, and nothing has been acted on yet.
    /// </summary>
    UnresolvedFilesMapped,

    /// <summary>
    /// A waiting file that is due is about to be opened.
    /// </summary>
    WaitingFileOpening,

    /// <summary>
    /// The deletions have been carried out, and nothing has been consumed yet.
    /// </summary>
    DeletionsCarriedOut,

    /// <summary>
    /// Under a backup policy, the group of a file could not be listed for the report, and is about to be looked at once more. Raised with the GUID of the file.
    /// </summary>
    ReportedGroupNotListed,

    /// <summary>
    /// Under a backup policy, the report has everything that it is made from and can be read, and nothing has taken it yet.
    /// </summary>
    ReportCompleted,

    /// <summary>
    /// Under a backup policy, the temporary file of the change set is about to be created. Raised with its name.
    /// </summary>
    ChangeSetWriting,

    /// <summary>
    /// Under a backup policy, the change set has been written to its temporary file, trailer included, and has not been flushed yet.
    /// </summary>
    ChangeSetWritten,

    /// <summary>
    /// Under a backup policy, the change set has been flushed in its temporary file. Ownership has not been confirmed for its move yet.
    /// </summary>
    ChangeSetFlushed,

    /// <summary>
    /// Under a backup policy, the change set has been moved into place, and its directory has not been flushed yet.
    /// </summary>
    ChangeSetMoved,

    /// <summary>
    /// Under a backup policy, the change set is committed: its directory has been flushed. <c>backup/seq</c> still names the change set before it.
    /// </summary>
    ChangeSetCommitted,

    /// <summary>
    /// Under a backup policy, the new content of <c>backup/seq</c> has been flushed in its temporary file, which has not been moved yet. Raised at each try.
    /// </summary>
    SequenceFileReady,

    /// <summary>
    /// Under a backup policy, <c>backup/seq</c> has been replaced, and its directory has not been flushed yet.
    /// </summary>
    SequenceFileMoved,

    /// <summary>
    /// Under a backup policy, the run has sealed its change set, and nothing has been consumed yet. A run with nothing to report does not raise it.
    /// </summary>
    ReportCommitted,

    /// <summary>
    /// The new carry has been finished and flushed in its temporary file. No lost file or waiting file has been moved into place yet.
    /// </summary>
    CarryWritten,

    /// <summary>
    /// A lost file that the run wrote has been flushed and is about to be moved into place. A failure of the move fails the run.
    /// </summary>
    LostFileMoving,

    /// <summary>
    /// A waiting file that the run wrote has been flushed and is about to be moved into place, after the lost files. A failure of the move
    /// fails the run.
    /// </summary>
    WaitingFileMoving,

    /// <summary>
    /// The lost files and the waiting files that the run wrote have been flushed and moved into place. The first of the two ownership checks
    /// of the consume step has not been made yet.
    /// </summary>
    FilesMovedIntoPlace,

    /// <summary>
    /// The ownership check that began after the input was read has confirmed, and the carry has not been moved yet.
    /// </summary>
    OwnershipConfirmedBeforeCarry,

    /// <summary>
    /// The carry is in place, and what belongs to that in memory has been changed. The second ownership check has not been made yet, and
    /// nothing has been deleted.
    /// </summary>
    CarryMoved,

    /// <summary>
    /// The ownership check that began after the move of the carry has confirmed, and nothing has been deleted yet.
    /// </summary>
    OwnershipConfirmedAfterCarry,

    /// <summary>
    /// The input has been deleted: the old carry and the segments that were read. No waiting file or lost file has been deleted yet.
    /// </summary>
    InputDeleted,

    /// <summary>
    /// A waiting file that was carried out is about to be deleted.
    /// </summary>
    WaitingFileDeleting,

    /// <summary>
    /// A lost file of a late commit is about to be deleted.
    /// </summary>
    LostFileDeleting,

    /// <summary>
    /// A lost file that an earlier run of the session resolved and could not delete is about to be deleted, in the second step.
    /// </summary>
    ResolvedLostFileDeleting,

    /// <summary>
    /// The waiting files that were carried out and the lost files of late commits have been deleted, and no day folder has been removed yet.
    /// </summary>
    FilesDeleted,

    /// <summary>
    /// A lost file that the run reported to the backup is about to be renamed to <c>.reported</c>.
    /// </summary>
    LostFileRenamingToReported,

    /// <summary>
    /// A lost file that the deletion step flagged, and whose files have all gone, is about to be deleted. The day folders that the consume step
    /// emptied have been removed.
    /// </summary>
    FlaggedLostFileDeleting,

    /// <summary>
    /// The consume step is done.
    /// </summary>
    Consumed,

    /// <summary>
    /// The touches have been listed: in a run that cuts after the flush of the closed segment and before the waiting files are listed, and in a run
    /// that makes no cut at the start of step 7. Nothing has been tidied yet. A run under a backup policy raises it once before it decides whether it
    /// cuts as well, and lists them no second time if it does not cut.
    /// </summary>
    TouchesListed,

    /// <summary>
    /// The group of a touched file is about to be tidied, under the file's lock. Raised with the file ID. An <see cref="IOException"/> thrown from
    /// the hook is taken for a group that could not be looked at.
    /// </summary>
    TouchedGroupTidying,

    /// <summary>
    /// A listed touch is about to be removed. Raised with its name.
    /// </summary>
    TouchRemoving,

    /// <summary>
    /// Step 7 is done: every touched group of the listing has been dealt with.
    /// </summary>
    TouchedGroupsTidied,
}

/// <summary>
/// The steps of a housekeeping run in a format version 3 repository: the first step, the resolution of the lost files, the cut and the reading, the
/// deletions, the report under a backup policy, the consume step and the touched groups (the plan's 7.1, steps 1 to 7, with 5.6 and 7.2 to 7.5).
/// </summary>
/// <remarks>
/// <para>
/// <b>What a run does,</b> in the order of the plan. A run that is interrupted anywhere is followed by a run, or by a session start and a run,
/// that reads the same input and does the same work again, and the result is the same as if it had not been interrupted.</para>
/// <list type="number">
/// <item><b>Check and finish.</b> Ownership is confirmed. The transactions that have been staged for longer than the longest database commit
/// are ended as lost, those that have been idle for longer than the longest idle time are rolled back, the rollbacks that are unfinished in
/// memory are finished, and the working directory is cleared of what this instance has not reserved.</item>
/// <item><b>Resolve,</b> if the instance has a resolver (see <see cref="IIndeterminateFileResolver"/> and <c>ResolveAsync</c>). The
/// lost files that are old enough are resolved, each as a whole or not at all, unless a file that one lists can still come to be referenced.
/// The answers of a resolution become a waiting file, which the same run finds below.</item>
/// <item><b>The cut-off</b> is worked out here, after the two steps that can append lines and before the cut, from the removal rule of the
/// instance (see <see cref="DeletedFileRemoval"/> and <c>WorkOutCutOffAsync</c>). Under the rule for an external backup its callback is asked here,
/// at most once, and only if the journal holds something that a cut-off could release.</item>
/// <item><b>Whether the run cuts</b> is decided here too, from that cut-off. The run has something to consume when the active segment holds a line,
/// when the carry holds a line it can act on, or when a waiting file is due by that cut-off and the day folders that the journal holds in memory.
/// Under a backup policy it also cuts to report what is not in the journal: a touch that names a variant, for which it lists the touches first, a
/// target whose base it starts, or a lost file that no run is known to have reported, for which the lost files are listed once in a session. Otherwise it makes no cut and does no I/O for the journal.</item>
/// <item><b>Cut and read.</b> The journal directory is listed, and the temporary files and what is left over are removed. The next segment is
/// created outside the journal lock and made the active one in the hold of the cut, which also notes the transactions that are unfinished in
/// memory. The writer flushes the closed segment. The day folders of the waiting files are listed. The input, which is the carry that counts
/// and every segment that the cut closed, is read twice: the first pass gives each transaction its state, and the second streams the lines and
/// writes the new carry, the lost files and the waiting files to temporary files. Nothing is acted on before the reading has finished. If the
/// run has deletions to carry out, the map of unresolved files is built again, from the lost files in place and those that it wrote.</item>
/// <item><b>Deletions.</b> The deletions of the input that the cut-off releases, the <c>P</c> lines of the carry and the lines of the waiting
/// files that are due are carried out (see <see cref="RepoDeletions"/>). One that is not finished becomes a <c>P</c> line of the new carry.
/// A deletion that is carried out flags the lost files that list its file.</item>
/// <item><b>Report,</b> under a backup policy only (see <c>CommitReport</c> and <c>Seal</c>): what the run read is sealed as a change set, if there is
/// anything to report or the run starts the base of a target. If the change set is not committed the run stops here, and has consumed nothing.</item>
/// <item><b>Consume,</b> in the plan's order: the carry is finished and flushed; the lost files and waiting files are flushed and moved into
/// place; ownership is confirmed; the carry is moved into place; ownership is confirmed again; and then the input, the waiting files that
/// were carried out and the lost files of late commits are deleted, and last the flagged lost files whose files have all gone.</item>
/// <item><b>Touched groups</b> (the plan's 7.5). The touches are listed with the waiting files in the third step, and in a run that makes no cut
/// at the start of this step; a touch written after the listing is for the next run. A touch on a group that the deletion step left stuck or
/// retained is removed there. For each other file with touches the group is tidied under the file's lock alone (see <see cref="RepoGroupTidy"/>),
/// the listed touches are removed, and a group that keeps a leftover gets the touch of the group, so that the next run tidies it again. A run
/// that listed no touch makes no check of ownership before this step, since it does nothing by path in it.</item>
/// <item><b>The targets,</b> under a backup policy only (see <c>StartTargetWorkAsync</c>): the work on them is started and not waited for. It goes on after
/// the run (see <see cref="RepoBackupTargets"/>). Without a policy only the chains that a detach could not close are tried again.</item>
/// </list>
/// <para>
/// <b>Before all of it, a detach of the backup policy that was interrupted is finished</b> (see <see cref="RepoOwner.IsDetaching"/>), and the run goes on without a
/// policy.</para>
/// <para>
/// <b>What a run does with a transaction of its input</b> is decided from the transaction's state lines, by the table of the plan's 7.1 (see
/// <c>PlanTransactions</c>): a transaction that was unfinished in memory at the cut is copied into the new carry as it is, and for every other
/// its lines decide.</para>
/// <para>
/// <b>The entry.</b> The steps are made inside one entry of the owner (<see cref="RepoOwner.TryEnterRun"/>), of which there is one at a time, and
/// nothing in them asks for the repository lock: a take that starts a session waits for the run to return. A called run makes its take before
/// it calls <see cref="RunStepsAsync(RepoRunCutOff?, CancellationToken)"/>; a scheduled one calls it without, and does not start if the lock is
/// not held.</para>
/// <para>
/// <b>The contract</b> of a run is built over the steps (the plan's 7.8): a called run (<see cref="RunAsync(RepoRunCutOff?, CancellationToken)"/>)
/// and a scheduled one (<see cref="TryRunScheduledAsync"/>) take turns, a call joins a waiting call with the same cut-off, a run is cancelled only
/// when no caller is left, every run that started has a result (<see cref="FileRepoRunResult"/>), which is kept as the last run
/// (<see cref="LastRun"/>) and handed to the event that reports it (<see cref="RepoEvents.HousekeepingRunCompleted"/>).
/// <see cref="RunStepsAsync(RepoRunCutOff?, CancellationToken)"/> is the steps alone, without turns or a result of the run, for what tests the
/// steps.</para>
/// <para>
/// <b>Ownership, and acting by path.</b> Nothing stops an instance that has lost the repository lock without knowing it except a check that is
/// written down, so each place here that creates, moves or removes something by path says which check covers it. A check belongs to the
/// session that the run began in: it is made against the hold of the lock that the session was started under. The run confirms ownership at
/// its start and before each step with a check that begins then, and inside its long steps before each group and each file unless the last
/// confirmation is younger than <see cref="RepoHousekeepingOptions.OwnershipRecheckInterval"/>. The two checks of the consume step are what
/// the guarantee rests on, and are never answered from an earlier confirmation. A check that fails ends the session and the run
/// (<see cref="RepoRunStepsOutcome.OwnershipLost"/>): the run changes nothing more and takes nothing back.</para>
/// <para>
/// <b>Faults get the simplest handling that is correct.</b> A file of the input that cannot be read, a carry, a lost file or a waiting file
/// that cannot be written, and a segment that cannot be created end the run as <see cref="RepoRunStepsOutcome.Failed"/>, before its carry is
/// in place: it has consumed nothing, and the next run does the same work again. Nothing is tried again inside a run. Damage in the input ends
/// the session, and the next session start makes every unfinished transaction lost. What is tolerant is what has content: a group that cannot
/// be moved, and a waiting file or a lost file that something holds or that cannot be read, is left for the next run and counted. A lost file or a
/// waiting file that holds damage is reported to the owner as well, which queues the report for an operation to raise (see
/// <see cref="RepoOwnerNotice"/>): a file that cannot be read for an input or output error is not damage, and only the result counts it.</para>
/// <para>
/// <b>Under a backup policy</b> a run of an instance that has no backup services makes the first two steps and stops
/// (<see cref="RepoRunStepsOutcome.BackupNotConfigured"/>): it makes no cut, so nothing is consumed that was not reported, and nothing piles up but the
/// active segment and the waiting files of its resolutions. Any other run differs from the steps above in this: every deletion is released, whatever the
/// removal rule says; before its cut it sees that every lost file can be read, and notes the staged transactions and waits for them for a few seconds; the
/// cut marks those that are still staged; a deletion that is reported is finished once its group is in the retained directory, where the group stays, and
/// is a <c>Q</c> line of the carry while the group is stuck; and the touches go only after the report. See <c>RepoHousekeeping.Report.cs</c> and
/// <c>RepoHousekeeping.Seal.cs</c>.</para>
/// <para>
/// <b>Memory.</b> The input is read as a stream, twice, through one buffer of a fixed size. What grows is one small entry for each transaction
/// of the input, not one for each line. The deletions that are released, the lines of the lost files and those of the waiting files are held
/// up to a fixed number and then written out, and a waiting file is read through a buffer of a fixed size. A resolution holds one block of the
/// resolver's files and its answers. What grows with the lost files is the map of unresolved files, which holds one small entry for each line
/// of a lost file, and is built only by a run that has a lost file due or a deletion to carry out, or that reports. A run that reports also holds one
/// entry for each file that a transaction which no run has reported was adding at the cut, or adds after it, and one for each deletion whose group is
/// stuck, of which there are few: something holds each open. It sorts its report in pieces on disk (see <see cref="RepoReport"/>).</para>
/// <para>
/// <b>What it remembers between runs:</b> the waiting files, and the lost files of late commits, that a run of this session acted on while its
/// carry came into place and that were not deleted. Their lines that are not finished are in the carry, so the next run does not read them
/// again and only tries the deletion again. It is memory of what is on disk, so it is dropped when the instance starts a new session; a file
/// that is carried out once more after a restart finds its groups gone.</para>
/// <para>
/// One run is inside its steps at a time, which the entry sees to, so the type keeps the working state of the run in its fields. The calls of
/// the contract may be made from any thread at any time; nothing else of the type is thread-safe.</para>
/// </remarks>
internal sealed partial class RepoHousekeeping : IRepoActedOnFiles
{
    // The most files whose carried deletion is remembered in a run, so that a second deletion of the same file is not acted on and not written
    // again. A file gets a second line when a waiting file is carried out once more, or when an interrupted run filed its deletions and the
    // next run files them again. Past this number, lines are carried as they come: a second line of a file is harmless.
    private const int MaxDistinctCarriedFiles = 4096;

    // The most files that are remembered as acted on and not deleted. A file past this number is read again by the next run.
    private const int MaxFilesLeftAfterActing = 4096;

    // How often a name that is taken is given the next second before the run gives up.
    private const int MaxNameAttempts = 1000;

    // The most stuck groups whose first run is remembered. Past this number a group that is found stuck is counted and not remembered: the
    // groups that were found first are kept, and the oldest of them is what the result reports.
    private const int MaxRememberedStuckGroups = 4096;

    private readonly RepoOwner _owner;
    private readonly TimeProvider _time;
    private readonly DeletedFileRemoval _removalRule;
    private readonly RepoHousekeepingOptions _options;
    private readonly JournalDirectory _directory;
    private readonly JournalEngine _journal;
    private readonly RepoTransactionFactory? _transactions;
    private readonly IIndeterminateFileResolver? _resolver;

    // The waiting files and the lost files of late commits that a run of this session acted on and did not delete, and the session they were
    // remembered in. Every line of such a file that is not finished is in a carry that was in place before the deletion was tried.
    private readonly HashSet<JournalWaitingFileName> _waitingLeftAfterActing = [];
    private readonly HashSet<JournalLostFileName> _lostLeftAfterActing = [];
    private JournalSession? _memorySession;

    // The groups that are stuck, as the last run that went through all of its deletions found them, each with the number of the first run of
    // the row of such runs that each found it stuck. Without a policy no line numbers the runs, so the count is kept in memory from the moment
    // the instance was made, across its sessions (the plan's 7.3). The groups that a run finds stuck are gathered in _stuckFound.
    private Dictionary<Guid, int> _stuckSince = [];
    private Dictionary<Guid, int> _stuckNext = [];
    private readonly HashSet<Guid> _stuckFound = [];
    private int _deletionRuns;
    private int _oldestStuckSince;
    private long _stuckGroups;

    // The working state of the run that is inside its steps. The cut-off is the one that the caller gave, which only the manual rule takes, until
    // the run has worked out its own.
    private RepoRunStepsResult _result = null!;
    private RepoRun _run = null!;
    private RepoRunCutOff? _givenCutOff;
    private RepoRunCutOff _cutOff;
    private CancellationToken _cancellationToken;
    private CancellationToken _callerToken;
    private JournalSession _session = null!;
    private DateTime _utcNow;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoHousekeeping"/> class over an owner.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="timeProvider">The source of the system time, which names lost files, says which day is today and gives the cut-off of a
    /// removal rule that goes by the time, and of the monotonic time, which measures the age of a confirmation. It is the one the owner was
    /// given.</param>
    /// <param name="options">The settings, or <see langword="null"/> for the defaults.</param>
    /// <param name="transactions">What begins the transactions of the owner, whose count of failures of the classifier each result reports from;
    /// <see langword="null"/> if the results report none.</param>
    /// <param name="scheduler">The scheduler that makes the scheduled runs, which must be on <paramref name="timeProvider"/>, or
    /// <see langword="null"/> for the one of the process on the system clock, or one of the instance's own on another clock. Not used under the
    /// manual schedule.</param>
    /// <remarks>
    /// <para>
    /// The removal rule, which gives every run its cut-off, is the owner's (<see cref="RepoOwner.RemovalRule"/>): it is a setting of the instance
    /// rather than of its housekeeping, which the commit reads as well for the removal at commit. So are the resolver of indeterminate files
    /// (<see cref="RepoOwner.IndeterminateFileResolver"/>), which the warning of a session start names before any run is made, and the
    /// schedule (<see cref="RepoOwner.Schedule"/>).</para>
    /// <para>
    /// Construction does no I/O and makes nothing due: an instance that is never opened is never run. One that the owner has opened already is
    /// scheduled as its session start makes it.</para>
    /// </remarks>
    public RepoHousekeeping(
        RepoOwner owner,
        TimeProvider timeProvider,
        RepoHousekeepingOptions? options = null,
        RepoTransactionFactory? transactions = null,
        RepoHousekeepingScheduler? scheduler = null)
    {
        options ??= new RepoHousekeepingOptions();
        options.Validate();

        _owner = owner;
        _time = timeProvider;
        _removalRule = owner.RemovalRule;
        _options = options;
        _directory = owner.Layout.Journal;
        _journal = owner.Journal;
        _transactions = transactions;
        _resolver = owner.IndeterminateFileResolver;
        _schedule = owner.Schedule;

        Deletions = new RepoDeletions(owner);
        owner.ActedOnFiles = this;

        if (!_schedule.IsManual)
        {
            _entry = GetScheduler(timeProvider, scheduler).Register(this);
            owner.StagingNoted += OnStagingNoted;
        }

        owner.RunDueNoted += OnRunDueNoted;

        if (owner.IsLockHeld && owner.LastSessionStart is { } sessionStart)
            OnRunDueNoted(sessionStart.LeftUnfinishedWork ? RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork : RepoRunDue.SessionStarted);
    }

    /// <summary>
    /// Gets a value indicating whether the instance has a resolver of indeterminate files, without which its runs resolve no lost file.
    /// </summary>
    public bool HasResolver => _resolver is not null;

    /// <summary>
    /// Gets the deletion step that the run makes for each deletion (the plan's 7.3).
    /// </summary>
    public RepoDeletions Deletions { get; }

    /// <summary>
    /// Gets the removal rule of the instance, which gives every run its cut-off (the plan's 7.4).
    /// </summary>
    public DeletedFileRemoval RemovalRule => _removalRule;

    /// <summary>
    /// Gets the number of waiting files and lost files that are remembered as acted on and not deleted, which the next run does not read again.
    /// </summary>
    internal int FilesLeftAfterActing => _waitingLeftAfterActing.Count + _lostLeftAfterActing.Count;

    bool IRepoActedOnFiles.IsActedOn(JournalWaitingFileName name) => _waitingLeftAfterActing.Contains(name);

    bool IRepoActedOnFiles.IsActedOn(JournalLostFileName name) => _lostLeftAfterActing.Contains(name) || _lostResolvedNotDeleted.Contains(name);

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoHousekeepingStep"/> with the name of the file concerned, or
    /// <see langword="null"/> where the step is not about one file. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<RepoHousekeepingStep, string?>? StepHook { get; set; }

    /// <summary>
    /// Makes the steps of a housekeeping run in the repository, inside one entry of the owner, with the cut-off that the removal rule gives.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the run for its caller.</param>
    /// <returns>What the run did and how it ended.</returns>
    /// <remarks>
    /// See <see cref="RunStepsAsync(RepoRunCutOff?, CancellationToken)"/>, which this is with no cut-off given.
    /// </remarks>
    public ValueTask<RepoRunStepsResult> RunStepsAsync(CancellationToken cancellationToken = default) => RunStepsAsync(null, cancellationToken);

    /// <summary>
    /// Makes the steps of a housekeeping run in the repository, inside one entry of the owner.
    /// </summary>
    /// <param name="cutOff">The cut-off that the caller gives the run, which says which deletions are due, or <see langword="null"/> if it gives
    /// none and the removal rule gives the run its cut-off. Only the manual rule takes one: <see cref="RepoRunCutOff.None"/> releases no
    /// deletion, and the run then does everything else, and an instant later than now is taken as now.</param>
    /// <param name="cancellationToken">A token that cancels the run for its caller. The run is also cancelled, without it, when its session
    /// ends, when a session start begins and when the instance is disposed.</param>
    /// <returns>What the run did and how it ended. A run that could not enter, because the instance does not hold the lock, another run is inside
    /// its steps or the instance is disposed, says so and has done nothing.</returns>
    /// <remarks>
    /// <para>
    /// The call never takes the repository lock and must not be made from inside a run. Nothing is thrown for a repository that cannot be
    /// reached, for an ownership that is lost or for a cancellation: each is an outcome. A failure of the file system that the run cannot go on
    /// from ends it as <see cref="RepoRunStepsOutcome.Failed"/>, with nothing consumed unless its carry was in place already, in which case
    /// what is left is what any interruption at that point leaves.</para>
    /// <para>
    /// <b>How it ends when its session ends</b> (the plan's 7.8): as <see cref="RepoRunStepsOutcome.OwnershipLost"/> when an ownership check
    /// failed, its own or another operation's, and as <see cref="RepoRunStepsOutcome.Failed"/> when an append or a flush failed or the run
    /// found damage in its input.</para>
    /// <para>
    /// The run has returned, as far as a session start and a dispose of the owner are concerned, when this call has completed.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A cut-off is given and the removal rule is not the manual one.</exception>
    public ValueTask<RepoRunStepsResult> RunStepsAsync(RepoRunCutOff? cutOff, CancellationToken cancellationToken = default)
    {
        return RunStepsAsync(cutOff, [], cancellationToken);
    }

    /// <summary>
    /// Makes the steps of a housekeeping run in the repository, inside one entry of the owner, with what the backup targets that have no chain answered to the
    /// question for their highest numbers.
    /// </summary>
    /// <param name="cutOff">The cut-off that the caller gives the run, or <see langword="null"/>.</param>
    /// <param name="highestRuns">The answers of the targets, which the caller asked before this, since nothing inside the steps calls a target (see
    /// <see cref="RepoBackupTargets.AskHighestRunsAsync"/>). The run starts the base of each target that answered and still has no chain, and seals its change
    /// set under a number above every answer.</param>
    /// <param name="cancellationToken">A token that cancels the run for its caller.</param>
    /// <returns>What the run did and how it ended.</returns>
    /// <inheritdoc cref="RunStepsAsync(RepoRunCutOff?, CancellationToken)" path="/remarks|/exception"/>
    public async ValueTask<RepoRunStepsResult> RunStepsAsync(
        RepoRunCutOff? cutOff, IReadOnlyList<BackupTargetHighestRun> highestRuns, CancellationToken cancellationToken)
    {
        ThrowIfCutOffIsRefused(cutOff);

        var entry = _owner.TryEnterRun(out var run);

        if (run is null)
        {
            return new(entry switch
            {
                RepoRunEntry.NotOwner => RepoRunStepsOutcome.NotOwner,
                RepoRunEntry.RunInProgress => RepoRunStepsOutcome.RunInProgress,
                _ => RepoRunStepsOutcome.Disposed,
            });
        }

        var result = new RepoRunStepsResult(RepoRunStepsOutcome.Completed)
        {
            HasEntered = true,
            ResolutionSkipped = _resolver is null ? ResolutionSkipReason.NoResolver : ResolutionSkipReason.NotReached,
        };

        // The run observes its caller's token together with the one of its entry.
        var linked = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.CancellationToken) : null;
        var token = linked?.Token ?? run.CancellationToken;
        JournalSession? session = null;

        try
        {
            // The session that the hold of the entry was started under. Every check of the run is made against it.
            session = _owner.JournalSession;

            // The hold was given up between the entry and this look: the run has nothing to make its checks against, and does not start.
            if (session is null)
            {
                result.Outcome = RepoRunStepsOutcome.NotOwner;
                return result;
            }

            _result = result;
            _run = run;
            _givenCutOff = cutOff;
            _highestRuns = highestRuns;
            _cancellationToken = token;
            _callerToken = cancellationToken;
            _session = session;

            OnStepsEntered();
            result.Outcome = await RunEnteredAsync().ConfigureAwait(false);

            // The time of the last completed run is recorded by every run that made its steps (the plan's 7.7), still inside them.
            if (result.MadeItsSteps)
                RecordLastRun();

            if (result.Outcome is not RepoRunStepsOutcome.Completed)
                AbandonTemporaryFiles();
            else if (result.HasBackupPolicy)
                result.Outcome = await StartTargetWorkAsync().ConfigureAwait(false);
            else
                _owner.BackupTargets.StartClosingChains();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || run.CancellationToken.IsCancellationRequested)
        {
            // A dispose leaves the lock held until the run has returned, so the instance is asked. A session that has ended says why. Whatever
            // else cancels the entry's token has given the lock up.
            result.Outcome = _owner.IsDisposed
                ? RepoRunStepsOutcome.Disposed
                : session is { IsEnded: true }
                    ? GetEndedOutcome(session, result)
                    : run.CancellationToken.IsCancellationRequested
                        ? RepoRunStepsOutcome.OwnershipLost
                        : RepoRunStepsOutcome.Canceled;

            AbandonTemporaryFiles();
        }
        catch (Exception ex) when (IsFileSystemFailure(ex) || ex is InvalidDataException)
        {
            // A failure of the file system, or damage in a temporary file that the run wrote itself: the run has consumed nothing unless its
            // carry was in place.
            result.Error = ex;

            if (session is { IsEnded: true })
            {
                // The session ended as well, as it does when the volume goes while a health check or another operation looks: the run ends as
                // every run whose session has ended does, and what it could not read says nothing about the file.
                result.Outcome = GetEndedOutcome(session, result);
            }
            else
            {
                // A file of the input that could not be read is named: the session goes on, and the next run reads it again.
                result.Outcome = RepoRunStepsOutcome.Failed;
                result.UnreadableInputFile = _reader?.FailedFile;
            }

            AbandonTemporaryFiles();
        }
        finally
        {
            try
            {
                // A run that resolved something has no reason for resolving nothing, wherever it stopped.
                if (result.LostFilesResolved > 0)
                    result.ResolutionSkipped = ResolutionSkipReason.None;

                // Inside the steps, which a session start waits for, so that the counts of the lost files are noted in the order they were made.
                NoteLostFileCount();

                if (session is not null)
                    OnStepsLeft();

                EndRun();
                linked?.Dispose();
            }
            finally
            {
                // Last, once nothing of the run goes on: a session start and a dispose wait for this, whatever the end of the run threw.
                run.Dispose();
            }
        }

        return result;
    }

    private static bool IsFileSystemFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;

    // How a run ends whose session has ended (the plan's 7.8): as a loss of ownership after a failed check, whoever made it, and as a failure
    // after a failed append, a failed flush or damage.
    private static RepoRunStepsOutcome GetEndedOutcome(JournalSession session, RepoRunStepsResult result)
    {
        if (session.EndReason is JournalSessionEndReason.LockGivenUp)
            return RepoRunStepsOutcome.OwnershipLost;

        result.Error ??= session.EndError ?? new IOException($"The session of the journal ended while the run was inside its steps ({session.EndReason}).");
        return RepoRunStepsOutcome.Failed;
    }

    private async ValueTask<RepoRunStepsOutcome> RunEnteredAsync()
    {
        var result = _result;
        var session = _session;

        // What is remembered of the files on disk is of the session it was remembered in. In a new one, another instance may have owned the
        // repository in between, and every file is read for what it holds.
        if (!ReferenceEquals(_memorySession, session))
        {
            _waitingLeftAfterActing.Clear();
            _lostLeftAfterActing.Clear();
            _lostFlagged.Clear();
            _lostResolverFailed.Clear();
            _lostResolvedNotDeleted.Clear();
            _hasFlaggedEveryLostFile = false;
            ForgetReportedLostFiles();
            ForgetLastSealed();
            _areTemporaryChangeSetsDeleted = false;
            _groupNotListed = null;
            _memorySession = session;
        }

        // Has the reference time source asked if it is time to, as early as the run can, so that its answer is there by the seal. What the look says is not used,
        // and it waits for nothing (see GetRunTimes).
        if (_owner.BackupPolicy is { } policy)
            _owner.LookAtTime(policy);

        // 1. Check and finish. The confirmation at the start of the run, which also precedes the step.
        if (!ConfirmOwnership())
            return GetEndedOutcome(session, result);

        // Before anything else, a detach that was interrupted (the plan's 9.1). The run then goes on in a repository without a policy. A detach that fails ends the
        // run, and the next one goes on with it.
        if (_owner.IsDetaching)
        {
            try
            {
                await _owner.FinishDetachAsync(_cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (_owner.IsDisposed)
            {
                return RepoRunStepsOutcome.Disposed;
            }

            if (session.IsEnded)
                return GetEndedOutcome(session, result);
        }

        result.EndedOverAge = _journal.EndOverAgeStaged();
        result.RolledBackAsIdle = _journal.RollBackIdle();

        // ACTS BY PATH, inside the journal: the groups of the rollbacks that are unfinished in memory are removed, those of the idle transactions that
        // the run has just begun to roll back included. The journal confirms ownership before the first group and again before each further group unless
        // the last confirmation is younger than its recheck interval.
        var check = await _journal.FinishRollbacksAsync(_cancellationToken).ConfigureAwait(false);

        result.RollbacksFinished = check.Finished;
        result.RollbacksUnfinished = check.Unfinished;

        if (!check.IsOwner || session.IsEnded)
            return GetEndedOutcome(session, result);

        StepHook?.Invoke(RepoHousekeepingStep.CheckedAndFinished, null);

        // Every run clears the working directory, inside its steps: after the first step, so that what its rollbacks moved out of the files
        // directory and could not delete goes too.
        if (!ClearTemp())
            return GetEndedOutcome(session, result);

        StepHook?.Invoke(RepoHousekeepingStep.TempCleared, null);

        // Looked at once: a policy is attached and changed only between two runs.
        result.HasBackupPolicy = _owner.HasBackupPolicy;

        if (!result.HasBackupPolicy)
            ForgetReportedLostFiles();

        // 2. Resolve, if the instance has a resolver. It is made here, before the run decides whether it cuts, because a resolution writes a
        //    waiting file, which the same run then finds: the journal holds its day folder in memory from the hold that moves it into place.
        //    Whatever it writes in the journal directory it has moved into place or deleted before the listing of step 3. The resolver is
        //    called through _run.CallOutAsync, as the callback of the removal rule is, so that a housekeeping call made from inside it throws
        //    and a dispose made from inside it returns at once. Under a policy it is made whether or not the run reports: its answers are in a
        //    waiting file, which waits for the run that does.
        if (!await ResolveAsync().ConfigureAwait(false))
            return GetEndedOutcome(session, result);

        // An instance without backup services does not go on under a policy, and makes no cut: the cut would mark staged transactions, the deletion step
        // would take files away from readers, and the segment that the cut closed would stay under a carry that is never put in place, one more for every
        // run.
        if (result.HasBackupPolicy && _owner.BackupServices is null)
            return RepoRunStepsOutcome.BackupNotConfigured;

        // The cut-off is worked out here, after the two steps that can append lines and before the cut (the plan's 7.1 and 7.4, decision 127),
        // from what the journal holds in memory: whether the callback of the rule for an external backup is asked, and whether the run cuts, are
        // decided from it without a look at the disk. It also takes the time of the run.
        _heldDays.Clear();
        var work = _journal.GetRunWork(_heldDays);

        await WorkOutCutOffAsync(work).ConfigureAwait(false);

        // The callback of the removal rule is the one long wait before this, and a dispose can be made from inside it.
        ThrowIfCanceled();

        // Under a policy a run also cuts for what it has to report that is not in the journal, so that no touch which names a variant is removed without
        // having been reported.
        if (result.HasBackupPolicy)
        {
            ListTouches();
            _basesStarted.AddRange(_owner.BackupTargets.GetBasesToStart(_highestRuns));
        }

        if (!HasSomethingToConsume(work) && !HasSomethingElseToReport())
        {
            StepHook?.Invoke(RepoHousekeepingStep.NothingToConsume, null);

            // A group that is stuck leaves a line in the carry that every run acts on, and the carry holds none. So no group is stuck: those
            // that were remembered have gone, which another instance does while it owns the repository between two sessions of this one.
            ForgetStuckGroups();

            // The lost files that an earlier run of the session flagged and could not look at or delete, or was interrupted before: they wait
            // for no cut. Deleting one acts by path, so it follows a check of its own.
            if (_lostFlagged.Count > 0 && (!ConfirmOwnership() || !DeleteFlaggedLostFiles()))
                return GetEndedOutcome(session, result);

            // The same for the lost files that a change set has reported and that are still to be renamed.
            if (!RenameLostFilesLeft())
                return GetEndedOutcome(session, result);

            // 7. Touched groups, which a run that makes no cut tidies too. It lists the touches here, or has listed them already, and then none of them names a
            //    variant but those of files that a transaction which no run has reported is adding, which are reported as a whole once it has finished.
            if (!result.HasBackupPolicy)
                ListTouches();

            if (!await TidyTouchedGroupsAsync().ConfigureAwait(false) || !await CatchUpSequenceFileAsync().ConfigureAwait(false))
                return GetEndedOutcome(session, result);

            return RepoRunStepsOutcome.Completed;
        }

        StepHook?.Invoke(RepoHousekeepingStep.CutOffWorkedOut, null);

        // 3. Cut and read.
        if (!ConfirmOwnership())
            return GetEndedOutcome(session, result);

        if (result.HasBackupPolicy && await PrepareReportAsync().ConfigureAwait(false) is { } unprepared)
            return unprepared;

        if (await CutAndReadAsync().ConfigureAwait(false) is { } stopped)
            return stopped;

        // 3.6. The map of unresolved files, if there are deletions to carry out or the run reports. Nothing has been acted on yet.
        if (!MapLostFilesAgain())
            return StopForLostFile();

        // 4. Deletions.
        if (!ConfirmOwnership())
            return GetEndedOutcome(session, result);

        if (!await CarryOutDeletionsAsync().ConfigureAwait(false))
            return GetEndedOutcome(session, result);

        NoteStuckGroups();
        StepHook?.Invoke(RepoHousekeepingStep.DeletionsCarriedOut, null);

        // 5. Report. If the lines are not committed the run stops, and nothing below happens.
        if (result.HasBackupPolicy)
        {
            if (!ConfirmOwnership())
                return GetEndedOutcome(session, result);

            if (await CommitReportAsync().ConfigureAwait(false) is { } notSealed)
                return notSealed;
        }

        // 6. Consume.
        if (!ConfirmOwnership())
            return GetEndedOutcome(session, result);

        if (!Consume())
            return GetEndedOutcome(session, result);

        // Last in the consume step, after its second check: the flagged lost files whose files have all gone.
        if (!DeleteFlaggedLostFiles())
            return GetEndedOutcome(session, result);

        StepHook?.Invoke(RepoHousekeepingStep.Consumed, null);

        // 7. Touched groups, from the listing of the third step.
        if (!await TidyTouchedGroupsAsync().ConfigureAwait(false) || !await CatchUpSequenceFileAsync().ConfigureAwait(false))
            return GetEndedOutcome(session, result);

        return RepoRunStepsOutcome.Completed;
    }

    // A check of ownership that begins now, whatever the age of the last: at the start of the run, before each step, and twice in the consume
    // step. It is made against the hold that the run's session was started under, and one that fails ends that session.
    private bool ConfirmOwnership()
    {
        ThrowIfCanceled();
        return _session.ConfirmOwnership();
    }

    // Inside a long step, before each group and each file: the cancellation, and a check of ownership if the last confirmation is too old.
    // While the last confirmation stands this does no I/O and allocates nothing. The instance has the hold of the run's session or none: a
    // take that would give it another waits for the run to return.
    private bool ConfirmOwnershipWhenDue()
    {
        ThrowIfCanceled();
        return !_session.IsEnded && _owner.ConfirmOwnership(_options.OwnershipRecheckInterval) && !_session.IsEnded;
    }

    // The cancellation, as the run looks at it between two steps and inside the long ones. The caller's own token and the token of the entry
    // are looked at as well as the one that links them: a token that is cancelled without waiting for its callbacks is cancelled at once, and
    // the linked one only when a thread of the pool has run the callback that links them. So a run whose last caller has left, or whose
    // instance is disposed, sees that at its next look.
    private void ThrowIfCanceled()
    {
        _callerToken.ThrowIfCancellationRequested();
        _run.CancellationToken.ThrowIfCancellationRequested();
        _cancellationToken.ThrowIfCancellationRequested();
    }

    // Clears the working directory of what this instance has not reserved. Returns false if a check of ownership failed.
    //
    // ACTS BY PATH: entries of the working directory are deleted. A clearing looks at no token and makes no check, and a working directory that
    // a crash left full can take long to clear. So it is made in stretches of the recheck interval, with the cancellation and the ownership
    // looked at between two: an instance that has lost the lock must not go on deleting what is in the working directory, where the new
    // owner's operations have their own entries, which only that owner has reserved. A stretch that got no further than the one before it
    // ends the clearing: what is left cannot be deleted now.
    private bool ClearTemp()
    {
        var stretch = _options.OwnershipRecheckInterval > TimeSpan.Zero ? _options.OwnershipRecheckInterval : TimeSpan.FromSeconds(1);
        long stretchTicks = (long)(stretch.TotalSeconds * _time.TimestampFrequency);
        int leftBefore = int.MaxValue;

        while (true)
        {
            if (!ConfirmOwnershipWhenDue())
                return false;

            int left = _owner.Temp.Clear(_time, _time.GetTimestamp() + stretchTicks, out bool isCutShort);
            _result.TempEntriesLeft = left;

            if (!isCutShort || left >= leftBefore)
                return true;

            leftBefore = left;
        }
    }

    // Once the deletion step has been through every deletion of the run: the groups that it found stuck are the groups that are stuck, each
    // counted from the first run of the row of runs that found it so. A group that this run did not find stuck has been removed, has gone, or
    // was not looked at, and is forgotten; if it is found stuck again it is counted from that run. A run that stopped inside the step changes
    // nothing here.
    private void NoteStuckGroups()
    {
        int run = ++_deletionRuns;
        int oldest = run;

        _stuckNext.Clear();

        foreach (var fileGuid in _stuckFound)
        {
            int since = _stuckSince.TryGetValue(fileGuid, out int first) ? first : run;
            _stuckNext.Add(fileGuid, since);

            if (since < oldest)
                oldest = since;
        }

        (_stuckSince, _stuckNext) = (_stuckNext, _stuckSince);

        _stuckGroups = _result.StuckGroups;
        _oldestStuckSince = _stuckSince.Count > 0 ? oldest : 0;
    }

    // No group is stuck any more, and none is remembered as having been.
    private void ForgetStuckGroups()
    {
        _stuckSince.Clear();
        _stuckGroups = 0;
        _oldestStuckSince = 0;
    }

    // Whether the run has anything to consume, from what the journal holds in memory, which the run took with the day folders of the waiting
    // files before it worked out its cut-off: nothing is listed or read for this (the plan's 7.1).
    //
    // A waiting file counts as due when the journal holds a day folder that can hold one by the cut-off: one dated on or before the day of
    // the cut-off, and any folder when every deletion is due. Where the last run opened such a folder and found nothing in it but files that
    // were not due, the earliest of their times says whether one is due now; what is not known of a folder is taken for due. A folder dated
    // ahead of the clock counts too, because its files are moved to today's folder, so that a clock that was once wrong cannot hold a file
    // for ever.
    private bool HasSomethingToConsume(JournalRunWork work)
    {
        if (work.SegmentHoldsLine || work.HasClosedInput || work.CarryHoldsWork || (work.CarryHoldsUnreleasedWork && !_cutOff.IsNone))
            return true;

        var today = _utcNow.Date;

        foreach (var day in _heldDays)
        {
            if (day.Date > today)
                return true;

            if (_cutOff.CanHoldDueRecord(day.Date) && (day.NotDueBefore == default || _cutOff.IsDue(day.NotDueBefore)))
                return true;
        }

        return false;
    }

    // A run that stops before its carry is in place removes the temporary files that it wrote, if it is still the owner. An instance that no
    // longer holds the lock changes nothing: the files have names that nothing reads, and the next session start or run removes them.
    //
    // ACTS BY PATH: the run's own temporary files, under names that are never used twice, are deleted. No check is made for it beyond the look
    // at whether the lock is held: such a file is read by nobody, whoever owns the repository.
    private void AbandonTemporaryFiles()
    {
        if (!_owner.IsLockHeld || _session is null || _session.IsEnded)
            return;

        try
        {
            if (_carry is { File: null } carry)
                carry.DeleteTemporaryFile();
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
        }

        foreach (var file in _files)
            file.DeleteTemporaryFile();

        _spoolFile?.DeleteTemporaryFile();
        _answers?.DeleteTemporaryFile();

        try
        {
            _changeSetFile?.TryDelete();
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
        }
    }

    private void EndRun()
    {
        _reader?.Dispose();
        _reader = null;

        _carry?.Dispose();
        _carry = null;

        _recordReader?.Dispose();
        _recordReader = null;

        if (_pending is { } pending)
        {
            _pending = null;
            ArrayPool<PendingLine>.Shared.Return(pending);
        }

        if (_lineScratch is { } scratch)
        {
            _lineScratch = null;
            ArrayPool<JournalLine>.Shared.Return(scratch);
        }

        if (_spool is { } spool)
        {
            _spool = null;
            ArrayPool<Guid>.Shared.Return(spool);
        }

        _pendingCount = 0;
        _spoolCount = 0;
        _spoolFile = null;
        _reportedDeletions.ClearAndTrim();

        _listing = null;

        // The tables of the run, which grow with the journal that it read, give back what a large one made them take.
        _unfinished.ClearAndTrim();
        _lateCommits.ClearAndTrim();
        _committedAfterLost.ClearAndTrim();
        _committedAfterLostWithFiles.ClearAndTrim();
        _dayFolders.ClearAndTrim();
        _files.ClearAndTrim();
        _lostFiles.ClearAndTrim();
        _fileByLostTransaction.ClearAndTrim();
        _waitingFiles.ClearAndTrim();
        _waitingByDate.ClearAndTrim();
        _lostListing.ClearAndTrim();
        _interesting.ClearAndTrim();
        _days.ClearAndTrim();
        _aheadDays.ClearAndTrim();
        _heldDays.ClearAndTrim();
        _filedInto.ClearAndTrim();
        _dayListing.ClearAndTrim();
        _openedDays.ClearAndTrim();
        _carriedFiles.ClearAndTrim();
        _forgetLost.ClearAndTrim();
        _madeLost.ClearAndTrim();
        _rollbacks.ClearAndTrim();
        _rollbackFiles.ClearAndTrim();
        _waitingToDelete.ClearAndTrim();
        _lostToDelete.ClearAndTrim();
        _lostReported.ClearAndTrim();
        _stuckFound.ClearAndTrim();
        _lateCommitsSettled.ClearAndTrim();
        _lateCommitsWithFilesLeft.ClearAndTrim();

        // What is kept from run to run shrinks by itself, and gives back in the same way what it no longer needs. The table of stuck groups that the last
        // deletion step left aside holds nothing that is read again.
        _stuckNext.ClearAndTrim();
        _waitingLeftAfterActing.TrimAfterPeak();
        _lostLeftAfterActing.TrimAfterPeak();

        _carriedDeletions = 0;
        _carryHoldsWork = false;
        _carryHoldsUnreleasedWork = false;

        EndResolutionWork();
        EndReport();
        EndSeal();

        _result = null!;
        _run = null!;
        _givenCutOff = null;
        _cutOff = default;
        _cancellationToken = default;
        _callerToken = default;
        _session = null!;

        EndTouchedGroups();
        _journal.TrimAfterPeak();
    }
}
