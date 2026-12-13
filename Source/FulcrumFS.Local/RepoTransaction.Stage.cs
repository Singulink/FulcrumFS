namespace FulcrumFS;

/// <content>
/// The stage form of a commit, for a framework that owns the database commit and offers only hooks around it.
/// </content>
internal sealed partial class RepoTransaction
{
    /// <summary>
    /// Stages the transaction for a database commit that the caller makes itself, and hands out the stage that the hooks around that database
    /// commit end the staging through. Call it before every attempt at the database commit.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the call until the stage is handed out. A cancellation that is seen once the
    /// transaction has been staged is not an attempt: the stage is not handed out, the database commit must not run, and the transaction stays
    /// staged, as a commit whose token is cancelled before its database commit is called leaves it.</param>
    /// <returns>The stage of the current staging. A transaction that is staged with its stage open gets the same stage again.</returns>
    /// <remarks>
    /// <para>
    /// <b>The rule for applications</b> is that of every commit: every database commit that adds a reference to a file the transaction added, or
    /// removes the last reference to a file it deletes, happens between this call and the end of the stage.</para>
    /// <para>
    /// <b>The first call of a batch</b> stages the transaction as a commit does (see
    /// <see cref="CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/>): the lock is made sure of, the deletions and the line that
    /// says the transaction is staged are appended in one write, and the call waits for the confirmed flush of that write. That flush is the
    /// ownership check of the first attempt, whose start is noted when the stage is handed out.</para>
    /// <para>
    /// <b>Every later call for the same staging notes the start of another attempt</b> and returns the same stage: the lock is made sure of, and
    /// the check that precedes an attempt confirms that the transaction is still staged, that its session has not ended and that the instance is
    /// still the owner. That restarts the time after which a run ends the staging as lost, and a failure reported as definite holds only until
    /// it. An attempt that was noted and given no report makes the staging unknown. The same is done for a transaction that a commit around a
    /// database commit staged and left staged, whose stage is then handed out for the first time.</para>
    /// <para>
    /// <b>A batch with nothing added and nothing deleted</b> never reaches the journal or the lock, as a commit with nothing in it does not: its
    /// stage has nothing to commit, to undo or to remember.</para>
    /// <para>
    /// <b>What the library throws</b> it throws before the stage is handed out, and the database commit must then not run: a
    /// <see cref="RepoTransactionFinishedException"/> if the transaction is finished, which a staging that fails at its append or its flush, and
    /// a check before an attempt that fails, come to; and a <see cref="RepoTransactionStagingException"/> if the repository lock could not be had
    /// while the session goes on, in which case the transaction is as it was before the call.</para>
    /// </remarks>
    /// <exception cref="RepoTransactionFinishedException">The transaction is finished: it was before the call, or its session ended while it was
    /// being staged or at the check before the attempt, or a run ended it as lost.</exception>
    /// <exception cref="RepoTransactionStagingException">The repository lock could not be had within the usual access wait. The transaction is as
    /// it was before the call.</exception>
    /// <exception cref="InvalidOperationException">The database commit of the transaction is running.</exception>
    public async ValueTask<RepoTransactionStage> StageAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfInDatabaseCommit();

