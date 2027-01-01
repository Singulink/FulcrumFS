using FulcrumFS.Backup;
using FulcrumFS.Journal;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// An application with a database and a repository that is backed up by its housekeeping runs, and an operator who restores the two to an earlier point by the steps
// of the plan's 11.1. Everything is done through the public classes, on a target that is a real one or the fake one. The database is a list of changes with the
// times of their commits, so what it references at any moment is known.
//
// One thing happens after another, each in a second of its own. A target gets what a run reports before anything else happens.
internal sealed partial class RestoreProcedureWorld : IAsyncDisposable
{
    private const string TargetId = "local";

    private readonly RepoOwnerTestHarness _owners = new();
    private readonly FileSystemBackupTargetTestHost? _host;
    private readonly BackupTarget _target;
    private readonly Random _random;
    private readonly CancellationToken _token;

    // By the order in which they were added, which a list of files goes by, so that a seed gives the same history each time.
    private readonly Dictionary<FileId, int> _numbers = [];

    // What each file has last had, whether or not it was deleted since.
    private readonly Dictionary<FileId, Dictionary<string, string>> _variants = [];

    private readonly List<PendingTransaction> _pending = [];

    // The transactions whose outcome the repository never got to know, or will get to know late.
    private readonly List<PendingTransaction> _lost = [];

    private List<DatabaseChange> _database = [];
    private int _directories;

    public RestoreProcedureWorld(int seed, bool isFileSystem, CancellationToken token)
    {
        _random = new Random(seed);
        _token = token;
        _host = isFileSystem ? new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null;
        _target = _host?.GetTarget() ?? new FakeBackupTarget(seed);
        Repo = NewRepo();
    }

    public FileRepo Repo { get; private set; }

    public BackupTarget Target => _target;

    public FileSystemBackupTarget? FileSystemTarget => (FileSystemBackupTarget?)_host?.GetTarget();

    public RepoOwnerTestHarness Owners => _owners;

    public DateTime Now => _owners.Time.UtcNow.UtcDateTime;

    // What happened, for the message of a test that fails and for the counts of one that does not.
    public List<string> Log { get; } = [];

    // The moments right after the base of the chain in use and right after each run since, once the target had it.
    public List<(long Run, DateTime Time)> Runs { get; } = [];

    // The files that a restored copy had and its database did not reference, for the loss of a record.
    public int Orphans { get; private set; }

    private List<FileId> Referenced => ReferencedAt(DateTime.MaxValue);

    public async Task StartAsync()
    {
        await Repo.EnsureCreatedAsync(_token);

        // What is there before there is a backup: files, a deletion, and a transaction that nobody knows the outcome of.
        for (int i = 0; i < 4; i++)
            await CommitAsync();

        await StageAsync();
        await EndSessionAsync();
        await AttachAsync();
    }

    public async Task AttachAsync()
    {
        (await Repo.SetBackupPolicyAsync(NewPolicy(TargetId), cancellationToken: _token)).Attached.ShouldBeTrue();
        Runs.Clear();
        await RunAsync();
    }

    public async Task WorkAsync(int steps)
    {
        for (int i = 0; i < steps; i++)
        {
            Advance(TimeSpan.FromMinutes(_random.Next(1, 15)));

            await (_random.Next(16) switch
            {
                < 5 => CommitAsync(),
                < 8 => ChangeVariantAsync(),
                < 10 => StageAsync(),
                < 12 => FinishAsync(),
                12 when _random.Next(3) is 0 => EndSessionAsync(),
                _ => RunAsync(),
            });
        }
    }

    public List<FileId> ReferencedAt(DateTime time)
    {
        var files = new HashSet<FileId>();

        foreach (var change in _database.Where(c => c.Time <= time))
        {
            files.ExceptWith(change.Deleted);
            files.UnionWith(change.Added);
        }

        return [.. files.OrderBy(f => _numbers[f])];
    }

    // A time at which the history had got a part of the way from the first moment that the chain in use can serve.
    public DateTime PointAfterBase(double part)
    {
        var start = Runs[0].Time;
        return start + ((Now - start) * part);
    }

    // The files of the transactions whose commits the run can have reported: those of the run before it on, since a transaction can be reported late.
    private HashSet<FileId> FilesChangedIn(long run)
    {
        var until = Runs.Find(r => r.Run == run).Time;
        return [.. _database.Where(c => c.Time <= until).SelectMany(c => c.Added.Concat(c.Deleted))];
    }

