namespace FulcrumFS;

/// <summary>
/// A point in the owner's work at which a test may observe progress, hold the work up, or throw from <see cref="RepoOwner.StepHook"/> to leave what a
/// failure at that point leaves. The hook is never set in production use.
/// </summary>
internal enum RepoOwnerStep
{
    /// <summary>
    /// A take has begun and has opened nothing yet. An <see cref="IOException"/> thrown from the hook is taken for a lock file that cannot be opened.
    /// </summary>
    TakeStarted,

    /// <summary>
    /// A take holds the lock file and has not verified the repository or opened the session file yet.
    /// </summary>
    LockOpened,

    /// <summary>
    /// A take has made the ID of its session and is about to write it. An <see cref="IOException"/> thrown from the hook is taken for a write
    /// that failed and left the file as it was.
    /// </summary>
    SessionIdWriting,

    /// <summary>
    /// A take has written and flushed the ID of its session, and no transaction has been ended yet. An <see cref="IOException"/> thrown from the
    /// hook is taken for a write that reached the file and that the take did not see the end of, as when the flush fails: it leaves a start that
    /// was interrupted after it wrote its ID.
    /// </summary>
    SessionIdWritten,

    /// <summary>
    /// The journal's part of a session start is done, and the start has not been noted as finished yet.
    /// </summary>
    JournalSessionStarted,

    /// <summary>
    /// A take is complete and has not been published yet: no operation sees the lock as held.
    /// </summary>
    TakeCompleting,

    /// <summary>
    /// An ownership check is about to probe the lock handle. An <see cref="IOException"/> thrown from the hook is taken for a handle that has died.
    /// </summary>
    Probing,

    /// <summary>
    /// An ownership check has probed the lock handle and is about to read the session ID by its path.
    /// </summary>
    SessionIdChecking,

    /// <summary>
    /// A hold of the lock is being given up: the journal's session that was started under it has ended, every caller that waited for a flush of
    /// it has been answered, and the instance has not forgotten the hold yet. Raised on the thread that gives the hold up, for the hold that the
    /// instance has, with no lock held. It is there so that a test can put an operation into that moment.
    /// </summary>
    LockGivingUp,

    /// <summary>
    /// The instance has given the lock up after an ownership check that failed.
    /// </summary>
    LockGivenUp,

    /// <summary>
    /// A call that sets the backup policy holds runs off, and has not made its first ownership check or changed anything yet.
    /// </summary>
    PolicyChangeEntered,

    /// <summary>
    /// A call that sets the backup policy has removed the leftovers of targets and created the directories of the backup, and has not asked for the policy lock
    /// yet.
    /// </summary>
    PolicyDirectoriesReady,

    /// <summary>
    /// A call that sets the backup policy holds the policy lock, has just confirmed ownership, and is about to write <c>backup/policy</c>. An
    /// <see cref="IOException"/> thrown from the hook is taken for a write that failed and left the file as it was, which is tried again.
    /// </summary>
    PolicyFileWriting,

    /// <summary>
    /// A call that sets the backup policy has written and flushed the temporary file of <c>backup/policy</c>, and has not made the ownership check before the
    /// move yet.
    /// </summary>
    PolicyFileReady,

    /// <summary>
    /// A call that sets the backup policy has moved <c>backup/policy</c> into place and has not flushed its directory yet. An <see cref="IOException"/> thrown
    /// from the hook is taken for a flush that failed: the write has reached the file, and is tried again.
    /// </summary>
    PolicyFileMoved,

    /// <summary>
    /// A call that sets the backup policy has written and flushed <c>backup/policy</c>. An attach has not written the info file yet.
    /// </summary>
    PolicyFileWritten,

    /// <summary>
    /// An attach, or either end of a detach, has just confirmed ownership and is about to write the info file. An <see cref="IOException"/> thrown from
    /// the hook is taken for a write that failed and left the file as it was, which is tried again.
    /// </summary>
    PolicyInfoFileWriting,

    /// <summary>
    /// An attach, or either end of a detach, has written and flushed the temporary file of the info file, and has not made the ownership check before the move yet.
    /// </summary>
    PolicyInfoFileReady,

    /// <summary>
    /// An attach, or either end of a detach, has moved the info file into place and has not flushed the base directory yet. An
    /// <see cref="IOException"/> thrown from the hook is taken for a flush that failed: the write has reached the file, and is tried again.
    /// </summary>
    PolicyInfoFileMoved,

    /// <summary>
    /// An attach has written and flushed the info file, and the instance does not know of the policy yet.
    /// </summary>
    PolicyInfoFileWritten,

    /// <summary>
    /// A change of the backup policy that takes targets away is in force, and the files of those targets are still in <c>backup/targets/</c>.
    /// </summary>
    TargetsRemoved,

    /// <summary>
    /// A change of the backup policy has removed the files of the targets that it has taken away, as far as it could. Their chains have not been closed.
    /// </summary>
    TargetFilesRemoved,

    /// <summary>
    /// A call that starts a new chain for a target has closed the gate to it, and is about to remove a file of it: the base file first, and then the cursor. An
    /// <see cref="IOException"/> thrown from the hook is taken for a deletion that failed, which is tried again.
    /// </summary>
    TargetFileDropping,

    /// <summary>
    /// A call that starts a new chain for a target has removed the base file, and not the cursor yet.
    /// </summary>
    TargetBaseFileDropped,

    /// <summary>
    /// A call that starts a new chain for a target has removed both files of it, which is when the new chain is asked for. The old chain has not been closed.
    /// </summary>
    TargetCursorDropped,

    /// <summary>
    /// The info file says that a detach is under way, and the instance goes by that. Nothing else has been changed.
    /// </summary>
    DetachBegun,

    /// <summary>
    /// A detach has made its cut of the journal and has read nothing yet.
    /// </summary>
    DetachCut,

    /// <summary>
    /// A detach has written and flushed the new carry in its temporary file, and has not read the change sets yet.
    /// </summary>
    DetachCarryWritten,

    /// <summary>
    /// A detach has the waiting file of the reported deletions in place, if there were any, and has not made the ownership check before the move of the carry yet.
    /// </summary>
    DetachWaitingFileMoved,

    /// <summary>
    /// A detach has moved the new carry into place and has not deleted its input yet.
    /// </summary>
    DetachCarryMoved,

    /// <summary>
    /// A detach has deleted the input of the journal, and has not touched the backup directory yet.
    /// </summary>
    DetachInputDeleted,

    /// <summary>
    /// A detach has made sure that <c>backup/seq</c> names the last change set, and has removed nothing from the backup directory yet. An
    /// <see cref="IOException"/> thrown from the hook is taken for a deletion that failed: the step is made again.
    /// </summary>
    DetachSequenceFileReady,

    /// <summary>
    /// A detach has removed the change sets, and not the policy and the files of the targets yet.
    /// </summary>
    DetachChangeSetsRemoved,

