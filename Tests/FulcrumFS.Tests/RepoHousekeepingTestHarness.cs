using FulcrumFS.Journal;

namespace FulcrumFS;

// A repository whose owner holds the real lock, the run over it, on a
// clock that the test moves, and what a test needs to make each kind of transaction, to put files into the journal as an earlier owner or an
// instance without the lock left them, and to look at what a run made of them.
//
// One owner, and two owners in sequence (Restart), are on the real owner and the real lock here. Two owners that overlap, which the real lock
// cannot produce, are in RepoHousekeepingOverlapTests, which says how it models the lock.
internal sealed class RepoHousekeepingTestHarness : IAsyncDisposable
{
    public static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly RepoHousekeepingOptions? _options;

    private RepoHousekeepingTestHarness(
        RepoOwnerTestHarness owners, RepoOwner owner, RepoHousekeepingOptions? options, RepoHousekeepingScheduler? scheduler = null)
    {
        _options = options;

        Owners = owners;
        Owner = owner;

        // Under a schedule that makes runs, a scheduler of the harness's own, whose timer fires only when the test moves the clock.
        Scheduler = owner.Schedule.IsManual ? null : scheduler ?? new RepoHousekeepingScheduler(owners.Time, owners.Time.ManualTimers);
        Run = new RepoHousekeeping(owner, owners.Time, options, scheduler: Scheduler);
    }

    public RepoOwnerTestHarness Owners { get; }

    public RepoOwner Owner { get; }

    public RepoHousekeeping Run { get; }

    // The scheduler of the run, under a schedule that makes runs; null under the manual schedule.
    public RepoHousekeepingScheduler? Scheduler { get; }

    public JournalEngine Journal => Owner.Journal;

    public RepoLayout Layout => Owners.Layout;

    public JournalDirectory Directory => Owners.Layout.Journal;

    public ManualTimeProvider Time => Owners.Time;

    public DateTime UtcNow => Owners.Time.UtcNow.UtcDateTime;

    public DateTime Today => UtcNow.Date;

    // A cut-off under which every deletion that was recorded more than a second before the current time of the clock is due.
    public RepoRunCutOff Due => RepoRunCutOff.At(UtcNow);

    // A new repository whose owner holds the lock and has started its first session of the journal. The owner, and so the run, has the manual
    // removal rule unless the test gives another: the run takes the cut-off that a test hands it. It has no resolver unless the test gives one.
    // The schedule is the manual one unless the test gives another, so that no run is made that a test did not ask for.
    public static async Task<RepoHousekeepingTestHarness> CreateAsync(
        RepoHousekeepingOptions? options = null, DeletedFileRemoval? removalRule = null, IIndeterminateFileResolver? resolver = null,
        HousekeepingSchedule? schedule = null)
    {
        var owners = new RepoOwnerTestHarness();
        var owner = owners.NewOwner(removalRule: removalRule, resolver: resolver, schedule: schedule);

        await owner.OpenAsync(create: true);
        RepoOwnerTestHarness.DrainNotices(owner);

        return new RepoHousekeepingTestHarness(owners, owner, options);
    }

    // A repository with a backup policy, whose owner has backup services unless the test says otherwise. Its runs seal what they report. The
    // harness makes the steps of a run alone, before which no target is asked for its highest number, so no run starts the base of one (see
    // BackupTargetWorkTestHarness for runs that do, on an owner whose work is scripted).
    public static async Task<RepoHousekeepingTestHarness> CreateUnderPolicyAsync(
        RepoHousekeepingOptions? options = null, DeletedFileRemoval? removalRule = null, IIndeterminateFileResolver? resolver = null, bool hasServices = true)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();
        owners.AttachPolicyOnDisk();

        var services = hasServices ? new BackupPolicyTestSupport.RecordingProvider().ToServices() : null;
        var owner = owners.NewOwner(removalRule: removalRule, resolver: resolver, backupServices: services);

        await owner.OpenAsync(create: false);
        RepoOwnerTestHarness.DrainNotices(owner);

