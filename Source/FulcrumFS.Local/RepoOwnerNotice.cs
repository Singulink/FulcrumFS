#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS;

/// <summary>
/// What a <see cref="RepoOwnerNotice"/> is about.
/// </summary>
internal enum RepoOwnerNoticeKind
{
    /// <summary>
    /// A session start has finished. <see cref="RepoOwnerNotice.SessionStart"/> holds what it found.
    /// </summary>
    SessionStarted,

    /// <summary>
    /// A segment or a carry of the journal was read that holds damage: content that is not a well-formed line and is not the end of a file.
    /// Every transaction that its readable lines left unfinished is made lost. <see cref="RepoOwnerNotice.JournalFile"/> names it.
    /// </summary>
    DamagedJournalFile,

    /// <summary>
    /// A lost file was read that holds damage: content that a write cut short by a crash cannot explain. A run found it when it went to read the
    /// lost file as the committed transaction that a late commit made of it, and left it a lost file, of which no line was acted on; or deleted it, where
    /// the journal still had lines of the transaction (see <see cref="RepoOwnerNotice.IsLostFileDeleted"/>).
    /// <see cref="RepoOwnerNotice.LostFile"/> names it.
    /// </summary>
    DamagedLostFile,

    /// <summary>
    /// A waiting file that was due was read and holds damage. No line of it was acted on as it stands: its well-formed lines were written as a
    /// lost file, so that its files are indeterminate and not unaccounted for. <see cref="RepoOwnerNotice.WaitingFile"/> names it.
    /// </summary>
    DamagedWaitingFile,

    /// <summary>
    /// The housekeeping is overdue under <see cref="HousekeepingSchedule.Manual"/>: the lines that no run has consumed have passed
    /// <see cref="HousekeepingSchedule.OverdueJournalLength"/> (the plan's 7.7). <see cref="RepoOwnerNotice.Overdue"/> says so. It is queued once
    /// each time the length passes the size, and not again until a run has brought it back under.
    /// </summary>
    HousekeepingOverdue,

    /// <summary>
    /// An upgrade read a committed journal of format version 2 in the cleanup directory that failed validation. Its well-formed lines were written as
    /// a lost file, so that its files are indeterminate and not unaccounted for, and the journal was set aside, unchanged, in the leftovers directory
    /// (see <see cref="RepoUpgrade.LeftoversDirectoryName"/>). <see cref="RepoOwnerNotice.CleanupEntry"/> names it by the name it had in the cleanup
    /// directory; in the leftovers directory it has that name, or that name with a number after it if the name was taken there (see
    /// <see cref="RepoUpgradeResult.SetAside"/>).
    /// </summary>
    DamagedCleanupJournal,

    /// <summary>
    /// A call or the work on a backup target found damage in a group: a dangling or malformed alias, two entries of one variant, or no group where one has
    /// to be. <see cref="RepoOwnerNotice.GroupDamage"/> says what and where. That of a call is the call's own event, which the call raises at its end (see
    /// <see cref="RepoEvents.RaiseOwnCorruption"/>), and it is queued only by a call made from inside one of a run's own callbacks, where no handler may run.
    /// </summary>
    DamagedGroup,

    /// <summary>
    /// A run found the directory with the state of the backup targets missing from a repository that has sealed change sets, and created it again.
    /// </summary>
    MissingTargetsDirectory,
}