    /// <summary>
    /// A detach has removed everything of the backup directory but <c>backup/seq</c>. The info file still says that a policy is attached and that a detach is under
    /// way.
    /// </summary>
    DetachBackupRemoved,

    /// <summary>
    /// A detach has written and flushed the info file, which says that the repository has no policy. The instance does not go by that yet.
    /// </summary>
    DetachEnded,

    /// <summary>
    /// The info file says that a backup policy is attached, and <c>backup/policy</c> is about to be read.
    /// </summary>
    PolicyFileReading,

    /// <summary>
    /// A session start or a call that sets the backup policy has found a file of a target in <c>backup/targets/</c>, and is about to read it to find out whether
    /// it is a leftover.
    /// </summary>
    TargetFileReading,

    /// <summary>
    /// Calls of backup targets, with a question or to close a chain, have been queued to the thread pool, which may not have begun with any of them, and the
    /// wait for them, which is no longer than the access wait, is about to begin.
    /// </summary>
    BackupTargetsCalled,

    /// <summary>
    /// The pass of a backup target has read again the files that say how far its target is, and has not set what they say yet.
    /// </summary>
    TargetPositionRead,

    /// <summary>
    /// A dispose has marked the instance as disposed and has not cancelled the instance's lifetime yet.
    /// </summary>
    DisposeMarked,
}

/// <summary>
/// The owner of a format version 3 repository: the one instance that holds the repository lock and is therefore the only thing that changes the
/// repository. It takes the lock and starts sessions, confirms that it is still the owner, holds the journal, and is what the journal asks for everything
/// it needs of the repository.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it is made of.</b> A <see cref="RepoLayout"/> (the paths, and the creation of a new repository), the lock file and the session file while
/// the lock is held, the journal (<see cref="JournalEngine"/>), the groups with their whole-file delete marker (<see cref="RepoGroups"/>), the working directory
/// (<see cref="RepoTempDirectory"/>) and the in-process lock of each file (<see cref="FileLocks"/>). It implements <see cref="IJournalHost"/>. It runs no
/// pipeline: transactions, runs and the public repository are built over it. It holds the events of the instance (<see cref="Events"/>), which the
/// operations over it raise, and raises none from inside its own work.</para>
/// <para>
/// <b>The take.</b> A take is everything from opening the lock file to a session that has started. It belongs to the instance and not to a caller:
/// there is one at a time, it runs by itself, and every operation that needs the lock waits for the one that is under way, with a bound of its own
/// (see <see cref="TryEnsureLockAsync(CancellationToken)"/>). A caller that gives up does not stop it. <b>Every take starts a new session:</b> it
/// writes and flushes a fresh session ID, which it never reads back, and makes the session start, which abandons everything pending on disk and in
/// memory, whoever left it. Nothing goes on across a take, because the lock is given up only when the session has ended. A take whose write of the
/// ID fails, fails, and is made again. No instance is ever left faulted: a take that fails is made again by the next operation.</para>
/// <para>
/// <b>The hold.</b> What a take gets is one hold of the lock: the handles, and the session ID that the take wrote. A hold exists only once its ID has
/// been written and flushed, and it is what a session of the journal is started under (<see cref="IJournalLockHold"/>): the session confirms
/// ownership against its own hold, never against whatever hold the instance has by then. Giving a hold up ends the journal's session that was
/// started under it, and a failed append or flush in that session gives the hold up.</para>
/// <para>
/// <b>Who takes the lock.</b> Only an operation of the application. A health check, an ownership check that the journal asks for, a scheduled run and
/// a dispose never take it: when a check fails they give the lock up and take nothing back.</para>
/// <para>
/// <b>Ownership.</b> The instance confirms that it is still the owner by probing its lock handle and by reading the session ID again, by the path of
/// the session file (see <see cref="ConfirmOwnership()"/>). A check that fails cancels the run in progress, gives the lock up and makes the next
/// operation take it again.</para>
/// <para>
/// <b>What it hands on.</b> What a session start found, and each report of a file of the journal that holds damage, is queued
/// as a <see cref="RepoOwnerNotice"/> and never raised from where it was found: the next operation that finishes its own work raises it (see
/// <see cref="RepoEvents.RaiseQueued"/>). A file is queued once for each kind of report however often it is reported, and the notice of a session
/// start has a place that no number of reports can take. That something is left for a housekeeping run is noted with <see cref="NoteRunDue"/>.
/// </para>
/// <para>
/// <b>The floor of free space.</b> An add is refused while the volume of the repository is short of space (see
/// <see cref="EnsureFreeSpaceForAdd"/>). The owner holds the reading, which adds share.</para>
/// <para>
/// <b>The lock is held only while the session is alive.</b> A session of the journal ends by itself, at a failed append or flush, and
/// answers the callers that waited for a flush of it before the instance has forgotten the hold that it was started under. So the instance does
/// not go by what it remembers alone: wherever it says whether the lock is held, to an operation that asks for it, to a run that wants to enter,
/// to an ownership check and to whoever only looks, a hold whose session has ended counts as not held. An operation that asks then waits for a
/// take, which starts a new session, and never goes on with the one that has just ended.</para>
/// <para>
/// <b>Locks.</b> One short lock guards the owner's state and another the queue of notices; neither is held across I/O, a wait or a call out. No lock
/// is held across an ownership check, so giving the lock up never waits for a check that a volume does not answer. The journal lock is the
/// journal's own and a leaf. The owner holds a file's lock only inside the removal of that file's group. The lock between a removal at commit and
/// an attach (<see cref="PolicyLock"/>, where the order of the locks around it is stated) is held by the commits that remove, around their tries of
/// files' locks, and by the owner for the writes of a policy and for its loading at a session start.</para>
/// </remarks>
internal sealed partial class RepoOwner : IJournalHost, IAsyncDisposable
{
    /// <summary>
    /// The most reports of a file that are kept for an operation to raise. More are counted in <see cref="DroppedNoticeCount"/> and dropped. A
    /// file that stays damaged is reported again each time it is read and holds one place however often it is reported, so a report
    /// that is dropped here is made again once there is room. The notice of a session start is not counted against this (see
    /// <see cref="MaxQueuedSessionStarts"/>): it is made once and never again.
    /// </summary>
    public const int MaxQueuedNotices = 1024;

    /// <summary>
    /// The most notices of a session start that are kept for an operation to raise. When there are more, the oldest is dropped and counted in
    /// <see cref="DroppedNoticeCount"/>, so the latest is always kept: it is the one that says what is in the journal now.
    /// </summary>
    public const int MaxQueuedSessionStarts = 16;

    private readonly RepoOwnerOptions _options;
    private readonly TimeProvider _time;

    // Guards the fields below it. Never held across I/O, a wait or a call out of this class.
    private readonly Lock _sync = new();

    // Cancelled when the instance is disposed, which is the only thing that stops a take.
    private readonly CancellationTokenSource _lifetime = new();