    // Takes the record of a run from the chain in use, or damages it.
    public async Task LoseRecordAsync(long run, bool isDamaged)
    {
        var chain = (await ChainsAsync()).Single(c => !c.IsClosed);
        string file = FileSystemTarget!.GetChain(chain.Address).Directory.CombineFile(BackupChainLayout.GetManifestKey(run), PathFormat.Universal).PathExport;

        if (isDamaged)
            await File.WriteAllBytesAsync(file, (await File.ReadAllBytesAsync(file, _token))[..^5], _token);
        else
            File.Delete(file);
    }

    // The operator restores right after the run and the wait, and a real target has to cope with that. Everywhere else the repository gets to the end of what it
    // does on the target: the clock of the test moves on by minutes, and a call that is under way meanwhile looks like one that does not return.
    public async Task RunAsync(bool isRestoreNext = false)
    {
        Log.Add("run");
        var result = await Repo.RunHousekeepingAsync(_token);
        result.Outcome.ShouldBe(FileRepoRunOutcome.Completed, $"{result.Failure}");
        result.ResolverFailure.ShouldBeNull();

        var status = (await Repo.WaitForTargetsAsync(targetId: TargetId, cancellationToken: _token)).ShouldHaveSingleItem();
        status.Failure.ShouldBeNull();

        if (result.SealedRun is { } run)
        {
            status.AppliedThroughRun.ShouldBe(run);
            Tick();
            Runs.Add((run, Now));
        }

        if (!isRestoreNext || _target is FakeBackupTarget)
            await WaitForTheReclaimAsync(Repo);

        Tick();
    }

    // The work on a target holds its chain for a moment after the target has the run, and then the repository looks at the chain before it destroys what was deleted.
    // A restore waits for that on a real target. The fake one gives no time to wait for and refuses at once.
    public static async Task WaitForTheReclaimAsync(FileRepo repo)
    {
        var targets = repo.Owner.BackupTargets;

        await RepoOwnerTestHarness.WaitUntilAsync(
            () => targets.GetStatuses().All(s => s.State is not BackupTargetState.ApplyRunning and not BackupTargetState.BaseRunning) &&
                !targets.IsReclaiming && !targets.IsCheckingChain);
    }

    // The place among the runs of one that has others on both sides, and before which a file was deleted in the database that the run before it still had.
    public int FindRunWithDeletion()
    {
        for (int i = 1; i < Runs.Count - 1; i++)
        {
            var (before, after) = (ReferencedAt(Runs[i - 1].Time), ReferencedAt(Runs[i].Time));

            if (before.Except(after).Any())
                return i;
        }

        throw new InvalidOperationException("No run reported a deletion.");
    }

    // Asks for the span of the chain in use, as the operator does.
    public async Task<(BackupChainInfo Chain, SuggestedRestoreSpan Span)> SuggestAsync(DateTime point)
    {
        var chain = (await ChainsAsync()).Where(c => !c.IsClosed && c.RepositoryId == Repo.Owner.RepositoryId).ShouldHaveSingleItem();
        return (chain, await FileRepoBackup.SuggestSpanAsync(_target, chain, point, TimeSpan.Zero, _token));
    }

