namespace FulcrumFS;

/// <summary>
/// The events of the instance that owns a format version 3 repository, and the one place they are raised from, by the one rule of the plan's 15.1:
/// an event is raised only once the work of the call that raises it is done and its locks are given up, never from inside a callback of the engine.
/// </summary>
/// <remarks>
/// <para>
/// <b>Handlers are synchronous and may call into the repository</b> (decision 74): a housekeeping call, a call on a transaction and a dispose made
/// from a handler are ordinary ones. So no handler runs inside a lock: not the transaction's, not the journal lock, not a run's exclusion or its
/// turn, and not inside a take of the repository lock or a session start.</para>
/// <para>
/// <b>What the owner has queued</b> (see <see cref="RepoOwnerNotice"/>) is raised by the next operation that finishes its own work, through
/// <see cref="RaiseQueued"/>: what a session start found, the reports of a file of the journal that holds damage or cannot be read, and the
/// housekeeping that is overdue under the manual schedule. The engine
/// tells its host of a file in the middle of its work and a session start finishes inside the take, and the host only queues; a session start goes
/// on without the operation that caused it. The operations that raise what is queued are every call on a transaction and on its stage but
/// <see cref="RepoTransactionStage.ReportFailure"/>, which is a failure hook that returns at once; a housekeeping run; and the dispose of the
/// owner. Such an event is not the operation's own: <b>an exception from its handler does not fail the operation.</b> It is caught and listed in
/// the next run's result (see <see cref="RepoRunResult.EventHandlerExceptions"/>).</para>
/// <para>
/// <b>An event that is the call's own</b> is raised at the end of that call, after what is queued, and an exception from its handler comes out of
/// the call and undoes nothing: the completion of a commit whose late commit failed (<see cref="RaiseTransactionCompletionFailed"/>), raised once,
/// by the commit's own call, in each form of commit.</para>
/// <para>
/// <b>A dispose never throws a handler's exception,</b> neither the dispose of a transaction nor that of the owner: a dispose runs inside
/// <c>await using</c>, often while another exception is in flight. What it raises is what is queued, whose exceptions are caught in any case.</para>
/// <para>
/// <b>A run raises nothing while it runs</b> (see <see cref="RaiseRunCompleted"/>). What it finds it queues, as every other part of the owner does.
/// Once it has given up its exclusion and passed its turn on, it raises what is queued and catches what those handlers throw into its own result,
/// and then raises <see cref="HousekeepingRunCompleted"/> with that result. An exception from a handler of that event is listed in the next run's
/// result.</para>
/// <para>
/// <b>Several handlers.</b> A handler property holds a delegate that may combine several. They are called in turn, and a handler that throws keeps
/// the handlers after it from being called, as with any delegate; where the exception is caught, it is listed once.</para>
/// <para>
/// <b>What an operation pays.</b> An operation that finds nothing queued makes one volatile read and allocates nothing. Nothing is raised without a
/// handler, but what is queued is taken all the same, and the warning about indeterminate files counts all the same.</para>
/// <para>
/// <b>Not raised here yet,</b> each with its seam: the
/// corruption that a fetch, an add, a rollback or a variant operation finds itself in a group, which is the call's own (the change-over of the
/// public types: the internal add and rollback find none, and the internal variant operations leave theirs where they find it, see
/// <see cref="RepoVariants"/>); and an event of other background work, such as an apply (phase 3), whose handler's exception is listed in the next
/// run's result as one of a dispose is.</para>
/// <para>
/// <b>The change-over of the public types</b> sets each handler property once, to a delegate that raises the public event with the repository as
/// its sender, and calls <see cref="RaiseQueued"/> at the end of each operation of the public repository that is not built here: the open, a
/// fetch and a policy call. A variant operation calls it itself (see <see cref="RepoVariants"/>). SEAM (the change-over of the public types): for
/// the events whose exceptions are caught here, which are what is queued and the report of a run, that delegate should call each subscriber of the
/// public event in turn (<see cref="Delegate.EnumerateInvocationList{TDelegate}"/>) and catch for each, so that a subscriber that throws does not
/// keep the event from the subscribers after it.</para>
/// </remarks>
internal sealed class RepoEvents
{
    /// <summary>
    /// The number of lost files at or over which <see cref="IndeterminateFilesUnresolved"/> is raised (the plan's 5.6). It is a constant: a threshold
    /// for reporting belongs to the health checks that may come later, and every run's result carries the count.
    /// </summary>
    public const int IndeterminateFilesThreshold = 100;

