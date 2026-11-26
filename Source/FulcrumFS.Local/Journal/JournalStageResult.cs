namespace FulcrumFS.Journal;

/// <summary>
/// What a staging came to. Each outcome says one thing: whether the database commit may run, and whether the transaction is staged or finished.
/// </summary>
internal enum JournalStageOutcome
{
    /// <summary>
    /// The line that says the transaction is staged has had its confirmed flush: it is on disk, and the instance was the owner by a check that
    /// began after it was. The transaction is staged and the database commit may run, once the check that precedes each attempt has passed (see
    /// <see cref="JournalEngine.TryBeginAttempt"/>).
    /// </summary>
    Staged,

    /// <summary>
    /// The staging was appended and confirmed, and the transaction was ended as lost while its confirmed flush was under way, by a run, because it
    /// had been staged for longer than the longest database commit. The database commit must not run. The transaction is finished and
    /// <see cref="JournalTransactionState.Lost"/>, its files are kept as indeterminate, and no commit is honoured for it, since none was started.
    /// </summary>
    BecameLost,

    /// <summary>
    /// The transaction had already been ended, by a session start or by an earlier call. Nothing was done, and the state of the transaction says how it
    /// ended.
    /// </summary>
    TransactionEnded,

    /// <summary>
    /// The session of the transaction has ended, and the transaction with it. The database commit must not run. Either the session had ended
    /// before the staging, in which case nothing was written; or the append of the staging failed; or its confirmed flush was answered "not the
    /// owner" or "failed" (<see cref="JournalSession.EndReason"/> of <see cref="JournalTransaction.Session"/> says which, and
    /// <see cref="JournalStageResult.Error"/> holds the failure, if there was one). The library rolls nothing back: the next session start decides
    /// from the journal, holds the transaction as lost if it reads the staging, and rolls it back if it does not.
    /// </summary>
    SessionEnded,
}

/// <summary>
/// The result of <see cref="JournalEngine.StageAsync"/>.
/// </summary>
/// <param name="Outcome">What the staging came to.</param>
/// <param name="Error">The failure that ended the session, for <see cref="JournalStageOutcome.SessionEnded"/>, if there was one.</param>
internal readonly record struct JournalStageResult(JournalStageOutcome Outcome, Exception? Error = null);
