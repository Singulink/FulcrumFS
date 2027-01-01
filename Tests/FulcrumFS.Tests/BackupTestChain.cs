using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The steps of an apply after which a test can stop it (the plan's 10.3).
internal enum BackupTestApplyStep
{
    PlanCommitted,
    GroupsCopied,
    MarkersPut,
    ManifestCommitted,
    MarkersDeleted,
    PlanDeleted,
    Completed,
}

// A chain on any target, made through the contract of the target alone, in the steps and the order in which a base, an apply, a merge and a trim leave it (the
// plan's 10.2 to 10.5). A test names its files, and gives each run its changes in a short form.
//
// It can stop at any step and leave what the apply of the library does not, such as a merged manifest or damage. RestoreWriterAppliedChainTests has the chains
// that the apply of the library writes.
internal sealed class BackupTestChain(BackupTarget target, BackupTargetContent content = BackupTargetContent.AllFiles)
{
    private readonly Dictionary<string, Guid> _files = [];
    private readonly Dictionary<Guid, string> _names = [];
    private readonly Dictionary<string, (string Name, string Text)[]> _groups = [];
    private readonly HashSet<string> _held = [];
    private readonly Dictionary<long, (ManifestHeader Header, List<ManifestLine> Lines, long BytesChange)> _manifests = [];

    public BackupChainAddress Address { get; } = new(Guid.NewGuid(), Guid.NewGuid());

    // What the public call takes. A restore reads chain.info itself, so it does not matter that this is as it was when the test asks for it.
    public BackupChainInfo Description => new(Info);

    // The content of chain.info that was committed last.
    public BackupChainInfoFile Info
    {
        get => field ??= new BackupChainInfoFile(
            Address.ChainId, Address.RepositoryId, content, new BackupPolicy(TimeSpan.FromDays(90), "target") { TimeValidation = BackupTimeValidation.SystemClock });
        private set;
    }

    // The times of a run. Unless a test says otherwise, a run finishes reading at the hour that is its number.
    public Func<long, BackupRunTimes> Times { get; set; } = run => RestoreTestHarness.Times(run);

    // The file that a test calls by a name.
    public Guid this[string name]
    {
        get
        {
            if (!_files.TryGetValue(name, out var file))
            {
                _files.Add(name, file = FileId.CreateSecure().Guid);
                _names.Add(file, name);
            }

            return file;
        }
    }

    public string NameOf(Guid file) => _names[file];

    public string? TryGetName(Guid file) => _names.GetValueOrDefault(file);

    public string KeyOf(string name, string entryName) => $"{BackupChainLayout.GetGroupKey(this[name])}/{entryName}";

    // What is in the group of a file: a main file, unless the test has given something else before the group is copied.
    public (string Name, string Text)[] GetGroup(string name)
    {
        return _groups.TryGetValue(name, out var group) ? group : [($"{FileRepoPaths.MainFileName}.txt", $"content of {name}")];
    }

    public void SetGroup(string name, params (string Name, string Text)[] entries) => _groups[name] = entries;

    // The first backup: a chain.info as of no run, the groups, a manifest without a record, and then the chain.info that says that the base has completed.
    public async Task BaseAsync(long run, string[] files, string[]? indeterminateFiles = null, long? firstRestorableRun = null, bool isCompleted = true)
    {
        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.CreateIfMissing, default);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(Info.GetContent(Guid.NewGuid())), BackupCondition.MustNotExist, default);

        foreach (string name in files)
            await PutGroupAsync(writer, name);

        foreach (string name in indeterminateFiles ?? [])
            await writer.PutAsync(BackupChainLayout.GetIndeterminateKey(this[name]), BackupContent.FromBytes([]), default);

        await writer.FlushAsync(default);

        if (!isCompleted)
            return;

        var newest = new ChangeSetReference(run, Guid.NewGuid());
        await CommitManifestAsync(writer, new ManifestHeader(Address.ChainId, newest, run, previous: null, Times(run)), [], 0);
        await CommitInfoAsync(
            writer, Info with { AsOf = newest, FirstRestorableRun = firstRestorableRun ?? run + 1, Bytes = files.Sum(GetBytes) });
    }

    // Applies a run. Its changes are separated by commas, each a letter and the name of a file: "A" adds a group, "D" deletes the file, "R" says that it is no
    // longer indeterminate, and "I" that it is, which copies the group as well if the chain does not have it.
    public async Task ApplyAsync(long run, string changes = "", BackupTestApplyStep stopAfter = BackupTestApplyStep.Completed)
    {
        var parsed = changes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c => (Kind: c[0], Name: c[2..])).ToList();
        string[] added = [.. parsed.Where(c => c.Kind is 'A' || (c.Kind is 'I' && !_held.Contains(c.Name))).Select(c => c.Name)];

        List<ManifestLine> lines =
        [
            .. added.Select(name => ManifestLine.Added(run, this[name], GetBytes(name))),
            .. parsed.Where(c => c.Kind is 'D').Select(c => ManifestLine.Deleted(run, this[c.Name], GetBytes(c.Name))),
            .. parsed.Where(c => c.Kind is 'R').Select(c => ManifestLine.Resolved(run, this[c.Name])),
        ];

        long bytesChange = added.Sum(GetBytes);
        var header = new ManifestHeader(Address.ChainId, new ChangeSetReference(run, Guid.NewGuid()), run, Info.AsOf, Times(run));

        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);

        await writer.CommitAsync(
            BackupChainLayout.GetPlanKey(run), BackupContent.FromBytes(RestoreTestHarness.Write(header, lines, isPlan: true)), BackupCondition.None, default);

        if (stopAfter is BackupTestApplyStep.PlanCommitted)
            return;

        foreach (string name in added)
            await PutGroupAsync(writer, name);

        await writer.FlushAsync(default);

        if (stopAfter is BackupTestApplyStep.GroupsCopied)
            return;

        foreach (var (_, name) in parsed.Where(c => c.Kind is 'I'))
            await writer.PutAsync(BackupChainLayout.GetIndeterminateKey(this[name]), BackupContent.FromBytes([]), default);

        await writer.FlushAsync(default);

        if (stopAfter is BackupTestApplyStep.MarkersPut)
            return;

        await CommitManifestAsync(writer, header, lines, bytesChange);

        if (stopAfter is BackupTestApplyStep.ManifestCommitted)
            return;

        await DeleteAsync(writer, [.. parsed.Where(c => c.Kind is 'R').Select(c => BackupChainLayout.GetIndeterminateKey(this[c.Name]))]);

        if (stopAfter is BackupTestApplyStep.MarkersDeleted)
            return;

        await DeleteAsync(writer, BackupChainLayout.GetPlanKey(run));

        if (stopAfter is BackupTestApplyStep.PlanDeleted)
            return;

        await CommitInfoAsync(writer, Info with { AsOf = header.Newest, Bytes = Info.Bytes + bytesChange });
    }

    // Merges the manifests of some runs into that of the newest of them. The others go afterwards, unless the merge is interrupted.
    public async Task MergeAsync(long firstRun, long lastRun, bool isInterrupted = false)
    {
        var members = _manifests.Where(m => m.Key >= firstRun && m.Key <= lastRun).OrderBy(m => m.Key).ToList();
        var newest = members[^1].Value.Header;
        var header = new ManifestHeader(Address.ChainId, newest.Newest, firstRun, members[0].Value.Header.Previous, newest.Times);

        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);
        await CommitManifestAsync(writer, header, [.. members.SelectMany(m => m.Value.Lines)], members.Sum(m => m.Value.BytesChange));

        if (!isInterrupted)
            await DeleteManifestsAsync(writer, [.. members[..^1].Select(m => m.Key)]);
    }

    // Trims the chain through a run: chain.info first, then the groups of the files that were deleted up to it, and last the manifests, unless the trim is
    // interrupted before these.
    public async Task TrimAsync(long throughRun, bool isInterrupted = false)
    {
        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);

        var trimmed = _manifests.Where(m => m.Key <= throughRun).ToList();

        var deleted = trimmed.SelectMany(m => m.Value.Lines).Where(l => l.Kind is ManifestLineKind.Deleted).Select(l => NameOf(l.FileGuid))
            .Where(_held.Remove).ToList();

        var info = Info with { TrimmedThrough = new BackupRunBound(throughRun, RestoreTestHarness.Hour(throughRun)), Bytes = Info.Bytes - deleted.Sum(GetBytes) };
        await CommitInfoAsync(writer, info);

        foreach (string name in deleted)
            await DeleteAsync(writer, [.. GetGroup(name).Select(e => KeyOf(name, e.Name))]);

        if (!isInterrupted)
            await DeleteManifestsAsync(writer, [.. trimmed.Select(m => m.Key)]);
    }

    public async Task SetInfoAsync(Func<BackupChainInfoFile, BackupChainInfoFile> change)
    {
        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);
        await CommitInfoAsync(writer, change(Info));
    }

    // Goes by what the chain holds from here on, after something else has worked on it, as the trim of the library.
    public async Task RefreshAsync()
    {
        await using var reader = await target.OpenReaderAsync(Address, default);
        Info = (await BackupChainInfoReader.TryReadAsync(reader, Address, default)).ShouldNotBeNull().File;
        var keys = await reader.ListAsync(string.Empty, default).Select(o => o.Key).ToListAsync();

        _held.RemoveWhere(name => !keys.Exists(k => k.StartsWith(BackupChainLayout.GetGroupKey(this[name]) + "/", StringComparison.Ordinal)));

        foreach (long run in _manifests.Keys.Where(r => !keys.Contains(BackupChainLayout.GetManifestKey(r))).ToList())
            _manifests.Remove(run);
    }

    // Damage: objects that go without anything saying so, and a manifest, a plan or a chain.info with other content.
    public async Task LoseAsync(params string[] keys)
    {
        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);
        await DeleteAsync(writer, keys);
    }

    public async Task LoseGroupAsync(string name) => await LoseAsync([.. GetGroup(name).Select(e => KeyOf(name, e.Name))]);

    public async Task ReplaceAsync(string key, byte[] content)
    {
        await using var writer = await target.OpenWriterAsync(Address, BackupChainOpenMode.Existing, default);
        await writer.CommitAsync(key, BackupContent.FromBytes(content), BackupCondition.None, default);
    }

    // The bytes of the manifest of a run, for a test that damages them.
    public byte[] GetManifest(long run) => RestoreTestHarness.Write(_manifests[run].Header, _manifests[run].Lines, bytes: _manifests[run].BytesChange);

    // Every object of the chain, with its length and its tag.
    public async Task<string[]> GetSnapshotAsync()
    {
        await using var reader = await target.OpenReaderAsync(Address, default);
        var objects = new List<string>();

        await foreach (var listed in reader.ListAsync(string.Empty, default))
            objects.Add($"{await reader.TryGetInfoAsync(listed.Key, default)}");

        return [.. objects];
    }

    private static async Task DeleteAsync(BackupChainWriter writer, params string[] keys)
    {
        if (keys.Length > 0)
            (await writer.DeleteAsync(keys, default)).ShouldBeEmpty();

        await writer.FlushAsync(default);
    }

    private long GetBytes(string name) => GetGroup(name).Sum(e => Encoding.UTF8.GetByteCount(e.Text));

    private async Task PutGroupAsync(BackupChainWriter writer, string name)
    {
        foreach (var (entryName, text) in GetGroup(name))
            await writer.PutAsync(KeyOf(name, entryName), BackupContent.FromBytes(Encoding.UTF8.GetBytes(text)), default);

        _held.Add(name);
    }

    private async Task CommitManifestAsync(BackupChainWriter writer, ManifestHeader header, List<ManifestLine> lines, long bytesChange)
    {
        await writer.CommitAsync(
            BackupChainLayout.GetManifestKey(header.LastRun), BackupContent.FromBytes(RestoreTestHarness.Write(header, lines, bytes: bytesChange)), BackupCondition.None, default);

        _manifests[header.LastRun] = (header, lines, bytesChange);
    }

    private async Task DeleteManifestsAsync(BackupChainWriter writer, long[] runs)
    {
        await DeleteAsync(writer, [.. runs.Select(BackupChainLayout.GetManifestKey)]);

        foreach (long run in runs)
            _manifests.Remove(run);
    }

    private async Task CommitInfoAsync(BackupChainWriter writer, BackupChainInfoFile info)
    {
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(info.GetContent(Guid.NewGuid())), BackupCondition.None, default);
        Info = info;
    }
}
