using System.ComponentModel;
using Singulink.Enums;

namespace FulcrumFS;

#pragma warning disable SA1513 // Closing brace should be followed by blank line

/// <summary>
/// Represents configuration options for a <see cref="FileRepo"/>.
/// </summary>
/// <remarks>
/// <para>
/// The repository checks the options (see <see cref="Validate"/>) and freezes them when it is constructed (see
/// <see cref="FileRepo(FileRepoOptions)"/>), after which they can't be changed, and their setters throw an <see cref="InvalidOperationException"/>.</para>
/// <para>
/// <see cref="BaseDirectory"/>, <see cref="MinimumFormatVersion"/> and <see cref="DeletedFileRemoval"/> are <see langword="required"/> and have no default.
/// The compiler requires them when the options are created in code, but not when they are bound from a configuration, so they read as not set until they
/// are set, in any order, and the repository's constructor throws, with a message that names them, if one is still not set then. A repository that is
/// opened <see cref="ReadOnly"/> needs only <see cref="BaseDirectory"/>, which is all that <see cref="FileRepo.OpenReadOnly"/> and
/// <see cref="FileRepoServiceCollectionExtensions.AddReadOnlyFileRepo"/> take.</para>
/// <para>
/// <b>Configuration.</b> <see cref="BaseDirectory"/>, <see cref="MinimumFormatVersion"/>, <see cref="ReadOnly"/>, <see cref="FileIdMode"/>,
/// <see cref="HealthCheckInterval"/>, <see cref="MaxAccessWaitOrRetryTime"/>, <see cref="MaxDatabaseCommitTime"/>, <see cref="MaxTransactionIdleTime"/>
/// and <see cref="MinimumFreeSpace"/> can be bound from a configuration section. <see cref="DeletedFileRemoval"/>, <see cref="Housekeeping"/>,
/// <see cref="IsDefiniteDatabaseCommitFailure"/> and <see cref="IndeterminateFileResolver"/> hold a delegate, a service or a choice among shapes, and are
/// set in code: a configuration binder does not set them, and it does not set the <see cref="BackupServices"/>, which
/// <see cref="UseBackupServices"/> sets. A host that wants the housekeeping interval or the delay of the removal of deleted files in its
/// configuration reads the value itself, for example
/// <c>o.Housekeeping = HousekeepingSchedule.Every(configuration.GetValue&lt;TimeSpan&gt;("Files:HousekeepingInterval"))</c>.</para>
/// <para>
/// The configuration binding source generator does not bind <see cref="BaseDirectory"/>, whose type it does not support, and cannot create the options
/// itself, because of the required members. An application that uses it sets the base directory in code and binds the section onto the options, as
/// <c>Bind</c> and the options pattern's <c>Configure</c> do, instead of creating them with <c>Get</c>.</para>
/// <para>
/// A <c>DeleteMode</c> key that is left in a configuration written for an earlier version of FulcrumFS makes binding the options fail, with a
/// <see cref="NotSupportedException"/> from its setter, so that the choice it made is not dropped without notice: replace it with
/// <see cref="DeletedFileRemoval"/>. A <c>MarkerFileLogging</c> key, whose option no longer exists, is ignored like any key the options do not have.</para>
/// </remarks>
public sealed class FileRepoOptions
{
    /// <summary>
    /// The value that the obsolete <see cref="DeleteMode"/> reads as, which is not a member of <see cref="FulcrumFS.DeleteMode"/>, and the one value its
    /// setter takes.
    /// </summary>
    private const DeleteMode NoDeleteMode = (DeleteMode)int.MinValue;

    // Fields, and not properties with a private setter, which a configuration binder that is told to bind non-public properties would set.
    private bool _isFrozen;
    private FileRepoBackupServices? _backupServices;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileRepoOptions"/> class, with none of the required options set.
    /// </summary>
    public FileRepoOptions()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileRepoOptions"/> class with the specified base directory, minimum format version and removal of
    /// deleted files, which are the options a repository that is not read-only requires.
    /// </summary>
    /// <param name="baseDirectory">The base directory for the file repository (see <see cref="BaseDirectory"/>).</param>
    /// <param name="minimumFormatVersion">The lowest format version the repository has once it is opened: <see cref="RepoFormatVersion.Version3"/> or
    /// <see cref="RepoFormatVersion.Latest"/> (see <see cref="MinimumFormatVersion"/>).</param>
    /// <param name="deletedFileRemoval">What removes a file whose deletion has committed (see <see cref="DeletedFileRemoval"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="baseDirectory"/> or <paramref name="deletedFileRemoval"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="baseDirectory"/> has a name that is not friendly (see <see cref="BaseDirectory"/>).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumFormatVersion"/> is not <see cref="RepoFormatVersion.Version3"/> or
    /// <see cref="RepoFormatVersion.Latest"/>.</exception>
    [SetsRequiredMembers]
    public FileRepoOptions(IAbsoluteDirectoryPath baseDirectory, RepoFormatVersion minimumFormatVersion, DeletedFileRemoval deletedFileRemoval)
    {
        CheckBaseDirectory(baseDirectory, nameof(baseDirectory));
        CheckFormatVersion(minimumFormatVersion, nameof(minimumFormatVersion));
        ArgumentNullException.ThrowIfNull(deletedFileRemoval);

        BaseDirectory = baseDirectory;
        MinimumFormatVersion = minimumFormatVersion;
        DeletedFileRemoval = deletedFileRemoval;
    }

