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
        chain.Directory.CombineDirectory("temp").GetChildEntries().Select(e => e.Name).ShouldBe(["replacing"]);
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
    [DataRow("info")]
    [DataRow("list")]
    [DataRow("read")]
    [DataRow("put")]
    [DataRow("flush")]
    [DataRow("commit")]
    [DataRow("delete")]
    [DataRow("delete chain")]
    public async Task Lease_ThatIsLost_IsNoticedByTheNextCall_WhicheverItIs(string call)
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));

        LoseLease(chain, writer);
        await using var next = await chain.OpenWriterAsync();

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () =>
        {
            Task task = call switch
            {
                "info" => writer.TryGetInfoAsync(key, default).AsTask(),
                "list" => ListAsync(writer),
                "read" => ReadAsync(writer, key),
                "put" => writer.PutAsync(key, Content("new"), default).AsTask(),
                "flush" => writer.FlushAsync(default).AsTask(),
                "commit" => writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.None, default).AsTask(),
                "delete" => writer.DeleteAsync([key], default).AsTask(),
                _ => writer.DeleteChainAsync(default).AsTask(),
            };

            await task;
        });

        await Task.Delay(Timeout.InfiniteTimeSpan, writer.LeaseLost).WaitAsync(TimeSpan.FromMinutes(1)).ContinueWith(_ => { }, TaskScheduler.Default);
        writer.LeaseLost.IsCancellationRequested.ShouldBeTrue();
        next.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        (await ReadAsync(next, key)).ShouldBe("text");
    }

    // The writer waits for a file that somebody holds open, and its lease goes meanwhile. What is there by the time the file is let go can be the next writer's.
    [TestMethod]
    [DataRow("flush")]
    [DataRow("commit")]
    [DataRow("delete")]
    public async Task Lease_ThatIsLostWhileACallWaitsForAFile_LeavesTheFileAsItIs(string call)
    {
        RepoOwnerTestHarness.RequireWindows("An open file keeps itself from being replaced and deleted");

        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(30));
        var observer = new ChangeObserver(chain);
        await using var writer = await chain.CreateAsync();
        string key = call is "commit" ? BackupChainLayout.GetPlanKey(1) : chain.NewVariantKey();
        string tag = string.Empty;

        if (call is "commit")
            tag = await writer.CommitAsync(key, Content("before"), BackupCondition.MustNotExist, default);
        else
            await PutAsync(writer, (key, "before"));

        if (call is "flush")
            await writer.PutAsync(key, Content("after"), default);

        // The first attempt is the first or the second change of each call, and the third one is an attempt that fails too.
        using (var stream = chain.GetFile(key).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            observer.Changing = change =>
            {
                if (change is 3)
                    LoseLease(chain, writer);
                else if (change is 4)
                    stream.Dispose();
            };

            await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () =>
            {
                Task task = call switch
                {
                    "flush" => writer.FlushAsync(default).AsTask(),
                    "commit" => writer.CommitAsync(key, Content("after"), BackupCondition.MustMatch(tag), default).AsTask(),
                    _ => writer.DeleteAsync([key], default).AsTask(),
                };

                await task;
            });
        }

        await using var next = await chain.OpenWriterAsync();
        (await next.TryGetInfoAsync(key, default)).ShouldNotBeNull();
        (await ReadAsync(next, key)).ShouldBe("before");
        observer.ChangeCount.ShouldBe(3);
    }

    // No waiting is needed for that. The change that is just being made when the lease goes is made, and none after it.
    [TestMethod]
    [DataRow(BackupChecksum.None)]
    [DataRow(BackupChecksum.Crc32C)]
    public async Task Flush_WhoseLeaseIsLostAtOneOfItsPuts_PlacesNothingMore(BackupChecksum checksum)
    {
        await using var chain = new FileSystemBackupTestChain(checksum);
        var observer = new ChangeObserver(chain);
        await using var writer = await chain.CreateAsync();
        string[] keys = [.. Enumerable.Range(0, 4).Select(i => $"{chain.GroupKey}{i}.jpg")];

        // So that the directory is there, and the first change is the move of a file.
        await PutAsync(writer, (chain.GroupKey + "first.jpg", "text"));
        string[] entries = chain.Entries;

        foreach (string key in keys)
            await writer.PutAsync(key, Content("text"), default);

        observer.Changing = change =>
        {
            if (change is 1)
                LoseLease(chain, writer);
        };

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.FlushAsync(default));

        // Without its checksum, which could be taken for that of a file of the next writer.
        string[] added = [.. chain.Entries.Except(entries).Where(e => e.StartsWith("files/", StringComparison.Ordinal))];
        added.Length.ShouldBe(1, string.Join(' ', added));
        keys.ShouldContain(added[0]);
        observer.ChangeCount.ShouldBe(1);
    }

    // A commit without a condition first tries whether the key is new, and then replaces what is there.
    [TestMethod]
    public async Task Commit_WhoseLeaseIsLostBetweenItsMoves_ReplacesNothing()
    {
        await using var chain = new FileSystemBackupTestChain();
        var observer = new ChangeObserver(chain);
        await using var writer = await chain.CreateAsync();
        string key = BackupChainLayout.GetPlanKey(1);
        await writer.CommitAsync(key, Content("before"), BackupCondition.MustNotExist, default);

        // The first change is the file under temp/.
        observer.Changing = change =>
        {
            if (change is 2)
                LoseLease(chain, writer);
        };

        await ShouldFailAsync(
            BackupTargetErrorKind.LeaseLost, async () => await writer.CommitAsync(key, Content("after"), BackupCondition.None, default));

        await using var next = await chain.OpenWriterAsync();
        (await ReadAsync(next, key)).ShouldBe("before");
        observer.ChangeCount.ShouldBe(2);
    }

    [TestMethod]
    [DataRow(BackupChecksum.None)]
    [DataRow(BackupChecksum.Crc32C)]
    public async Task Delete_WhoseLeaseIsLostAtAnyOfItsFiles_DeletesNothingMore(BackupChecksum checksum)
    {
        // For each key its checksum, if it has one, and its file. The groups, which are empty then, come at the end.
        int fileCount = checksum is BackupChecksum.None ? 3 : 6;

        for (int lostAt = 1; lostAt <= fileCount; lostAt++)
        {
            await using var chain = new FileSystemBackupTestChain(checksum);
            var observer = new ChangeObserver(chain);
            await using var writer = await chain.CreateAsync();
            string[] keys = [chain.NewVariantKey(), chain.NewVariantKey(), chain.NewVariantKey()];

            foreach (string key in keys)
                await PutAsync(writer, (key, "text"));

            string[] entries = chain.Entries;
            string[]? left = null;

            observer.Changing = change =>
            {
                if (change != lostAt)
                    return;

                LoseLease(chain, writer);
                left = chain.Entries;
            };

            await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.DeleteAsync(keys, default));
            observer.ChangeCount.ShouldBe(lostAt);
            left.ShouldNotBeNull().Except(chain.Entries).Count().ShouldBe(1, $"lost at {lostAt}");
            entries.Except(chain.Entries).Where(e => e.StartsWith("files/", StringComparison.Ordinal)).Count().ShouldBe(lostAt);
        }
    }

    // The next writer names in the same file what it replaces itself.
    [TestMethod]
    public async Task Lease_ThatIsLostDuringAReplacement_LeavesWhatIsSaidOfReplacementsAsItIs()
    {
        await using var chain = new FileSystemBackupTestChain();
        var observer = new ChangeObserver(chain);
        await using var writer = await chain.CreateAsync();
        string[] keys = [chain.NewVariantKey(), chain.NewVariantKey()];
        await PutAsync(writer, (keys[0], "before"), (keys[1], "before"));

        foreach (string key in keys)
            await writer.PutAsync(key, Content("after"), default);

        // The first change is the try whether the key is new.
        observer.Changing = change =>
        {
            if (change is 2)
                LoseLease(chain, writer);
        };

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, async () => await writer.FlushAsync(default));
        observer.ChangeCount.ShouldBe(2);

        var replacements = ReadReplacements(chain);
        replacements.IsUnderWay.ShouldBeTrue();
        replacements.Count.ShouldBe(1);

        // Whoever reads is not kept from it, and the next writer puts it right.
        await using var reader = await chain.OpenReaderAsync();

        foreach (string key in keys)
            await ReadAsync(reader, key);

        await using var next = await chain.OpenWriterAsync();
        ReadReplacements(chain).IsUnderWay.ShouldBeFalse();
    }

    // What the writer gives up itself is not lost, whatever is being read at that moment.
    [TestMethod]
    public async Task Lease_ThatIsGivenUpWhileCallsRun_IsNotLost()
    {
        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();

        for (int i = 0; i < 20; i++)
        {
            var writer = await chain.OpenWriterAsync();
            var reading = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (true)
                    await writer.TryGetInfoAsync(chain.GroupKey + "a.jpg", default);
            })).ToArray();

            await Task.Delay(5);
            await writer.DisposeAsync();

            foreach (var task in reading)
                await Should.ThrowAsync<ObjectDisposedException>(() => task);

            writer.LeaseLost.IsCancellationRequested.ShouldBeFalse();
        }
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
            for (int round = 0; round < 20; round++)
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
        RepoOwnerTestHarness.RequireWindows("Elsewhere a name is always there while its file is replaced");

        await using var chain = new FileSystemBackupTestChain(
            hasChecksums ? BackupChecksum.Crc32C : BackupChecksum.None, accessWait: TimeSpan.FromSeconds(30));
        string key = chain.GroupKey + "a.jpg";
        string otherKey = chain.GroupKey + "b.jpg";

        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (key, "text"), (otherKey, "other"));
        await using var reader = await chain.OpenReaderAsync();
        var away = chain.Host.Directory.CombineFile("away");

        writer.Replacements.Announce(key);
        chain.GetFile(key).MoveTo(away);

        // What is not being replaced is read at once, and is missing at once.
        (await ReadAsync(reader, otherKey)).ShouldBe("other");
        (await reader.TryGetInfoAsync(chain.GroupKey + "c.jpg", default)).ShouldBeNull();
        await ShouldFailAsync(BackupTargetErrorKind.NotFound, () => ReadAsync(reader, chain.GroupKey + "c.jpg"));

        var read = Task.Run(() => ReadAsync(reader, key));
        var info = Task.Run(async () => await reader.TryGetInfoAsync(key, default));
        var list = Task.Run(() => ListAsync(reader));
        var listOfGroup = Task.Run(() => ListAsync(reader, chain.GroupKey));
        await ShouldWaitAsync(read, info, list, listOfGroup);

        away.MoveTo(chain.GetFile(key));
        (await read).ShouldBe("text");
        (await info).ShouldNotBeNull().Length.ShouldBe(4);
        (await list).ShouldBe(["chain.info", key, otherKey]);
        (await listOfGroup).ShouldBe([key, otherKey]);

        // The same with what makes it a chain.
        writer.Replacements.Announce("chain.info");
        chain.GetFile("chain.info").MoveTo(away);

        var chainInfo = Task.Run(async () => await reader.TryGetInfoAsync("chain.info", default));
        list = Task.Run(() => ListAsync(reader));
        var listOfChains = Task.Run(() => ListChainsAsync(chain.Target));
        var open = Task.Run(() => ShouldFailAsync(BackupTargetErrorKind.LeaseHeld, () => chain.OpenWriterAsync()));
        await ShouldWaitAsync(chainInfo, list, listOfChains, open);

        away.MoveTo(chain.GetFile("chain.info"));
        (await chainInfo).ShouldNotBeNull().Tag.ShouldNotBeNull();
        (await list).ShouldBe(["chain.info", key, otherKey]);
        (await listOfChains).ShouldBe([chain.Address]);
        await open;

        static async Task ShouldWaitAsync(params Task[] tasks)
        {
            await Task.Delay(300);
            tasks.ShouldAllBe(t => !t.IsCompleted);
        }
    }

    // A key that is being replaced was there before. So whoever cannot find it for all of the access wait must not say that it is missing, which means
    // something: that a manifest was trimmed or that a file was deleted.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reading_OfAKeyWhoseReplacementDoesNotEnd_Fails_AndNeverSaysThatItIsMissing(bool isInterrupted)
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere a name is always there while its file is replaced");

        await using var chain = new FileSystemBackupTestChain();
        string planKey = BackupChainLayout.GetPlanKey(1);
        var writer = await chain.CreateAsync();
        await PutAsync(writer, (chain.GroupKey + "a.jpg", "text"));
        await writer.CommitAsync(planKey, Content("plan"), BackupCondition.MustNotExist, default);
        await using var reader = await chain.OpenReaderAsync();
        var away = chain.Host.Directory.CombineFile("away");

        try
        {
            foreach (string key in (string[])[chain.GroupKey + "a.jpg", planKey, "chain.info"])
            {
                writer.Replacements.Announce(key);
                chain.GetFile(key).MoveTo(away);

                if (isInterrupted)
                    await writer.AbandonAsync();

                await ShouldFailAsync(BackupTargetErrorKind.Unreachable, async () => await reader.TryGetInfoAsync(key, default));
                await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ReadAsync(reader, key));
                await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListAsync(reader));

                if (key is "chain.info")
                {
                    // It is listed, since whoever reads it is told what is wrong.
                    (await ListChainsAsync(chain.Target)).ShouldBe([chain.Address]);
                    await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => chain.OpenWriterAsync());
                }

                // Once it is there it is found, whatever the writer has left behind.
                away.MoveTo(chain.GetFile(key));
                (await ListAsync(reader)).ShouldBe([planKey, "chain.info", chain.GroupKey + "a.jpg"]);
                ReadReplacements(chain).IsReplacing(key).ShouldBeTrue();

                // Nothing is under way for the next writer.
                if (isInterrupted)
                {
                    writer = await chain.OpenWriterAsync();
                    ReadReplacements(chain).IsUnderWay.ShouldBeFalse();
                }
            }
        }
        finally
        {
            await writer.DisposeAsync();
        }
    }

    // What is announced as being replaced has to be there, since a reader goes by that. A commit without a condition can be of a key that is new.
    [TestMethod]
    public async Task Commit_WithoutACondition_AnnouncesOnlyAKeyThatIsThere()
    {
        await using var chain = new FileSystemBackupTestChain();
        string key = BackupChainLayout.GetPlanKey(1);
        await using var writer = await chain.CreateAsync();

        await writer.CommitAsync(key, Content("1"), BackupCondition.None, default);
        ReadReplacements(chain).Keys.ShouldNotContain(key);
        await writer.CommitAsync(key, Content("2"), BackupCondition.None, default);
        ReadReplacements(chain).Keys.ShouldContain(key);
        (await ReadAsync(writer, key)).ShouldBe("2");
    }

    // Access that is denied for a moment, as it is to what is in a directory that is just being deleted.
    [TestMethod]
    public async Task Reading_ThatIsDeniedForAMoment_IsMadeAgain()
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere access that is denied stays so");

        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C, accessWait: TimeSpan.FromSeconds(30));
        string key = chain.GroupKey + "a.jpg";
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (key, "text"));
        await using var reader = await chain.OpenReaderAsync();
        Task[] tasks;
        Task<string> read;
        Task<string[]> list;
        Task<BackupObjectInfo?> info;

        using (JournalTestSupport.DenyAccess(chain.GetFile(key).ParentDirectory))
        {
            read = Task.Run(() => ReadAsync(reader, key));
            list = Task.Run(() => ListAsync(reader));
            info = Task.Run(async () => await reader.TryGetInfoAsync(key, default));
            tasks = [read, list, info];
            await Task.Delay(300);
            tasks.ShouldAllBe(t => !t.IsCompleted);
        }

        (await read).ShouldBe("text");
        (await list).ShouldBe(["chain.info", key]);
        (await info).ShouldNotBeNull().Length.ShouldBe(4);
    }

    // --- What is being replaced ---

    [TestMethod]
    public async Task Replacements_SayWhatWasReplacedBetweenTwoReadings()
    {
        await using var chain = new FileSystemBackupTestChain();
        ReadReplacements(chain).ShouldBe(FileSystemBackupReplacements.None);
        var writer = await chain.CreateAsync();
        var first = ReadReplacements(chain);
        first.IsAsOf(ReadReplacements(chain)).ShouldBeTrue();
        ShouldBeKnown(first, first, []);

        writer.Replacements.Announce("a");
        var second = ReadReplacements(chain);
        second.IsReplacing("a").ShouldBeTrue();
        second.IsAsOf(first).ShouldBeFalse();
        ShouldBeKnown(second, first, ["a"]);

        // One that is under way at a reading can have been away after it.
        ShouldBeKnown(second, second, ["a"]);
        writer.Replacements.Announce("ü/2");
        writer.Replacements.End();
        var third = ReadReplacements(chain);
        third.IsUnderWay.ShouldBeFalse();
        ShouldBeKnown(third, first, ["a", "ü/2"]);
        ShouldBeKnown(third, second, ["a", "ü/2"]);
        ShouldBeKnown(third, third, []);

        // Another writer has replaced nothing yet, but nobody knows what the one before it did last.
        await writer.DisposeAsync();
        await using var next = await chain.OpenWriterAsync();
        ReadReplacements(chain).GetKeysSince(third, out bool isKnown);
        isKnown.ShouldBeFalse();

        static void ShouldBeKnown(FileSystemBackupReplacements later, FileSystemBackupReplacements earlier, string[] keys)
        {
            later.GetKeysSince(earlier, out bool isKnown).ToArray().ShouldBe(keys);
            isKnown.ShouldBeTrue();
        }
    }

    // Somebody has locked a part of the file for a moment, so that it cannot be written.
    [TestMethod]
    public async Task Replacements_WhoseEndCannotBeWritten_SayItAtTheNextChance()
    {
        if (!OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("A lock on a part of a file keeps others from writing it only on Windows.");

        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));
        writer.Replacements.Announce(key);

        using (var stream = chain.GetFile("temp/replacing").OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Lock(0, 1);
            Should.Throw<IOException>(writer.Replacements.End);
            stream.Unlock(0, 1);
        }

        ReadReplacements(chain).IsReplacing(key).ShouldBeTrue();
        await writer.FlushAsync(default);
        ReadReplacements(chain).IsUnderWay.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Replacements_NeedNoNewSpace_AndKeepTheLastKeys()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        var file = chain.GetFile("temp/replacing");
        var first = ReadReplacements(chain);
        string[] keys = [.. Enumerable.Range(0, 20_000).Select(i => $"key {i}")];

        for (int i = 0; i < keys.Length; i++)
        {
            writer.Replacements.Announce(keys[i]);

            if (i % 1000 is not 0)
                continue;

            file.Length.ShouldBe(FileSystemBackupReplacementsFile.FileLength);
            var read = ReadReplacements(chain);
            read.Count.ShouldBe(i + 1);
            read.Keys.Length.ShouldBeGreaterThan(Math.Min(i, 1000));
            read.Keys.ShouldBe(keys[(i + 1 - read.Keys.Length)..(i + 1)]);
        }

        ReadReplacements(chain).GetKeysSince(first, out bool isKnown);
        isKnown.ShouldBeFalse();
    }

    // A write that a crash has cut short, and a file that is only being created, name nothing that is being replaced.
    [TestMethod]
    public async Task Replacements_ThatCannotBeRead_StopNobody()
    {
        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();
        var file = chain.GetFile("temp/replacing");
        byte[] content = await File.ReadAllBytesAsync(file.PathExport);

        foreach (byte[] wrong in (byte[][])[[], content[..100], [.. content.Select((b, i) => i is 8 ? (byte)~b : b)], new byte[content.Length]])
        {
            await File.WriteAllBytesAsync(file.PathExport, wrong);
            ReadReplacements(chain).ShouldBe(FileSystemBackupReplacements.None);

            await using var reader = await chain.OpenReaderAsync();
            (await ListAsync(reader)).ShouldBe(["chain.info"]);
            await using var writer = await chain.OpenWriterAsync();
            ReadReplacements(chain).WriterId.ShouldNotBe(Guid.Empty);
            file.Length.ShouldBe(content.Length);
        }
    }

    // A look falls into one replacement and the next look into another, and each has ended when the reader comes to see what is being replaced.
    [TestMethod]
    [DataRow("info")]
    [DataRow("content")]
    [DataRow("chain.info")]
    public async Task Look_AcrossTwoReplacements_FindsTheFile(string what)
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere a name is always there while its file is replaced");

        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(30));
        string key = what is "chain.info" ? what : chain.GroupKey + "a.jpg";
        await using var writer = await chain.CreateAsync();

        if (what is not "chain.info")
            await PutAsync(writer, (key, "text"));

        var file = chain.GetFile(key);
        var away = chain.Host.Directory.CombineFile("away");
        int looks = 0;

        void Begin()
        {
            writer.Replacements.Announce(key);
            file.MoveTo(away);
        }

        // The first three looks fall into one replacement each, of which the reader sees that they have ended.
        await using var reader = await chain.OpenObservedReaderAsync(step =>
        {
            if (step is FileSystemBackupStep.Looked)
            {
                looks++;
                away.MoveTo(file);
                writer.Replacements.End();
            }
            else if (looks < 3)
            {
                Begin();
            }
        });

        Begin();

        if (what is "content")
            (await ReadAsync(reader, key)).ShouldBe("text");
        else
            (await reader.TryGetInfoAsync(key, default)).ShouldNotBeNull();

        looks.ShouldBe(3);
    }

    // Another writer opens the chain and replaces the file between two looks, so that the numbers of what was replaced begin again.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Look_AcrossTwoWriters_FindsTheFile(bool isInterrupted)
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere a name is always there while its file is replaced");

        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(30));
        string key = chain.GroupKey + "a.jpg";
        var writer = await chain.CreateAsync();
        await PutAsync(writer, (key, "text"));

        var file = chain.GetFile(key);
        var away = chain.Host.Directory.CombineFile("away");
        int steps = 0;

        void Begin()
        {
            writer.Replacements.Announce(key);
            file.MoveTo(away);
        }

        void End()
        {
            away.MoveTo(file);

            if (!isInterrupted)
                writer.Replacements.End();
        }

        await using var reader = await chain.OpenObservedReaderAsync(_ =>
        {
            // After the first look, after it was read what is being replaced, and after the second look.
            switch (++steps)
            {
                case 1:
                    End();
                    break;
                case 2:
                    writer.AbandonAsync().AsTask().GetAwaiter().GetResult();
                    writer = chain.OpenWriterAsync().GetAwaiter().GetResult();
                    Begin();
                    break;
                case 3:
                    End();
                    writer.Replacements.End();
                    break;
            }
        });

        Begin();

        // A writer that ended in the middle leaves it as if the replacement was still under way, and then the look is made after a wait and finds the file.
        (await reader.TryGetInfoAsync(key, default)).ShouldNotBeNull().Length.ShouldBe(4);
        steps.ShouldBeGreaterThan(1);
        await writer.DisposeAsync();
    }

    // The listing reads a directory while files of it are away, one after the other, and the calls of the writer have ended when it comes to see that.
    [TestMethod]
    [DataRow(1)]
    [DataRow(100)]
    public async Task List_FindsWhatWasReplacedMeanwhile_HoweverMuchItWas(int count)
    {
        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(30));
        await using var writer = await chain.CreateAsync();
        string[] keys = [.. Enumerable.Range(0, 200).Select(_ => BackupChainLayout.GetIndeterminateKey(Guid.NewGuid())).Order(StringComparer.Ordinal)];
        await PutAsync(writer, [.. keys.Select(k => (k, string.Empty))]);
        var away = chain.Host.Directory.CombineDirectory("away");
        away.Create();
        MoveAway();

        await using var reader = await chain.OpenObservedReaderAsync(step =>
        {
            if (step is not FileSystemBackupStep.Looked || away.IsEmpty)
                return;

            foreach (string key in keys[..count])
            {
                writer.Replacements.Announce(key);
                GetPlaceAway(key).MoveTo(chain.GetFile(key));
            }

            writer.Replacements.End();
        });

        (await ListAsync(reader, "indeterminate/")).ShouldBe(keys);
        away.IsEmpty.ShouldBeTrue();

        void MoveAway()
        {
            foreach (string key in keys[..count])
                chain.GetFile(key).MoveTo(GetPlaceAway(key));
        }

        IAbsoluteFilePath GetPlaceAway(string key) => away.CombineFile(chain.GetFile(key).Name);
    }

    // More than the file has room for, so that it cannot be known what the listing has missed. It is made again, and fails if that goes on.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task List_ThatCannotKnowWhatItMissed_IsMadeAgain(bool goesOn)
    {
        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(goesOn ? 0 : 30));
        await using var writer = await chain.CreateAsync();
        string key = BackupChainLayout.GetIndeterminateKey(Guid.NewGuid());
        await PutAsync(writer, (key, string.Empty));
        var away = chain.Host.Directory.CombineFile("away");
        chain.GetFile(key).MoveTo(away);
        int looks = 0;

        await using var reader = await chain.OpenObservedReaderAsync(step =>
        {
            if (step is not FileSystemBackupStep.Looked || (looks > 0 && !goesOn))
                return;

            if (looks++ is 0)
            {
                writer.Replacements.Announce(key);
                away.MoveTo(chain.GetFile(key));
            }

            for (int i = 0; i < FileSystemBackupReplacementsFile.FileLength / 10; i++)
                writer.Replacements.Announce("0123456789");

            writer.Replacements.End();
        });

        if (goesOn)
            (await ShouldFailAsync(BackupTargetErrorKind.Unreachable, () => ListAsync(reader, "indeterminate/"))).Message.ShouldContain("being replaced");
        else
            (await ListAsync(reader, "indeterminate/")).ShouldBe([key]);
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

    // The look for chain.info waits, and the wait for the lease does not begin that anew.
    [TestMethod]
    public async Task Open_OfAChainToWhichAccessIsDenied_WaitsForTheAccessWaitOnce()
    {
        RepoOwnerTestHarness.RequireWindows("Elsewhere access that is denied is not waited for");

        var accessWait = TimeSpan.FromSeconds(4);
        await using var chain = new FileSystemBackupTestChain(accessWait: accessWait);
        await (await chain.CreateAsync()).DisposeAsync();
        var stopwatch = Stopwatch.StartNew();

        using (JournalTestSupport.DenyAccess(chain.Directory))
            await ShouldFailAsync(BackupTargetErrorKind.AccessDenied, () => chain.OpenWriterAsync());

        stopwatch.Elapsed.ShouldBeInRange(accessWait, accessWait * 2);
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

    // --- Links that somebody has put into a chain ---

    [TestMethod]
    public async Task Links_ToDirectories_AreNoPartOfAChain()
    {
        await using var chain = new FileSystemBackupTestChain();
        var writer = await chain.CreateAsync();
        string key = chain.NewVariantKey();
        await PutAsync(writer, (key, "text"));

        // A whole tree of a chain outside, with links to it in the place of a shard, an inner shard and a group, under temp/ and beside everything.
        var other = Guid.NewGuid();
        string otherGroup = BackupChainLayout.GetGroupKey(other);
        string[] parts = otherGroup.Split('/');
        var outside = chain.Host.Directory.CombineDirectory("outside");
        var outsideGroup = outside.CombineDirectory($"{parts[1]}/{parts[2]}/{parts[3]}", PathFormat.Universal);
        outsideGroup.Create();
        var precious = outsideGroup.CombineFile("thumb.jpg");
        await File.WriteAllTextAsync(precious.PathExport, "precious");

        // Another shard for each link, so that none is in the way of another.
        var inner = chain.Directory.CombineDirectory($"files/{Shard(parts[1], 1)}", PathFormat.Universal);
        inner.Create();
        var group = chain.Directory.CombineDirectory($"files/{Shard(parts[1], 2)}/{parts[2]}", PathFormat.Universal);
        group.Create();

        if (chain.Directory.CombineDirectory($"files/{parts[1]}", PathFormat.Universal).Exists)
            throw new AssertInconclusiveException("The two files have the same shard.");

        await LinkAsync(chain.Directory.CombineDirectory($"files/{parts[1]}", PathFormat.Universal), outside.CombineDirectory(parts[1]));
        await LinkAsync(inner.CombineDirectory(parts[2]), outside.CombineDirectory($"{parts[1]}/{parts[2]}", PathFormat.Universal));
        await LinkAsync(group.CombineDirectory(parts[3]), outsideGroup);
        await LinkAsync(chain.Directory.CombineDirectory("temp/link", PathFormat.Universal), outside);
        await LinkAsync(chain.Directory.CombineDirectory("link"), outside);

        (await ListAsync(writer)).ShouldBe(["chain.info", key]);
        (await ListAsync(writer, otherGroup + "/")).ShouldBeEmpty();

        // The next writer clears temp/, and the removal of the chain deletes the rest.
        await writer.DisposeAsync();
        writer = await chain.OpenWriterAsync();
        chain.Directory.CombineDirectory("temp").GetChildEntries().Select(e => e.Name).ShouldBe(["replacing"]);
        precious.Exists.ShouldBeTrue();
        await LinkAsync(chain.Directory.CombineDirectory("temp/link", PathFormat.Universal), outside);
        await writer.DeleteChainAsync(default);
        await writer.DisposeAsync();
        chain.Directory.Exists.ShouldBeFalse();
        (await File.ReadAllTextAsync(precious.PathExport)).ShouldBe("precious");

        static string Shard(string shard, int offset) => $"{(Convert.ToInt32(shard, 16) + offset) & 0xFF:x2}";
    }

    private static async Task LinkAsync(IAbsoluteDirectoryPath link, IAbsoluteDirectoryPath target)
    {
        if (OperatingSystem.IsWindows())
        {
            // A junction, which needs no right that a symbolic link does.
            var start = new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link.PathDisplay.TrimEnd('\\'), target.PathDisplay])
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };

            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
        }
        else
        {
            Directory.CreateSymbolicLink(link.PathExport.TrimEnd('/'), target.PathExport);
        }

        link.Exists.ShouldBeTrue();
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

    // As when the volume goes and comes back. On Unix somebody can also delete the file from under its holder, which does not show at the handle.
    private static void LoseLease(FileSystemBackupTestChain chain, FileSystemBackupWriter writer)
    {
        if (OperatingSystem.IsWindows())
            writer.Lease.Dispose();
        else
            chain.GetFile("fulcrumfs.lock").Delete();
    }

    private static FileSystemBackupReplacements ReadReplacements(FileSystemBackupTestChain chain)
    {
        return FileSystemBackupReplacementsFile.Read(chain.GetFile("temp/replacing"), TimeSpan.FromMilliseconds(100));
    }

    private static string Marker(string stem, string text) => $"{stem}#crc32c.{Crc32C.Compute(Encoding.UTF8.GetBytes(text)):x8}";

    // Counts the changes that the writers make which are opened from then on, each just before it is made.
    private sealed class ChangeObserver
    {
        private Action<int>? _changing;

        public ChangeObserver(FileSystemBackupTestChain chain)
        {
            ((FileSystemBackupTarget)chain.Target).Observer = step =>
            {
                if (step is FileSystemBackupStep.Changing && _changing is not null)
                    _changing(++ChangeCount);
            };
        }

        // How many there were since Changing was set.
        public int ChangeCount { get; private set; }

        // Called with the number of each change, from 1 on.
        public Action<int> Changing
        {
            set
            {
                ChangeCount = 0;
                _changing = value;
            }
        }
    }
}
