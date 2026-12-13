namespace FulcrumFS;

/// <content>
/// Staging, the commit around the application's database commit, the commit with no database commit, and the classifier. The stage form is in
/// RepoTransaction.Stage.cs.
/// </content>
internal sealed partial class RepoTransaction
{
    /// <summary>
    /// Commits the transaction around the application's database commit: stages it, runs the database commit, and commits. This is the normal and
    /// preferred way to commit.
    /// </summary>
    /// <param name="databaseCommit">The application's database commit. It is run once for each call, and only once the transaction is durably
    /// staged. It must not call this transaction.</param>
    /// <param name="cancellationToken">A token that cancels the call until the database commit is called, and that is passed to the database
    /// commit. Once the database commit has returned it is not observed.</param>
    /// <returns>What the journal's commit came to. The commit stands whatever the outcome (see <see cref="JournalCommitOutcome"/>). For
    /// <see cref="JournalCommitOutcome.LateCommitFailed"/> the call has raised the completion-failed event.</returns>
    /// <remarks>
    /// <para>
    /// <b>The rule for applications.</b> Every database commit that adds a reference to a file the transaction added, or removes the last
    /// reference to a file it deletes, happens inside this call. A transaction that is not staged can then be rolled back without asking anyone,
    /// and a deletion is durable before the reference to its file disappears.</para>
    /// <para>
    /// <b>In order:</b> the lock is made sure of; the transaction is staged, which appends its deletions and the line that says it is staged in
    /// one write, and waits for the confirmed flush of that write: the line is on disk, and the instance was the owner after it was; the check
    /// that precedes each attempt confirms that the transaction is still staged, that its session has not ended and, for every attempt but the
    /// one that the call which staged makes at once, that the instance is still the owner, and notes the start of the attempt; the delegate
    /// runs; and the line that commits the transaction is appended. A commit with nothing added and nothing deleted only runs the delegate.
    /// </para>
    /// <para>
    /// <b>What the library throws before the delegate runs</b> has a type of its own, so that a call site can tell "the database commit was not
    /// run" from an exception of the database commit itself: a <see cref="RepoTransactionFinishedException"/> if the transaction is finished, and
    /// a <see cref="RepoTransactionStagingException"/> if it is still usable, as it was before the call. The second is thrown for a repository
    /// lock that could not be had while the transaction's session has not ended: its inner exception is then the <see cref="TimeoutException"/>
    /// of the wait, which is never thrown as it is, because the database commit can throw one of its own. The one thing that has no type of its
    /// own is a cancellation seen before the delegate is called, which is not an attempt; the delegate can throw a cancellation too.</para>
    /// <para>
    /// <b>A staging that fails ends the transaction,</b> but for a cancellation seen before anything was appended: an append or a flush that
    /// fails, and a flush after which the instance is not the owner, end the session, and the transaction with it. The library stages nothing
    /// again and rolls nothing back. The unit of work is run again on a new transaction.</para>
    /// <para>
    /// <b>If the delegate throws,</b> its exception is rethrown and the transaction stays staged. What the classifier said about it is remembered:
    /// a staging starts as certainly not committed, an attempt that ends in an exception the classifier calls definite leaves it so, and any other
    /// end of an attempt makes it unknown for the rest of the staging. The call can be made again, which runs the delegate again and commits;
    /// that is the retry of a concurrency conflict, and the way to confirm a commit that was verified by other means. Or the transaction is
    /// rolled back or disposed, which acts on what was remembered.</para>
    /// <para>
    /// <b>Once the delegate has returned, the commit does not throw</b> and observes no cancellation. In its own session it makes no take of the
    /// lock: it appends its line, and waits for the confirmed flush of that line if the transaction holds a deletion. If the line cannot be
    /// written in the transaction's own session, because the session has ended, the append failed or the line was not confirmed, the commit is
    /// written as a late commit, which is its one further try: the journal makes the take of the lock for it, within the usual access wait, a
    /// session start that the take causes included, and appends the line to the session it then has. A transaction that a run ended as lost
    /// while the delegate was running is committed in the same way. If the late commit fails, nothing more is tried: the transaction stays lost,
    /// its files are indeterminate until they are resolved against the database, which holds the commit, and the result says so. The call
    /// returns all the same, and the transaction object is free for its next batch.</para>
    /// <para>
    /// <b>Events</b> (the plan's 15.1). Once the transaction's lock is released the call raises what the owner has queued, whatever it came to,
    /// with every handler's exception caught. If the late commit failed it then raises its own event, the completion that failed
    /// (<see cref="RepoEvents.TransactionCompletionFailed"/>), once, with the ID of the transaction and the failure. <b>An exception from that
    /// handler comes out of this call</b> and undoes nothing: the transaction is committed all the same and free for its next batch, and the
    /// library itself has thrown nothing (decision 14). A call site must not take an exception from a commit to mean that nothing was committed.
    /// </para>
    /// <para>
    /// <b>Removal at commit</b> (the plan's 5.4). Under <see cref="DeletedFileRemoval.AtCommit"/>, a commit that stands, in its own session or late,
    /// and whose line has had its confirmed flush, then removes the groups of the files it deleted, from the deletions that it still holds in memory,
    /// and only while no backup policy is attached, which it reads in the read hold of <see cref="RepoOwner.PolicyLock"/> that it keeps until it has
    /// stopped removing. That is done after the transaction's lock is released and before anything is raised. It waits for the policy lock for no
    /// longer than the usual access wait and for no file's lock at all, confirms ownership as a run does, and removes at most 1,000 groups. It
    /// never throws and observes no cancellation, and the result does not say what it removed. What it did not act on (a file whose lock is
    /// held, a file that another transaction is adding, what is past the cap) is still readable and stays in the journal for a run; so do the
    /// deletions that were written out early. A group that it had the lock of and could not move gets the whole-file delete marker, as from a
    /// run, and is no longer readable. The object is free for its next call, and a dispose of it returns, while the removal is still under way.
    /// </para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished: it was before the call, or its session ended while it was
    /// being staged, or a run ended it as lost, or the owner has been disposed. The database commit was not run.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository lock could not be had within the usual access wait. The database commit
    /// was not run, and the transaction is as it was before the call: open, or staged if an earlier call had staged it.</exception>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running already, or the transaction has a stage
    /// open (see <see cref="StageAsync"/>), whose staging is committed or rolled back through the stage. The database commit was not run.
    /// </exception>
    public ValueTask<JournalCommitResult> CommitAsync(Func<CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseCommit);
        return CommitCoreAsync(databaseCommit, static (commit, token) => commit(token), cancellationToken);
    }

    /// <summary>
    /// Commits the transaction around the application's database commit, which is given a state so that it needs no closure (see
    /// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>).
    /// </summary>
    public ValueTask<JournalCommitResult> CommitAsync<TState>(
        TState state, Func<TState, CancellationToken, Task> databaseCommit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseCommit);
        return CommitCoreAsync(state, databaseCommit, cancellationToken);
    }

    /// <summary>
    /// Commits a transaction that has no database commit at all: stages it and commits.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the call until the line that says the transaction is staged has been appended.</param>
    /// <returns>What the journal's commit came to (see <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>).</returns>
    /// <remarks>
    /// <para>
    /// <b>It must never be called after the application has committed its database by itself.</b> A failure between that database commit and
    /// this call rolls the transaction back, because it was never staged, and removes files that committed rows reference. A call site
    /// that has a database commit passes it to <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>.</para>
    /// <para>
    /// <b>It is refused on a transaction that is staged,</b> which is one that has been through
    /// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>: a database commit was attempted for it, and the library may
    /// know that it did not commit. Committing such a transaction here would carry out its deletions while the rows that reference those files
    /// are still in the database. A database commit that was verified by other means is confirmed through
    /// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/> with a delegate that only returns, which also makes the check
    /// that the transaction has not become lost.</para>
    /// <para>
    /// Once the transaction is staged the call runs to its end as the commit after a database commit does, and raises the same events.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished: it was before the call, or its session ended while it was
    /// being staged, or the owner has been disposed.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository lock could not be had within the usual access wait. The transaction is as
    /// it was before the call.</exception>
    /// <exception cref="InvalidOperationException">The transaction is staged: a database commit was attempted for it. It stays staged, and can be
    /// committed through <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/> or its stage, or rolled back.</exception>
    public ValueTask<JournalCommitResult> CommitWithoutDatabaseAsync(CancellationToken cancellationToken = default)
    {
        return CommitCoreAsync<object?>(null, null, cancellationToken);
    }

    private async ValueTask<JournalCommitResult> CommitCoreAsync<TState>(
        TState state, Func<TState, CancellationToken, Task>? databaseCommit, CancellationToken cancellationToken)
    {
        ThrowIfInDatabaseCommit();

        JournalTransaction? journal = null;
        JournalCommitResult result;

        try
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                // Only this transaction's own calls, which hold its lock, set the journal transaction, so the one the commit works on is this.
                journal = _journal;
                result = await CommitEnteredAsync(journal, state, databaseCommit, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sync.Release();
            }

            // The plan's 5.4: outside the transaction's lock, and before anything is raised. A commit with nothing in it deleted nothing.
            if (journal is not null)
                await RemoveAtCommitAsync(journal, result).ConfigureAwait(false);
        }
        finally
        {
            // The plan's 15.1 rules 1 and 3: the commit's work is done and its lock given up, whatever the call came to.
            _owner.Events.RaiseQueued();
        }

        // The plan's 15.1 rules 4 and 7: the call's own event, raised once and by this call only. An exception of its handler comes out of
        // the call and undoes nothing: the commit stands, and the transaction is freed for its next batch already.
        if (result.CompletionFailed)
            _owner.Events.RaiseTransactionCompletionFailed(journal!.TransactionId, result.Error!);

        return result;
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK. The journal transaction is the one that the lock was entered with; there is none if nothing
    // was added and nothing deleted since the last commit.
    private async ValueTask<JournalCommitResult> CommitEnteredAsync<TState>(
        JournalTransaction? journal, TState state, Func<TState, CancellationToken, Task>? databaseCommit, CancellationToken cancellationToken)
    {
        ThrowIfFinished();

        // While a stage is open, the staging is ended through the stage: a database commit run here would be one more attempt that the
        // framework which holds the stage knows nothing of.
        if (_stage is not null)
        {
            throw new InvalidOperationException(
                "The transaction has a stage open: its staging is committed or rolled back through the stage, not by a commit of the transaction.");
        }

        if (journal is null)
        {
            // Nothing added and nothing deleted since the last commit: the commit never reaches the journal or the owner, so it works while
            // the volume is away. The delegate runs and nothing is written.
            if (databaseCommit is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await RunDatabaseCommitAsync(null, state, databaseCommit, cancellationToken).ConfigureAwait(false);
            }

            return Committed(new JournalCommitResult(JournalCommitOutcome.Committed));
        }

        // The commit with no database commit is for a transaction that never had one. A staged transaction has been through a commit with a
        // database commit, which threw or was never reached, and the library may know that the database did not commit: committing it here
        // would carry out its deletions while their rows are still there. Only this transaction's own calls stage it, so the look is steady.
        if (databaseCommit is null && journal.State is JournalTransactionState.Staged)
        {
            throw new InvalidOperationException(
                "The transaction is staged: a database commit was attempted for it, so it cannot be committed as a transaction that has none. " +
                "Confirm its database commit through CommitAsync, or roll the transaction back.");
        }

        // The lock first. A take that is made here starts a session, and the transaction, which is of the session before, has ended.
        await EnsureLockBeforeDatabaseCommitAsync(cancellationToken).ConfigureAwait(false);

        // A transaction that is staged already is one whose database commit threw in an earlier call, or was never reached. A staging
        // that a database commit follows begins the first attempt itself: the confirmed flush of the staging is the ownership check of
        // that attempt, and of no later one.
        bool isAttemptBegun = false;

        if (journal.State is JournalTransactionState.Open)
        {
            isAttemptBegun = databaseCommit is not null;
            await StageJournalAsync(journal, isAttemptBegun, cancellationToken).ConfigureAwait(false);
        }

        _factory.StepHook?.Invoke(RepoTransactionStep.Staged, this);

        if (databaseCommit is not null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                // A cancellation seen before the delegate is called is not an attempt: the database commit did not run, and the staging
                // is still certainly not committed, which is what the journal is told about the attempt that the staging began. The
                // transaction stays staged. A commit that is asked for again begins an attempt of its own, with its own ownership
                // check: nothing of this call's confirmed flush covers it.
                if (isAttemptBegun)
                    _engine.ReportAttemptFailed(journal, isDefinite: true);

                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!isAttemptBegun)
                BeginAttempt(journal);

            await RunDatabaseCommitAsync(journal, state, databaseCommit, cancellationToken).ConfigureAwait(false);
        }

        // From here the commit does not throw and observes no cancellation: the database commit has returned.
        _factory.StepHook?.Invoke(RepoTransactionStep.DatabaseCommitReturned, this);

        // No take is made here. In the transaction's own session the journal appends the line, and confirms it if the transaction holds a
        // deletion. If the line cannot be written in that session, the journal makes the one late commit, with the take that it needs,
        // which is tried once. Nothing is kept to be written later, and no run writes a line on behalf of a commit.
        var result = await _engine.CommitAsync(journal).ConfigureAwait(false);

        _factory.StepHook?.Invoke(RepoTransactionStep.JournalCommitReturned, this);

        if (!result.IsCommitted)
        {
            // The journal refuses the commit of a transaction that is not committed for its caller: one that was rolled back, or that a
            // session start found not staged. Nothing of that kind can have happened while a database commit ran, and a staged transaction
            // whose session ended keeps its right to a late commit. So this is not expected of either commit; the commit with no database
            // commit says so, and the commit after a database commit, which never throws, hands the result on.
            if (databaseCommit is null)
                throw CreateEndedException(journal);

            return result;
        }

        return Committed(journal, result);
    }

    // What a commit that stands does next, in either form, before the transaction is freed for its next batch.
    private JournalCommitResult Committed(JournalTransaction journal, JournalCommitResult result)
    {
        // What the commit leaves for a run: its lines, which only a run consumes. A commit whose late commit failed has left a lost transaction,
        // which a run resolves.
        if (journal.HasLines)
            _owner.NoteRunDue(RepoRunDue.LeftByOperation);

        // Under AtCommit, what the removal at commit could not remove makes a run due sooner, once the removal has been made (see
        // RemoveAtCommitAsync).
        return Committed(result);
    }

    // A commit that succeeded leaves the transaction empty and free for its next batch, unless a call on it has finished it, as a rollback or a
    // dispose of a staged transaction does, after which a stage can still commit the staging late; or a dispose came while the database commit
    // ran, which finishes it now.
    private JournalCommitResult Committed(JournalCommitResult result)
    {
        if (EndedBy is null)
            _journal = null;

        if (_disposeRequested.IsSet)
            EndedBy = RepoTransactionEndReason.Disposed;

        return result;
    }

    // Stages the transaction, which a commit does before the database commit runs. It returns only when the transaction is staged and the line
    // that says so has had its confirmed flush: the line is on disk, and the instance was the owner by a check that began after it was. It
    // throws for everything else, by the table of the plan's 5.4:
    //
    // - the token was cancelled before anything was appended: the cancellation is thrown, and the transaction is still open with everything
    //   it held;
    // - its session had ended, the append failed, the flush failed, or the instance was not the owner after the flush: the session has ended,
    //   and the transaction with it. It is finished. Nothing is rolled back and nothing is staged again: the next session start decides from
    //   the journal, holds the transaction as lost if it reads the staging, and rolls it back if it does not;
    // - a run ended the transaction as lost while the flush was under way, because the flush outlasted the longest database commit: finished,
    //   and lost.
    //
    // In every case the database commit does not run.
    //
    // With a database commit to follow, the staging begins the first database commit attempt itself, in the hold of the journal lock in which
    // it is confirmed: its confirmed flush is the ownership check of that one attempt. The journal keeps nothing of it beyond that hold, so a
    // call that staged and did not run its database commit leaves no cover for the next call. The stage form stages in the same way before it
    // hands its stage out, and each later call for the same staging begins its attempt through BeginAttempt, which makes its own ownership
    // check.
    private async ValueTask StageJournalAsync(JournalTransaction journal, bool beginsAttempt, CancellationToken cancellationToken)
    {
        var result = beginsAttempt
            ? await _engine.StageAndBeginAttemptAsync(journal, cancellationToken).ConfigureAwait(false)
            : await _engine.StageAsync(journal, cancellationToken).ConfigureAwait(false);

        if (result.Outcome is not JournalStageOutcome.Staged)
            throw CreateEndedException(journal, result.Error);

        // The check for staged transactions that are over age is set if none is (the plan's 7.7, rule 2): one comparison while one is.
        _owner.NoteStaged();
    }

    // Makes sure of the repository lock for a commit before its database commit can run.
    //
    // A lock that cannot be had is thrown as the staging exception, with what the wait came to inside it, and never as the exception of the
    // take itself. The database commit can throw a timeout of its own, which may mean that it committed; a call site has to be able to tell the
    // two apart by type. That exception says that the transaction is as it was, which holds only if its session has not ended: an instance
    // that has not been used for a while waits here for an ownership check, and a volume that does not answer can hold that check up for
    // longer than the wait. If the session has ended, by that check or before it, the transaction has ended with it and says so. So does a
    // dispose of the owner, which is never a lock that could not be had (decision 155): it ends the transaction, and the look that says so comes
    // before the lock's status is looked at, whose being disposed always follows the owner's.
    private async ValueTask EnsureLockBeforeDatabaseCommitAsync(CancellationToken cancellationToken)
    {
        var result = await _owner.TryEnsureLockAsync(cancellationToken).ConfigureAwait(false);

        ThrowIfFinished();

        if (!result.IsHeld)
            throw CreateLockException(result);
    }

    private static RepoTransactionStagingException CreateLockException(RepoLockResult result)
    {
        Exception inner = result.Status switch
        {
            RepoLockStatus.Failed when result.Error is { } failure => failure,
            _ => new TimeoutException("The operation timed out attempting to get I/O access to the repository.", result.Error),
        };

        return new RepoTransactionStagingException(
            "The commit could not go on because the repository lock could not be had. The database commit was not run, and the transaction is " +
            "as it was: commit it again or roll it back.",
            inner);
    }

    // Makes the check that precedes a database commit attempt of a transaction that an earlier call staged, in which the journal also notes
    // when the attempt started: the transaction is still staged, its session has not ended, and the instance is still the owner by a check
    // made now. Only the attempt that a staging begins itself has the confirmed flush of that staging for its ownership check. Once a
    // transaction is lost, or its session has ended, no further database commit is started for it, which is what bounds the wait before a
    // lost transaction is put to the database. With the stage form it is made each time the stage is asked for again, for an attempt that
    // the library does not see.
    private void BeginAttempt(JournalTransaction journal)
    {
        if (_engine.TryBeginAttempt(journal) is not JournalAttemptResult.Started)
            throw CreateEndedException(journal);
    }

    // Runs the delegate of a database commit, with the transaction's lock held across it. If it throws, what the classifier says about the
    // exception is remembered and the exception is rethrown.
    private async ValueTask RunDatabaseCommitAsync<TState>(
        JournalTransaction? journal, TState state, Func<TState, CancellationToken, Task> databaseCommit, CancellationToken cancellationToken)
    {
        _inDatabaseCommit.TrySet();

        try
        {
            await databaseCommit(state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The flag is cleared before the request of a dispose is looked for, and a dispose leaves its request before it looks at the flag
            // again: whichever comes second sees the other (see DisposeAsync).
            _inDatabaseCommit.TryClear();
            _factory.StepHook?.Invoke(RepoTransactionStep.DatabaseCommitEnded, this);

            // A commit with nothing in it has no staging to remember anything for.
            if (journal is not null)
                _engine.ReportAttemptFailed(journal, IsDefiniteFailure(ex));

            if (_disposeRequested.IsSet)
            {
                // A dispose came while the delegate ran. It is made here, and must not replace the exception of the database.
                try
                {
                    await EndCoreAsync(RepoTransactionEndReason.Disposed, callerKnowsNotCommitted: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            throw;
        }

        // As above. The request is looked for when the transaction is freed for its next batch (see Committed).
        _inDatabaseCommit.TryClear();
        _factory.StepHook?.Invoke(RepoTransactionStep.DatabaseCommitEnded, this);
    }

    // Asks the classifier whether an exception proves that the database did not commit. Nothing is definite without a classifier; a cancellation
    // is never asked about, since the commit can have landed before the client gave up; and a classifier that throws has not answered.
    private bool IsDefiniteFailure(Exception exception)
    {
        if (exception is OperationCanceledException || _factory.Options.IsDefiniteDatabaseCommitFailure is not { } classifier)
            return false;

        try
        {
            return classifier(exception);
        }
        catch (Exception ex)
        {
            _factory.NoteClassifierFailure(ex);
            return false;
        }
    }
}
