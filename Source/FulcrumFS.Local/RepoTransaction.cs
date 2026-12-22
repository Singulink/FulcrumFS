namespace FulcrumFS;

/// <summary>
/// A transaction of a format version 3 repository over its owner: adds and deletions that take effect together when the transaction is committed
/// around the application's database commit, and that are undone, or kept as indeterminate, when it is not.
/// </summary>
/// <remarks>
/// <para>
/// <b>There is one kind of transaction.</b> The application's database commit is passed to
/// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>, so the library always knows whether a database commit was attempted,
/// and a rollback or a dispose never has to guess: a transaction that is not staged is rolled back; a staged one is rolled back if every database
/// commit attempt since its staging is known not to have committed; a staged one of which that is not known becomes lost, and its files are
/// indeterminate until a housekeeping run resolves them. <see cref="StageAsync"/> is for a framework that owns the database commit and offers
/// only hooks around it: the stage it hands out says what became of the database commit. <see cref="CommitWithoutDatabaseAsync"/> is for a
/// caller that has no database commit at all.</para>
/// <para>
/// <b>It enters the journal lazily.</b> Beginning a transaction does no I/O. The first add, deletion or staging of each batch makes sure of the
/// repository lock and only then begins the journal transaction of the batch: a session start, which every take of the lock makes, ends every
/// transaction that the journal has in memory. After a commit that succeeded the transaction is empty again, and its next add or deletion begins a
/// new batch with a transaction ID of its own.</para>
/// <para>
/// <b>A transaction does not outlive its session.</b> A session ends at a fault: a failed append to the journal, a failed flush of it, or a failed
/// ownership check. An add, a deletion and a commit on a transaction of a session that has ended throw a
/// <see cref="RepoTransactionFinishedException"/>, and the library does nothing more for the transaction: it rolls nothing back, stages nothing
/// again and makes no take of the lock on its account. The next session start reads the journal as it would after a crash, rolls back a transaction
/// that was not staged and keeps the files of a staged one as indeterminate. One thing crosses a session: a database commit that was in flight
/// when the session ended, and returns, is written as a late commit, which is tried once.</para>
/// <para>
/// <b>A dispose of the owner ends the session for good</b> (decision 155), and every transaction of the owner with it from the moment the dispose
/// is made: also one that never entered the journal, and one whose session the dispose has not ended yet. Its add, deletion, staging and commit
/// throw a <see cref="RepoTransactionFinishedException"/> whose reason is <see cref="RepoTransactionEndReason.SessionEnded"/>, or
/// <see cref="RepoTransactionEndReason.Lost"/> for one that was staged, as at any end of its session; never the
/// <see cref="ObjectDisposedException"/> of a take or a <see cref="RepoTransactionStagingException"/>, which says that the transaction is still
/// usable. A rollback or a dispose of it does nothing once the dispose of the owner has ended the session. Until then, while that dispose is
/// under way, a rollback still does its work in the session that is about to end, and the reason becomes
/// <see cref="RepoTransactionEndReason.RolledBack"/>, also where a call has reported another. That is safe, and it is not skipped: the journal's
/// rollback is what refuses a later commit of the stage (decision 157). A database commit that returns after the dispose is a late commit like any
/// other, whose take cannot be made.</para>
/// <para>
/// <b>The lock.</b> An add, a deletion and a commit make sure of the repository lock before anything else (<see cref="RepoOwner.EnsureLockAsync"/>
/// and <see cref="RepoOwner.TryEnsureLockAsync(CancellationToken)"/>). A commit whose database commit has returned, a rollback and a dispose make
/// no take: a take starts a session, and all that a new session does for a transaction of the one before is end it. The one take that a commit
/// after its database commit can cause is the journal's, for a late commit. A commit with nothing added and nothing deleted asks for nothing: the
/// delegate runs and nothing is written.</para>
/// <para>
/// <b>When it is finished.</b> A transaction object can be used again only after a commit that succeeded. A rollback, a dispose, the end of its
/// session, becoming lost and the rollback of an idle transaction by a run finish it: every later add, deletion and commit throws a
/// <see cref="RepoTransactionFinishedException"/> with the reason, and a rollback or a dispose does nothing and never throws. That holds for every
/// rollback, also one that has nothing to undo because the transaction's last batch committed. A database commit that throws does not finish it: the
/// transaction stays staged, and the commit can be made again.</para>
/// <para>
/// <b>A transaction that is not staged is rolled back by a run once it has been idle for too long</b> (the plan's 5.4, decision 177): when no call has
/// been under way for longer than <see cref="JournalEngineOptions.LongestTransactionIdle"/>. A call is under way from the moment it has the transaction's
/// lock until it gives it up, and says so to the journal at both ends, which decides between the call and the run (see
/// <see cref="JournalEngine.BeginCall"/>). A transaction that is not in the journal, because nothing was added or deleted through it yet
/// or because its last batch committed, is never idle: it holds nothing that a rollback would undo, and its object can be kept for as long as its
/// caller likes.</para>
/// <para>
/// <b>Threading.</b> The calls on one transaction are serialized by a lock of its own, which an add holds through its pipeline and a commit
/// through its database commit. A call made while the database commit is running is refused before it would wait for that lock (see
/// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>). A session start never waits for the lock: it ends the journal
/// transaction under the journal lock, and the transaction finds out at its next call, or from the journal.</para>
/// <para>
/// <b>Acting by path.</b> Nothing stops an instance that has lost the repository lock without knowing it except a check that is written down, so
/// each place here that creates, moves or removes something by path says which confirmed flush or check covers it: the group of an add (the
/// confirmed flush of its line), the removal of the group of an add that failed or was discarded (none, and why none is needed), the working
/// directories of an add (none: see <see cref="RepoFileAdd"/>), and removal at commit (a check before each group, as a run makes it).</para>
/// <para>
/// <b>Removal at commit</b> (the plan's 5.4). Under <see cref="DeletedFileRemoval.AtCommit"/>, a commit that stands removes the groups of the files
/// it deleted, after its line is confirmed and only while no backup policy is attached, which it reads in the read hold of
/// <see cref="RepoOwner.PolicyLock"/>. It runs outside the transaction's lock, never throws, and leaves for a run whatever it does not remove (see
/// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>).</para>
/// <para>
/// <b>Events</b> (the plan's 15.1; see <see cref="RepoEvents"/>). Every call raises what the owner has queued once its work is done and the
/// transaction's lock is released, whatever the call came to, such as what the session start of a take that it made found. An exception from
/// those handlers never comes out of the call: it is listed in the next run's result. A commit, in each of its forms, then raises its own event
/// if its late commit failed, and an exception from that handler comes out of the commit, which stands all the same. Two calls raise nothing: a
/// call that is refused because the database commit is running, which did nothing and may be made from inside the delegate, where the commit
/// holds the transaction's lock; and <see cref="RepoTransactionStage.ReportFailure"/>, a failure hook that returns at once. A call on another
/// transaction and a dispose of the owner are not refused there, and a delegate that makes one has what is queued raised inside it, while the
/// commit holds this transaction's lock.</para>
/// <para>
/// <b>A rollback raises no event of its own.</b> It finds no corruption: it reads nothing in a group, which it moves out whole (see
/// <see cref="RepoGroups.Remove"/>), and nothing of the journal but its memory. So the corruption that the plan lets a rollback raise as its own
/// event (15.1 rule 4, decision 74) never arises here, and a rollback raises only what is queued.</para>
/// <para>
/// Internal: <see cref="FileRepoTransaction"/> is the public transaction, built on this one.</para>
/// </remarks>
internal sealed partial class RepoTransaction : IAsyncDisposable
{
    // The value of the reason for which a call finished the transaction while none has.
    private const int NotEnded = -1;