    // A restore to look at, beside the repository that goes on: a copy of the database at the point, and a copy of the repository through the newest run. The copy
    // has a policy with the same target, and the chain of the repository is left as it is.
    //
    // If the chain lacks the record of a run, what the run deleted or added can be there although the database does not reference it, and nothing else is different.
    public async Task<RestoreResult> RestoreCopyAsync(DateTime point, long? runInGap = null)
    {
        string because = $"copy, {point:O}, gap {runInGap}: {string.Join(" ", Log)}";
        var referenced = ReferencedAt(point);
        var (chain, span) = await SuggestAsync(point);
        span.Refusal.ShouldBeNull(because);

        var copy = new RepoOwnerTestHarness(createDirectory: false) { Time = _owners.Time };

        try
        {
            var result = await FileRepoBackup.RestoreAsync(
                _target, chain, span.FirstRun, RestoreEnd.AtRun(span.LastRun), RestoreIdentity.Copy, copy.BaseDirectory, _token);

            if (runInGap is null)
            {
                ShouldBeClean(result, because);
            }
            else
            {
                result.MissingFiles.ShouldBeEmpty(because);
                result.FileProblems.ShouldBeEmpty(because);
                result.Gaps.ShouldHaveSingleItem().ThroughRun.ShouldBe(runInGap.Value, because);
                span.Gaps.ShouldHaveSingleItem().ThroughRun.ShouldBe(runInGap.Value, because);
            }

            result.RepositoryId.ShouldNotBe(chain.RepositoryId, because);

            await using (var repo = NewRepo(copy, referenced))
            {
                await repo.EnsureInitializedAsync(_token);
                (await repo.SetBackupPolicyAsync(NewPolicy(TargetId), cancellationToken: _token)).Attached.ShouldBeTrue();
                (await repo.RunHousekeepingAsync(_token)).Outcome.ShouldBe(FileRepoRunOutcome.Completed, because);
                var changedInGap = runInGap is { } gap ? FilesChangedIn(gap) : [];
                Orphans += await ShouldBeAsync(repo, referenced, hasNewestVariants: true, because, changedInGap);

                // Its own chain, and no other that it would have to do with.
                var status = (await repo.WaitForTargetsAsync(cancellationToken: _token)).ShouldHaveSingleItem();
                (status.AppliedThroughRun, status.OtherOpenChains.Count).ShouldBe((1, 0), because);
            }

            var chains = await ChainsAsync();
            var same = chains.Single(c => c.ChainId == chain.ChainId);
            (same.AsOfRun, same.Bytes, same.IsClosed).ShouldBe((chain.AsOfRun, chain.Bytes, false), because);
            chains.Count(c => c.RepositoryId == result.RepositoryId).ShouldBe(1, because);

            return result;
        }
        finally
        {
            copy.Root.Delete(recursive: true);
        }
    }

    // The steps of 11.1. Returns what the restore said, after the restored repository was found to hold what the database references at the point and nothing else.
    public async Task<RestoreResult> RestoreAsync(DateTime point, bool isLost)
    {
        string because = $"{point:O}, {(isLost ? "lost" : "live")}: {string.Join(" ", Log)}";

        // 1. The application is stopped. What it had staged is left as it is. 2. The database is restored, and is what every question is put to from here on.
        await Repo.DisposeAsync();
        _pending.Clear();
        _lost.Clear();
        _database = [.. _database.Where(c => c.Time <= point)];
        var referenced = Referenced;
        Tick();

        if (isLost)
        {
            _owners.BaseDirectory.Delete(recursive: true);
        }
        else
        {
            // 3. One run in a new instance, and a wait for the target.
            Repo = NewRepo();
            await RunAsync(isRestoreNext: true);
        }

        // 4. The runs.
        var (chain, span) = await SuggestAsync(point);
        span.Refusal.ShouldBeNull(because);
        span.RunsSteppedOver.ShouldBeEmpty(because);
        span.LastRun.ShouldBe(chain.AsOfRun!.Value, because);

        // 5. The restore to a new directory, and a look at the result.
        var restored = _owners.Root.CombineDirectory($"restored-{++_directories}", PathOptions.None);
        var end = isLost ? RestoreEnd.LiveRepositoryIsLost : RestoreEnd.Newest(Repo);
        var result = await FileRepoBackup.RestoreAsync(_target, chain, span.FirstRun, end, RestoreIdentity.Replace, restored, _token);

        (result.FirstRun, result.LastRun).ShouldBe((span.FirstRun, span.LastRun), because);
        result.RepositoryId.ShouldBe(chain.RepositoryId, because);
        ShouldBeClean(result, because);

        // 6. The directories are swapped, the restored repository is opened, and its first run asks the database and starts the new chain.
        if (!isLost)
        {
            await Repo.DisposeAsync();
            _owners.BaseDirectory.Delete(recursive: true);
        }

        Directory.Move(restored.PathExport, _owners.BaseDirectory.PathExport);
        Repo = NewRepo();
        await Repo.EnsureInitializedAsync(_token);
        Repo.RepositoryId.ShouldBe(chain.RepositoryId, because);
        Repo.BackupPolicy.ShouldBeNull(because);

        // Every file that the database references is there before anything was resolved, and whatever it does not reference is to be asked about.
        var entries = await Repo.EnumerateFilesAsync(_token).ToListAsync(_token);
        referenced.Except(entries.Select(e => e.FileId)).ShouldBeEmpty(because);
        entries.Where(e => !e.IsIndeterminate).Select(e => e.FileId).Except(referenced).ShouldBeEmpty(because);
        entries.Count(e => e.IsIndeterminate).ShouldBe((int)result.IndeterminateFiles, because);

        await AttachAsync();
        await ShouldBeAsync(Repo, referenced, hasNewestVariants: !isLost, because);

        // The old chain is still open, and the repository says so. Closing it is the last step.
        var old = (await ChainsAsync()).Single(c => c.ChainId == chain.ChainId);
        old.IsClosed.ShouldBeFalse(because);
        Repo.LastRun.ShouldNotBeNull().Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        (await Repo.WaitForTargetsAsync(cancellationToken: _token)).Single().OtherOpenChains.Select(c => c.ChainId).ShouldBe([chain.ChainId], because);
        await FileRepoBackup.CloseChainAsync(_target, old, _token);

        var current = (await ChainsAsync()).Single(c => !c.IsClosed && c.RepositoryId == chain.RepositoryId);
        current.AsOfRun.ShouldNotBeNull().ShouldBeGreaterThan(result.LastRun, because);
        current.FirstRestorableRun.ShouldNotBeNull(because);

        if (isLost)
            await ForgetVariantsAsync(referenced);

        return result;
    }

