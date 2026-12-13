using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FulcrumFS;

// The tests of the upgrade build their repositories of format version 1 and 2 with EarlierFormatRepoWriter, and take what a library of those versions does
// with a repository from EarlierFormatLibrary, without running that library. These tests check both against the library of format version 2 for as long as
// it exists: what the writer writes against what the library leaves for the same content, and the rule of EarlierFormatLibrary against whether the library
// opens and cleans a repository. They are the only tests of the upgrade that run that library, and they are deleted with the code of format version 2.
[PrefixTestClass]
public sealed partial class EarlierFormatRepoWriterEquivalenceTests
{
    private const string Extension = ".jpg";

    private static readonly byte[] _variantContent = [1, 2, 3, 4, 5];

    public required TestContext TestContext { get; set; }

    // The same content, built once through the library and once through the writer with the IDs and the creation time that the library chose, gives the
    // same tree: the same directories and files, the same content in each, apart from the times in the log entries of markers, and the same files held
    // open, each one readable or not and writable or not as the library's hold leaves it. What a hold lets another open delete or rename is not compared.
    // The content is every kind of entry that the library can be made to leave without a crash in the middle of a write: groups with variants, an
    // alias of the main file and one of a variant, a retired variant, a retirement stopped after its rebase marker, deletions committed in a deferred
    // delete mode, a staged transaction whose commit stopped before it began, and transactions still open with their adds and deletions pending.
    [TestMethod]
    [DataRow(RepoFormatVersion.Version1, true)]
    [DataRow(RepoFormatVersion.Version2, true)]
    [DataRow(RepoFormatVersion.Version2, false)]
    public async Task Write_SameContentAsTheLibrary_GivesTheSameTree(RepoFormatVersion formatVersion, bool logToMarkers)
    {
        var root = new RepoOwnerTestHarness(createDirectory: false).Root;
        var libraryDirectory = root.CombineDirectory("library", PathOptions.None);
        var writerDirectory = root.CombineDirectory("writer", PathOptions.None);

        var (content, repo, open) = await BuildWithTheLibraryAsync(libraryDirectory, formatVersion, logToMarkers);
        var holds = WriteWithTheWriter(writerDirectory, (int)formatVersion, logToMarkers, content);

        try
        {
            var writerTree = ReadTree(writerDirectory);
            var libraryTree = ReadTree(libraryDirectory);

            // Something outside the test that opens a file for a moment makes that file look held: trees that differ are read again a few times.
            for (int attempt = 0; attempt < 10 && !writerTree.SequenceEqual(libraryTree); attempt++)
            {
                await Task.Delay(200, TestContext.CancellationToken);

                writerTree = ReadTree(writerDirectory);
                libraryTree = ReadTree(libraryDirectory);
            }

            writerTree.ShouldBe(libraryTree);
        }
        finally
        {
            foreach (var hold in holds)
                hold.Dispose();

            for (int i = open.Count - 1; i >= 0; i--)
                await open[i].DisposeAsync();

            repo.Dispose();
        }
    }

    // The info file that the writer gives a repository of format version 1 or 2: the library opens it as the rule says.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task GetAccess_InfoFileOfTheWriter_MatchesTheLibrary(int formatVersion)
    {
        string text = EarlierFormatRepoWriter.GetInfoFileText(formatVersion, DateTime.UtcNow);
        await ShouldMatchTheLibraryAsync(Encoding.UTF8.GetBytes(text));
    }

    // The info file of format version 3 that an upgrade writes first, with its flag set, and the one that it ends with: the rule refuses both, and so does
    // the library.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GetAccess_InfoFileOfTheUpgrade_MatchesTheLibrary(bool upgrading)
    {
        var writer = new EarlierFormatRepoWriter(new RepoOwnerTestHarness(createDirectory: false).BaseDirectory, formatVersion: 2);
        writer.CreateRepository();

        var info = InfoFile.Read(writer.BaseDirectory).File.ShouldNotBeNull().StartUpgrade();
        info.WithUpgrading(upgrading).Write(writer.BaseDirectory);

        byte[] content = File.ReadAllBytes(writer.InfoFile.PathExport);

        EarlierFormatLibrary.GetAccess(content, libraryVersion: 2).ShouldBe(new EarlierFormatLibrary.Access(false, false, false));
        await ShouldMatchTheLibraryAsync(content);
    }

