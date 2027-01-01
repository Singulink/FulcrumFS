using System.Collections.Concurrent;
using System.Globalization;
using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// A target for deleted files only beside one of all files, or alone, as an application has them: through the public class, with real runs, bases, applies and
// reclaims. A deleted file may leave the repository only once each of the targets has it, or has begun its backups after the deletion was reported.
[PrefixTestClass]
public sealed class BackupTwoKindsTests
{
    private const string FullId = "full";
    private const string BinId = "bin";

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // Files come, change and go, targets fail and lose their writers, groups are held open, processes end, and each kind of target is there first now and then.
    [TestMethod]
    [DataRow(1, 20)]
    public async Task RandomHistory_NothingIsDestroyedThatATargetHasNotGot_AndEachChainHoldsWhatItIsTo(int firstSeed, int count)
    {
        int destroyed = 0;
        int faults = 0;
        int kept = 0;

        for (int seed = firstSeed; seed < firstSeed + count; seed++)
        {
            await using var model = new Model(seed, Token);

            try
            {
                await model.PlayAsync();
            }
            catch (Exception ex)
            {
                throw new ShouldAssertException($"seed {seed}: {ex}\n{string.Join('\n', model.Log.TakeLast(80))}");
            }

            destroyed += model.Destroyed;
            faults += model.Faults;
            kept += model.KeptForOneTarget;
        }

        TestContext.WriteLine($"{count} histories: {destroyed} groups destroyed, {faults} faults, {kept} times a file was kept for one target alone.");
        destroyed.ShouldBeGreaterThan(count * 5);
        faults.ShouldBeGreaterThan(count * 2);
        kept.ShouldBeGreaterThan(count / 2);
    }

    // The other target has everything, and the one for deleted files alone keeps the deleted file in the repository: before its base, during it, and while it is
    // behind.
    [TestMethod]
    public async Task TargetForDeletedFilesOnly_HoldsTheGate_LikeAnyOther()
    {
        await using var model = new Model(0, Token) { HasFaults = false };
        await model.OpenAsync();
        var (first, second, third) = (await model.AddAsync(), await model.AddAsync(), await model.AddAsync());
        await model.SetPolicyAsync(FullId);
        await model.RunAndSettleAsync();

        // Its base cannot begin, or not end.
        foreach (var operation in new FakeBackupOperation?[] { null, FakeBackupOperation.OpenWriter, FakeBackupOperation.Commit })
        {
            model.Targets[BinId].Calling = call => operation is null || call.Operation == operation
                ? throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "Away.")
                : Task.CompletedTask;

            if (operation is null)
            {
                await model.SetPolicyAsync(FullId, BinId);
                await model.DeleteAsync(first);
            }

            await model.RunAndSettleAsync();
            model.Status(FullId).State.ShouldBe(BackupTargetState.UpToDate);
            model.IsRetained(first).ShouldBeTrue($"{operation}");
            model.Repo.Owner.BackupTargets.ReadGate().DestroyableThrough.ShouldBeNull();
        }

        // Its base is complete, at a run after the deletion was reported or at that run, so it does not get the file and lets it go.
        model.Targets[BinId].Calling = null;
        await model.RunAndSettleAsync();
        model.Status(BinId).State.ShouldBe(BackupTargetState.UpToDate, $"{model.Status(BinId).Failure}");
        model.IsRetained(first).ShouldBeFalse();
        model.GroupsIn(BinId).ShouldBeEmpty();
        model.GroupsIn(FullId).Keys.ShouldBe([first, second, third], ignoreOrder: true);

