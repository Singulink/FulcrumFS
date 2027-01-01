using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// A repository with one backup target whose chain has a complete base, and the real work on it, which the workers of the owner make. Nothing seals a change set
// yet, so the test writes what a run leaves: the change sets, the groups in the files directory and the retained directory, and the cursor.
//
// The base is what the groups were at the run 1, and the change sets follow it. The chain and what the repository knows of it can be put back to the base, so
// that one history is applied again and again, with something going wrong in another place each time. For that reason nothing is reclaimed of the repository,
// unless a test asks for it: a reclaim would take the change sets and the deleted groups away once they were applied. The tests of the base itself have the
// work make it (see SealBase and ClearBase).
internal sealed class BackupApplyTestHarness : IAsyncDisposable
{
    public const string TargetId = "local";

    public static readonly BackupPolicy Policy = BackupPolicyTestSupport.NewPolicy(TargetId);

    private readonly FileSystemBackupTargetTestHost? _host;
    private readonly List<ChangeSetHeader> _changeSets = [];

    private RepoOwner? _owner;

    private BackupApplyTestHarness(FileSystemBackupTargetTestHost? host) => _host = host;

    public RepoOwnerTestHarness Repo { get; } = new();

    public RepoLayout Layout => Repo.Layout;

    // What the target is to hold. The groups of the base are then in the repository alone if it is only what is deleted.
    public BackupTargetContent Content { get; private init; }

    public BackupTarget Target { get; set; } = null!;

    public FakeBackupTarget Fake => (FakeBackupTarget)Target;

    public BackupChainAddress Address { get; private set; }

    public RepoOwner Owner => _owner.ShouldNotBeNull();

    // Where the chain is, on a target in a directory.
    public string ChainDirectory => _host!.Directory.CombineDirectory(Address.ToString(), PathFormat.Universal).PathExport;

    // The groups of the chain as the base has them.
    public Dictionary<Guid, BackupGroupModel> Base { get; } = [];

    // The groups of the repository as they were set last, those apart that were removed since.
    public Dictionary<Guid, BackupGroupModel> Groups { get; } = [];

    public IReadOnlyList<ChangeSetHeader> ChangeSets => _changeSets;

    // The settings of the work of the owners that are opened from here on.
    public int MaxBatchGroups { get; set; } = 128;

    public long MaxBatchBytes { get; set; } = 256L << 20;

    public TimeSpan? AccessWait { get; set; }

    // Whether the work does not get to know that its pass was cancelled, as in the moment before the token says so.
    public bool HasLateToken { get; set; }

    // Whether the owners that are opened from here on destroy what the target has, as an application has it.
    public bool IsReclaimed { get; set; }

    // On a fake target, or on one in a directory of its own.
    public static async Task<BackupApplyTestHarness> CreateAsync(bool isFileSystem = false, BackupTargetContent content = BackupTargetContent.AllFiles)
    {
        var h = new BackupApplyTestHarness(isFileSystem ? new(BackupChecksum.Crc32C) { AccessWait = RepoOwnerTestHarness.Timeout } : null) { Content = content };

        await h.Repo.CreateRepositoryAsync();
        h.Repo.AttachPolicyOnDisk(Policy with { Targets = [new(TargetId) { Content = content }] });
        h.Layout.Backup.ChangesDirectory.Create();
        h.Layout.Backup.TargetsDirectory.Create();
        h.Address = new(h.Layout.ReadInfoFile().RepositoryId!.Value, Guid.NewGuid());
        h.Target = h._host?.GetTarget() ?? new FakeBackupTarget(0);

        return h;
    }

    // --- The repository ---

    public static ChangeSetReference Reference(long run) => new(run, new Guid((int)run, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));

    public static BackupRunTimes Times(long run)
    {
        var time = RepoOwnerTestHarness.StartTime.UtcDateTime.AddHours(run);
        return new(time.AddMinutes(-2), time.AddMinutes(-1), time, BackupTimeValidation.SystemClock);
    }

