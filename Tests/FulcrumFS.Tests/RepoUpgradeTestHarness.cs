using FulcrumFS.Journal;

namespace FulcrumFS;

// A repository of format version 1 or 2, made with the FileRepo of that version, with entries in its cleanup directory as that format writes them, and
// what an upgrade made of it.
//
// Every entry that the harness puts in the cleanup directory is noted with what the table of the plan's section 12 makes of it, in Expected, so that a
// test checks the end state of an upgrade against what the entries call for, whatever took the upgrade there: a single open, or opens that stopped part
// way and opens that carried on.
internal sealed class RepoUpgradeTestHarness
{
    private static readonly IAbsoluteFilePath _sample = DirectoryPath.GetAppBase().CombineDirectory("SampleFiles").CombineFile("sample.jpg");

    public RepoUpgradeTestHarness(RepoFormatVersion formatVersion = RepoFormatVersion.Version2)
    {
        Owners = new RepoOwnerTestHarness(createDirectory: false);
        FormatVersion = formatVersion;

        using var repo = NewFileRepo();

        repo.EnsureCreated();
        repo.FormatVersion.ShouldBe(formatVersion);
    }

    public RepoOwnerTestHarness Owners { get; }

    public RepoFormatVersion FormatVersion { get; }

    public IAbsoluteDirectoryPath BaseDirectory => Owners.BaseDirectory;

    public RepoLayout Layout => Owners.Layout;

    public IAbsoluteDirectoryPath CleanupDirectory => BaseDirectory.CombineDirectory(FileRepoPaths.CleanupDirectoryName, PathOptions.None);

    public ExpectedState Expected { get; } = new();

    // An instance of the earlier format on the repository. Deletions are deferred, so that a commit leaves its delete record in the cleanup directory.
    public FileRepo NewFileRepo(bool readOnly = false)
    {
        return new FileRepo(BaseDirectory, FormatVersion, o =>
        {
            o.DeleteMode = DeleteMode.DeferredUntilClean;
            o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(60);
            o.ReadOnly = readOnly;
        });
    }

    public RepoOwner NewOwner(bool allowUpgrade = true, TimeSpan? accessWait = null) => Owners.NewOwner(accessWait: accessWait, allowUpgrade: allowUpgrade);

    // Opens an owner that may upgrade, and returns it with what its session start handed on, the upgrade among it, and the reports of files that came
    // before it.
    public async Task<(RepoOwner Owner, RepoSessionStart Start, List<RepoOwnerNotice> Reports)> OpenAsync(bool allowUpgrade = true)
    {
        var owner = NewOwner(allowUpgrade);
        await owner.OpenAsync(create: false);

        var (start, reports) = TakeSessionStart(owner);
        return (owner, start, reports);
    }

    // Opens an owner, which upgrades the repository or carries the upgrade on, and gives it up again, and returns what the upgrade did.
    public async Task<RepoUpgradeResult?> UpgradeAsync(bool allowUpgrade = true)
    {
        var (owner, start, _) = await OpenAsync(allowUpgrade);
        await owner.DisposeAsync();

        return start.Upgrade;
    }

    // The session start that the owner queued last, and the reports of files that were queued with it.
    public static (RepoSessionStart Start, List<RepoOwnerNotice> Reports) TakeSessionStart(RepoOwner owner)
    {
        var notices = RepoOwnerTestHarness.DrainNotices(owner);
        var start = notices.Select(n => n.SessionStart).OfType<RepoSessionStart>().Last();

        return (start, [.. notices.Where(n => n.SessionStart is null)]);
    }

    // Through an instance of the earlier format

    // Files added and committed by an instance of the earlier format: each a group in the files directory, which an upgrade never removes.
    public async Task<FileId[]> AddFilesAsync(int count)
    {
        var fileIds = new FileId[count];
        using var repo = NewFileRepo();

        await using (var txn = await repo.BeginTransactionAsync())
        {
            for (int i = 0; i < count; i++)
            {
                await using var source = File.OpenRead(_sample.PathExport);
                fileIds[i] = (await txn.AddAsync(source, ".jpg", leaveOpen: true, FileProcessingPipeline.Empty)).FileId;
            }

            await txn.CommitAsync();
        }

        foreach (var fileId in fileIds)
            Expected.Files.Add(fileId.Guid);

        return fileIds;
    }

    // Deletes files in one committed transaction of an instance of the earlier format. The deletion is deferred, so the groups stay, and its record is
    // what the cleanup directory keeps: a committed journal on format version 2 and a delete marker for each file on format version 1.
    public async Task DeleteFilesAsync(params FileId[] fileIds)
    {
        using var repo = NewFileRepo();

        await using (var txn = await repo.BeginTransactionAsync())
        {
            foreach (var fileId in fileIds)
                await txn.DeleteAsync(fileId);

            await txn.CommitAsync();
        }

        foreach (var fileId in fileIds)
            Expected.Waiting.Add(fileId.Guid);
    }

