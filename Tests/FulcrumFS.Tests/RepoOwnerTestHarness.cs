using System.Globalization;
using System.Security.Cryptography;
using FulcrumFS.Backup;
using FulcrumFS.Journal;

namespace FulcrumFS;

// A base directory of its own in which owners are opened, a clock that the test moves, and what a transaction over an owner does to the journal and the
// files directory, for the tests that drive the journal of an owner directly.
internal sealed class RepoOwnerTestHarness
{
    private const string SessionIdWriteFailure = "The volume went away again.";

    public static readonly DateTimeOffset StartTime = new(2026, 11, 11, 2, 0, 0, TimeSpan.Zero);

    // Long enough that no wait of a test that passes ever runs out.
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // A backup policy for the tests that need the repository to have one, whatever it says.
    public static readonly BackupPolicy Policy = new(TimeSpan.FromDays(30), "local") { TimeValidation = BackupTimeValidation.SystemClock };

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();

    // A name for this run of the tests that no other run has had. Not the process ID, which the system uses again: a folder that an earlier run left
    // under the same name can be one that cannot be deleted, such as one whose repository is a link, or one that something is still looking at.
    private static readonly string _run = Guid.NewGuid().ToString("N")[..8];

    private static int _counter;

    public RepoOwnerTestHarness(bool createDirectory = true)
    {
        string name = "RepoOwner_" + _run + "_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);

        Root = _appDir.CombineDirectory(name, PathOptions.None);
        Root.Create();
        BaseDirectory = Root.CombineDirectory("repo", PathOptions.None);

        if (createDirectory)
            BaseDirectory.Create();
    }

    // The directory that holds the base directory, so that a test can put other things beside the repository.
    public IAbsoluteDirectoryPath Root { get; }

    public IAbsoluteDirectoryPath BaseDirectory { get; }

    public ManualTimeProvider Time { get; init; } = new(StartTime);

    // The validation of the clock that the owners of the harness share, and those of another harness that is given it, as the repositories of a process do. The
    // time of a question runs out only when the test moves the clock.
    public ReferenceTimeValidation ReferenceTime
    {
        get => field ??= new ReferenceTimeValidation(Time, Time.ManualTimers);
        init;
    }

    public RepoLayout Layout => field ??= new RepoLayout(BaseDirectory);

    // An owner on the harness's clock. A caller's wait for a take is counted in real time all the same, as the owner counts it whatever clock it is
    // given, so a test whose take keeps failing gets its answer when its wait runs out. The health checks only run when a test calls them or moves
    // the clock: the interval is far longer than any test. A session start takes a file's lock only if it is free: a budget that is counted on a
    // clock that does not move would never be spent.
    //
    // The floor of free space is off unless a test sets one, so that no test depends on how full the volume of the machine is. The removal rule is
    // Manual unless a test gives one: nothing is removed that a test did not ask for. So is the schedule: no run is made that a test did not ask for.
    //
    // A repository of format version 1 or 2 is upgraded only by an owner that the test allows to. With manual timers, what the owner waits for by its clock
    // runs out when the test moves the clock, and only then.
    //
    // Work on the targets that a test scripts also says what a reclaim finds of their chains, if it can.
    public RepoOwner NewOwner(
        IAbsoluteDirectoryPath? baseDirectory = null, TimeSpan? accessWait = null, TimeSpan? sessionStartCleanupWait = null,
        TimeSpan? takeRetryDelay = null, long minimumFreeSpace = 0, JournalEngineOptions? journal = null, DeletedFileRemoval? removalRule = null,
        IIndeterminateFileResolver? resolver = null, HousekeepingSchedule? schedule = null, bool allowUpgrade = false,
        FileRepoBackupServices? backupServices = null, IBackupTargetWork? backupTargetWork = null, bool hasManualTimers = false,
        IBackupChainCheck? backupChainCheck = null)
    {
        var options = new RepoOwnerOptions
        {
            RemovalRule = removalRule ?? DeletedFileRemoval.Manual,
            IndeterminateFileResolver = resolver,
            Schedule = schedule ?? HousekeepingSchedule.Manual,
            AccessWait = accessWait ?? Timeout,
            SessionStartWait = TimeSpan.Zero,
            SessionStartCleanupWait = sessionStartCleanupWait,
            TakeRetryDelay = takeRetryDelay ?? TimeSpan.FromMilliseconds(10),
            HealthCheckInterval = TimeSpan.FromHours(1),
            MinimumFreeSpace = minimumFreeSpace,
            Journal = journal,
            AllowUpgrade = allowUpgrade,
            BackupServices = backupServices,
            BackupTargetWork = backupTargetWork,
            ReferenceTime = ReferenceTime,
            BackupChainCheck = backupChainCheck ?? backupTargetWork as IBackupChainCheck,
        };

        return new RepoOwner(baseDirectory ?? BaseDirectory, hasManualTimers ? Time.ManualTimers : Time, options);
    }