    private readonly RepoTransactionFactory _factory;
    private readonly RepoOwner _owner;
    private readonly JournalEngine _engine;

    // Serializes the calls on the transaction. A semaphore and not an AsyncLock: taking it when it is free allocates nothing.
    private readonly SemaphoreSlim _sync = new(1, 1);

    // The journal transaction of the current batch, or null while the transaction has not entered the journal: before its first add or deletion, and
    // after each commit that succeeded. Read and written under the transaction's lock.
    private JournalTransaction? _journal;

    // The stage that StageAsync handed out for the current staging, while it is open, or null. It is cleared when the staging ends through a call
    // on the transaction or the stage; a staging that ended by the end of its session or by a run keeps it, and the transaction is finished then.
    // Read and written under the transaction's lock.
    private RepoTransactionStage? _stage;

    // Why the transaction is finished, where a call on it finished it or found it finished, or NotEnded. A transaction whose session ended, or that
    // a run ended as lost, has no reason here until a call on it has met that: the state of its journal transaction says how it ended. Written
    // under the transaction's lock. It is kept as one number so that the look from outside the lock (see EndReason) reads it whole.
    private volatile int _endedBy = NotEnded;

    // Set while the delegate of a database commit runs, and when a dispose came during that time. Each side sets its own flag with an interlocked
    // write and then reads the other's, so that at least one of the two sees the other.
    private InterlockedFlag _inDatabaseCommit;
    private InterlockedFlag _disposeRequested;