    public Task<List<BackupChainInfo>> ChainsAsync()
    {
        return FileRepoBackup.ListChainsAsync(_target, cancellationToken: _token).ToListAsync(_token).AsTask();
    }

    private static void ShouldBeClean(RestoreResult result, string because)
    {
        result.MissingFiles.ShouldBeEmpty(because);
        result.PossiblyMissingFiles.ShouldBeEmpty(because);
        result.FileProblems.ShouldBeEmpty(because);
        result.Gaps.ShouldBeEmpty(because);
        result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed, because);
    }

    public async ValueTask DisposeAsync()
    {
        await Repo.DisposeAsync();
        _owners.Root.Delete(recursive: true);

        if (_host is not null)
            await _host.DisposeAsync();
    }

    // A transaction that the repository hears the outcome of at once.
    private async Task CommitAsync()
    {
        await using var transaction = await Repo.BeginTransactionAsync();
        var (added, deleted) = await ChangeAsync(transaction);
        Log.Add($"commit+{added.Count}-{deleted.Count}");

        await transaction.CommitAsync(_ =>
        {
            CommitInDatabase(added, deleted);
            return Task.CompletedTask;
        }, _token);

        Tick();
    }

    // A transaction whose database commit has an outcome, which the repository hears of later or never.
    private async Task StageAsync()
    {
        var transaction = await Repo.BeginTransactionAsync();
        var (added, deleted) = await ChangeAsync(transaction);
        var stage = await transaction.StageAsync(_token);
        bool isCommitted = _random.Next(3) > 0;
        Log.Add($"stage+{added.Count}-{deleted.Count}{(isCommitted ? string.Empty : "!")}");

        if (isCommitted)
            CommitInDatabase(added, deleted);

        _pending.Add(new PendingTransaction(stage, isCommitted, deleted));
        Tick();
    }

    // The repository hears of the outcome of a transaction, in time or after it was given up.
    private async Task FinishAsync()
    {
        var all = _pending.Concat(_lost.Where(t => t.IsCommitted)).ToList();

        if (all.Count is 0)
            return;

        var transaction = all[_random.Next(all.Count)];
        Log.Add((_lost.Contains(transaction) ? "late-" : string.Empty) + (transaction.IsCommitted ? "commit" : "rollback"));

        if (transaction.IsCommitted)
            await transaction.Stage.CommitAsync();
        else
            await transaction.Stage.RollbackAsync(_token);

        _pending.Remove(transaction);
        _lost.Remove(transaction);
        Tick();
    }

    // As when the application ends and starts again, but that a commit can still arrive.
    private async Task EndSessionAsync()
    {
        Log.Add("crash");

        // An instance that has not been used for a while makes no health checks.
        await Repo.EnsureInitializedAsync(_token);
        FileRepoTransactionTestHarness.EndSession(Repo);
        _lost.AddRange(_pending);
        _pending.Clear();
    }

    private async Task<(List<FileId> Added, List<FileId> Deleted)> ChangeAsync(FileRepoTransaction transaction)
    {
        var added = new List<FileId>();
        var deleted = new List<FileId>();

        for (int i = _random.Next(3); i >= 0; i--)
        {
            var file = await FileRepoTransactionTestHarness.AddAsync(transaction, $"content {_numbers.Count}", _token);
            _numbers.Add(file, _numbers.Count);
            _variants.Add(file, []);
            added.Add(file);
        }

        // The rows that another transaction has locked cannot be deleted by this one.
        var candidates = Referenced.Except(_pending.Concat(_lost).SelectMany(t => t.Deleted)).ToList();

        for (int i = _random.Next(3); i > 0 && candidates.Count > 2; i--)
        {
            var file = candidates[_random.Next(candidates.Count)];
            await transaction.DeleteAsync(file, _token);
            candidates.Remove(file);
            deleted.Add(file);
        }

        return (added, deleted);
    }

    private async Task ChangeVariantAsync()
    {
        var files = Referenced.Except(_pending.Concat(_lost).SelectMany(t => t.Deleted)).ToList();

        if (files.Count is 0)
            return;

        Log.Add("variant");
        var file = files[_random.Next(files.Count)];
        var variants = _variants[file];
        string id = _random.Next(2) is 0 ? "thumb" : "small";
        string content = $"variant {Log.Count}";

        if (!variants.ContainsKey(id))
        {
            await Repo.AddVariantAsync(file, id, RepoVariantsTestHarness.Data(content), cancellationToken: _token);
            variants[id] = content;
        }
        else if (_random.Next(2) is 0)
        {
            await Repo.ReplaceVariantAsync(file, id, RepoVariantsTestHarness.Data(content), cancellationToken: _token);
            variants[id] = content;
        }
        else
        {
            await Repo.DeleteVariantsAsync(file, [id], _token);
            variants.Remove(id);
        }

        Tick();
    }

    private void CommitInDatabase(List<FileId> added, List<FileId> deleted) => _database.Add(new DatabaseChange(Now, added, deleted));

    // The repository has the files that its database references, with their content, and no others but of those that are given. Returns how many others.
    private async Task<int> ShouldBeAsync(FileRepo repo, List<FileId> files, bool hasNewestVariants, string because, HashSet<FileId>? possibleOrphans = null)
    {
        var entries = await repo.EnumerateFilesAsync(_token).ToListAsync(_token);
        entries.ShouldAllBe(e => !e.IsIndeterminate, because);
        var live = entries.Where(e => !e.IsPendingDeletion).Select(e => e.FileId).ToList();
        files.Except(live).ShouldBeEmpty(because);
        live.Except(files).Except(possibleOrphans ?? []).ShouldBeEmpty(because);

        foreach (var file in files)
        {
            (await File.ReadAllTextAsync((await repo.GetAsync(file, _token)).Path.PathExport, _token)).ShouldBe($"content {_numbers[file]}", because);

            if (!hasNewestVariants)
                continue;

            foreach (string id in new[] { "thumb", "small" })
                (await ReadVariantAsync(repo, file, id)).ShouldBe(_variants[file].GetValueOrDefault(id), because);
        }

        return live.Count - files.Count;
    }

    private async Task<string?> ReadVariantAsync(FileRepo repo, FileId file, string id)
    {
        try
        {
            return await File.ReadAllTextAsync((await repo.GetVariantAsync(file, id, _token)).Path.PathExport, _token);
        }
        catch (RepoFileNotFoundException)
        {
            return null;
        }
    }

    // With the repository the changes of variants are lost that the target did not have. The application goes on with those that are there.
    private async Task ForgetVariantsAsync(List<FileId> files)
    {
        foreach (var file in files)
        {
            _variants[file].Clear();

            foreach (string id in new[] { "thumb", "small" })
            {
                if (await ReadVariantAsync(Repo, file, id) is { } content)
                    _variants[file].Add(id, content);
            }
        }
    }

    private FileRepo NewRepo() => NewRepo(_owners, referenced: null);

    // Without files it asks the database as it is at the moment.
    private FileRepo NewRepo(RepoOwnerTestHarness owners, List<FileId>? referenced)
    {
        var provider = BackupTargetProvider.Create((_, _) => new(_target));

        var resolver = new TestFileResolver
        {
            Answer = f => (referenced ?? Referenced).Exists(r => r.Guid == f) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete,
        };

        var repo = FileRepoTestHarness.NewRepo(owners, configure: o =>
        {
            o.UseBackupServices(provider);
            o.IndeterminateFileResolver = resolver;
        });

        // A run waits for the staged transactions by the clock of the repository.
        repo.Owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.StagedNoted)
                Advance(JournalEngine.StagedWait);
        };

        return repo;
    }

    // Everything happens in a second of its own, which is how exactly a run records its times.
    private void Tick() => Advance(TimeSpan.FromSeconds(2));

    private void Advance(TimeSpan time) => _owners.Time.Advance(time);

    private sealed record DatabaseChange(DateTime Time, List<FileId> Added, List<FileId> Deleted);

    private sealed record PendingTransaction(FileRepoStage Stage, bool IsCommitted, List<FileId> Deleted);
}
