using System.Globalization;
using FulcrumFS.Journal;

namespace FulcrumFS;

// A journal directory of its own, a clock that the test moves, and instances of the journal over it: each with a fake repository, the holds
// of the repository lock that it has taken, and the session that its last take started.
//
// The repository lock is modelled as the plan argues about it: whoever wrote the session ID last is the owner, and every other instance's
// ownership check fails from that write on. An instance takes the lock by writing its "ID" (see Instance.TakeAsync) and then making the journal's
// session start under the new hold, as the owner does. Nothing stops two instances from being in the directory at once, which is what the tests of
// an instance that has lost the lock without knowing it need: the real lock is exclusive, so two real owners never overlap.
//
// WHAT THE MODEL CANNOT SHOW, and what is therefore tested on the real owner (RepoOwnerLateCommitTests, RepoOwnerJournalEngineTests, and the
// same-owner half of JournalEngineCrashTests):
//
// - The owner's ordering. Here a hold is given up in one step, and the instance knows at once that its session has ended. The real owner
//   learns of it later than the session does: a session ends by itself and answers the callers that waited for a flush before the owner has
//   forgotten the hold. Whatever asks the owner for the lock in that moment, as a late commit does, meets nothing like it here.
// - The take. Here it cannot fail, be under way for another caller, be waited for or time out, and a second take of one instance needs no
//   lock file to be free.
// - The check itself: the probe of the lock handle, the read of the session ID by its path, and a hold that is released under a check.
//
// So the model is for the journal's own logic, and for true overlap of two owners. It is more permissive than the real lock, which is the
// point of it, and says nothing about the owner. Every case that the real lock can express, one owner whose session ends and that takes the
// lock again, and two owners in sequence, belongs on the real owner.
internal sealed class JournalEngineTestHarness
{
    public static readonly DateTimeOffset StartTime = new(2026, 11, 11, 2, 0, 0, TimeSpan.Zero);

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly string _run = Guid.NewGuid().ToString("N")[..8];

    private static int _counter;

    private readonly FakeJournalHost _disk = new();

    // The hold that wrote the session ID last, or anything else that stands for another owner.
    private volatile object? _owner;

    // With manual timers, a wait that the journal makes ends only when the test moves the clock.
    public JournalEngineTestHarness(JournalEngineOptions? options = null, bool hasManualTimers = false)
    {
        string name = "JournalEngine_" + _run + "_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);

        BaseDirectory = _appDir.CombineDirectory(name, PathOptions.None);
        BaseDirectory.Create();

        Options = options ?? new JournalEngineOptions();
        EngineTime = hasManualTimers ? Time.ManualTimers : Time;
        Journal = new JournalDirectory(BaseDirectory);
        Journal.Create();

        Main = NewInstance();
    }

    public IAbsoluteDirectoryPath BaseDirectory { get; }

    public JournalDirectory Journal { get; }

    public IAbsoluteDirectoryPath Directory => Journal.Directory;

    public JournalEngineOptions Options { get; }

    public ManualTimeProvider Time { get; } = new(StartTime);

    public DateTime UtcNow => Time.UtcNow.UtcDateTime;

    private TimeProvider EngineTime { get; }

    // The first instance, which most tests have alone.
    public Instance Main { get; }

    public JournalEngine Engine => Main.Engine;

    public FakeJournalHost Host => Main.Host;

    public static Guid NewFile() => FileId.CreateSequential().Guid;

    // A harness whose first instance has taken the lock and started its first session, on an empty journal.
    public static async Task<JournalEngineTestHarness> StartedAsync(JournalEngineOptions? options = null, bool hasManualTimers = false)
    {
        var h = new JournalEngineTestHarness(options, hasManualTimers);
        await h.Main.TakeAsync();
        return h;
    }

    // The mark alone, for a test of what follows from it. The journal has no operation that sets it: it is set by the cut of a run that noted the
    // transaction and waited for it (see JournalEngineReportTests).
    public static void MarkReported(JournalEngine engine, JournalTransaction transaction)
    {
        using (engine.Lock.EnterGuard())
        {
            transaction.State.ShouldBe(JournalTransactionState.Staged);
            transaction.IsReported = true;
        }
    }

    // Another instance on the same repository, as another process is: it sees the same journal directory and the same groups, and has a journal,
    // a memory and file locks of its own.
    public Instance NewInstance() => new(this);

    // What a crash and a restart of the process do: the handles of the instance are closed, everything in its memory is gone, and a new instance is
    // over the same directory. The groups are on disk and stay. The new instance has not taken the lock yet.
    public Instance Restart(Instance crashed)
    {
        crashed.Session?.NoteLockGivenUp();
        return NewInstance();
    }

    // Stands for another instance that has written its session ID: every hold that was taken before fails its next ownership check.
    public void LetAnotherInstanceWriteItsId() => _owner = new object();

    // A group that exists and that no unfinished transaction is adding: a file that a transaction can delete.
    public Guid CreateExistingFile()
    {
        var fileGuid = NewFile();
        _disk.CreateGroup(fileGuid);
        return fileGuid;
    }

