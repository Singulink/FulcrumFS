using System.Globalization;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// A repository that works while its backup is made: transactions in every state, variants, real housekeeping runs, some of which fail at one of their steps, and an
// application database that references its files. The test knows of every file from when to when the database referenced it, and of every run what it had read
// by when, so it can say at any moment what a restore from the chain has to give back.
//
// Everything that happens to the repository happens in one flow, one thing after another: that of the test, or that of a call to the target, which the pass waits
// for. So the order of the events is known, which is all that Clock counts. For that reason, and because the chain is compared in the end with the groups that the
// repository has of the deleted files, nothing is reclaimed: each reclaim finds the chain in use. ReviewBaseModelTests has the two together.
internal sealed class BackupBaseWorld : IAsyncDisposable
{
    private readonly RepoOwnerTestHarness _owners = new();
    private readonly TestFileResolver _resolver = new();
    private readonly Random _random;

    private readonly Dictionary<Guid, FileState> _files = [];
    private readonly List<Tx> _transactions = [];

    // The runs that have sealed, each with the moments of its note and its cut.
    private readonly Dictionary<long, (long Note, long Cut)> _runs = [];

    // The last run that reported each deleted file: a run that failed after its seal has its lines reported again.
    private readonly Dictionary<Guid, long> _deletedIn = [];

    // What each change set says of each file, by run.
    private readonly SortedDictionary<long, Dictionary<Guid, ChangeSetLineKind>> _lines = [];

    // The files of the transactions whose outcome the repository was told, and which of them that were when a base last read the journal, with the newest run then.
    private readonly HashSet<Guid> _settled = [];
    private (long Run, HashSet<Guid> Settled) _atBase = (0, []);

    private long _clock;
    private long _note;
    private long _cut;
    private long _numberInHand;
    private RepoHousekeepingStep? _failAt;
    private RepoHousekeepingTestHarness? _housekeeping;
    private RepoVariants _variants = null!;

    public BackupBaseWorld(int seed)
    {
        _random = new Random(seed);
        Target = new FakeBackupTarget(seed);
        _resolver.Answer = file => IsReferenced(file) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete;
    }

    public FakeBackupTarget Target { get; private set; }

    public int MaxBatchGroups { get; init; } = 3;

    public BackupTargetContent Content { get; init; }

    public RepoLayout Layout => _owners.Layout;

    public RepoOwner Owner => _housekeeping.ShouldNotBeNull().Owner;

    public JournalEngine Journal => Owner.Journal;

    public RepoHousekeepingTestHarness Housekeeping => _housekeeping.ShouldNotBeNull();

    public BackupTargetStatus Status => Owner.BackupTargets.GetStatuses().Single();

    // What was done, for the message of a test that fails.
    public List<string> Log { get; } = [];

    // How many times a file was looked at in a restore that a chain claims to allow.
    public long FilesChecked { get; private set; }

    public long SpansChecked { get; private set; }

    public int Operations { get; private set; }

    public int Runs { get; private set; }

    public int FailedRuns { get; private set; }

    public string Because => string.Join("; ", Log.TakeLast(60));

    public List<Guid> ReferencedFiles => [.. _files.Where(f => IsReferenced(f.Key)).Select(f => f.Key).OrderBy(BackupChainLayout.GetGroupKey, StringComparer.Ordinal)];

    public static async Task<BackupBaseWorld> CreateAsync(
        int seed, int maxBatchGroups = 3, BackupTargetContent content = BackupTargetContent.AllFiles)
    {
        var world = new BackupBaseWorld(seed) { MaxBatchGroups = maxBatchGroups, Content = content };
        await world._owners.CreateRepositoryAsync();
        world._owners.AttachPolicyOnDisk(Policy with { Targets = [new(TargetId) { Content = content }] });
        world.Layout.Backup.ChangesDirectory.Create();
        world.Layout.Backup.TargetsDirectory.Create();
        await world.OpenOwnerAsync();

        return world;
    }