    // An owner on the system clock, for the tests of waits that have to run out, set up as an application sets it up but for the waits: the
    // session start has the budget that the owner works out from the access wait, unless the test gives one.
    public RepoOwner NewRealTimeOwner(
        TimeSpan accessWait, TimeSpan? healthCheckInterval = null, TimeSpan? sessionStartWait = null, DeletedFileRemoval? removalRule = null,
        HousekeepingSchedule? schedule = null)
    {
        var options = new RepoOwnerOptions
        {
            RemovalRule = removalRule ?? DeletedFileRemoval.Manual,
            Schedule = schedule ?? HousekeepingSchedule.Manual,
            AccessWait = accessWait,
            SessionStartWait = sessionStartWait,
            TakeRetryDelay = TimeSpan.FromMilliseconds(10),
            HealthCheckInterval = healthCheckInterval ?? TimeSpan.FromHours(1),
            MinimumFreeSpace = 0,
        };

        return new RepoOwner(BaseDirectory, TimeProvider.System, options);
    }

    // For a test of something that only Windows does: reported as inconclusive elsewhere, and not as passed.
    public static void RequireWindows(string what)
    {
        if (!OperatingSystem.IsWindows())
            throw new AssertInconclusiveException(what + " only on Windows.");
    }

    // A repository that an instance created and has left again.
    public async Task CreateRepositoryAsync()
    {
        await using var creator = NewOwner();
        await creator.OpenAsync(create: true);
    }

    // Gives the repository, which no instance has open, a backup policy as an attach leaves one, but for the directories of the backup.
    public void AttachPolicyOnDisk(BackupPolicy? policy = null)
    {
        Layout.Backup.Directory.Create();
        BackupKeyFile.Write(Layout.Backup.PolicyFile, new BackupPolicyFile(policy ?? Policy).GetContent());
        Layout.ReadInfoFile().WithBackupPolicyAttached(true).Write(BaseDirectory);
    }

    public async Task<RepoOwner> OpenNewOwnerAsync(bool create = true)
    {
        var owner = NewOwner();
        await owner.OpenAsync(create);
        return owner;
    }