    // Makes a group in the repository, or replaces it, wherever it was before. The files are given as "name=content", or as a name alone for one that is empty.
    public void SetGroup(Guid file, RepoGroupPlace place, params string[] files) => SetGroup(file, place, BackupGroupModel.Create(files));

    public void SetGroup(Guid file, RepoGroupPlace place, BackupGroupModel group)
    {
        RemoveGroup(file);

        var directory = place is RepoGroupPlace.Retained ? Layout.GetRetainedGroupDirectory(file) : Layout.GetGroupDirectory(file);
        directory.Create();

        foreach (var (name, content) in group.Files)
            File.WriteAllText(directory.CombineFile(name, PathOptions.None).PathExport, content);

        Groups[file] = group;
    }

    // What a variant operation leaves with each change that it makes, until a run has listed it.
    public void Touch(Guid file, params string[] variantIds)
    {
        foreach (string variantId in variantIds)
            Layout.Touched.TryCreate(TouchMarker.ForVariant(file, variantId));
    }

    public void RemoveGroup(Guid file)
    {
        Groups.Remove(file);

        foreach (var directory in new[] { Layout.GetGroupDirectory(file), Layout.GetRetainedGroupDirectory(file) })
        {
            if (directory.Exists)
                directory.Delete(recursive: true);
        }
    }

    // A group that the base has, which is in the files directory of the repository as well.
    public Guid AddToBase(ushort shard, params string[] files)
    {
        var file = BackupTestSupport.MakeFile(shard, shard);
        Base.Add(file, BackupGroupModel.Create(files));
        SetGroup(file, RepoGroupPlace.Files, files);

        return file;
    }

    // Writes the change set of the next run.
    public ChangeSetHeader Seal(params IEnumerable<ChangeSetLine> lines)
    {
        long run = _changeSets.Count + 2;
        var header = new ChangeSetHeader(Reference(run), Reference(run - 1), Times(run));

        WriteChangeSet(header, lines);
        _changeSets.Add(header);

        return header;
    }

    public void WriteChangeSet(ChangeSetHeader header, params IEnumerable<ChangeSetLine> lines)
    {
        using var stream = File.Create(Layout.Backup.GetChangeSetFile(header.Reference.Run).PathExport);
        using var writer = new ChangeSetWriter(stream, header);

        foreach (var line in lines.OrderBy(l => l))
            writer.Write(line);

        writer.Complete();
    }

    public void WriteCursor(ChangeSetReference asOf, Guid? chainId = null)
    {
        var cursor = new BackupCursorFile(chainId ?? Address.ChainId, Content, asOf);
        BackupKeyFile.Write(Layout.Backup.GetCursorFile(TargetId), cursor.GetContent());
    }

    public BackupCursorFile ReadCursor()
    {
        return BackupCursorFile.Parse(File.ReadAllBytes(Layout.Backup.GetCursorFile(TargetId).PathExport)).File.ShouldNotBeNull();
    }

    // --- A base that the work makes ---

    // Writes the change set of the run 1, at which the base begins.
    public void SealBase(params IEnumerable<ChangeSetLine> lines) => WriteChangeSet(new ChangeSetHeader(Reference(1), null, Times(1)), lines);

    // Takes the target back to where it has no chain, or a base that has begun in the chain of the harness and got nowhere.
    public void ClearBase(BackupTarget target, bool hasBegun)
    {
        Target = target;
        Layout.Backup.GetCursorFile(TargetId).TryDelete();
        Layout.Backup.GetBaseFile(TargetId).TryDelete();

        if (hasBegun)
            WriteBase();
    }

    // With the ID of the last write of chain.info that the base has begun, if there was one.
    public void WriteBase(ChangeSetReference? run = null, BackupTargetContent? content = null, Guid? writeId = null)
    {
        var file = new BackupBaseFile(Address.ChainId, content ?? Content, run ?? Reference(1)) { WriteId = writeId };
        BackupKeyFile.Write(Layout.Backup.GetBaseFile(TargetId), file.GetContent());
    }

    public bool HasBase => Layout.Backup.GetBaseFile(TargetId).Exists;

    public bool HasCursor => Layout.Backup.GetCursorFile(TargetId).Exists;

