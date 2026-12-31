namespace FulcrumFS;

/// <summary>
/// Represents a transactional file repository stored in a local directory.
/// </summary>
/// <remarks>
/// <para>
/// Code that only uses a repository, rather than creating, configuring and housekeeping it, can depend on <see cref="IFileRepo"/> instead, or on
/// <see cref="IReadOnlyFileRepo"/> where it only reads, so that another implementation can replace this one. The members that return local types, such
/// as <see cref="RepoFileInfo"/> with its path, implement the interface members explicitly.</para>
/// <para>
/// <b>Opening.</b> One instance at a time owns a repository, by holding the repository's lock while it is in use. The first operation of the
/// application takes the lock, which opens the repository; <see cref="EnsureCreatedAsync(CancellationToken)"/> and
/// <see cref="EnsureInitializedAsync(CancellationToken)"/> do the same at a time the application chooses, and the first one creates the repository. An
/// operation waits for the lock for up to <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>, and throws a <see cref="TimeoutException"/> when it
/// cannot have it. A repository of format version 1 or 2 is upgraded in place when the instance opens it.</para>
/// <para>
/// <b>Housekeeping</b> consumes the records that transactions leave, removes deleted files as <see cref="FileRepoOptions.DeletedFileRemoval"/> says,
/// and resolves indeterminate files. The instance runs it in the background while it is open (see <see cref="FileRepoOptions.Housekeeping"/>), and
/// <see cref="RunHousekeepingAsync(CancellationToken)"/> runs it on request. <see cref="LastRun"/> and <see cref="HousekeepingRunCompleted"/> report
/// each run.</para>
/// <para>
/// <b>A callback of a housekeeping run,</b> such as the callback of the removal rule or the resolver of indeterminate files, may use the repository,
/// but cannot open it: a new session waits for the run, and the run waits for the callback. If the instance's session has ended, an operation that
/// such a callback makes, or that work which the callback started makes while the callback is still running, throws an
/// <see cref="InvalidOperationException"/> at once instead of waiting. A commit reports it as it reports a repository that it cannot reach.</para>
/// <para>
/// <b>Events</b> are synchronous, and are told which repository raised them. An event is raised only once the work that raised it is done and every
/// lock is given up, so a handler may call into the repository, and every subscriber is called, one by one, whatever the others throw. An event that
/// is a call's own, such as the corruption that a fetch found, is raised at the end of that call, and what a handler throws comes out of the call and
/// undoes nothing, unless the call fails and throws its own exception. <see cref="HousekeepingRunCompleted"/> is raised by the run itself. Any other
/// event is raised by the next operation that finishes, and what its handlers throw is listed in the result of the next housekeeping run (see
/// <see cref="FileRepoRunResult.EventHandlerExceptions"/>). A dispose never throws a handler's exception. A handler runs on the thread of the operation
/// that raises its event, which for the repository's background work is a thread of the thread pool. <see cref="TransactionCompletionFailed"/> is the
/// one event that <see cref="IFileRepo"/> has. The others are only here, for the code that creates the repository to subscribe to.</para>
/// <para>
/// <b>Open streams.</b> A stream that is open when its file is replaced, retired or removed goes on reading the content it was opened on, to its end.
/// This holds for every stream that the instance or a <see cref="RepoFileInfo"/> opens, and is more than <see cref="IRepoFile"/> promises for every
/// implementation, whose streams may fail instead.</para>
/// <para>
/// <b>Disposing</b> the instance cancels a housekeeping run that is under way, waits for its steps, and gives the lock up. Dispose it with
/// <see cref="DisposeAsync"/> where possible: <see cref="Dispose"/> blocks for the same wait.</para>
/// <para>
/// <b>Read-only.</b> An instance that <see cref="OpenReadOnly"/> creates, or that is created with <see cref="FileRepoOptions.ReadOnly"/> set, reads a
/// repository that another process may own at the same time. It takes no lock, writes nothing, runs no health checks and no housekeeping, and never
/// upgrades the repository. Its first operation, or <see cref="EnsureInitializedAsync(CancellationToken)"/>, reads the repository's info file, and
/// nothing waits for access. It fetches and opens files of format version 3, also while an upgrade is under way, and of format version 2, and refuses
/// format version 1. It enumerates only format version 3, with flags that are its best reading (see <see cref="EnumerateFilesAsync"/>). Every member
/// that writes, or that is the owner's, throws an <see cref="InvalidOperationException"/>, or returns a task that fails with one, whatever else is
/// true of the instance. <see cref="CorruptionDetected"/> is the one event it raises, for damage that a fetch or an open found, and what a handler
/// throws is dropped when the call fails.</para>
/// <para>
/// The instance is safe for concurrent use, so that one instance can serve a whole application.</para>
/// </remarks>
public sealed partial class FileRepo : IFileRepo, IDisposable, IAsyncDisposable
{
    // The owner and what works under it, all null on a read-only instance, whose access is _readOnly instead.
    private readonly RepoOwner? _owner;
    private readonly RepoTransactionFactory? _transactions;