    internal RepoTransaction(RepoTransactionFactory factory)
    {
        _factory = factory;
        _owner = factory.Owner;
        _engine = factory.Owner.Journal;
    }

    /// <summary>
    /// Gets the owner of the repository that the transaction belongs to.
    /// </summary>
    public RepoOwner Owner => _owner;

    /// <summary>
    /// Gets the reason why the transaction is finished, or <see langword="null"/> if it can still be used. It is a look from outside the
    /// transaction's lock, so it can be out of date by the time it is used: the session of the transaction can end at any moment.
    /// </summary>
    public RepoTransactionEndReason? EndReason => TryGetEndReason(out var reason) ? reason : null;

    /// <summary>
    /// Gets the journal transaction of the current batch, or <see langword="null"/> while the transaction has not entered the journal. For the tests
    /// and for the stage object.
    /// </summary>
    internal JournalTransaction? Journal => _journal;

    // The reason that a call on the transaction finished it for, or found it finished for, or null if none did.
    private RepoTransactionEndReason? EndedBy
    {
        get {
            int endedBy = _endedBy;
            return endedBy is NotEnded ? null : (RepoTransactionEndReason)endedBy;
        }
        set => _endedBy = value is { } reason ? (int)reason : NotEnded;
    }

    /// <summary>
    /// Deletes a file when the transaction commits. Throws if the file does not exist.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="cancellationToken">A token that cancels the call before anything is recorded.</param>
    /// <remarks>See <see cref="TryDeleteAsync"/> for what a deletion does.</remarks>
    /// <exception cref="RepoFileNotFoundException">There is no such file: it never existed, its deletion has been carried out, or only the removal
    /// of its group is pending.</exception>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged, or its database commit is running.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait. Nothing was recorded.</exception>
    /// <exception cref="IOException">The repository cannot be reached. Nothing was recorded.</exception>
    public async ValueTask DeleteAsync(FileId fileId, CancellationToken cancellationToken = default)
    {
        if (!await DeleteCoreAsync(fileId, cancellationToken).ConfigureAwait(false))
            throw new RepoFileNotFoundException($"File ID '{fileId}' was not found in the repository.");
    }

