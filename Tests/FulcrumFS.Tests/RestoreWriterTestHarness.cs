using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Journal;

namespace FulcrumFS;

// A chain on a target, an empty place to restore it to, and what a restore leaves there. The target is seen through an ObservedBackupTarget. Every restore
// checks that nothing was written to the chain and that the working files are gone.
internal sealed class RestoreWriterTestHarness : IAsyncDisposable
{
    private readonly BackupTargetTestHost _host;

    public RestoreWriterTestHarness(BackupTargetTestHost host, bool hasChecksums, BackupTargetContent content = BackupTargetContent.AllFiles)
    {
        _host = host;
        HasChecksums = hasChecksums;
        Target = new ObservedBackupTarget(host.GetTarget());
        Chain = new BackupTestChain(host.GetTarget(), content);
    }

    public bool HasChecksums { get; }

    // The longest file that the target gives a checksum for, if it gives any.
    public long MaxLengthWithChecksum { get; init; } = long.MaxValue;

    public ObservedBackupTarget Target { get; }

    public BackupTestChain Chain { get; }

    // The destination is the base directory. It is missing at first, and nothing is beside it.
    public RepoOwnerTestHarness Owners { get; private set; } = new(createDirectory: false);

    public IAbsoluteDirectoryPath Destination => Owners.BaseDirectory;

    public RepoLayout Layout => Owners.Layout;

    // Called at the points of a restore with the paths and names that go with them.
    public Action<RestoreStep, string?>? StepHook { get; set; }

    public RestoreEvaluatorOptions EvaluatorOptions { get; set; } = new();

    // The next restore goes to a place of its own.
    public void UseNewDestination()
    {
        Owners.Root.Delete(recursive: true);
        Owners = new RepoOwnerTestHarness(createDirectory: false);
    }

    public Task<RestoreResult> RestoreAsync(long firstRun, long lastRun, RestoreIdentity identity = RestoreIdentity.Replace)
    {
        return RestoreAsync(firstRun, RestoreEnd.AtRun(lastRun), identity);
    }

    public async Task<RestoreResult> RestoreAsync(
        long firstRun, RestoreEnd end, RestoreIdentity identity = RestoreIdentity.Replace, CancellationToken cancellationToken = default)
    {
        var writer = new RestoreWriter(Target, Chain.Address, firstRun, end, identity, Destination)
        {
            Time = Owners.Time,
            EvaluatorOptions = EvaluatorOptions,
            StepHook = (step, detail) =>
            {
                Layout.InfoFilePath.Exists.ShouldBe(step is RestoreStep.InfoFileMoved, step.ToString());
                StepHook?.Invoke(step, detail);
            },
        };

        try
        {
            return await Task.Run(() => writer.RunAsync(cancellationToken), CancellationToken.None);
        }
        finally
        {
            Target.WriteCount.ShouldBe(0);
            Owners.Root.GetChildEntries().Select(e => e.Name).Where(n => n != Destination.Name).ShouldBeEmpty();
        }
    }

    // A restore that fails leaves no repository, gives the chain up, and has not changed it.
    public async Task<TException> ShouldFailAsync<TException>(Func<Task> restore) where TException : Exception
    {
        string[] before = await Chain.GetSnapshotAsync();
        var exception = await Should.ThrowAsync<TException>(restore);

        ShouldBeNoRepository();
        (await Chain.GetSnapshotAsync()).ShouldBe(before);

        await using (await TryOpenWriterAsync())
        {
        }

        return exception;
    }

    public async Task<BackupTargetException> ShouldFailAsync(BackupTargetErrorKind kind, Func<Task> restore)
    {
        var exception = await ShouldFailAsync<BackupTargetException>(restore);
        exception.Kind.ShouldBe(kind, exception.Message);

        return exception;
    }

    public void ShouldBeNoRepository() => Layout.IsRepository.ShouldBeFalse();

    // Tries once to open a writer beside the restore.
    public ValueTask<BackupChainWriter> TryOpenWriterAsync() => _host.GetTarget().OpenWriterAsync(Chain.Address, BackupChainOpenMode.Existing, default);

    // Takes the lease away in the way of the target itself.
    public async Task TakeLeaseAwayAsync() => await _host.TakeLeaseAwayAsync(Chain.Address, Target.Writer);

