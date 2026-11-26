namespace FulcrumFS.Journal;

/// <summary>
/// What the journal needs from the repository that owns it. The repository implements it; the journal's tests use a fake.
/// </summary>
/// <remarks>
/// <para>
/// The journal never calls a member while it holds the journal lock, which is a leaf, so an implementation is free to take its own locks. An implementation
/// must not call back into the journal from a member, but for the take of the lock, which starts a session of the journal.</para>
/// <para>
/// What the journal asks of the repository lock itself it asks of the hold that its session was started under (see
/// <see cref="IJournalLockHold"/>), and not of the host: an ownership check, and giving the lock up.</para>
/// <para>
/// <b>The report of a damaged file never throws and never runs application code.</b> The journal makes it in the middle of a session start, and a
/// run in the middle of its steps. An implementation therefore only notes the report, in a queue or a counter, and returns. What is noted is
/// turned into an event later, by an operation whose own work is done and whose locks are given up, never from inside the report. Raised from
/// inside it, a handler that throws would undo things: damage met by a session start would keep the repository from opening for as long as the
/// handler throws.</para>
/// </remarks>
internal interface IJournalHost
{
    /// <summary>
    /// Removes the group of a file that a transaction which is being rolled back added: takes the file's lock, moves the group out of the files
    /// directory and deletes it, and releases the lock. A group that cannot be moved gets the whole-file delete marker.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="lockWait">The longest time to wait for the file's lock: <see cref="Timeout.InfiniteTimeSpan"/> to wait until the token is
    /// cancelled, which a rollback and a run ask for, or a time, which a session start asks for, since it has one budget for everything it waits for
    /// (see <see cref="JournalEngine.StartSessionAsync"/>). Zero takes the lock only if it is free. A lock that is not had in that time gives
    /// <see cref="JournalGroupRemoval.Busy"/>.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the file's lock.</param>
    /// <remarks>
    /// <para>
    /// The file's lock is what orders a rollback against an add of the same transaction that is still in flight: an add holds it from before its
    /// line is appended until it returns, so the rollback removes the group only after the add has created it or failed.</para>
    /// <para>
    /// The wait for the file's lock observes the cancellation token. An exception other than a cancellation counts as
    /// <see cref="JournalGroupRemoval.Stuck"/>.</para>
    /// </remarks>
    ValueTask<JournalGroupRemoval> RemoveGroupAsync(Guid fileGuid, TimeSpan lockWait, CancellationToken cancellationToken);

    /// <summary>
    /// Makes sure that the instance holds the repository lock and has a session, waiting for the take for no longer than the usual access wait, a
    /// session start that the take causes included, and says what came of it. The journal asks for it in one place only: for a late commit,
    /// which is a commit after its database commit whose line could not be written in its own session.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the caller's wait and never a take.</param>
    /// <remarks>
    /// The journal never calls it while it holds the journal lock, and never from inside a session start or a run. A take starts a session of the
    /// journal, which the host does by calling the journal's session start, and the journal then appends to that session.
    /// </remarks>
    ValueTask<RepoLockResult> TryEnsureLockAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reports a segment or a carry of the journal that holds damage: content that is not a well-formed line and is not the end of a file. The
    /// journal goes on with the well-formed lines, and holds every transaction that they leave unfinished as lost.
    /// </summary>
    /// <param name="name">The name of the file.</param>
    /// <remarks>
    /// The call never throws and never runs application code: it only notes the report (see the remarks of <see cref="IJournalHost"/>). A file
    /// that stays damaged is reported each time it is read, so the same name can be reported more than once.
    /// </remarks>
    void ReportDamagedJournalFile(JournalFileName name);
}

/// <summary>
/// What became of the group of a file that the journal asked its host to remove.
/// </summary>
internal enum JournalGroupRemoval
{
    /// <summary>
    /// The group was moved out of the files directory. Deleting what was moved is the host's to finish and does not concern the journal.
    /// </summary>
    Removed,

    /// <summary>
    /// There is no group for the file, while the files directory itself could be read. A volume that has stopped answering must not be reported this way,
    /// because the journal then takes the file for dealt with.
    /// </summary>
    NotFound,

    /// <summary>
    /// The group is still in the files directory: it could not be moved, and the host has written the whole-file delete marker into it, or it could not
    /// be reached at all. The journal keeps the rollback unfinished and a later run tries again.
    /// </summary>
    Stuck,

    /// <summary>
    /// The file's lock could not be had within the time the journal allowed for it, so nothing was looked at: the group is as it was. The journal keeps
    /// the rollback unfinished and a later run tries again. Only a call that gives a time limit gets this.
    /// </summary>
    Busy,
}
