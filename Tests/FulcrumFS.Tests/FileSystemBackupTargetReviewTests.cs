using System.ComponentModel;
using System.Diagnostics;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// The cases that the independent review of slice T1b found missing. Those that fail show a defect as it stands; the name says what should hold.
[PrefixTestClass]
[DoNotParallelize] // DurableIO.Observer is process-wide.
public sealed class FileSystemBackupTargetReviewTests
{
    private const string FullVolumeVariable = "FULCRUMFS_TEST_FULL_VOLUME";
    private const string StressVariable = "FULCRUMFS_TEST_STRESS_SECONDS";

    public required TestContext TestContext { get; set; }

    // --- Durability ---

    // A writer renames chain.info and ends before the directory is flushed. The next one sees the new content, and nothing it does makes that durable.
    [TestMethod]
    public async Task Flush_OfTheNextWriter_MakesDurableWhatItSeesOfTheOneBefore()
    {
        await using var chain = new FileSystemBackupTestChain();
        string before;

        await using (var writer = await chain.CreateAsync())
        {
            before = await ReadAsync(writer, "chain.info");

            await ObserveAsync(
                chain,
                path =>
                {
                    if (path is ".")
                        throw new IOException("The device is failing.");
                },
                () => ShouldFailAsync(
                    BackupTargetErrorKind.Unreachable, async () => await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.None, default)));
        }

        var flushes = new List<string>();

        await ObserveAsync(chain, flushes.Add, async () =>
        {
            await using var next = await chain.OpenWriterAsync();
            (await ReadAsync(next, "chain.info")).ShouldNotBe(before);
            await next.FlushAsync(default);
        });