    /// <summary>
    /// The most exceptions of handlers that wait for the next run's result. More are dropped: that takes a thousand failures of handlers with no run
    /// between them, each of an event that is rare.
    /// </summary>
    public const int MaxWaitingExceptions = 1024;

    private readonly RepoOwner _owner;
    private readonly TimeProvider _time;

    // Guards the fields below it. Held for a few instructions, never across a call out.
    private readonly Lock _sync = new();

    // The exceptions that handlers threw outside a run's own raising, which wait for the next run's result. Null while there are none.
    private List<Exception>? _waiting;

    // Whether the last count of the lost files was at or over the threshold, or null while the instance has not counted them; and the warning that
    // a count has made due and that no operation has raised yet.
    private bool? _isOverThreshold;
    private RepoIndeterminateFilesWarning? _dueWarning;

    // The last count of the lost files, the age of the oldest as it was then, and the monotonic time at which it was made.
    private int _lostFiles;
    private TimeSpan _oldestLostFileAge;
    private long _countedAt;

    // How the last run that asked the resolver found it: its failure, or null if it answered.
    private Exception? _lastResolverFailure;

    internal RepoEvents(RepoOwner owner, TimeProvider timeProvider)
    {
        _owner = owner;
        _time = timeProvider;
    }

    /// <summary>
    /// Gets or sets the handler of the completion of a commit that failed: its late commit, which is tried once, failed at the take of the lock, at
    /// the append of its line or at its confirmation (the plan's 15.1 rule 7). It is told the ID of the transaction and the failure. The commit
    /// stands: the database holds it, and the transaction stays lost until it is resolved.
    /// </summary>
    /// <remarks>
    /// It is the call's own event: raised by the commit's own call once it has released the transaction's lock, and an exception from it comes out
    /// of that call. It is not raised for a commit whose line could not be written in its own session and whose late commit then succeeded. No run
    /// raises it, since nothing tries a commit again.
    /// </remarks>
    public Action<JournalTransactionId, Exception>? TransactionCompletionFailed { get; set; }

    /// <summary>
    /// Gets or sets the handler of a report of a file of the journal that holds damage or cannot be read: a segment or a carry, a lost file or a
    /// waiting file, or a committed journal of format version 2 that an upgrade found damaged (see <see cref="RepoOwnerNotice.Kind"/>, which is never
    /// <see cref="RepoOwnerNoticeKind.SessionStarted"/> or <see cref="RepoOwnerNoticeKind.HousekeepingOverdue"/> here). Such a report is queued, and
    /// an exception from the handler is listed in the next run's result.
    /// </summary>
    /// <remarks>
    /// SEAM (the change-over of the public types): the corruption that a call finds itself in a group (a fetch, an add, a rollback, a variant
    /// operation) is that call's own, raised at its end with its handler's exception coming out of the call, and caught for a dispose. The internal
    /// add and rollback find none. Damage that removal at commit meets (slice B7) is not the commit's own: it is queued, and the commit raises it as
    /// a queued event before its own.
    /// </remarks>
    public Action<RepoOwnerNotice>? CorruptionDetected { get; set; }

    /// <summary>
    /// Gets or sets the handler of a session start of the instance that was not its first (the plan's 15.1 rule 8). It is told what the start found:
    /// how many of the instance's transactions ended with the session before, abandoned or lost, and what the start made of the journal.
    /// </summary>
    public Action<RepoSessionStart>? SessionRestarted { get; set; }

    /// <summary>
    /// Gets or sets the handler of the report of an upgrade of a repository of format version 1 or 2 (the plan's section 12), which the take that made
    /// it hands on with what the session start that followed it found (see <see cref="RepoSessionStart.Upgrade"/>). It is raised for every take that
    /// upgraded or carried an upgrade on, before the events of that session start, the first session's included.
    /// </summary>
    /// <remarks>
    /// SEAM (the change-over of the public types): what the public repository surfaces of it, which is at least whether the upgrade is complete and
    /// the entries it left, so that a host can see that something keeps the cleanup directory, the unrecognized entries among them. The damaged
    /// committed journals are reported through <see cref="CorruptionDetected"/> as well, as their own notices.
    /// </remarks>
    public Action<RepoUpgradeResult>? RepositoryUpgraded { get; set; }

