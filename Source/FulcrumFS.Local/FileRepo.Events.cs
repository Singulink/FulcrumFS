namespace FulcrumFS;

/// <content>
/// The events. They are raised by the owner's events (see <see cref="RepoEvents"/>), which call each subscriber on its own.
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Occurs when the repository finds corruption: damage in a file group, such as a variant alias whose source data file is missing, or damage in a
    /// file of the repository's journal.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoCorruptionInfo"/> that describes the damage: damage in a file group, with its file ID,
    /// or damage in a file of the repository's journal, with the path of that file and no file ID. It is raised for each piece of damage that is found,
    /// in addition to whatever the operation that found it does about it, so that monitoring and repair tooling can observe it.</para>
    /// <para>
    /// <b>It is raised only after the work that found the damage is done.</b> Damage that a fetch, an open of a file or a variant operation found itself
    /// is that call's own event: it is raised at the end of the call, and an exception that a handler throws comes out of the call and undoes nothing,
    /// unless the call fails and throws its own exception. Damage that the repository's own work found, such as a housekeeping run, the open of the
    /// repository or the removal of the files that a commit deleted, is raised by the next operation that finishes, and what a handler throws for it is
    /// listed in the result of the next housekeeping run (see <see cref="FileRepoRunResult.EventHandlerExceptions"/>).</para>
    /// <para>
    /// Every subscriber is called, one by one, whatever the others throw. Several exceptions come out as one <see cref="AggregateException"/>, and a single
    /// one as itself.</para>
    /// <para>
    /// It is the one event that a read-only instance raises (see <see cref="OpenReadOnly"/>): for damage that a fetch or an open of a file found, at the
    /// end of that call. What a handler throws comes out of the call, and is dropped when the call fails, since a read-only instance has no housekeeping
    /// run to list it in. Damage in the repository's records is the owner's to report, and the enumeration of a read-only instance reports none.</para>
    /// </remarks>
    public event RepoEventHandler<FileRepo, RepoCorruptionInfo>? CorruptionDetected;

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoTransactionCompletionFailureInfo"/> with the ID of the transaction and the failure. A
    /// commit whose line could not be written in its own session is tried once more, as a late commit; the event says that the late commit failed too.
    /// The database holds the commit, and the transaction's files are kept as indeterminate until
    /// <see cref="FileRepoOptions.IndeterminateFileResolver"/> resolves them.</para>
    /// <para>
    /// It is raised once, by the commit call itself, at its end. <b>An exception that a handler throws comes out of the commit call and undoes
    /// nothing:</b> the transaction is committed all the same. Every subscriber is called, one by one, whatever the others throw. Several exceptions come
    /// out as one <see cref="AggregateException"/>, and a single one as itself.</para>
    /// </remarks>
    public event RepoEventHandler<IFileRepo, RepoTransactionCompletionFailureInfo>? TransactionCompletionFailed;

    /// <summary>
    /// Occurs when the number of transactions with an unknown outcome whose files are not resolved is high: at or over 100 the first time the instance
    /// counts them, and again each time a count reaches that number after a count that was under it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoUnresolvedFilesInfo"/> with the count, the age of the oldest, whether a resolver is set,
    /// and the failure of the last housekeeping run that asked it. The instance counts them when it opens the repository and in housekeeping runs. It
    /// is raised whatever the resolver, since a resolver that fails or keeps deferring is the commoner problem.</para>
    /// <para>
    /// It is raised by the next operation that finishes, or by the housekeeping run that counted, once the run is over. What a handler throws is listed
    /// in the result of the next housekeeping run (see <see cref="FileRepoRunResult.EventHandlerExceptions"/>).</para>
    /// </remarks>
    public event RepoEventHandler<FileRepo, RepoUnresolvedFilesInfo>? IndeterminateFilesUnresolved;

    /// <summary>
    /// Occurs when housekeeping is overdue: when the instance opens a repository whose last completed housekeeping run is more than a week old or
    /// which records no run and was created more than a week ago, and, under <see cref="HousekeepingSchedule.Manual"/>, when the records that no run
    /// has consumed grow past a size.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoHousekeepingOverdueInfo"/> that says which of the two it is. It needs no run: it is how a
    /// host that never runs housekeeping, or whose processes all exit before a scheduled run, finds out.</para>
    /// <para>
    /// It is raised by the next operation that finishes. What a handler throws is listed in the result of the next housekeeping run (see
    /// <see cref="FileRepoRunResult.EventHandlerExceptions"/>).</para>
    /// </remarks>
    public event RepoEventHandler<FileRepo, RepoHousekeepingOverdueInfo>? HousekeepingOverdue;

    /// <summary>
    /// Occurs when the instance starts a new session after its session ended, because its volume went away, a write to the journal failed, or it lost
    /// the repository's lock. It is not raised for the instance's first session.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and a <see cref="RepoSessionRestartInfo"/> with how many of the instance's transactions ended with the
    /// session before: abandoned, because they were not staged, or lost, because they were. It tells a host why its transactions just failed.</para>
    /// <para>
    /// It is raised by the next operation that finishes, once the new session has started. What a handler throws is listed in the result of the next
    /// housekeeping run (see <see cref="FileRepoRunResult.EventHandlerExceptions"/>).</para>
    /// </remarks>
    public event RepoEventHandler<FileRepo, RepoSessionRestartInfo>? SessionRestarted;

    /// <summary>
    /// Occurs when a housekeeping run ends, scheduled or called.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler receives the repository and the result of the run, which <see cref="LastRun"/> holds by then. It is raised once the run is over and
    /// the events that the run found have been raised, so the result lists what their handlers threw.</para>
    /// <para>
    /// The callers of <see cref="RunHousekeepingAsync(CancellationToken)"/> get the result once the handlers have returned: a handler that waits for
    /// something that a caller does with the result waits forever. A housekeeping call made from a handler is an ordinary one. The reports of two runs can
    /// overlap, and can come out of the order of the runs.</para>
    /// <para>
    /// What a handler throws is listed in the result of the next housekeeping run (see <see cref="FileRepoRunResult.EventHandlerExceptions"/>).</para>
    /// </remarks>
    public event RepoEventHandler<FileRepo, FileRepoRunResult>? HousekeepingRunCompleted;

    // The subscribers of each event, for the owner's events, which call each subscriber on its own.
    internal RepoEventHandler<FileRepo, RepoCorruptionInfo>? CorruptionDetectedHandler => CorruptionDetected;

    internal RepoEventHandler<IFileRepo, RepoTransactionCompletionFailureInfo>? TransactionCompletionFailedHandler => TransactionCompletionFailed;

    internal RepoEventHandler<FileRepo, RepoUnresolvedFilesInfo>? IndeterminateFilesUnresolvedHandler => IndeterminateFilesUnresolved;

    internal RepoEventHandler<FileRepo, RepoHousekeepingOverdueInfo>? HousekeepingOverdueHandler => HousekeepingOverdue;

    internal RepoEventHandler<FileRepo, RepoSessionRestartInfo>? SessionRestartedHandler => SessionRestarted;

    internal RepoEventHandler<FileRepo, FileRepoRunResult>? HousekeepingRunCompletedHandler => HousekeepingRunCompleted;
}