    /// <summary>
    /// Deletes a file when the transaction commits, if the file exists, and says whether it did.
    /// </summary>
    /// <param name="fileId">The ID of the file.</param>
    /// <param name="cancellationToken">A token that cancels the call before anything is recorded.</param>
    /// <returns><see langword="true"/> if the file exists and its deletion is recorded, or the transaction added it and the add is now discarded;
    /// <see langword="false"/> if there is no such file, in which case nothing is recorded.</returns>
    /// <remarks>
    /// <para>
    /// The call checks that the file exists and holds the deletion in memory. Nothing is written: the deletions are written and made durable when
    /// the transaction is staged, which is before the application's database commit and all that is required. Until the transaction commits the
    /// file stays as it is, and a rollback forgets the deletion.</para>
    /// <para>
    /// <b>It never waits on a file that another open transaction is adding.</b> The deletion is recorded like any other, and takes effect whatever
    /// the order of the two commits. If the adding transaction rolls back, the deletion finds no file and is done.</para>
    /// <para>
    /// <b>Deleting a file that the current, unstaged batch of this transaction added</b> discards the add: the group is removed at once, under the
    /// file's lock. A group that cannot be removed gets the whole-file delete marker, and the transaction records a deletion of the file, so that
    /// a commit sends the group through a housekeeping run like any other deletion. A file that an earlier, committed batch of this transaction
    /// added is not its own in this sense: deleting it is an ordinary deletion.</para>
    /// <para>
    /// A file that is deleted twice is simply recorded twice, which is harmless: nothing searches the deletions.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged, or its database commit is running.</exception>
    /// <exception cref="TimeoutException">The repository lock could not be had within the usual access wait. Nothing was recorded.</exception>
    /// <exception cref="IOException">The repository cannot be reached. Nothing was recorded.</exception>
    public ValueTask<bool> TryDeleteAsync(FileId fileId, CancellationToken cancellationToken = default) => DeleteCoreAsync(fileId, cancellationToken);

    /// <summary>
    /// Ends the transaction without committing it. A dispose does the same.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the call while it waits for another call on the transaction to finish, which is the only
    /// time a cancellation is thrown. After that it cancels the waits of the rollback for the locks of the files it removes, which then leaves
    /// the rest to a housekeeping run and says so in its result.</param>
    /// <returns>What the journal's rollback came to (see <see cref="JournalRollbackOutcome"/>). For a transaction that is not in the journal, because
    /// it added and deleted nothing or because its last batch committed, that is <see cref="JournalRollbackOutcome.RolledBack"/>: there was
    /// nothing to undo.</returns>
    /// <remarks>
    /// <list type="bullet">
    /// <item><b>Not staged:</b> rolled back, since no database commit can have referenced its files.</item>
    /// <item><b>Staged, and no attempt can have committed</b> (the database commit was never called, or every attempt since the staging ended in
    /// an exception that the classifier called definite): rolled back. No group is removed before the line that begins the rollback has had its
    /// confirmed flush, which the call waits for whatever the token says. With the stage form an attempt is noted each time the stage is asked
    /// for, and it ends with a failure reported through the stage; one that is given no report counts as unknown.</item>
    /// <item><b>Staged, anything else:</b> lost. A line says so, and its files are indeterminate until a run resolves them.</item>
    /// <item><b>Committed,</b> with nothing added or deleted since: nothing to do. The commit stands.</item>
    /// <item><b>Its session has ended:</b> nothing is done and nothing is written. The journal decides at the next session start: a transaction
    /// that was not staged is rolled back, and a staged one is lost.</item>
    /// </list>
    /// <para>
    /// <b>In every case the transaction object is finished:</b> it can be used again only after a commit that succeeded, and a rollback ends
    /// that, whatever it found to undo. So a catch block that rolls back, or no catch block at all, is safe in every case. On a transaction that
    /// is finished already the call does nothing and does not throw.</para>
    /// <para>
    /// <b>A stage that is open ends with the rollback.</b> A rollback of a staging that was known not to have committed is accepted on those
    /// grounds whatever it comes to, also when the session or the staging had ended before it: the stage commits nothing after it. A staging
    /// that the rollback finds may have committed keeps its right to a late commit through its stage.</para>
    /// <para>
    /// <b>No take of the repository lock is made, and none is waited for.</b> A take starts a session, and all that a new session does for this
    /// transaction is end it.</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled while the call waited for another call on the transaction. Nothing was
    /// done.</exception>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running.</exception>
    public async ValueTask<JournalRollbackResult> RollbackAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfInDatabaseCommit();