    public bool HasGroup(Guid fileGuid) => _disk.HasGroup(fileGuid);

    // The names of the files in the journal directory itself, in order.
    public List<string> FileNames() => [.. Directory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];

    // Lists the journal directory and reads its input in both passes, as a session start and a run read it. A segment that a session is still
    // appending to is read as long as it is at that moment.
    public JournalReaderTestHarness.Reading Read() => JournalReaderTestHarness.Read(JournalListing.Read(Directory));

    // The lines of one transaction in the input, in the order they stand.
    public List<JournalSegmentLine> LinesOf(JournalTransactionId transaction) => [.. Read().Lines.Where(l => l.Transaction == transaction)];

    public List<JournalSegmentLine> LinesOf(JournalTransaction transaction) => LinesOf(transaction.TransactionId);

    // The kinds of the lines of one transaction in the input, as the letters they are written with: "AAS" for two adds and a staging.
    public string Kinds(JournalTransactionId transaction) => string.Concat(LinesOf(transaction).Select(l => (char)l.Kind));

    public string Kinds(JournalTransaction transaction) => Kinds(transaction.TransactionId);

    // The state that the state lines in the input give a transaction, or null if the input holds no line of it.
    public JournalReadState? StateOf(JournalTransactionId transaction)
    {
        return Read().Transactions.TryGetValue(transaction, out var status) ? status.State : null;
    }

    public JournalReadState? StateOf(JournalTransaction transaction) => StateOf(transaction.TransactionId);

    // A segment or a carry as an earlier session left it, written as it stands.
    public void WriteSegment(long number, params JournalSegmentLine[] lines) => WriteFile(JournalFileName.Segment(number).ToString(), Content(lines));

    public void WriteCarry(long number, params JournalSegmentLine[] lines) => WriteFile(JournalFileName.Carry(number).ToString(), Content(lines));

    public void WriteFile(string fileName, byte[] content) => File.WriteAllBytes(Directory.CombineFile(fileName, PathOptions.None).PathExport, content);

    public static byte[] Content(params JournalSegmentLine[] lines) => JournalReaderTestHarness.Content(lines);

    // The transaction whose ID spells the number.
    public static JournalTransactionId Tx(int number) => new((ulong)number);

    // A file that a line lists, with a group if the add that listed it got as far as creating one.
    public Guid NewAddedFile(bool hasGroup = true) => hasGroup ? CreateExistingFile() : NewFile();