    // Held strongly: the scheduler of the housekeeping holds it only weakly, so that an instance that is dropped without a dispose is collected.
    private readonly RepoHousekeeping? _housekeeping;

    private readonly RepoVariants? _variants;
    private readonly RepoReadOnlyAccess? _readOnly;
    private readonly RepoLayout _layout;
    private readonly RepoGroupReader _reader;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileRepo"/> class with the specified options.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <remarks>
    /// <para>
    /// The options are checked (see <see cref="FileRepoOptions.Validate"/>) and frozen (see <see cref="FileRepoOptions.IsFrozen"/>), after which they can't
    /// be changed. Nothing is read or opened: the first operation, or an open, takes the repository's lock. With <see cref="FileRepoOptions.ReadOnly"/>
    /// set the instance is read-only (see <see cref="OpenReadOnly"/>), and takes no lock.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The options are not valid, such as when a required option is not set. The message lists every problem.
    /// </exception>
    public FileRepo(FileRepoOptions options) : this(options, TimeProvider.System, scheduler: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileRepo"/> class with the specified base directory, minimum format version, removal of deleted
    /// files, and optional configuration action.
    /// </summary>
    /// <param name="baseDirectory">The base directory of the repository (see <see cref="FileRepoOptions.BaseDirectory"/>).</param>
    /// <param name="minimumFormatVersion">The lowest format version the repository has once it is opened (see
    /// <see cref="FileRepoOptions.MinimumFormatVersion"/>).</param>
    /// <param name="deletedFileRemoval">What removes a file from the repository once its deletion has committed (see
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/>).</param>
    /// <param name="configure">An optional action that configures additional options. If it sets <see cref="FileRepoOptions.ReadOnly"/>, the
    /// instance is read-only (see <see cref="OpenReadOnly"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="baseDirectory"/> or <paramref name="deletedFileRemoval"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumFormatVersion"/> is not <see cref="RepoFormatVersion.Version3"/> or
    /// <see cref="RepoFormatVersion.Latest"/>, or an option that <paramref name="configure"/> sets is out of range.</exception>
    /// <exception cref="ArgumentException"><paramref name="baseDirectory"/>, or a base directory that <paramref name="configure"/> sets, has a name that is
    /// not friendly (see <see cref="FileRepoOptions.BaseDirectory"/>).</exception>
    public FileRepo(
        IAbsoluteDirectoryPath baseDirectory,
        RepoFormatVersion minimumFormatVersion,
        DeletedFileRemoval deletedFileRemoval,
        Action<FileRepoOptions>? configure = null)
        : this(BuildOptions(baseDirectory, minimumFormatVersion, deletedFileRemoval, configure))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileRepo"/> class with the specified options on a clock of the tests' choosing.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <param name="timeProvider">The clock of the instance: the system time of the journal and of the removal rule, and the monotonic time of its
    /// waits. <see cref="TimeProvider.System"/> outside the tests.</param>
    /// <param name="scheduler">The scheduler of the housekeeping, which must be on <paramref name="timeProvider"/>, or <see langword="null"/> for the
    /// one of the process on the system clock. A test on another clock passes one unless the schedule is manual. A read-only instance uses
    /// neither.</param>
    internal FileRepo(FileRepoOptions options, TimeProvider timeProvider, RepoHousekeepingScheduler? scheduler)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Freeze(nameof(options));

        Options = options;
        BaseDirectory = options.BaseDirectory;

        if (options.ReadOnly)
        {
            _readOnly = new RepoReadOnlyAccess(options.BaseDirectory);
            _layout = _readOnly.Layout;
            _reader = new RepoGroupReader(_layout);

            return;
        }

        _owner = new RepoOwner(options.BaseDirectory, timeProvider, options.ToRepoOwnerOptions());

        // Before anything that could raise an event exists. Nothing can be raised before the first operation in any case: construction does no I/O.
        _owner.Events.Repository = this;

        _transactions = new RepoTransactionFactory(_owner, options.ToRepoTransactionOptions());
        _housekeeping = new RepoHousekeeping(_owner, timeProvider, transactions: _transactions, scheduler: scheduler);
        _variants = new RepoVariants(_owner);
        _layout = _owner.Layout;
        _reader = new RepoGroupReader(_layout);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileRepo"/> class that reads a backup chain (see <see cref="FileRepoBackup.OpenChainReadOnly"/>).
    /// </summary>
    internal FileRepo(FileSystemBackupChain chain)
    {
        Options = FileRepoOptions.CreateReadOnly(chain.Directory);
        Options.Freeze(nameof(chain));
        BaseDirectory = chain.Directory;

        _readOnly = new RepoReadOnlyAccess(chain);
        _layout = _readOnly.Layout;
        _reader = new RepoGroupReader(_layout);
    }