    // What acts by path outside a run and is under way (a removal at commit, the locked step of a variant operation), and what a dispose that
    // found one waits for. Both under _sync.
    private int _acting;
    private TaskCompletionSource? _actingReturned;

    // What is queued for an operation to raise, under its own lock, which is held for a few instructions and never across a call out: the reports of a
    // file, one for each file and kind however often it is reported, and the notices of session starts, which have a place of their own so that
    // no number of reports can push one out.
    private readonly Lock _noticeSync = new();
    private readonly Queue<RepoOwnerNotice> _fileNotices = new();
    private readonly HashSet<FileNoticeKey> _fileNoticeKeys = [];
    private readonly Queue<RepoSessionStart> _sessionStartNotices = new();
    private int _noticeCount;

    // The lock as it is held: non-null from the end of a take until the lock is given up.
    private volatile Hold? _hold;

    // Whether an operation may go on without looking further: the lock is held, a session has started, and health checks are running.
    private volatile bool _ready;

    // The take that is under way, if one is.
    private Task<TakeOutcome>? _take;

    // The run that is inside its steps, if one is.
    private RepoRun? _run;

    // The call of a run's own callback that the flow of execution is inside, as RepoRun.CallOutAsync notes it: set in the flow that calls the
    // callback, and so seen by everything that flows from it, whatever the thread. Each call has a marker of its own, which says whether that
    // call is still running, so work that one call started and that goes on after it has returned is not taken for being inside another call
    // of the same run: the resolver is called once for each block, and the callback of the removal rule after it.
    //
    // One for each instance, and what is seen is a call back into the instance whose run made the callback. A callback of one instance that
    // calls another, whose callback calls the first, is seen only if the run of the other is started by that very call: a run whose turn is
    // passed on to it, and a call that joins a waiting one, do not flow from the callback.
    private readonly AsyncLocal<RepoRunCallout?> _callout = new();

    // Completed when a dispose has given the lock up. Set by the dispose that marks the instance, under the lock of the instance.
    private TaskCompletionSource? _disposed;

    private ITimer? _healthCheckTimer;
    private long _lastAccessTimestamp;
    private volatile bool _isDisposed;

    private readonly TimeSpan _sessionStartWait;
    private readonly TimeSpan _sessionStartCleanupWait;

    // The reading of the clock from which the session start that is under way deletes nothing more of what it moves out of the files directory, or
    // the largest value while none is under way or none has such a point (see StartSessionAsync).
    private long _cleanupDeadline = long.MaxValue;

    private Guid _repositoryId;
    private int _runDue;
    private RepoSessionStart? _lastSessionStart;
    private int _droppedNotices;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoOwner"/> class. Nothing is read or opened: the first operation takes the lock.
    /// </summary>
    /// <param name="baseDirectory">The base directory of the repository.</param>
    /// <param name="timeProvider">The source of the system time, which the journal's lines and the names of its files take, and of the monotonic
    /// time, which measures waits.</param>
    /// <param name="options">The settings.</param>
    public RepoOwner(IAbsoluteDirectoryPath baseDirectory, TimeProvider timeProvider, RepoOwnerOptions options)
    {
        options.Validate();

        _options = options;
        _time = timeProvider;
        _sessionStartWait = options.SessionStartWait ?? options.AccessWait / RepoOwnerOptions.SessionStartWaitFraction;
        _sessionStartCleanupWait = options.SessionStartCleanupWait ?? options.AccessWait / RepoOwnerOptions.SessionStartCleanupFraction;

        Layout = new RepoLayout(baseDirectory);
        Temp = new RepoTempDirectory(Layout.TempDirectory);
        Groups = new RepoGroups(Layout, Temp);
        Journal = new JournalEngine(Layout.Journal, this, timeProvider, options.Journal ?? new JournalEngineOptions());
        Events = new RepoEvents(this, timeProvider);
        _referenceTime = options.ReferenceTime ??
            (ReferenceEquals(timeProvider, TimeProvider.System) ? ReferenceTimeValidation.Shared : new ReferenceTimeValidation(timeProvider));
        BackupTargets = new RepoBackupTargets(
            this,
            timeProvider,
            options.BackupTargetWork ?? (options.BackupServices is null ? null : new BackupTargetWork(this, timeProvider)),
            options.BackupChainCheck ?? new BackupChainCheck());
    }

    /// <summary>
    /// Gets the events of the instance, which the operations over the owner raise once their own work is done: what the owner has queued, and their
    /// own (the plan's 15.1).
    /// </summary>
    public RepoEvents Events { get; }

    /// <summary>
    /// Gets the layout of the repository.
    /// </summary>
    public RepoLayout Layout { get; }

    /// <summary>
    /// Gets the journal, which every transaction appends to. It has a session only while the instance holds the lock: every take starts one. A
    /// transaction enters it only after the instance holds the lock and has a session (see <see cref="EnsureLockAsync"/>), because a session
    /// start ends every transaction that the journal has in memory.
    /// </summary>
    public JournalEngine Journal { get; }

    /// <summary>
    /// Gets the groups of the files directory, through which every reader finds a group and honours the whole-file delete marker.
    /// </summary>
    public RepoGroups Groups { get; }

    /// <summary>
    /// Gets the working directory.
    /// </summary>
    public RepoTempDirectory Temp { get; }

    /// <summary>
    /// Gets the in-process lock of each file, keyed by the <see cref="FileId.Guid"/> of the file.
    /// </summary>
    /// <remarks>
    /// An add holds the lock of its file from before its line is written to the journal until it returns. The removal of a group takes it (see
    /// <see cref="IJournalHost.RemoveGroupAsync"/>), and so do a run and a variant operation for the group they work on. No ownership check is made
    /// while a file's lock is held.
    /// </remarks>
    public KeyLocker<Guid> FileLocks { get; } = new();

    /// <summary>
    /// Gets the usual access wait (see <see cref="RepoOwnerOptions.AccessWait"/>), which bounds the take of the lock for each operation that asks for
    /// it.
    /// </summary>
    public TimeSpan AccessWait => _options.AccessWait;

    /// <summary>
    /// Gets the removal rule of the instance (see <see cref="RepoOwnerOptions.RemovalRule"/>). Every housekeeping run over the owner and every commit
    /// go by this one value.
    /// </summary>
    public DeletedFileRemoval RemovalRule => _options.RemovalRule;

    /// <summary>
    /// Gets the resolver of indeterminate files of the instance, or <see langword="null"/> if it has none (see
    /// <see cref="RepoOwnerOptions.IndeterminateFileResolver"/>).
    /// </summary>
    public IIndeterminateFileResolver? IndeterminateFileResolver => _options.IndeterminateFileResolver;

    /// <summary>
    /// Gets the housekeeping schedule of the instance (see <see cref="RepoOwnerOptions.Schedule"/>). The housekeeping over the owner goes by it.
    /// </summary>
    public HousekeepingSchedule Schedule => _options.Schedule;