    // Another process: what the one before had in memory is gone.
    public async Task OpenOwnerAsync()
    {
        if (_housekeeping is not null)
            await _housekeeping.DisposeAsync();

        // A transaction that was not staged is rolled back, and nobody can commit a lost one any more.
        _transactions.Clear();

        var work = new LateWork();
        var services = new FileRepoBackupServices(BackupTargetProvider.Create((_, _) => new(Target)), null);
        var owner = _owners.NewOwner(resolver: _resolver, backupServices: services, backupTargetWork: work, backupChainCheck: new BusyChains());
        work.Work = new BackupTargetWork(owner, _owners.Time) { MaxBatchGroups = MaxBatchGroups };
        await owner.OpenAsync(create: false);
        owner.BaseJournalReadingHook = () => _atBase = (_lines.Count is 0 ? 0 : _lines.Keys.Last(), [.. _settled]);

        _housekeeping = RepoHousekeepingTestHarness.Over(_owners, owner);
        _variants = new RepoVariants(owner);

        // No run waits for the staged transactions in real time.
        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagedNoted)
            {
                _note = ++_clock;
                _owners.Time.Advance(TimeSpan.FromSeconds(6));
            }
        };

        _housekeeping.Run.StepHook = (step, name) =>
        {
            if (step is RepoHousekeepingStep.Cut)
                _cut = ++_clock;
            else if (step is RepoHousekeepingStep.ChangeSetWriting)
                _numberInHand = long.Parse(name!.Split('.')[0], CultureInfo.InvariantCulture);
            else if (step is RepoHousekeepingStep.ChangeSetMoved)
                NoteSealed();

            if (step == _failAt)
            {
                _failAt = null;
                throw new IOException($"The run fails at {step}.");
            }
        };
    }

    private void NoteSealed()
    {
        _runs[_numberInHand] = (_note, _cut);
        var lines = _lines[_numberInHand] = [];

        foreach (var line in BackupChangedFile.ReadAll(Layout.Backup.GetChangeSetFile(_numberInHand)))
        {
            if (line.Kind is { } kind)
                lines.Add(line.FileGuid, kind);

            if (line.Kind is ChangeSetLineKind.Deleted)
                _deletedIn[line.FileGuid] = _numberInHand;
        }
    }

    // Takes the chain of the target away, as if the target had just been added, in another process.
    public async Task ReplaceTargetAsync(int seed)
    {
        await _housekeeping!.DisposeAsync();
        Layout.Backup.GetCursorFile(TargetId).TryDelete();
        Layout.Backup.GetBaseFile(TargetId).TryDelete();
        Target = new FakeBackupTarget(seed);
        await OpenOwnerAsync();
    }

    // --- What happens to the repository ---

    public async Task<Guid> AddCommittedFileAsync(bool withVariants = true)
    {
        var tx = await BeginAsync(1, [], withVariants);
        await StageAsync(tx);
        LandInDatabase(tx);
        await EndAsync(tx, "commit");

        return tx.Adds[0];
    }

    public async Task DeleteFileAsync(Guid file)
    {
        var tx = await BeginAsync(0, [file]);
        await StageAsync(tx);
        LandInDatabase(tx);
        await EndAsync(tx, "commit");
    }

    // The database has carried the deletion out, and the repository does not get to know.
    public async Task LoseDeletionAsync(Guid file)
    {
        var tx = await BeginAsync(0, [file]);
        await StageAsync(tx);
        LandInDatabase(tx);
        await EndAsync(tx, "lose");
    }

    // The outcome of every database commit that is in flight is final from then on, and what is lost can be resolved.
    public void PassTime()
    {
        foreach (var tx in _transactions)
            tx.CanLand = false;

        _owners.Time.Advance(TimeSpan.FromMinutes(31));
        Log.Add("31 minutes pass");
    }

    public async Task<FileRepoRunResult> RunAsync(RepoHousekeepingStep? failAt = null)
    {
        _failAt = failAt;
        Runs++;
        var result = await _housekeeping!.Run.RunAsync().WaitAsync(RepoOwnerTestHarness.LongTimeout);

        if (failAt is not null && _failAt is null)
            FailedRuns++;

        _failAt = null;
        Log.Add($"run {result.Outcome} {result.SealedRun}{(failAt is null ? string.Empty : $" to fail at {failAt}")}");

        return result;
    }

    // One thing at random. A run that fails has done a part of its work.
    public async Task DoSomethingAsync()
    {
        Operations++;

        switch (_random.Next(17))
        {
            case 0 or 1:
                await BeginAsync(_random.Next(1, 3), PickFilesToDelete(_random.Next(2)));
                break;
            case 2:
                await AddCommittedFileAsync();
                break;
            case 3 or 4 when PickFilesToDelete(1) is [var file]:
                await DeleteFileAsync(file);
                break;
            case 5 or 6 when Pick(t => t.Phase is Phase.Open) is { } open:
                if (_random.Next(4) is 0)
                    await EndAsync(open, "roll back");
                else
                    await StageAsync(open);

                break;
            case 7 or 8 or 9 when Pick(t => t.Phase is not Phase.Open) is { } staged:
                if (staged is { IsInDatabase: false, CanLand: true } && _random.Next(2) is 0)
                    LandInDatabase(staged);
                else if (staged.IsInDatabase)
                    await EndAsync(staged, _random.Next(3) is 0 && staged.Phase is Phase.Staged ? "lose" : "commit");
                else if (staged.Phase is Phase.Staged)
                    await EndAsync(staged, _random.Next(2) is 0 ? "lose" : "roll back");

                break;
            case 10 or 11:
                await ChangeVariantAsync();
                break;
            case 12 when _random.Next(3) is 0:
                PassTime();
                break;
            case 13:
                RepoHousekeepingStep[] steps =
                [
                    RepoHousekeepingStep.Cut, RepoHousekeepingStep.InputRead, RepoHousekeepingStep.DeletionsCarriedOut, RepoHousekeepingStep.DeletionsCarriedOut,
                    RepoHousekeepingStep.ReportCompleted, RepoHousekeepingStep.ChangeSetMoved, RepoHousekeepingStep.SequenceFileReady, RepoHousekeepingStep.CarryWritten,
                    RepoHousekeepingStep.CarryMoved, RepoHousekeepingStep.InputDeleted,
                ];

                await RunAsync(steps[_random.Next(steps.Length)]);
                break;
            case 14:
                // Something holds a file of each second group open, so the run cannot move it.
                Owner.Groups.MovingHook = _ =>
                {
                    if (_random.Next(2) is 0)
                        throw new IOException("A reader holds a file of the group open.");
                };

                await RunAsync();
                Owner.Groups.MovingHook = null;
                break;
            default:
                await RunAsync();
                break;
        }
    }

    // Ends every transaction, and makes runs until the target has everything and nothing of the repository is open.
    public async Task SettleAsync()
    {
        foreach (var tx in _transactions.ToList())
            await EndAsync(tx, tx.IsInDatabase ? "commit" : tx.Phase is Phase.Open ? "roll back" : "lose");

        _owners.Time.Advance(TimeSpan.FromMinutes(31));

        // The first finds what is lost, the next ones resolve it and report the answers.
        for (int i = 0; i < 4; i++)
        {
            (await RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed, Because);
            await WaitForThePassAsync();
        }

        Status.State.ShouldBe(BackupTargetState.UpToDate, $"{Status.Failure} {Because}");
    }

    public Task WaitForThePassAsync()
    {
        return RepoOwnerTestHarness.WaitUntilAsync(
            () => Status.State is not (BackupTargetState.BaseRunning or BackupTargetState.ApplyRunning), RepoOwnerTestHarness.LongTimeout);
    }

    // Without another run. A pass that failed is not made again, and says why.
    public async Task WaitUntilUpToDateAsync()
    {
        try
        {
            await RepoOwnerTestHarness.WaitUntilAsync(
                () => Status.State is BackupTargetState.UpToDate or BackupTargetState.Failed or BackupTargetState.Stopped, RepoOwnerTestHarness.LongTimeout);
        }
        catch (ShouldAssertException ex)
        {
            throw new ShouldAssertException($"The target is {Status.State}, through the run {Status.AppliedThroughRun}: {Status.Failure} {Because}", ex);
        }

        Status.State.ShouldBe(BackupTargetState.UpToDate, $"{Status.Failure} {Because}");
    }

    private async Task<Tx> BeginAsync(int adds, Guid[] deletes, bool withVariants = true)
    {
        var tx = new Tx(Journal.Begin(), deletes);

        for (int i = 0; i < adds; i++)
        {
            var file = await RepoOwnerTestHarness.AddAsync(Owner, tx.Journal);
            tx.Adds.Add(file);
            _files.Add(file, new FileState());

            if (withVariants && _random.Next(2) is 0)
            {
                string group = Layout.GetGroupDirectory(file).PathExport;
                File.WriteAllText(Path.Combine(group, "thumb.png"), "0");
                File.WriteAllText(Path.Combine(group, RepoGroupEntryName.Alias("same", 0, "thumb", 0, ".png")), string.Empty);
            }
        }

        foreach (var file in deletes)
        {
            Journal.Delete(tx.Journal, file).ShouldBe(JournalDeleteResult.Recorded);
            _files[file].IsBeingDeleted = true;
        }

        _transactions.Add(tx);
        Log.Add($"begin {tx}");

        return tx;
    }

    private async Task StageAsync(Tx tx)
    {
        (await Journal.StageAndBeginAttemptAsync(tx.Journal)).Outcome.ShouldBe(JournalStageOutcome.Staged);
        tx.Phase = Phase.Staged;
        Log.Add($"stage {tx}");
    }

    private void LandInDatabase(Tx tx)
    {
        long now = ++_clock;
        tx.IsInDatabase = true;

        foreach (var file in tx.Adds)
            _files[file].ReferencedFrom = now;

        foreach (var file in tx.Deletes)
            _files[file].ReferencedUntil = now;

        Log.Add($"land {tx}");
    }

    private async Task EndAsync(Tx tx, string how)
    {
        Log.Add($"{how} {tx}");

        switch (how)
        {
            case "commit":
                (await Journal.CommitAsync(tx.Journal)).Outcome.ShouldBeOneOf(JournalCommitOutcome.Committed, JournalCommitOutcome.CommittedLate);
                _transactions.Remove(tx);
                _settled.UnionWith([.. tx.Adds, .. tx.Deletes]);
                break;
            case "roll back":
                await Journal.RollbackAsync(tx.Journal, callerKnowsNotCommitted: true);
                _transactions.Remove(tx);
                _settled.UnionWith([.. tx.Adds, .. tx.Deletes]);
                Forget(tx);
                break;
            default:
                // A database commit that was in flight can land later, and is then a late commit.
                await Journal.RollbackAsync(tx.Journal);
                tx.Phase = Phase.Lost;

                if (!tx.CanLand && !tx.IsInDatabase)
                    _transactions.Remove(tx);

                break;
        }
    }

    // A file that it was to delete can be deleted by another.
    private void Forget(Tx tx)
    {
        foreach (var file in tx.Deletes)
            _files[file].IsBeingDeleted = false;
    }

    private async Task ChangeVariantAsync()
    {
        if (PickFilesToDelete(1) is not [var file])
            return;

        var fileId = new FileId(file);
        string content = _random.Next(10).ToString(CultureInfo.InvariantCulture);

        switch (_random.Next(4))
        {
            case 0:
                await _variants.RetireAsync(fileId, ["thumb"]);
                break;
            case 1:
                try
                {
                    await _variants.ReplaceAsync(fileId, "same", "thumb", RepoVariantsTestHarness.Alias());
                }
                catch (RepoFileNotFoundException)
                {
                    // The source is retired.
                }

                break;
            default:
                await _variants.ReplaceAsync(fileId, "thumb", null, RepoVariantsTestHarness.Data(content));
                break;
        }

        Log.Add($"variant of {file:N}");
    }

    private Guid[] PickFilesToDelete(int count)
    {
        var files = _files.Where(f => IsReferenced(f.Key) && !f.Value.IsBeingDeleted && _transactions.TrueForAll(t => !t.Adds.Contains(f.Key)))
            .Select(f => f.Key).Order().ToArray();

        if (files.Length < 3)
            return [];

        _random.Shuffle(files);
        return files[..count];
    }

    private Tx? Pick(Func<Tx, bool> filter)
    {
        var some = _transactions.Where(filter).ToList();
        return some.Count is 0 ? null : some[_random.Next(some.Count)];
    }

    private bool IsReferenced(Guid file) => _files.TryGetValue(file, out var state) && state is { ReferencedFrom: not null, ReferencedUntil: null };

    // --- What has to be true of the chain ---

    public bool HasCursor => Layout.Backup.GetCursorFile(TargetId).Exists;

    public BackupChainAddress? Address
    {
        get {
            var position = BackupTargetPosition.Read(Layout.Backup, Policy.Targets[0] with { Content = Content });
            return (position.Cursor?.ChainId ?? position.Base?.ChainId) is { } chain ? new(Owner.RepositoryId, chain) : null;
        }
    }

    // THE PROPERTY: whenever the chain says that it can be restored from, by whatever span of runs it accepts, every file that the database can reference at a
    // point which that span is for is restored, and the chain has it.
    //
    // A point P is one for a span if every run before it had made its cut by P. What the database referenced only after the last run of the span had noted the
    // staged transactions is not the chain's to have: that run did not know of it. The restore is worked out here by the table of the plan's section 11,
    // independently of the evaluator.
    public void CheckEveryRestoreThatTheChainAllows()
    {
        if (Address is not { } address)
            return;

        var objects = Target.GetObjects(address);

        if (!objects.TryGetValue(BackupChainLayout.ChainInfoFileKey, out byte[]? content))
            return;

        var info = BackupChainInfoFile.Parse(content).File.ShouldNotBeNull();

        if (Content is BackupTargetContent.DeletedFilesOnly)
        {
            CheckDeletedFilesOnly(info, objects);
            return;
        }

        if (info.AsOf is null)
            return;

        var manifests = objects.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)).Select(o => ParseManifest(Encoding.UTF8.GetString(o.Value))).ToList();
        var headers = manifests.ConvertAll(m => m.Header);
        long newest = Math.Max(info.AsOf.Value.Run, headers.Max(h => h.LastRun));

        // The groups that a pending plan adds count as added after every span.
        var pending = objects.Where(o => o.Key.EndsWith(".plan", StringComparison.Ordinal)).Select(o => ParseManifest(Encoding.UTF8.GetString(o.Value)))
            .Where(p => p.Header.LastRun > newest);

        var records = manifests.Concat(pending).SelectMany(m => m.Lines).ToLookup(l => l.FileGuid);
        var held = objects.Keys.Where(k => k.Contains("/$main", StringComparison.Ordinal)).Select(k => Guid.Parse(k.Split('/')[3])).ToHashSet();

        for (long last = info.AsOf.Value.Run; last <= newest; last++)
            CheckSpans(last);

        for (long last = info.FirstRestorableRun!.Value; last < info.AsOf.Value.Run; last++)
            CheckSpans(last);

        void CheckSpans(long last)
        {
            for (long first = 1; first <= last + 1; first++)
            {
                if (RestoreSpanCheck.Check(info, headers, first, last) is not RestoreSpanProblem.None)
                    continue;

                SpansChecked++;
                var span = new RestoreSpan(first, last);
                long from = _runs.Where(r => r.Key < first).Max(r => r.Value.Cut);
                long knownUntil = _runs[last].Note;

                foreach (var (file, state) in _files)
                {
                    if (!(state.ReferencedFrom <= knownUntil) || state.ReferencedUntil <= from)
                        continue;

                    FilesChecked++;
                    string at = $"{file} in the span {first} to {last} of a chain as of {info.AsOf}: {Because}";
                    IsLeftOut(records[file], span).ShouldBeFalse(at);
                    held.ShouldContain(file, at);
                }
            }
        }

        static bool IsLeftOut(IEnumerable<ManifestLine> lines, RestoreSpan span)
        {
            return lines.Any(l => l.Kind is ManifestLineKind.Deleted && l.Run < span.FirstRun) ||
                lines.Where(l => l.Kind is ManifestLineKind.Added).Select(l => (long?)l.Run).Min() > span.LastRun;
        }
    }

    // THE PROPERTY of a chain of deleted files only (the plan's 10.12). It has no group but those of files that a run after its base has reported as deleted, and
    // each of these from the manifest of that run on. An A stands for a T of a file that nothing has said to be there before. And over every span that the chain
    // allows, by the table of section 11 with the rule that an A after the span makes a file indeterminate: no file is left out that the database can reference, and
    // none is taken for settled that was unresolved at the end of the span. The files that are not in the chain are in the repository.
    private void CheckDeletedFilesOnly(BackupChainInfoFile info, IReadOnlyDictionary<string, byte[]> objects)
    {
        var held = objects.Keys.Where(k => k.StartsWith("files/", StringComparison.Ordinal)).Select(k => Guid.Parse(k.Split('/')[3])).ToHashSet();
        var manifests = objects.Where(o => o.Key.EndsWith(".manifest", StringComparison.Ordinal)).Select(o => ParseManifest(Encoding.UTF8.GetString(o.Value))).ToList();
        var plans = objects.Where(o => o.Key.EndsWith(".plan", StringComparison.Ordinal)).Select(o => ParseManifest(Encoding.UTF8.GetString(o.Value))).ToList();
        var deletions = manifests.Concat(plans).SelectMany(m => m.Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();
        held.ShouldBeSubsetOf(deletions, Because);

        if (info.AsOf is null)
        {
            held.ShouldBeEmpty(Because);
            return;
        }

        long baseRun = manifests.Min(m => m.Header.LastRun);
        manifests.Single(m => m.Header.LastRun == baseRun).Lines.ShouldBeEmpty(Because);

        foreach (var (header, lines, _) in manifests.Where(m => m.Header.LastRun > baseRun))
        {
            long run = header.LastRun;

            foreach (var (file, kind) in _lines[run])
            {
                string at = $"{kind} of {file} in the run {run} after the base {baseRun}: {Because}";
                var records = lines.Where(l => l.FileGuid == file).ToList();
                records.Exists(l => l.Kind is ManifestLineKind.Deleted).ShouldBe(kind is ChangeSetLineKind.Deleted, at);

                if (kind is ChangeSetLineKind.Deleted)
                    objects.Keys.ShouldContain(k => k.StartsWith($"{BackupChainLayout.GetGroupKey(file)}/$main", StringComparison.Ordinal), at);

                bool isAdded = records.Exists(l => l.Kind is ManifestLineKind.Added);
                records.Where(l => l.Kind is ManifestLineKind.Added).ShouldAllBe(l => l.Bytes == 0, at);
                isAdded.ShouldBe(
                    kind is ChangeSetLineKind.Added && !records.Exists(l => l.Kind is ManifestLineKind.Resolved) &&
                        !_lines.Any(l => l.Key > baseRun && l.Key < run && l.Value.GetValueOrDefault(file) is ChangeSetLineKind.Deleted),
                    at);
            }
        }

        var allRecords = manifests.SelectMany(m => m.Lines).ToLookup(l => l.FileGuid);
        var markers = objects.Keys.Where(k => k.StartsWith("indeterminate/", StringComparison.Ordinal)).Select(k => Guid.Parse(k.Split('/')[1])).ToHashSet();
        var headers = manifests.ConvertAll(m => m.Header);
        long newest = Math.Max(info.AsOf.Value.Run, headers.Max(h => h.LastRun));

        for (long last = info.FirstRestorableRun!.Value - 1; last <= newest; last++)
        {
            for (long first = 1; first <= last + 1; first++)
            {
                if (RestoreSpanCheck.Check(info, headers, first, last) is not RestoreSpanProblem.None)
                    continue;

                SpansChecked++;
                long from = _runs.Where(r => r.Key < first).Max(r => r.Value.Cut);

                foreach (var (file, state) in _files)
                {
                    string at = $"{file} in the span {first} to {last} of a chain as of {info.AsOf}: {Because}";
                    var records = allRecords[file].ToList();
                    bool isLeftOut = records.Exists(l => l.Kind is ManifestLineKind.Deleted && l.Run < first);

                    if (state.ReferencedFrom <= _runs[last].Note && !(state.ReferencedUntil <= from))
                    {
                        FilesChecked++;
                        isLeftOut.ShouldBeFalse(at);
                        (deletions.Contains(file) || Layout.GetGroupDirectory(file).Exists || Layout.GetRetainedGroupDirectory(file).Exists).ShouldBeTrue(at);
                    }

                    var (lastRun, lastLine) = _lines.Where(l => l.Key <= last && l.Value.ContainsKey(file)).Select(l => (l.Key, l.Value[file])).LastOrDefault();

                    // A base puts no marker for one whose outcome the repository knows when it begins. The next run reports it.
                    bool wasSettled = lastRun <= _atBase.Run && _atBase.Settled.Contains(file);

                    if (lastLine is ChangeSetLineKind.Indeterminate && !wasSettled && !isLeftOut)
                    {
                        bool isAsked = markers.Contains(file) ||
                            records.Exists(l => (l.Run >= first && l.Run <= last) || (l.Run > last && l.Kind is not ManifestLineKind.Deleted));

                        isAsked.ShouldBeTrue($"unresolved since the run {lastRun}: {at}");
                    }
                }
            }
        }
    }

    // Once the target has everything and nothing is open: each group of the repository is in the chain as it is, whether it was deleted since or not; what was
    // deleted before the base is not; no marker is left; and the evaluator says of a file that nothing references that it is not live.
    public async Task CheckTheEndAsync()
    {
        var address = Address.ShouldNotBeNull();
        var objects = Target.GetObjects(address);
        var info = BackupChainInfoFile.Parse(objects[BackupChainLayout.ChainInfoFileKey]).File.ShouldNotBeNull();
        long baseRun = objects.Keys.Where(k => k.EndsWith(".manifest", StringComparison.Ordinal))
            .Min(k => long.Parse(k.Split('/')[1].Split('.')[0], CultureInfo.InvariantCulture));

        objects.Keys.ShouldNotContain(k => k.StartsWith("indeterminate/", StringComparison.Ordinal), Because);

        foreach (var file in _files.Keys)
        {
            string key = BackupChainLayout.GetGroupKey(file) + "/";
            var held = objects.Where(o => o.Key.StartsWith(key, StringComparison.Ordinal))
                .ToDictionary(o => o.Key[key.Length..], o => Encoding.UTF8.GetString(o.Value));

            bool isDeleted = _deletedIn.TryGetValue(file, out long run);

            if ((isDeleted && run <= baseRun) || (!isDeleted && Content is BackupTargetContent.DeletedFilesOnly))
            {
                held.ShouldBeEmpty($"{file} was deleted in the run {run}, and the base is at {baseRun}: {Because}");
                continue;
            }

            var source = new BackupGroupListing();
            source.ReadSourceLocked(Layout, file);
            var there = new BackupGroupListing();
            there.Load(file, held.Select(h => new RepoGroupFile(h.Key, h.Value.Length)));

            if (source.Place is RepoGroupPlace.None)
            {
                if (!isDeleted)
                    held.ShouldBeEmpty($"{file} was rolled back: {Because}");

                continue;
            }

            string because = $"{file} in {source.Place}: {Because}";
            BackupGroupCopyPlan.Create(source, there).Outcome.ShouldBe(BackupGroupCopyOutcome.UpToDate, because);
            var directory = source.Place is RepoGroupPlace.Retained ? Layout.GetRetainedGroupDirectory(file) : Layout.GetGroupDirectory(file);

            foreach (var (name, content) in held)
                content.ShouldBe(File.ReadAllText(directory.CombineFile(name, PathOptions.None).PathExport), $"{name} of {because}");
        }

        if (Content is BackupTargetContent.DeletedFilesOnly)
            return;

        // Every deletion that a run before the span has reported leaves the file out, and what is not referenced is never live.
        var span = new RestoreSpan(info.AsOf!.Value.Run + 1, info.AsOf.Value.Run);
        var text = new SortedDictionary<string, string>(objects.ToDictionary(o => o.Key, o => Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);
        var results = await BackupChainRestoreTests.EvaluateAsync(address.ChainId, _owners.Root.CombineDirectory("restore", PathOptions.None), text, span);

        results.Where(r => r.Outcome is not RestoreOutcome.LeftOut).Select(r => r.FileGuid).Order().ShouldBe(ReferencedFiles.Order(), Because);
        results.ShouldAllBe(r => r.IsInChain && r.Outcome != RestoreOutcome.Indeterminate, Because);
    }

    public async ValueTask DisposeAsync()
    {
        Target.Calling = null;

        if (_housekeeping is not null)
            await _housekeeping.DisposeAsync();
    }

    private enum Phase
    {
        Open,
        Staged,
        Lost,
    }

    private sealed class Tx(JournalTransaction journal, Guid[] deletes)
    {
        public JournalTransaction Journal => journal;

        public List<Guid> Adds { get; } = [];

        public Guid[] Deletes => deletes;

        public Phase Phase { get; set; }

        public bool IsInDatabase { get; set; }

        // Whether its database commit can still land.
        public bool CanLand { get; set; } = true;

        public override string ToString() => $"[+{string.Join('+', Adds.Select(f => f.ToString("N")))} -{string.Join('-', Deletes.Select(f => f.ToString("N")))}]";
    }

    private sealed class FileState
    {
        public long? ReferencedFrom { get; set; }

        public long? ReferencedUntil { get; set; }

        public bool IsBeingDeleted { get; set; }
    }
}
