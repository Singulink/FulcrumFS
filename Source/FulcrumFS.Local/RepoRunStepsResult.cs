namespace FulcrumFS;

/// <summary>
/// How the steps of a housekeeping run in the repository ended (see <see cref="RepoHousekeeping.RunStepsAsync(RepoRunCutOff?, CancellationToken)"/>).
/// </summary>
internal enum RepoRunStepsOutcome
{
    /// <summary>
    /// Every step that applies to the repository was made.
    /// </summary>
    Completed,

    /// <summary>
    /// A backup policy is attached, and the run could not report: a lost file or the number of the last change set could not be read, there is no number left, or
    /// a group that an earlier run could not list still cannot be, all of which the run finds before its cut unless it comes about after that; or a group could
    /// not be listed, or the change set could not be committed. It consumed nothing. Or it made all of its steps with nothing to report, and could not find out
    /// the last change set to start the work on the targets with. <see cref="RepoRunStepsResult.NotSealed"/> says which, and
    /// <see cref="RepoRunStepsResult.Error"/> holds the failure.
    /// </summary>
    NotSealed,

    /// <summary>
    /// A backup policy is attached, and the instance has no backup services. The run made the first two steps and stopped there: it made no cut, read
    /// nothing of the journal and consumed nothing.
    /// </summary>
    BackupNotConfigured,

    /// <summary>
    /// The run did not start, because the instance does not hold the repository lock. A run never takes it.
    /// </summary>
    NotOwner,

    /// <summary>
    /// The run did not start, because another run is inside its steps, or an enumeration is reading its flags.
    /// </summary>
    RunInProgress,

    /// <summary>
    /// The run did not start, or stopped, because the instance was disposed.
    /// </summary>
    Disposed,

    /// <summary>
    /// The run stopped because an ownership check failed, its own or another operation's, whatever the reason, which ended the session, or
    /// because the instance started a new session meanwhile. It changed nothing after that and took nothing back.
    /// </summary>
    OwnershipLost,

    /// <summary>
    /// The run stopped because its caller cancelled it.
    /// </summary>
    Canceled,

    /// <summary>
    /// The run stopped on a failure that it could not go on from: a file of its input that could not be read, a carry, a lost file or a
    /// waiting file that could not be written, a segment that could not be created; or its session ended for a fault other than a failed
    /// ownership check, which is a failed append, a failed flush, or damage in the run's input. <see cref="RepoRunStepsResult.Error"/> holds
    /// the failure.
    /// </summary>
    Failed,
}

/// <summary>
/// What the steps of a housekeeping run did (see <see cref="RepoHousekeeping.RunStepsAsync(RepoRunCutOff?, CancellationToken)"/>). The result
/// that the public call hands out is built from this.
/// </summary>
/// <remarks>
/// A run that stopped part way says how far it got: the counts are of what it had done until then. Whatever it left is handled by the next run,
/// or by the next session start and the run after it, by the same rules, because every step goes by what the journal holds.
/// </remarks>
internal sealed class RepoRunStepsResult
{
    internal RepoRunStepsResult(RepoRunStepsOutcome outcome) => Outcome = outcome;