    /// <summary>
    /// Gets the in-process lock between a removal at commit and an attach of a backup policy (the plan's 5.4 and 9.1). It prefers commits: a commit
    /// enters it in read mode whenever it is not held in write mode, ahead of any writer that is waiting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A commit that removes its own deletions holds it in read mode from the moment it reads whether a policy is attached
    /// (<see cref="HasBackupPolicy"/>) until it has stopped removing, and one that cannot enter it within the usual access wait leaves its
    /// deletions for a run (see <see cref="RepoTransaction"/>). Holding it in write mode therefore means that no commit is removing and that none
    /// starts to until it is released.</para>
    /// <para>
    /// A detach does not enter it, although it changes whether a policy is attached: a commit that still finds one leaves its deletions for a run, which is right in
    /// either case (see <see cref="RemoveBackupPolicyAsync"/>).</para>
    /// <para>
    /// Two things enter it in write mode, there is never more than one of them at a time, and both give up after the usual access wait, because commits
    /// that keep overlapping can keep a writer waiting. A call that sets the policy (see <see cref="SetBackupPolicyAsync"/>) holds it for the writes of the
    /// policy file and the info file, and throws a <see cref="TimeoutException"/>, with the policy as it was, if it cannot enter. A session start holds it
    /// to set the policy that it has loaded, and fails if it cannot enter: the take is made again.</para>
    /// <para>
    /// <b>THE ORDER OF THE LOCKS.</b> Outermost first:</para>
    /// <list type="number">
    /// <item>the entry of a run (<see cref="TryEnterRun"/>), for a call that sets or removes the policy or starts a new chain; the take, for a session start, which
    /// has waited for the run to return before it gets here;</item>
    /// <item>the gate of the backup targets (see <see cref="BackupTargetPass"/>), which both of them close and wait to be empty before they ask for this lock,
    /// a session start for every target and a call that sets the policy for the targets that it takes away;</item>
    /// <item>this lock: in write mode for those two, in read mode for a commit that removes, which holds nothing else when it enters;</item>
    /// <item>the lock of a file (<see cref="FileLocks"/>), which a commit takes in here, and a reclaim inside the gate, and which both only try;</item>
    /// <item>the short locks of the owner's state and of the journal, inside which nothing is waited for, and last the short lock of the backup targets, which
    /// is taken inside the one of the owner's state.</item>
    /// </list>
    /// <para>
    /// <b>Whoever is inside the gate waits for nothing in this list</b> but the short locks. The pass of a target holds none of it while it calls the target or the
    /// provider, and nothing in this list is ever held while a pass, a question to a target or the closing of a chain is waited for.</para>
    /// <para>
    /// <b>Whoever holds this lock never waits for anything above it:</b> not for a run, not for a take, and not for a file's lock. So a commit never waits
    /// for a run on account of an attach, which has the entry before it asks for this lock, and the three cannot wait for each other in a circle. The steps
    /// of a run never enter it. An ownership check may be made while it is held: a check that fails gives the hold up, which waits for nothing.</para>
    /// <para>
    /// Time limits are measured with the system clock, as every access wait is.</para>
    /// </remarks>
    public AsyncReadWriteLock PolicyLock { get; } = new(AsyncReadWriteLockPreference.Readers);

    /// <summary>
    /// Gets a token that is cancelled when the instance is disposed.
    /// </summary>
    internal CancellationToken LifetimeToken => _lifetime.Token;

    /// <summary>
    /// Gets a value indicating whether the instance holds the repository lock and has a session. It says nothing about whether the handle still
    /// works. A hold whose session of the journal has ended is not held: it is being given up.
    /// </summary>
    /// <remarks>
    /// This is how to look without taking anything: it starts no take and does no I/O. A scheduled run, a health check and a dispose, which must never
    /// take the lock, look with this or enter with <see cref="TryEnterRun"/>, and never with a wait of zero on
    /// <see cref="TryEnsureLockAsync(TimeSpan, CancellationToken)"/>, which starts a take.
    /// </remarks>
    public bool IsLockHeld => _hold is { IsSessionEnded: false };

    /// <summary>
    /// Gets a value indicating whether the instance has been disposed. A run that finds its token cancelled reads this to tell a dispose, which leaves
    /// the lock held until the run has returned, from a loss of ownership.
    /// </summary>
    public bool IsDisposed => _isDisposed;

    /// <summary>
    /// Gets the object name of the <see cref="ObjectDisposedException"/> that an operation over the instance throws once it is disposed: that of the
    /// public repository whose owner this is, which is what the application disposed.
    /// </summary>
    internal static string DisposedObjectName => typeof(FileRepo).FullName!;

    /// <summary>
    /// Gets a value indicating whether the caller is inside one of the own callbacks of the run that is inside its steps (see
    /// <see cref="RepoRun.CallOutAsync{TState, TResult}"/>): the callback of the removal rule for an external backup, or the resolver. The run waits for that
    /// callback, so a housekeeping call made from there throws, since it would wait for itself, and a dispose returns at once (the plan's 7.7 and
    /// 7.8). An operation made from there throws too once the run's session has ended, since a new session would wait for the run (see
    /// <see cref="EnsureLockAsync"/>), and an enumeration made from there throws whatever the session, since its reading waits for the run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It follows the flow of execution, not the thread: whatever the callback awaits, and whatever it starts while it runs, is inside it. A
    /// handler of an event is not: no handler runs inside a run, and the run has returned from its steps before one is called.</para>
    /// <para>
    /// What the callback started and that goes on after it has returned is no longer inside it, whatever else of the run is called meanwhile:
    /// each call of a callback is told apart from the others. While it runs, such work is taken for the callback itself, although its own call
    /// would not always wait for the run; and work that the callback hands to a thread without its flow of execution, which suppressing the flow
    /// does, is not seen, and waits for itself.</para>
    /// </remarks>
    public bool IsInsideRunCallback => _callout.Value is { IsRunning: true };

    /// <summary>
    /// Gets a value indicating whether a take is under way. Later operations wait for it instead of starting another.
    /// </summary>
    public bool IsTakeInProgress
    {
        get {
            lock (_sync)
                return _take is not null;
        }
    }

    /// <summary>
    /// Gets the number of sessions that this instance has started.
    /// </summary>
    public int SessionCount => Volatile.Read(ref _sessionCount);

    /// <summary>
    /// Gets what the last session start found, or <see langword="null"/> before the first. It is set before the start notes a run as due, so the
    /// schedule finds there the time of the last completed run that the start read.
    /// </summary>
    public RepoSessionStart? LastSessionStart => Volatile.Read(ref _lastSessionStart);

    /// <summary>
    /// Gets the session ID that the instance wrote when it last took the lock, or <see langword="null"/> while it does not hold the lock.
    /// </summary>
    public Guid? SessionId => _hold?.SessionId;

