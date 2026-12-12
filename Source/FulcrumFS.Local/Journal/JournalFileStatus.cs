namespace FulcrumFS.Journal;

/// <summary>
/// What the owner knows about a file that an unfinished transaction added: the transaction and its state.
/// </summary>
/// <param name="TransactionId">The ID of the transaction.</param>
/// <param name="Phase">The state of the transaction.</param>
/// <param name="IsReported">Whether a run has reported the transaction to the backup while it was staged.</param>
/// <param name="BeganTimestamp">The monotonic time at which the transaction began (see <see cref="JournalTransaction.BeganTimestamp"/>), which
/// says how long a lost file that lists the file has waited on it.</param>
internal readonly record struct JournalFileStatus(JournalTransactionId TransactionId, JournalFilePhase Phase, bool IsReported, long BeganTimestamp)
{
    /// <summary>
    /// Gets a value indicating whether a committed deletion of the file waits for the add to finish: the transaction that is adding the file is
    /// not staged, or is staged and no run has reported it.
    /// </summary>
    /// <remarks>
    /// A transaction that is being rolled back holds nothing up, and neither does one that is lost and has no lost file yet: a deletion of its
    /// file is carried out like that of a file that a lost file lists.
    /// </remarks>
    public bool HoldsDeletions => Phase is JournalFilePhase.Open || (Phase is JournalFilePhase.Staged && !IsReported);

    /// <summary>
    /// Gets a value indicating whether a database commit that references the file can still be made: the transaction is not staged or staged, or
    /// it is lost with no lost file yet, in which case a commit that was in flight can still land. A resolution does not ask about such a file.
    /// </summary>
    public bool CanStillBeReferenced => Phase is JournalFilePhase.Open or JournalFilePhase.Staged or JournalFilePhase.Lost;
}

/// <summary>
/// The state of the transaction that is adding a file, as the set of files of unfinished transactions reports it.
/// </summary>
internal enum JournalFilePhase
{
    /// <summary>
    /// The transaction is not staged: no database references the file.
    /// </summary>
    Open,

    /// <summary>
    /// The transaction is staged: a database commit may reference the file.
    /// </summary>
    Staged,

    /// <summary>
    /// The transaction is being rolled back: nothing can reference the file and its group is being removed.
    /// </summary>
    RollingBack,

    /// <summary>
    /// The transaction is lost and no run has written its lost file yet. Nobody knows whether its database commit happened, and one that was in
    /// flight can still land, so the file may or may not be referenced. The entry stops a resolution from asking about the file and stops nothing
    /// else.
    /// </summary>
    Lost,
}