    // Written as the earlier format writes them

    public string WriteIndeterminateMarker(out Guid file)
    {
        file = NewFile();
        Expected.Lost.Add(file);

        return WriteEntry(file.ToString("D") + FileRepoPaths.IndeterminateMarkerExtension);
    }

    public string WriteDeleteMarker(out Guid file)
    {
        file = NewFile();
        Expected.Waiting.Add(file);

        return WriteEntry(file.ToString("D") + FileRepoPaths.DeleteMarkerExtension);
    }

    // The hint of a variant retirement, which becomes the touch of the variant.
    public string WriteVariantHint(string variantId = "thumb")
    {
        var fileId = FileId.CreateSequential();
        Expected.Touches.Add(TouchMarker.ForVariant(fileId.Guid, variantId).ToString());

        return WriteEntry(RepoFileSystem.GetFileIdAndVariantString(fileId, variantId) + FileRepoPaths.DeleteMarkerExtension);
    }

    public string WriteStagedJournal(int files = 3) => WriteJournal(FileRepoPaths.StagedJournalExtension, NewFiles(files, Expected.Lost));

    public string WriteCommittedJournal(int files = 3) => WriteJournal(FileRepoPaths.CommittedJournalExtension, NewFiles(files, Expected.Waiting));

    // A staged journal that a crash cut short while it was written: it was never staged, and nothing replaces it.
    public string WriteTornStagedJournal()
    {
        byte[] content = RepoFileSystem.FormatJournal([.. NewFiles(3, null)]);
        return WriteEntry(Guid.NewGuid().ToString("D") + FileRepoPaths.StagedJournalExtension, content[..^5]);
    }

    // A committed journal whose checksum does not match its lines: damage. Each of its lines is well formed, and each becomes a line of a lost file.
    public string WriteDamagedJournal(int files = 2)
    {
        byte[] content = RepoFileSystem.FormatJournal([.. NewFiles(files, Expected.Lost)]);

        // The last hex digit of the checksum, before the final line feed.
        content[^2] = content[^2] == (byte)'0' ? (byte)'1' : (byte)'0';

        return WriteEntry(Guid.NewGuid().ToString("D") + FileRepoPaths.CommittedJournalExtension, content);
    }

    // The lock file of a cleaner of format version 2 that a crash left behind, which only a cleaner on Unix can leave.
    public string WriteCleanupLock() => WriteEntry(FileRepoPaths.CleanupLockFileName);

    // An entry that the earlier format would not act on, and that the upgrade leaves where it is.
    public string WriteUnrecognized(string name)
    {
        Expected.Unrecognized.Add(name);
        return WriteEntry(name);
    }

    public string CreateUnrecognizedDirectory(string name)
    {
        Expected.Unrecognized.Add(name);
        CleanupDirectory.CombineDirectory(name, PathOptions.None).Create();

        return name;
    }

    public string WriteEntry(string name, byte[]? content = null)
    {
        File.WriteAllBytes(CleanupDirectory.CombineFile(name, PathOptions.None).PathExport, content ?? []);
        return name;
    }

    public IAbsoluteFilePath GetEntry(string name) => CleanupDirectory.CombineFile(name, PathOptions.None);

    // What is on disk

    // The files of the lines of the lost files, without regard to which file holds them or how often. Every line is a D line, and every file holds at
    // most a thousand.
    public List<Guid> LostLines() => ReadRecords(Layout.Journal.LostDirectory.Exists ? Layout.Journal.LostDirectory.GetChildFiles() : []);

    public List<Guid> WaitingLines()
    {
        var waiting = Layout.Journal.WaitingDirectory;
        return ReadRecords(waiting.Exists ? waiting.GetChildDirectories().SelectMany(d => d.GetChildFiles()) : []);
    }

    // The number of lines of each lost file, or of each waiting file.
    public static List<int> LineCounts(IEnumerable<IAbsoluteFilePath> records) => [.. records.Select(r => ReadRecord(r).Count)];

    public List<IAbsoluteFilePath> LostFiles() => [.. Layout.Journal.LostDirectory.GetChildFiles()];

    public List<IAbsoluteFilePath> WaitingFiles() => [.. Layout.Journal.WaitingDirectory.GetChildDirectories().SelectMany(d => d.GetChildFiles())];

    public List<string> Touches()
    {
        if (!Layout.Touched.Directory.Exists)
            return [];

        var markers = new List<TouchMarker>();
        Layout.Touched.List(markers).ShouldBe(0);

        return [.. markers.Select(m => m.ToString())];
    }

