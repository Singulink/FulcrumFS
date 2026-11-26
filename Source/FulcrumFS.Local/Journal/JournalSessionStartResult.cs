namespace FulcrumFS.Journal;

/// <summary>
/// What the journal's part of a session start found and did.
/// </summary>
internal readonly record struct JournalSessionStartResult
{
    /// <summary>
    /// Gets the number of transactions in memory that were not staged and were ended with the session before.
    /// </summary>
    public int Abandoned { get; init; }

    /// <summary>
    /// Gets the number of staged transactions in memory that were ended as lost with the session before.
    /// </summary>
    public int Lost { get; init; }

    /// <summary>
    /// Gets the number of transactions of the input that the start decided to roll back: those that the readable lines left not staged.
    /// </summary>
    public int TransactionsRolledBack { get; init; }

    /// <summary>
    /// Gets the number of transactions of the input that the start decided to hold as lost: those that the readable lines left staged, and,
    /// when the input holds damage, every one that they left unfinished but for one with a readable line that begins its rollback.
    /// </summary>
    public int TransactionsMadeLost { get; init; }

    /// <summary>
    /// Gets the number of rollbacks that the start finished: those it decided and those it found begun.
    /// </summary>
    public int RollbacksFinished { get; init; }

    /// <summary>
    /// Gets the number of rollbacks that the start could not finish, whose files are in the set of files: a file's lock was not had within the
    /// wait budget, or a group could not be removed. The first step of each run tries again.
    /// </summary>
    public int RollbacksUnfinished { get; init; }

    /// <summary>
    /// Gets the number of temporary files that the start found in the journal directory and removed.
    /// </summary>
    public int TemporaryFilesRemoved { get; init; }

    /// <summary>
    /// Gets the number of lost files: the names in their directory, under either extension. It is a count of names, as the count of a run is, and
    /// not of files that are unresolved. A transaction that this start made lost is not in it: it has no lost file until a run writes one. On
    /// Windows a lost file that a run has deleted while something else had it open keeps its name until that handle is closed, and is counted
    /// until then: the count is for a warning and is not made exact.
    /// </summary>
    public int LostFiles { get; init; }

    /// <summary>
    /// Gets how long the oldest of the lost files has been lost, by the system clock and the time in its name, and zero if there is none or if
    /// that time is ahead of the clock. The age is for a warning only: nothing is resolved or removed because of it.
    /// </summary>
    public TimeSpan OldestLostFileAge { get; init; }

    /// <summary>
    /// Gets a value indicating whether the input of the start held damage, in which case every transaction that the readable lines left
    /// unfinished was made lost, but for one with a readable line that begins its rollback. The files that hold the damage have been reported to
    /// the host.
    /// </summary>
    public bool IsDamaged { get; init; }

    /// <summary>
    /// Gets the number of bytes that the start read: the lengths of the files of its input.
    /// </summary>
    public long InputLength { get; init; }

    /// <summary>
    /// Gets the dates of the day folders that the start found in the directory of the waiting files, in order, for the schedule of the runs.
    /// </summary>
    public IReadOnlyList<DateTime>? WaitingDays { get; init; }

    /// <summary>
    /// Gets a value indicating whether the carry that the start left holds a line that a run can act on: a transaction that is finished and that
    /// no run has acted on, a lost one that has no lost file yet, a late commit, or a deletion that a run released and did not finish. A rollback
    /// that the start could not finish is not among them: the first step of a run tries it again from what is in memory.
    /// </summary>
    public bool CarryHoldsWork { get; init; }
}

/// <summary>
/// What a session start of the journal came to: the session it started, and what it found and did.
/// </summary>
/// <param name="Session">The session, which the caller keeps with the hold of the repository lock that it was started under, so that whoever gives
/// that hold up ends the session first.</param>
/// <param name="Result">What the start found and did, for the caller to hand on.</param>
internal readonly record struct JournalSessionStarted(JournalSession Session, JournalSessionStartResult Result);
