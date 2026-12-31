using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The version 3 enumeration as an operation (the plan's section 13 and 15.1): what it lists and what it skips, its cancellation, a dispose before it
// and in the middle of it, how it holds housekeeping runs off while it reads the journal and only then, the reading made again after the lock was
// lost, the files added while it lists, and the events it raises when it ends. The flags of each state are in FileRepoEnumerateFlagsTests.
[PrefixTestClass]
public sealed class FileRepoEnumerateTests
{
    // File-system timestamps come from a coarser clock than DateTime.UtcNow (a timer tick on Windows, a jiffy on Linux), so a directory created just after
    // the test starts can carry a creation time slightly before the start time.
    private static readonly TimeSpan TimestampSlack = TimeSpan.FromSeconds(1);

    // How long a test gives something that must not happen to happen anyway.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(200);

    public required TestContext TestContext { get; set; }

    // What is listed

    [TestMethod]
    public async Task EmptyRepository_EnumeratesNothing()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();

        (await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken)).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task EveryGroup_IsListedOnce_WithTheCreationTimeOfItsDirectory_InUtc()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var start = DateTime.UtcNow;
        var files = t.Journal.CreateFiles(3);

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);
        var end = DateTime.UtcNow;

        entries.Keys.ShouldBe(files, ignoreOrder: true);

        foreach (var entry in entries.Values)
        {
            entry.CreationTimeUtc.Kind.ShouldBe(DateTimeKind.Utc);
            entry.CreationTimeUtc.ShouldBeInRange(start - TimestampSlack, end + TimestampSlack);
        }
    }

    [TestMethod]
    public async Task ThroughTheReadOnlyInterface_EveryGroupIsListed_WithTheFlagOfACommittedDeletion()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        IReadOnlyFileRepo repo = t.Repo;

        var kept = t.Journal.CreateFiles(2);
        var deleted = await t.CommitDeletionAsync();

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(repo, TestContext.CancellationToken);

        entries.Keys.ShouldBe([.. kept, deleted.Guid], ignoreOrder: true);
        entries[deleted.Guid].IsPendingDeletion.ShouldBeTrue();
        entries[deleted.Guid].IsIndeterminate.ShouldBeFalse();
        kept.ShouldAllBe(f => !entries[f].IsPendingDeletion && !entries[f].IsIndeterminate);
    }

    [TestMethod]
    public async Task EntriesOutsideTheLayout_AreSkipped()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var layout = t.Journal.Layout;
        var filesDir = layout.FilesDirectory;

        var fileId = FileId.CreateSequential();
        RepoOwnerTestHarness.CreateGroup(layout, fileId.Guid);
        var shardDir = layout.GetGroupDirectory(fileId.Guid).ParentDirectory!;

        // A foreign first-level directory holding what would otherwise be a valid group directory for another ID.
        var foreignId = FileId.CreateSecure();
        filesDir.CombineDirectory("zz", PathOptions.None).Combine(foreignId.RelativeDirectory).Create();

        // A non-GUID directory and a stray file inside a real shard, and a stray file at the top of the files directory.
        shardDir.CombineDirectory("not-a-file-id", PathOptions.None).Create();
        File.WriteAllBytes(shardDir.CombineFile(FileId.CreateSecure().ToString(), PathOptions.None).PathExport, []);
        File.WriteAllBytes(filesDir.CombineFile("readme.txt", PathOptions.None).PathExport, []);

        // A valid file ID in a shard it does not map to: the repository would never look for it there.
        FileId misplacedId;

        do
        {
            misplacedId = FileId.CreateSecure();
        }
        while (layout.GetGroupDirectory(misplacedId.Guid).ParentDirectory!.Equals(shardDir));

        shardDir.CombineDirectory(misplacedId.ToString(), PathOptions.None).Create();

        // An uppercase file ID in the shard it maps to: group directory names are always lowercase.
        var uppercaseId = FileId.CreateSecure();
        layout.GetGroupDirectory(uppercaseId.Guid).ParentDirectory!.CombineDirectory(uppercaseId.ToString().ToUpperInvariant(), PathOptions.None).Create();

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);

        entries.Keys.ShouldBe([fileId.Guid]);
    }

    [TestMethod]
    public async Task LargeRepository_IsListedWhole_AfterOneReadingOfTheJournal()
    {
        const int Count = 2_500;

        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var layout = t.Journal.Layout;
        var plain = new HashSet<Guid>();

        // Random IDs, which spread over the shards.
        for (int i = 0; i < Count; i++)
        {
            var fileGuid = FileId.CreateSecure().Guid;
            layout.GetGroupDirectory(fileGuid).Create();
            plain.Add(fileGuid);
        }

        var deleted = await t.CommitDeletionAsync();
        var (_, added) = await t.OpenAddAsync();

        int readings = 0;
        t.OnFlagsReading(() => Interlocked.Increment(ref readings));

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);

        readings.ShouldBe(1);
        entries.Count.ShouldBe(Count + 2);
        FileRepoEnumerateTestHarness.Flags(entries[deleted.Guid]).ShouldBe("P");
        FileRepoEnumerateTestHarness.Flags(entries[added]).ShouldBe("I");
        plain.ShouldAllBe(f => !entries[f].IsPendingDeletion && !entries[f].IsIndeterminate);
    }

    [TestMethod]
    public async Task FileAddedAfterTheReading_IsIndeterminate_EvenOnceItsTransactionHasCommitted()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var before = h.CreateFile();

        // What an enumeration holds from its first move on, while it lists the groups.
        using var flags = (await t.Repo.Owner.TryReadFileFlagsAsync(TestContext.CancellationToken)).ShouldNotBeNull();

        var committed = (await h.CommittedAsync(adds: 1)).Added[0];
        var (_, open) = await t.OpenAddAsync();
        var created = h.CreateFile();

        // Neither was in what the reading found, and each was indeterminate when it was added. A group that no transaction added says nothing.
        (flags.Get(before), flags.Get(committed), flags.Get(open), flags.Get(created))
            .ShouldBe((JournalFileFlags.None, JournalFileFlags.Indeterminate, JournalFileFlags.Indeterminate, JournalFileFlags.None));
    }

    // Cancellation

    [TestMethod]
    public async Task Cancellation_BeforeTheFirstMove_Throws()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await using var enumerator = t.Repo.EnumerateFilesAsync(cts.Token).GetAsyncEnumerator(TestContext.CancellationToken);
        await Should.ThrowAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
    }

    [TestMethod]
    public async Task Cancellation_DuringTheWalk_ThrowsAtTheNextMove()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(2);

        using var cts = new CancellationTokenSource();
        await using var enumerator = t.Repo.EnumerateFilesAsync().WithCancellation(cts.Token).GetAsyncEnumerator();

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
    }

    // Dispose

    [TestMethod]
    public async Task DisposedInstance_TheCallDoesNotThrow_AndTheFirstMoveThrowsObjectDisposed()
    {
        var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();
        await t.DisposeAsync();

        var files = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken);
        await using var enumerator = files.GetAsyncEnumerator(TestContext.CancellationToken);

        var error = await Should.ThrowAsync<ObjectDisposedException>(async () => await enumerator.MoveNextAsync());
        error.ObjectName.ShouldBe(typeof(FileRepo).FullName);
    }

    [TestMethod]
    public async Task DisposeDuringTheEnumeration_ThrowsObjectDisposed_AtTheNextMove()
    {
        var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(2);

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();

        await t.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(async () => await enumerator.MoveNextAsync());
    }

    [TestMethod]
    public async Task DisposeWhileTheJournalIsRead_WaitsForTheReading_AndTheMoveThrowsObjectDisposed()
    {
        var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();

        var gate = t.HoldFlagsReading();
        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        var move = enumerator.MoveNextAsync().AsTask();

        gate.WaitUntilReached();
        var dispose = t.DisposeAsync().AsTask();

        // The dispose cancels the reading as it cancels a run, and waits for it to return.
        await Task.Delay(Settle, TestContext.CancellationToken);
        dispose.IsCompleted.ShouldBeFalse();

        gate.Open();

        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken);
        await Should.ThrowAsync<ObjectDisposedException>(() => move.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken));
        await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(t.Owners);
    }

    // Housekeeping runs

    [TestMethod]
    public async Task CalledRun_DuringTheReading_WaitsForIt_AndIsNotRefused()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();

        var gate = t.HoldFlagsReading();
        var steps = StepRecorder.Attach(t.Repo);

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        var move = enumerator.MoveNextAsync().AsTask();

        gate.WaitUntilReached();
        var run = t.Repo.RunHousekeepingAsync(TestContext.CancellationToken);

        await Task.Delay(Settle, TestContext.CancellationToken);
        run.IsCompleted.ShouldBeFalse();

        steps.Open(gate);

        (await move.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).ShouldBeTrue();
        (await run.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        (steps.BeforeOpen, steps.AfterOpen > 0).ShouldBe((0, true));
    }

    [TestMethod]
    public async Task ScheduledRun_DuringTheReading_WaitsForIt_AndIsNotRefused()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();

        var gate = t.HoldFlagsReading();
        var steps = StepRecorder.Attach(t.Repo);

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        var move = enumerator.MoveNextAsync().AsTask();

        gate.WaitUntilReached();
        var run = t.Repo.Housekeeping.TryRunScheduledAsync();

        await Task.Delay(Settle, TestContext.CancellationToken);
        run.IsCompleted.ShouldBeFalse();

        steps.Open(gate);

        (await move.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).ShouldBeTrue();
        var result = (await run.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).ShouldNotBeNull();

        result.Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        (steps.BeforeOpen, steps.AfterOpen > 0).ShouldBe((0, true));
    }

    [TestMethod]
    public async Task RunUnderWay_IsWaitedFor_BeforeTheJournalIsRead()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();

        var runGate = FileRepoTestHarness.HoldRunAt(t.Repo, RepoHousekeepingStep.CheckedAndFinished);
        var run = t.Repo.RunHousekeepingAsync(TestContext.CancellationToken);

        runGate.WaitUntilReached();

        int readings = 0;
        t.OnFlagsReading(() => Interlocked.Increment(ref readings));

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        var move = enumerator.MoveNextAsync().AsTask();

        await Task.Delay(Settle, TestContext.CancellationToken);
        (move.IsCompleted, Volatile.Read(ref readings)).ShouldBe((false, 0));

        runGate.Open();

        (await run.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        (await move.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).ShouldBeTrue();
        readings.ShouldBe(1);
    }

    [TestMethod]
    public async Task Runs_AreNotHeldOff_BetweenTwoMoves()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(2);
        await t.CommitDeletionAsync();

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();

        var run = t.Repo.RunHousekeepingAsync(TestContext.CancellationToken);
        (await run.WaitAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
    }

    [TestMethod]
    public async Task LostLock_WhileTheJournalIsRead_TheReadingIsMadeAgain_OnceTheLockIsTakenBack()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var file = (await t.CommitDeletionAsync()).Guid;
        int readings = 0;

        // The first reading is stopped by a failed ownership check, which cancels it as it cancels a run.
        t.OnFlagsReading(() =>
        {
            if (Interlocked.Increment(ref readings) is 1)
                RepoOwnerTestHarness.FailHealthCheck(t.Repo.Owner);
        });

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);

        readings.ShouldBe(2);
        t.Repo.Owner.IsLockHeld.ShouldBeTrue();
        FileRepoEnumerateTestHarness.Flags(entries.ShouldHaveSingleItem().Value).ShouldBe("P");
        entries.Keys.ShouldBe([file]);
    }

    [TestMethod]
    public async Task LostLock_InEveryReading_TheEnumerationThrowsAfterTheSecond_AndTheNextEnumerationReadsAgain()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var file = (await t.CommitDeletionAsync()).Guid;
        int readings = 0;

        t.OnFlagsReading(() =>
        {
            if (Interlocked.Increment(ref readings) <= 2)
                RepoOwnerTestHarness.FailHealthCheck(t.Repo.Owner);
        });

        var error = await Should.ThrowAsync<IOException>(() => FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken));

        error.Message.ShouldContain("ended twice");
        readings.ShouldBe(2);

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);

        readings.ShouldBe(3);
        entries.Keys.ShouldBe([file]);
    }

    // Once the session has ended, another instance may own the repository, and a file that it adds is in neither what was read nor the watch: it
    // would be given with no flag, as a file that nothing is adding. So nothing more is given.
    [TestMethod]
    public async Task LostLock_BetweenTwoMoves_TheNextMoveThrows_AndTheNextEnumerationGivesEveryFile()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(2);
        await t.CommitDeletionAsync();

        await using (var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken))
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();

            RepoOwnerTestHarness.FailHealthCheck(t.Repo.Owner);

            var error = await Should.ThrowAsync<IOException>(async () => await enumerator.MoveNextAsync());
            error.Message.ShouldContain("Enumerate again");
        }

        // The enumeration took nothing back. The next one does, and reads again.
        t.Repo.Owner.IsLockHeld.ShouldBeFalse();

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);

        entries.Count.ShouldBe(3);
        t.Repo.Owner.IsLockHeld.ShouldBeTrue();
    }

    // Also after the last file: what was read of the files that were given last may not hold, and directories can have been missed.
    [TestMethod]
    public async Task LostLock_AfterTheLastFile_TheNextMoveThrows()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFile();

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();

        RepoOwnerTestHarness.FailHealthCheck(t.Repo.Owner);
        (await Should.ThrowAsync<IOException>(async () => await enumerator.MoveNextAsync())).Message.ShouldContain("Enumerate again");
    }

    // As when the volume goes, before a health check has found it: every directory that is still to be listed is missing.
    [TestMethod]
    public async Task FilesDirectoryThatGoesDuringTheWalk_DoesNotEndAsIfItWasComplete()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(5);
        var directory = t.Repo.FilesDirectory;
        var away = t.Repo.BaseDirectory.CombineDirectory("files-away");
        int count = 0;

        var error = await Should.ThrowAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var entry in t.Repo.EnumerateFilesAsync(TestContext.CancellationToken))
            {
                if (++count is 1)
                    directory.MoveTo(away);
            }
        });

        away.MoveTo(directory);
        error.Message.ShouldContain("Enumerate again");
        count.ShouldBeLessThan(5);

        (await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken)).Count.ShouldBe(5);
    }

    [TestMethod]
    public async Task FromInsideTheResolver_Throws()
    {
        FileRepo? repo = null;
        Exception? caught = null;

        var resolver = IndeterminateFileResolver.Create(async (_, cancellationToken) =>
        {
            try
            {
                await foreach (var entry in repo!.EnumerateFilesAsync(cancellationToken))
                {
                }
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            return IndeterminateResolution.Keep;
        });

        await using var t = await FileRepoEnumerateTestHarness.CreateAsync(configure: o =>
        {
            o.IndeterminateFileResolver = resolver;
            o.MaxDatabaseCommitTime = TimeSpan.FromMinutes(1);
        });

        repo = t.Repo;
        await t.Journal.LostAsync(adds: 1);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        t.Journal.Time.Advance(TimeSpan.FromMinutes(2));
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        caught.ShouldBeOfType<InvalidOperationException>();
    }

    // Events

    [TestMethod]
    public async Task CorruptionFoundInTheJournal_IsRaisedWhenTheEnumerationEnds_AndNotBefore()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(2);

        string lostFile = WriteDamagedLostFile(t);
        var raised = t.SubscribeCorruption();

        await using var enumerator = t.Repo.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);

        while (await enumerator.MoveNextAsync())
            raised.ShouldBeEmpty();

        var info = raised.ShouldHaveSingleItem();
        (info.Kind, info.JournalFilePath).ShouldBe((RepoCorruptionKind.DamagedJournalFile, "journal/lost/" + lostFile));
    }

    [TestMethod]
    public async Task EnumerationLeftEarly_RaisesWhatIsQueued_WhenItsEnumeratorIsDisposed()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        t.Journal.CreateFiles(2);

        WriteDamagedLostFile(t);
        var raised = t.SubscribeCorruption();

        await foreach (var _ in t.Repo.EnumerateFilesAsync(TestContext.CancellationToken))
        {
            raised.ShouldBeEmpty();
            break;
        }

        raised.ShouldHaveSingleItem();
    }

    [TestMethod]
    public async Task HandlerThatThrows_DoesNotFailTheEnumeration_AndIsListedInTheNextRunsResult()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var file = t.Journal.CreateFile();
        var thrown = new InvalidOperationException("The handler failed.");

        WriteDamagedLostFile(t);
        t.Repo.CorruptionDetected += (_, _) => throw thrown;

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(t.Repo, TestContext.CancellationToken);
        entries.Keys.ShouldBe([file]);

        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldContain(thrown);
    }

    // A lost file that holds damage, whose lines name files that are not in the repository.
    private static string WriteDamagedLostFile(FileRepoEnumerateTestHarness t)
    {
        var h = t.Journal;
        string name = LostName(JournalTransactionId.Create(), h.UtcNow);
        byte[] line = RecordContent(JournalLine.Add(NewFileId()));

        File.WriteAllBytes(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, [.. line, .. "garbage\n"u8, .. line[^39..]]);
        return name;
    }

    // Counts the steps that the instance's housekeeping makes before and after a gate is opened through it.
    private sealed class StepRecorder
    {
        private volatile bool _isOpened;
        private int _beforeOpen;
        private int _afterOpen;

        public int BeforeOpen => Volatile.Read(ref _beforeOpen);

        public int AfterOpen => Volatile.Read(ref _afterOpen);

        public static StepRecorder Attach(FileRepo repo)
        {
            var recorder = new StepRecorder();
            var previous = repo.Housekeeping.StepHook;

            repo.Housekeeping.StepHook = (step, detail) =>
            {
                previous?.Invoke(step, detail);
                Interlocked.Increment(ref recorder._isOpened ? ref recorder._afterOpen : ref recorder._beforeOpen);
            };

            return recorder;
        }

        public void Open(RepoOwnerTestHarness.Gate gate)
        {
            _isOpened = true;
            gate.Open();
        }
    }
}