    /// <summary>
    /// Gets the ID of the repository, as the last take read it from the info file, or the empty GUID before the first take.
    /// </summary>
    public Guid RepositoryId
    {
        get {
            lock (_sync)
                return _repositoryId;
        }
    }

    /// <summary>
    /// Gets a value indicating whether health checks are running on their timer. They stop once the instance has not been used for
    /// <see cref="RepoOwnerOptions.HealthCheckInterval"/>.
    /// </summary>
    public bool HealthChecksActive => _ready;

    /// <summary>
    /// Gets the number of notices that are queued for an operation to raise.
    /// </summary>
    public int NoticeCount => Volatile.Read(ref _noticeCount);

    /// <summary>
    /// Gets the number of notices that were dropped: reports of a file that came while <see cref="MaxQueuedNotices"/> were queued, and notices of
    /// a session start that were pushed out by later ones (see <see cref="MaxQueuedSessionStarts"/>).
    /// </summary>
    public int DroppedNoticeCount => Volatile.Read(ref _droppedNotices);

    /// <summary>
    /// Gets what has been noted as making a housekeeping run due and not been taken by the schedule yet.
    /// </summary>
    public RepoRunDue RunDue => (RepoRunDue)Volatile.Read(ref _runDue);

    /// <summary>
    /// Gets or sets what the schedule wants to be told when something makes a run due. It is called from whatever thread noted it, possibly inside the
    /// take, so it must not throw, do I/O or run application code; it may look at the journal in memory, under the journal lock, which nothing that
    /// notes holds. <see langword="null"/> until a schedule is built.
    /// </summary>
    public Action<RepoRunDue>? RunDueNoted { get; set; }

    /// <summary>
    /// Gets or sets what the schedule wants to be told when a transaction has been staged, which may start a check for staged transactions that
    /// are over age (the plan's 7.7, rule 2). It is called from the thread of the commit once its staging is confirmed, outside every lock, so it
    /// must not throw, do I/O or run application code, and should cost no more than a comparison while a check is set. <see langword="null"/>
    /// until a schedule is built.
    /// </summary>
    public Action? StagingNoted { get; set; }

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoOwnerStep"/>. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<RepoOwnerStep>? StepHook { get; set; }

    /// <summary>
    /// Gets the session of the journal that was started under the hold the instance has, or <see langword="null"/> if the instance does not hold
    /// the lock.
    /// </summary>
    internal JournalSession? JournalSession => _hold?.Journal;

    /// <summary>
    /// Takes the next notice that is queued, if there is one. The events of the instance take the notices once an operation's own work is done and its
    /// locks are given up, and raise the event that belongs to each (see <see cref="RepoEvents.RaiseQueued"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any operation may raise any notice: a session start goes on without the operation that caused it, so what it found is raised by the next
    /// operation that finishes its work. When nothing is queued the call allocates nothing and takes no lock.</para>
    /// <para>
    /// <b>The order is not the order of events.</b> The reports of files come first, in the order they were first made, and then the notices of
    /// session starts, in their order. What a start met on its way therefore still comes before the start, but so does a file that a run
    /// reported after that start. Whoever raises the events must not read an order of events from the order of the notices.</para>
    /// <para>
    /// <b>A report of a file means "look at this file", and not what state it is in now.</b> A file holds one place for each kind of report
    /// until that notice is taken, and the notice is the first one that was made. Later reports of the same file and kind are dropped while it
    /// is queued. A file that was mended, or removed, before its notice is taken is still reported. A file is reported again each time it is
    /// read, so once a notice is taken, the next report of that file is queued anew.</para>
    /// </remarks>
    public bool TryDequeueNotice(out RepoOwnerNotice notice)
    {
        if (Volatile.Read(ref _noticeCount) is not 0)
        {
            lock (_noticeSync)
            {
                if (_fileNotices.TryDequeue(out notice))
                {
                    _fileNoticeKeys.Remove(new FileNoticeKey(notice));

                    Volatile.Write(ref _noticeCount, _noticeCount - 1);
                    return true;
                }

                if (_sessionStartNotices.TryDequeue(out var sessionStart))
                {
                    notice = RepoOwnerNotice.ForSessionStart(sessionStart);
                    Volatile.Write(ref _noticeCount, _noticeCount - 1);
                    return true;
                }
            }
        }

        notice = default;
        return false;
    }

    /// <summary>
    /// Notes that something makes a housekeeping run due. Does no I/O and never throws.
    /// </summary>
    /// <remarks>
    /// The owner notes a session start. An operation over the owner notes what it leaves for a run, read from what the journal's result says is left.
    /// </remarks>
    public void NoteRunDue(RepoRunDue reason)
    {
        Interlocked.Or(ref _runDue, (int)reason);
        RunDueNoted?.Invoke(reason);
    }

    /// <summary>
    /// Returns what has been noted as making a run due, and forgets it. The schedule goes by what it is told as each is noted
    /// (<see cref="RunDueNoted"/>), so nothing of it takes this; it says what was noted since the last take of it.
    /// </summary>
    public RepoRunDue TakeRunDue() => (RepoRunDue)Interlocked.Exchange(ref _runDue, 0);

    /// <summary>
    /// Notes that a transaction has been staged and its staging confirmed (see <see cref="StagingNoted"/>). Does no I/O and never throws.
    /// </summary>
    public void NoteStaged() => StagingNoted?.Invoke();

    /// <summary>
    /// Queues the notice that the housekeeping is overdue, for the next operation to raise (see <see cref="RepoEvents.HousekeepingOverdue"/>). It is
    /// queued once while one is queued. It never throws and runs nothing of the application.
    /// </summary>
    public void EnqueueHousekeepingOverdue(RepoHousekeepingOverdueInfo overdue) => EnqueueFileNotice(RepoOwnerNotice.ForHousekeepingOverdue(overdue));

    /// <summary>
    /// Queues damage in a group that a call made from inside one of a run's own callbacks found, for the run to raise once it has passed its turn on
    /// (see <see cref="RepoEvents.RaiseOwnCorruption"/>), or that the work on a backup target found, for the next operation to raise. The same damage is
    /// queued once while it is queued. It never throws and runs nothing of the application.
    /// </summary>
    public void EnqueueGroupDamage(RepoGroupDamage damage) => EnqueueFileNotice(RepoOwnerNotice.ForDamagedGroup(damage));

    /// <summary>
    /// Queues the report that the directory with the state of the backup targets was missing, for the next operation to raise. It is queued once while one is
    /// queued. It never throws and runs nothing of the application.
    /// </summary>
    /// <param name="areChainsKept">Whether the instance knows the chains of the targets and goes on with them.</param>
    public void EnqueueMissingTargetsDirectory(bool areChainsKept) => EnqueueFileNotice(RepoOwnerNotice.ForMissingTargetsDirectory(areChainsKept));