    public BackupBaseFile ReadBase()
    {
        return BackupBaseFile.Parse(File.ReadAllBytes(Layout.Backup.GetBaseFile(TargetId).PathExport)).File.ShouldNotBeNull();
    }

    // Goes by the chain that the repository names from here on, which is the one that a pass has begun.
    public void FollowChain() => Address = Address with { ChainId = HasCursor ? ReadCursor().ChainId : ReadBase().ChainId };

    // --- The chain ---

    // The target for what a test arranges in the chain, which no rule of the target stands in the way of.
    private BackupTarget ArrangingTarget => Target is FakeBackupTarget fake ? fake.AsService : Target;

    // Makes the chain as a base at the run 1 leaves it, on another target if one is given, and sets the cursor of the repository to it.
    public async Task MakeBaseAsync(BackupTarget? target = null)
    {
        Target = target ?? Target;

        var writer = await ArrangingTarget.OpenWriterAsync(Address, BackupChainOpenMode.CreateIfMissing, default);
        var groups = Content is BackupTargetContent.AllFiles ? Base : [];

        await using (writer)
        {
            var info = new BackupChainInfoFile(Address.ChainId, Address.RepositoryId, Content, Policy)
            {
                AsOf = Reference(1),
                FirstRestorableRun = 2,
                Bytes = groups.Values.Sum(Size),
            };

            await writer.CommitAsync(
                BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(info.GetContent(Guid.NewGuid())), BackupCondition.None, default);

            foreach (var (file, group) in groups)
            {
                foreach (var (name, content) in group.Files)
                    await writer.PutAsync($"{BackupChainLayout.GetGroupKey(file)}/{name}", BackupContent.FromBytes(Encoding.UTF8.GetBytes(content)), default);
            }

            var header = new ManifestHeader(Address.ChainId, Reference(1), 1, null, Times(1));
            await CommitAsync(writer, BackupChainLayout.GetManifestKey(1), RestoreTestHarness.Write(header, []));
        }

        WriteCursor(Reference(1));
    }

