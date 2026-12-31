using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// Review of the restore writer: what a restore does with a chain that is damaged, half written or in the wrong place. A test whose name begins with "Finding"
// says what should hold and fails as long as it does not.
[PrefixTestClass]
[DoNotParallelize] // DurableIO.Observer is process-wide.
public sealed class RestoreReviewTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Loss that no manifest shows ---

    // An old file has no record, so only the byte total of chain.info can tell that its group is gone.
    [TestMethod]
    [DataRow("files")]
    [DataRow("shard")]
    [DataRow("main file beside its marker")]
    [DataRow("truncated")]
    public async Task Finding_OldFilesThatTheChainHasLost_AreNotReported(string what)
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        Guid[] files = h.Files;
        string chain = h.ChainDirectory;

        switch (what)
        {
            case "files":
                Directory.Delete(Path.Combine(chain, "files"), recursive: true);
                break;

            case "shard":
                Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(h.GetGroup(files[0])))!, recursive: true);
                break;

            case "main file beside its marker":
                File.WriteAllText(Path.Combine(h.GetGroup(files[0]), "$main#crc32c.00000000"), string.Empty);
                File.Delete(Path.Combine(h.GetGroup(files[0]), "$main.txt"));
                File.Delete(Path.Combine(h.GetGroup(files[0]), "thumb.txt"));
                break;

            default:
                File.WriteAllText(Path.Combine(h.GetGroup(files[0]), "$main.txt"), string.Empty);
                break;
        }

        RestoreResult result;

        try
        {
            result = await h.RestoreAsync(2, 1);
        }
        catch (Exception ex) when (ex is BackupTargetException or InvalidDataException)
        {
            return;
        }

        TestContext.WriteLine($"{result.RestoredFiles} files, {result.RestoredBytes} of {h.Bytes} bytes, {result.MissingFiles.Count} missing");
        result.SizeCheck.ShouldBe(RestoreSizeCheck.BytesMissing);
        result.MissingBytes.ShouldBe(h.Bytes - result.RestoredBytes);
    }

    // Two markers for one file: the target gives neither, so nothing is compared, and the result says so. With one the file is left out.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Finding_FileWithTwoMarkers_IsRestoredWithoutACheckAndWithoutAWord(int markers)
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.Crc32C);
        string group = h.GetGroup(h.Files[0]);
        File.WriteAllText(Path.Combine(group, "$main.txt"), "CONTENT 0");

        if (markers is 2)
            File.WriteAllText(Path.Combine(group, "$main#crc32c.00000000"), string.Empty);

        var result = await h.RestoreAsync(2, 1);
        var problem = result.FileProblems.ShouldHaveSingleItem();
        problem.Kind.ShouldBe(markers is 1 ? RestoreFileProblemKind.DamagedContent : RestoreFileProblemKind.UnclearChecksum);
        (problem.FileId.Guid, problem.VariantId, problem.EntryName).ShouldBe((h.Files[0], null, "$main.txt"));
        result.MissingFiles.Count.ShouldBe(markers is 1 ? 1 : 0);
        result.FilesWithoutChecksum.ShouldBe(markers is 1 ? 0 : 1);
    }

    // --- One bad file ---

    // Nothing that the caller can pass gets the other files out.
    [TestMethod]
    public async Task Finding_OneDamagedFile_KeepsEveryOtherFileFromBeingRestored()
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.Crc32C);
        File.WriteAllText(Path.Combine(h.GetGroup(h.Files[2]), "$main.txt"), "CONTENT 2");

        var result = await h.RestoreAsync(2, 1);
        result.MissingFiles.ShouldBe([new FileId(h.Files[2])]);
        result.FileProblems.ShouldHaveSingleItem().Kind.ShouldBe(RestoreFileProblemKind.DamagedContent);
        result.RestoredFiles.ShouldBe(2);

        // Nothing is gone, so the size is right.
        result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed);
    }

    // --- Variants that an apply was changing when it ended ---

    // The primary is lost in the middle of an apply. Each variant that was live before and after that apply has to read as one of the two, or the result has to
    // say that it does not.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Finding_ApplyThatEndedWhileVariantsChanged_LeavesVariantsThatTheResultDoesNotMention(bool stagesOnly)
    {
        await using var h = await CreateAsync();
        var problems = new List<string>();
        int restores = 0;
        int named = 0;

        var files = new List<(Guid Id, BackupGroupModel Before, BackupGroupModel After)>();
        ushort shard = 0;

        // What the variant operations and the tidy make of a group between two runs. A variant that is deleted and added again begins at generation 0 again.
        Add(["$main.txt=m", "a.png=one"], ["$main.txt=m", "a.jpg=two"]);
        Add(["$main.txt=m", "a.png=one"], ["$main.txt=m", "a@1.jpg=two"]);
        Add(["$main.txt=m", "a.png=one", "b.a.png.alias"], ["$main.txt=m", "a.jpg=two", "b.a.jpg.alias"]);
        Add(["$main.txt=m", "a.png=one", "b.png=two"], ["$main.txt=m", "a.png=one", "b.a.png.alias"]);
        Add(["$main.txt=m", "a.png=one", "b.a.png.alias"], ["$main.txt=m", "a@1.png=three", "b@1.png=two"]);

        for (int end = 1; ; end++)
        {
            foreach (var file in files)
                h.SetGroup(file.Id, RepoGroupPlace.Files, file.After);

            await h.MakeBaseAsync(new FakeBackupTarget(end) { Visibility = stagesOnly ? FakeBackupVisibility.AtFlush : default });

            if (end is 1)
                h.Seal(files.SelectMany(f => new[] { "a", "b" }.Where(v => f.Before.Read(v) != f.After.Read(v) || f.Before.Slot(v) != f.After.Slot(v))
                    .Select(v => ChangeSetLine.VariantChanged(f.Id, v))));

            await h.OpenOwnerAsync();
            int calls = 0;

            h.Fake.Calling = _ =>
            {
                if (++calls == end)
                    h.Fake.CrashWriter(h.Address);

                return Task.CompletedTask;
            };

            await h.PassAsync(2);
            h.Fake.Calling = null;

            if (calls < end)
                break;

            var owners = new RepoOwnerTestHarness(createDirectory: false);
            var writer = new RestoreWriter(h.Target, h.Address, 2, RestoreEnd.LiveRepositoryIsLost, RestoreIdentity.Replace, owners.BaseDirectory);

            var result = await writer.RunAsync(Token);
            restores++;

            await using (var repo = FileRepoTestHarness.NewRepo(owners))
            {
                await repo.EnsureInitializedAsync(Token);

                foreach (var file in files)
                {
                    foreach (string variant in new[] { "a", "b" })
                    {
                        if (file.Before.Read(variant) is not { } before || file.After.Read(variant) is not { } after)
                            continue;

                        string read;

                        try
                        {
                            await using var stream = await repo.OpenVariantAsync(new FileId(file.Id), variant, FileAccessPattern.Sequential, Token);
                            read = await new StreamReader(stream).ReadToEndAsync(Token);
                        }
                        catch (Exception ex) when (ex is IOException or RepoCorruptedException)
                        {
                            read = ex.GetType().Name;
                        }

                        bool isNamed = result.FileProblems.Any(p => p.FileId.Guid == file.Id && p.VariantId == variant);

                        // What is named cannot be read, and what cannot be read is named.
                        if ((read != before && read != after) == isNamed)
                        {
                            named += isNamed ? 1 : 0;
                        }
                        else
                        {
                            string entries = string.Join(' ', owners.Layout.GetGroupDirectory(file.Id).GetChildFiles().Select(f => f.Name));
                            problems.Add($"call {end}, as of {result.LastRun}, named {isNamed}: {string.Join(' ', file.Before.Names)} -> {string.Join(' ', file.After.Names)}: {variant} reads as {read} in [{entries}]");
                        }
                    }
                }
            }

            owners.Root.Delete(recursive: true);
        }

        restores.ShouldBeGreaterThan(10);
        problems.ShouldBeEmpty($"{problems.Count} readings in {restores} restores");
        named.ShouldBeGreaterThan(10);

        void Add(string[] before, string[] after)
        {
            var id = h.AddToBase(++shard, before);
            files.Add((id, BackupGroupModel.Create(before), BackupGroupModel.Create(after)));
        }
    }

    // --- Entries of a group that no apply puts ---

    // What each kind of entry comes to in the restored repository. The apply leaves a name in a chain's group that it does not know, so it can be there for good.
    [TestMethod]
    [DataRow("$deleted", false)]
    [DataRow("$deleted", true)]
    [DataRow("$main.jpg", false)]
    [DataRow("$main.jpg", true)]
    [DataRow("thumb.small.rebase", false)]
    [DataRow("notes~later kind", false)]
    [DataRow("thumb@01.jpg", false)]
    [DataRow("thumb.del", false)]
    [DataRow("thumb.x.alias", false)]
    [DataRow("other.gone.png.alias", false)]
    public async Task Finding_EntryThatNoApplyPuts_IsCopied_AndTheResultSaysNothing(string name, bool isIndeterminate)
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        var file = new FileId(h.Files[0]);
        File.WriteAllText(Path.Combine(h.GetGroup(file.Guid), name), string.Empty);

        if (isIndeterminate)
            File.WriteAllText(Path.Combine(h.ChainDirectory, "indeterminate", $"{file.Guid:D}"), string.Empty);

        var owners = new RepoOwnerTestHarness(createDirectory: false);
        var result = await h.RestoreAsync(2, 1, owners.BaseDirectory);
        var resolver = new TestFileResolver();
        await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
        await repo.EnsureInitializedAsync(Token);

        string copied = string.Join(' ', owners.Layout.GetGroupDirectory(file.Guid).GetChildFiles().Select(f => f.Name));
        string main = await TryAsync(async () => await (await repo.OpenAsync(file, FileAccessPattern.Sequential, Token)).DisposeAsync());
        string thumb = await TryAsync(async () => await (await repo.OpenVariantAsync(file, "thumb", FileAccessPattern.Sequential, Token)).DisposeAsync());
        bool isPending = (await repo.EnumerateFilesAsync(Token).ToListAsync(Token)).Single(e => e.FileId == file).IsPendingDeletion;

        await repo.RunHousekeepingAsync(Token);
        await repo.RunHousekeepingAsync(Token);
        bool isThere = owners.Layout.GetGroupDirectory(file.Guid).Exists;

        string line = $"{name} (indeterminate {isIndeterminate}): restored {result.RestoredFiles}, missing {result.MissingFiles.Count}, group [{copied}], main {main}, " +
            $"thumb {thumb}, pending deletion {isPending}, asked {resolver.Asked.Count}, group there after two runs {isThere}";

        TestContext.WriteLine(line);

        // The file is one of those that the result counts as restored, so it has to be there, and a run must not destroy it without a question. Of two main files
        // neither can be read, and neither is left out.
        (main == (name is "$main.jpg" ? nameof(RepoCorruptedException) : "reads") && isThere && !isPending).ShouldBeTrue(line);
        resolver.Asked.Count.ShouldBe(isIndeterminate ? 1 : 0);

        (RestoreFileProblemKind Kind, string? VariantId, string EntryName, bool IsCopied)? expected = name switch
        {
            "$deleted" => (RestoreFileProblemKind.DeletionMarker, null, name, false),
            "$main.jpg" => (RestoreFileProblemKind.DuplicateEntry, null, name, true),
            "notes~later kind" or "thumb@01.jpg" => (RestoreFileProblemKind.UnknownEntry, null, name, false),
            "thumb.x.alias" => (RestoreFileProblemKind.MalformedAlias, "thumb", name, true),
            "other.gone.png.alias" => (RestoreFileProblemKind.DanglingAlias, "other", name, true),
            _ => null,
        };

        copied.Split(' ').Contains(name).ShouldBe(expected?.IsCopied ?? name is "thumb.del", line);
        var problems = result.FileProblems.Select(p => (p.Kind, p.VariantId, p.EntryName)).ToList();

        // Both of two entries are given, so that somebody can remove one. An alias that cannot be read is also a second entry of its variant.
        result.FileProblems.Where(p => p.OtherEntryName is not null).Select(p => (p.Kind, p.EntryName, p.OtherEntryName)).ShouldBe(name switch
        {
            "$main.jpg" => [(RestoreFileProblemKind.DuplicateEntry, "$main.jpg", "$main.txt")],
            "thumb.x.alias" => [(RestoreFileProblemKind.DuplicateEntry, "thumb.txt", "thumb.x.alias")],
            _ => [],
        });

        if (expected is { } problem)
            problems.ShouldContain((problem.Kind, problem.VariantId, problem.EntryName));
        else
            problems.ShouldBeEmpty();

        static async Task<string> TryAsync(Func<Task> read)
        {
            try
            {
                await read();
                return "reads";
            }
            catch (Exception ex) when (ex is IOException or RepoCorruptedException)
            {
                return ex.GetType().Name;
            }
        }
    }

    // --- The destination ---

    // The chain has no directory for markers that it never had, or an empty one, and the parent of any new directory in a chain is the chain.
    [TestMethod]
    [DataRow("indeterminate")]
    [DataRow("restored")]
    [DataRow("files/restored")]
    public async Task Finding_DestinationInsideTheChain_IsAccepted_AndGoesWithTheChain(string relative)
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        string before = RepoOwnerTestHarness.TreeSnapshot(DirectoryPath.ParseAbsolute(h.ChainDirectory));
        var destination = DirectoryPath.ParseAbsolute(Path.Combine(h.ChainDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));

        bool isRefused = false;

        try
        {
            await h.RestoreAsync(2, 1, destination);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            isRefused = true;
        }

        string after = RepoOwnerTestHarness.TreeSnapshot(DirectoryPath.ParseAbsolute(h.ChainDirectory));

        // What the removal of a chain that has aged out does.
        await using (var writer = await h.Host.GetTarget().OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, Token))
            await writer.DeleteChainAsync(Token);

        TestContext.WriteLine($"refused {isRefused}, chain changed {before != after}, there after the removal of the chain: {destination.Exists}");
        isRefused.ShouldBeTrue($"The restored repository was in the chain, and after the removal of the chain it is {(destination.Exists ? "still there" : "gone")}.");
    }

    // A chain that has lost the file that marks it is known by its chain.info.
    [TestMethod]
    public async Task Restore_DestinationInsideAChainWithoutItsInfoFile_IsRefused()
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        File.Delete(Path.Combine(h.ChainDirectory, "fulcrumfs.info"));
        var destination = DirectoryPath.ParseAbsolute(Path.Combine(h.ChainDirectory, "a", "restored"));

        await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1, destination));
        Directory.Exists(Path.Combine(h.ChainDirectory, "a")).ShouldBeFalse();
    }

    // The same inside a repository that is in use, which the restored one would become a part of. The path does not have to exist.
    [TestMethod]
    public async Task Restore_DestinationInsideARepository_IsRefused()
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        var owners = new RepoOwnerTestHarness();
        owners.Layout.CreateOrRepair(DateTime.UtcNow);
        string before = RepoOwnerTestHarness.TreeSnapshot(owners.Root);

        foreach (string relative in new[] { "temp", "restored", "files/a/b/restored" })
        {
            var destination = owners.BaseDirectory.CombineDirectory(relative, PathFormat.Universal);
            (await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(2, 1, destination))).Message.ShouldContain(owners.BaseDirectory.PathDisplay);
        }

        RepoOwnerTestHarness.TreeSnapshot(owners.Root).ShouldBe(before);
        owners.Root.Delete(recursive: true);
    }

    // A refusal says that nothing was touched.
    [TestMethod]
    public async Task Finding_RestoreThatIsRefused_LeavesTheParentsOfTheDestination()
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        var parent = h.Host.Directory.CombineDirectory("not there yet", PathOptions.None);

        await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(1, 1, parent.CombineDirectory("repo", PathOptions.None)));
        parent.Exists.ShouldBeFalse();

        // What somebody else has put there meanwhile stays, and so does what was there before.
        var writer = new RestoreWriter(
            h.Host.GetTarget(), h.Address, 2, RestoreEnd.AtRun(1), RestoreIdentity.Replace, parent.CombineDirectory("a/repo", PathFormat.Universal))
        {
            StepHook = (step, _) =>
            {
                if (step is RestoreStep.ManifestsCopied)
                {
                    File.WriteAllText(parent.CombineFile("notes.txt", PathOptions.None).PathExport, "notes");
                    throw new InvalidOperationException("The test stops here.");
                }
            },
        };

        await Should.ThrowAsync<InvalidOperationException>(() => writer.RunAsync(Token));
        parent.GetChildEntries().Select(e => e.Name).ShouldBe(["notes.txt"]);
        h.Host.Directory.Exists.ShouldBeTrue();
    }

    // --- Somebody has a file open for a moment ---

    // A scanner opens a temporary file as it is closed, for a fifth of a second: that of the info file, after everything else has been copied, or that of a lost
    // file.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Finding_ScannerThatOpensTheTemporaryInfoFile_FailsTheWholeRestore(bool isLostFile)
    {
        RepoOwnerTestHarness.RequireWindows("A file that is open cannot be renamed");
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);

        if (isLostFile)
            File.WriteAllText(Path.Combine(h.ChainDirectory, "indeterminate", $"{h.Files[0]:D}"), string.Empty);

        FileStream? held = null;

        DurableIO.Observer = path =>
        {
            bool isTheFile = isLostFile
                ? path.EndsWith(".tmp", StringComparison.Ordinal) && Path.GetFileName(Path.GetDirectoryName(path)) is "journal"
                : path.EndsWith(InfoFile.TempFileName, StringComparison.Ordinal);

            if (isTheFile && held is null)
            {
                held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                CloseSoon(held);
            }
        };

        try
        {
            (await h.RestoreAsync(2, 1)).RestoredFiles.ShouldBe(3);
            held.ShouldNotBeNull();
        }
        finally
        {
            DurableIO.Observer = null;
        }
    }

    // The same with the lock file of the chain, which a writer has just written to when it closes it.
    [TestMethod]
    public async Task Finding_ScannerThatOpensTheLockFile_LooksLikeAnotherWriter()
    {
        RepoOwnerTestHarness.RequireWindows("Any open handle keeps a file from being opened exclusively");
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        var held = new FileStream(Path.Combine(h.ChainDirectory, "fulcrumfs.lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        CloseSoon(held);

        (await h.RestoreAsync(2, 1)).RestoredFiles.ShouldBe(3);
    }

    // --- The checksum markers in the restored repository ---

    // Nothing in a repository knows the markers, so one would outlive its variant and stand beside the next one of the same name. A restore writes none.
    [TestMethod]
    public async Task Finding_ChecksumMarkerOfAVariantThatWasReplaced_StaysBesideTheNewOne()
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.Crc32C);
        var owners = new RepoOwnerTestHarness(createDirectory: false);
        await h.RestoreAsync(2, 1, owners.BaseDirectory);
        var file = new FileId(h.Files[0]);

        await using (var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.AtCommit))
        {
            await repo.EnsureInitializedAsync(Token);
            await repo.DeleteVariantsAsync(file, ["thumb"], Token);
            await repo.RunHousekeepingAsync(Token);

            string[] names = [.. owners.Layout.GetGroupDirectory(file.Guid).GetChildFiles().Select(f => f.Name)];
            TestContext.WriteLine(string.Join(' ', names));
            names.Where(n => n.StartsWith("thumb", StringComparison.Ordinal)).ShouldBeEmpty();
        }
    }

    // --- A chain that no span fits ---

    // Runs were sealed while the base walked, and the repository is lost before they are applied. The chain has a complete base and no span at all.
    [TestMethod]
    public async Task Note_ChainWhoseBaseHasCompletedAndWhoseNextRunsWereNotApplied_HasNoSpan()
    {
        await using var h = new RestoreWriterTestHarness(new FakeBackupTargetTestHost(new FakeBackupTarget(1), null), hasChecksums: false);
        await h.Chain.BaseAsync(1, ["x"], firstRestorableRun: 4);

        for (long first = 1; first <= 6; first++)
        {
            var exception = await Should.ThrowAsync<InvalidOperationException>(() => h.RestoreAsync(first, RestoreEnd.LiveRepositoryIsLost));
            TestContext.WriteLine(exception.Message);
        }
    }

    // --- A chain on a medium that cannot be written ---

    [TestMethod]
    public async Task Note_ChainWhoseLockFileCannotBeWritten_CannotBeRestored()
    {
        await using var h = await CreateFileSystemChainAsync(BackupChecksum.None);
        string lockFile = Path.Combine(h.ChainDirectory, "fulcrumfs.lock");
        File.SetAttributes(lockFile, FileAttributes.ReadOnly);

        try
        {
            var exception = await Should.ThrowAsync<BackupTargetException>(() => h.RestoreAsync(2, 1));
            TestContext.WriteLine($"{exception.Kind}: {exception.Message}");
        }
        finally
        {
            File.SetAttributes(lockFile, FileAttributes.Normal);
        }
    }

    private static async void CloseSoon(FileStream stream)
    {
        await Task.Delay(200).ConfigureAwait(false);
        await stream.DisposeAsync();
    }

    // A base at run 1 with three files, each with a variant, on a file-system target.
    private static async Task<FileSystemChain> CreateFileSystemChainAsync(BackupChecksum checksum)
    {
        var host = new FileSystemBackupTargetTestHost(checksum);
        var address = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
        Guid[] files = [.. Enumerable.Range(1, 3).Select(i => BackupTestSupport.MakeFile((ushort)(i * 0x101), (uint)i))];
        long bytes = 0;

        await using var writer = await host.GetTarget().OpenWriterAsync(address, BackupChainOpenMode.CreateIfMissing, default);

        for (int i = 0; i < files.Length; i++)
        {
            foreach (string name in new[] { "$main.txt", "thumb.txt" })
            {
                byte[] content = Encoding.UTF8.GetBytes($"content {i}");
                bytes += content.Length;
                await writer.PutAsync($"{BackupChainLayout.GetGroupKey(files[i])}/{name}", BackupContent.FromBytes(content), default);
            }
        }

        var header = new ManifestHeader(address.ChainId, Reference(1), 1, null, Times(1));
        await CommitAsync(writer, BackupChainLayout.GetManifestKey(1), RestoreTestHarness.Write(header, []));

        var info = new BackupChainInfoFile(address.ChainId, address.RepositoryId, BackupTargetContent.AllFiles, Policy)
        {
            AsOf = Reference(1),
            FirstRestorableRun = 2,
            Bytes = bytes,
        };

        await CommitAsync(writer, BackupChainLayout.ChainInfoFileKey, info.GetContent(Guid.NewGuid()));
        return new FileSystemChain(host, address, files, bytes);
    }

    private sealed class FileSystemChain(FileSystemBackupTargetTestHost host, BackupChainAddress address, Guid[] files, long bytes) : IAsyncDisposable
    {
        private readonly RepoOwnerTestHarness _owners = new(createDirectory: false);

        public FileSystemBackupTargetTestHost Host => host;

        public BackupChainAddress Address => address;

        public Guid[] Files => files;

        public long Bytes => bytes;

        public string ChainDirectory { get; } = Path.Combine(host.Directory.PathExport, $"{address.RepositoryId:D}", $"{address.ChainId:D}");

        public string GetGroup(Guid file) => Path.Combine(ChainDirectory, BackupChainLayout.GetGroupKey(file).Replace('/', Path.DirectorySeparatorChar));

        public async Task<RestoreResult> RestoreAsync(long first, long last, IAbsoluteDirectoryPath? destination = null)
        {
            var writer = new RestoreWriter(
                host.GetTarget(), address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, destination ?? _owners.BaseDirectory);

            return await writer.RunAsync(default);
        }

        public async ValueTask DisposeAsync()
        {
            _owners.Root.Delete(recursive: true);
            await host.DisposeAsync();
        }
    }
}
