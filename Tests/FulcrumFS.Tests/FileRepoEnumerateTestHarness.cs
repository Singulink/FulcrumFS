using FulcrumFS.Journal;

namespace FulcrumFS;

// A FileRepo for the tests of its enumeration, with the housekeeping harness over its owner for the transactions of every kind, the files of the
// journal and the hooks of the groups, and what an enumeration gave, by file. Transactions go through the journal or the internal transactions
// (repo.Transactions), never through the public BeginTransactionAsync.
internal sealed class FileRepoEnumerateTestHarness : IAsyncDisposable
{
    private FileRepoEnumerateTestHarness(RepoOwnerTestHarness owners, FileRepo repo)
    {
        Owners = owners;
        Repo = repo;
        Journal = RepoHousekeepingTestHarness.Over(owners, repo.Owner);
    }

    public RepoOwnerTestHarness Owners { get; }

    public FileRepo Repo { get; }

    // The journal side of the repository's owner. It is not disposed on its own: disposing the repository disposes the owner.
    public RepoHousekeepingTestHarness Journal { get; }

    // A new repository whose instance holds the lock, under the manual schedule, with the manual removal rule unless the test gives another.
    public static async Task<FileRepoEnumerateTestHarness> CreateAsync(
        DeletedFileRemoval? removalRule = null, Action<FileRepoOptions>? configure = null, RepoOwnerTestHarness? owners = null)
    {
        owners ??= new RepoOwnerTestHarness();
        var repo = await FileRepoTestHarness.CreateAsync(owners, removalRule, configure);

        return new FileRepoEnumerateTestHarness(owners, repo);
    }

    public ValueTask DisposeAsync() => Repo.DisposeAsync();

    // What a stop of the process and a start of another do: this instance is disposed, and a second one on the same directory opens the repository,
    // which starts a session.
    public async Task<FileRepoEnumerateTestHarness> RestartAsync(DeletedFileRemoval? removalRule = null, Action<FileRepoOptions>? configure = null)
    {
        await Repo.DisposeAsync();
        return await CreateAsync(removalRule, configure, Owners);
    }

    // Every entry of an enumeration, by file. An entry that is given twice fails the test.
    public static async Task<Dictionary<Guid, RepoFileEntry>> EnumerateAsync(IReadOnlyFileRepo repo, CancellationToken cancellationToken)
    {
        var entries = new Dictionary<Guid, RepoFileEntry>();

        await foreach (var entry in repo.EnumerateFilesAsync(cancellationToken))
            entries.Add(entry.FileId.Guid, entry);

        return entries;
    }

    // The flags of every entry of an enumeration, by file (see Flags).
    public async Task<Dictionary<Guid, string>> FlagsAsync(CancellationToken cancellationToken)
    {
        return (await EnumerateAsync(Repo, cancellationToken)).ToDictionary(e => e.Key, e => Flags(e.Value));
    }

    // The flags of the entries of the specified files, in order, with "absent" for a file that the enumeration did not give.
    public async Task<string[]> FlagsOfAsync(CancellationToken cancellationToken, params Guid[] files)
    {
        var flags = await FlagsAsync(cancellationToken);
        return [.. files.Select(f => flags.TryGetValue(f, out string? value) ? value : "absent")];
    }

    // The flags of an entry as letters: P for pending deletion, I for indeterminate, and "none" for neither.
    public static string Flags(RepoFileEntry entry)
    {
        string flags = (entry.IsPendingDeletion ? "P" : string.Empty) + (entry.IsIndeterminate ? "I" : string.Empty);
        return flags.Length is 0 ? "none" : flags;
    }

    // A committed deletion of a file of the repository, through the internal transactions, at the current time of the clock.
    public Task<FileId> CommitDeletionAsync() => FileRepoTestHarness.CommitDeletionAsync(Repo);

    // Writes the whole-file delete marker into the group of a file, as a removal that could not move the group does.
    public void WriteDeletedMarker(Guid fileGuid)
    {
        var marker = RepoLayout.GetDeletedMarker(Journal.Layout.GetGroupDirectory(fileGuid));
        File.WriteAllBytes(marker.PathExport, []);
    }

    public void DeleteDeletedMarker(Guid fileGuid)
    {
        var marker = RepoLayout.GetDeletedMarker(Journal.Layout.GetGroupDirectory(fileGuid));
        File.Delete(marker.PathExport);
    }

    // Calls the action, once, each time the reading of the flags of an enumeration has held runs off and before it reads anything.
    public void OnFlagsReading(Action action)
    {
        var previous = Repo.Owner.FileFlagsReadingHook;

        Repo.Owner.FileFlagsReadingHook = () =>
        {
            previous?.Invoke();
            action();
        };
    }

    // Holds the reading of the flags of an enumeration up, once runs are held off, until the returned gate is opened.
    public RepoOwnerTestHarness.Gate HoldFlagsReading()
    {
        var gate = new RepoOwnerTestHarness.Gate();
        OnFlagsReading(gate.Enter);

        return gate;
    }

    // The corruption that the repository raised, in order.
    public List<RepoCorruptionInfo> SubscribeCorruption()
    {
        var raised = new List<RepoCorruptionInfo>();
        Repo.CorruptionDetected += (_, info) => raised.Add(info);

        return raised;
    }

    // A file that a transaction of the journal is adding, and has not staged: its add is appended, and its group created.
    public async Task<(JournalTransaction Transaction, Guid File)> OpenAddAsync()
    {
        var tx = await Journal.OpenAsync(adds: 1);
        return (tx.Transaction, tx.Added[0]);
    }
}