    // The options of FileRepo.OpenReadOnly: the base directory and ReadOnly, which are all that a read-only instance requires. The other required
    // options read as not set, as after the parameterless constructor, which the compiler takes for a removal of deleted files left null.
#pragma warning disable CS9264 // Non-nullable property must contain a non-null value when exiting constructor
    [SetsRequiredMembers]
    private FileRepoOptions(IAbsoluteDirectoryPath baseDirectory)
    {
        CheckBaseDirectory(baseDirectory, nameof(baseDirectory));

        BaseDirectory = baseDirectory;
        ReadOnly = true;
    }
#pragma warning restore CS9264

    /// <summary>
    /// Gets or sets the base directory for the file repository, or <see langword="null"/> while it is not set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The directory must be on a local file system: a local disk, or block storage that the operating system mounts as a local file system, such as an
    /// iSCSI or SAN volume. Network file systems, such as NFS mounts and SMB shares, are not supported. The instance that owns the repository holds its
    /// lock file open exclusively, which .NET on Linux and macOS emulates with an advisory lock: it takes none when its file locking is turned off
    /// (<c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>), which an application that uses a repository on those platforms must not do.</para>
    /// <para>
    /// The path must be valid for <see cref="PathOptions.NoUnfriendlyNames"/> on every platform: no name in it starts or ends with a space, ends with a
    /// dot or contains a control character, and on Windows none is a reserved device name such as <c>CON</c>. Configuration binding reads paths with
    /// <see cref="PathOptions.None"/>, which keeps such names, so without this check a typo such as a trailing space or dot would create a directory with
    /// that literal name, which many tools handle badly.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The value has a name that is not friendly (see above).</exception>
    [MaybeNull]
    public required IAbsoluteDirectoryPath BaseDirectory {
        get;
        set {
            EnsureNotFrozen();
            CheckBaseDirectory(value, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the lowest format version the repository has once it is opened: <see cref="RepoFormatVersion.Version3"/> or
    /// <see cref="RepoFormatVersion.Latest"/>. Must be set unless <see cref="ReadOnly"/> is set: there is no default, because the choice lets this library
    /// upgrade a repository of an earlier format, which cannot be undone.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new repository is created at format version 3. A repository of format version 1 or 2, which FulcrumFS 1.x and 2.x write, is upgraded to format
    /// version 3 in place when it is opened, by <see cref="FileRepo.EnsureCreatedAsync(CancellationToken)"/>,
    /// <see cref="FileRepo.EnsureInitializedAsync(CancellationToken)"/> or the first operation, under its lock and before any operation runs.
    /// <b>The upgrade cannot be undone:</b> FulcrumFS 2.x cannot open
    /// the repository afterwards, not even read-only. Take a snapshot of its volume first, and stop every process that uses the repository with FulcrumFS
    /// 2.x. An upgrade that was interrupted is carried on the next time the repository is opened.</para>
    /// <para>
    /// <see cref="FileRepo.DryRunUpgrade"/> reports what an upgrade would do without changing anything, also while FulcrumFS 2.x still uses the
    /// repository, and <see cref="FileRepo.RepositoryUpgraded"/> reports each upgrade that the instance makes.</para>
    /// <para>
    /// The two values do the same with this library. <see cref="RepoFormatVersion.Latest"/> is the newest format of the library in use, so a later library
    /// with a newer format would upgrade the repository to that format, again without asking, while <see cref="RepoFormatVersion.Version3"/> asks for
    /// format version 3.</para>
    /// <para>
    /// <see cref="RepoFormatVersion.Version1"/> and <see cref="RepoFormatVersion.Version2"/> are not accepted: this library neither creates a repository of
    /// those versions nor opens one with full access without upgrading it. A repository that has to stay usable by FulcrumFS 2.x stays with FulcrumFS 2.x.
    /// A repository that is opened <see cref="ReadOnly"/> is never upgraded, and this option is not read for it.</para>
    /// <para>
    /// It reads as <see cref="RepoFormatVersion.Unspecified"/> while it is not set. Setting it to the value it already has changes nothing, which is how a
    /// configuration binder that writes back what it read for a missing key leaves it not set.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not <see cref="RepoFormatVersion.Version3"/> or <see cref="RepoFormatVersion.Latest"/>,
    /// and is not the value the option already has. The message of the exception for <see cref="RepoFormatVersion.Version1"/> and
    /// <see cref="RepoFormatVersion.Version2"/> says what to do instead.</exception>
    public required RepoFormatVersion MinimumFormatVersion {
        get;
        set {
            EnsureNotFrozen();

            // A configuration binder writes back what it read for a key that is missing, which leaves the value as it is.
            if (value == field)
                return;

            CheckFormatVersion(value, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the repository is opened read-only. Default is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A read-only instance reads a repository that another process may own at the same time, such as a service that serves the files of an
    /// application's repository. It takes no lock, writes nothing to the repository, runs no health checks and no housekeeping, and never upgrades the
    /// repository. Members that would write throw an <see cref="InvalidOperationException"/>. <see cref="FileRepo.OpenReadOnly"/> and
    /// <see cref="FileRepoServiceCollectionExtensions.AddReadOnlyFileRepo"/> create a read-only instance whatever this option was set to; it remains
    /// for a host that decides from its configuration.</para>
    /// <para>
    /// It uses only <see cref="BaseDirectory"/>. <see cref="MinimumFormatVersion"/> and <see cref="DeletedFileRemoval"/> are not required, and every
    /// other option does nothing. A value that is set is still checked when it is set: a <c>MinimumFormatVersion</c> key of
    /// <see cref="RepoFormatVersion.Version1"/> or <see cref="RepoFormatVersion.Version2"/>, which earlier versions of FulcrumFS required of a read-only
    /// instance too, makes binding fail and is removed from the configuration.</para>
    /// <para>
    /// <b>The default takes the lock.</b> Only one instance at a time owns a repository, and an instance that is not read-only competes for it, so a
    /// process that only reads files must set this option, or use one of the two entry points above, which cannot take the lock.</para>
    /// <para>
    /// A read-only instance also reads a repository of format version 2 that has not been upgraded yet, and one whose upgrade is under way: it fetches
    /// and opens its files, and enumerating them throws a <see cref="NotSupportedException"/>. It refuses a repository of format version 1, which has to
    /// be upgraded first.</para>
    /// </remarks>
    public bool ReadOnly {
        get;
        set {
            EnsureNotFrozen();
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the mode used to generate file IDs in the repository. Default is <see cref="FileIdMode.Secure"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="FileIdMode.Sequential"/> IDs are ordered by creation time, which improves locality and indexing performance, and they can be predicted:
    /// someone who knows one ID can guess others, so they give no protection to files that are accessible to anyone who knows their ID.
    /// <see cref="FileIdMode.Secure"/> IDs are random and can't be predicted.</para>
    /// <para>
    /// If this setting is changed, existing file IDs are not affected and the repository continues to function as expected, but new file IDs are generated
    /// according to the new mode.</para>
    /// <para>
    /// The mode applies to the whole repository, so files that need different modes are in separate repositories.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="FulcrumFS.FileIdMode"/> value.</exception>
    public FileIdMode FileIdMode {
        get;
        set {
            EnsureNotFrozen();

            if (!value.IsDefined())
                throw new ArgumentOutOfRangeException(nameof(value), value, $"FileRepoOptions.{nameof(FileIdMode)} must be a defined FileIdMode value.");

            field = value;
        }
    } = FileIdMode.Secure;

    /// <summary>
    /// Gets or sets what removes a file from the repository once its deletion has committed, while the repository has no backup policy, or
    /// <see langword="null"/> while it is not set. Must be set unless <see cref="ReadOnly"/> is set: there is no default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file is not necessarily removed when its deletion commits: until it is removed it stays in the repository, and a database that is restored to an
    /// earlier point in time still finds it. This setting says when deleted files are removed:
    /// <see cref="FulcrumFS.DeletedFileRemoval.After(TimeSpan)"/>, <see cref="FulcrumFS.DeletedFileRemoval.OnceBackedUp"/>,
    /// <see cref="FulcrumFS.DeletedFileRemoval.AtCommit"/> or <see cref="FulcrumFS.DeletedFileRemoval.Manual"/>; see
    /// <see cref="FulcrumFS.DeletedFileRemoval"/> for what each one does.</para>
    /// <para>
    /// It has no default because each choice either keeps deleted files or removes them, and which is right depends on how the application backs up its
    /// repository and its database. An application that used FulcrumFS 2.x with deletions deferred and never cleaned its repository has kept every file it
    /// deleted: <see cref="FulcrumFS.DeletedFileRemoval.Manual"/> keeps them, and every other choice starts removing them, counted from the upgrade.</para>
    /// <para>
    /// It applies to whole files: a variant that is deleted is removed by the call that deletes it. It is set in code; a configuration binder does not set
    /// it. A read-only instance does not read it.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    [MaybeNull]
    public required DeletedFileRemoval DeletedFileRemoval {
        get;
        set {
            EnsureNotFrozen();
            field = value ?? throw new ArgumentNullException(nameof(value), $"FileRepoOptions.{nameof(DeletedFileRemoval)} cannot be set to null.");
        }
    }

    /// <summary>
    /// Gets or sets when the repository runs its housekeeping. Default is every 15 minutes (<see cref="HousekeepingSchedule.Every(TimeSpan)"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A housekeeping run consumes the records that transactions leave, removes deleted files as <see cref="DeletedFileRemoval"/> says, and resolves
    /// indeterminate files through <see cref="IndeterminateFileResolver"/>. Every repository needs runs. Under the default the repository makes its own
    /// runs in the background while it is open, when something is due and not more often than the interval as a rule; under
    /// <see cref="HousekeepingSchedule.Manual"/> the application runs housekeeping itself (see <see cref="FileRepo.RunHousekeepingAsync(CancellationToken)"/>).
    /// See <see cref="HousekeepingSchedule"/>.</para>
    /// <para>
    /// Choose <see cref="HousekeepingSchedule.Manual"/> for a host with many repositories or with its own housekeeping job, for a process that lives for
    /// less than a minute and runs housekeeping itself before it exits, and for a test that checks what is on disk.</para>
    /// <para>
    /// It is set in code; a configuration binder does not set it. A read-only instance runs no housekeeping.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public HousekeepingSchedule Housekeeping {
        get;
        set {
            EnsureNotFrozen();
            field = value ?? throw new ArgumentNullException(nameof(value), $"FileRepoOptions.{nameof(Housekeeping)} cannot be set to null.");
        }
    } = HousekeepingSchedule.Every(HousekeepingSchedule.DefaultInterval);

    /// <summary>
    /// Gets or sets the interval at which the repository checks, while it is in use, that it still holds its lock and that its volume answers. Must be
    /// between 1 second and 1 day. Default is 15 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The interval bounds how long the repository takes to notice an I/O problem, such as a storage volume that was disconnected. A check writes one byte
    /// of the repository's lock file in place and reads its session file, in the background, and never blocks an operation. Once the repository has not
    /// been used for the interval the checks stop, so an idle repository performs no I/O, and the next operation waits for a check before it goes on.</para>
    /// <para>
    /// A check that fails ends the repository's session and gives the lock up: a transaction that is open throws at its next call, and the application
    /// makes its unit of work again. The application's next operation takes the lock again, waiting for it for up to
    /// <see cref="MaxAccessWaitOrRetryTime"/>. A read-only instance makes no checks.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 second or greater than 1 day.</exception>
    public TimeSpan HealthCheckInterval {
        get;
        set {
            EnsureNotFrozen();
            CheckRange(value, TimeSpan.FromSeconds(1), TimeSpan.FromDays(1), nameof(HealthCheckInterval), "1 second and 1 day");
            field = value;
        }
    } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets or sets the longest time an operation waits for access to the repository before it throws a <see cref="TimeoutException"/>. Must be between 1
    /// second and 1 minute. Default is 8 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An operation waits when the repository does not hold its lock, as when the application has not opened it yet, another instance holds the lock, or a
    /// health check found that its volume stopped answering (see <see cref="HealthCheckInterval"/>). It takes the lock, trying again once a second until it
    /// succeeds or this time is up. The time covers the whole of taking the lock, which includes finishing what an earlier instance or a crash left
    /// behind; if it runs out first, the operation throws and the taking goes on in the background, for the next operation.</para>
    /// <para>
    /// Opening the repository waits as long, and then throws the failure of its last attempt, or a <see cref="TimeoutException"/> if no attempt finished,
    /// so a base directory that is wrong takes this long to report.
    /// An upgrade from an earlier format version is waited for past this time. A commit whose database commit returned after the repository lost its lock
    /// waits for the lock for at most this time; if it cannot write the commit then, the transaction is left to
    /// <see cref="IndeterminateFileResolver"/>.</para>
    /// <para>
    /// Under a backup policy it is also the longest time that a target may take to say whether its backups are in order, which each is asked before deleted files are
    /// removed from the repository. A target that always takes longer keeps every deleted file from being removed, on the account of the other targets as well, and
    /// <see cref="FileRepoRunResult.ReclaimFailure"/> says so: set a higher value then.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 second or greater than 1 minute.</exception>
    public TimeSpan MaxAccessWaitOrRetryTime {
        get;
        set {
            EnsureNotFrozen();
            CheckRange(value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), nameof(MaxAccessWaitOrRetryTime), "1 second and 1 minute");
            field = value;
        }
    } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets or sets the free space of the repository's volume, in bytes, below which adding a file is refused. Must not be negative; zero turns the check
    /// off. Default is 256 MB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An add of a file or of a variant checks it first, before anything is written, and throws a <see cref="RepoInsufficientFreeSpaceException"/> while
    /// the free space is below it. The floor keeps room for what the repository itself has to write, so that commits, deletions and housekeeping go on
    /// when adds have used the volume up, and the removal of deleted files frees space. 256 MB covers the records of about two million deletions
    /// between two housekeeping runs.</para>
    /// <para>
    /// It protects against steady growth, not against a burst: one add that is larger than the room above the floor, several adds at the same moment, and
    /// another program that writes to the volume can each still fill it. The free space is read at most once a second and the reading is shared between
    /// adds; a reading that fails lets the add go on. A read-only instance does not read it.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MinimumFreeSpace {
        get;
        set {
            EnsureNotFrozen();

            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, $"FileRepoOptions.{nameof(MinimumFreeSpace)} must not be negative.");

            field = value;
        }
    } = 256L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the longest time from the start of a database commit of the application until its outcome is final. Must be between 1 second and 7
    /// days. Default is 30 minutes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A transaction of the repository is staged before the application's database commit runs. A transaction that stays staged for longer than this time
    /// is ended as lost by a housekeeping run, and its files become indeterminate. The files of a lost transaction are put to
    /// <see cref="IndeterminateFileResolver"/> only once the transaction has been lost for this time, so that no database commit that references them can
    /// still land.</para>
    /// <para>
    /// The time covers only a database commit, from its start until its outcome is final, which is normally seconds, and not a whole transaction with its
    /// uploads. It is not the command timeout of the database client. Set it generously, and raise it where the database can stall writes for longer
    /// while it goes on answering reads, as with a full transaction log or a storage outage: too short a value can lose a file, because the resolver is
    /// then asked about a file while a database commit that references it can still land. Too long a value only delays resolving the few files a failed
    /// commit leaves. Where a framework makes the database commit after the transaction is staged, every commit it makes for a staging, retries included,
    /// has to be final within this time of the staging.</para>
    /// <para>
    /// Every process that can own the repository uses the same value. A read-only instance does not read it.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 second or greater than 7 days.</exception>
    public TimeSpan MaxDatabaseCommitTime {
        get;
        set {
            EnsureNotFrozen();
            CheckRange(value, TimeSpan.FromSeconds(1), TimeSpan.FromDays(7), nameof(MaxDatabaseCommitTime), "1 second and 7 days");
            field = value;
        }
    } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets or sets the longest time that a transaction of the repository that is not staged can go without a call before it is rolled back. Must be
    /// between 1 minute and 7 days. Default is 24 hours.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The limit is for a transaction that the application never ends, by mistake or because the work it was for never came back: for as long as it is
    /// open, the files it added take up space and the repository remembers each of them. A housekeeping run that finds a transaction idle for longer than
    /// this time rolls it back, as a dispose of the transaction would: the files it added are removed and its deletions are forgotten. Every later add,
    /// deletion, staging and commit of it throws a <see cref="RepoTransactionFinishedException"/> whose reason is
    /// <see cref="RepoTransactionEndReason.Idle"/>, and a rollback or a dispose does nothing. <see cref="FileRepoRunResult.TransactionsRolledBackAsIdle"/>
    /// counts them.</para>
    /// <para>
    /// The time is counted from the end of the last call that was made through the transaction, whatever the call came to. It does not run while a
    /// call is under way, however long that call takes: an add that processes a large file for hours is not idle. The limit is enforced by
    /// housekeeping runs and by nothing else, and makes no run due of its own, so a transaction can stay open for as long as it takes until the next
    /// run after its time has passed. In a repository that nothing else is done in, no run is due and the transaction stays open.</para>
    /// <para>
    /// A transaction that is staged is not subject to it: <see cref="MaxDatabaseCommitTime"/> is its limit. Neither is one that holds nothing, because
    /// nothing was added or deleted through it yet or because its last batch was committed: a transaction object that is kept to be used again is not
    /// ended by being kept. Set the time well above the longest pause that the application makes between two calls of one transaction, such as the
    /// time it waits for a person to add another file. A read-only instance does not read it.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 minute or greater than 7 days.</exception>
    public TimeSpan MaxTransactionIdleTime {
        get;
        set {
            EnsureNotFrozen();
            CheckRange(value, TimeSpan.FromMinutes(1), TimeSpan.FromDays(7), nameof(MaxTransactionIdleTime), "1 minute and 7 days");
            field = value;
        }
    } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets or sets a delegate that says whether an exception thrown by a database commit of the application proves that the database did not commit.
    /// Default is <see langword="null"/>: no exception proves it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A staged transaction is rolled back, when it is rolled back or disposed after its database commit failed, only if every attempt since its staging
    /// ended in an exception that this delegate calls definite. Otherwise its files are kept as indeterminate until <see cref="IndeterminateFileResolver"/>
    /// or a person settles them. Leaving it unset costs only that: every failed database commit leaves its files to be resolved.</para>
    /// <para>
    /// A constraint violation or a concurrency conflict proves it. A timeout, a dropped connection or a cancellation does not: the commit can have landed
    /// on the server. A delegate that answers <see langword="true"/> for an exception that is not definite loses the file, with no copy anywhere, so when in
    /// doubt it answers <see langword="false"/>. It is sound only for a database commit that makes one attempt per call: with a retrying execution strategy
    /// inside the database commit, leave it unset.</para>
    /// <para>
    /// It is not asked about an <see cref="OperationCanceledException"/>, which is never definite. If it throws, the attempt counts as not definite. It is
    /// set in code; a configuration binder does not set it. A read-only instance does not read it.</para>
    /// </remarks>
    public Func<Exception, bool>? IsDefiniteDatabaseCommitFailure {
        get;
        set {
            EnsureNotFrozen();
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the resolver that decides whether indeterminate files are kept or deleted. Default is <see langword="null"/>: indeterminate files are
    /// never resolved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file is indeterminate when the repository cannot learn how the database commit of the transaction that added or deleted it ended, because the
    /// instance lost its session or the transaction stayed staged for longer than <see cref="MaxDatabaseCommitTime"/>. Only the application's database
    /// can tell whether such a file belongs in the repository, and the resolver asks it. See <see cref="IIndeterminateFileResolver"/> for how and when it
    /// is called, and <see cref="FulcrumFS.IndeterminateFileResolver.Create"/> for a resolver made of a delegate that answers for one file at a time.</para>
    /// <para>
    /// Without a resolver indeterminate files stay until a person settles them, and the repository warns when they accumulate. Setting one is part of a
    /// reasonable setup. It is called from housekeeping runs in the background, at the same time as the application's requests, so it opens its own
    /// database context for each call. It is set in code; a configuration binder does not set it. A read-only instance does not read it.</para>
    /// </remarks>
    public IIndeterminateFileResolver? IndeterminateFileResolver {
        get;
        set {
            EnsureNotFrozen();
            field = value;
        }
    }

    /// <summary>
    /// Gets the backup services of the repository instance, or <see langword="null"/> if it has none. Default is <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// They are set by <see cref="UseBackupServices"/>, in code; a configuration binder does not set them.
    /// </remarks>
    public FileRepoBackupServices? BackupServices => _backupServices;

    /// <summary>
    /// Sets the services that the instance uses for a repository that has a backup policy (see <see cref="FileRepo.SetBackupPolicyAsync"/>), in the place of
    /// those that an earlier call set.
    /// </summary>
    /// <param name="targetProvider">What provides the targets that the policy names. <see cref="BackupTargetProvider"/> creates one from a delegate or from
    /// a fixed set of targets.</param>
    /// <param name="timeSource">What the system clock is checked against. A policy with <see cref="BackupTimeValidation.ReferenceSource"/>, which is the
    /// default, needs one: without it the policy is refused.</param>
    /// <remarks>
    /// Setting the services attaches no policy and changes nothing for a repository that has none. An instance without them opens a repository that has a
    /// policy, but its housekeeping runs back nothing up and remove no deleted file. The services are the application's: the instance does not dispose them,
    /// and calls them in the background as well. A read-only instance does not use them.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="targetProvider"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The options are in use by a repository, or the package <c>Singulink.FulcrumFS.Local</c> has another version
    /// than <c>Singulink.FulcrumFS</c>: all FulcrumFS packages of an application must have the same version.</exception>
    public void UseBackupServices(IBackupTargetProvider targetProvider, IReferenceTimeSource? timeSource = null)
    {
        ArgumentNullException.ThrowIfNull(targetProvider);
        EnsureNotFrozen();

        _backupServices = new FileRepoBackupServices(targetProvider, timeSource);
    }

    /// <summary>
    /// Gets or sets the delete mode of earlier versions of FulcrumFS, which is no longer supported: it is replaced by <see cref="DeletedFileRemoval"/>, and
    /// setting it throws a <see cref="NotSupportedException"/>.
    /// </summary>
    /// <remarks>
    /// It remains so that a <c>DeleteMode</c> key left in a configuration makes binding the options throw, instead of being ignored with the choice it
    /// made. Its getter returns a value that is not a member of <see cref="FulcrumFS.DeleteMode"/>, and the setter takes that value and changes nothing,
    /// because a configuration binder writes back what it read for a key that is missing.
    /// </remarks>
    /// <exception cref="NotSupportedException">The value is not the one the getter returns.</exception>
    [Obsolete(
        "Replaced by DeletedFileRemoval, which no longer applies to variants or under a backup policy. Setting this property throws a NotSupportedException.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public DeleteMode DeleteMode {
        get => NoDeleteMode;
        set {
            if (value != NoDeleteMode)
            {
                throw new NotSupportedException(
                    $"FileRepoOptions.{nameof(DeleteMode)} is no longer supported: remove it, from the configuration as well, and set " +
                    $"FileRepoOptions.{nameof(DeletedFileRemoval)} in code to DeletedFileRemoval.After(delay), OnceBackedUp(getLastBackupStart), AtCommit or " +
                    "Manual. AtCommit comes closest to DeleteMode.Immediate. Manual keeps deleted files until housekeeping is run with a cut-off, as " +
                    "DeferredUntilClean kept them until the cleaner ran.");
            }

            EnsureNotFrozen();
        }
    }

    /// <summary>
    /// Gets a value indicating whether the options are in use: a repository checked them (see <see cref="Validate"/>) when it was constructed with them,
    /// and they can no longer be changed.
    /// </summary>
    [MemberNotNullWhen(true, nameof(BaseDirectory))]
    public bool IsFrozen => _isFrozen;

    /// <summary>
    /// Checks the options as the repository's constructor does: <see cref="BaseDirectory"/> is set, and unless <see cref="ReadOnly"/> is set,
    /// <see cref="MinimumFormatVersion"/> and <see cref="DeletedFileRemoval"/> are set as well. The setters check every value as it is set.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are not valid. The message lists every problem.</exception>
    [MemberNotNull(nameof(BaseDirectory))]
    public void Validate()
    {
        var problems = GetProblems();

        if (problems.Count > 0 || BaseDirectory is null)
            throw new InvalidOperationException(string.Join(" ", problems));
    }

    /// <summary>
    /// Creates the options of a read-only instance of the repository with the specified base directory, which <see cref="FileRepo.OpenReadOnly"/>
    /// opens: <see cref="BaseDirectory"/> and <see cref="ReadOnly"/> are set, and nothing else.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="baseDirectory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="baseDirectory"/> has a name that is not friendly (see <see cref="BaseDirectory"/>).</exception>
    internal static FileRepoOptions CreateReadOnly(IAbsoluteDirectoryPath baseDirectory) => new(baseDirectory);

    /// <summary>
    /// Gets the problems of the options, which <see cref="Validate"/> reports.
    /// </summary>
    internal List<string> GetProblems()
    {
        List<string> problems = [];

        if (BaseDirectory is null)
            problems.Add(NotSetMessage(nameof(BaseDirectory)));

        if (ReadOnly)
            return problems;

        if (MinimumFormatVersion is RepoFormatVersion.Unspecified)
        {
            problems.Add(
                $"FileRepoOptions.{nameof(MinimumFormatVersion)} must be set to {nameof(RepoFormatVersion.Version3)} or {nameof(RepoFormatVersion.Latest)}. " +
                "Either one upgrades a repository of format version 1 or 2 in place when it is opened, after which FulcrumFS 2.x cannot open it; " +
                $"{nameof(FileRepo)}.{nameof(FileRepo.DryRunUpgrade)} reports what the upgrade would do without changing anything.");
        }

        if (DeletedFileRemoval is null)
        {
            problems.Add(
                $"FileRepoOptions.{nameof(DeletedFileRemoval)} is not set. It is required, has no default, and is set in code: " +
                $"DeletedFileRemoval.{nameof(FulcrumFS.DeletedFileRemoval.After)}(delay), " +
                $"{nameof(FulcrumFS.DeletedFileRemoval.OnceBackedUp)}(getLastBackupStart), {nameof(FulcrumFS.DeletedFileRemoval.AtCommit)} or " +
                $"{nameof(FulcrumFS.DeletedFileRemoval.Manual)}.");
        }

        return problems;
    }

    /// <summary>
    /// Checks the options (see <see cref="Validate"/>) and keeps them from being changed from then on, when a repository is constructed with them. Options
    /// that are frozen already stay as they are.
    /// </summary>
    /// <param name="paramName">The name of the parameter that the options were passed in, which the exception names.</param>
    /// <exception cref="ArgumentException">The options are not valid. The message lists every problem.</exception>
    [MemberNotNull(nameof(BaseDirectory))]
    internal void Freeze(string paramName)
    {
        if (IsFrozen)
            return;

        var problems = GetProblems();

        if (problems.Count > 0 || BaseDirectory is null)
            throw new ArgumentException(string.Join(" ", problems), paramName);

        _isFrozen = true;
    }

    /// <summary>
    /// Returns the settings of the owner of the repository that the options give: the removal rule, the schedule, the access wait, the health check
    /// interval, the resolver, the backup services, the floor of free space and the settings of the journal (see <see cref="ToJournalEngineOptions"/>), with
    /// the upgrade of a repository of format version 1 or 2 allowed. The settings that no option gives keep their defaults.
    /// </summary>
    /// <remarks>
    /// The upgrade is allowed because both values that <see cref="MinimumFormatVersion"/> takes ask for format version 3 or later, so the host has said that
    /// the repository no longer has to stay usable by FulcrumFS 2.x.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The options are not frozen, or are for a read-only instance, which has no owner.</exception>
    internal RepoOwnerOptions ToRepoOwnerOptions()
    {
        EnsureFrozenForOwner();

        return new RepoOwnerOptions {
            RemovalRule = DeletedFileRemoval,
            Schedule = Housekeeping,
            AccessWait = MaxAccessWaitOrRetryTime,
            HealthCheckInterval = HealthCheckInterval,
            Journal = ToJournalEngineOptions(),
            IndeterminateFileResolver = IndeterminateFileResolver,
            BackupServices = BackupServices,
            MinimumFreeSpace = MinimumFreeSpace,
            AllowUpgrade = true,
        };
    }

    /// <summary>
    /// Returns the settings of the transactions of the repository that the options give: the classifier and the mode of file IDs. The public default of
    /// the mode, <see cref="FileIdMode.Secure"/>, comes through here; the internal default is the other one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are not frozen, or are for a read-only instance, which has no transactions.</exception>
    internal RepoTransactionOptions ToRepoTransactionOptions()
    {
        EnsureFrozenForOwner();

        return new RepoTransactionOptions {
            IsDefiniteDatabaseCommitFailure = IsDefiniteDatabaseCommitFailure,
            FileIdMode = FileIdMode,
        };
    }

    /// <summary>
    /// Returns the settings of the journal of the repository that the options give: the longest database commit and the longest time that a transaction
    /// can be idle. The settings that no option gives keep their defaults.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are not frozen, or are for a read-only instance, which has no journal.</exception>
    internal JournalEngineOptions ToJournalEngineOptions()
    {
        EnsureFrozenForOwner();

        return new JournalEngineOptions {
            LongestDatabaseCommit = MaxDatabaseCommitTime,
            LongestTransactionIdle = MaxTransactionIdleTime,
        };
    }

    private static void CheckBaseDirectory(IAbsoluteDirectoryPath value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);

        if (!value.IsValidFor(PathOptions.NoUnfriendlyNames, out string? errorMessage))
        {
            throw new ArgumentException(
                $"FileRepoOptions.{nameof(BaseDirectory)} '{value.PathDisplay}' must be a path with friendly names: {errorMessage}", paramName);
        }
    }

    private static void CheckFormatVersion(RepoFormatVersion value, string paramName)
    {
        if (value is RepoFormatVersion.Version3 or RepoFormatVersion.Latest)
            return;

        string message = value is RepoFormatVersion.Version1 or RepoFormatVersion.Version2
            ? $"FileRepoOptions.{nameof(MinimumFormatVersion)} cannot be {value}. This version of FulcrumFS creates repositories of format version 3, and " +
              "opens a repository of format version 1 or 2 with full access only by upgrading it to format version 3 in place, after which FulcrumFS 2.x " +
              $"cannot open it. Set it to {nameof(RepoFormatVersion.Version3)} or {nameof(RepoFormatVersion.Latest)} to allow that upgrade, or keep using " +
              $"FulcrumFS 2.x for a repository that has to stay at its format version. {nameof(FileRepo)}.{nameof(FileRepo.DryRunUpgrade)} reports what " +
              "the upgrade would do without changing anything. A read-only instance does not use this option: remove it there."
            : $"FileRepoOptions.{nameof(MinimumFormatVersion)} must be {nameof(RepoFormatVersion.Version3)} or {nameof(RepoFormatVersion.Latest)}.";

        throw new ArgumentOutOfRangeException(paramName, value, message);
    }

    private static void CheckRange(TimeSpan value, TimeSpan min, TimeSpan max, string option, string range)
    {
        if (value < min || value > max)
            throw new ArgumentOutOfRangeException(nameof(value), value, $"FileRepoOptions.{option} must be between {range}.");
    }

    private static string NotSetMessage(string property) => $"FileRepoOptions.{property} is not set. It is required, and has no default.";

    private void EnsureNotFrozen()
    {
        if (IsFrozen)
            throw new InvalidOperationException("The FileRepoOptions are in use by a FileRepo, so they can no longer be changed.");
    }

    [MemberNotNull(nameof(DeletedFileRemoval))]
    private void EnsureFrozenForOwner()
    {
        // Frozen options that are not read-only were checked, so the removal rule is set.
        if (!IsFrozen || ReadOnly || DeletedFileRemoval is null)
            throw new InvalidOperationException("Only options that are frozen, and not read-only, give the settings of an owner.");
    }
}