        return new RepoHousekeepingTestHarness(owners, owner, options);
    }

    // A harness over an owner that a test made itself, on the directory of the owners' harness or on another path that leads to it. The run goes
    // by the owner's removal rule.
    public static RepoHousekeepingTestHarness Over(
        RepoOwnerTestHarness owners, RepoOwner owner, RepoHousekeepingOptions? options = null, RepoHousekeepingScheduler? scheduler = null)
    {
        return new RepoHousekeepingTestHarness(owners, owner, options, scheduler);
    }

    public ValueTask DisposeAsync() => Owner.DisposeAsync();

    // What a stop of the process and a start of another do: the owner is disposed, which appends nothing and removes nothing, everything in its
    // memory is gone, and a new owner takes the lock on the same directory, which starts a session. The harness that is returned is over the new
    // owner.
    //
    // What the new owner needs before its session start, such as a hook, is set by the action.
    public async Task<RepoHousekeepingTestHarness> RestartAsync(Action<RepoOwner>? configure = null)
    {
        await Owner.DisposeAsync();

        var owner = Owners.NewOwner(
            removalRule: Owner.RemovalRule, resolver: Owner.IndeterminateFileResolver, schedule: Owner.Schedule, backupServices: Owner.BackupServices);

        configure?.Invoke(owner);

        await owner.OpenAsync(create: false);

        return new RepoHousekeepingTestHarness(Owners, owner, _options, Scheduler);
    }

    // The same owner after its session has ended at a failed ownership check: its next operation takes the lock again, which starts a session.
    public async Task LoseAndRetakeLockAsync()
    {
        RepoOwnerTestHarness.FailHealthCheck(Owner);
        await Owner.EnsureLockAsync();
    }

    public async Task<RepoRunStepsResult> RunAsync(RepoRunCutOff cutOff, CancellationToken cancellationToken = default)
    {
        return await Run.RunStepsAsync(cutOff, cancellationToken);
    }

    // A run that is expected to make all of its steps.
    public async Task<RepoRunStepsResult> RunToCompletionAsync(RepoRunCutOff cutOff)
    {
        var result = await Run.RunStepsAsync(cutOff);

        result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, result.Error?.ToString());
        return result;
    }

    // Runs until a run finds nothing to consume, and returns the number of runs that cut.
    public async Task<int> SettleAsync(RepoRunCutOff cutOff)
    {
        for (int cuts = 0; cuts < 8; cuts++)
        {
            if (!(await RunToCompletionAsync(cutOff)).HasCut)
                return cuts;
        }

        throw new ShouldAssertException("The journal never came to hold nothing for a run to consume.");
    }

    // Files and groups

    // A file that exists in the repository: a group with a main file in it.
    public Guid CreateFile() => Owners.CreateExistingFile();

    public Guid[] CreateFiles(int count)
    {
        var files = new Guid[count];

        for (int i = 0; i < count; i++)
            files[i] = CreateFile();

        return files;
    }

    public static Guid NewFileId() => FileId.CreateSequential().Guid;

    public bool IsInFiles(Guid fileGuid) => Layout.GetGroupDirectory(fileGuid).Exists;

    public bool IsInRetained(Guid fileGuid) => Layout.GetRetainedGroupDirectory(fileGuid).Exists;

    public bool HasDeletedMarker(Guid fileGuid) => RepoLayout.GetDeletedMarker(Layout.GetGroupDirectory(fileGuid)).Exists;

    // Where a group is, in one word, for assertions that read well.
    public string WhereIs(Guid fileGuid)
    {
        bool files = IsInFiles(fileGuid);
        bool retained = IsInRetained(fileGuid);

        return (files, retained) switch
        {
            (true, true) => "both",
            (true, false) => HasDeletedMarker(fileGuid) ? "files, marked" : "files",
            (false, true) => "retained",
            _ => "gone",
        };
    }

    // The directory that holds the group of a file in the files directory, and the one that holds it in the retained directory.
    public IAbsoluteDirectoryPath GetGroupParent(Guid fileGuid) => Layout.GetGroupDirectory(fileGuid).ParentDirectory!;

    public IAbsoluteDirectoryPath GetRetainedGroupParent(Guid fileGuid) => Layout.GetRetainedGroupDirectory(fileGuid).ParentDirectory!;

    // Moves a group into the retained directory, as a run does that is then stopped before it destroys the group.
    public void MoveToRetained(Guid fileGuid)
    {
        var destination = Layout.GetRetainedGroupDirectory(fileGuid);

        destination.ParentDirectory!.Create();
        Layout.GetGroupDirectory(fileGuid).MoveTo(destination);
    }

    // Makes the move of a group fail as it does when a reader holds a file of the group open, on every platform, until the returned object is
    // disposed.
    public IDisposable HoldGroup(Guid fileGuid)
    {
        var groups = Owner.Groups;
        var previous = groups.MovingHook;

        groups.MovingHook = moving =>
        {
            if (moving == fileGuid)
                throw new IOException("A reader holds a file of the group open.");

            previous?.Invoke(moving);
        };

        return new Release(() => groups.MovingHook = previous);
    }

    // Transactions

    public Task<Guid> AddAsync(JournalTransaction transaction) => RepoOwnerTestHarness.AddAsync(Owner, transaction);

    // A transaction that has added the specified number of new files and deleted the specified files, and is not staged.
    public async Task<Tx> OpenAsync(int adds = 1, params Guid[] deletes)
    {
        var transaction = Journal.Begin();
        var added = new Guid[adds];

        for (int i = 0; i < adds; i++)
            added[i] = await AddAsync(transaction);

        foreach (var file in deletes)
            Journal.Delete(transaction, file).ShouldBe(JournalDeleteResult.Recorded);

        return new Tx(transaction, added);
    }

    // A staged transaction whose staging is confirmed, and for which no database commit attempt has been noted.
    public async Task<Tx> StagedAsync(int adds = 1, params Guid[] deletes)
    {
        var tx = await OpenAsync(adds, deletes);

        (await Journal.StageAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        return tx;
    }

    // A staged transaction whose database commit is in flight.
    public async Task<Tx> AttemptingAsync(int adds = 1, params Guid[] deletes)
    {
        var tx = await OpenAsync(adds, deletes);

        (await Journal.StageAndBeginAttemptAsync(tx.Transaction)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        return tx;
    }

    // A transaction that is committed, at the current time of the clock.
    public async Task<Tx> CommittedAsync(int adds = 0, params Guid[] deletes)
    {
        var tx = await AttemptingAsync(adds, deletes);

        (await Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        return tx;
    }

    // A transaction that is lost, at the current time of the clock: staged, and rolled back while its database commit may have happened.
    public async Task<Tx> LostAsync(int adds = 1, params Guid[] deletes)
    {
        var tx = await AttemptingAsync(adds, deletes);

        (await Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        return tx;
    }

    // A transaction that was never staged and has been rolled back: its groups are gone and it has ended.
    public async Task<Tx> RolledBackAsync(int adds = 1)
    {
        var tx = await OpenAsync(adds);
        await RollBackToEndAsync(tx);

        return tx;
    }

    // Rolls back a transaction that no run has reported, until its groups are gone and it has ended.
    public async Task RollBackToEndAsync(Tx tx)
    {
        var outcome = (await Journal.RollbackAsync(tx.Transaction)).Outcome;

        // Something outside the process (a virus scanner, say) can hold a file of a group open for a moment after it was written. The group's move
        // then fails, and the rollback comes back unfinished, as specified, for the first step of a run to finish: that step is made until it has.
        if (outcome is JournalRollbackOutcome.Unfinished)
            await FinishRollbacksAsync();
        else
            outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
    }

    // Makes the first step of a run until no rollback is unfinished.
    public async Task FinishRollbacksAsync()
    {
        for (int attempt = 0; ; attempt++)
        {
            Owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

            using (run)
            {
                if ((await Journal.FinishRollbacksAsync(run!.CancellationToken)).Unfinished is 0)
                    return;
            }

            attempt.ShouldBeLessThan(10, "the rollback was never finished");
            await Task.Delay(100);
        }
    }

    // A staged transaction that a run had reported, as one does under a backup policy, and that was then rolled back: it has a B line, at the
    // current time of the clock.
    public async Task<Tx> RolledBackAfterReportAsync(int adds = 1, params Guid[] deletes)
    {
        var tx = await StagedAsync(adds, deletes);

        JournalEngineTestHarness.MarkReported(Journal, tx.Transaction);
        (await Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.SentThroughRun);

        return tx;
    }

    // The commit of a lost transaction, which is a late commit: a C that follows the L if no run has consumed the lines of the transaction, and
    // a C and no other line if one has.
    public async Task CommitLateAsync(Tx tx)
    {
        (await Journal.CommitAsync(tx.Transaction)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
    }

    // The files that the journal's set holds, each with the state of its transaction.
    public Dictionary<Guid, JournalFileStatus> Set()
    {
        var files = new Dictionary<Guid, JournalFileStatus>();
        Journal.CopyFilesTo(files);
        return files;
    }

    // The journal on disk

    // The names of the files in the journal directory itself, in order.
    public List<string> JournalFiles() => [.. Directory.Directory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];

    // The number of the segment that the owner's session appends to.
    public long ActiveSegmentNumber
    {
        get {
            using var journal = Owner.JournalSession!.EnterLock();
            return journal.ActiveSegment.Number;
        }
    }

    // Lists the journal directory and reads its input in both passes, as a session start and a run read it.
    public JournalReaderTestHarness.Reading Read() => Owners.ReadJournal();

    // The kinds of the lines of one transaction in the input, as the letters they are written with.
    public string Kinds(JournalTransactionId id) => string.Concat(Read().Lines.Where(l => l.Transaction == id).Select(l => (char)l.Kind));

    public string Kinds(Tx tx) => Kinds(tx.Id);

    // The files of the P lines in the input, in order.
    public List<Guid> ReleasedDeletions()
    {
        return [.. Read().Lines.Where(l => l.Kind is JournalSegmentLineKind.ReleasedDeletion).Select(l => l.FileGuid)];
    }

    // The lines of the carry that counts, in order, or none if there is no carry.
    public List<JournalSegmentLine> CarryLines()
    {
        var listing = JournalListing.Read(Directory.Directory);

        if (!listing.HasCarry)
            return [];

        var carry = JournalListing.FromFileNames(Directory.Directory, [JournalFileName.Carry(listing.CarryNumber).ToString()]);
        return JournalReaderTestHarness.Read(carry).Lines;
    }

    // A segment as an instance that had lost the lock, or an earlier owner, left it, written as it stands.
    public void WriteSegment(long number, params JournalSegmentLine[] lines)
    {
        File.WriteAllBytes(JournalFileName.Segment(number).GetFile(Directory.Directory).PathExport, JournalReaderTestHarness.Content(lines));
    }

    public void WriteCarry(long number, params JournalSegmentLine[] lines)
    {
        File.WriteAllBytes(JournalFileName.Carry(number).GetFile(Directory.Directory).PathExport, JournalReaderTestHarness.Content(lines));
    }

    // The names of the lost files, in order.
    public List<string> LostFiles() => [.. Directory.LostDirectory.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];

    public static string LostName(JournalTransactionId id, DateTime time, bool isReported = false) => new JournalLostFileName(id, time, isReported).ToString();

    public List<JournalLine> ReadLost(string name) => ReadRecord(Directory.LostDirectory.CombineFile(name, PathOptions.None));

    // A lost file as a run, or whatever else writes one, left it.
    public string WriteLost(JournalTransactionId id, DateTime time, bool isReported, params JournalLine[] lines)
    {
        string name = LostName(id, time, isReported);
        File.WriteAllBytes(Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, RecordContent(lines));

        return name;
    }

    // The dates of the day folders of the waiting files, in order.
    public List<DateTime> WaitingDays()
    {
        var days = new List<DateTime>();
        Directory.ListWaitingDays(days);
        days.Sort();

        return days;
    }

    // The waiting files, each as its day folder and its name, in order.
    public List<string> WaitingFiles()
    {
        var names = new List<string>();

        foreach (var day in Directory.WaitingDirectory.GetChildDirectories().OrderBy(d => d.Name, StringComparer.Ordinal))
            names.AddRange(day.GetChildFiles().Select(f => day.Name + "/" + f.Name).Order(StringComparer.Ordinal));

        return names;
    }

    public static string WaitingName(DateTime time, long number) => $"{time:yyyyMMdd}/{JournalWaitingFileName.ForRun(time, number)}";

    public IAbsoluteFilePath GetWaitingFile(string dayAndName)
    {
        string[] parts = dayAndName.Split('/');
        return Directory.WaitingDirectory.CombineDirectory(parts[0], PathOptions.None).CombineFile(parts[1], PathOptions.None);
    }

    public List<JournalLine> ReadWaiting(string dayAndName) => ReadRecord(GetWaitingFile(dayAndName));

    // The files that the waiting files list as deleted, without regard to which file lists them or how often.
    public List<Guid> WaitingDeletions()
    {
        return [.. WaitingFiles().SelectMany(ReadWaiting).Where(l => l.Kind is JournalLineKind.Delete).Select(l => l.FileGuid).Distinct()];
    }

    // A waiting file as a run filed it, or as whatever else writes one left it, with a deletion of each file.
    public string WriteWaiting(DateTime time, long number, params Guid[] files)
    {
        return WriteWaiting(JournalWaitingFileName.ForRun(time, number), RecordContent([.. files.Select(JournalLine.Delete)]));
    }

    public string WriteWaiting(JournalWaitingFileName name, byte[] content, DateTime? day = null)
    {
        var folder = Directory.GetWaitingDayFolder(day ?? name.Time);

        folder.Create();
        File.WriteAllBytes(name.GetFile(folder).PathExport, content);

        return folder.Name + "/" + name;
    }

    // Tells the owner's journal of the day folders that are on disk, as whatever writes a waiting file between two runs does.
    public void NoteWaitingDays() => Journal.SetWaitingDays(WaitingDays());

    // The dates of the day folders that the owner's journal holds in memory, which a run decides from whether a waiting file is due.
    public List<DateTime> HeldWaitingDays()
    {
        var days = new List<JournalWaitingDay>();
        Journal.GetRunWork(days);

        return [.. days.Select(d => d.Date)];
    }

    public static byte[] RecordContent(params JournalLine[] lines)
    {
        byte[] content = new byte[JournalRecordFormat.GetLength(lines, includeHeader: true)];
        JournalRecordFormat.Write(content, lines, includeHeader: true);

        return content;
    }

    // Hooks

    // Stops the run where a crash would: from the first time the step is reached, that step and every step after it throws.
    public void CrashAt(RepoHousekeepingStep where) => CrashAt((step, _) => step == where);

    public void CrashAt(Func<RepoHousekeepingStep, string?, bool> where)
    {
        bool crashed = false;

        Run.StepHook = (step, name) =>
        {
            if (crashed || where(step, name))
            {
                crashed = true;
                throw new SimulatedCrashException();
            }
        };
    }

    // Runs something once, the first time the run reaches a step.
    public void At(RepoHousekeepingStep where, Action action)
    {
        var previous = Run.StepHook;
        bool done = false;

        Run.StepHook = (step, name) =>
        {
            previous?.Invoke(step, name);

            if (step == where && !done)
            {
                done = true;
                action();
            }
        };
    }

    // Holds the run up at a step until the returned gate is opened. The run waits on the thread it runs on.
    public RepoOwnerTestHarness.Gate HoldAt(RepoHousekeepingStep where)
    {
        var gate = new RepoOwnerTestHarness.Gate();
        At(where, gate.Enter);

        return gate;
    }

    // Notes every step that the run reaches.
    public List<RepoHousekeepingStep> RecordSteps()
    {
        var steps = new List<RepoHousekeepingStep>();
        var previous = Run.StepHook;

        Run.StepHook = (step, name) =>
        {
            steps.Add(step);
            previous?.Invoke(step, name);
        };

        return steps;
    }

    private static List<JournalLine> ReadRecord(IAbsoluteFilePath file)
    {
        using var content = JournalRecordContent.Read(file);
        var lines = new List<JournalLine>();

        foreach (var line in content.CreateReader())
            lines.Add(line);

        return lines;
    }

    // A transaction that a test made, and the files that it added.
    public sealed record Tx(JournalTransaction Transaction, Guid[] Added)
    {
        public JournalTransactionId Id => Transaction.TransactionId;

        public Guid File => Added[0];
    }

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