    /// <summary>
    /// Gets the configuration options for the file repository. The returned instance is frozen and cannot be modified.
    /// </summary>
    public FileRepoOptions Options { get; }

    /// <summary>
    /// Gets the base directory of the repository, as configured by <see cref="FileRepoOptions.BaseDirectory"/>.
    /// </summary>
    public IAbsoluteDirectoryPath BaseDirectory { get; }

    /// <summary>
    /// Gets the directory where the file groups are stored.
    /// </summary>
    /// <remarks>
    /// The repository's tree is not meant to be served or read directly: a path that the repository returns is valid when it is returned, and the names
    /// of the files inside a group are not something to build.
    /// </remarks>
    public IAbsoluteDirectoryPath FilesDirectory => _layout.FilesDirectory;

    /// <summary>
    /// Gets the algorithm the repository uses to generate file IDs, as configured by <see cref="FileRepoOptions.FileIdMode"/>.
    /// </summary>
    public FileIdMode FileIdMode => Options.FileIdMode;

    /// <summary>
    /// Gets a value indicating whether the repository was opened read-only, by <see cref="OpenReadOnly"/> or as configured by
    /// <see cref="FileRepoOptions.ReadOnly"/>.
    /// </summary>
    public bool IsReadOnly => Options.ReadOnly;

    /// <summary>
    /// Gets the ID of the repository, which it was given when it was created.
    /// </summary>
    /// <remarks>
    /// A read-only instance gives the ID that the repository had when the instance opened it. A repository of format version 2 has none until it is
    /// upgraded; an instance that opened it before reads the ID at its next call of <see cref="EnsureInitializedAsync(CancellationToken)"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The repository has not been opened yet: no open has returned and no operation has run. Or the
    /// instance is read-only, and the repository had no ID that it reads when the instance opened it: it was of format version 2, or of a newer format
    /// version.</exception>
    public Guid RepositoryId
    {
        get {
            if (_readOnly is not null)
                return GetReadOnlyRepositoryId(_readOnly);

            var id = Owner.RepositoryId;

            if (id == Guid.Empty)
                throw RepositoryNotOpenedYet();

            return id;
        }
    }

    /// <summary>
    /// Gets the owner of the repository, for the tests and for the operations of an instance that is not read-only.
    /// </summary>
    /// <exception cref="InvalidOperationException">The instance is read-only, and has no owner.</exception>
    internal RepoOwner Owner => _owner ?? throw ReadOnlyHasNo("owner");

    /// <summary>
    /// Gets the housekeeping of the repository, for the tests and for the operations of an instance that is not read-only.
    /// </summary>
    /// <exception cref="InvalidOperationException">The instance is read-only, and has no housekeeping.</exception>
    internal RepoHousekeeping Housekeeping => _housekeeping ?? throw ReadOnlyHasNo("housekeeping");

    /// <summary>
    /// Gets what begins the transactions of the repository, for the tests and for the operations of an instance that is not read-only.
    /// </summary>
    /// <exception cref="InvalidOperationException">The instance is read-only, and has no transactions.</exception>
    internal RepoTransactionFactory Transactions => _transactions ?? throw ReadOnlyHasNo("transactions");

    /// <summary>
    /// Gets the variant operations of the repository, for the tests and for the operations of an instance that is not read-only.
    /// </summary>
    /// <exception cref="InvalidOperationException">The instance is read-only, and has no variant operations.</exception>
    internal RepoVariants Variants => _variants ?? throw ReadOnlyHasNo("variant operations");

    /// <summary>
    /// Gets the access of a read-only instance, for the tests.
    /// </summary>
    /// <exception cref="InvalidOperationException">The instance is not read-only.</exception>
    internal RepoReadOnlyAccess ReadOnlyAccess =>
        _readOnly ?? throw new InvalidOperationException("An instance that is not read-only has no read-only access.");

    /// <summary>
    /// Gets the reader of the groups of the repository, for the tests.
    /// </summary>
    internal RepoGroupReader Reader => _reader;

    private static FileRepoOptions BuildOptions(
        IAbsoluteDirectoryPath baseDirectory,
        RepoFormatVersion minimumFormatVersion,
        DeletedFileRemoval deletedFileRemoval,
        Action<FileRepoOptions>? configure)
    {
        var options = new FileRepoOptions(baseDirectory, minimumFormatVersion, deletedFileRemoval);
        configure?.Invoke(options);

        return options;
    }
}
