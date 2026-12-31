using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// The order in which a file-system target makes things durable (the plan's 10.2), seen through DurableIO.Observer, and what it does when a flush fails or the
// volume is full. These stand in for a power loss, which no test can bring about: what is flushed when, with the state of the files at that moment.
[PrefixTestClass]
[DoNotParallelize] // DurableIO.Observer is process-wide.
public sealed class FileSystemBackupTargetDurabilityTests
{
    private const string FullVolumeVariable = "FULCRUMFS_TEST_FULL_VOLUME";
    private const string PlanKey = "backups/0000000001.plan";

    [TestMethod]
    public async Task Create_MakesTheMarkAndTheDirectoriesDurable_BeforeTheWriterIsHadAndChainInfoCanBePut()
    {
        await using var chain = new FileSystemBackupTestChain();

        var (writer, flushes) = await ObserveAsync(
            chain, () => chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing), () => string.Join(' ', chain.Entries.Where(e => e is not "temp/")));

        const string Whole = "backups/ files/ fulcrumfs.info fulcrumfs.lock indeterminate/";

        ShouldEndWithTheLockFile(flushes).ShouldBe(
        [
            ("fulcrumfs.info.tmp", "fulcrumfs.info.tmp fulcrumfs.lock"), (".", "fulcrumfs.info fulcrumfs.lock"), (".", Whole), ("..", Whole), ("../..", Whole),
        ]);

        await writer.DisposeAsync();

        // A chain that is there is opened without a flush.
        await (await chain.CreateAsync()).DisposeAsync();
        (writer, flushes) = await ObserveAsync(chain, () => chain.OpenWriterAsync(), () => string.Empty);
        flushes.ShouldBeEmpty();
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task Put_IsFlushedWholeBeforeItCanBeSeen_AndItsDirectoriesBeforeTheFlushReturns()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        await using var writer = await chain.CreateAsync();
        string key = chain.GroupKey + "thumb.jpg";
        var file = chain.GetFile(key);

        string GetState() => file.Exists ? ReadText(file) : chain.TempFiles is [string temp] ? $"temp {chain.GetFile("temp/" + temp).Length}" : "nothing";

        var flushes = await ObserveCallAsync(chain, () => writer.PutAsync(key, Content("before"), default), GetState);
        var put = flushes.ShouldHaveSingleItem();
        put.Path.ShouldBe("temp/" + chain.TempFiles.Single());
        put.State.ShouldBe("temp 6");

        // The whole way from the group to what was there before, once each.
        flushes = await ObserveCallAsync(chain, () => writer.FlushAsync(default), GetState);
        ShouldEndWithTheLockFile(flushes).ShouldBe(
            [(chain.GroupKey[..^1], "before"), (chain.GroupKey[..11], "before"), (chain.GroupKey[..8], "before"), ("files", "before")], ignoreOrder: true);

        // Nothing changed since, so there is nothing to do.
        (await ObserveCallAsync(chain, () => writer.FlushAsync(default), GetState)).ShouldBeEmpty();