    /// <summary>
    /// Enters a run: the steps of a housekeeping run in the repository, of which there is one at a time. It never takes the lock. The reading of an
    /// enumeration's flags enters one as well, for the reading alone, which is how it holds runs off (see <see cref="TryReadFileFlagsAsync"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every step of a run that goes to the journal is made inside a run that was entered here,</b> and in particular every
    /// <see cref="JournalEngine.FinishRollbacksAsync"/>. A first step of a run made outside it can overlap a session start, which the journal
    /// refuses by throwing; the take that made the start then fails, and so does the operation that waited for it.</para>
    /// <para>
    /// <b>Nothing inside a run's steps may ask for the lock</b> (<see cref="EnsureLockAsync"/> or <see cref="TryEnsureLockAsync(CancellationToken)"/>):
    /// a take that starts a session waits for the run to return, so the run would wait for a take that waits for the run. A called run makes its
    /// take before it enters.</para>
    /// </remarks>
    /// <param name="run">The run, if it was entered. The caller disposes it when the run's steps have returned.</param>
    /// <returns>
    /// <list type="bullet">
    /// <item><see cref="RepoRunEntry.Entered"/>: the run may make its steps, observing <see cref="RepoRun.CancellationToken"/>.</item>
    /// <item><see cref="RepoRunEntry.NotOwner"/>: the instance does not hold the lock. A scheduled run does not start; a called run has made the take
    /// first (<see cref="TryEnsureLockAsync(CancellationToken)"/>) and ends as unavailable or lost.</item>
    /// <item><see cref="RepoRunEntry.RunInProgress"/>: another run is inside its steps.</item>
    /// <item><see cref="RepoRunEntry.Disposed"/>: the instance has been disposed.</item>
    /// </list></returns>
    /// <remarks>
    /// <para>
    /// The run's token is cancelled when an ownership check fails, wherever it is made, when a session start begins, and when the instance is disposed.
    /// A session start waits for the run to return before the journal's part of it begins, and a dispose waits for it too. That is the only thing that
    /// keeps the first step of a run and a session start apart, which the journal requires.</para>
    /// <para>
    /// A run makes its own ownership checks through the journal, <see cref="ConfirmOwnership()"/> and
    /// <see cref="ConfirmOwnership(TimeSpan)"/>. One that fails ends the run and takes nothing back.</para>
    /// </remarks>
    public RepoRunEntry TryEnterRun(out RepoRun? run)
    {
        lock (_sync)
        {
            run = null;

            if (_isDisposed)
                return RepoRunEntry.Disposed;

            // A hold whose session has ended is being given up, and a run that entered under it would be cancelled at once.
            if (_hold is not { IsSessionEnded: false })
                return RepoRunEntry.NotOwner;

            if (_run is not null)
                return RepoRunEntry.RunInProgress;

            _run = run = new RepoRun(this);
            return RepoRunEntry.Entered;
        }
    }

    /// <summary>
    /// Disposes the instance: cancels and waits for the run in progress, stops a take that is under way, and gives the lock up. The lock file stays.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The journal's memory is left alone, and nothing is appended for the transactions it holds: no line says that a staged one is lost. Its
    /// session ends with the dispose. A transaction that is still staged is found by the next session start, whoever makes it.</para>
    /// <para>
    /// A take that is under way is cancelled and waited for no longer than the usual access wait. One that does not end in that time, because the
    /// volume has stopped answering, does nothing that matters to another instance once it goes on: it looks at the cancellation before it opens
    /// the lock file, before the write of its session ID and before the journal's session start makes its first change, and closes what it
    /// opened. A session start that had made its first change before the dispose goes on to finish the rollbacks of its carry until one of its
    /// waits sees the cancellation; its session ID was written before the dispose, and it holds the lock until it stops.</para>
    /// <para>
    /// Giving the lock up never waits for an ownership check that another thread is in the middle of. If that check is inside a write that the
    /// volume does not answer, the handle is marked closed at once and the operating system closes it when that write returns, which is also when
    /// another instance can take the lock.</para>
    /// <para>
    /// What is not bounded is the wait for a run that is inside its steps, which the plan asks for: the lock is given up only when the run has
    /// returned. A removal at commit that is under way is waited for as well, for the group that it is on and no longer than the usual access
    /// wait: it stops before its next group. So is what the work on a backup target is changing in the repository. The work itself is cancelled and not waited
    /// for (see <see cref="BackupTargets"/>).</para>
    /// <para>
    /// <b>A dispose made from inside one of the run's own callbacks</b> (see <see cref="IsInsideRunCallback"/>) returns at once, since the run
    /// waits for that callback (the plan's 7.7). It cancels the run as any dispose does, and the rest of it, the lock given up included, is done
    /// when the run has returned, not before.</para>
    /// <para>
    /// <b>A dispose of an instance that is disposed already</b> waits for the dispose that is under way to give the lock up, so that the lock is
    /// free when any dispose made from outside a callback has returned.</para>
    /// <para>
    /// <b>Once the lock is given up, what is still queued is raised</b> (see <see cref="RepoEvents.RaiseQueued"/>). A dispose never throws a
    /// handler's exception (the plan's 15.1 rule 5): it is caught and waits for the next run's result, which an instance that has been disposed
    /// never makes. A dispose that waits for another returns once the lock is given up, which can be before those handlers have returned, so
    /// a handler that disposes the instance again does not wait for itself.</para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        Task<TakeOutcome>? take = null;
        RepoRun? run = null;
        ITimer? timer = null;
        Task? underWay = null;

        lock (_sync)
        {
            if (_isDisposed)
            {
                underWay = _disposed!.Task;
            }
            else
            {
                _isDisposed = true;
                _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ready = false;
                BackupTargets.NoteDisposed();

                take = _take;
                run = _run;
                timer = _healthCheckTimer;
                _healthCheckTimer = null;
            }
        }

        if (underWay is not null)
        {
            // Another dispose gives the lock up. From inside a callback of the run that it waits for, the wait would be a wait for itself.
            if (!IsInsideRunCallback)
                await underWay.ConfigureAwait(false);

            return;
        }

        StepHook?.Invoke(RepoOwnerStep.DisposeMarked);

        // Not waited for: what follows the token runs on the thread pool, so that nothing of it can keep the lock from being given up.
        _lifetime.CancelAsync().ObserveFailure();
        timer?.Dispose();

        if (run is not null)
            run.Cancel();

        // From inside a callback of the run, the wait for the run would be a wait for itself.
        if (run is not null && _callout.Value is { IsRunning: true } callout && ReferenceEquals(callout.Run, run))
        {
            _ = GiveUpOnDisposeAsync(run, take);
            return;
        }