    // The files that have a group in the destination.
    public List<string> RestoredFiles()
    {
        return
        [
            .. Directory.EnumerateDirectories(Layout.FilesDirectory.PathExport, "*", SearchOption.AllDirectories).Select(d => Path.GetFileName(d)!)
                .Where(n => n.Length is BackupText.IdLength).Select(n => Chain.NameOf(Guid.Parse(n))).Order(StringComparer.Ordinal),
        ];
    }

    // The files that a lost file lists, in its order. It is whole, and every line is a D line.
    public static List<Guid> ReadLostFile(IAbsoluteFilePath file)
    {
        using var content = JournalRecordContent.Read(file);
        var reader = content.CreateReader();

        reader.IsDamaged.ShouldBeFalse();
        reader.HasTornTail.ShouldBeFalse();

        var files = new List<Guid>();

        foreach (var line in reader)
        {
            line.ShouldBe(JournalLine.Delete(line.FileGuid));
            files.Add(line.FileGuid);
        }

        return files;
    }

    // The files that the lost files in the destination list, and the number of lines of each lost file.
    public (List<string> Files, List<int> Counts) IndeterminateFiles()
    {
        var files = new List<string>();
        var counts = new List<int>();

        foreach (var lostFile in Layout.Journal.LostDirectory.GetChildFiles())
        {
            JournalLostFileName.TryParse(lostFile.Name, out var name).ShouldBeTrue(lostFile.Name);
            name.Time.ShouldBe(DateTime.MinValue);
            name.IsReported.ShouldBeFalse();

            var listed = ReadLostFile(lostFile);
            files.AddRange(listed.Select(Chain.NameOf));
            counts.Add(listed.Count);
        }

        return ([.. files.Order(StringComparer.Ordinal)], [.. counts.OrderDescending()]);
    }

    // The group of a restored file is what the chain has, and nothing else.
    public void ShouldHaveGroup(string name)
    {
        Layout.GetGroupDirectory(Chain[name]).GetChildFiles().ToDictionary(f => f.Name, f => File.ReadAllText(f.PathExport))
            .ShouldBe(Chain.GetGroup(name).ToDictionary(e => e.Name, e => e.Text), ignoreOrder: true);
    }

    // The main files and variants of a file that the target gives no checksum for.
    private int CountWithoutChecksum(string name)
    {
        return Chain.GetGroup(name).Count(
            e => RepoGroupEntry.Parse(e.Name).Kind is RepoGroupEntryKind.Main or RepoGroupEntryKind.Data &&
                !(HasChecksums && e.Text.Length <= MaxLengthWithChecksum));
    }

    // What the destination holds, by the names of the files, and what the result says of it.
    public void ShouldHave(
        RestoreResult result, string[] live, string[] indeterminate, long leftOut, RestoreSizeCheck sizeCheck = RestoreSizeCheck.Passed)
    {
        string[] all = [.. live, .. indeterminate];
        RestoredFiles().ShouldBe(all.Order(StringComparer.Ordinal));
        IndeterminateFiles().Files.ShouldBe(indeterminate.Order(StringComparer.Ordinal));

        foreach (string name in all)
            ShouldHaveGroup(name);

        result.RestoredFiles.ShouldBe(all.Length);
        result.IndeterminateFiles.ShouldBe(indeterminate.Length);
        result.LeftOutFiles.ShouldBe(leftOut);
        result.RestoredBytes.ShouldBe(all.Sum(n => Chain.GetGroup(n).Sum(e => (long)Encoding.UTF8.GetByteCount(e.Text))));
        result.MissingFiles.ShouldBeEmpty();
        result.PossiblyMissingFiles.ShouldBeEmpty();
        result.FileProblems.ShouldBeEmpty();
        result.Gaps.ShouldBeEmpty();
        result.SizeCheck.ShouldBe(sizeCheck);
        result.MissingBytes.ShouldBe(0);
        result.FilesWithoutChecksum.ShouldBe(all.Sum(CountWithoutChecksum));

        var info = Layout.ReadInfoFile();
        info.RepositoryId.ShouldBe(result.RepositoryId);
        info.IsBackupChain.ShouldBeFalse();
        info.IsBackupPolicyAttached.ShouldBeFalse();
        info.Created.ShouldBe(Owners.Time.UtcNow.UtcDateTime);
    }

    public async ValueTask DisposeAsync()
    {
        Owners.Root.Delete(recursive: true);
        await _host.DisposeAsync();
    }
}