/// <summary>
/// Something the owner found in the middle of its own work that the repository turns into an event later: what a session start found, the
/// reports of a file of the journal that holds damage, and the housekeeping that is overdue under the manual schedule; and damage in a group that a
/// call made from inside one of a run's own callbacks or the work on a backup target found (see <see cref="RepoOwnerNoticeKind.DamagedGroup"/>).
/// </summary>
/// <remarks>
/// <para>
/// Nothing is raised where it is found. The journal reports a file from inside a session start, and a run from inside its steps, and a session
/// start finishes inside the take of the lock; a handler that ran there and threw would undo things. So the owner only queues a notice, which
/// never throws and runs no application code, and the notices are raised by the next operation that finishes its own work, once its locks are
/// given up (see <see cref="RepoEvents.RaiseQueued"/>).</para>
/// <para>
/// An event raised from a notice is not the raising operation's own: an exception from its handler does not fail that operation, and is listed in
/// the next run's result.</para>
/// <para>
/// The notices are not a log of events. Reports of files are handed out before the notices of session starts whatever happened first, and a
/// report of a file says "look at this file": it is the first report that was made of the file since the last one was taken (see
/// <see cref="RepoOwner.TryDequeueNotice"/>).</para>
/// <para>
/// A file of the journal that cannot be read for an input or output error is not damage, and is not reported here: the run that met it counts it
/// in its result, and the next run reads it again.</para>
/// </remarks>
internal readonly struct RepoOwnerNotice
{
    private RepoOwnerNotice(RepoOwnerNoticeKind kind, RepoSessionStart? sessionStart = null)
    {
        Kind = kind;
        SessionStart = sessionStart;
    }

    /// <summary>
    /// Gets what the notice is about.
    /// </summary>
    public RepoOwnerNoticeKind Kind { get; }

    /// <summary>
    /// Gets the name of the segment or the carry, for <see cref="RepoOwnerNoticeKind.DamagedJournalFile"/>; the default value otherwise.
    /// </summary>
    public JournalFileName JournalFile { get; private init; }

    /// <summary>
    /// Gets the name of the lost file, for the notices about one; the default value otherwise.
    /// </summary>
    public JournalLostFileName LostFile { get; private init; }

    /// <summary>
    /// Gets the name of the waiting file, for the notices about one; the default value otherwise. The folder that holds the file is that of the
    /// date of the time in its name.
    /// </summary>
    public JournalWaitingFileName WaitingFile { get; private init; }

    /// <summary>
    /// Gets the name of the entry of the cleanup directory of format version 2, for <see cref="RepoOwnerNoticeKind.DamagedCleanupJournal"/>;
    /// <see langword="null"/> otherwise.
    /// </summary>
    public string? CleanupEntry { get; private init; }

    /// <summary>
    /// Gets what the session start found, for <see cref="RepoOwnerNoticeKind.SessionStarted"/>; <see langword="null"/> otherwise.
    /// </summary>
    public RepoSessionStart? SessionStart { get; }

    /// <summary>
    /// Gets why the housekeeping is overdue, for <see cref="RepoOwnerNoticeKind.HousekeepingOverdue"/>; <see langword="null"/> otherwise.
    /// </summary>
    public RepoHousekeepingOverdueInfo? Overdue { get; private init; }

    /// <summary>
    /// Gets the damage in a group, for <see cref="RepoOwnerNoticeKind.DamagedGroup"/>; <see langword="null"/> otherwise.
    /// </summary>
    public RepoGroupDamage? GroupDamage { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the run that found the lost file damaged deletes it, for <see cref="RepoOwnerNoticeKind.DamagedLostFile"/>;
    /// <see langword="false"/> otherwise, and where the file is kept.
    /// </summary>
    public bool IsLostFileDeleted { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the instance goes on with the chains of the targets, for <see cref="RepoOwnerNoticeKind.MissingTargetsDirectory"/>;
    /// <see langword="false"/> otherwise.
    /// </summary>
    public bool AreChainsKept { get; private init; }

    internal static RepoOwnerNotice ForSessionStart(RepoSessionStart sessionStart) => new(RepoOwnerNoticeKind.SessionStarted, sessionStart);

    internal static RepoOwnerNotice ForDamagedJournalFile(JournalFileName journalFile)
    {
        return new(RepoOwnerNoticeKind.DamagedJournalFile) { JournalFile = journalFile };
    }

    internal static RepoOwnerNotice ForDamagedLostFile(JournalLostFileName lostFile, bool isDeleted = false)
    {
        return new(RepoOwnerNoticeKind.DamagedLostFile) { LostFile = lostFile, IsLostFileDeleted = isDeleted };
    }

    internal static RepoOwnerNotice ForDamagedWaitingFile(JournalWaitingFileName waitingFile)
    {
        return new(RepoOwnerNoticeKind.DamagedWaitingFile) { WaitingFile = waitingFile };
    }

    internal static RepoOwnerNotice ForHousekeepingOverdue(RepoHousekeepingOverdueInfo overdue)
    {
        return new(RepoOwnerNoticeKind.HousekeepingOverdue) { Overdue = overdue };
    }

    internal static RepoOwnerNotice ForDamagedCleanupJournal(string cleanupEntry)
    {
        return new(RepoOwnerNoticeKind.DamagedCleanupJournal) { CleanupEntry = cleanupEntry };
    }

    internal static RepoOwnerNotice ForMissingTargetsDirectory(bool areChainsKept)
    {
        return new(RepoOwnerNoticeKind.MissingTargetsDirectory) { AreChainsKept = areChainsKept };
    }

    internal static RepoOwnerNotice ForDamagedGroup(RepoGroupDamage damage) => new(RepoOwnerNoticeKind.DamagedGroup) { GroupDamage = damage };

    /// <summary>
    /// Returns what <see cref="RepoEvents.CorruptionDetected"/> is told of a notice of damage: for a file of the journal, the kind
    /// <see cref="RepoCorruptionKind.DamagedJournalFile"/> with the path of the file relative to the base directory and no file ID, and a message
    /// that says what was done about the file; for damage in a group, what <see cref="RepoGroupDamage.ToCorruptionInfo"/> makes of it; and for the state of the
    /// backup targets, the kind <see cref="RepoCorruptionKind.MissingBackupState"/> with the path of its directory.
    /// </summary>
    /// <exception cref="InvalidOperationException">The notice is not about damage: it is <see cref="RepoOwnerNoticeKind.SessionStarted"/> or
    /// <see cref="RepoOwnerNoticeKind.HousekeepingOverdue"/>.</exception>
    public RepoCorruptionInfo ToCorruptionInfo()
    {
        string path;
        string message;

        switch (Kind)
        {
            case RepoOwnerNoticeKind.DamagedJournalFile:
                path = JournalDirectory.GetRelativePath(JournalFile);
                message =
                    $"The journal file '{path}' holds damage. The transactions that its readable lines leave unfinished, but for those whose rollback " +
                    "had begun, are treated as lost, and their files are indeterminate until they are resolved.";
                break;

            case RepoOwnerNoticeKind.DamagedLostFile:
                path = JournalDirectory.GetRelativePath(LostFile);
                message = IsLostFileDeleted
                    ? $"The lost file '{path}' holds damage. Its transaction has committed and still has lines of its own in the journal, which the run goes " +
                      "by. None of the lines of the lost file is acted on, and it is deleted."
                    : $"The lost file '{path}' holds damage. It is kept, and none of its lines is acted on as it stands: its transaction stays lost, and " +
                      "the files that its well-formed lines name are indeterminate until they are resolved.";
                break;

            case RepoOwnerNoticeKind.DamagedWaitingFile:
                path = JournalDirectory.GetRelativePath(WaitingFile);
                message =
                    $"The waiting file '{path}' holds damage. None of its deletions was carried out as it stands: its well-formed lines were kept as a " +
                    "lost file, so the files they name are indeterminate until they are resolved.";
                break;

            case RepoOwnerNoticeKind.DamagedCleanupJournal:
                path = $"{CleanupDirectoryFormat.DirectoryName}/{CleanupEntry}";
                message =
                    $"The committed cleanup journal '{path}' that the upgrade from format version 2 found holds damage. Its well-formed lines were " +
                    "kept as a lost file, so the files they name are indeterminate until they are resolved, and the journal is set aside, " +
                    $"unchanged, in the directory '{RepoUpgrade.LeftoversDirectoryName}', under its name or, if that is taken there, its name with " +
                    "a number after it.";
                break;

            case RepoOwnerNoticeKind.DamagedGroup:
                return GroupDamage!.Value.ToCorruptionInfo();

            case RepoOwnerNoticeKind.MissingTargetsDirectory:
                path = $"{BackupDirectory.DirectoryName}/{BackupDirectory.TargetsDirectoryName}";
                message = $"The directory '{path}', which holds how far the backup of each target is, was missing. It was created again. ";

                if (AreChainsKept)
                {
                    message +=
                        "It was lost while the instance was running, which knows the chains of the targets and goes on with them. The state of a target is " +
                        "written again when the target gets its next changes. If the instance ends before that, the target gets a new chain with a new full " +
                        "backup.";
                }
                else
                {
                    message +=
                        "A target whose state it held gets a new chain with a new full backup. The chain that it had stays on the target, is not written to " +
                        "any more and can still be restored from.";
                }

                return new RepoCorruptionInfo(RepoCorruptionKind.MissingBackupState, path, message);

            default:
                throw new InvalidOperationException($"A notice of kind {Kind} is not about damage.");
        }

        return new RepoCorruptionInfo(RepoCorruptionKind.DamagedJournalFile, path, message);
    }
}

/// <summary>
/// What a session start found, which the owner hands on to the operation that raises the events for it.
/// </summary>
/// <remarks>
/// From this the events of the instance raise, once an operation's own work is done (see <see cref="RepoEvents"/>): <c>SessionRestarted</c>, unless
/// <see cref="IsFirstSession"/>; and the warning about indeterminate files that are unresolved, from
/// <see cref="JournalSessionStartResult.LostFiles"/> and <see cref="JournalSessionStartResult.OldestLostFileAge"/>, when the count crosses the
/// threshold; and <c>HousekeepingOverdue</c>, from the time of the last completed run that the repository records or, where it records none, from
/// its creation time (<see cref="HousekeepingOverdue"/>). The files of the journal that the start found damaged are notices of their own, queued
/// before this one. So are the committed journals of format version 2 that an upgrade made before the start found damaged; what the upgrades did
/// is in <see cref="Upgrades"/>.
/// </remarks>
internal sealed class RepoSessionStart
{
    internal RepoSessionStart(
        int number,
        Guid sessionId,
        JournalSessionStartResult journal,
        int tempEntriesLeft,
        bool isCleanupCutShort = false,
        DateTimeOffset? lastCompletedRun = null,
        DateTimeOffset utcNow = default,
        IReadOnlyList<RepoUpgradeResult>? upgrades = null,
        DateTime? created = null)
    {
        Number = number;
        SessionId = sessionId;
        Journal = journal;
        TempEntriesLeft = tempEntriesLeft;
        IsCleanupCutShort = isCleanupCutShort;
        LastCompletedRun = lastCompletedRun;
        Upgrades = upgrades ?? [];

        // Where no run is recorded, the creation time stands in for the last run in this test, and only here (decision 169). A creation time that is
        // later than now is never overdue, as a recorded time later than now counts as none.
        var since = lastCompletedRun ?? (created is { } createdUtc ? new DateTimeOffset(createdUtc, TimeSpan.Zero) : null);

        if (since is { } lastRun && utcNow - lastRun > HousekeepingSchedule.OverdueAge)
            HousekeepingOverdue = new(RepoHousekeepingOverdueReason.LastRunTooOld, lastRun, null);
    }

    /// <summary>
    /// Gets the number of the session among the sessions that this instance has started, from one.
    /// </summary>
    public int Number { get; }

    /// <summary>
    /// Gets a value indicating whether this is the first session of the instance, for which <c>SessionRestarted</c> is not raised.
    /// </summary>
    public bool IsFirstSession => Number is 1;

    /// <summary>
    /// Gets the session ID that the start wrote.
    /// </summary>
    public Guid SessionId { get; }

    /// <summary>
    /// Gets what the journal's part of the start did: the transactions it ended in memory, those of its input that it decided to roll back and
    /// to hold as lost, the rollbacks it finished and left, whether its input held damage, the count and the oldest age of the lost files, from
    /// its listing of their directory, and the day folders of the waiting files.
    /// </summary>
    /// <remarks>
    /// The count of lost files is a count of the names in their directory, under either extension. A transaction that the start itself made
    /// lost is not in it: it has no lost file until a run writes one.
    /// </remarks>
    public JournalSessionStartResult Journal { get; }

    /// <summary>
    /// Gets the date of the oldest day folder of waiting files, from the listing of their directory that the start made, or
    /// <see langword="null"/> if there is none.
    /// </summary>
    /// <remarks>
    /// Deletions are filed by day only by a run, so the age of a folder says how long deletions have waited for the removal rule, and not how
    /// long ago a run was made.
    /// </remarks>
    public DateTime? OldestDayFolder => Journal.WaitingDays is { Count: > 0 } days ? days[0] : null;

    /// <summary>
    /// Gets the number of entries of the working directory that are left: those that could not be deleted, because something in them is open, and
    /// those that the start did not get to because its time for deleting was up (see <see cref="IsCleanupCutShort"/>). They are deleted by the
    /// runs, each of which clears the working directory.
    /// </summary>
    public int TempEntriesLeft { get; }

    /// <summary>
    /// Gets a value indicating whether the start stopped deleting because its time for that was up (see
    /// <see cref="RepoOwnerOptions.SessionStartCleanupWait"/>). Every group that it removed is out of the files directory all the same; what is left
    /// is in the working directory and takes space until a run clears it.
    /// </summary>
    public bool IsCleanupCutShort { get; }

    /// <summary>
    /// Gets what the upgrades did that this start hands on, the oldest first: that of the take which made this start, if the repository needed one,
    /// after those of the takes before it that upgraded the repository, or carried the upgrade on, and failed before their own session start. Empty
    /// if there is none. Each is reported on its own (see <see cref="RepoEvents.RepositoryUpgraded"/>).
    /// </summary>
    public IReadOnlyList<RepoUpgradeResult> Upgrades { get; }

    /// <summary>
    /// Gets what the last upgrade that this start hands on did, or <see langword="null"/> if it hands none on: the repository was of format version 3
    /// with no upgrade under way, and no take before this one left a result. An upgrade that left entries it could not convert yet is not complete,
    /// and the next take carries it on.
    /// </summary>
    public RepoUpgradeResult? Upgrade => Upgrades.Count is 0 ? null : Upgrades[^1];

    /// <summary>
    /// Gets a value indicating whether the start left something that a run has to act on soon: a rollback that it could not finish, deleting that it
    /// cut short, or what an upgrade that it hands on converted (see <see cref="Upgrades"/>).
    /// </summary>
    public bool LeftUnfinishedWork => Journal.RollbacksUnfinished > 0 || IsCleanupCutShort || Upgrades.Any(upgrade => upgrade.LeftWorkForRun);

    /// <summary>
    /// Gets the time of the last completed run, as the start read it from the repository (see <see cref="RepoLastRunFile"/>), or
    /// <see langword="null"/> if none is recorded: no file, a file that could not be read or holds anything else, or a time later than the start.
    /// An upgrade records the time of the upgrade where the repository recorded none (see <see cref="RepoUpgrade"/>).
    /// </summary>
    /// <remarks>
    /// It is what the schedule makes the run that follows the start due by (the plan's 7.7): with none recorded, after the settling time. The
    /// creation time of the repository does not stand in for it here, only in the test of <see cref="HousekeepingOverdue"/>: a new repository has its
    /// first run after the settling time, and not one interval after it was created.
    /// </remarks>
    public DateTimeOffset? LastCompletedRun { get; }

    /// <summary>
    /// Gets why the housekeeping is overdue, if the start found it so: the last completed run is older than
    /// <see cref="HousekeepingSchedule.OverdueAge"/>; <see langword="null"/> otherwise.
    /// </summary>
    /// <remarks>
    /// Where the repository records no run (see <see cref="LastCompletedRun"/>), the creation time in its info file stands in for it (decision 169),
    /// and the info carries that time as the last completed run: a repository created more than a week ago whose housekeeping has never completed a
    /// run is overdue, and so is one whose recorded time was lost, which costs a report as well as one early run. A creation time later than the start
    /// is not overdue, and neither is a repository whose info file records no creation time and that records no run. An upgrade records its own time,
    /// so that a repository that was just upgraded is not reported overdue by the creation time of the repository of the earlier format.
    /// </remarks>
    public RepoHousekeepingOverdueInfo? HousekeepingOverdue { get; }
}

/// <summary>
/// Why a housekeeping run is due, as far as the owner and the operations over it know. The schedule is told of each as it is noted (see
/// <see cref="RepoOwner.RunDueNoted"/>), and the owner keeps what was noted until it is taken (see <see cref="RepoOwner.TakeRunDue"/>).
/// </summary>
[Flags]
internal enum RepoRunDue
{
    /// <summary>
    /// Nothing has been noted.
    /// </summary>
    None = 0,

    /// <summary>
    /// A session start has completed. A run always follows one, because a session start does the reading of a run and none of its acting: what
    /// its carry holds, the waiting files and the touches are acted on only by a run.
    /// </summary>
    SessionStarted = 1,

    /// <summary>
    /// A session start left something that brings the run forward (see <see cref="RepoSessionStart.LeftUnfinishedWork"/>).
    /// </summary>
    SessionStartLeftWork = 2,

    /// <summary>
    /// An operation left something for a run. Every operation that does so appends a line to the journal, which is what a schedule reads: a
    /// commit, a rollback or a dispose that left something or ended as lost, an add whose group got the delete marker, a transaction whose
    /// session ended. Two things that are not lines are noted in the same way: a variant operation, which writes a touch, and a change of policy.
    /// </summary>
    LeftByOperation = 4,

    /// <summary>
    /// A commit under <see cref="DeletedFileRemoval.AtCommit"/> left something it could not remove (the plan's 5.4): a run is due at once, but not
    /// sooner than the settling time after the last run ended.
    /// </summary>
    LeftByRemovalAtCommit = 8,
}