        flushes.ShouldNotBeEmpty("the next writer shows the new chain.info, and neither its opening nor its flush has flushed anything");
    }

    // What that costs: the cursor of the repository, on another volume, goes on past a chain.info that the target can still lose.
    [TestMethod]
    public async Task Cursor_IsNotWritten_BeforeTheChainInfoThatItGoesByIsDurable()
    {
        await using var h = await BackupApplyTestHarness.CreateAsync(isFileSystem: true);
        h.AddToBase(1, "$main.txt=one");
        await h.MakeBaseAsync();
        h.Seal();

        string chain = Path.TrimEndingDirectorySeparator(
            ((FileSystemBackupTarget)h.Target).GetChain(h.Address).Directory.PathExport);
        string info = Path.Combine(chain, "chain.info");
        string asOf = BackupApplyTestHarness.Reference(2).ToString();

        // The last flush of the apply fails, after the rename of chain.info.
        DurableIO.Observer = path =>
        {
            if (Path.TrimEndingDirectorySeparator(path) == chain && File.ReadAllText(info).Contains(asOf, StringComparison.Ordinal))
                throw new IOException("The device is failing.");
        };

        try
        {
            await h.OpenOwnerAsync();
            (await h.PassAsync()).Failure.ShouldNotBeNull();
        }
        finally
        {
            DurableIO.Observer = null;
        }

        h.ReadCursor().AsOf.ShouldBe(BackupApplyTestHarness.Reference(1));
        var flushes = new List<string>();

        DurableIO.Observer = path =>
        {
            lock (flushes)
            {
                if (path.StartsWith(chain, StringComparison.Ordinal))
                    flushes.Add(path);
            }
        };

        try
        {
            await h.PassAsync();
        }
        finally
        {
            DurableIO.Observer = null;
        }

        h.ReadCursor().AsOf.ShouldBe(BackupApplyTestHarness.Reference(2));
        flushes.ShouldNotBeEmpty("the cursor has moved on by a chain.info that nothing has made durable");
    }

    // What a power loss then leaves: chain.info as it was before, if nothing has flushed it since, and a cursor that is ahead of it.
    [TestMethod]
    public async Task Target_GoesOn_AfterAPowerLossThatTookWhatTheCursorWentBy()
    {
        await using var h = await BackupApplyTestHarness.CreateAsync(isFileSystem: true);
        h.AddToBase(1, "$main.txt=one");
        await h.MakeBaseAsync();

        string chain = Path.TrimEndingDirectorySeparator(((FileSystemBackupTarget)h.Target).GetChain(h.Address).Directory.PathExport);
        string info = Path.Combine(chain, "chain.info");
        string asOf = BackupApplyTestHarness.Reference(2).ToString();
        byte[] before = await File.ReadAllBytesAsync(info);
        bool isDurable = false;
        h.Seal();

        DurableIO.Observer = path =>
        {
            if (Path.TrimEndingDirectorySeparator(path) == chain && File.ReadAllText(info).Contains(asOf, StringComparison.Ordinal))
                throw new IOException("The device is failing.");
        };

        try
        {
            await h.OpenOwnerAsync();
            (await h.PassAsync()).Failure.ShouldNotBeNull();
            DurableIO.Observer = path => isDurable |= path.StartsWith(chain, StringComparison.Ordinal);
            await h.PassAsync();
        }
        finally
        {
            DurableIO.Observer = null;
        }

        h.ReadCursor().AsOf.ShouldBe(BackupApplyTestHarness.Reference(2));

        if (!isDurable)
            await File.WriteAllBytesAsync(info, before);

        h.Seal();
        await h.OpenOwnerAsync();
        var status = await h.PassAsync();
        status.State.ShouldBe(BackupTargetState.UpToDate, status.Failure?.Message);
    }

    // --- Listings ---

    // The listing reads the directory while the file is away for its replacement, and comes to temp/replacing only once the call of the writer has ended.
    [TestMethod]
    public async Task List_ThatMissedAFileWhileItWasReplaced_HasItAlthoughTheCallOfTheWriterHasEnded()
    {
        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(30));
        string key = chain.GroupKey + "a.jpg";
        string other = chain.GroupKey + "b.jpg";
        await using var writer = await chain.CreateAsync();
        await PutAsync(writer, (key, "text"), (other, "text"));

        var file = chain.GetFile(key);
        var away = chain.Host.Directory.CombineFile("away");
        bool isAway = false;

        await using var reader = await chain.OpenObservedReaderAsync(step =>
        {
            if (step is FileSystemBackupStep.ReplacementsRead && !isAway)
            {
                // The listing has begun.
                writer.Replacements.Announce(key);
                file.MoveTo(away);
                isAway = true;
            }
            else if (step is FileSystemBackupStep.Looked && away.Exists)
            {
                // It has read the directory. The rename ends, and then the call.
                away.MoveTo(file);
                writer.Replacements.End();
            }
        });

        (await ListAsync(reader, chain.GroupKey)).ShouldBe([key, other]);
        isAway.ShouldBeTrue();
    }

    // The same by luck, and a look at one key beside it: run with the number of seconds in the variable.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task Stress_ListingsAndLooks_NeverMissOrDoubleAKeyThatIsReplaced()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(StressVariable), out int seconds))
            throw new AssertInconclusiveException($"The variable {StressVariable} has no number of seconds.");

        await using var chain = new FileSystemBackupTestChain(accessWait: TimeSpan.FromSeconds(8));
        await using var writer = await chain.CreateAsync();
        string[] keys = [.. Enumerable.Range(0, 2000).Select(_ => BackupChainLayout.GetIndeterminateKey(Guid.NewGuid())).Order(StringComparer.Ordinal)];
        await PutAsync(writer, [.. keys.Select(k => (k, string.Empty))]);

        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        int replaced = 0, commits = 0, lists = 0, looks = 0, missedInList = 0, doubled = 0, missedLooks = 0, listsWithMiss = 0;

        var replacing = Task.Run(async () =>
        {
            var random = new Random(1);

            while (!end.IsCancellationRequested)
            {
                await PutAsync(writer, [.. Enumerable.Range(0, 5).Select(_ => (keys[random.Next(keys.Length)], string.Empty)).Distinct()]);
                replaced += 5;
                await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.None, default);
                commits++;
            }
        });

        var listing = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            await using var reader = await chain.OpenReaderAsync();

            while (!replacing.IsCompleted)
            {
                string[] listed = await ListAsync(reader, "indeterminate/");
                int missing = keys.Except(listed).Count();
                Interlocked.Increment(ref lists);
                Interlocked.Add(ref missedInList, missing);
                Interlocked.Add(ref listsWithMiss, missing > 0 ? 1 : 0);
                Interlocked.Add(ref doubled, listed.Length - listed.Distinct().Count());
            }
        }));

        var looking = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await using var reader = await chain.OpenReaderAsync();

            while (!replacing.IsCompleted)
            {
                if ((await ListChainsAsync(chain.Target)).Length is 0)
                    Interlocked.Increment(ref missedLooks);

                Interlocked.Increment(ref looks);
            }
        }));

        await Task.WhenAll([replacing, .. listing, .. looking]);

        string result = $"replaced {replaced}, commits {commits}; lists {lists}, with a miss {listsWithMiss}, keys missed {missedInList}, doubled {doubled}; " +
            $"looks {looks}, missed {missedLooks}";
        TestContext.WriteLine(result);
        (missedInList + doubled + missedLooks).ShouldBe(0, result);
    }

    // --- The lease ---

    [TestMethod]
    public async Task Lease_WhoseLockFileWasDeletedBySomebody_IsLost_OnceAnotherWriterHasTheChain()
    {
        if (OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("A file that is open can only be deleted from under its name on Unix.");

        await using var chain = new FileSystemBackupTestChain();
        await using var first = await chain.CreateAsync();
        chain.GetFile("fulcrumfs.lock").Delete();

        await using var second = await chain.OpenWriterAsync();
        await PutAsync(second, (chain.NewVariantKey(), "second"));

        await ShouldFailAsync(BackupTargetErrorKind.LeaseLost, () => PutAsync(first, (chain.NewVariantKey(), "first")));
    }

    // --- The removal of a chain ---

    [TestMethod]
    public async Task DeleteChain_DeletesALinkToADirectory_AndNothingThatTheLinkLeadsTo()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        var outside = chain.Host.Directory.CombineDirectory("outside");
        outside.Create();
        string precious = outside.CombineFile("precious").PathExport;
        await File.WriteAllTextAsync(precious, "text");
        string link = Path.Combine(chain.Directory.PathDisplay, "link");

        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(
                new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, outside.PathDisplay]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
            await process.WaitForExitAsync();
        }
        else
        {
            Directory.CreateSymbolicLink(link, outside.PathExport);
        }

        Directory.Exists(link).ShouldBeTrue();
        string? failure = null;

        try
        {
            await writer.DeleteChainAsync(default);
        }
        catch (BackupTargetException ex)
        {
            failure = ex.Message;
        }

        File.Exists(precious).ShouldBeTrue($"the removal went through the link; it failed: {failure ?? "no"}");
        failure.ShouldBeNull();
        chain.Directory.Exists.ShouldBeFalse();
    }

    // --- Checksums ---

    // Somebody has deleted a damaged data file by hand, and the next put brings it again.
    [TestMethod]
    public async Task Checksum_ThatIsLeftWithoutItsFile_IsNotGivenForTheNextOne()
    {
        await using var chain = new FileSystemBackupTestChain(BackupChecksum.Crc32C);
        string key = chain.GroupKey + "a.jpg";

        await using (var writer = await chain.CreateAsync())
            await PutAsync(writer, (key, "before"));

        chain.GetFile(key).Delete();

        await using var next = await new FileSystemBackupTarget(chain.Host.Directory).OpenWriterAsync(chain.Address, BackupChainOpenMode.Existing, default);
        await PutAsync(next, (key, "after"));

        if ((await next.TryGetInfoAsync(key, default)).ShouldNotBeNull().Crc32C is { } checksum)
            checksum.ShouldBe(Crc32C.Compute("after"u8));
    }

    // --- Faults ---

    // The form in which the path library throws a flush that fails on Windows: the code is in the inner exception.
    //
    // Singulink.IO.FileSystem 3.5.0 has the code there alone, and so a full disk is taken for a target that cannot be reached. That is not worked around here.
    // From 3.5.1 on the HResult has it as well, as that of every other call, which is what the exception below has.
    [TestMethod]
    [OSCondition(
        ConditionMode.Exclude,
        OperatingSystems.Windows,
        IgnoreMessage = "waits for Singulink.IO.FileSystem 3.5.1: a failed flush carries the HResult of its error")]
    public void Flush_ThatFailsForAFullDisk_IsOutOfSpace()
    {
        RepoOwnerTestHarness.RequireWindows("The form of the exception");

        foreach (int error in (int[])[112, 39])
        {
            var exception = new IOException("FlushFileBuffers failed.", new Win32Exception(error)) { HResult = unchecked((int)0x80070000) | error };
            FileSystemBackupErrors.Create("It failed.", exception).Kind.ShouldBe(BackupTargetErrorKind.OutOfSpace);
        }
    }

    // The reserve that the plan recommends (section 19, item 36) was measured at 4 KiB. The variable names a directory on a small volume to fill.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task FullVolume_WithAFewFreeBlocks_TakesTheCommitThatATrimBeginsWith(int freeBlocks)
    {
        if (Environment.GetEnvironmentVariable(FullVolumeVariable) is not { Length: > 0 } path)
            throw new AssertInconclusiveException($"The variable {FullVolumeVariable} does not name a directory on a small volume to fill.");

        var directory = DirectoryPath.ParseAbsolute(path, PathOptions.None).CombineDirectory(Guid.NewGuid().ToString("N"));
        directory.Create();

        try
        {
            var address = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
            await using var writer = await new FileSystemBackupTarget(directory).OpenWriterAsync(address, BackupChainOpenMode.CreateIfMissing, default);
            string tag = await writer.CommitAsync("chain.info", Content(new string('a', 700)), BackupCondition.MustNotExist, default);
            var fillers = new List<string>();

            try
            {
                while (true)
                {
                    string filler = Path.Combine(directory.PathDisplay, $"filler{fillers.Count}");
                    fillers.Add(filler);
                    await File.WriteAllBytesAsync(filler, new byte[4096]);
                }
            }
            catch (IOException)
            {
            }

            // The last one has no content.
            foreach (string filler in fillers.TakeLast(1 + freeBlocks))
                File.Delete(filler);

            await writer.CommitAsync("chain.info", Content(new string('b', 700)), BackupCondition.MustMatch(tag), default);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // --- Names ---

    [TestMethod]
    [DataRow("\u03C2", "\u03C3")]
    [DataRow("\u017F", "s")]
    [DataRow("\u0131", "i")]
    [DataRow("\u00B5", "\u03BC")]
    [DataRow("\u1C80", "\u0432")]
    public async Task Keys_ThatAreTheirOwnLowerCase_AreKeptApart(string first, string second)
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string[] keys = [chain.GroupKey + "a." + first, chain.GroupKey + "a." + second];
        keys.ShouldAllBe(k => BackupChainLayout.IsKey(k));

        await PutAsync(writer, (keys[0], "first"));
        await PutAsync(writer, (keys[1], "second"));
        (await ListAsync(writer, "files/")).ShouldBe(keys, ignoreOrder: true);
        (await ReadAsync(writer, keys[0])).ShouldBe("first");
    }

    [TestMethod]
    public async Task Keys_WithNamesThatAPlatformReserves_AreFilesLikeOthers()
    {
        await using var chain = new FileSystemBackupTestChain();
        await using var writer = await chain.CreateAsync();
        string[] names = ["con", "con.jpg", "nul", "nul.txt", "aux", "com1.jpg", "lpt1", "conin$", "a.", "a ", " a", "a. ", "...", "a:b", "a\\b", "a*", "~1", ".x"];
        string[] keys = [.. names.Select(n => chain.GroupKey + n).Where(k => FileSystemBackupChain.IsKey(k)).OrderBy(k => k, BackupKeyOrder.Comparer)];
        TestContext.WriteLine(string.Join(" | ", keys.Select(k => k[chain.GroupKey.Length..])));

        await PutAsync(writer, [.. keys.Select(k => (k, k))]);
        (await ListAsync(writer, "files/")).ShouldBe(keys);

        foreach (string key in keys)
            (await ReadAsync(writer, key)).ShouldBe(key);

        (await writer.DeleteAsync(keys, default)).ShouldBeEmpty();
        await writer.DeleteChainAsync(default);
        chain.Directory.Exists.ShouldBeFalse();
    }

    // Format version 2 took any extension that a path can have, and NTFS keeps a name that is not well-formed text as it is.
    [TestMethod]
    public void MainFile_WithAnExtensionThatVersion2Took_IsStillAMainFile()
    {
        string name = $"$main.a{(char)0xD83D}";
        PathFormat.Universal.IsValidExtension(name.AsSpan(5)).ShouldBeTrue();
        RepoGroupEntry.Parse(name).Kind.ShouldBe(RepoGroupEntryKind.Main);
    }

    // Runs a call with an observer of the flushes in the chain, given relative to it.
    private static async Task ObserveAsync(FileSystemBackupTestChain chain, Action<string> observer, Func<Task> call)
    {
        string root = Path.TrimEndingDirectorySeparator(chain.Directory.PathExport);

        DurableIO.Observer = path =>
        {
            if (path.StartsWith(root, StringComparison.Ordinal))
                observer(Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(path)).Replace('\\', '/'));
        };

        try
        {
            await call();
        }
        finally
        {
            DurableIO.Observer = null;
        }
    }
}