    // Removes everything of the chain, so that a base can be made in its place.
    public async Task ClearChainAsync()
    {
        await using var writer = await ArrangingTarget.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);
        await writer.DeleteChainAsync(default);
    }

    public static async Task CommitAsync(BackupChainWriter writer, string key, byte[] content)
    {
        await writer.CommitAsync(key, BackupContent.FromBytes(content), BackupCondition.None, default);
    }

    // Changes chain.info behind the back of the repository.
    public async Task ChangeInfoAsync(Func<BackupChainInfoFile, BackupChainInfoFile> change)
    {
        var info = change(await ReadInfoAsync());
        await CommitAsync(BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));
    }

    public async Task CommitAsync(string key, byte[] content)
    {
        await using var writer = await ArrangingTarget.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);
        await CommitAsync(writer, key, content);
    }

    // Every object of the chain, as text.
    public Task<SortedDictionary<string, string>> ReadChainAsync() => ReadChainAsync(Target, Address);

    public static async Task<SortedDictionary<string, string>> ReadChainAsync(BackupTarget target, BackupChainAddress address)
    {
        var objects = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await target.OpenReaderAsync(address, default);

        await foreach (var info in reader.ListAsync(string.Empty, default))
        {
            await using var source = await reader.OpenReadAsync(info.Key, 0, default);
            using var text = new StreamReader(source.Content);
            objects.Add(info.Key, await text.ReadToEndAsync());
        }

        return objects;
    }

    // The same without the write ID, which is another one each time, and the checksum, which covers it, so that two chains can be compared.
    public async Task<string> DescribeChainAsync()
    {
        var chain = await ReadChainAsync();
        string info = chain[BackupChainLayout.ChainInfoFileKey];
        chain[BackupChainLayout.ChainInfoFileKey] = string.Join(
            '\n', info.Split('\n').Where(l => !l.StartsWith("write-id=", StringComparison.Ordinal) && !l.StartsWith("crc32c=", StringComparison.Ordinal)));

        return string.Join("\n", chain.Select(o => $"[{o.Key}] {o.Value}"));
    }

    public async Task<BackupChainInfoFile> ReadInfoAsync() => ParseInfo((await ReadChainAsync())[BackupChainLayout.ChainInfoFileKey]);

    public static BackupChainInfoFile ParseInfo(string text) => BackupChainInfoFile.Parse(Encoding.UTF8.GetBytes(text)).File.ShouldNotBeNull();

    // The groups of a chain that was read.
    public static Dictionary<Guid, BackupGroupModel> GroupsOf(SortedDictionary<string, string> chain)
    {
        return chain.Where(o => o.Key.StartsWith("files/", StringComparison.Ordinal))
            .GroupBy(o => Guid.Parse(o.Key.Split('/')[3]))
            .ToDictionary(g => g.Key, g => BackupGroupModel.Create([.. g.Select(o => $"{o.Key.Split('/')[4]}={o.Value}")]));
    }

    public static Guid[] MarkersOf(SortedDictionary<string, string> chain)
    {
        return [.. chain.Keys.Where(k => k.StartsWith("indeterminate/", StringComparison.Ordinal)).Select(k => Guid.Parse(k.Split('/')[1]))];
    }

    public static string[] BackupsOf(SortedDictionary<string, string> chain)
    {
        return [.. chain.Keys.Where(k => k.StartsWith("backups/", StringComparison.Ordinal)).Select(k => k.Split('/')[1])];
    }

    public static (ManifestHeader Header, ManifestLine[] Lines, long BytesChange) ParseManifest(string text)
    {
        bool isPlan = text.Contains($"\n{ManifestFormat.BytesBeforeName} ", StringComparison.Ordinal);
        using var reader = ManifestReader.Open(new MemoryStream(Encoding.UTF8.GetBytes(text)), isPlan: isPlan);
        var lines = new List<ManifestLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        return (reader.Header, [.. lines], isPlan ? reader.BytesBefore : reader.BytesChange);
    }

    public static (ManifestHeader Header, ManifestLine[] Lines, long BytesChange) ManifestOf(SortedDictionary<string, string> chain, long run)
    {
        return ParseManifest(chain[BackupChainLayout.GetManifestKey(run)]);
    }

    // What the owner is to raise of damage in the groups. It is asked for once.
    public RepoGroupDamage[] DrainDamage()
    {
        return [.. RepoOwnerTestHarness.DrainNotices(Owner).Where(n => n.Kind is RepoOwnerNoticeKind.DamagedGroup).Select(n => n.GroupDamage!.Value)];
    }

    public static long Size(BackupGroupModel group) => group.Files.Values.Sum(c => (long)c.Length);

    // --- The passes ---

    // Opens the repository in an instance of its own, after the one before has been disposed. With the default work it is as an application has it, and the
    // settings of the harness do not reach it.
    public async Task OpenOwnerAsync(bool withDefaultWork = false)
    {
        if (_owner is not null)
            await _owner.DisposeAsync();

        var work = new LateWork { HasLateToken = HasLateToken };
        var services = new FileRepoBackupServices(BackupTargetProvider.Create((_, _) => new(Target)), null);
        _owner = Repo.NewOwner(
            accessWait: AccessWait, backupServices: services, backupTargetWork: withDefaultWork ? null : work,
            backupChainCheck: IsReclaimed ? null : new BusyChains());
        work.Work = new BackupTargetWork(_owner, Repo.Time) { MaxBatchGroups = MaxBatchGroups, MaxBatchBytes = MaxBatchBytes };

        (await _owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout)).Status.ShouldBe(RepoLockStatus.Held);
    }

    // What a run does once it has sealed a change set and completed its steps, which wakes the worker.
    public void CompleteRun(long run, bool startsBase = false)
    {
        BackupKeyFile.Write(Layout.Backup.SequenceFile, new BackupSequenceFile(Reference(run)).GetContent());
        Owner.BackupTargets.NoteSequenceFile(run);
        Owner.BackupTargets.NoteSealed(Reference(run));

        Owner.TryEnterRun(out var entry).ShouldBe(RepoRunEntry.Entered);

        using (entry)
            Owner.StartTargetWork(entry!, Reference(run), startsBase ? [TargetId] : []);
    }

    // Makes a run complete, or the newest one again as a run does that had nothing to seal, and waits until its pass has ended.
    public async Task<BackupTargetStatus> PassAsync(long? run = null, bool startsBase = false)
    {
        CompleteRun(run ?? _changeSets.Count + 1, startsBase);
        await WaitForTheEndAsync();

        return Status;
    }

    public async Task WaitForTheEndAsync()
    {
        try
        {
            await RepoOwnerTestHarness.WaitUntilAsync(
                () => Status.State is not (BackupTargetState.ApplyRunning or BackupTargetState.BaseRunning), RepoOwnerTestHarness.LongTimeout);
        }
        catch (ShouldAssertException ex)
        {
            throw new ShouldAssertException($"The pass is still {Status.State}, with the cursor {(HasCursor ? ReadCursor().AsOf : null)}.", ex);
        }
    }

    public BackupTargetStatus Status => Owner.BackupTargets.GetStatuses().Single();

    // Opens an owner and makes a pass that has to bring the chain up to the newest run.
    public async Task<SortedDictionary<string, string>> ApplyAllAsync()
    {
        await OpenOwnerAsync();
        await ShouldSucceedAsync();

        return await ReadChainAsync();
    }

    public async Task ShouldSucceedAsync(long? run = null, string? because = null)
    {
        var status = await PassAsync(run);

        // Behind is a target that has everything up to the run, with a later change set on disk.
        BackupTargetState[] states = run is null ? [BackupTargetState.UpToDate] : [BackupTargetState.UpToDate, BackupTargetState.Behind];
        status.State.ShouldBeOneOf(states, $"{because} {status.Failure}");
        ReadCursor().AsOf.ShouldBe(Reference(run ?? _changeSets.Count + 1), because);
    }

    public async Task<Exception> ShouldStopAsync(BackupTargetState state = BackupTargetState.Stopped)
    {
        var status = await PassAsync();
        status.State.ShouldBe(state, $"{status.Failure}");

        return status.Failure.ShouldNotBeNull();
    }

    // Everything of the repository but the working directory and what the owner has open.
    public string DescribeRepository() => string.Join('\n', new[] { Layout.FilesDirectory, Layout.RetainedDirectory, Layout.Backup.ChangesDirectory }
        .Where(d => d.Exists).Select(RepoOwnerTestHarness.TreeSnapshot));

    // The entries of the working directory, which a pass leaves empty.
    public string[] TempEntries => Layout.TempDirectory.Exists ? [.. Layout.TempDirectory.GetChildEntries().Select(e => e.Name)] : [];

    public async ValueTask DisposeAsync()
    {
        if (_owner is not null)
            await _owner.DisposeAsync();

        if (_host is not null)
            await _host.DisposeAsync();
    }

    // Has every reclaim end before it destroys anything, as one does that finds a chain in use.
    public sealed class BusyChains : IBackupChainCheck
    {
        public Task CheckAsync(BackupTarget target, BackupTargetRequest request, BackupChainPosition expected, CancellationToken cancellationToken)
        {
            throw new BackupTargetException(BackupTargetErrorKind.LeaseHeld, "Another writer holds the chain.");
        }
    }

    // The work needs the owner that it is given to.
    public sealed class LateWork : IBackupTargetWork
    {
        public BackupTargetWork Work { get; set; } = null!;

        public bool HasLateToken { get; init; }

        public Task MakePassAsync(BackupTarget target, BackupTargetPass pass, CancellationToken cancellationToken)
        {
            return Work.MakePassAsync(target, pass, HasLateToken ? CancellationToken.None : cancellationToken);
        }

        public Task<BackupTargetHoldings> GetHoldingsAsync(BackupTarget target, BackupTargetRequest request, CancellationToken cancellationToken)
        {
            return Work.GetHoldingsAsync(target, request, cancellationToken);
        }

        public Task CloseChainAsync(BackupTarget target, BackupTargetRequest request, Guid chainId, CancellationToken cancellationToken)
        {
            return Work.CloseChainAsync(target, request, chainId, cancellationToken);
        }
    }
}