    /// <summary>
    /// Gets or sets the handler of the warning that indeterminate files are unresolved (the plan's 5.6): the number of lost files is at or over
    /// <see cref="IndeterminateFilesThreshold"/> the first time the instance counts them, or has come to be since the last count.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A session start counts them, from its listing of their directory, and so does a run that lists that directory or changes what is in it,
    /// inside its steps. A count is judged when it is made (see <see cref="NoteLostFiles"/>), so that the crossing goes by the order of the counts
    /// and not by the order in which operations raise what is queued. The warning that a session start made due is raised with what the start
    /// found, and the one that a run made due is raised by the run, before what is queued.</para>
    /// <para>
    /// It is raised whatever the resolver, since a resolver that fails or always waits is the commoner problem: the warning says whether one is set
    /// and how the last run that asked it found it.</para>
    /// </remarks>
    public Action<RepoIndeterminateFilesWarning>? IndeterminateFilesUnresolved { get; set; }

    /// <summary>
    /// Gets or sets the handler of the event that reports a housekeeping run (the plan's 7.8). It is told the result of every run that has one, once the
    /// run has given up its exclusion and passed its turn on, and once the handlers of what the run raised as queued have returned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The callers of the run that is reported wait for its handler.</b> They get the result once it has returned, because the result lists what
    /// the handlers of the queued events threw. A handler that waits for something that a caller does with the result waits for ever.</para>
    /// <para>
    /// <b>The reports of two runs can overlap and can come out of the order of the runs.</b> The turn is passed on before the report, so the next run
    /// can be over, and reported from its own thread, while the handlers of this one still run. A housekeeping call made from a handler is an
    /// ordinary one: it waits for a run of its own, which does not wait for the handler. <see cref="RepoHousekeeping.LastRun"/> is always set in
    /// the order of the runs.</para>
    /// <para>
    /// An exception from the handler is listed in the next run's result (see <see cref="RepoRunResult.EventHandlerExceptions"/>).</para>
    /// </remarks>
    public Action<RepoRunResult>? HousekeepingRunCompleted { get; set; }

    /// <summary>
    /// Gets or sets the handler of the event that reports overdue housekeeping (the plan's 7.7 and section 15): after a session start that found
    /// the last completed run that the repository records older than <see cref="RepoHousekeepingSchedule.OverdueAge"/>, and under
    /// <see cref="RepoHousekeepingSchedule.Manual"/> when the lines that no run has consumed pass
    /// <see cref="RepoHousekeepingSchedule.OverdueJournalLength"/>.
    /// </summary>
    /// <remarks>
    /// Neither needs a run, and neither is raised inside one or inside a lock: the first is raised with what the session start found, and the
    /// second is queued by what watches the lines and raised as what is queued is. An exception from the handler is listed in the next run's
    /// result.
    /// </remarks>
    public Action<RepoHousekeepingOverdue>? HousekeepingOverdue { get; set; }

    /// <summary>
    /// Gets the number of exceptions of handlers that wait for the next run's result.
    /// </summary>
    internal int WaitingExceptionCount
    {
        get {
            lock (_sync)
                return _waiting?.Count ?? 0;
        }
    }

    /// <summary>
    /// Notes a count of the lost files, where it is made: a session start, inside the take, and a run, inside its steps, which exclude each other,
    /// so the counts are noted in the order they were made. A count at or over the threshold, where the count before it was not or there was none,
    /// makes the warning due, and the operation that next raises a session start raises it. A count under the threshold takes back a warning that
    /// nothing has raised yet. It never throws and runs nothing of the application.
    /// </summary>
    /// <remarks>
    /// The warning carries what is known of the resolver when the count is made: whether one is set, and the failure of the last run that asked it.
    /// The count is kept as the last one of the instance, which the result of a run that did not count reports (see <see cref="TryGetLostFiles"/>).
    /// </remarks>
    internal void NoteLostFiles(int lostFiles, TimeSpan oldestLostFileAge)
    {
        bool isOver = lostFiles >= IndeterminateFilesThreshold;
        long now = _time.GetTimestamp();

        lock (_sync)
        {
            if (!isOver)
                _dueWarning = null;
            else if (_isOverThreshold is not true || _dueWarning is not null)
                _dueWarning = new(lostFiles, oldestLostFileAge, _owner.IndeterminateFileResolver is not null, _lastResolverFailure);

            _isOverThreshold = isOver;
            _lostFiles = lostFiles;
            _oldestLostFileAge = oldestLostFileAge;
            _countedAt = now;
        }
    }