        try
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await EndCoreAsync(RepoTransactionEndReason.RolledBack, callerKnowsNotCommitted: false, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Exit();
            }
        }
        finally
        {
            // What is queued, and nothing of its own: a rollback finds no corruption (see the remarks of the class).
            _owner.Events.RaiseQueued();
        }
    }

    /// <summary>
    /// Disposes the transaction, which ends it as <see cref="RollbackAsync"/> does, and never throws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It waits for a call on the transaction that is still running, and of a staged transaction that is known not to have committed for one
    /// confirmed flush. It makes no take of the repository lock.</para>
    /// <para>
    /// <b>A dispose that comes while the database commit is running</b> does not wait, which from inside the delegate would be a wait for itself.
    /// It is carried out by the commit once the delegate has ended: if the delegate returned, the database commit happened and the commit is made
    /// first; if it threw, the transaction is ended as any dispose of a staged transaction ends it.</para>
    /// <para>
    /// <b>Events.</b> Once the transaction's lock is released it raises what the owner has queued, and never throws a handler's exception (the
    /// plan's 15.1 rule 5): it is listed in the next run's result. A dispose that leaves its request to the commit raises nothing: it may be made
    /// from inside the delegate, where the commit holds the transaction's lock, and the commit raises once it is done.</para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (_inDatabaseCommit.IsSet)
        {
            // Each side of this writes its own flag with an interlocked write and then reads the other's, so at least one of the two sees the
            // other: the commit clears its flag when the delegate has ended and then looks for this request.
            _factory.StepHook?.Invoke(RepoTransactionStep.DisposeFoundDatabaseCommit, this);
            _disposeRequested.TrySet();
            _factory.StepHook?.Invoke(RepoTransactionStep.DisposeRequested, this);

            // Still running: the commit sees the request when the delegate has ended. Otherwise the delegate ended in between, and the commit
            // may have looked before the request was there: this goes on as any dispose does, which does nothing if the commit did see it.
            if (_inDatabaseCommit.IsSet)
                return;
        }

        await EnterAsync(CancellationToken.None).ConfigureAwait(false);

        try
        {
            await EndCoreAsync(RepoTransactionEndReason.Disposed, callerKnowsNotCommitted: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // A dispose runs inside "await using", often while another exception is in flight, and throws nothing. What is left of the
            // transaction is in the journal, where a run or the next session start finds it.
        }
        finally
        {
            Exit();
        }

        // Never throws: what is queued is all a dispose raises, as for a rollback.
        _owner.Events.RaiseQueued();
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK. Ends the transaction as a rollback and a dispose do, and as the rollback of a stage does,
    // which rolls a staged transaction back on the caller's word that the database did not commit (callerKnowsNotCommitted).
    //
    // ACTS BY PATH, inside the journal: the groups of the files that the transaction added are removed. What covers that is the journal's to see
    // to, and it does (see JournalEngine.RollbackAsync): nothing, for a transaction that was never staged, whose files nothing references and which
    // another owner rolls back as well; and the confirmed flush of the line that begins the rollback, for a staged one. No take of the lock is
    // made here, and of a transaction whose session has ended nothing is removed at all.
    private async ValueTask<JournalRollbackResult> EndCoreAsync(
        RepoTransactionEndReason reason, bool callerKnowsNotCommitted, CancellationToken cancellationToken)
    {
        var journal = _journal;

        // A stage that is open ends with the staging: the transaction is finished whatever the rollback comes to.
        _stage = null;

        if (journal is null)
        {
            if (EndedBy is not null)
                return new(JournalRollbackOutcome.AlreadyRolledBack);

            // A dispose of the owner has ended it with the session (decision 155), and the reason stays: nothing is done.
            if (_owner.IsDisposed)
            {
                EndedBy = RepoTransactionEndReason.SessionEnded;
                return new(JournalRollbackOutcome.SessionEnded);
            }

            // It is not in the journal: it never entered it, or its last batch committed. Nothing was written that could be undone, and the
            // object is finished all the same. A transaction object can be used again only after a commit that succeeded, and a rollback that
            // follows such a commit ends that like any other.
            EndedBy = reason;
            return new(JournalRollbackOutcome.RolledBack);
        }

        bool wasFinished = EndedBy is not null || journal.IsFinished;

        // Before the journal is called: a rollback finishes the transaction for its caller whatever it comes to, and also if it throws. And a
        // look from outside the transaction's lock never finds the journal's state ahead of the reason.
        //
        // A transaction that is finished already, because its session has ended or a run ended it as lost or idle, keeps the reason that says so. That
        // reason is noted here, as for every call that finds the transaction finished: the object stays finished after this call, also if a
        // stage then commits the staging late, which frees only a transaction that no call has ended.
        if (!wasFinished)
            EndedBy = reason;
        else
            EndedBy ??= GetEndReason(journal) ?? reason;

        // The journal does nothing for a transaction that is finished or whose session has ended, and says how it ended. A rollback of a staged
        // transaction on the grounds that it did not commit is accepted all the same, so that no commit is honoured for it after this call.
        var result = await _engine.RollbackAsync(journal, callerKnowsNotCommitted, cancellationToken).ConfigureAwait(false);

        if (!wasFinished && (result.IsLeftToRun || result.FilesAreIndeterminate))
            _owner.NoteRunDue(RepoRunDue.LeftByOperation);

        return result;
    }

    private async ValueTask<bool> DeleteCoreAsync(FileId fileId, CancellationToken cancellationToken)
    {
        ThrowIfInDatabaseCommit();

        try
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await DeleteEnteredAsync(fileId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Exit();
            }
        }
        finally
        {
            _owner.Events.RaiseQueued();
        }
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK.
    private async ValueTask<bool> DeleteEnteredAsync(FileId fileId, CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        ThrowIfStaged();

        await EnsureLockAsync(cancellationToken).ConfigureAwait(false);

        var fileGuid = fileId.Guid;

        if (_journal is { } own && _engine.IsOwnUnstagedAdd(own, fileGuid))
        {
            await DiscardOwnAddAsync(own, fileGuid, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (!FileExists(fileGuid))
            return false;

        var journal = EnterJournal();

        if (_engine.Delete(journal, fileGuid) is not JournalDeleteResult.Recorded)
            throw CreateEndedException(journal);

        return true;
    }

    // Discards an add of the current, unstaged batch: the group is removed at once by a rename into the working directory, under the file's lock.
    // The line of the add stays in the journal, where it means nothing once the group is gone.
    //
    // ACTS BY PATH, WITH NO OWNERSHIP CHECK: the group of the file is removed. None is needed. The journal has just said that the file is one
    // that this transaction added and has not staged, and that its session has not ended, so no database references the file; and an instance
    // that has taken the repository lock meanwhile read the transaction's lines with no staging among them and rolls the transaction back,
    // which removes the same group. The file's lock orders the removal against everything else that this instance does with the group.
    private async ValueTask DiscardOwnAddAsync(JournalTransaction journal, Guid fileGuid, CancellationToken cancellationToken)
    {
        JournalGroupRemoval removal;

        using (await _owner.FileLocks.LockAsync(fileGuid, cancellationToken).ConfigureAwait(false))
            removal = _owner.Groups.Remove(fileGuid);

        switch (_engine.DiscardAdd(journal, fileGuid, removal))
        {
            case JournalDiscardResult.Discarded:
                return;

            case JournalDiscardResult.DeletionRecorded:
                // The group could not be moved and has the whole-file delete marker, if that could be written. The transaction holds a deletion
                // of the file, so that a commit sends the group through a run like any other deletion and never reports it as added.
                _owner.NoteRunDue(RepoRunDue.LeftByOperation);
                return;

            default:
                // The session ended, or the transaction was ended, while the group was being removed. Nothing was changed in the journal's
                // memory: the next session start rolls the transaction back, and finds the group gone or removes it.
                throw CreateEndedException(journal);
        }
    }

    // Whether a file exists to a reader: its group is there and has no whole-file delete marker.
    private bool FileExists(Guid fileGuid)
    {
        if (_owner.Groups.GetState(fileGuid) is RepoGroupState.Live)
            return true;

        // A volume that has stopped answering reports every group as missing, and must not make a file look deleted.
        if (!_owner.Layout.FilesDirectory.Exists)
            throw new IOException("The repository's directories cannot be reached.");

        return false;
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK. Makes sure of the repository lock for an add or a deletion, and then that the transaction has
    // not ended meanwhile: a take, if one was made, has started a session, which ended the transaction.
    //
    // A lock that cannot be had is thrown as what the wait came to, unless the transaction has ended: then it says so, as a commit in the same
    // state does, with what the wait came to inside. That is a take that finds the owner disposed (decision 155), and a wait in which the session
    // ended, as when an instance that has not been used for a while fails its ownership check and the take that follows cannot be made.
    private async ValueTask EnsureLockAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _owner.EnsureLockAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && TryGetEndReason(out var reason))
        {
            throw new RepoTransactionFinishedException(reason, ex);
        }

        ThrowIfFinished();
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK, after the lock of the repository has been made sure of in the same call. Begins the journal
    // transaction of the batch if it has none: this is where the transaction enters the journal.
    private JournalTransaction EnterJournal()
    {
        return _journal ??= _engine.Begin();
    }

    // Takes the transaction's lock and begins the call, which Exit ends. A lock that is free is taken whatever the token says: the token cancels only
    // the wait for another call on the transaction, so that a rollback whose token is cancelled already still ends the transaction. Taking a free lock
    // allocates nothing.
    //
    // From here until Exit the transaction is not idle, however long the call takes. A run that found it idle first has ended it, and the call finds it
    // finished when it looks (see ThrowIfFinished), or does nothing if it is a rollback or a dispose.
    private async ValueTask EnterAsync(CancellationToken cancellationToken)
    {
        if (!_sync.Wait(0, CancellationToken.None))
            await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);

        // One that is not in the journal is never idle (see the remarks of the class).
        if (_journal is { } journal)
            _engine.BeginCall(journal);
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK, which it gives up. Ends the call that EnterAsync began: the transaction is idle from now on.
    private void Exit()
    {
        if (_journal is { } journal)
            _engine.EndCall(journal);

        _sync.Release();
    }

    private bool TryGetEndReason(out RepoTransactionEndReason reason)
    {
        if (EndedBy is { } ended)
        {
            reason = ended;
            return true;
        }

        // Ended from outside: its session ended, or a run ended it as lost or idle, under the journal lock and without a wait for this transaction's lock.
        // A dispose of the owner ends the session for good, and from the moment it is made (decision 155): before the dispose has ended the
        // session, and for a transaction that is not in the journal, which no session start would end.
        bool isOwnerDisposed = _owner.IsDisposed;
        var how = _journal is { } journal
            ? GetEndReason(journal, isOwnerDisposed)
            : isOwnerDisposed ? RepoTransactionEndReason.SessionEnded : null;

        reason = how.GetValueOrDefault();
        return how is not null;
    }

    // How a journal transaction came to its end where no call on this transaction has given a reason, or null if it has not ended. An owner that
    // has been disposed (isOwnerDisposed) counts as a session that has ended, also before the dispose has ended it.
    //
    // The state is read once, and then whether the session has ended: a session start changes the state only after the session has ended.
    //
    // - A committed state is not an end: it is the state of a commit that this transaction is making at this moment, between the journal's
    //   commit and the moment the transaction is freed for its next batch, and the transaction is about to be usable again.
    // - A transaction that was not staged has ended with its session: the state is still that of an open one until the next session start has
    //   been through memory, and that of an abandoned one after.
    // - A staged transaction whose staging was confirmed is lost, whether its session ended or a run ended it for its age: a database commit
    //   may have been started for it. One whose staging was not confirmed has ended with its session before any database commit could run, as
    //   a transaction that was not staged has: the call that made the staging says so itself, and this only covers a look from outside while
    //   that call is under way.
    // - The one rollback that the library makes by itself is a run's, of a transaction that was idle, and the journal transaction says that it was. It
    //   stays the reason when the session ends before the rollback is finished. Every other rollback comes with a reason that a call has given.
    private static RepoTransactionEndReason? GetEndReason(JournalTransaction journal, bool isOwnerDisposed = false)
    {
        var state = journal.State;
        bool isSessionEnded = isOwnerDisposed || journal.Session is { IsEnded: true };

        // After the state, which is changed once this is set.
        if (journal.IsRolledBackAsIdle)
            return RepoTransactionEndReason.Idle;

        return state switch
        {
            JournalTransactionState.Open => isSessionEnded ? RepoTransactionEndReason.SessionEnded : null,
            JournalTransactionState.Staged when !isSessionEnded => null,
            JournalTransactionState.Staged => journal.IsStagingConfirmed ? RepoTransactionEndReason.Lost : RepoTransactionEndReason.SessionEnded,
            JournalTransactionState.Committed => null,
            JournalTransactionState.Lost => RepoTransactionEndReason.Lost,
            JournalTransactionState.Abandoned => RepoTransactionEndReason.SessionEnded,
            _ => RepoTransactionEndReason.RolledBack,
        };
    }

    private void ThrowIfFinished()
    {
        if (TryGetEndReason(out var reason))
            throw new RepoTransactionFinishedException(reason);
    }

    // A transaction with an open stage is staged, also one whose batch has nothing in it and is therefore not in the journal.
    private void ThrowIfStaged()
    {
        if (_stage is not null || _journal is { State: JournalTransactionState.Staged })
        {
            throw new InvalidOperationException(
                "Nothing can be added to or deleted through a transaction while it is staged. Commit it again or roll it back.");
        }
    }

    // A call on the transaction from inside the delegate of its database commit would wait for the transaction's lock, which the commit holds
    // across the delegate: for itself. So it is refused before that wait, and so is a call that another thread makes beside the delegate.
    private void ThrowIfInDatabaseCommit()
    {
        if (_inDatabaseCommit.IsSet)
        {
            throw new InvalidOperationException(
                "The transaction cannot be used while its database commit is running. Do not call the transaction from inside the delegate passed to " +
                "its commit.");
        }
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK. The exception for an operation that the journal refused because the transaction had ended:
    // its session has ended, or a run ended it as lost. The reason is noted, so that every later call says the same, whatever the next session
    // start makes of the transaction in memory. Nothing is rolled back and no take is made: what is left of the transaction is in the journal,
    // for the next session start or a run.
    private RepoTransactionFinishedException CreateEndedException(JournalTransaction journal, Exception? innerException = null)
    {
        var reason = EndedBy ?? GetEndReason(journal, _owner.IsDisposed) ?? RepoTransactionEndReason.SessionEnded;

        EndedBy = reason;
        _owner.NoteRunDue(RepoRunDue.LeftByOperation);

        return new RepoTransactionFinishedException(reason, innerException ?? journal.Session?.EndError);
    }
}