    /// <summary>
    /// Gets or sets how the steps ended.
    /// </summary>
    public RepoRunStepsOutcome Outcome { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the run counts as one that made its steps in the repository, whose time is recorded:
    /// <see cref="RepoRunStepsOutcome.Completed"/>, <see cref="RepoRunStepsOutcome.NotSealed"/> or <see cref="RepoRunStepsOutcome.BackupNotConfigured"/>.
    /// </summary>
    public bool MadeItsSteps => Outcome is RepoRunStepsOutcome.Completed or RepoRunStepsOutcome.NotSealed or RepoRunStepsOutcome.BackupNotConfigured;

    /// <summary>
    /// Gets or sets a value indicating whether the run entered its steps (see <see cref="RepoOwner.TryEnterRun"/>). A run that did not has done
    /// nothing, and its outcome says why.
    /// </summary>
    public bool HasEntered { get; internal set; }

    /// <summary>
    /// Gets or sets the failure that stopped the run, for <see cref="RepoRunStepsOutcome.Failed"/> and
    /// <see cref="RepoRunStepsOutcome.NotSealed"/>, or that ended its session;
    /// <see langword="null"/> otherwise.
    /// </summary>
    public Exception? Error { get; internal set; }

    /// <summary>
    /// Gets or sets the file of the run's input that could not be read, which ended the run as <see cref="RepoRunStepsOutcome.Failed"/> with its
    /// session alive and nothing consumed: a segment or the carry that was gone, could not be opened or read to its end, or changed while it was
    /// read. <see cref="Error"/> holds the failure. <see langword="null"/> otherwise.
    /// </summary>
    public JournalFileName? UnreadableInputFile { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions that the first step ended as lost because they had been staged for longer than the longest
    /// database commit.
    /// </summary>
    public int EndedOverAge { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions that the first step rolled back because they were not staged and had been idle for longer than the
    /// longest idle time. A transaction with nothing in the journal is never idle. The rollback of each is also one of those that the step went on to
    /// finish or left unfinished.
    /// </summary>
    public int RolledBackAsIdle { get; internal set; }

    /// <summary>
    /// Gets or sets the number of unfinished rollbacks that the first step finished.
    /// </summary>
    public int RollbacksFinished { get; internal set; }

    /// <summary>
    /// Gets or sets the number of rollbacks that are still unfinished after the first step: a group could not be removed.
    /// </summary>
    public int RollbacksUnfinished { get; internal set; }

    /// <summary>
    /// Gets or sets the number of entries of the working directory that the run could not delete, because something in them is open, or did not
    /// get to.
    /// </summary>
    public int TempEntriesLeft { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether a backup policy was attached when the run looked.
    /// </summary>
    public bool HasBackupPolicy { get; internal set; }

    /// <summary>
    /// Gets or sets the change set that the run sealed, or <see langword="null"/> if it sealed none.
    /// </summary>
    public ChangeSetReference? Sealed { get; internal set; }

    /// <summary>
    /// Gets or sets why the run sealed no change set although it had to, for <see cref="RepoRunStepsOutcome.NotSealed"/>.
    /// </summary>
    public NotSealedReason NotSealed { get; internal set; }

    /// <summary>
    /// Gets or sets why the second step resolved no lost file, if it resolved none, or <see cref="ResolutionSkipReason.None"/> if it resolved
    /// one. It means nothing for a run that did not enter its steps (see <see cref="HasEntered"/>), which leaves it at
    /// <see cref="ResolutionSkipReason.None"/>: the result of the run gives <see cref="ResolutionSkipReason.NotReached"/> for such a run.
    /// </summary>
    public ResolutionSkipReason ResolutionSkipped { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the second step found old enough to be resolved, those of transactions for which a late commit is
    /// noted left out.
    /// </summary>
    public int LostFilesDue { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files whose name was dated ahead of the clock, which the second step renamed to the current time.
    /// </summary>
    public int LostFilesRenamedFromAhead { get; internal set; }

    /// <summary>
    /// Gets or sets how long it was, when the run looked, until the first lost file that was not yet old enough to be resolved becomes old enough:
    /// among those that the second step listed and those that the run wrote. <see langword="null"/> if there was none, or if the instance has no
    /// resolver. The schedule makes a run due then (the plan's 7.7).
    /// </summary>
    public TimeSpan? NextLostFileDueIn { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that were due and that wait for a later run, because a file that they list can still come to be
    /// referenced: an unfinished transaction is adding it, or another lost file that lists it is not old enough yet. The resolver was asked
    /// nothing about them.
    /// </summary>
    public int LostFilesWaiting { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the second step resolved: the waiting file of their answers is in place, if they had any line to
    /// write, and the deletion of the lost file was tried.
    /// </summary>
    public int LostFilesResolved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that were resolved and could not be deleted. The next run resolves them again and writes the same
    /// lines again, which is harmless.
    /// </summary>
    public int ResolvedLostFilesNotDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that were due and that the second step could not resolve now, with the resolver not at fault: the
    /// lost file could not be read to its end, the group of a file that it lists could not be looked at, or the files directory could not be
    /// read. They are left for the next run.
    /// </summary>
    public int LostFilesNotResolved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of resolutions that wrote nothing because a late commit was noted for the transaction by the time of the move: the
    /// commit stands, and the lost file is read as committed by a run that reads the line.
    /// </summary>
    public int ResolutionsCrossedByLateCommit { get; internal set; }

    /// <summary>
    /// Gets or sets the number of files that the resolver answered Keep for, in the lost files that were resolved.
    /// </summary>
    public int FilesResolvedKept { get; internal set; }

    /// <summary>
    /// Gets or sets the number of files that the resolver answered Delete for, in the lost files that were resolved.
    /// </summary>
    public int FilesResolvedDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of files of the lost files that were resolved that were taken for deleted without a question: their group has the
    /// whole-file delete marker, or has no main file, which only an add that never returned to its caller leaves.
    /// </summary>
    public int FilesDeletedUnasked { get; internal set; }

    /// <summary>
    /// Gets or sets the number of files of the lost files that were resolved whose group was not in the files directory, which could be read: they
    /// were dropped without a question.
    /// </summary>
    public int FilesDropped { get; internal set; }

    /// <summary>
    /// Gets or sets the failure of the resolver in this run: what it threw, or an <see cref="InvalidOperationException"/> for an answer that it left
    /// unspecified or that is no answer, or for a block size below one. The lost file it was asked about is left as it is, and the run asks
    /// nothing more.
    /// </summary>
    public Exception? ResolverFailure { get; internal set; }

    /// <summary>
    /// Gets or sets how long the oldest unfinished transaction that a due lost file waits on has been open, by the monotonic clock: a transaction
    /// that is adding a file which the lost file lists. <see langword="null"/> if no lost file waits on one.
    /// </summary>
    public TimeSpan? OldestBlockingTransactionAge { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the run read into the map of unresolved files the last time it built it: at the second step, or
    /// again in the third, after the reading, when it has deletions to carry out. A lost file that had gone is not counted.
    /// </summary>
    public int LostFilesMapped { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether the run counted the lost files (see <see cref="LostFileCount"/>).
    /// </summary>
    public bool HasCountedLostFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files when the run was over, under either extension, if it counted them: a run counts them when it lists
    /// their directory, and lists it again at its end if it changed what is in it since. The count is judged for the warning about indeterminate
    /// files inside the steps.
    /// </summary>
    public int LostFileCount { get; internal set; }

    /// <summary>
    /// Gets or sets how long the oldest lost file had been lost when the run counted them, by the time in its name; zero if there is none or that
    /// time is ahead of the clock.
    /// </summary>
    public TimeSpan OldestLostFileAge { get; internal set; }

    /// <summary>
    /// Gets or sets the cut-off the run went by, which it worked out before its cut from the removal rule (see <see cref="DeletedFileRemoval"/>):
    /// under the manual rule the one it was given, with an instant later than the time of the run taken as that time.
    /// <see cref="RepoRunCutOff.None"/> if it had none or did not get to work it out.
    /// </summary>
    public RepoRunCutOff CutOff { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether the run asked the callback of the removal rule for an external backup. It is asked at most once in
    /// a run, and only when the journal holds something that a cut-off could release.
    /// </summary>
    public bool HasAskedLastBackupStart { get; internal set; }

    /// <summary>
    /// Gets or sets the failure of the callback of the removal rule for an external backup, if it threw, or answered a time later than the time of
    /// the run, which is an <see cref="InvalidOperationException"/> that says so. The run then had no cut-off and made its other steps.
    /// </summary>
    public Exception? CutOffFailure { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether the run made a cut. A run with nothing to consume makes none, and costs no I/O for the journal.
    /// </summary>
    public bool HasCut { get; internal set; }

    /// <summary>
    /// Gets or sets the number of temporary files that the run found in the journal directory when it listed it, and removed.
    /// </summary>
    public int TemporaryFilesRemoved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lines of the run's input: the carry that counted and the segments that the cut closed.
    /// </summary>
    public long InputLines { get; internal set; }

    /// <summary>
    /// Gets or sets the number of bytes of the run's input.
    /// </summary>
    public long InputLength { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions of the input that are committed, late commits not counted.
    /// </summary>
    public int Committed { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions of the input that were rolled back after a run had reported them.
    /// </summary>
    public int RolledBackAfterReport { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions of the input that have ended, whose lines were dropped.
    /// </summary>
    public int Ended { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions of the input that were unfinished in memory at the cut, whose lines were copied into the new
    /// carry as they are.
    /// </summary>
    public int UnfinishedCarried { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost transactions of the input whose lost file the run wrote and moved into place.
    /// </summary>
    public int LostFilesWritten { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost transactions of the input whose lost file was written already, by a run that was interrupted or by an
    /// instance that had lost the lock.
    /// </summary>
    public int LostFilesAlreadyWritten { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions of the input that were unfinished, staged and not in memory, which the run wrote as lost with
    /// the current time, or found written already under any time. They are among <see cref="LostFilesWritten"/> and
    /// <see cref="LostFilesAlreadyWritten"/>.
    /// </summary>
    public int AbandonedMadeLost { get; internal set; }

    /// <summary>
    /// Gets or sets the number of transactions of the input that were unfinished, not staged and not in memory, which the run carried as
    /// rollbacks and entered in memory for the first step of the next run.
    /// </summary>
    public int AbandonedRolledBack { get; internal set; }

    /// <summary>
    /// Gets or sets the number of late commits of the input: a <c>C</c> line and no other line of its transaction.
    /// </summary>
    public int LateCommits { get; internal set; }

    /// <summary>
    /// Gets or sets the number of late commits whose <c>C</c> line the run carried, because a lost file of the transaction is still there.
    /// </summary>
    public int LateCommitsCarried { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the run read as committed transactions, for late commits.
    /// </summary>
    public int LostFilesReadAsCommitted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files of late commits that hold damage. They are not read as committed: they stay lost files, for a
    /// resolution to put each of their well-formed lines to the database.
    /// </summary>
    public int DamagedLostFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the run had to read and could not: those of late commits, which are left for the next run, and
    /// those it read for the map of unresolved files, of which one at the second step keeps the step from resolving anything.
    /// </summary>
    public int UnreadableLostFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files of late commits that the run deleted, once it had acted on them and its carry was in place.
    /// </summary>
    public int LostFilesDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files of late commits that the run acted on and could not delete. The next run only tries the deletion
    /// again.
    /// </summary>
    public int LostFilesNotDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions the run read: in the lines of finished transactions, in the carry, in the lost files of late
    /// commits and in the waiting files that were due.
    /// </summary>
    public long DeletionLines { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions that the cut-off did not release, which the run filed in waiting files.
    /// </summary>
    public long DeletionsFiled { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that the run wrote and moved into place: one for each commit date among the deletions it did
    /// not release.
    /// </summary>
    public int WaitingFilesWritten { get; internal set; }

    /// <summary>
    /// Gets or sets the number of files whose group the run destroyed: moved out of the files directory and deleted, or deleted from the
    /// retained directory.
    /// </summary>
    public long FilesRemoved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions whose group was in neither the files directory nor the retained directory.
    /// </summary>
    public long FilesAlreadyGone { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions that wait for a transaction that is still adding the file.
    /// </summary>
    public long WaitingForAdd { get; internal set; }

    /// <summary>
    /// Gets or sets the number of carried deletions of files that are still readable and that the run did not carry out because it had no
    /// cut-off.
    /// </summary>
    public long NotReleased { get; internal set; }

    /// <summary>
    /// Gets or sets the number of groups that could not be moved out of the files directory and have the whole-file delete marker.
    /// </summary>
    public long StuckGroups { get; internal set; }

    /// <summary>
    /// Gets or sets the number of groups that left the files directory and could not be destroyed in the retained directory.
    /// </summary>
    public long RetainedNotDestroyed { get; internal set; }

    /// <summary>
    /// Gets or sets the number of groups in the retained directory that the run moved there or found there under a backup policy, where each stays until
    /// every target holds it.
    /// </summary>
    public long RetainedForBackup { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions that were not looked at because the file's lock could not be had in time.
    /// </summary>
    public long BusyFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions of which nothing could be found out, because the files directory or the retained directory could
    /// not be read.
    /// </summary>
    public long UnknownFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of deletions that the run passed over because an earlier one of the same run had already carried the same file
    /// forward.
    /// </summary>
    public long DuplicateLines { get; internal set; }

    /// <summary>
    /// Gets the number of deletions whose file has not been destroyed: those carried forward, whatever the reason, and under a backup policy those whose
    /// group is in the retained directory.
    /// </summary>
    public long DeletionsLeft => WaitingForAdd + NotReleased + StuckGroups + RetainedNotDestroyed + RetainedForBackup + BusyFiles + UnknownFiles;

    /// <summary>
    /// Gets or sets the number of day folders of waiting files that the run did not open, because nothing in them can be due by the cut-off.
    /// </summary>
    public int DayFoldersNotOpened { get; internal set; }

    /// <summary>
    /// Gets or sets the date of the oldest day folder that the run did not open, or <see langword="null"/> if it opened them all.
    /// </summary>
    public DateTime? OldestDayNotOpened { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files in the day folders the run opened that are not due yet.
    /// </summary>
    public int WaitingFilesNotDue { get; internal set; }

    /// <summary>
    /// Gets or sets the earliest time in the name of a waiting file that the run saw and that is not due yet, or <see langword="null"/> if there
    /// is none.
    /// </summary>
    public DateTime? EarliestNotDueTime { get; internal set; }

    /// <summary>
    /// Gets or sets the number of entries in the day folders the run opened that the repository did not write. They are not acted on, are
    /// left where they are, and keep their folder from being removed; a folder that holds nothing else holds no work.
    /// </summary>
    public int ForeignWaitingEntries { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that were in a day folder dated ahead of the clock and were moved to today's folder with the
    /// current time.
    /// </summary>
    public int WaitingFilesMovedFromAhead { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that were due and that the run carried out, whole.
    /// </summary>
    public int WaitingFilesRead { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that the run did not read again, because an earlier run of the session had carried them out
    /// and could not delete them. The run only tried their deletion again.
    /// </summary>
    public int WaitingFilesNotReadAgain { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that were due and that the run could not read: those it could not open, and those it could
    /// not read to their end. They are left for the next run.
    /// </summary>
    public int UnreadableWaitingFiles { get; internal set; }

    /// <summary>
    /// Gets the path of the first lost file or waiting file that the run had to read and could not, relative to the base directory of the repository
    /// and with <c>/</c> as the separator, or <see langword="null"/> if there was none. An unreadable file is not reported as damage, so this and
    /// <see cref="FirstUnreadableFileError"/> are the only places that say which file it is and why.
    /// </summary>
    public string? FirstUnreadableFile { get; private set; }

    /// <summary>
    /// Gets the failure that kept <see cref="FirstUnreadableFile"/> from being read, or <see langword="null"/> if there was none.
    /// </summary>
    public Exception? FirstUnreadableFileError { get; private set; }

    /// <summary>
    /// Notes a lost file or a waiting file that the run had to read and could not, and why. The first of a run is kept.
    /// </summary>
    internal void NoteUnreadable(string path, Exception error)
    {
        if (FirstUnreadableFile is null)
        {
            FirstUnreadableFile = path;
            FirstUnreadableFileError = error;
        }
    }

    /// <summary>
    /// Gets or sets the number of waiting files that were due and hold damage. No line of them was acted on as it stands: their well-formed
    /// lines were written as a lost file under a new transaction ID and the current time, and the waiting file is deleted with the others.
    /// </summary>
    public int DamagedWaitingFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that the run deleted, once it had carried them out and its carry was in place.
    /// </summary>
    public int WaitingFilesDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that the run carried out and could not delete, because something holds them. The next run only
    /// tries the deletion again.
    /// </summary>
    public int WaitingFilesNotDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of day folders that the run removed because they were empty.
    /// </summary>
    public int DayFoldersRemoved { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the deletion step flagged: it carried out the deletion of a file that they list.
    /// </summary>
    public int LostFilesFlagged { get; internal set; }

    /// <summary>
    /// Gets or sets the number of flagged lost files that the consume step deleted, because none of the files they list is still in the files
    /// directory without the whole-file delete marker.
    /// </summary>
    public int FlaggedLostFilesDeleted { get; internal set; }

    /// <summary>
    /// Gets or sets the number of the carry that the run moved into place, which is the highest number of its input, or <see langword="null"/>
    /// if it did not get that far.
    /// </summary>
    public long? CarryNumber { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lines in the new carry.
    /// </summary>
    public long CarryLines { get; internal set; }

    /// <summary>
    /// Gets or sets the number of <c>P</c> lines in the new carry: deletions that were released and are not finished.
    /// </summary>
    public long CarriedDeletions { get; internal set; }

    /// <summary>
    /// Gets or sets the number of files of the input that the run could not delete once its carry was in place. Each is left over by its
    /// number: it is never read again, and whoever lists the journal directory next deletes it.
    /// </summary>
    public int InputFilesLeft { get; internal set; }

    /// <summary>
    /// Gets what the run did with the touches and the touched groups (step 7, the plan's 7.5).
    /// </summary>
    public RepoTouchedGroupsResult TouchedGroups { get; } = new();
}