    /// <summary>
    /// Gets the last count of the lost files that the instance made, at a session start or in a run, with the age of the oldest as it is now: the
    /// age at the count and the time since, by the monotonic clock. Returns <see langword="false"/> if the instance has not counted them.
    /// </summary>
    internal bool TryGetLostFiles(out int lostFiles, out TimeSpan oldestLostFileAge)
    {
        long now = _time.GetTimestamp();

        lock (_sync)
        {
            lostFiles = _lostFiles;
            oldestLostFileAge = lostFiles > 0 ? _oldestLostFileAge + _time.GetElapsedTime(_countedAt, now) : TimeSpan.Zero;

            return _isOverThreshold is not null;
        }
    }

    /// <summary>
    /// Notes how a run that asked the resolver found it: its failure, or <see langword="null"/> if it answered every call. The warning says the
    /// failure of the last run that asked. A run that asked nothing notes nothing.
    /// </summary>
    internal void NoteResolverOutcome(Exception? failure)
    {
        lock (_sync)
            _lastResolverFailure = failure;
    }

    /// <summary>
    /// Raises what the owner has queued. An operation calls this once its own work is done and its locks are given up, whatever the work came to,
    /// also when it is about to throw. It never throws: an exception from a handler is listed in the next run's result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It raises what is queued when it is called, and not what a handler makes an operation queue meanwhile: that operation raises it itself.
    /// The order is not the order of events (see <see cref="RepoOwner.TryDequeueNotice"/>), and what two operations raise at the same time can be
    /// raised on either of them.</para>
    /// <para>
    /// The calls of the owner itself, the take and the open among them, are not operations of the application and raise nothing: the operation
    /// that made them does, at its end.</para>
    /// <para>
    /// <b>An operation made from inside one of a run's own callbacks</b> (see <see cref="RepoOwner.IsInsideRunCallback"/>), such as a commit of
    /// another transaction that the callback of the removal rule makes, raises nothing: the run waits for that callback, and no handler runs
    /// inside a run. What is queued stays queued, and the run raises it once it has passed its turn on.</para>
    /// </remarks>
    public void RaiseQueued()
    {
        // Nothing queued: one volatile read, no lock and no allocation. Nothing is raised inside a callback of a run either: the run's own
        // raising takes the queue.
        if (_owner.NoticeCount is 0 || _owner.IsInsideRunCallback)
            return;

        List<Exception>? thrown = null;
        RaiseNotices(ref thrown);

        if (thrown is not null)
            AddWaiting(thrown);
    }

    /// <summary>
    /// Raises the completion of a commit that failed: the event that is the commit's own (see <see cref="TransactionCompletionFailed"/>). The commit
    /// calls this once its work is done, its transaction's lock is released and what is queued has been raised. Whatever the handler throws comes out
    /// of the commit, which stands all the same (decision 14).
    /// </summary>
    public void RaiseTransactionCompletionFailed(JournalTransactionId transactionId, Exception error)
    {
        TransactionCompletionFailed?.Invoke(transactionId, error);
    }

    /// <summary>
    /// Raises what a run raises once it has given up its exclusion and passed its turn on (the plan's 15.1 rule 6): what is queued, whose handlers'
    /// exceptions are caught into the run's result, and then the event that reports the run with that result. It never throws.
    /// </summary>
    /// <param name="result">The result of the run, kept as the last run already. Its <see cref="RepoRunResult.EventHandlerExceptions"/> is filled
    /// here, before the event that reports the run is raised.</param>
    /// <remarks>
    /// <b>Which result lists an exception that waits.</b> An exception from a handler that runs outside a run's own raising (an event raised as
    /// queued by an operation or a dispose, and the event that reports a run) waits for the next run. The first run to fill its list after the
    /// exception was caught takes it, with every other exception that waits: each is listed in exactly one result. Runs fill their lists in the
    /// order in which they get here, which is not always the order of the runs, since the reports of two runs can overlap. An exception from a
    /// handler of the event that reports this run therefore never comes in this result, and comes in the result of a run that was over before
    /// that handler threw only if that run had not yet filled its list.
    /// </remarks>
    internal void RaiseRunCompleted(RepoRunResult result)
    {
        List<Exception>? thrown = null;

        // A run that counts the lost files notes its count inside its steps (see NoteLostFiles), and the warning that it made due is raised here,
        // before what is queued. A session start that comes after the run raises with what it found a warning that its own count made due.
        RaiseDueWarning(ref thrown);
        RaiseNotices(ref thrown);

        result.EventHandlerExceptions = Join(TakeWaiting(), thrown);

        try
        {
            HousekeepingRunCompleted?.Invoke(result);
        }
        catch (Exception ex)
        {
            AddWaiting(ex);
        }
    }