        try
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await StageEnteredAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sync.Release();
            }
        }
        finally
        {
            // The plan's 15.1 rules 1 and 3: raised once the lock is given up, whatever the call came to.
            _owner.Events.RaiseQueued();
        }
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK.
    private async ValueTask<RepoTransactionStage> StageEnteredAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();

        var journal = _journal;

        if (journal is null)
        {
            // Nothing added and nothing deleted since the last commit: as a commit with nothing in it, the staging never reaches the journal
            // or the owner, so it works while the volume is away. Nothing can be added while its stage is open.
            cancellationToken.ThrowIfCancellationRequested();
            return _stage ??= new RepoTransactionStage(this, null);
        }

        // The lock first. A take that is made here starts a session, and the transaction, which is of the session before, has ended.
        await EnsureLockBeforeDatabaseCommitAsync(cancellationToken).ConfigureAwait(false);

        if (journal.State is JournalTransactionState.Open)
        {
            // The staging begins the first attempt itself: its confirmed flush is the ownership check of that attempt.
            await StageJournalAsync(journal, beginsAttempt: true, cancellationToken).ConfigureAwait(false);
            _factory.StepHook?.Invoke(RepoTransactionStep.Staged, this);

            if (cancellationToken.IsCancellationRequested)
            {
                // Not an attempt: the stage is not handed out, so no database commit runs for it, and the staging is still certainly not
                // committed. The next call notes an attempt of its own, with its own ownership check.
                _engine.ReportAttemptFailed(journal, isDefinite: true);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        else
        {
            // Staged already: by an earlier call, whose stage is open, or by a commit around a database commit that threw or was never
            // reached. Another attempt is noted, with an ownership check made now.
            _factory.StepHook?.Invoke(RepoTransactionStep.Staged, this);
            cancellationToken.ThrowIfCancellationRequested();
            BeginAttempt(journal);
        }

        return _stage ??= new RepoTransactionStage(this, journal);
    }

    // The commit of a stage, which says that the database commit has happened (see RepoTransactionStage.CommitAsync). It waits for the
    // transaction's lock whatever happens and observes no cancellation.
    internal async ValueTask<JournalCommitResult> CommitStageAsync(RepoTransactionStage stage)
    {
        ThrowIfInDatabaseCommit();

        JournalCommitResult result;

        try
        {
            await EnterAsync(CancellationToken.None).ConfigureAwait(false);

            try
            {
                result = await CommitStageEnteredAsync(stage).ConfigureAwait(false);
            }
            finally
            {
                _sync.Release();
            }

            // As for the other commit forms (see CommitCoreAsync): removal at commit, outside the transaction's lock and before anything is
            // raised. A batch with nothing in it deleted nothing.
            if (stage.Journal is { } journal)
                await RemoveAtCommitAsync(journal, result).ConfigureAwait(false);
        }
        finally
        {
            // As for the other commit forms (see CommitCoreAsync): what is queued first, whatever the call came to, then the call's own event.
            _owner.Events.RaiseQueued();
        }

        if (result.CompletionFailed)
            _owner.Events.RaiseTransactionCompletionFailed(stage.Journal!.TransactionId, result.Error!);

        return result;
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK.
    private async ValueTask<JournalCommitResult> CommitStageEnteredAsync(RepoTransactionStage stage)
    {
        ThrowIfStageCommitted(stage);

        var journal = stage.Journal;

        if (journal is null)
        {
            // A batch with nothing in it: nothing to write, and nothing to refuse but a rollback through this stage, the caller's word that the
            // database did not commit. A staging that a rollback or a dispose of the transaction ended, or a dispose of the owner, may have
            // committed, and is committed as a late commit of a batch with something in it would be: the call returns, and the transaction
            // stays finished. The refusal says that the staging was rolled back, whatever reason the transaction itself has by then.
            if (stage.IsRolledBack)
                throw new RepoTransactionFinishedException(RepoTransactionEndReason.RolledBack);

            stage.IsCommitted = true;

            if (_stage != stage)
                return new JournalCommitResult(JournalCommitOutcome.Committed);

            _stage = null;
            return Committed(new JournalCommitResult(JournalCommitOutcome.Committed));
        }

        // No take is made here, and nothing is checked first: the journal decides. In the transaction's own session it appends the line, and
        // confirms it if the transaction holds a deletion. A staging that ended as lost, by the end of its session, a run, or a rollback or a
        // dispose of the transaction while a database commit may have happened, is committed late, with the take that that needs. And a
        // staging whose rollback was asked for on the grounds that its database commit did not happen is refused.
        var result = await _engine.CommitAsync(journal).ConfigureAwait(false);

        _factory.StepHook?.Invoke(RepoTransactionStep.JournalCommitReturned, this);

        if (!result.IsCommitted)
        {
            // Refused: the staging was rolled back, by this stage or by the transaction, on those grounds, so the transaction is finished and
            // says why.
            throw CreateEndedException(journal);
        }

        if (_stage == stage)
            _stage = null;

        stage.IsCommitted = true;

        return Committed(journal, result);
    }

    // The rollback of a stage, on the caller's word that the database did not commit (see RepoTransactionStage.RollbackAsync).
    internal async ValueTask<JournalRollbackResult> RollbackStageAsync(RepoTransactionStage stage, CancellationToken cancellationToken)
    {
        ThrowIfInDatabaseCommit();

        try
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await RollbackStageEnteredAsync(stage, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sync.Release();
            }
        }
        finally
        {
            // What is queued, and nothing of its own: a rollback finds no corruption (see the remarks of the class).
            _owner.Events.RaiseQueued();
        }
    }

    // MUST BE CALLED WITHIN THE TRANSACTION'S LOCK.
    private async ValueTask<JournalRollbackResult> RollbackStageEnteredAsync(RepoTransactionStage stage, CancellationToken cancellationToken)
    {
        ThrowIfStageCommitted(stage);

        // A stage that is neither the open one nor that of the batch a finished transaction ended with belongs to a staging that was
        // committed, which is said above. This covers what cannot otherwise be told apart: such a stage never ends a later batch.
        if (stage.Journal != _journal || (_stage != stage && !TryGetEndReason(out _)))
            throw new InvalidOperationException("The staging of the stage has ended, and the stage cannot be used again.");

        // Of a batch with nothing in it, this is all that remembers the caller's word: the journal knows nothing of it.
        stage.IsRolledBack = true;

        // The journal accepts the rollback in its first hold, whatever it comes to: also when the session has ended by then, which leaves
        // the rest to the next session start. No commit is honoured for the staging after it.
        //
        // A staging that had ended before this call is not thrown for, like any rollback of a finished transaction, and is not passed over
        // either: the caller's word that nothing committed is accepted for it in the same way, where the staging is lost or its session has
        // ended, and nothing else is done. Left out, a commit that the same stage makes afterwards would be honoured as a late commit, and
        // would carry out the deletions of a transaction whose database commit did not happen. The transaction stays lost, for a resolver.
        return await EndCoreAsync(RepoTransactionEndReason.RolledBack, callerKnowsNotCommitted: true, cancellationToken).ConfigureAwait(false);
    }

    // The report of a failed database commit through a stage (see RepoTransactionStage.ReportFailure).
    //
    // It takes no lock of the transaction: a failure hook must not wait for another call, which a pipeline or a wait for the repository lock can
    // hold for long, nor deadlock on a lock that the caller's own flow holds. The journal records the report in a hold of its lock, which orders
    // it against the check before an attempt and against a rollback, and only for a staging that is still staged in a session that goes on: a
    // report on a staging that has ended does nothing. The classifier is asked first, outside every lock, since it is the application's code.
    internal void ReportStageFailure(RepoTransactionStage stage, Exception exception)
    {
        // A batch with nothing in it has no staging to remember anything for, and one whose staging has ended is not asked about.
        if (stage.Journal is not { IsFinished: false } journal || stage.IsCommitted)
            return;

        _engine.ReportAttemptFailed(journal, IsDefiniteFailure(exception));
    }

    private static void ThrowIfStageCommitted(RepoTransactionStage stage)
    {
        if (stage.IsCommitted)
            throw new InvalidOperationException("The staging of the stage has been committed through it, and the stage cannot be used again.");
    }
}
