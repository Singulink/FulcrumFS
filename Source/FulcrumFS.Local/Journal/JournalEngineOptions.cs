namespace FulcrumFS.Journal;

/// <summary>
/// The settings of a <see cref="JournalEngine"/>, which the repository takes from its public options (see
/// <see cref="FileRepoOptions.ToJournalEngineOptions"/>): <see cref="LongestDatabaseCommit"/> is <see cref="FileRepoOptions.MaxDatabaseCommitTime"/>,
/// which is between 1 second and 7 days, <see cref="LongestTransactionIdle"/> is <see cref="FileRepoOptions.MaxTransactionIdleTime"/>, which is between
/// 1 minute and 7 days, and the other settings keep their defaults.
/// </summary>
internal sealed class JournalEngineOptions
{
    /// <summary>
    /// Gets the number of deletions a transaction holds in memory before it appends them to the journal, unflushed, and drops them.
    /// </summary>
    public int DeletionSpillThreshold { get; init; } = 1000;

    /// <summary>
    /// Gets the number of deletions that all transactions together hold in memory before a transaction that deletes one more appends its own to the
    /// journal, unflushed, and drops them, as it does past <see cref="DeletionSpillThreshold"/>.
    /// </summary>
    /// <remarks>
    /// The default is 100,000, which is a hundred transactions at the threshold of one. It bounds what many transactions that are open at the same time
    /// hold, each of which is below its own threshold. What it costs a transaction that writes its deletions out for it is the removal at its commit,
    /// which works from memory: a run carries those deletions out.
    /// </remarks>
    public int TotalDeletionSpillThreshold { get; init; } = 100_000;

    /// <summary>
    /// Gets the longest time from the last moment the library let a database commit start until the outcome of that commit is final. A transaction that
    /// stays staged for longer is ended as lost by a run, and a lost transaction is not put to the database before it has been lost for that long.
    /// </summary>
    /// <remarks>
    /// The default is 30 minutes. The setting covers only the time from the start of a database commit until its outcome is final, which is normally
    /// seconds, and not a whole transaction with its uploads. It is still to be set generously, and raised where the database can stall writes for
    /// longer than that while it goes on answering reads, as with a full transaction log or a storage outage: too short a value can lose a file, because
    /// the application is then asked about a file while a database commit that references it can still land. Too long a value only delays the tidying
    /// of the few files a failed commit leaves.
    /// </remarks>
    public TimeSpan LongestDatabaseCommit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets the longest time that a transaction that is not staged can go without a call. One that is idle for longer is rolled back by a run.
    /// </summary>
    /// <remarks>
    /// The default is 24 hours. The time is counted from the end of the last call that the transaction's caller made, and does not run while a call is
    /// under way (see <see cref="JournalEngine.BeginCall"/>).
    /// </remarks>
    public TimeSpan LongestTransactionIdle { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets the longest time the first step of a run goes on removing the groups of the rollbacks that it finishes on the strength of one
    /// confirmation that the instance owns the repository. Once that time has passed since the last confirmation, the step confirms again before
    /// the next group. Zero means a confirmation before each.
    /// </summary>
    /// <remarks>
    /// The default is one second. The step always confirms before the first group, whatever the age of an earlier confirmation.
    /// </remarks>
    public TimeSpan OwnershipRecheckInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Throws if a setting is out of range.
    /// </summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(OwnershipRecheckInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(DeletionSpillThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(TotalDeletionSpillThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LongestDatabaseCommit, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LongestTransactionIdle, TimeSpan.Zero);
    }
}