    // Cuts a file of the journal short, as a power loss does to what was never flushed.
    public void Truncate(string fileName, long length)
    {
        using var stream = new FileStream(Directory.CombineFile(fileName, PathOptions.None).PathExport, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.SetLength(length);
    }

    public sealed class Instance
    {
        private readonly JournalEngineTestHarness _harness;

        internal Instance(JournalEngineTestHarness harness)
        {
            _harness = harness;

            Host = new FakeJournalHost(harness._disk);
            Engine = new JournalEngine(harness.Journal, Host, harness.EngineTime, harness.Options);

            // A late commit asks its host for the take. Unless a test says otherwise, the instance makes it if it does not hold the lock.
            Host.Taking = async () =>
            {
                if (Hold is not { IsGivenUp: false })
                    await TakeAsync();

                return new RepoLockResult(RepoLockStatus.Held);
            };
        }

        public JournalEngine Engine { get; }

        public FakeJournalHost Host { get; }

        // The holds of the repository lock that the instance has taken, in order, and the last of them.
        public List<FakeJournalLockHold> Holds { get; } = [];

        public FakeJournalLockHold? Hold { get; private set; }

        // The session that the last take started, or null if the instance has not taken the lock or its last take failed.
        public JournalSession? Session { get; private set; }

        // Called by a take once it has written its session ID and before the journal's session start begins.
        public Action? IdWritten { get; set; }

        // The budget that a session start gets for the locks of the files it removes. Zero takes a lock only if it is free: the manual clock does
        // not move by itself, so a budget that is counted on it would never be spent.
        public TimeSpan LockWaitBudget { get; set; } = TimeSpan.Zero;

        public bool IsOwner => ReferenceEquals(_harness._owner, Hold);

        // A take of the repository lock, as the owner makes it: the write of a new session ID, from which every other instance's ownership check
        // fails, and then the journal's session start under the new hold. A start that fails gives the hold up, and the take with it.
        public async Task<JournalSessionStartResult> TakeAsync(CancellationToken cancellationToken = default)
        {
            var hold = new FakeJournalLockHold();
            hold.IsOwner = _ => ReferenceEquals(_harness._owner, hold);

            // The hold before is given up before a take is made, which ends its session.
            Hold?.GiveUp();

            _harness._owner = hold;
            Holds.Add(hold);
            Hold = hold;
            Session = null;

            IdWritten?.Invoke();

            try
            {
                var started = await Engine.StartSessionAsync(hold, LockWaitBudget, cancellationToken);

                hold.Session = started.Session;
                Session = started.Session;

                return started.Result;
            }
            catch
            {
                hold.GiveUp();
                throw;
            }
        }

        // An add as a transaction over the owner makes it: under the file's lock, the journal first and the group only if the journal says so.
        public async Task<(JournalAddResult Result, Guid File)> TryAddAsync(JournalTransaction transaction, Action<Guid>? confirmed = null)
        {
            var fileGuid = NewFile();

            using var fileLock = await Host.FileLocks.LockAsync(fileGuid);
            var result = await Engine.AddAsync(transaction, fileGuid);

            if (result is JournalAddResult.Added)
            {
                confirmed?.Invoke(fileGuid);
                Host.CreateGroup(fileGuid);
            }

            return (result, fileGuid);
        }

        public async Task<Guid> AddAsync(JournalTransaction transaction)
        {
            var (result, fileGuid) = await TryAddAsync(transaction);

            result.ShouldBe(JournalAddResult.Added);
            return fileGuid;
        }

        // A transaction with the specified number of added files and of deletions, not staged.
        public async Task<JournalTransaction> OpenAsync(int adds = 1, int deletions = 0)
        {
            var transaction = Engine.Begin();

            for (int i = 0; i < adds; i++)
                await AddAsync(transaction);

            for (int i = 0; i < deletions; i++)
                Engine.Delete(transaction, _harness.CreateExistingFile()).ShouldBe(JournalDeleteResult.Recorded);

            return transaction;
        }

        // A staged transaction whose staging is confirmed, and for which no database commit attempt has been noted.
        public async Task<JournalTransaction> StagedAsync(int adds = 1, int deletions = 0)
        {
            var transaction = await OpenAsync(adds, deletions);

            (await Engine.StageAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            return transaction;
        }

        // A staged transaction whose database commit is in flight: the staging began its first attempt, as a commit around a database commit
        // has it do.
        public async Task<JournalTransaction> AttemptingAsync(int adds = 1, int deletions = 0)
        {
            var transaction = await OpenAsync(adds, deletions);

            (await Engine.StageAndBeginAttemptAsync(transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
            return transaction;
        }

        // The files that the journal's set holds, each with the state of its transaction.
        public Dictionary<Guid, JournalFileStatus> Files()
        {
            var files = new Dictionary<Guid, JournalFileStatus>();
            Engine.CopyFilesTo(files);
            return files;
        }

        // The files that a transaction has in the set.
        public List<Guid> FilesOf(JournalTransactionId transaction) => [.. Files().Where(f => f.Value.TransactionId == transaction).Select(f => f.Key)];

        public List<Guid> FilesOf(JournalTransaction transaction) => FilesOf(transaction.TransactionId);

        // The number of the segment that the session appends to.
        public long ActiveSegmentNumber
        {
            get {
                using var journal = Session!.EnterLock();
                return journal.ActiveSegment.Number;
            }
        }

        public JournalSegment ActiveSegment
        {
            get {
                using var journal = Session!.EnterLock();
                return journal.ActiveSegment;
            }
        }

        // Makes every append of the session from the specified one on fail, counted from zero over the appends made from now: what a volume
        // that has filled up or gone away does. The first one that fails ends the session.
        public void FailAppendsFrom(int index)
        {
            var session = Session!;
            var previous = session.StepHook;
            int appends = 0;

            session.StepHook = (step, segment) =>
            {
                previous?.Invoke(step, segment);

                if (step is JournalSessionStep.Appending && Interlocked.Increment(ref appends) > index)
                    throw new IOException("The volume is full.");
            };
        }

        // Makes the next flush of the session fail, which ends the session.
        public void FailNextFlush()
        {
            var session = Session!;
            var previous = session.StepHook;
            int flushes = 0;

            session.StepHook = (step, segment) =>
            {
                previous?.Invoke(step, segment);

                if (step is JournalSessionStep.Flushing && Interlocked.Increment(ref flushes) is 1)
                    throw new IOException("The volume has gone.");
            };
        }

        // Makes the next ownership check of the instance's hold fail, as when its lock handle has died, which ends the session.
        public void FailNextCheck()
        {
            var hold = Hold!;
            var previous = hold.IsOwner;
            int first = hold.Checks + 1;

            hold.IsOwner = number => number != first && previous(number);
        }

        // Runs something once, when the session reaches a step: as another thread, or another instance, that acts at that moment.
        public void At(JournalSessionStep where, Action action)
        {
            var session = Session!;
            var previous = session.StepHook;
            int reached = 0;

            session.StepHook = (step, segment) =>
            {
                previous?.Invoke(step, segment);

                if (step == where && Interlocked.Increment(ref reached) is 1)
                    action();
            };
        }

        // Runs something once, when the journal reaches a step.
        public void At(JournalStep where, Action action)
        {
            var previous = Engine.StepHook;
            int reached = 0;

            Engine.StepHook = (step, transaction) =>
            {
                previous?.Invoke(step, transaction);

                if (step == where && Interlocked.Increment(ref reached) is 1)
                    action();
            };
        }

        // Holds the journal's work up at a step until the returned gate is opened. Only the first time the step is reached is held up.
        public RepoOwnerTestHarness.Gate HoldAt(JournalStep where)
        {
            var gate = new RepoOwnerTestHarness.Gate();
            At(where, gate.Enter);
            return gate;
        }
    }
}
