namespace FulcrumFS;

/// <content>
/// The schedule (the plan's 7.7): when the next run is due, from what the owner notes, from what each run found and how it ended, and from the time
/// of the last completed run that the repository records; the hand-off to the scheduler of the process; the record of the last completed run; and
/// the watch on the lines that no run has consumed, which reports overdue housekeeping under the manual schedule.
/// </content>
/// <remarks>
/// <para>
/// <b>Due times are readings of the monotonic clock,</b> so that a jump of the system clock neither brings a run forward nor holds it back. A time
/// that the system clock gives, such as the last completed run or the name of a waiting file, is turned into one when it is worked out.</para>
/// <para>
/// <b>The earlier due time stands, everywhere</b> (the plan's 7.7, open point 4 read as the plan reads it): what is noted is kept unless something
/// is due sooner. Two floors bound that. No run is due sooner than the settling time after the last run ended, which keeps a run that left
/// something from being followed at once by another; and while runs in a row do not complete, what the first rule makes due is not due before the
/// backoff is over, so that the work that such a run leaves does not undo its doubling. What is due sooner by a row of its own, such as a session
/// start, is not held to the backoff.</para>
/// <para>
/// <b>What is due when a run enters its steps</b> is served by that run, whichever it is: a called run sets the next due time as a scheduled run
/// does. What is noted while it is inside its steps is kept, and the earlier of that and what the run found stands when it ends.</para>
/// </remarks>
internal sealed partial class RepoHousekeeping
{
    private const long NotDue = long.MaxValue;

    private readonly HousekeepingSchedule _schedule;

    // The instance as the scheduler knows it, under a schedule that makes runs; null under the manual schedule.
    private readonly RepoHousekeepingScheduler.Entry? _entry;

    // Guards the due times. Held for a few instructions and a look at the journal in memory, never across I/O or a call out. The journal lock and the
    // scheduler's lock are taken inside it, and nothing takes it inside either.
    private readonly Lock _scheduleSync = new();

    // When the next run is due, or NotDue. Read without the lock only to skip a look that would change nothing.
    private long _dueAt = NotDue;

    // When the check for staged transactions that are over age is due (rule 2), or NotDue. Written under the lock with interlocked operations, and
    // read without it by the hook of a staging, whose look must come after its staging is in the journal's memory.
    private long _checkAt = NotDue;

    // When the last run that entered its steps left them, or long.MinValue if none has; and the end of the backoff after runs in a row that did not
    // complete, with their count, or long.MinValue and zero.
    private long _lastRunEndedAt = long.MinValue;
    private long _backoffUntil = long.MinValue;
    private int _backoffRuns;

    // One interval after a run that ended as NotSealed or BackupNotConfigured, or long.MinValue after any other run that made its steps: no run is due before
    // it for the size of the lines, which such a run leaves as it found them.
    private long _sizeHeldUntil = long.MinValue;

    // Whether a run is inside its steps; and whether a scheduled run fell due while the instance did not hold the lock (rule 3), which keeps its due
    // time and is made after the settling time once a take has started a session.
    private bool _isRunInSteps;
    private bool _isWaitingForTake;

    // The number of session starts that the schedule has been told of, and that number when the last scheduled run was about to take its turn: a
    // take that comes between a run that found no lock and the end of that run has made the run due again already.
    private int _sessionStarts;
    private int _sessionStartsAtScheduledRun;

    // Whether the notice that the housekeeping is overdue under the manual schedule has been queued since the lines were last found under the size.
    // Changed with interlocked operations.
    private int _isOverdueNoted;

    /// <summary>
    /// Gets the housekeeping schedule of the instance (see <see cref="RepoOwner.Schedule"/>).
    /// </summary>
    public HousekeepingSchedule Schedule => _schedule;

    /// <summary>
    /// Gets when the next scheduled run is due by the system clock, or <see langword="null"/> if none is: under the manual schedule, while nothing is
    /// due, while a run is inside its steps, and while a run that fell due waits for a take of the lock (rule 3). A check for staged transactions
    /// that are over age is not a run, and is not counted.
    /// </summary>
    public DateTimeOffset? NextRunDue
    {
        get {
            lock (_scheduleSync)
            {
                if (_isRunInSteps || _isWaitingForTake || _dueAt is NotDue)
                    return null;

                return ToSystemTime(_dueAt, _time.GetTimestamp());
            }
        }
    }