    // The names of the entries of the cleanup directory, or null if it is gone.
    public List<string>? CleanupEntries() => CleanupDirectory.Exists ? [.. CleanupDirectory.GetChildEntries().Select(e => e.Name)] : null;

    public InfoFile ReadInfo() => InfoFile.Read(BaseDirectory).File.ShouldNotBeNull();

    // Every file of the repository by its path and its length, and the text of the info file, but for the lock file, which an owner creates when it
    // first takes the lock and an instance of format version 2 holds without sharing while it runs.
    public string Snapshot()
    {
        var lines = Directory.EnumerateFileSystemEntries(BaseDirectory.PathExport, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != FileRepoPaths.RepoLockFileName)
            .Select(p => Path.GetRelativePath(BaseDirectory.PathExport, p) + (File.Exists(p) ? ":" + new FileInfo(p).Length : "/"))
            .Order(StringComparer.Ordinal);

        return string.Join("\n", lines) + "\n--\n" + File.ReadAllText(Layout.InfoFilePath.PathExport);
    }

    // The end state of a complete upgrade: what the entries call for, and nothing of the earlier format left but what it would not act on.
    public void ShouldBeUpgraded()
    {
        LostLines().ShouldBe(Expected.Lost, ignoreOrder: true);
        WaitingLines().ShouldBe(Expected.Waiting, ignoreOrder: true);
        Touches().ShouldBe(Expected.Touches, ignoreOrder: true);

        if (Expected.Unrecognized.Count is 0)
            CleanupEntries().ShouldBeNull();
        else
            CleanupEntries().ShouldBe(Expected.Unrecognized, ignoreOrder: true);

        var info = ReadInfo();
        info.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        (info.IsUpgrading, info.IsDetaching).ShouldBe((false, false));

        Layout.RetainedDirectory.Exists.ShouldBeTrue();

        // The upgrade removes no group.
        Expected.Files.ShouldAllBe(file => Layout.GetGroupDirectory(file).Exists);
    }

    // A library of format version 2 opens the repository neither with full access nor read-only.
    public void ShouldRefuseVersion2()
    {
        using (var repo = NewFileRepo())
            Should.Throw<NotSupportedException>(repo.EnsureCreated);

        using (var reader = NewFileRepo(readOnly: true))
            Should.Throw<NotSupportedException>(reader.EnsureInitialized);
    }

    private static Guid NewFile() => FileId.CreateSequential().Guid;

    // New file IDs, each noted in a set of the expected state unless it is null.
    private static FileId[] NewFiles(int count, HashSet<Guid>? expected)
    {
        var fileIds = new FileId[count];

        for (int i = 0; i < count; i++)
        {
            fileIds[i] = FileId.CreateSequential();
            expected?.Add(fileIds[i].Guid);
        }

        return fileIds;
    }

    private string WriteJournal(string extension, FileId[] fileIds)
    {
        return WriteEntry(Guid.NewGuid().ToString("D") + extension, RepoFileSystem.FormatJournal(fileIds));
    }

    private static List<Guid> ReadRecords(IEnumerable<IAbsoluteFilePath> records)
    {
        var files = new List<Guid>();

        foreach (var record in records)
        {
            var lines = ReadRecord(record);

            lines.Count.ShouldBeInRange(1, RepoUpgrade.MaxLinesPerFile);
            lines.ShouldAllBe(l => l.Kind == JournalLineKind.Delete);

            files.AddRange(lines.Select(l => l.FileGuid));
        }

        return [.. files.Distinct()];
    }

    private static List<JournalLine> ReadRecord(IAbsoluteFilePath file)
    {
        using var content = JournalRecordContent.Read(file);
        var reader = content.CreateReader();

        reader.IsDamaged.ShouldBeFalse();
        reader.HasTornTail.ShouldBeFalse();

        var lines = new List<JournalLine>();

        foreach (var line in reader)
            lines.Add(line);

        return lines;
    }

    // What the entries call for.
    internal sealed class ExpectedState
    {
        // The files whose lines a lost file holds.
        public HashSet<Guid> Lost { get; } = [];

        // The files whose lines a waiting file holds.
        public HashSet<Guid> Waiting { get; } = [];

        // The names of the touches.
        public HashSet<string> Touches { get; } = new(StringComparer.Ordinal);

        // The names of the entries that the upgrade leaves in the cleanup directory.
        public HashSet<string> Unrecognized { get; } = new(StringComparer.Ordinal);

        // The groups in the files directory, which stay.
        public HashSet<Guid> Files { get; } = [];
    }
}
