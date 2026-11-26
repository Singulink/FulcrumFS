#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS.Journal;

/// <summary>
/// The result of <see cref="JournalEngine.AddAsync"/>.
/// </summary>
internal enum JournalAddResult
{
    /// <summary>
    /// The file is in the set of files being added, and its line is in the journal and has had its confirmed flush. The caller may create the
    /// group.
    /// </summary>
    Added,

    /// <summary>
    /// The transaction had been ended, by a session start or by an earlier call. Nothing may be created for the file, and the state of the transaction
    /// says how it ended.
    /// </summary>
    TransactionEnded,

    /// <summary>
    /// The session of the transaction has ended, and the transaction with it. It had ended before the add, in which case nothing was written; or
    /// the append of the line failed; or the confirmed flush of the line was answered "not the owner" or "failed"
    /// (<see cref="JournalSession.EndReason"/> of <see cref="JournalTransaction.Session"/> says which). Nothing may be created for the file. A line
    /// that was written stays, which is harmless: a file that is listed and has no group is treated everywhere as not there, and the next session
    /// start rolls the transaction back.
    /// </summary>
    SessionEnded,
}

/// <summary>
/// The result of <see cref="JournalEngine.Delete"/>.
/// </summary>
internal enum JournalDeleteResult
{
    /// <summary>
    /// The deletion is held by the transaction and takes effect when it is staged and committed.
    /// </summary>
    Recorded,

    /// <summary>
    /// The transaction had been ended and the deletion was not recorded. The state of the transaction says how it ended.
    /// </summary>
    TransactionEnded,

    /// <summary>
    /// The session of the transaction has ended, and the transaction with it. The deletion counts for nothing: the next session start rolls the
    /// transaction back.
    /// </summary>
    SessionEnded,
}

/// <summary>
/// The result of <see cref="JournalEngine.DiscardAdd"/>.
/// </summary>
internal enum JournalDiscardResult
{
    /// <summary>
    /// The group of the file is gone or was never created, and the file has left the set of files being added. Its line stays in the journal, where
    /// it means nothing once the group is gone.
    /// </summary>
    Discarded,

    /// <summary>
    /// The group of the file could not be removed. The file stays in the set until its transaction is finished, so that a rollback removes it, and
    /// the transaction holds a deletion of the file, so that a commit sends the group through a run like any other deletion.
    /// </summary>
    DeletionRecorded,

    /// <summary>
    /// The transaction had been ended, or is staged. Nothing was changed: the file is in the set for as long as its transaction is unfinished.
    /// </summary>
    TransactionEnded,

    /// <summary>
    /// The session of the transaction has ended. Nothing was changed, the set of files included: the next session start rolls the transaction back.
    /// </summary>
    SessionEnded,
}

/// <summary>
/// The result of <see cref="JournalEngine.TryBeginAttempt"/>.
/// </summary>
internal enum JournalAttemptResult
{
    /// <summary>
    /// The transaction is staged, its session has not ended, the instance is the owner, and the start of the attempt has been noted. The database
    /// commit may run.
    /// </summary>
    Started,

    /// <summary>
    /// The transaction had been ended since it was staged, by a run or an earlier call. The database commit must not run, and the state of the
    /// transaction says how it ended: for a transaction that a run ended for its age, that is <see cref="JournalTransactionState.Lost"/>.
    /// </summary>
    TransactionEnded,

    /// <summary>
    /// The session of the transaction has ended, and the transaction with it, which was staged and is therefore lost. It had ended before the
    /// call, or the ownership check that precedes the attempt failed, in which case the note of the attempt has been taken back: no attempt was
    /// made. The database commit must not run.
    /// </summary>
    SessionEnded,
}