    // Info files that test each part of the rule: the versions and their defaults, lines that are skipped, a key given twice, and values that make the file
    // malformed.
    [TestMethod]
    [DataRow("version=3\nread-compat-version=2\nclean-compat-version=2\n")]
    [DataRow("version=2\nread-compat-version=3\n")]
    [DataRow("version=3\nclean-compat-version=2\n")]
    [DataRow("version=2\r\nread-compat-version=3\r\nclean-compat-version=3\r\n")]
    [DataRow("# version=3\n\nversion\n=3\n  version  =  3  \nversion=1\n")]
    [DataRow("Version=1\nversion=3\n")]
    [DataRow("version=two\n")]
    [DataRow("created=2026-01-01T00:00:00.0000000Z\n")]
    [DataRow("version=2\nclean-compat-version=\n")]
    [DataRow("version=2\nread-compat-version=x\n")]
    public async Task GetAccess_InfoFile_MatchesTheLibrary(string text)
    {
        await ShouldMatchTheLibraryAsync(Encoding.UTF8.GetBytes(text));
    }

    // Runs the library of format version 2 on a repository with the info file given: whether it opens it with full access and read-only, and whether it
    // cleans it, is what the rule says, or it refuses all three as malformed where the rule finds the file malformed.
    private async Task ShouldMatchTheLibraryAsync(byte[] infoFile)
    {
        var writer = new EarlierFormatRepoWriter(new RepoOwnerTestHarness(createDirectory: false).BaseDirectory, formatVersion: 2);
        writer.CreateRepository();
        File.WriteAllBytes(writer.InfoFile.PathExport, infoFile);

        EarlierFormatLibrary.Access expected;

        try
        {
            expected = EarlierFormatLibrary.GetAccess(infoFile, libraryVersion: 2);
        }
        catch (InvalidDataException)
        {
            Should.Throw<InvalidDataException>(() => Opens(readOnly: false));
            Should.Throw<InvalidDataException>(() => Opens(readOnly: true));
            await Should.ThrowAsync<InvalidDataException>(CleansAsync);

            return;
        }

        new EarlierFormatLibrary.Access(Opens(readOnly: false), Opens(readOnly: true), await CleansAsync()).ShouldBe(expected);

        // The library opens with format version 1 as its minimum, so that it does not upgrade a repository of format version 1 that it opens.
        bool Opens(bool readOnly)
        {
            using var repo = new LegacyFileRepo(writer.BaseDirectory, RepoFormatVersion.Version1, o => o.ReadOnly = readOnly);

            try
            {
                repo.EnsureInitialized();
                return true;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        async Task<bool> CleansAsync()
        {
            try
            {
                await new FileRepoCleaner(writer.BaseDirectory).CleanAsync(TimeSpan.Zero, TestContext.CancellationToken);
                return true;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }
    }

    // The content, built through the library: the steps below, with the IDs it chose and the time it created the repository at. It returns the instance
    // and the transactions it leaves open, in the order it began them.
    private async Task<(Content Content, LegacyFileRepo Repo, List<IAsyncDisposable> Open)> BuildWithTheLibraryAsync(
        IAbsoluteDirectoryPath baseDirectory, RepoFormatVersion formatVersion, bool logToMarkers)
    {
        var cancellationToken = TestContext.CancellationToken;
        var cleanupDirectory = baseDirectory.CombineDirectory(CleanupDirectoryFormat.DirectoryName, PathOptions.None);
        var open = new List<IAsyncDisposable>();
        var mainFiles = new List<(FileId FileId, byte[] Content)>();

        baseDirectory.Create();

        var repo = new LegacyFileRepo(baseDirectory, formatVersion, o =>
        {
            o.DeleteMode = DeleteMode.DeferredUntilClean;
            o.MarkerFileLogging = logToMarkers ? RepoLoggingMode.HumanReadable : RepoLoggingMode.None;
            o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(60);
        });

        repo.EnsureCreated();

        // The files that the steps below give variants and delete, added and committed in one transaction.
        var files = new FileId[11];

        await using (var txn = await repo.BeginTransactionAsync())
        {
            for (int i = 0; i < files.Length; i++)
                files[i] = await AddAsync(txn.AddAsync);

            await txn.CommitAsync(cancellationToken);
        }

        // Variants: a data file of its own and an alias of the main file, and a data file with an alias of it.
        await repo.AddVariantAsync(files[1], "small", VariantPipelines.RealData(_variantContent), cancellationToken);
        await repo.AddVariantAsync(files[1], "copy", VariantPipelines.Alias(), cancellationToken);
        await repo.AddVariantAsync(files[2], "a", VariantPipelines.RealData(_variantContent).WithVariant("b", VariantPipelines.Alias()), cancellationToken);

        // A variant retired, and the retirement of one with an alias of it stopped once it has pinned the alias that it promotes.
        await repo.DeleteVariantsAsync(files[1], "small");

        repo.DebugStepHook = step =>
        {
            if (step is DebugStep.RebaseMarkerWritten)
                throw new SimulatedStopException();
        };

        await Should.ThrowAsync<SimulatedStopException>(async () => await repo.DeleteVariantsAsync(files[2], "a"));
        repo.DebugStepHook = null;

        // Deletions committed: two in one transaction, which format version 2 records in a committed journal, and one alone.
        var before = GetEntryNames(cleanupDirectory);

        await using (var txn = await repo.BeginTransactionAsync())
        {
            await txn.DeleteAsync(files[3], cancellationToken);
            await txn.DeleteAsync(files[4], cancellationToken);
            await txn.CommitAsync(cancellationToken);
        }

        var committedJournalId = GetNewJournalId(cleanupDirectory, before, CleanupDirectoryFormat.CommittedJournalExtension);

        await using (var txn = await repo.BeginTransactionAsync())
        {
            await txn.DeleteAsync(files[5], cancellationToken);
            await txn.CommitAsync(cancellationToken);
        }

        // A staged transaction whose commit stopped before it began, as when the process ended after staging, and which was then disposed.
        before = GetEntryNames(cleanupDirectory);
        FileId abandonedAdd;

        await using (var staged = await repo.BeginStagedTransactionAsync())
        {
            abandonedAdd = await AddAsync(staged.AddAsync);
            await staged.DeleteAsync(files[6], cancellationToken);
            await staged.DeleteAsync(files[7], cancellationToken);

            var stage = await staged.StageAsync(cancellationToken);

            repo.DebugStepHook = step =>
            {
                if (step is DebugStep.StagedCommitStarted)
                    throw new SimulatedStopException();
            };

            await Should.ThrowAsync<SimulatedStopException>(() => stage.CommitAsync(cancellationToken));
            repo.DebugStepHook = null;
        }

        var abandonedJournalId = GetNewJournalId(cleanupDirectory, before, CleanupDirectoryFormat.StagedJournalExtension);

        // A staged transaction, staged and still open.
        before = GetEntryNames(cleanupDirectory);

        var openStaged = await repo.BeginStagedTransactionAsync();
        open.Add(openStaged);

        var openStagedAdd = await AddAsync(openStaged.AddAsync);
        await openStaged.DeleteAsync(files[8], cancellationToken);
        await openStaged.DeleteAsync(files[9], cancellationToken);
        await openStaged.StageAsync(cancellationToken);

        var openJournalId = GetNewJournalId(cleanupDirectory, before, CleanupDirectoryFormat.StagedJournalExtension);

        // Two ordinary transactions still open, which both delete one file, and the second of which adds one.
        var first = await repo.BeginTransactionAsync();
        open.Add(first);
        await first.DeleteAsync(files[10], cancellationToken);

        var second = await repo.BeginTransactionAsync();
        open.Add(second);
        await second.DeleteAsync(files[10], cancellationToken);
        var pendingAdd = await AddAsync(second.AddAsync);

        var created = DateTime.Parse(ReadInfoValue(baseDirectory, "created"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        var content = new Content(created, mainFiles, files, committedJournalId, abandonedAdd, abandonedJournalId, openStagedAdd, openJournalId, pendingAdd);
        return (content, repo, open);

        async Task<FileId> AddAsync(Func<Stream, string, bool, IFileProcessingPipelineSelector, CancellationToken, TaskWithProgress<RepoFileGroupInfo>> add)
        {
            byte[] mainContent = Encoding.UTF8.GetBytes("main file " + mainFiles.Count.ToString(CultureInfo.InvariantCulture));
            var group = await add(new MemoryStream(mainContent), Extension, false, FileProcessingPipeline.Empty, cancellationToken);

            mainFiles.Add((group.FileId, mainContent));
            return group.FileId;
        }
    }

    // The same content, written by the writer, with what the library holds open held the way the library holds it.
    private static List<IDisposable> WriteWithTheWriter(IAbsoluteDirectoryPath baseDirectory, int formatVersion, bool logToMarkers, Content content)
    {
        var writer = new EarlierFormatRepoWriter(baseDirectory, formatVersion) { LogToMarkers = logToMarkers };
        var files = content.Files;
        var holds = new List<IDisposable>();

        writer.CreateRepository(content.Created);

        foreach (var (fileId, mainContent) in content.MainFiles)
            writer.WriteMainFile(fileId, Extension, mainContent);

        writer.WriteVariant(files[1], "small", Extension, _variantContent);
        writer.WriteAlias(files[1], "copy", null, Extension);
        writer.WriteVariant(files[2], "a", Extension, _variantContent);
        writer.WriteAlias(files[2], "b", "a", Extension);

        writer.WriteVariantHint(files[1], "small");
        writer.WriteRetiredVariantMarker(files[1], "small");

        writer.WriteVariantHint(files[2], "a");
        writer.WriteRetiredVariantMarker(files[2], "a");
        writer.WriteRebaseMarker(files[2], "a", "b");

        writer.CommitDeletions([files[3], files[4]], content.CommittedJournalId);
        writer.CommitDeletions([files[5]]);

        writer.WritePendingAddMarker(content.AbandonedAdd);
        WriteStagedDeletions([files[6], files[7]], content.AbandonedJournalId);

        holds.Add(EarlierFormatLibrary.HoldLockFile(baseDirectory));

        holds.Add(EarlierFormatLibrary.HoldPendingAdd(writer.GetEntry(writer.WritePendingAddMarker(content.OpenStagedAdd))));

        foreach (string name in WriteStagedDeletions([files[8], files[9]], content.OpenJournalId))
        {
            var entry = writer.GetEntry(name);
            holds.Add(formatVersion >= 2 ? EarlierFormatLibrary.HoldStagedJournal(entry) : EarlierFormatLibrary.HoldPendingDelete(entry));
        }

        var pendingDelete = writer.GetEntry(writer.WritePendingDeleteMarker(files[10], transactions: 2));
        holds.Add(EarlierFormatLibrary.HoldPendingDelete(pendingDelete));
        holds.Add(EarlierFormatLibrary.HoldPendingDelete(pendingDelete));
        holds.Add(EarlierFormatLibrary.HoldPendingAdd(writer.GetEntry(writer.WritePendingAddMarker(content.PendingAdd))));

        return holds;

        // What staging records for deletions: a staged journal on format version 2, and on format version 1 the indeterminate marker of each file.
        List<string> WriteStagedDeletions(FileId[] fileIds, Guid? journalId)
        {
            if (formatVersion >= 2)
                return [writer.WriteStagedJournal(fileIds, journalId)];

            return [.. fileIds.Select(fileId => writer.WritePendingDeleteMarker(fileId))];
        }
    }

    // Every directory and file of a repository, by its path relative to the base directory, with what it holds: a file's content, as text if it has the
    // log entries of a marker, with their times left out, and as a hash otherwise, and whether something holds it open, and if so whether the hold lets
    // another open write to it. A hold that lets nothing read the file shows as a file that cannot be read.
    private static List<string> ReadTree(IAbsoluteDirectoryPath baseDirectory)
    {
        string root = baseDirectory.PathExport;
        var tree = new List<string>();

        foreach (string directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            tree.Add(GetRelativePath(directory) + "/");

        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            tree.Add(GetRelativePath(file) + ": " + DescribeFile(file));

        tree.Sort(StringComparer.Ordinal);
        return tree;

        string GetRelativePath(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    private static string DescribeFile(string path)
    {
        string held = !IsHeld(path) ? string.Empty : CanOpenForWriting(path) ? "held and shared for writing, " : "held, ";
        byte[] content;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            content = new byte[stream.Length];
            stream.ReadExactly(content);
        }
        catch (IOException)
        {
            return held + "unreadable";
        }

        string text = Encoding.UTF8.GetString(content);

        if (text.StartsWith("=============== ", StringComparison.Ordinal))
            return held + TimestampLine().Replace(text, "Timestamp: *").ReplaceLineEndings("|");

        return held + content.Length.ToString(CultureInfo.InvariantCulture) + " bytes, " + Convert.ToHexString(SHA256.HashData(content));

        static bool IsHeld(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }

        // Whether what holds the file lets another open write to it, as the hold of a pending deletion does and that of a staged journal does not.
        static bool CanOpenForWriting(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    private static HashSet<string> GetEntryNames(IAbsoluteDirectoryPath directory)
    {
        return [.. Directory.EnumerateFiles(directory.PathExport).Select(Path.GetFileName).OfType<string>()];
    }

    // The ID of the journal with the extension given that has appeared since the names given were taken, or null if none has, as on format version 1.
    private static Guid? GetNewJournalId(IAbsoluteDirectoryPath cleanupDirectory, HashSet<string> before, string extension)
    {
        var added = GetEntryNames(cleanupDirectory).Where(name => !before.Contains(name) && name.EndsWith(extension, StringComparison.Ordinal)).ToList();

        if (added.Count is 0)
            return null;

        return Guid.Parse(added.ShouldHaveSingleItem()[..^extension.Length]);
    }

    private static string ReadInfoValue(IAbsoluteDirectoryPath baseDirectory, string key)
    {
        string prefix = key + "=";
        string[] lines = File.ReadAllLines(baseDirectory.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None).PathExport);

        return lines.Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
    }

    [GeneratedRegex("Timestamp: [^\r\n]*")]
    private static partial Regex TimestampLine();

    // What the library made: the main file of every file it added, in the order it added them, the files that it added and committed first, by their
    // index in the steps, the IDs of the journals it wrote (null on format version 1), and the files that the transactions it did not finish added.
    private sealed record Content(
        DateTime Created,
        List<(FileId FileId, byte[] Content)> MainFiles,
        FileId[] Files,
        Guid? CommittedJournalId,
        FileId AbandonedAdd,
        Guid? AbandonedJournalId,
        FileId OpenStagedAdd,
        Guid? OpenJournalId,
        FileId PendingAdd);

#pragma warning disable RCS1194 // Implement exception constructors

    private sealed class SimulatedStopException : Exception
    {
        public SimulatedStopException() : base("Simulated stop injected by test.") { }
    }

#pragma warning restore RCS1194
}