        await GiveUpOnDisposeAsync(run, take).ConfigureAwait(false);
    }

    // The end of a dispose, once the instance is marked: waits for the run that was inside its steps to return and for a take that was under way, and
    // gives the lock up. It never throws.
    private async Task GiveUpOnDisposeAsync(RepoRun? run, Task<TakeOutcome>? take)
    {
        if (run is not null)
            await run.Returned.ConfigureAwait(false);

        if (take is not null)
        {
            try
            {
                await take.WaitAsync(_options.AccessWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The take sees that the instance is disposed at its next step, changes nothing more, and closes what it opened.
            }
        }

        Hold? hold;

        lock (_sync)
        {
            hold = _hold;
            _hold = null;
        }

        // Giving the lock up ends the journal's session first: every append is refused before the lock is free.
        hold?.Journal?.NoteLockGivenUp();

        // A removal at commit that is under way stops before its next group: its wait for the policy lock ends with the instance, and the session
        // that it acts in has just ended. The group that it is on is waited for, as far as the usual access wait goes, so that nothing is moved
        // once the lock is free. So is the locked step of a variant operation, which is short. A volume that does not answer for longer is the one
        // case that is not waited out.
        //
        // The passes of the backup targets were cancelled when the instance was marked, and are not waited for, since a call to a target can hang. What one
        // of them is changing in the repository at this moment is inside the gate, and is waited for in the same way and within the same time.
        var removals = Task.CompletedTask;

        lock (_sync)
        {
            if (_acting > 0)
                removals = (_actingReturned = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        try
        {
            await Task.WhenAll(removals, BackupTargets.WaitUntilGateIsEmptyAsync(CancellationToken.None)).WaitAsync(_options.AccessWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        hold?.Release();

        _disposed!.TrySetResult();

        // The dispose's work is done and nothing of the instance is held. Raised after the disposes that wait for this one are let go, so that
        // a handler that disposes the instance again does not wait for itself. Never throws.
        Events.RaiseQueued();
    }

    /// <summary>
    /// Notes that something which acts by path outside a run starts: a commit's removal at commit, or the locked step of a variant operation. A
    /// dispose waits for it before it gives the lock up, so that nothing is changed by path once the lock is free. Every call that returns
    /// <see langword="true"/> is followed by one of <see cref="ExitActing"/>.
    /// </summary>
    /// <returns><see langword="false"/> if the instance is disposed: the caller then changes nothing.</returns>
    internal bool TryEnterActing()
    {
        lock (_sync)
        {
            if (_isDisposed)
                return false;

            _acting++;
            return true;
        }
    }

    internal void ExitActing()
    {
        TaskCompletionSource? returned;

        lock (_sync)
            returned = --_acting is 0 ? _actingReturned : null;

        returned?.TrySetResult();
    }

    /// <summary>
    /// Returns a task that completes when the run that is inside its steps has returned, or a completed task if none is. It never faults. A run
    /// that is called waits with it for a run that was entered without taking a turn, as the reading of an enumeration's flags is.
    /// </summary>
    public Task WaitForRunAsync()
    {
        lock (_sync)
            return _run?.Returned ?? Task.CompletedTask;
    }

    internal void ExitRun(RepoRun run)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_run, run))
                _run = null;
        }
    }

    // Notes, in the flow of execution that is about to call one of the run's own callbacks, that it is inside that call. Called from an
    // asynchronous method of the run, whose flow ends with it: what is noted here is not seen by the run's own flow once the callback has returned.
    internal void NoteCallout(RepoRunCallout callout) => _callout.Value = callout;

    // Queues the report of a file, or the notice that the housekeeping is overdue. Called from inside the work of the journal or of a run, so it
    // never throws and runs nothing of the application. A file that is queued already under the same kind is not queued again: it stays damaged
    // until something mends it, and is reported each time it is read. An overdue notice names no file, so one is queued at a time.
    private void EnqueueFileNotice(RepoOwnerNotice notice)
    {
        var key = new FileNoticeKey(notice);
        bool isKeyAdded = false;

        try
        {
            lock (_noticeSync)
            {
                if (_fileNoticeKeys.Contains(key))
                    return;

                if (_fileNotices.Count < MaxQueuedNotices)
                {
                    isKeyAdded = _fileNoticeKeys.Add(key);
                    _fileNotices.Enqueue(notice);
                    Volatile.Write(ref _noticeCount, _noticeCount + 1);
                    return;
                }
            }
        }
        catch (OutOfMemoryException)
        {
            // The only thing that queueing can fail with. A report must not undo the work that made it. The key goes too, so that the file is not
            // taken for queued for ever.
            if (isKeyAdded)
            {
                lock (_noticeSync)
                    _fileNoticeKeys.Remove(key);
            }
        }

        Interlocked.Increment(ref _droppedNotices);
    }

    // Queues what a session start found. Called from inside the take, so it never throws and runs nothing of the application. The reports of files
    // do not count against it, and when there are too many of its own kind the oldest goes.
    private void EnqueueSessionStart(RepoSessionStart sessionStart)
    {
        try
        {
            lock (_noticeSync)
            {
                if (_sessionStartNotices.Count >= MaxQueuedSessionStarts)
                {
                    _sessionStartNotices.Dequeue();
                    Volatile.Write(ref _noticeCount, _noticeCount - 1);
                    Interlocked.Increment(ref _droppedNotices);
                }

                _sessionStartNotices.Enqueue(sessionStart);
                Volatile.Write(ref _noticeCount, _noticeCount + 1);
            }
        }
        catch (OutOfMemoryException)
        {
            Interlocked.Increment(ref _droppedNotices);
        }
    }

    // The lock as one take got it: the handles, the session ID that the take wrote, and when ownership was last confirmed. A take makes a new one each
    // time, once it has written and flushed the ID, so a hold has one ID from the start and an ownership check compares against one.
    //
    // It is the hold that a session of the journal is started under, and what that session asks of the lock it asks of this object: a check against
    // this hold's handle and ID, and giving this hold up. Neither is answered by a hold that the instance took later.
    //
    // The session handle is kept open for as long as the lock is held although nothing reads or writes through it after the take. While it is open,
    // with write access and sharing only reads, nothing else can open the session file in a way that keeps it from being read by its path, which is
    // what an ownership check does (see ConfirmOwnership).
    // What a file is queued under: the kind of the report and the name of the file, or the damage in a group. A notice holds one of them, and the
    // others are the default.
    private readonly record struct FileNoticeKey(
        RepoOwnerNoticeKind Kind,
        JournalFileName JournalFile,
        JournalLostFileName LostFile,
        bool IsLostFileDeleted,
        JournalWaitingFileName WaitingFile,
        string? CleanupEntry,
        RepoGroupDamage? GroupDamage)
    {
        public FileNoticeKey(RepoOwnerNotice notice)
            : this(notice.Kind, notice.JournalFile, notice.LostFile, notice.IsLostFileDeleted, notice.WaitingFile, notice.CleanupEntry, notice.GroupDamage) { }
    }

    private sealed class Hold(RepoOwner owner, RepoLockFile lockFile, SessionFile session, Guid sessionId, long confirmedTimestamp) : IJournalLockHold
    {
        private int _isReleased;
        private long _confirmedTimestamp = confirmedTimestamp;
        private volatile JournalSession? _journal;

        public RepoLockFile LockFile { get; } = lockFile;

        public SessionFile Session { get; } = session;

        public Guid SessionId { get; } = sessionId;

        // The session of the journal that was started under this hold, which the take sets before anything else can see the hold. Null while
        // the session is being started.
        public JournalSession? Journal
        {
            get => _journal;
            set => _journal = value;
        }

        public bool IsReleased => Volatile.Read(ref _isReleased) is not 0;

        // Whether the session of the journal that was started under this hold has ended. The session ends by itself at a fault and answers
        // its waiters before the owner has forgotten the hold, so this, and not what the owner remembers, says that the hold is no longer one
        // to go on with. While the session is being started there is none that could have ended.
        public bool IsSessionEnded => _journal is { IsEnded: true };

        // The monotonic time at which the last check that confirmed ownership began.
        public long ConfirmedTimestamp
        {
            get => Volatile.Read(ref _confirmedTimestamp);
            set => Volatile.Write(ref _confirmedTimestamp, value);
        }

        // Closes the handles, once, without waiting for anything. A check on another thread that is inside a call on a handle keeps the operating
        // system's handle open until that call returns, which the runtime's safe handle sees to: closing it here marks it closed, fails every later
        // use, and never blocks on the call that is under way.
        public void Release()
        {
            if (Interlocked.Exchange(ref _isReleased, 1) is not 0)
                return;

            LockFile.Dispose();
            Session.Dispose();
        }

        bool IJournalLockHold.ConfirmOwnership() => owner.ConfirmOwnership(this);

        void IJournalLockHold.GiveUp() => owner.GiveUp(this);
    }
}

