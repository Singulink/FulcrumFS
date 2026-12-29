namespace FulcrumFS;

/// <summary>
/// A point in the work of a transaction over the owner at which a test may observe progress, hold the work up, or throw from
/// <see cref="RepoTransactionFactory.StepHook"/> to leave what a failure at that point leaves. The hook is never set in production use.
/// </summary>
internal enum RepoTransactionStep
{
    /// <summary>
    /// An add has run its pipelines in the working directory and has not looked at the lock again, entered the journal, generated the ID of the new
    /// file or taken the file's lock yet.
    /// </summary>
    AddPipelineCompleted,

    /// <summary>
    /// An add holds the file's lock, its line is in the journal and has had its confirmed flush, and the group has not been created yet. An
    /// <see cref="IOException"/> thrown from the hook is taken for a failure to create the group.
    /// </summary>
    AddLineConfirmed,

    /// <summary>
    /// An add has moved its files into the group and has not flushed them yet. An <see cref="IOException"/> thrown from the hook is taken for a
    /// failure of the flush.
    /// </summary>
    AddFilesMoved,

    /// <summary>
    /// A commit, or <see cref="RepoTransaction.StageAsync"/>, has staged the transaction or found it staged by an earlier call, and has not looked
    /// at its token again or made the check that precedes a later database commit attempt yet.
    /// </summary>
    Staged,

    /// <summary>
    /// The delegate of a database commit has ended, by returning or by throwing. The commit has cleared the flag that says the database commit is
    /// running and has not looked yet for a dispose that came while it ran.
    /// </summary>
    DatabaseCommitEnded,

    /// <summary>
    /// The database commit of a commit has returned, and the commit has not gone to the journal yet.
    /// </summary>
    DatabaseCommitReturned,

    /// <summary>
    /// The journal has made the commit, in the transaction's own session or as a late commit, or the late commit has failed, or it has refused
    /// the commit of a stage, and the transaction has not been freed for its next batch yet.
    /// </summary>
    JournalCommitReturned,

    /// <summary>
    /// A dispose has found the database commit running and has not left its request for the commit yet.
    /// </summary>
    DisposeFoundDatabaseCommit,

    /// <summary>
    /// A dispose that found the database commit running has left its request for the commit and has not looked at the flag again yet.
    /// </summary>
    DisposeRequested,
}

/// <summary>
/// Begins the transactions of the one instance that owns a format version 3 repository, and holds what they share: the owner, the settings, the
/// generator of file IDs and the test hook.
/// </summary>
/// <remarks>
/// The repository has one of these for its owner, and <see cref="FileRepo.BeginTransactionAsync"/> hands out its transactions through it.
/// </remarks>
internal sealed class RepoTransactionFactory
{
    private readonly FileIdGenerator _idGenerator = new();
    private Exception? _lastClassifierFailure;
    private int _classifierFailureCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTransactionFactory"/> class.
    /// </summary>
    /// <param name="owner">The owner of the repository.</param>
    /// <param name="options">The settings, or <see langword="null"/> for the defaults.</param>
    public RepoTransactionFactory(RepoOwner owner, RepoTransactionOptions? options = null)
    {
        Owner = owner;
        Options = options ?? new RepoTransactionOptions();
        Deletions = new RepoDeletions(owner);
    }

    /// <summary>
    /// Gets the owner of the repository.
    /// </summary>
    public RepoOwner Owner { get; }

    /// <summary>
    /// Gets the deletion step that a commit makes for each of its deletions under removal at commit: the run's own (the plan's 7.3 and 5.4).
    /// </summary>
    public RepoDeletions Deletions { get; }

    /// <summary>
    /// Gets the settings.
    /// </summary>
    public RepoTransactionOptions Options { get; }

    /// <summary>
    /// Gets the number of times the classifier threw instead of answering.
    /// </summary>
    public int ClassifierFailureCount => Volatile.Read(ref _classifierFailureCount);

    /// <summary>
    /// Gets the last exception that the classifier threw instead of answering, or <see langword="null"/> if it never did.
    /// </summary>
    /// <remarks>
    /// The commit that asked the classifier throws the database's own exception, so it cannot carry this one. Each run's result reports it from
    /// here, with the count (the plan's 7.8); it is not an event.
    /// </remarks>
    public Exception? LastClassifierFailure => Volatile.Read(ref _lastClassifierFailure);

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoTransactionStep"/> with the transaction concerned. <see langword="null"/> in
    /// all production use.
    /// </summary>
    internal Action<RepoTransactionStep, RepoTransaction>? StepHook { get; set; }

    /// <summary>
    /// Gets or sets the test hook that gives the ID of each new file in place of the generator. <see langword="null"/> in all production use.
    /// </summary>
    internal Func<FileId>? FileIdHook { get; set; }

    /// <summary>
    /// Begins a transaction. It does no I/O, takes no lock and enters nothing in the journal: the transaction enters the journal at the first add,
    /// deletion or staging of each batch, once the instance holds the lock and has a session.
    /// </summary>
    /// <remarks>
    /// Begun eagerly, the first transaction of every instance would fail: its first add takes the lock for the first time, which starts a session,
    /// which ends every transaction that the journal has in memory.
    /// </remarks>
    public RepoTransaction Begin() => new(this);

    // The ID of a new file. An add calls this once its pipelines have run, so that a sequential ID goes by when the file was stored and an add whose
    // pipeline fails uses none.
    internal FileId CreateFileId()
    {
        if (FileIdHook is { } hook)
            return hook();

        return Options.FileIdMode is FileIdMode.Secure ? FileId.CreateSecure() : _idGenerator.CreateSequential();
    }

    internal void NoteClassifierFailure(Exception error)
    {
        Volatile.Write(ref _lastClassifierFailure, error);
        Interlocked.Increment(ref _classifierFailureCount);
    }
}
