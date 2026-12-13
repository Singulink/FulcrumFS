using System.Text;
using FulcrumFS.Journal;

namespace FulcrumFS;

// A repository of format version 1 or 2, written as the library of that version leaves it (EarlierFormatRepoWriter), with entries in its cleanup
// directory as that format writes them, and what an upgrade made of it.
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
        Writer = new EarlierFormatRepoWriter(Owners.BaseDirectory, (int)formatVersion);

        Writer.CreateRepository();
    }

    public RepoOwnerTestHarness Owners { get; }

    public RepoFormatVersion FormatVersion { get; }

    public EarlierFormatRepoWriter Writer { get; }

    public IAbsoluteDirectoryPath BaseDirectory => Owners.BaseDirectory;

    public RepoLayout Layout => Owners.Layout;

    public IAbsoluteDirectoryPath CleanupDirectory => Writer.CleanupDirectory;

    public IAbsoluteDirectoryPath LeftoversDirectory => BaseDirectory.CombineDirectory(RepoUpgrade.LeftoversDirectoryName, PathOptions.None);

    public ExpectedState Expected { get; } = new();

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

    // As an instance of the earlier format leaves them

    // Files added and committed by an instance of the earlier format: each a group in the files directory with its main file, which an upgrade never
    // removes.
    public FileId[] AddFiles(int count)
    {
        byte[] content = File.ReadAllBytes(_sample.PathExport);
        var fileIds = new FileId[count];

        for (int i = 0; i < count; i++)
        {
            fileIds[i] = FileId.CreateSequential();
            Writer.WriteMainFile(fileIds[i], ".jpg", content);
            Expected.Files.Add(fileIds[i].Guid);
        }

        return fileIds;
    }

    // Files deleted in one committed transaction of an instance of the earlier format. The deletion is deferred, so the groups stay, and its record is
    // what the cleanup directory keeps: a committed journal on format version 2 and a delete marker for each file on format version 1.
    public void DeleteFiles(params FileId[] fileIds)
    {
        Writer.CommitDeletions(fileIds);

        foreach (var fileId in fileIds)
            Expected.Waiting.Add(fileId.Guid);
    }

    // Written as the earlier format writes them

    // The indeterminate marker of a file whose deletion a transaction left pending.
    public string WriteIndeterminateMarker(out Guid file)
    {
        var fileId = FileId.CreateSequential();
        file = fileId.Guid;
        Expected.Lost.Add(file);

        return Writer.WritePendingDeleteMarker(fileId);
    }

    public string WriteDeleteMarker(out Guid file)
    {
        var fileId = FileId.CreateSequential();
        file = fileId.Guid;
        Expected.Waiting.Add(file);

        return Writer.WriteDeleteMarker(fileId);
    }

    // The hint of a variant retirement, which becomes the touch of the variant.
    public string WriteVariantHint(string variantId = "thumb")
    {
        var fileId = FileId.CreateSequential();
        Expected.Touches.Add(TouchMarker.ForVariant(fileId.Guid, variantId).ToString());

        return Writer.WriteVariantHint(fileId, variantId);
    }

    public string WriteStagedJournal(int files = 3) => Writer.WriteStagedJournal(NewFiles(files, Expected.Lost));

    public string WriteCommittedJournal(int files = 3) => Writer.WriteCommittedJournal(NewFiles(files, Expected.Waiting));

    // A staged journal that a crash cut short while it was written: it was never staged, and nothing replaces it.
    public string WriteTornStagedJournal() => Writer.WriteTornStagedJournal(NewFiles(3, null));

    // A committed journal whose checksum does not match its lines: damage. Each of its lines is well formed, and each becomes a line of a lost file.
    // The journal is set aside as it is.
    public string WriteDamagedJournal(int files = 2)
    {
        string name = Writer.WriteDamagedCommittedJournal(NewFiles(files, Expected.Lost));
        Expected.SetAside.Add(name, File.ReadAllBytes(GetEntry(name).PathExport));

        return name;
    }

    // The lock file of a cleaner of format version 2 that a crash left behind, which only a cleaner on Unix can leave.
    public string WriteCleanupLock() => Writer.WriteCleanupLock();

    // An entry that the earlier format would not act on, and that the upgrade sets aside as it is.
    public string WriteUnrecognized(string name, string content = "")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        Expected.SetAside.Add(name, bytes);

        return WriteEntry(name, bytes);
    }

    // A directory that the earlier format would not act on, which the upgrade sets aside whole, with what it holds.
    public string CreateUnrecognizedDirectory(string name, params string[] files)
    {
        Expected.SetAside.Add(name, null);

        var directory = CleanupDirectory.CombineDirectory(name, PathOptions.None);
        directory.Create();

        foreach (string file in files)
            File.WriteAllText(directory.CombineFile(file, PathOptions.None).PathExport, file);

        return name;
    }

    public string WriteEntry(string name, byte[]? content = null) => Writer.WriteEntry(name, content);

    public IAbsoluteFilePath GetEntry(string name) => Writer.GetEntry(name);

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

    // The names of the entries of the leftovers directory, or null if there is none.
    public List<string>? Leftovers() => LeftoversDirectory.Exists ? [.. LeftoversDirectory.GetChildEntries().Select(e => e.Name)] : null;

    // The number of lines of the lost files, a file listed twice counted twice.
    public int LostLineCount() => LostFiles().Sum(f => ReadRecord(f).Count);

    public InfoFile ReadInfo() => InfoFile.Read(BaseDirectory).File.ShouldNotBeNull();

    // Every file of the repository by its path and its length, and the text of the info file, but for the lock file, which an owner creates when it
    // first takes the lock and an instance of format version 2 holds without sharing while it runs (EarlierFormatLibrary.HoldLockFile).
    public string Snapshot()
    {
        var lines = Directory.EnumerateFileSystemEntries(BaseDirectory.PathExport, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != FileRepoPaths.RepoLockFileName)
            .Select(p => Path.GetRelativePath(BaseDirectory.PathExport, p) + (File.Exists(p) ? ":" + new FileInfo(p).Length : "/"))
            .Order(StringComparer.Ordinal);

        return string.Join("\n", lines) + "\n--\n" + File.ReadAllText(Layout.InfoFilePath.PathExport);
    }

    // The end state of a complete upgrade: what the entries call for, no cleanup directory, and what the upgrade does not convert set aside as it
    // was.
    public void ShouldBeUpgraded()
    {
        LostLines().ShouldBe(Expected.Lost, ignoreOrder: true);
        WaitingLines().ShouldBe(Expected.Waiting, ignoreOrder: true);
        Touches().ShouldBe(Expected.Touches, ignoreOrder: true);
        CleanupEntries().ShouldBeNull();

        if (Expected.SetAside.Count is 0)
        {
            Leftovers().ShouldBeNull();
        }
        else
        {
            Leftovers().ShouldBe(Expected.SetAside.Keys, ignoreOrder: true);

            foreach (var (name, content) in Expected.SetAside)
            {
                if (content is null)
                    LeftoversDirectory.CombineDirectory(name, PathOptions.None).Exists.ShouldBeTrue(name);
                else
                    File.ReadAllBytes(LeftoversDirectory.CombineFile(name, PathOptions.None).PathExport).ShouldBe(content, name);
            }
        }

        var info = ReadInfo();
        info.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        (info.IsUpgrading, info.IsDetaching).ShouldBe((false, false));

        Layout.RetainedDirectory.Exists.ShouldBeTrue();

        // The upgrade removes no group.
        Expected.Files.ShouldAllBe(file => Layout.GetGroupDirectory(file).Exists);
    }

    // A library of format version 1 or 2 opens the repository neither with full access nor read-only, and does not clean it, by the versions of its info
    // file (see EarlierFormatLibrary).
    public void ShouldRefuseVersion2()
    {
        byte[] info = File.ReadAllBytes(Layout.InfoFilePath.PathExport);

        EarlierFormatLibrary.GetAccess(info, libraryVersion: 2).ShouldBe(new EarlierFormatLibrary.Access(false, false, false));
        EarlierFormatLibrary.GetAccess(info, libraryVersion: 1).ShouldBe(new EarlierFormatLibrary.Access(false, false, false));
    }

    // The info file still lets a library of the earlier format open the repository with full access, read-only where that format has it, and clean it
    // (see EarlierFormatLibrary), and the files directory and the cleanup directory, which that library requires (FileRepo.VerifyRepoStructure), are there.
    public void ShouldOpenWithTheEarlierFormat()
    {
        byte[] info = File.ReadAllBytes(Layout.InfoFilePath.PathExport);
        var access = EarlierFormatLibrary.GetAccess(info, libraryVersion: (int)FormatVersion);

        access.ShouldBe(new EarlierFormatLibrary.Access(FullAccess: true, ReadOnly: FormatVersion is RepoFormatVersion.Version2, Clean: true));

        if (FormatVersion is RepoFormatVersion.Version1)
            EarlierFormatLibrary.GetAccess(info, libraryVersion: 2).ShouldBe(new EarlierFormatLibrary.Access(true, true, true));

        Writer.FilesDirectory.Exists.ShouldBeTrue();
        Writer.CleanupDirectory.Exists.ShouldBeTrue();
    }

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

        // The entries that the upgrade sets aside, by their names, with the content of each file and null for a directory.
        public Dictionary<string, byte[]?> SetAside { get; } = new(StringComparer.Ordinal);

        // The groups in the files directory, which stay.
        public HashSet<Guid> Files { get; } = [];
    }
}