    // Every file and directory under a directory: its path, and for a file its length, its last write time and a hash of its content.
    public static string TreeSnapshot(IAbsoluteDirectoryPath directory)
    {
        var lines = Directory.EnumerateFileSystemEntries(directory.PathExport, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(directory.PathExport, p) + (File.Exists(p) ? ":" + Describe(p) : "/"))
            .Order(StringComparer.Ordinal);

        return string.Join("\n", lines);

        static string Describe(string file)
        {
            var info = new FileInfo(file);
            byte[] content = File.ReadAllBytes(file);

            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}:{Convert.ToHexString(SHA256.HashData(content))}";
        }
    }

    // A group with a main file in it.
    public static IAbsoluteFilePath CreateGroup(RepoLayout layout, Guid fileGuid)
    {
        var group = layout.GetGroupDirectory(fileGuid);
        group.Create();

        var main = group.CombineFile(FileRepoPaths.MainFileName + ".txt", PathOptions.None);
        File.WriteAllText(main.PathExport, "content of " + fileGuid.ToString("D"));

        return main;
    }

    public Guid CreateExistingFile()
    {
        var fileGuid = FileId.CreateSequential().Guid;
        CreateGroup(Layout, fileGuid);
        return fileGuid;
    }

    public bool HasGroup(Guid fileGuid) => Layout.GetGroupDirectory(fileGuid).Exists;

    // An add on the journal as a transaction over the owner makes it: under the file's lock, the journal first, and the group only once
    // the journal says that the line is confirmed.
    public static async Task<(JournalAddResult Result, Guid File)> TryAddAsync(RepoOwner owner, JournalTransaction transaction)
    {
        var fileGuid = FileId.CreateSequential().Guid;

        using var fileLock = await owner.FileLocks.LockAsync(fileGuid);
        var result = await owner.Journal.AddAsync(transaction, fileGuid);

        if (result is JournalAddResult.Added)
            CreateGroup(owner.Layout, fileGuid);

        return (result, fileGuid);
    }

    public static async Task<Guid> AddAsync(RepoOwner owner, JournalTransaction transaction)
    {
        var (result, fileGuid) = await TryAddAsync(owner, transaction);

        result.ShouldBe(JournalAddResult.Added);
        return fileGuid;
    }

    // A transaction with one added file, not staged, and the file.
    public static async Task<(JournalTransaction Transaction, Guid File)> OpenWithFileAsync(RepoOwner owner)
    {
        var transaction = owner.Journal.Begin();
        return (transaction, await AddAsync(owner, transaction));
    }

    // A transaction with one added file, staged, with its staging confirmed and no database commit attempt noted, and the file.
    public static async Task<(JournalTransaction Transaction, Guid File)> StagedWithFileAsync(RepoOwner owner)
    {
        var (transaction, file) = await OpenWithFileAsync(owner);
        (await owner.Journal.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        return (transaction, file);
    }

    // The state that the state lines of a transaction give it, as a session start and a run read it, or null if the journal holds no line of it.
    public JournalReadState? StateInJournal(JournalTransaction transaction)
    {
        return ReadJournal().Transactions.TryGetValue(transaction.TransactionId, out var status) ? status.State : null;
    }

    // A transaction with the specified number of added files and of deletions, not staged.
    public async Task<JournalTransaction> OpenTransactionAsync(RepoOwner owner, int adds = 1, int deletions = 0)
    {
        var transaction = owner.Journal.Begin();

        for (int i = 0; i < adds; i++)
            await AddAsync(owner, transaction);

        for (int i = 0; i < deletions; i++)
            owner.Journal.Delete(transaction, CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);

        return transaction;
    }

    // A transaction that is staged, and whose database commit is in flight: the check before the attempt has passed.
    public async Task<JournalTransaction> AttemptingTransactionAsync(RepoOwner owner, int adds = 1, int deletions = 0)
    {
        var transaction = await OpenTransactionAsync(owner, adds, deletions);

        (await owner.Journal.StageAndBeginAttemptAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);

        return transaction;
    }

    // The files that a transaction has in the set of the owner's journal.
    public static List<Guid> FilesInSet(RepoOwner owner, JournalTransaction transaction)
    {
        var files = new Dictionary<Guid, JournalFileStatus>();
        owner.Journal.CopyFilesTo(files);

        return [.. files.Where(f => f.Value.TransactionId == transaction.TransactionId).Select(f => f.Key)];
    }

    // Lists the journal directory and reads the input of the journal in both passes, as a session start and a run read it.
    public JournalReaderTestHarness.Reading ReadJournal() => JournalReaderTestHarness.Read(JournalListing.Read(Layout.Journal.Directory));

    // The kinds of the lines of one transaction in the journal, as the letters they are written with.
    public string KindsInJournal(JournalTransaction transaction)
    {
        return string.Concat(ReadJournal().Lines.Where(l => l.Transaction == transaction.TransactionId).Select(l => (char)l.Kind));
    }

    // Makes the next flush of the owner's session of the journal fail, as on a volume that has gone, which ends the session.
    public static void FailNextJournalFlush(RepoOwner owner)
    {
        var session = owner.JournalSession.ShouldNotBeNull();
        var previous = session.StepHook;
        int flushes = 0;

        session.StepHook = (step, segment) =>
        {
            previous?.Invoke(step, segment);

            if (step is JournalSessionStep.Flushing && Interlocked.Increment(ref flushes) is 1)
                throw new IOException("The volume has gone.");
        };
    }

    // Makes every append to the owner's session of the journal fail from now on, as on a volume that is full. The first one ends the
    // session.
    public static void FailJournalAppends(RepoOwner owner)
    {
        var session = owner.JournalSession.ShouldNotBeNull();
        var previous = session.StepHook;

        session.StepHook = (step, segment) =>
        {
            previous?.Invoke(step, segment);

            if (step is JournalSessionStep.Appending)
                throw new IOException("The volume is full.");
        };
    }

    public Guid ReadSessionIdOnDisk()
    {
        SessionFile.ReadByPath(Layout.SessionFilePath, out var id).ShouldBe(SessionIdRead.Id);
        return id;
    }

    // Puts a session ID in the session file from outside, which only works while no owner has the file open.
    public void WriteSessionIdOnDisk(Guid sessionId) => File.WriteAllText(Layout.SessionFilePath.PathExport, sessionId.ToString("N") + "\n");

    // The session ID as a stream that is open on the session file reads it, for a test that keeps every other handle from reading it.
    public static Guid ReadSessionIdOnDisk(FileStream sessionFile)
    {
        byte[] content = new byte[33];

        sessionFile.Position = 0;
        sessionFile.ReadExactly(content);

        return Guid.ParseExact(System.Text.Encoding.ASCII.GetString(content, 0, 32), "N");
    }

    // Every notice that is queued, in order.
    public static List<RepoOwnerNotice> DrainNotices(RepoOwner owner)
    {
        var notices = new List<RepoOwnerNotice>();

        while (owner.TryDequeueNotice(out var notice))
            notices.Add(notice);

        return notices;
    }

    // Makes the next ownership check of the owner fail the way a lock handle that has died does, once.
    //
    // Every "dead handle" in the owner's tests is made this way: the hook throws before the probe is made. No test probes a handle that has really
    // died, which takes a volume that goes away, and none makes a probe hang inside the operating system. What is tested is what the owner does once
    // a probe has failed, and that a probe held up at a hook holds up nothing else.
    public static void FailNextProbe(RepoOwner owner)
    {
        var previous = owner.StepHook;
        bool failed = false;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing && !failed)
            {
                failed = true;
                owner.StepHook = previous;
                throw new IOException("The volume has gone.");
            }

            previous?.Invoke(step);
        };
    }

    // Makes the next write of a session ID by the owner fail, once. At SessionIdWriting nothing has reached the file, which holds what it held. At
    // SessionIdWritten the new ID is in the file, and the take does not get to know that the write succeeded, as when the flush fails.
    public static void FailNextSessionIdWrite(RepoOwner owner, RepoOwnerStep where)
    {
        (where is RepoOwnerStep.SessionIdWriting or RepoOwnerStep.SessionIdWritten).ShouldBeTrue();

        var previous = owner.StepHook;
        bool failed = false;

        owner.StepHook = step =>
        {
            if (step == where && !failed)
            {
                failed = true;
                owner.StepHook = previous;
                throw new IOException(SessionIdWriteFailure);
            }

            previous?.Invoke(step);
        };
    }

    // One take of the owner whose write of a session ID fails (see FailNextSessionIdWrite). The take reports the failure and holds nothing.
    public static async Task FailTakeAtSessionIdWriteAsync(RepoOwner owner, RepoOwnerStep where)
    {
        FailNextSessionIdWrite(owner, where);

        var error = await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        error.Message.ShouldBe(SessionIdWriteFailure);
        (owner.IsLockHeld, owner.IsTakeInProgress).ShouldBe((false, false));
    }

    // A health check that fails: the instance gives the lock up and takes nothing back.
    public static void FailHealthCheck(RepoOwner owner)
    {
        FailNextProbe(owner);
        owner.RunHealthCheck();
        owner.IsLockHeld.ShouldBeFalse();
    }

    // The same for what flushes many files one after another, such as a whole backup: on a machine whose disk is busy each flush can take a good part of a second.
    public static readonly TimeSpan LongTimeout = TimeSpan.FromMinutes(5);

    // Waits, in real time, until something that another thread brings about has come about.
    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        while (!condition())
        {
            stopwatch.Elapsed.ShouldBeLessThan(timeout ?? Timeout, "the condition was never met");
            await Task.Delay(10);
        }
    }

    // Holds the owner's work up at a step until the returned gate is opened. The work waits on the thread it runs on.
    public static Gate HoldAt(RepoOwner owner, RepoOwnerStep where)
    {
        var gate = new Gate();
        var previous = owner.StepHook;

        owner.StepHook = step =>
        {
            previous?.Invoke(step);

            if (step == where)
                gate.Enter();
        };

        return gate;
    }

    internal sealed class Gate
    {
        private readonly ManualResetEventSlim _reached = new();
        private readonly ManualResetEventSlim _open = new();

        public void Enter()
        {
            _reached.Set();
            _open.Wait(Timeout).ShouldBeTrue("the gate was never opened");
        }

        public void WaitUntilReached() => _reached.Wait(Timeout).ShouldBeTrue("the step was never reached");

        public void Open() => _open.Set();
    }
}