    private static void Raise<T>(Action<T>? handler, T info, ref List<Exception>? thrown)
    {
        if (handler is null)
            return;

        try
        {
            handler(info);
        }
        catch (Exception ex)
        {
            (thrown ??= []).Add(ex);
        }
    }

    // The exceptions that waited and those of a run's own raising, in that order, as one list.
    private static IReadOnlyList<Exception> Join(List<Exception>? waiting, List<Exception>? thrown)
    {
        if (thrown is null)
            return waiting ?? (IReadOnlyList<Exception>)[];

        if (waiting is null)
            return thrown;

        waiting.AddRange(thrown);
        return waiting;
    }

    // Raises as many notices as are queued now, with each handler's exception added to the list. A handler that makes an operation which queues more
    // does not keep this raising for ever: what it queued is raised by that operation, or by the next one.
    private void RaiseNotices(ref List<Exception>? thrown)
    {
        for (int left = _owner.NoticeCount; left > 0 && _owner.TryDequeueNotice(out var notice); left--)
        {
            if (notice.SessionStart is { } sessionStart)
                RaiseSessionStart(sessionStart, ref thrown);
            else if (notice.Overdue is { } overdue)
                Raise(HousekeepingOverdue, overdue, ref thrown);
            else
                Raise(CorruptionDetected, notice, ref thrown);
        }
    }

    // What a session start found. The files of its input that it found damaged are notices of their own.
    private void RaiseSessionStart(RepoSessionStart sessionStart, ref List<Exception>? thrown)
    {
        if (sessionStart.Upgrade is { } upgrade)
            Raise(RepositoryUpgraded, upgrade, ref thrown);

        if (!sessionStart.IsFirstSession)
            Raise(SessionRestarted, sessionStart, ref thrown);

        RaiseDueWarning(ref thrown);

        if (sessionStart.HousekeepingOverdue is { } overdue)
            Raise(HousekeepingOverdue, overdue, ref thrown);
    }

    // Raises the warning that a count of the lost files has made due, if one is and nothing has raised it. It is taken before the handler is
    // called, so it is raised once, whichever operation gets here first, and whether or not a handler is set.
    private void RaiseDueWarning(ref List<Exception>? thrown)
    {
        RepoIndeterminateFilesWarning? due;

        lock (_sync)
        {
            due = _dueWarning;
            _dueWarning = null;
        }

        if (due is { } warning)
            Raise(IndeterminateFilesUnresolved, warning, ref thrown);
    }

    private List<Exception>? TakeWaiting()
    {
        lock (_sync)
        {
            var waiting = _waiting;
            _waiting = null;

            return waiting;
        }
    }

    private void AddWaiting(Exception exception)
    {
        lock (_sync)
        {
            _waiting ??= [];

            if (_waiting.Count < MaxWaitingExceptions)
                _waiting.Add(exception);
        }
    }

    private void AddWaiting(List<Exception> exceptions)
    {
        foreach (var exception in exceptions)
            AddWaiting(exception);
    }
}

/// <summary>
/// The warning that indeterminate files are unresolved (see <see cref="RepoEvents.IndeterminateFilesUnresolved"/>).
/// </summary>
/// <param name="LostFileCount">The number of lost files: a count of the names in their directory, under either extension, and not of files that
/// are unresolved. A transaction that has no lost file yet is not counted.</param>
/// <param name="OldestLostFileAge">How long the oldest lost file has been lost, by the system clock and the time in its name; zero if that time is
/// ahead of the clock. The age is for the warning only.</param>
/// <param name="HasResolver">Whether the instance has a resolver of indeterminate files. With none, the files that those lost files list are never
/// cleaned up.</param>
/// <param name="LastResolverFailure">The failure of the resolver in the last run that asked it, when the count was made: what it threw, or the
/// failure that an unspecified answer or a block size below one is. <see langword="null"/> if that run found it answering, or if no run has asked
/// it.</param>
internal readonly record struct RepoIndeterminateFilesWarning(int LostFileCount, TimeSpan OldestLostFileAge, bool HasResolver, Exception? LastResolverFailure);