        // It is behind.
        model.Targets[BinId].Calling = _ => throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "Away.");
        await model.DeleteAsync(second);
        await model.RunAndSettleAsync();
        model.Status(FullId).State.ShouldBe(BackupTargetState.UpToDate);
        model.IsRetained(second).ShouldBeTrue();

        model.Targets[BinId].Calling = null;
        await model.RunAndSettleAsync();
        model.IsRetained(second).ShouldBeFalse();
        model.GroupsIn(BinId).Keys.ShouldBe([second]);
        model.CheckTheEnd();
    }

    // A policy of nothing else: no copy of what is live, and each deleted file after the base.
    [TestMethod]
    public async Task PolicyOfDeletedFilesAlone_KeepsEachDeletedFile_AndLetsItGoInTheRepository()
    {
        await using var model = new Model(0, Token) { HasFaults = false };
        await model.OpenAsync();
        var files = new List<Guid>();

        for (int i = 0; i < 4; i++)
            files.Add(await model.AddAsync());

        await model.DeleteAsync(files[0]);
        await model.SetPolicyAsync(BinId);
        await model.RunAndSettleAsync();
        model.GroupsIn(BinId).ShouldBeEmpty();
        model.IsRetained(files[0]).ShouldBeFalse();

        await model.DeleteAsync(files[1]);
        await model.RunAndSettleAsync();
        model.GroupsIn(BinId).Keys.ShouldBe([files[1]]);
        model.IsRetained(files[1]).ShouldBeFalse();

        var info = (await FileRepoBackup.ListChainsAsync(model.Targets[BinId], cancellationToken: Token).ToListAsync(Token)).ShouldHaveSingleItem();
        (info.Content, info.AsOfRun, info.FirstRestorableRun).ShouldBe((BackupTargetContent.DeletedFilesOnly, 2, 2));
        model.CheckTheEnd();
    }

    private sealed class Model(int seed, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private readonly RepoOwnerTestHarness _owners = new();
        private readonly Random _random = new(seed);

        // The content of the main file and of the variant of each file, as long as it is not deleted, and what it was then.
        private readonly Dictionary<Guid, (string Main, string? Thumb)> _live = [];
        private readonly ConcurrentDictionary<Guid, (string Main, string? Thumb)> _deleted = [];

        // The first run that reported the deletion of a file. A change set is seen here before any reclaim can take it away.
        private readonly ConcurrentDictionary<Guid, long> _reportedIn = [];
        private readonly ConcurrentQueue<string> _violations = new();
        private readonly List<string> _policy = [];
        private int _number;
        private int _destroyed;
        private int _faults;
        private volatile bool _isQuiet;

        public Dictionary<string, FakeBackupTarget> Targets { get; } = new() { [FullId] = new(seed), [BinId] = new(seed + 1) };

        public bool HasFaults { get; init; } = true;

        public FileRepo Repo { get; private set; } = null!;

        public List<string> Log { get; } = [];

        public int Destroyed => _destroyed;

        public int Faults => _faults;

        public int KeptForOneTarget { get; private set; }

        private RepoLayout Layout => _owners.Layout;

        public async Task PlayAsync()
        {
            foreach (var (id, target) in Targets)
            {
                // The calls of the two come side by side, each with chances of its own.
                var random = new Random((seed * 31) + id.Length);
                target.Calling = call =>
                {
                    int chance;

                    lock (random)
                        chance = random.Next(60);

                    if (_isQuiet || !HasFaults || chance > 1)
                        return Task.CompletedTask;

                    Interlocked.Increment(ref _faults);

                    if (chance is 0 || call.Operation is not (FakeBackupOperation.Put or FakeBackupOperation.Flush or FakeBackupOperation.Commit))
                        throw new BackupTargetException(BackupTargetErrorKind.Unreachable, "The connection is gone.");

                    target.CrashWriter(call.Chain);
                    return Task.CompletedTask;
                };
            }

            await OpenAsync();

            for (int i = 0; i < 4; i++)
                await AddAsync();

            string[] order = _random.Next(3) switch
            {
                0 => [FullId, BinId],
                1 => [BinId, FullId],
                _ => [string.Empty],
            };

            await SetPolicyAsync(order is [""] ? [FullId, BinId] : [order[0]]);

            for (int step = 0; step < 45; step++)
            {
                if (step is 15 && order.Length > 1)
                    await SetPolicyAsync(order);

                await StepAsync();
                CheckNow();
            }

            _isQuiet = true;

            for (int i = 0; i < 4; i++)
                await RunAndSettleAsync();

            CheckTheEnd();
        }

        private async Task StepAsync()
        {
            switch (_random.Next(12))
            {
                case 0 or 1 or 2:
                    await AddAsync();
                    break;
                case 3 or 4 or 5 when _live.Count > 2:
                    await DeleteAsync(Pick());
                    break;
                case 6 when _live.Count > 0:
                    await ChangeAsync(Pick());
                    break;
                case 7:
                    // Added and deleted between two runs.
                    await DeleteAsync(await AddAsync());
                    break;
                case 8 when _random.Next(2) is 0:
                    Log.Add("restart");
                    await Repo.DisposeAsync();
                    await OpenAsync();
                    break;
                case 9:
                    Repo.Owner.Groups.MovingHook = _ =>
                    {
                        if (_random.Next(2) is 0)
                            throw new IOException("A reader holds a file of the group open.");
                    };

                    await RunAndSettleAsync();
                    Repo.Owner.Groups.MovingHook = null;
                    break;
                case 10:
                    // The next steps come while the targets are worked on.
                    await RunAsync();
                    break;
                default:
                    await RunAndSettleAsync();
                    break;
            }
        }

        private Guid Pick() => _live.Keys.Order().ElementAt(_random.Next(_live.Count));

        // --- The application ---

        public async Task OpenAsync()
        {
            var provider = BackupTargetProvider.Create((request, _) => new(Targets[request.TargetId]));
            Repo = FileRepoTestHarness.NewRepo(_owners, configure: o => o.UseBackupServices(provider));
            await Repo.EnsureCreatedAsync(cancellationToken);

            Repo.Owner.BackupTargets.ReclaimHook = (step, file) =>
            {
                if (step is BackupReclaimStep.Listed)
                    NoteReported();
                else if (step is BackupReclaimStep.GroupMoved)
                    CheckDestroyed(file);
            };
        }

        public async Task SetPolicyAsync(params string[] ids)
        {
            var targets = ids.Select(id => new BackupPolicyTarget(id)
            {
                Content = id is BinId ? BackupTargetContent.DeletedFilesOnly : BackupTargetContent.AllFiles,
            }).ToList();

            await Repo.SetBackupPolicyAsync(
                new BackupPolicy(TimeSpan.FromDays(90), targets[0], [.. targets.Skip(1)]) { TimeValidation = BackupTimeValidation.SystemClock },
                cancellationToken: cancellationToken);

            lock (_policy)
            {
                _policy.Clear();
                _policy.AddRange(ids);
            }

            Log.Add($"policy of {string.Join(", ", ids)}");
        }

        public async Task<Guid> AddAsync()
        {
            string main = string.Create(CultureInfo.InvariantCulture, $"main {_number++}");
            await using var transaction = await Repo.BeginTransactionAsync();
            var file = await FileRepoTransactionTestHarness.AddAsync(transaction, main, cancellationToken);
            await transaction.CommitWithoutDatabaseAsync();
            _live.Add(file.Guid, (main, null));
            Log.Add($"add {file.Guid}");

            return file.Guid;
        }

        private async Task ChangeAsync(Guid file)
        {
            string thumb = _random.Next(10).ToString(CultureInfo.InvariantCulture);
            await Repo.ReplaceVariantAsync(new FileId(file), "thumb", RepoVariantsTestHarness.Data(thumb), cancellationToken: cancellationToken);
            _live[file] = _live[file] with { Thumb = thumb };
            Log.Add($"variant {thumb} of {file}");
        }

        public async Task DeleteAsync(Guid file)
        {
            _live.Remove(file, out var content).ShouldBeTrue();
            _deleted[file] = content;
            await using var transaction = await Repo.BeginTransactionAsync();
            await transaction.DeleteAsync(new FileId(file), cancellationToken);
            await transaction.CommitWithoutDatabaseAsync();
            Log.Add($"delete {file}");
        }

        private async Task RunAsync()
        {
            var result = await Repo.RunHousekeepingAsync(cancellationToken);
            Log.Add($"run {result.Outcome} {result.SealedRun}");
        }

        public async Task RunAndSettleAsync()
        {
            await RunAsync();
            var targets = Repo.Owner.BackupTargets;
            await RepoOwnerTestHarness.WaitUntilAsync(() => IsQuiet() && !targets.IsReclaiming && !targets.IsCheckingChain && IsQuiet(), RepoOwnerTestHarness.LongTimeout);
            _violations.ShouldBeEmpty();

            bool IsQuiet() => targets.GetStatuses().All(s => s.State is not (BackupTargetState.BaseRunning or BackupTargetState.ApplyRunning));
        }

        public BackupTargetStatus Status(string id) => Repo.Owner.BackupTargets.GetStatuses().Single(s => s.TargetId == id);

        public bool IsRetained(Guid file) => Layout.GetRetainedGroupDirectory(file).Exists;

        // --- The chains ---

        private SortedDictionary<string, string>? ReadChain(string id)
        {
            var content = id is BinId ? BackupTargetContent.DeletedFilesOnly : BackupTargetContent.AllFiles;

            if (BackupTargetPosition.Read(Layout.Backup, new BackupPolicyTarget(id) { Content = content }).Cursor is not { } cursor)
                return null;

            var objects = Targets[id].GetObjects(new(Repo.Owner.RepositoryId, cursor.ChainId));
            return new(objects.ToDictionary(o => o.Key, o => System.Text.Encoding.UTF8.GetString(o.Value)), StringComparer.Ordinal);
        }

        public Dictionary<Guid, BackupGroupModel> GroupsIn(string id) => GroupsOf(ReadChain(id).ShouldNotBeNull());

        private static long BaseRunOf(SortedDictionary<string, string> chain)
        {
            return BackupsOf(chain).Where(b => b.EndsWith(".manifest", StringComparison.Ordinal)).Min(b => long.Parse(b.Split('.')[0], CultureInfo.InvariantCulture));
        }

        private void NoteReported()
        {
            foreach (var changeSet in Layout.Backup.ChangesDirectory.GetChildFiles().Where(f => f.Name.EndsWith(".changes", StringComparison.Ordinal)))
            {
                long run = long.Parse(changeSet.Name.Split('.')[0], CultureInfo.InvariantCulture);

                foreach (var line in BackupChangedFile.ReadAll(changeSet).Where(l => l.Kind is ChangeSetLineKind.Deleted))
                    _reportedIn.AddOrUpdate(line.FileGuid, run, (_, first) => Math.Min(first, run));
            }
        }

        // THE RULE, at the moment at which a group has left the retained directory.
        private void CheckDestroyed(Guid file)
        {
            Interlocked.Increment(ref _destroyed);

            try
            {
                long reported = _reportedIn[file];
                string[] targets;

                lock (_policy)
                    targets = [.. _policy];

                foreach (string id in targets)
                {
                    if (ReadChain(id) is not { } chain)
                        _violations.Enqueue($"{file} was destroyed while the target '{id}' had no complete base");
                    else if (reported > BaseRunOf(chain) && DescribeProblem(file, GroupsOf(chain).GetValueOrDefault(file)) is { } problem)
                        _violations.Enqueue($"{file}, reported in the run {reported}, was destroyed, and the target '{id}' {problem}");
                }
            }
            catch (Exception ex)
            {
                _violations.Enqueue($"{file}: {ex}");
            }
        }

        private string? DescribeProblem(Guid file, BackupGroupModel? group)
        {
            var (main, thumb) = _deleted[file];

            if (group is null)
                return "does not have it";

            if (group.Files.GetValueOrDefault("$main.txt") != main)
                return $"has another main file: {BackupGroupCopyCheck.Show(group)}";

            return group.Read("thumb") == thumb ? null : $"has another variant than '{thumb}': {BackupGroupCopyCheck.Show(group)}";
        }

        private void CheckNow()
        {
            _violations.ShouldBeEmpty();

            if (ReadChain(BinId) is not { } bin)
                return;

            GroupsOf(bin).Keys.ShouldAllBe(f => !_live.ContainsKey(f), "the target for deleted files has a live one");

            if (_policy.Count is 2 && ReadChain(FullId) is { } full)
            {
                var inFull = Deletions(full);
                var inBin = Deletions(bin);

                if (_deleted.Keys.Any(f => IsRetained(f) && inFull.Contains(f) != inBin.Contains(f)))
                    KeptForOneTarget++;
            }

            static HashSet<Guid> Deletions(SortedDictionary<string, string> chain)
            {
                return BackupsOf(chain).Where(b => b.EndsWith(".manifest", StringComparison.Ordinal))
                    .SelectMany(b => ParseManifest(chain[$"backups/{b}"]).Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => l.FileGuid).ToHashSet();
            }
        }

        // Every target has everything: nothing is left in the repository that is deleted, and each chain has what it is to have.
        public void CheckTheEnd()
        {
            Repo.Owner.BackupTargets.GetStatuses().ShouldAllBe(s => s.State == BackupTargetState.UpToDate && s.FilesLeftOut == 0);
            _violations.ShouldBeEmpty();
            _deleted.Keys.Where(IsRetained).ShouldBeEmpty();
            SealedChangeSets.FileNames(Layout).ShouldBeEmpty();

            foreach (string id in _policy)
            {
                var chain = ReadChain(id).ShouldNotBeNull();
                var groups = GroupsOf(chain);
                long baseRun = BaseRunOf(chain);

                // The base of all files can have copied one that was deleted while it was made.
                var deleted = _deleted.Keys.Where(f => _reportedIn[f] > baseRun).ToList();
                groups.Keys.Where(f => _deleted.ContainsKey(f)).ShouldBe(deleted, ignoreOrder: true, id);
                groups.Keys.Where(_live.ContainsKey).ShouldBe(id is BinId ? [] : _live.Keys, ignoreOrder: true, id);

                foreach (var file in deleted)
                    DescribeProblem(file, groups[file]).ShouldBeNull($"{file} in '{id}'");

                ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]).Bytes.ShouldBe(groups.Values.Sum(Size), id);
                Targets[id].RefusedCalls.ShouldBeEmpty();
            }

            // Both say the same of what was deleted since the later of the two bases.
            if (_policy.Count is 2)
            {
                var chains = _policy.ConvertAll(id => ReadChain(id).ShouldNotBeNull());
                long since = chains.Max(BaseRunOf);
                Deletions(chains[0]).ShouldBe(Deletions(chains[1]));

                List<string> Deletions(SortedDictionary<string, string> chain) => BackupsOf(chain).SelectMany(b => ParseManifest(chain[$"backups/{b}"]).Lines)
                    .Where(l => l.Kind is ManifestLineKind.Deleted && l.Run > since).Select(l => l.ToString()).ToList();
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var target in Targets.Values)
                target.Calling = null;

            if (Repo is not null)
                await Repo.DisposeAsync();
        }
    }
}