    /// <summary>
    /// Gets the longest time a scheduled run of the instance keeps its place: its interval or one hour, whichever is shorter.
    /// </summary>
    internal TimeSpan PlaceTime =>
        _schedule.Interval is { } interval && interval < HousekeepingSchedule.MaxPlaceTime ? interval : HousekeepingSchedule.MaxPlaceTime;

    // The scheduler of an instance on a clock: the one of the process on the system clock, which every instance of the library is on, and one of its
    // own otherwise.
    private static RepoHousekeepingScheduler GetScheduler(TimeProvider timeProvider, RepoHousekeepingScheduler? scheduler)
    {
        if (scheduler is null)
        {
            // A scheduler made here for another clock would set a real timer by readings of a clock that may never move.
            if (!ReferenceEquals(timeProvider, TimeProvider.System))
                throw new ArgumentException("A housekeeping on a clock other than the system's needs a scheduler on that clock.", nameof(scheduler));

            return RepoHousekeepingScheduler.Shared;
        }

        if (!ReferenceEquals(scheduler.Clock, timeProvider))
            throw new ArgumentException("The scheduler must be on the clock that the housekeeping is on.", nameof(scheduler));

        return scheduler;
    }

    /// <summary>
    /// Called by the scheduler when the time that the instance set has come. Says whether a run is due, which then waits for a place; otherwise the
    /// instance has set its next time itself. Never throws, does no I/O and runs nothing of the application.
    /// </summary>
    internal bool OnFellDue()
    {
        try
        {
            if (_owner.IsDisposed)
            {
                // Nothing more is done for an instance that is disposed.
                lock (_scheduleSync)
                {
                    _dueAt = NotDue;
                    Interlocked.Exchange(ref _checkAt, NotDue);
                    _entry?.SetDue(NotDue);
                }

                return false;
            }

            long now = _time.GetTimestamp();

            lock (_scheduleSync)
            {
                if (IsRunDueLocked(now))
                    return true;

                // Rule 2: a look in memory at the staged transactions. One that is over age makes a run due at once, whose first step ends it as
                // lost, and the run's end sets the check again; otherwise the check is set for the earliest moment one can be.
                if (Interlocked.Read(ref _checkAt) <= now)
                {
                    Interlocked.Exchange(ref _checkAt, NotDue);

                    if (_journal.EarliestOverAgeTimestamp is { } overAgeAt)
                    {
                        if (overAgeAt <= now)
                            MakeDueLocked(now, isAfterBackoff: false);
                        else
                            Interlocked.Exchange(ref _checkAt, overAgeAt);
                    }
                }

                ArmLocked();
                return IsRunDueLocked(now);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Makes the scheduled run that the scheduler has given a place, if it is still due, and gives the place up when the run is over, before its
    /// events are raised. Never throws.
    /// </summary>
    internal async Task RunScheduledAsync(RepoHousekeepingScheduler.Place place)
    {
        bool isDue;

        lock (_scheduleSync)
        {
            isDue = IsRunDueLocked(_time.GetTimestamp());
            _sessionStartsAtScheduledRun = _sessionStarts;
        }

        // A called run has served it meanwhile, and set the next due time.
        if (!isDue)
        {
            place.Release();
            return;
        }

        try
        {
            // Null when a called run has the turn: nothing is started, and the called run sets the next due time.
            await TryRunScheduledAsync(place).ConfigureAwait(false);
        }
        catch
        {
            // Nothing waits for a scheduled run, and what one throws must not reach the process.
        }
        finally
        {
            place.Release();
        }
    }

    private bool IsRunDueLocked(long now) => !_isRunInSteps && !_isWaitingForTake && _dueAt <= now;

    // What the owner notes as making a run due, as it is noted: from whatever thread noted it, possibly inside the take. It never throws, does no I/O
    // and runs nothing of the application. The look at the length of the lines is a look in memory under the journal lock, which nothing that notes
    // holds.
    private void OnRunDueNoted(RepoRunDue reason)
    {
        try
        {
            long now = _time.GetTimestamp();
            bool isSessionStart = (reason & RepoRunDue.SessionStarted) is not 0;

            if (_entry is not null)
            {
                if (isSessionStart)
                    MakeDueAfterSessionStart(reason, now);

                // A commit under AtCommit that left something: at once, but not sooner than the settling time after the last run ended, and not
                // before a backoff is over: while runs fail, what a commit leaves must not bring one a minute.
                if ((reason & RepoRunDue.LeftByRemovalAtCommit) is not 0)
                {
                    lock (_scheduleSync)
                        MakeDueLocked(now, isAfterBackoff: true);
                }

                // Rule 1: something to consume makes a run due one interval later, unless one is due sooner. While one is, this is one look.
                if ((reason & RepoRunDue.LeftByOperation) is not 0)
                {
                    long due = now + GetLength(Spread(Interval));

                    if (Volatile.Read(ref _dueAt) > due)
                    {
                        lock (_scheduleSync)
                            MakeDueLocked(due, isAfterBackoff: true);
                    }
                }
            }

            if (isSessionStart || (reason & RepoRunDue.LeftByOperation) is not 0)
                WatchJournalLength(now, isSessionStart);
        }
        catch
        {
            // Noting must never fail what noted it. What was not noted is served by the next run, which every take is followed by.
        }
    }

    // Rule 2: a staging sets the check if none is set. While one is, this is one look and nothing else.
    private void OnStagingNoted()
    {
        // An interlocked read, so that it comes after the staging is in the journal's memory: a check that clears itself and then looks at the
        // journal (see OnFellDue) either sees this staging or is seen here as cleared.
        if (Interlocked.Read(ref _checkAt) is not NotDue)
            return;

        try
        {
            lock (_scheduleSync)
                SetCheckLocked(_time.GetTimestamp());
        }
        catch
        {
            // As for a note: the end of the next run sets the check again.
        }
    }

    // The first two rows of the plan's table: a session start that completed makes a run due one interval after the last completed run that the
    // repository records, or after the settling time if that has passed, if no time is recorded, or if the start left something it could not
    // finish or an upgrade converted something. What was due sooner stands, and what fell due while the lock was not held (rule 3) is made after the settling time.
    private void MakeDueAfterSessionStart(RepoRunDue reason, long now)
    {
        long settled = now + GetLength(HousekeepingSchedule.SettlingTime);
        long candidate = settled;

        if ((reason & RepoRunDue.SessionStartLeftWork) is 0 && _owner.LastSessionStart?.LastCompletedRun is { } lastRun)
        {
            var utcNow = _time.GetUtcNow();
            var due = lastRun + Spread(Interval);

            if (due > utcNow)
                candidate = now + GetLength(due - utcNow);
        }

        lock (_scheduleSync)
        {
            _sessionStarts++;
            _isWaitingForTake = false;
            _dueAt = Math.Max(Math.Min(_dueAt, candidate), settled);

            SetCheckLocked(now);
        }
    }

    // Makes a run due at a time, unless one is due sooner, and never sooner than the settling time after the last run ended; a due time that the
    // first rule gives, not before the backoff is over either. While a run is inside its steps the floors wait for its end.
    private void MakeDueLocked(long at, bool isAfterBackoff)
    {
        if (isAfterBackoff)
            at = Math.Max(at, _backoffUntil);

        if (!_isRunInSteps)
            at = Math.Max(at, GetSettledAfterLastRun());

        if (at < _dueAt)
        {
            _dueAt = at;
            ArmLocked();
        }
    }

    // The earliest time a run is due by the floor of the settling time after the last run ended.
    private long GetSettledAfterLastRun()
    {
        return _lastRunEndedAt is long.MinValue ? long.MinValue : _lastRunEndedAt + GetLength(HousekeepingSchedule.SettlingTime);
    }

    // Rule 2: sets the check for the earliest moment a staged transaction can be over age, by the journal's own times, or none if none is staged.
    private void SetCheckLocked(long now)
    {
        Interlocked.Exchange(ref _checkAt, NotDue);

        if (_journal.EarliestOverAgeTimestamp is { } overAgeAt)
            Interlocked.Exchange(ref _checkAt, Math.Max(overAgeAt, now));

        ArmLocked();
    }

    // Tells the scheduler the earliest of the run's due time and the check's. A run's due time waits while a run is inside its steps, whose end sets
    // it, and while it waits for a take.
    private void ArmLocked()
    {
        if (_entry is null)
            return;

        long next = Interlocked.Read(ref _checkAt);

        if (!_isRunInSteps && !_isWaitingForTake)
            next = Math.Min(next, _dueAt);

        _entry.SetDue(next);
    }

    // A turn ended without a run that set the next due time: a call whose callers had all left before its turn came, or one that never came to
    // its steps. A scheduled run that fell due meanwhile was turned away for it, and its due time has left the scheduler, so it is set again.
    private void OnTurnEndedWithoutRun()
    {
        if (_entry is null)
            return;

        lock (_scheduleSync)
            ArmLocked();
    }

    // A run has entered its steps: it serves what was due.
    private void OnStepsEntered()
    {
        if (_entry is null)
            return;

        lock (_scheduleSync)
        {
            _isRunInSteps = true;
            _dueAt = NotDue;

            ArmLocked();
        }
    }

    // A run has left its steps. What was noted while it was inside them is due by the floors from here, until the run's result sets the next due time.
    private void OnStepsLeft()
    {
        if (_entry is null)
            return;

        lock (_scheduleSync)
        {
            _isRunInSteps = false;
            _lastRunEndedAt = _time.GetTimestamp();

            if (_dueAt is not NotDue)
                _dueAt = Math.Max(_dueAt, GetSettledAfterLastRun());

            ArmLocked();
        }
    }

    // ACTS BY PATH: fulcrumfs.lastrun is created or written in place, at the end of a run that made its steps. The check that covers it is the one
    // of a long step: it begins here unless the last confirmation is younger than the recheck interval, which after the consume step's two checks
    // it usually is. A session that has ended, or a check that fails, writes nothing. Neither that nor a write that fails changes how the run
    // ended: its steps were made under their own checks, and a time that is lost costs one early run. The write is never flushed.
    private void RecordLastRun()
    {
        if (_session.IsEnded || !_owner.ConfirmOwnership(_options.OwnershipRecheckInterval) || _session.IsEnded)
            return;

        RepoLastRunFile.Write(_owner.Layout.LastRunFilePath, _time.GetUtcNow());
    }

    // Works out when the next run is due by what this run found and how it ended, and says so in its result. Made while the run has the turn, once it
    // has given its place up; waitingDays are the day folders that the journal holds now.
    private void ScheduleNext(FileRepoRunResult result, JournalRunWork work, List<JournalWaitingDay> waitingDays)
    {
        if (result.UnconsumedJournalLength is { } length && length <= HousekeepingSchedule.OverdueJournalLength)
            Interlocked.Exchange(ref _isOverdueNoted, 0);

        if (_entry is null)
            return;

        long now = _time.GetTimestamp();

        lock (_scheduleSync)
        {
            long candidate;

            switch (result.Outcome)
            {
                case FileRepoRunOutcome.Disposed:
                    // Nothing follows.
                    _dueAt = NotDue;
                    Interlocked.Exchange(ref _checkAt, NotDue);
                    _entry.SetDue(NotDue);

                    return;

                case FileRepoRunOutcome.NotOwner:
                    // Rule 3: the run did not start, and is not counted as a failure. It keeps its due time, and the next take makes it, unless a
                    // take has come since the run looked, whose session start has made it due already.
                    _isWaitingForTake = _sessionStarts == _sessionStartsAtScheduledRun;
                    ArmLocked();

                    return;

                case FileRepoRunOutcome.Completed or FileRepoRunOutcome.NotSealed or FileRepoRunOutcome.BackupNotConfigured:
                    _backoffRuns = 0;
                    _backoffUntil = long.MinValue;
                    _sizeHeldUntil = long.MinValue;

                    // These two consume nothing and clear the backoff, so a journal that is past the size would otherwise bring a run every settling time.
                    // What was noted while the run was inside its steps is held as well: it can be the size.
                    if (result.Outcome is not FileRepoRunOutcome.Completed)
                    {
                        _sizeHeldUntil = now + GetLength(Spread(Interval));
                        _dueAt = Math.Max(_dueAt, _sizeHeldUntil);
                    }

                    // A run that stopped at its seal can only be tried again: one interval later, or for the trim.
                    candidate = result.Outcome is FileRepoRunOutcome.NotSealed
                        ? Math.Min(_sizeHeldUntil, now + GetLength(HousekeepingSchedule.TrimInterval))
                        : GetDueFromFindings(result, work, waitingDays, now);
                    break;

                case FileRepoRunOutcome.Canceled:
                    // One interval later, with no doubling: nothing failed. A backoff that is in force stays.
                    candidate = Math.Max(now + GetLength(Spread(Interval)), _backoffUntil);
                    break;

                default:
                    // The run did not complete: one interval later, doubled after each such run in a row.
                    _backoffRuns++;
                    _backoffUntil = now + GetLength(Spread(GetBackoff(_backoffRuns)));
                    candidate = _backoffUntil;
                    break;
            }

            long due = Math.Min(_dueAt, candidate);

            if (due is not NotDue)
                due = Math.Max(due, GetSettledAfterLastRun());

            _dueAt = due;
            SetCheckLocked(now);

            // As the property says it: a run that waits for a take of the lock has no time at which it is made.
            result.NextRunDue = due is NotDue || _isWaitingForTake ? null : ToSystemTime(due, now);
        }
    }

    // What a run that made its steps found, by the rows of the plan's table. Nothing of it is read from disk.
    private long GetDueFromFindings(FileRepoRunResult result, JournalRunWork work, List<JournalWaitingDay> waitingDays, long now)
    {
        long oneInterval = now + GetLength(Spread(Interval));
        long due = NotDue;

        // Rule 1, and the carry's P and Q lines: something that any run acts on, one interval later. Deletions in the carry that only a run with a
        // cut-off acts on make no run due where the rule gives scheduled runs none. Under a policy every run acts on them.
        if (work.SegmentHoldsLine || work.HasClosedInput || work.CarryHoldsWork ||
            (work.CarryHoldsUnreleasedWork && (result.HasBackupPolicy || _removalRule.Kind is not DeletedFileRemovalKind.Manual)))
        {
            due = oneInterval;
        }

        // Work a run can only try again: one interval later.
        if (result.Steps is { } steps &&
            (steps.RollbacksUnfinished > 0 || steps.UnreadableLostFiles > 0 || steps.UnreadableWaitingFiles > 0 || steps.LostFilesNotDeleted > 0 ||
             steps.WaitingFilesNotDeleted > 0 || steps.InputFilesLeft > 0 || steps.CutOffFailure is not null || FilesLeftAfterActing > 0))
        {
            due = Math.Min(due, oneInterval);
        }

        // Lost transactions, while a resolver is set. Without one they make no run due: nothing will answer.
        if (HasResolver && result.Steps is { } found)
        {
            // One that is not yet old enough: when it becomes old enough.
            if (found.NextLostFileDueIn is { } dueIn)
                due = Math.Min(due, now + GetLength(dueIn));

            // One that waits on an open add, or that the run could not resolve or could not delete, or a resolver that failed: one interval later.
            if (found.LostFilesWaiting > 0 || found.LostFilesNotResolved > 0 || found.ResolvedLostFilesNotDeleted > 0 || found.ResolverFailure is not null)
                due = Math.Min(due, oneInterval);
        }

        // A lost file whose files have all gone and that the run could not look at or delete: one interval later, with a resolver or without.
        if (_lostFlagged.Count > 0)
            due = Math.Min(due, oneInterval);

        // Touches that the run left: a group that kept a leftover, a group that it could not look at, a touch that it could not remove, and a
        // touched directory that it could not list: one interval later, as other work that a run can only try again. The touches of a file that
        // is still being added wait for the end of its add, which makes a run due by rule 1, as a variant operation does when it writes a touch.
        if (result.Steps is { TouchedGroups: var touched } &&
            (touched.GroupsLeftForNextRun > 0 || touched.GroupsNotReached > 0 || touched.TouchesNotRemoved > 0 || touched.ListingError is not null))
        {
            due = Math.Min(due, oneInterval);
        }

        // One interval later while there is work on a target: the run has only started it, and nothing but a run starts it again if it fails. Without a policy that is a
        // chain that a detach could not close.
        if (_owner.BackupTargets.IsRunDue)
            due = Math.Min(due, oneInterval);

        if (result.HasBackupPolicy)
        {
            // At the latest one day later, for the trim.
            due = Math.Min(due, now + GetLength(HousekeepingSchedule.TrimInterval));

            // Every waiting file is due, whatever the removal rule says.
            if (waitingDays.Count > 0)
                due = Math.Min(due, oneInterval);
        }
        else if (waitingDays.Count > 0)
        {
            // Deletions that wait in day folders, by the removal rule.
            switch (_removalRule.Kind)
            {
                case DeletedFileRemovalKind.After:
                    // When the oldest becomes due, by the time in the name of its waiting file, or the start of the day of a folder whose files
                    // are not known; not sooner than one interval. A folder dated ahead of the clock is due now: its files are moved to today's.
                    var utcNow = _time.GetUtcNow().UtcDateTime;
                    var oldest = DateTime.MaxValue;

                    foreach (var day in waitingDays)
                    {
                        // A time from a name is due one second later, as the cut-off counts it (see RepoRunCutOff.GetFirstDueInstant).
                        DateTime from;

                        if (day.Date > utcNow.Date)
                            from = utcNow;
                        else if (day.NotDueBefore == default)
                            from = day.Date;
                        else
                            from = RepoRunCutOff.GetFirstDueInstant(day.NotDueBefore);

                        // A delay so long that the deletion never becomes due, such as the longest time span there is, makes no run due.
                        if (_removalRule.Age >= DateTime.MaxValue - from)
                            continue;

                        var dueAt = from + _removalRule.Age;

                        if (dueAt < oldest)
                            oldest = dueAt;
                    }

                    if (oldest != DateTime.MaxValue)
                    {
                        long oldestDue = oldest <= utcNow ? now : now + GetLength(oldest - utcNow);
                        due = Math.Min(due, Math.Max(oldestDue, oneInterval));
                    }

                    break;

                case DeletedFileRemovalKind.OnceBackedUp or DeletedFileRemovalKind.AtCommit:
                    // One interval later: the callback is asked again; and under AtCommit every deletion is due.
                    due = Math.Min(due, oneInterval);
                    break;

                default:
                    // Under the manual rule no scheduled run can release them.
                    break;
            }
        }

        return due;
    }

    // Watches the lines that no run has consumed: past the size of the plan's 5.1 a run is due after the settling time, and under the manual schedule,
    // which makes no run, the housekeeping is reported as overdue, once until a run or a session start finds the lines back under the size.
    private void WatchJournalLength(long now, bool isSessionStart)
    {
        if (_schedule.IsManual)
        {
            if (!isSessionStart && Volatile.Read(ref _isOverdueNoted) is not 0)
                return;

            long length = _journal.UnconsumedLength;

            if (length <= HousekeepingSchedule.OverdueJournalLength)
            {
                Interlocked.Exchange(ref _isOverdueNoted, 0);
                return;
            }

            if (Interlocked.Exchange(ref _isOverdueNoted, 1) is 0)
                _owner.EnqueueHousekeepingOverdue(new(RepoHousekeepingOverdueReason.JournalTooLong, null, length));

            return;
        }

        long settled = now + GetLength(HousekeepingSchedule.SettlingTime);

        // A run is due by then already, or a backoff lasts longer, or the last run could not consume the lines and the next is due one interval after it: the
        // look would change nothing.
        if (Volatile.Read(ref _dueAt) <= settled || Volatile.Read(ref _backoffUntil) > settled || Volatile.Read(ref _sizeHeldUntil) > settled)
            return;

        // Not before a backoff is over: runs that fail consume nothing, so the lines pass the size because of them.
        if (_journal.UnconsumedLength > HousekeepingSchedule.OverdueJournalLength)
        {
            lock (_scheduleSync)
                MakeDueLocked(settled, isAfterBackoff: true);
        }
    }

    private TimeSpan Interval => _schedule.Interval ?? throw new InvalidOperationException("The manual schedule has no interval.");

    // The backoff after runs in a row that did not complete: one interval, doubled after each such run, up to one hour or the interval if that is
    // longer.
    private TimeSpan GetBackoff(int runs)
    {
        var interval = Interval;
        var max = interval > HousekeepingSchedule.MaxBackoff ? interval : HousekeepingSchedule.MaxBackoff;
        double ticks = interval.Ticks * Math.Pow(2, Math.Min(runs - 1, 62));

        return ticks >= max.Ticks ? max : TimeSpan.FromTicks((long)ticks);
    }

    // A time that is counted in intervals, lengthened by up to a tenth of itself and never shortened, so that many instances do not fall due together.
    private static TimeSpan Spread(TimeSpan time)
    {
        return time + TimeSpan.FromTicks((long)(time.Ticks * Random.Shared.NextDouble() / HousekeepingSchedule.SpreadDivisor));
    }

    private long GetLength(TimeSpan time) => RepoHousekeepingScheduler.ToReadings(_time, time);

    private DateTimeOffset ToSystemTime(long at, long now) => _time.GetUtcNow() + _time.GetElapsedTime(now, at);
}