        // A replacement: the old content is there until the new one is durable.
        flushes = await ObserveCallAsync(chain, () => writer.PutAsync(key, Content("after"), default), GetState);
        flushes.ShouldHaveSingleItem().State.ShouldBe("before");
        flushes = await ObserveCallAsync(chain, () => writer.FlushAsync(default), GetState);
        ShouldEndWithTheLockFile(flushes).ShouldBe([(chain.GroupKey[..^1], "after")]);
    }

    [TestMethod]
    public async Task Replacement_IsAnnouncedUntilItIsDurable()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string key = chain.GroupKey + "a.jpg";
        var replacing = chain.GetFile("temp/replacing");

        string GetState() => replacing.Exists ? ReadText(replacing) : string.Empty;

        // What is new cannot be missed.
        await writer.PutAsync(key, Content("before"), default);
        (await ObserveCallAsync(chain, () => writer.FlushAsync(default), GetState)).ShouldAllBe(f => f.State == string.Empty);

        await writer.PutAsync(key, Content("after"), default);
        await writer.PutAsync(chain.GroupKey + "b.jpg", Content("new"), default);
        (await ObserveCallAsync(chain, () => writer.FlushAsync(default), GetState)).ShouldAllBe(f => f.State == key + "\n");
        replacing.Exists.ShouldBeFalse();

        var flushes = await ObserveCallAsync(
            chain, async () => await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.None, default), GetState);
        flushes[^1].State.ShouldBe("chain.info\n");
        replacing.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Commit_ComesAfterEverythingBeforeIt_AndIsDurableWhenItReturns()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (chain.GroupKey + "a.jpg", "a"));
        await writer.PutAsync(chain.GroupKey + "b.jpg", Content("b"), default);

        string GetState() => $"{chain.GetFile(chain.GroupKey + "b.jpg").Exists} {chain.GetFile(PlanKey).Exists}";

        var flushes = await ObserveCallAsync(
            chain, async () => await writer.CommitAsync(PlanKey, Content("plan"), BackupCondition.MustNotExist, default), GetState);

        // The put first, as by a flush, then the content of the object, then its name.
        string[] lockFile = OperatingSystem.IsWindows() ? ["fulcrumfs.lock"] : [];
        flushes.Select(f => f.Path.StartsWith("temp/", StringComparison.Ordinal) ? "temp" : f.Path)
            .ShouldBe([chain.GroupKey[..^1], .. lockFile, "temp", "backups", .. lockFile]);

        flushes.Where(f => f.Path is "backups").ShouldHaveSingleItem().State.ShouldBe("True True");
        flushes.TakeWhile(f => f.Path is not "backups").ShouldAllBe(f => f.State == "True False");
        flushes[^1].State.ShouldBe("True True");
    }

    [TestMethod]
    public async Task Deletion_IsDurableWithTheNextFlush()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string first = chain.GroupKey + "a.jpg";
        string second = chain.GroupKey + "b.jpg";
        await PutAsync(writer, (first, "a"), (second, "b"));

        (await ObserveCallAsync(chain, async () => await writer.DeleteAsync([first], default), () => string.Empty)).ShouldBeEmpty();
        chain.GetFile(first).Exists.ShouldBeFalse();
        var flushes = await ObserveCallAsync(chain, () => writer.FlushAsync(default), () => string.Empty);
        ShouldEndWithTheLockFile(flushes).ShouldBe([(chain.GroupKey[..^1], string.Empty)]);

        // The last one takes its group with it, whose directory is where that is recorded.
        await writer.DeleteAsync([second], default);
        chain.GetFile(second).ParentDirectory.Exists.ShouldBeFalse();
        flushes = await ObserveCallAsync(chain, () => writer.FlushAsync(default), () => string.Empty);
        ShouldEndWithTheLockFile(flushes).ShouldBe([(chain.GroupKey[..11], string.Empty)]);
    }

    [TestMethod]
    public async Task DeleteChain_KeepsChainInfoUntilTheRestIsDurablyGone_AndTheMarkForLongerThanThat()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (chain.GroupKey + "a.jpg", "a"));

        var flushes = await ObserveCallAsync(
            chain, () => writer.DeleteChainAsync(default), () => string.Join(' ', chain.Entries.Where(e => e is not "temp/" and not "fulcrumfs.lock")));

        string[] lockFile = OperatingSystem.IsWindows() ? ["fulcrumfs.lock"] : [];
        flushes.Select(f => f.Path).ShouldBe([".", .. lockFile, ".", .. lockFile]);
        flushes.Select(f => f.State).Distinct().ShouldBe(["chain.info fulcrumfs.info", "fulcrumfs.info"]);
        chain.Directory.Exists.ShouldBeFalse();
    }

    // --- Flushes that fail ---

    [TestMethod]
    public async Task Flush_OfADirectoryThatFails_EndsTheWriter_AndTheNextOneGoesOn()
    {
        await using var chain = new FileSystemBackupTestChain();
        string key = chain.NewVariantKey();

        await using (var writer = await chain.CreateAsync())
        {
            await writer.PutAsync(key, Content("text"), default);

            await FailAsync(chain, path => path.StartsWith("files", StringComparison.Ordinal), new IOException("The device is failing."), async () =>
            {
                await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.FlushAsync(default));
            });

            // Another flush could succeed without having made anything durable, so there is none.
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.FlushAsync(default));
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content("text"), default));
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.TryGetInfoAsync(key, default));
            await ShouldFailAsync(
                BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync(PlanKey, Content("plan"), BackupCondition.None, default));

            // The lease is still held.
            writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
            await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, () => chain.OpenWriterAsync());
        }

        await using var next = await chain.OpenWriterAsync();
        (await ReadAsync(next, key)).ShouldBe("text");
        await PutAsync(next, (key, "next"));
    }

    [TestMethod]
    public async Task Put_WhoseFlushFails_IsNoPut_AndTheWriterGoesOn()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();

        await FailAsync(chain, path => path.StartsWith("temp/", StringComparison.Ordinal), new IOException("The device is failing."), async () =>
        {
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.PutAsync(key, Content("text"), default));
        });

        chain.TempFiles.ShouldBeEmpty();
        await writer.FlushAsync(default);
        (await writer.TryGetInfoAsync(key, default)).ShouldBeNull();
        await PutAsync(writer, (key, "text"));
        (await ReadAsync(writer, key)).ShouldBe("text");
    }

    // --- A full volume (the plan's 10.5) ---

    // The model: every new file is refused, as on a file system that has no free block, until something of the chain has been deleted. A trim commits
    // chain.info before it deletes anything, and that commit needs a new file of its own. So on such a volume it fails, changes nothing, and everything after it
    // would have worked.
    [TestMethod]
    public async Task FullVolume_RefusesTheCommitThatATrimBeginsWith_ButNotTheDeletions()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));
        string before = ReadText(chain.GetFile("chain.info"));
        string tag = (await writer.TryGetInfoAsync("chain.info", default)).ShouldNotBeNull().Tag.ShouldNotBeNull();

        int diskFull = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
        var file = chain.GetFile(key);

        await FailAsync(
            chain,
            path => path.StartsWith("temp/", StringComparison.Ordinal) && file.Exists,
            new IOException("There is not enough space on the disk.", diskFull),
            async () =>
            {
                await ShouldFailAsync(BackupTargetErrorKind.OutOfSpace, async () => await writer.PutAsync(key, Content("new"), default));
                await ShouldFailAsync(
                    BackupTargetErrorKind.OutOfSpace,
                    async () => await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.MustMatch(tag), default));

                ReadText(chain.GetFile("chain.info")).ShouldBe(before);
                chain.TempFiles.ShouldBeEmpty();
                writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();

                (await writer.DeleteAsync([key], default)).ShouldBeEmpty();
                await writer.FlushAsync(default);
                await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.MustMatch(tag), default);
            });

        ReadText(chain.GetFile("chain.info")).ShouldNotBe(before);
    }

    // The same on a real volume, for whoever has a small one to give: the variable names a directory on it, which this fills. What the commit does there is up
    // to the file system. NTFS keeps a file as small as chain.info in its own record, for which there can be room when no cluster is free.
    [TestMethod]
    public async Task FullVolume_ThatIsReal_LosesNothing_AndIsUsableAgainAfterADeletion()
    {
        if (Environment.GetEnvironmentVariable(FullVolumeVariable) is not { Length: > 0 } path)
            throw new AssertInconclusiveException($"The variable {FullVolumeVariable} does not name a directory on a small volume to fill.");

        var directory = DirectoryPath.ParseAbsolute(path, PathOptions.None).CombineDirectory(Guid.NewGuid().ToString("N"));
        directory.Create();

        try
        {
            var target = new FileSystemBackupTarget(directory);
            var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
            string key = $"{BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid)}/thumb.jpg";
            byte[] info = Encoding.UTF8.GetBytes(new string('a', 700));

            await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, default))
            {
                await writer.CommitAsync("chain.info", BackupContent.FromBytes(info), BackupCondition.MustNotExist, default);
                await writer.PutAsync(key, BackupContent.FromBytes(new byte[1024 * 1024]), default);
                await writer.FlushAsync(default);
            }

            FillVolume(directory);

            await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, default))
            {
                string tag = (await writer.TryGetInfoAsync("chain.info", default)).ShouldNotBeNull().Tag.ShouldNotBeNull();
                byte[] trimmed = Encoding.UTF8.GetBytes(new string('b', 700));

                await ShouldFailAsync(
                    BackupTargetErrorKind.OutOfSpace,
                    async () =>
                    {
                        await writer.PutAsync(key, BackupContent.FromBytes(new byte[1024 * 1024]), default);
                        await writer.FlushAsync(default);
                    });

                try
                {
                    tag = await writer.CommitAsync("chain.info", BackupContent.FromBytes(trimmed), BackupCondition.MustMatch(tag), default);
                    Console.WriteLine("The commit on the full volume succeeded.");
                    (await ReadAsync(writer, "chain.info")).ShouldBe(Encoding.UTF8.GetString(trimmed));
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.OutOfSpace)
                {
                    Console.WriteLine($"The commit on the full volume failed: {ex.Message}");
                    (await ReadAsync(writer, "chain.info")).ShouldBe(Encoding.UTF8.GetString(info));
                }

                (await writer.DeleteAsync([key], default)).ShouldBeEmpty();
                await writer.FlushAsync(default);
                await writer.CommitAsync("chain.info", BackupContent.FromBytes(trimmed), BackupCondition.MustMatch(tag), default);
                await writer.DeleteChainAsync(default);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        // Large files until there is no room for one, and then smaller ones, down to a byte.
        static void FillVolume(IAbsoluteDirectoryPath directory)
        {
            int number = 0;

            for (int length = 1024 * 1024; length > 0; length /= 4)
            {
                try
                {
                    while (true)
                    {
                        using var stream = directory.CombineFile($"filler{number++}").OpenStream(FileMode.CreateNew, bufferSize: 0);
                        stream.Write(new byte[length]);
                        DurableIO.FlushFile(stream);
                    }
                }
                catch (IOException ex) when (FileSystemBackupErrors.IsOutOfSpace(ex))
                {
                }
            }
        }
    }

    // --- Helpers ---

    private static string ReadText(IAbsoluteFilePath file)
    {
        using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }

    // Runs a call and returns what was flushed in the chain, relative to its directory, with the state at that moment.
    private static async Task<(T Result, List<(string Path, string State)> Flushes)> ObserveAsync<T>(
        FileSystemBackupTestChain chain, Func<Task<T>> call, Func<string> getState)
    {
        var flushes = new List<(string Path, string State)>();

        T result = await WithObserverAsync(
            chain,
            path =>
            {
                lock (flushes)
                    flushes.Add((path, getState()));
            },
            call);

        return (result, flushes);
    }

    private static async Task<List<(string Path, string State)>> ObserveCallAsync(FileSystemBackupTestChain chain, Func<ValueTask> call, Func<string> getState)
    {
        return (await ObserveAsync(
            chain,
            async () =>
            {
                await call();
                return true;
            },
            getState)).Flushes;
    }

    // Lets each flush of a path fail after it was made.
    private static async Task FailAsync(FileSystemBackupTestChain chain, Func<string, bool> fails, Exception exception, Func<Task> call)
    {
        await WithObserverAsync(
            chain,
            path =>
            {
                if (fails(path))
                    throw exception;
            },
            async () =>
            {
                await call();
                return true;
            });
    }

    private static async Task<T> WithObserverAsync<T>(FileSystemBackupTestChain chain, Action<string> observer, Func<Task<T>> call)
    {
        string target = Path.TrimEndingDirectorySeparator(chain.Host.Directory.PathExport);
        string root = Path.TrimEndingDirectorySeparator(chain.Directory.PathExport);

        DurableIO.Observer = path =>
        {
            if (path.StartsWith(target, StringComparison.Ordinal))
                observer(Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(path)).Replace('\\', '/'));
        };

        try
        {
            return await call();
        }
        finally
        {
            DurableIO.Observer = null;
        }
    }

    // On Windows the lock file is what is flushed last, so that the changes of the directories before it are in the log. Elsewhere it is not flushed.
    private static List<(string Path, string State)> ShouldEndWithTheLockFile(List<(string Path, string State)> flushes)
    {
        flushes.Count(f => f.Path is "fulcrumfs.lock").ShouldBe(OperatingSystem.IsWindows() ? 1 : 0);

        if (OperatingSystem.IsWindows())
            flushes[^1].Path.ShouldBe("fulcrumfs.lock");

        return [.. flushes.Where(f => f.Path is not "fulcrumfs.lock")];
    }
}
