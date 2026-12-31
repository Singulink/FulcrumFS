using System.Diagnostics;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// What a file-system target has beside the contract (the plan's 10.2, 10.5 and 10.6): its layout on disk, its lock file, what an interruption leaves, what
// others that have its files open do to it, and what it makes of the errors of the file system. The contract itself is for the conformance tests, the order of
// the flushes for FileSystemBackupTargetDurabilityTests, and other processes for FileSystemBackupTargetProcessTests.
[PrefixTestClass]
public sealed class FileSystemBackupTargetTests
{
    // --- Construction ---

    [TestMethod]
    public void Constructor_TakesOnlyAFriendlyPath_AndAKnownChecksum()
    {
        var directory = DirectoryPath.GetAppBase().CombineDirectory("target");

        new FileSystemBackupTarget(directory).TrimsItself.ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => new FileSystemBackupTarget(null!));
        Should.Throw<ArgumentOutOfRangeException>(() => new FileSystemBackupTarget(directory, (BackupChecksum)7));
        Should.Throw<ArgumentException>(() => new FileSystemBackupTarget(directory.CombineDirectory("a ", PathOptions.None)));

        // Nothing was created.
        directory.Exists.ShouldBeFalse();
    }

    // --- The layout ---

    [TestMethod]
    public async Task Layout_OfAChain()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing);

        // Before the first commit there is everything but chain.info.
        chain.Entries.ShouldBe(["backups/", "files/", "fulcrumfs.info", "fulcrumfs.lock", "indeterminate/", "temp/"]);

        var info = InfoFile.Read(chain.Directory).File.ShouldNotBeNull();
        info.IsBackupChain.ShouldBeTrue();
        info.RepositoryId.ShouldBe(chain.Address.RepositoryId);
        info.Created.ShouldNotBeNull();

        await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.MustNotExist, default);
        await PutAsync(writer, (chain.GroupKey + "$main.jpg", "main"), ("indeterminate/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3", string.Empty));
        await writer.CommitAsync("backups/0000000001.plan", Content("plan"), BackupCondition.MustNotExist, default);

        chain.Entries.ShouldBe(
        [
            "backups/", "backups/0000000001.plan", "chain.info", "files/", chain.GroupKey, chain.GroupKey + "$main.jpg", "fulcrumfs.info", "fulcrumfs.lock",
            "indeterminate/", "indeterminate/01936f5e-2b7c-7a41-9c3d-5e8f70a1b2c3", "temp/",
        ]);

        (await File.ReadAllTextAsync(chain.GetFile(chain.GroupKey + "$main.jpg").PathExport)).ShouldBe("main");
    }

    [TestMethod]
    public async Task Chain_CannotBeOpenedAsARepository()
    {
        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();

        Should.Throw<NotSupportedException>(() => new RepoLayout(chain.Directory).ReadAnyInfoFile()).Message.ShouldContain("backup chain");
    }

    [TestMethod]
    public async Task WhatSomebodyElsePutThere_IsNotShown()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (chain.GroupKey + "thumb.jpg", "thumb"));

        string[] strays =
        [
            "stray", "files/stray", "files/zz/stray/stray", "files/0/stray", chain.GroupKey + "Stray.JPG", chain.GroupKey + "stray/stray", "backups/stray",
            "backups/0000000001.manifest.tmp", "indeterminate/stray", "../stray", "../stray2/chain.info", "../../stray", "../../stray2/stray/chain.info",
        ];

        foreach (string stray in strays)
        {
            var file = new FileInfo(Path.GetFullPath(Path.Combine(chain.Directory.PathDisplay, stray)));
            file.Directory!.Create();
            await File.WriteAllTextAsync(file.FullName, "stray");
        }

        (await ListAsync(writer)).ShouldBe(["chain.info", chain.GroupKey + "thumb.jpg"]);
        (await ListAsync(writer, chain.GroupKey)).ShouldBe([chain.GroupKey + "thumb.jpg"]);
        (await ListChainsAsync(chain.Target)).ShouldBe([chain.Address]);
        (await ListChainsAsync(chain.Target, chain.Address.RepositoryId)).ShouldBe([chain.Address]);
    }

    // --- Chains that are only half there ---

    [TestMethod]
    public async Task Chain_WithoutAChainInfo_IsNone_UntilItIsCreatedAgain()
    {
        await using var chain = new FileSystemBackupTestChain();
        string key = chain.NewVariantKey();

        await using (var writer = await chain.CreateAsync())
            await PutAsync(writer, (key, "text"));

        chain.GetFile("chain.info").Delete();

        await ShouldFailAsync(BackupTargetErrorKind.NotFound, () => chain.OpenWriterAsync());
        (await ListChainsAsync(chain.Target)).ShouldBeEmpty();

        await using (var writer = await chain.CreateAsync())
            (await ListAsync(writer)).ShouldBe(["chain.info", key]);

        (await ListChainsAsync(chain.Target)).ShouldBe([chain.Address]);
    }

    [TestMethod]
    public async Task Open_WithTheDirectoryOfTheChainOrARepositoryThere_ButNothingInIt()
    {
        await using var chain = new FileSystemBackupTestChain();
        chain.Directory.Create();

        await ShouldFailAsync(BackupTargetErrorKind.NotFound, () => chain.OpenWriterAsync());
        chain.Entries.ShouldBeEmpty();
        await (await chain.CreateAsync()).DisposeAsync();
    }

    [TestMethod]
    public async Task ChainInfo_WithoutTheMark_IsMarkedAgainBeforeAnythingElse()
    {
        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();
        chain.GetFile("fulcrumfs.info").Delete();

        // To a reader the mark makes no difference.
        await using (var reader = await chain.OpenReaderAsync())
            (await ListAsync(reader)).ShouldBe(["chain.info"]);

        await using var writer = await chain.OpenWriterAsync();
        InfoFile.Read(chain.Directory).File.ShouldNotBeNull().IsBackupChain.ShouldBeTrue();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("x")]
    [DataRow("version=99\nread-compat-version=99\nclean-compat-version=99\nbackup-chain=true\n")]
    [DataRow(null)]
    public async Task Mark_ThatIsNotThatOfAChain_IsNotOverwritten_AndKeepsWritersOut(string? text)
    {
        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();

        // The last row is the info file of a repository.
        text ??= InfoFile.CreateNew(DateTime.UtcNow).GetText();
        var file = chain.GetFile("fulcrumfs.info");
        await File.WriteAllTextAsync(file.PathExport, text);

        foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
            await ShouldFailAsync(BackupTargetErrorKind.Unsupported, () => chain.OpenWriterAsync(mode));

        (await File.ReadAllTextAsync(file.PathExport)).ShouldBe(text);
    }

    // --- A target that is not there ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Target_ThatIsMissing_OrAFile_IsUnreachable_AndNotCreated(bool isFile)
    {
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.None);
        var directory = host.Directory.CombineDirectory("target");
        var target = new FileSystemBackupTarget(directory);
        var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());

        if (isFile)
            await File.WriteAllTextAsync(host.Directory.CombineFile("target").PathExport, "text");

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListChainsAsync(target));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListChainsAsync(target, chain.RepositoryId));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await target.OpenReaderAsync(chain, default));

        foreach (var mode in Enum.GetValues<BackupChainOpenMode>())
            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await target.OpenWriterAsync(chain, mode, default));

        directory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Target_ThatGoesAway_NeverLooksLikeAChainThatLostItsFiles()
    {
        await using var chain = new FileSystemBackupTestChain();
        string key = chain.NewVariantKey();

        await using (var writer = await chain.CreateAsync())
            await PutAsync(writer, (key, "text"));

        await using var reader = await chain.OpenReaderAsync();
        (await ReadAsync(reader, key)).ShouldBe("text");

        // As when a volume is unmounted from the directory above.
        chain.Host.Directory.Delete(recursive: true);

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.TryGetInfoAsync(key, default));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.TryGetInfoAsync("chain.info", default));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.OpenReadAsync(key, 0, default));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListAsync(reader));

        chain.Host.Directory.Create();
        (await reader.TryGetInfoAsync(key, default)).ShouldBeNull();
    }

    [TestMethod]
    public async Task Chain_ThatIsGoneUnderItsWriter_IsUnreachable()
    {
        await using var chain = new FileSystemBackupTestChain();
        string key = chain.NewVariantKey();
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (key, "text"));

        // The lock file is held open, so the rest has to do. With a volume of its own the directory that it was mounted at would be empty.
        chain.GetFile("fulcrumfs.info").Delete();
        chain.Directory.CombineDirectory("files").Delete(recursive: true);

        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.TryGetInfoAsync(key, default));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.OpenReadAsync(key, 0, default));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteAsync([key], default));
        await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListAsync(writer));
        await ShouldFailAsync(
            BackupTargetErrorKind.Unreachable,
            async () => await writer.CommitAsync("backups/0000000001.plan", Content("plan"), BackupCondition.MustNotExist, default));
    }

    // --- temp/ ---

    [TestMethod]
    public async Task Temp_HoldsWhatIsNotFlushed_AndNothingElse()
    {
        await using var chain = new FileSystemBackupTestChain();
        var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        chain.TempFiles.ShouldBeEmpty();

        await writer.PutAsync(key, Content("1"), default);
        await writer.PutAsync(key, Content("2"), default);
        chain.GetFile(key).Exists.ShouldBeFalse();
        chain.TempFiles.Length.ShouldBe(2);

        // The one that was replaced goes with the flush.
        await writer.FlushAsync(default);
        chain.TempFiles.ShouldBeEmpty();
        (await ReadAsync(writer, key)).ShouldBe("2");

        // One that failed leaves nothing, and one that nobody flushes goes with the writer.
        await ShouldFailAsync(
            BackupTargetErrorKind.Mismatch, async () => await writer.PutAsync(key, new BackupContent(9, null, _ => new(new MemoryStream())), default));
        await ShouldFailAsync(
            BackupTargetErrorKind.Conflict, async () => await writer.CommitAsync("chain.info", Content("3"), BackupCondition.MustNotExist, default));
        chain.TempFiles.ShouldBeEmpty();

        await writer.PutAsync(key, Content("4"), default);
        await writer.PutAsync(key, Content("5"), default);
        await writer.DisposeAsync();
        chain.TempFiles.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Temp_IsClearedByTheNextWriter_OfWhatAnInterruptedOneLeft()
    {
        await using var chain = new FileSystemBackupTestChain();
        var writer = await chain.CreateAsync();
        await writer.PutAsync(chain.NewVariantKey(), Content("1"), default);

        // And a put that was in the middle of its content.
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var put = writer.PutAsync(chain.NewVariantKey(), new BackupContent(10, null, async ct =>
        {
            reading.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Stream.Null;
        }), default).AsTask();

        await reading.Task;
        await writer.AbandonAsync();
        await Should.ThrowAsync<ObjectDisposedException>(() => put);
        chain.TempFiles.Length.ShouldBe(2);

        // Whoever only reads clears nothing, and nor does a writer that does not get the lease.
        await using (var reader = await chain.OpenReaderAsync())
            (await ListAsync(reader)).ShouldBe(["chain.info"]);

        chain.TempFiles.Length.ShouldBe(2);
        chain.Directory.CombineDirectory("temp/directory", PathFormat.Universal).Create();
        await File.WriteAllTextAsync(chain.GetFile("temp/directory/file").PathExport, "text");

        await using var next = await chain.OpenWriterAsync();
        chain.Directory.CombineDirectory("temp").IsEmpty.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Temp_WhatCannotBeCleared_StopsNobody()
    {
        RepoOwnerTestHarness.RequireWindows("An open file keeps itself from being deleted");

        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();

        using (var stream = chain.GetFile("temp/leftover").OpenStream(FileMode.CreateNew))
        {
            await using var writer = await chain.OpenWriterAsync();
            await PutAsync(writer, (chain.NewVariantKey(), "text"));
            chain.TempFiles.ShouldBe(["leftover"]);
        }

        await (await chain.OpenWriterAsync()).DisposeAsync();
        chain.TempFiles.ShouldBeEmpty();
    }

    // --- The lease ---

    [TestMethod]
    public async Task Lease_IsTheLockFile_WhichStaysAndMeansNothingWithoutAHolder()
    {
        await using var chain = new FileSystemBackupTestChain();
        var lockFile = chain.GetFile("fulcrumfs.lock");

        await using (var writer = await chain.CreateAsync())
        {
            Should.Throw<IOException>(() => lockFile.OpenHandle(FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, () => chain.OpenWriterAsync());
        }

        lockFile.Exists.ShouldBeTrue();
        lockFile.Length.ShouldBe(1);
        await (await chain.OpenWriterAsync()).DisposeAsync();

        // Whoever holds it, and with whatever program.
        using (lockFile.OpenHandle(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, () => chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing));
    }

    [TestMethod]
    public async Task Lease_WhoseLockFileWasDeletedOrMarked_IsNotTaken()
    {
        if (OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("A file that is open can only be deleted from under its name on Unix.");

        await using var chain = new FileSystemBackupTestChain();
        var file = chain.Host.Directory.CombineFile("lock");
        var lease = FileSystemBackupLease.TryTake(file).ShouldNotBeNull();

        FileSystemBackupLease.TryTake(file).ShouldBeNull();

        // Somebody opens the file before it is removed, and gets the lock on it afterwards. The mark says that it is nobody's.
        string link = file.PathExport + ".link";
        using (var process = Process.Start("ln", [file.PathExport, link]))
            await process.WaitForExitAsync();

        lease.Remove();
        file.Exists.ShouldBeFalse();
        FileSystemBackupLease.TryTake(FilePath.ParseAbsolute(link)).ShouldBeNull();

        FileSystemBackupLease.TryTake(file).ShouldNotBeNull().Dispose();
    }

    [TestMethod]
    public async Task Lease_HasOneHolderAtATime_WhileChainsAreCreatedAndRemoved()
    {
        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(8));
        int holders = 0;
        int rounds = 0;

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            for (int round = 0; round < 60; round++)
            {
                BackupChainWriter writer;

                try
                {
                    writer = await chain.Target.OpenWriterAsync(chain.Address, BackupChainOpenMode.CreateIfMissing, default);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.LeaseHeld)
                {
                    await Task.Yield();
                    continue;
                }

                await using (writer)
                {
                    Interlocked.Increment(ref holders).ShouldBe(1);

                    string key = $"backups/{(i * 100) + round + 1:0000000000}.plan";
                    await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.None, default);
                    await writer.CommitAsync(key, Content(key), BackupCondition.MustNotExist, default);
                    await Task.Delay(1);
                    (await ReadAsync(writer, key)).ShouldBe(key);
                    (await writer.TryGetInfoAsync("chain.info", default)).ShouldNotBeNull();

                    Interlocked.Increment(ref rounds);
                    Interlocked.Decrement(ref holders).ShouldBe(0);

                    if (round % 3 is not 0)
                        await writer.DeleteChainAsync(default);
                }
            }
        })));

        rounds.ShouldBeGreaterThan(0);
    }

    // --- Files that are held open ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Replacement_OfAFileThatAReaderHoldsOpen(bool closesInTime)
    {
        await using var chain = new FileSystemBackupTestChain(accessWait: closesInTime ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(200));
        await using var writer = await chain.CreateAsync();
        await using var reader = await chain.OpenReaderAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "before"));

        var stream = await reader.OpenReadAsync(key, 0, default);
        await writer.PutAsync(key, Content("after"), default);
        var flush = writer.FlushAsync(default).AsTask();

        if (OperatingSystem.IsWindows())
        {
            if (closesInTime)
            {
                await Task.Delay(200);
                flush.IsCompleted.ShouldBeFalse();
                await stream.DisposeAsync();
                await flush;
            }
            else
            {
                (await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => flush)).Message.ShouldContain("held open");
                (await ReadAsync(writer, key)).ShouldBe("before");

                // The put waits for another flush.
                await stream.DisposeAsync();
                await writer.FlushAsync(default);
            }
        }
        else
        {
            // Unix replaces the name, and the reader goes on with what it has.
            await flush;
            using var text = new StreamReader(stream.Content);
            (await text.ReadToEndAsync()).ShouldBe("before");
        }

        (await ReadAsync(writer, key)).ShouldBe("after");
        chain.TempFiles.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Replacement_ThatIsDenied_IsTriedAgain_AndIsAnErrorOnlyIfItGoesOn(bool endsInTime)
    {
        RepoOwnerTestHarness.RequireWindows("A file that is read-only cannot be replaced");

        await using var chain = new FileSystemBackupTestChain(accessWait: endsInTime ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(200));
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "before"));

        // Access is denied as it is for a file that is open, and whoever looks for somebody that holds it open finds nobody.
        chain.GetFile(key).IsReadOnly = true;
        await writer.PutAsync(key, Content("after"), default);
        var flush = writer.FlushAsync(default).AsTask();

        if (endsInTime)
        {
            await Task.Delay(500);
            flush.IsCompleted.ShouldBeFalse();
            chain.GetFile(key).IsReadOnly = false;
            await flush;
        }
        else
        {
            await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, () => flush);
            (await ReadAsync(writer, key)).ShouldBe("before");
            chain.GetFile(key).IsReadOnly = false;
            await writer.FlushAsync(default);
        }

        (await ReadAsync(writer, key)).ShouldBe("after");
        chain.TempFiles.ShouldBeEmpty();
    }

    // Windows takes a name away for a moment while its file is replaced. That moment is held here: the file is away, and its key is named where a writer names
    // what it replaces.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reading_OfAFileThatIsAwayWhileItIsReplaced_WaitsForIt(bool hasChecksums)
    {
        await using var chain = new FileSystemBackupTestChain(
            hasChecksums ? BackupChecksum.Crc32C : BackupChecksum.None, accessWait: TimeSpan.FromSeconds(30));
        string key = chain.GroupKey + "a.jpg";
        string otherKey = chain.GroupKey + "b.jpg";

        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (key, "text"), (otherKey, "other"));

        await using var reader = await chain.OpenReaderAsync();
        var files = ((string[])[key, "chain.info"]).Select(chain.GetFile).ToArray();
        var replacing = chain.GetFile("temp/replacing");
        await File.WriteAllTextAsync(replacing.PathExport, $"{key}\nchain.info\n");

        foreach (var file in files)
            file.MoveTo(GetPlaceAway(file));

        // What is not being replaced is read at once, and is missing at once.
        (await ReadAsync(reader, otherKey)).ShouldBe("other");
        (await reader.TryGetInfoAsync(chain.GroupKey + "c.jpg", default)).ShouldBeNull();
        await ShouldFailAsync(BackupTargetErrorKind.NotFound, () => ReadAsync(reader, chain.GroupKey + "c.jpg"));

        var read = Task.Run(() => ReadAsync(reader, key));
        var info = Task.Run(async () => await reader.TryGetInfoAsync(key, default));
        var chainInfo = Task.Run(async () => await reader.TryGetInfoAsync("chain.info", default));
        var list = Task.Run(() => ListAsync(reader));
        var listOfGroup = Task.Run(() => ListAsync(reader, chain.GroupKey));
        var listOfChains = Task.Run(() => ListChainsAsync(chain.Target));
        var open = Task.Run(() => ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, () => chain.OpenWriterAsync()));

        await Task.Delay(300);

        foreach (var task in (Task[])[read, info, chainInfo, list, listOfGroup, listOfChains, open])
            task.IsCompleted.ShouldBeFalse();

        foreach (var file in files)
            GetPlaceAway(file).MoveTo(file);

        (await read).ShouldBe("text");
        (await info).ShouldNotBeNull().Length.ShouldBe(4);
        (await chainInfo).ShouldNotBeNull().Tag.ShouldNotBeNull();
        (await list).ShouldBe(["chain.info", key, otherKey]);
        (await listOfGroup).ShouldBe([key, otherKey]);
        (await listOfChains).ShouldBe([chain.Address]);
        await open;

        IAbsoluteFilePath GetPlaceAway(IAbsoluteFilePath file) => chain.Host.Directory.CombineFile(file.Name + ".away");
    }

    [TestMethod]
    public async Task Reading_OfAKeyThatAnInterruptedWriterWasReplacing_EndsAfterTheAccessWait()
    {
        await using var chain = new FileSystemBackupTestChain();
        string key = chain.NewVariantKey();
        await (await chain.CreateAsync()).DisposeAsync();
        await File.WriteAllTextAsync(chain.GetFile("temp/replacing").PathExport, $"{key}\n{key[..^1]}");

        await using var reader = await chain.OpenReaderAsync();
        (await reader.TryGetInfoAsync(key, default)).ShouldBeNull();
        await ShouldFailAsync(BackupTargetErrorKind.NotFound, () => ReadAsync(reader, key));
        (await ListAsync(reader)).ShouldBe(["chain.info"]);

        // The next writer clears it.
        await using var writer = await chain.OpenWriterAsync();
        chain.TempFiles.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Deletion_OfAFileThatAReaderHoldsOpen_TakesTheNameAwayAtOnce()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        await using var reader = await chain.OpenReaderAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));

        await using var stream = await reader.OpenReadAsync(key, 0, default);
        (await writer.DeleteAsync([key], default)).ShouldBeEmpty();
        await writer.FlushAsync(default);
        (await reader.TryGetInfoAsync(key, default)).ShouldBeNull();

        using var text = new StreamReader(stream.Content);
        (await text.ReadToEndAsync()).ShouldBe("text");
    }

    [TestMethod]
    public async Task Deletion_OfAFileThatSomebodyKeeps_FailsForThatKeyAlone()
    {
        RepoOwnerTestHarness.RequireWindows("An open file keeps itself from being deleted");

        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        await using var writer = await chain.CreateAsync();
        string held = chain.NewVariantKey();
        string pending = chain.NewVariantKey();
        string free = chain.NewVariantKey();
        await PutAsync(writer, (held, "1"), (pending, "2"), (free, "3"));

        using (chain.GetFile(held).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read))
        using (JournalTestSupport.DeleteAndKeepPending(chain.GetFile(pending)))
        {
            var failures = await writer.DeleteAsync([held, pending, free], default);

            failures.Select(f => f.Key).ShouldBe([held, pending], ignoreOrder: true);
            failures.ShouldAllBe(f => f.Exception.Kind == BackupTargetErrorKind.Unreachable);
            (await writer.TryGetInfoAsync(free, default)).ShouldBeNull();

            // One whose deletion is pending is gone for whoever reads.
            await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await writer.OpenReadAsync(pending, 0, default));

            // The checksum went first, so nothing wrong is said about what is left.
            (await writer.TryGetInfoAsync(held, default)).ShouldBe(new BackupObjectInfo(held, 1, null, null));

            await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await writer.DeleteChainAsync(default));
            (await writer.TryGetInfoAsync("chain.info", default)).ShouldNotBeNull();
        }

        (await writer.DeleteAsync([held, pending], default)).ShouldBeEmpty();
        await writer.DeleteChainAsync(default);
        chain.Directory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Reading_WaitsForWhoeverHasAFileForItself()
    {
        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(30));
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));

        Task<string> read;

        using (chain.GetFile(key).OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            read = Task.Run(() => ReadAsync(writer, key));
            await Task.Delay(200);
            read.IsCompleted.ShouldBeFalse();
        }

        (await read).ShouldBe("text");
    }

    // --- Access and errors ---

    [TestMethod]
    public async Task Access_ThatIsDenied_IsSaid()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (chain.GroupKey + "a.jpg", "1"));
        var group = chain.GetFile(chain.GroupKey + "a.jpg").ParentDirectory;

        using (JournalTestSupport.DenyAccess(group))
        {
            await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await writer.OpenReadAsync(chain.GroupKey + "a.jpg", 0, default));
            await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, () => ListAsync(writer));
            (await writer.DeleteAsync([chain.GroupKey + "a.jpg"], default)).ShouldHaveSingleItem().Exception.Kind.ShouldBe(BackupTargetErrorKind.AccessDenied);

            await writer.PutAsync(chain.GroupKey + "b.jpg", Content("2"), default);
            await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, async () => await writer.FlushAsync(default));
        }

        // The put is still there to be flushed.
        await writer.FlushAsync(default);
        (await ListAsync(writer, "files/")).ShouldBe([chain.GroupKey + "a.jpg", chain.GroupKey + "b.jpg"]);
    }

    [TestMethod]
    public void Errors_OfTheFileSystem_HaveTheirKinds()
    {
        ShouldBe(BackupTargetErrorKind.AccessDenied, new UnauthorizedAccessException());
        ShouldBe(BackupTargetErrorKind.AccessDenied, new UnauthorizedIOAccessException());
        ShouldBe(BackupTargetErrorKind.Unsupported, new PathTooLongException());
        ShouldBe(BackupTargetErrorKind.Unreachable, new DirectoryNotFoundException());
        ShouldBe(BackupTargetErrorKind.Unreachable, new IOException("The device is not ready."));

        int[] windowsErrors = [unchecked((int)0x80070070), unchecked((int)0x80070027), unchecked((int)0x8007050F)];
        int[] unixErrors = [28, OperatingSystem.IsMacOS() ? 69 : 122];

        foreach (int error in OperatingSystem.IsWindows() ? windowsErrors : unixErrors)
            ShouldBe(BackupTargetErrorKind.OutOfSpace, new IOException("The disk is full.", error));

        static void ShouldBe(BackupTargetErrorKind kind, Exception exception)
        {
            FileSystemBackupErrors.IsFileSystemError(exception).ShouldBeTrue();
            var created = FileSystemBackupErrors.Create("It failed.", exception);
            created.Kind.ShouldBe(kind);
            created.InnerException.ShouldBeSameAs(exception);
        }
    }

    // --- Names and paths ---

    [TestMethod]
    public async Task Keys_WithCharactersOutsideTheBasicPlane_AreListedInTheOrderOfTheirBytes()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();

        // The other way round as UTF-16.
        string[] keys = [chain.GroupKey + "z.\uFF5A", chain.GroupKey + "z.\U00010428"];
        string.CompareOrdinal(keys[0], keys[1]).ShouldBeGreaterThan(0);

        await PutAsync(writer, (keys[1], "1"), (keys[0], "2"));
        (await ListAsync(writer, "files/")).ShouldBe(keys);
    }

    [TestMethod]
    public async Task Name_ThatIsTooLongForTheFileSystem_IsUnsupported()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();

        // The longest name there can be.
        string longest = chain.GroupKey + "v." + new string('x', 253);
        await PutAsync(writer, (longest, "1"));
        (await ReadAsync(writer, longest)).ShouldBe("1");

        try
        {
            await writer.PutAsync(longest + "x", Content("2"), default);
        }
        catch (ArgumentException)
        {
            // No key either, which is as good.
            return;
        }

        await ShouldFailAsync(BackupTargetErrorKind.Unsupported, async () => await writer.FlushAsync(default));
    }

    [TestMethod]
    public async Task Path_UpToTheLimitOfThePlatform_Works()
    {
        await using var host = new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C);

        // Windows: beyond the 260 characters that a path has without the long form. Unix: the longest path of a file in the chain has the length that a call
        // can take, which is one less than the limit with its ending zero.
        int limit = OperatingSystem.IsWindows() ? 1000 : OperatingSystem.IsMacOS() ? 1023 : 4095;
        string group = BackupChainLayout.GetGroupKey(FileId.CreateSecure().Guid) + "/";
        const int ChainLength = 1 + 36 + 1 + 36 + 1;
        const string Name = "thumb.jpg";

        var directory = host.Directory;
        int remaining = limit - (ChainLength + group.Length + "thumb#crc32c.00000000".Length) - directory.PathExport.TrimEnd('/', '\\').Length;

        while (remaining > 0)
        {
            // Each level takes its name and a separator, and none is left with room for a separator alone.
            int length = Math.Min(remaining - 1, 200);

            if (remaining - 1 - length is 1)
                length--;

            directory = directory.CombineDirectory(new string('d', length));
            remaining -= length + 1;
        }

        directory.Create();
        var target = new FileSystemBackupTarget(directory, BackupChecksum.Crc32C);
        var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, default))
        {
            await writer.CommitAsync("chain.info", Content("info"), BackupCondition.MustNotExist, default);
            await PutAsync(writer, (group + Name, "text"));
            (await writer.TryGetInfoAsync(group + Name, default)).ShouldNotBeNull().Crc32C.ShouldBe(Crc32C.Compute("text"u8));
            (await ListAsync(writer)).ShouldBe(["chain.info", group + Name]);

            if (!OperatingSystem.IsWindows())
            {
                await writer.PutAsync($"{group}{new string('v', 22)}", Content("text"), default);
                await ShouldFailAsync(BackupTargetErrorKind.Unsupported, async () => await writer.FlushAsync(default));
            }
        }

        await using (var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, default))
            await writer.DeleteChainAsync(default);

        directory.IsEmpty.ShouldBeTrue();
    }

    // --- Checksums ---

    [TestMethod]
    public async Task Checksum_IsKeptInAMarker_ForDataFilesOnly_AndGivenWithTheFile()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        await using var writer = await chain.CreateAsync();
        string group = chain.GroupKey;
        string marker = BackupChainLayout.GetIndeterminateKey(Guid.NewGuid());

        await PutAsync(
            writer, (group + "$main.jpg", "main"), (group + "a@2.jpg", "two"), (group + "a", "none"), (group + "b.$main.jpg.alias", string.Empty),
            (group + "a@1.del", string.Empty), (marker, string.Empty));

        chain.Entries.Where(e => e.Contains('#')).ShouldBe(
            [group + Marker("$main", "main"), group + Marker("a", "none"), group + Marker("a@2", "two")], ignoreOrder: true);

        await using var reader = await chain.OpenReaderAsync();

        foreach (var user in (BackupChainReader[])[writer, reader])
        {
            var infos = await ListInfosAsync(user);
            infos.Select(i => i.Key).ShouldBe(
                ["chain.info", group + "$main.jpg", group + "a", group + "a@1.del", group + "a@2.jpg", group + "b.$main.jpg.alias", marker]);

            foreach (var info in infos.Where(i => i.Key is not "chain.info"))
            {
                uint? expected = info.Length is 0 ? null : Crc32C.Compute(await File.ReadAllBytesAsync(chain.GetFile(info.Key).PathExport));

                info.Crc32C.ShouldBe(expected, info.Key);
                (await user.TryGetInfoAsync(info.Key, default)).ShouldBe(info);
                await using var stream = await user.OpenReadAsync(info.Key, 0, default);
                stream.Info.ShouldBe(info);
            }
        }

        // The marker is no key.
        string markerKey = group + Marker("a", "none");
        (await writer.TryGetInfoAsync(markerKey, default)).ShouldBeNull();
        await ShouldFailAsync(BackupTargetErrorKind.NotFound, async () => await writer.OpenReadAsync(markerKey, 0, default));
        await Should.ThrowAsync<ArgumentException>(async () => await writer.PutAsync(markerKey, Content("x"), default));
        await Should.ThrowAsync<ArgumentException>(async () => await writer.DeleteAsync([markerKey], default));
    }

    [TestMethod]
    public async Task Checksum_ChangesWithItsFile_AndGoesWithIt()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        string key = chain.GroupKey + "a@2.jpg";

        await using (var writer = await chain.CreateAsync())
        {
            await PutAsync(writer, (key, "before"));
            await PutAsync(writer, (key, "after"));
            chain.Entries.Where(e => e.Contains('#')).ShouldBe([chain.GroupKey + Marker("a@2", "after")]);
        }

        // Without the option a file that is replaced loses its marker, and one that is there keeps it.
        var target = new FileSystemBackupTarget(chain.Host.Directory);

        await using (var writer = await target.OpenWriterAsync(chain.Address, BackupChainOpenMode.Existing, default))
        {
            (await writer.TryGetInfoAsync(key, default)).ShouldNotBeNull().Crc32C.ShouldBe(Crc32C.Compute("after"u8));
            await PutAsync(writer, (key, "last"));
            (await writer.TryGetInfoAsync(key, default)).ShouldBe(new BackupObjectInfo(key, 4, null, null));
            chain.Entries.ShouldNotContain(e => e.Contains('#'));
        }

        await using (var writer = await chain.OpenWriterAsync())
        {
            await PutAsync(writer, (key, "again"), (chain.GroupKey + "a@3.jpg", "other"));
            (await writer.DeleteAsync([key], default)).ShouldBeEmpty();
            await writer.FlushAsync(default);
            chain.Entries.Where(e => e.Contains('#')).ShouldBe([chain.GroupKey + Marker("a@3", "other")]);

            // The group goes with its last file, marker and all.
            (await writer.DeleteAsync([chain.GroupKey + "a@3.jpg"], default)).ShouldBeEmpty();
            await writer.FlushAsync(default);
            chain.Entries.ShouldBe(["backups/", "chain.info", "files/", "fulcrumfs.info", "fulcrumfs.lock", "indeterminate/", "temp/"]);
        }
    }

    [TestMethod]
    public async Task Checksum_ThatCanBeThatOfAnother_IsNotGiven()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        await using var writer = await chain.CreateAsync();
        string jpg = chain.GroupKey + "a.jpg";
        string png = chain.GroupKey + "a.png";

        // Two markers of one file.
        await PutAsync(writer, (jpg, "jpg"));
        await File.WriteAllTextAsync(chain.GetFile(chain.GroupKey + "a#crc32c.00000000").PathExport, string.Empty);
        await ShouldHaveNoChecksumAsync(jpg);
        chain.GetFile(chain.GroupKey + "a#crc32c.00000000").Delete();
        (await writer.TryGetInfoAsync(jpg, default)).ShouldNotBeNull().Crc32C.ShouldNotBeNull();

        // Two files that one marker could be for.
        await PutAsync(writer, (png, "png"));
        await ShouldHaveNoChecksumAsync(jpg);
        await ShouldHaveNoChecksumAsync(png);
        chain.GetFile(chain.GroupKey + Marker("a", "png")).Delete();
        await ShouldHaveNoChecksumAsync(png);

        async Task ShouldHaveNoChecksumAsync(string key)
        {
            (await writer.TryGetInfoAsync(key, default)).ShouldBe(new BackupObjectInfo(key, 3, null, null));
            (await ListInfosAsync(writer, key)).ShouldBe([new BackupObjectInfo(key, 3, null, null)]);
            await using var stream = await writer.OpenReadAsync(key, 0, default);
            stream.Info.Crc32C.ShouldBeNull();
        }
    }

    [TestMethod]
    public async Task Checksum_IsNeverThatOfAnotherContent_WhileFilesAreReplaced()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C, TimeSpan.FromSeconds(8));
        await using var writer = await chain.CreateAsync();
        await using var reader = await chain.OpenReaderAsync();
        string key = chain.GroupKey + "a.jpg";
        await PutAsync(writer, (key, "0"));

        var replacing = Task.Run(async () =>
        {
            for (int i = 1; i <= 100; i++)
                await PutAsync(writer, (key, new string((char)('0' + (i % 10)), i)));
        });

        int withChecksum = 0;

        while (!replacing.IsCompleted)
        {
            await using (var stream = await reader.OpenReadAsync(key, 0, default))
            {
                var content = new MemoryStream();
                await stream.Content.CopyToAsync(content);
                content.Length.ShouldBe(stream.Info.Length);

                if (stream.Info.Crc32C is { } checksum)
                {
                    checksum.ShouldBe(Crc32C.Compute(content.ToArray()));
                    withChecksum++;
                }
            }

            foreach (var info in (BackupObjectInfo?[])[await reader.TryGetInfoAsync(key, default), .. await ListInfosAsync(reader, key)])
            {
                // The length says which content it is.
                if (info?.Crc32C is { } checksum)
                {
                    char digit = (char)('0' + (info.Length is 1 && checksum == Crc32C.Compute("0"u8) ? 0 : info.Length % 10));
                    checksum.ShouldBe(Crc32C.Compute(Encoding.UTF8.GetBytes(new string(digit, (int)info.Length))));
                }
            }

            await Task.Delay(1);
        }

        await replacing;
        withChecksum.ShouldBeGreaterThan(0);
    }

    // --- The removal of a chain ---

    [TestMethod]
    public async Task DeleteChain_LeavesNothing_WhateverWasThere()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        var otherChain = chain.Address with { ChainId = Guid.NewGuid() };
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (chain.GroupKey + "a.jpg", "text"), (chain.NewVariantKey(), "text"));

        foreach (string stray in (string[])["stray", "files/stray", "directory/directory/stray", "fulcrumfs.info.tmp", "temp/stray"])
        {
            chain.GetFile(stray).ParentDirectory.Create();
            await File.WriteAllTextAsync(chain.GetFile(stray).PathExport, "stray");
        }

        await using (var otherWriter = await chain.Target.OpenWriterAsync(otherChain, BackupChainOpenMode.CreateIfMissing, default))
        {
            await writer.DeleteChainAsync(default);
            chain.Directory.Exists.ShouldBeFalse();
            chain.GetDirectory(otherChain).Exists.ShouldBeTrue();

            // It is the end of the writer, except that it can be asked again.
            await writer.DeleteChainAsync(default);
            await Should.ThrowAsync<InvalidOperationException>(async () => await writer.PutAsync(chain.NewVariantKey(), Content("x"), default));
            await Should.ThrowAsync<InvalidOperationException>(async () => await writer.FlushAsync(default));
            (await ListAsync(writer)).ShouldBeEmpty();
            writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();

            // The directory of the repository goes with the last chain in it.
            await otherWriter.DeleteChainAsync(default);
            chain.Host.Directory.IsEmpty.ShouldBeTrue();
        }

        // The first writer has nothing to do with a chain that is created in its place.
        await using var next = await chain.CreateAsync();
        await writer.DeleteChainAsync(default);
        await writer.DisposeAsync();
        (await ListAsync(next)).ShouldBe(["chain.info"]);
    }

    // --- Several calls at once ---

    [TestMethod]
    public async Task Puts_BesideFlushes_AreAllThere()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C, TimeSpan.FromSeconds(8));
        await using var writer = await chain.CreateAsync();
        string[] keys = [.. Enumerable.Range(0, 20).Select(_ => chain.NewVariantKey())];
        int remaining = 8;

        // Each task puts the same keys again and again, so that a put often takes the place of one that a flush is just moving.
        var puts = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            for (int round = 0; round < 5; round++)
            {
                foreach (string key in keys.Skip(i).Concat(keys.Take(i)))
                    await writer.PutAsync(key, Content($"{i} {round}"), default);
            }

            Interlocked.Decrement(ref remaining);
        }));

        var flushes = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            while (Volatile.Read(ref remaining) > 0)
                await writer.FlushAsync(default);
        }));

        await Task.WhenAll([.. puts, .. flushes]);
        await writer.FlushAsync(default);
        chain.TempFiles.ShouldBeEmpty();
        (await ListAsync(writer, "files/")).ShouldBe(keys, ignoreOrder: true);

        foreach (string key in keys)
        {
            string text = await ReadAsync(writer, key);
            text.ShouldMatch("^[0-7] [0-4]$");
            (await writer.TryGetInfoAsync(key, default)).ShouldNotBeNull().Crc32C.ShouldBe(Crc32C.Compute(Encoding.UTF8.GetBytes(text)));
        }
    }

    [TestMethod]
    public async Task Dispose_WhileCallsRun_EndsThem_AndLeavesNothingInTemp()
    {
        await using var chain = new FileSystemBackupTestChain();

        for (int i = 0; i < 10; i++)
        {
            var writer = await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing);
            var calls = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
            {
                await writer.PutAsync(chain.NewVariantKey(), Content("text"), default);
                await writer.FlushAsync(default);
            })).ToArray();

            await Task.Delay(i);
            await writer.DisposeAsync();

            foreach (var call in calls)
            {
                try
                {
                    await call;
                }
                catch (ObjectDisposedException)
                {
                }
            }

            chain.TempFiles.ShouldBeEmpty();
        }
    }

    private static string Marker(string stem, string text) => $"{stem}#crc32c.{Crc32C.Compute(Encoding.UTF8.GetBytes(text)):x8}";
}