/// <summary>
/// What an attempt to enter a run came to (see <see cref="RepoOwner.TryEnterRun"/>).
/// </summary>
internal enum RepoRunEntry
{
    /// <summary>
    /// The run was entered.
    /// </summary>
    Entered,

    /// <summary>
    /// The instance does not hold the repository lock.
    /// </summary>
    NotOwner,

    /// <summary>
    /// Another run is inside its steps, or an enumeration is reading its flags, which holds an entry of a run.
    /// </summary>
    RunInProgress,

    /// <summary>
    /// The instance has been disposed.
    /// </summary>
    Disposed,
}

/// <summary>
/// A housekeeping run that is inside its steps in the repository (see <see cref="RepoOwner.TryEnterRun"/>), or the reading of an enumeration's flags,
/// which holds an entry to keep runs off.
/// </summary>
internal sealed class RepoRun : IDisposable
{
    private readonly RepoOwner _owner;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _returned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal RepoRun(RepoOwner owner) => _owner = owner;

    /// <summary>
    /// Gets the token that is cancelled when the run has to stop: an ownership check failed, a session start begins, or the instance is disposed.
    /// </summary>
    public CancellationToken CancellationToken => _cancellation.Token;

    internal Task Returned => _returned.Task;

    /// <summary>
    /// Calls one of the run's own callbacks, which run code of the application inside the run and which the run waits for: the callback of the
    /// removal rule for an external backup, and the resolver. Whatever is made from inside it is known to be (see
    /// <see cref="RepoOwner.IsInsideRunCallback"/>): a housekeeping call throws, since it would wait for itself, and a dispose returns at once.
    /// </summary>
    /// <param name="callback">The callback, which is called with the state and the token.</param>
    /// <param name="state">What the callback is called with.</param>
    /// <param name="cancellationToken">The run's token, which the callback has to observe: the run waits for it, and so do a session start and a
    /// dispose that is not made from inside it.</param>
    /// <returns>What the callback answered. What it throws comes out of this call.</returns>
    /// <remarks>
    /// Each call is marked apart (see <see cref="RepoRunCallout"/>): work that one call started and that goes on after it has returned is not inside
    /// a callback, whatever else of the run is called meanwhile.
    /// </remarks>
    public async ValueTask<TResult> CallOutAsync<TState, TResult>(
        Func<TState, CancellationToken, ValueTask<TResult>> callback, TState state, CancellationToken cancellationToken)
    {
        // Noted in the flow of this method, which the callback is called in and which ends with it.
        var callout = new RepoRunCallout(this);
        _owner.NoteCallout(callout);

        try
        {
            var answer = callback(state, cancellationToken);

            if (answer.IsCompleted)
                return answer.GetAwaiter().GetResult();

            try
            {
                return await answer.ConfigureAwait(false);
            }
            finally
            {
                // The application has completed the callback's task on a thread of its own, perhaps inside a lock of its own, and the rest of the
                // run must not go on inside that completion: it goes on on the thread pool.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
        }
        finally
        {
            callout.End();
        }
    }

    /// <summary>
    /// Calls one of the run's own callbacks that answers nothing, such as the resolver, which writes its answers into the block it is given (see
    /// <see cref="CallOutAsync{TState, TResult}"/>).
    /// </summary>
    /// <param name="callback">The callback, which is called with the state and the token.</param>
    /// <param name="state">What the callback is called with.</param>
    /// <param name="cancellationToken">The run's token, which the callback has to observe.</param>
    /// <returns>A task that completes when the callback has. What it throws comes out of this call.</returns>
    public ValueTask<bool> CallOutAsync<TState>(Func<TState, CancellationToken, ValueTask> callback, TState state, CancellationToken cancellationToken)
    {
        return CallOutAsync(static (call, cancellationToken) => AnswerWhenDone(call.Callback(call.State, cancellationToken)), (Callback: callback, State: state), cancellationToken);

        static ValueTask<bool> AnswerWhenDone(ValueTask task)
        {
            if (task.IsCompletedSuccessfully)
                return new(true);

            return AwaitAsync(task);

            static async ValueTask<bool> AwaitAsync(ValueTask task)
            {
                await task.ConfigureAwait(false);
                return true;
            }
        }
    }

    /// <summary>
    /// Says that the run's steps have returned, which a session start and a dispose wait for.
    /// </summary>
    public void Dispose()
    {
        _owner.ExitRun(this);
        _returned.TrySetResult();
    }

    // The callbacks of the token run on the thread pool, so that nothing of the run goes on inside the check that cancelled it.
    internal void Cancel() => _cancellation.CancelAsync().ObserveFailure();
}

/// <summary>
/// One call of a run's own callback (see <see cref="RepoRun.CallOutAsync{TState, TResult}"/>), which the flow of execution of the callback carries
/// (see <see cref="RepoOwner.IsInsideRunCallback"/>).
/// </summary>
internal sealed class RepoRunCallout(RepoRun run)
{
    private volatile bool _isRunning = true;

    /// <summary>
    /// Gets the run that made the call.
    /// </summary>
    public RepoRun Run { get; } = run;

    /// <summary>
    /// Gets a value indicating whether the call has not returned yet.
    /// </summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// Notes that the call has returned. What it started and that goes on is no longer inside a callback.
    /// </summary>
    public void End() => _isRunning = false;
}
