using System.Diagnostics;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The open of a format version 3 repository, the repository lock, and the session procedure: what an instance does each time it takes the lock, and
// what becomes of its transactions when its session ended in between.
//
// A lock handle that has died is simulated in every one of these tests: a hook makes the ownership check fail before the probe is made (see
// RepoOwnerTestHarness.FailNextProbe). No test has a volume go away under a real handle.
[PrefixTestClass]
public sealed class RepoOwnerSessionTests
{
    // Creating and opening

    [TestMethod]
    public async Task Open_Create_NewDirectory_CreatesTheLayoutWithItsInfoFile()
    {
        var h = new RepoOwnerTestHarness(createDirectory: false);
        await using var owner = h.NewOwner();

        await owner.OpenAsync(create: true);

        var layout = h.Layout;
        layout.FilesDirectory.Exists.ShouldBeTrue();
        layout.TempDirectory.Exists.ShouldBeTrue();
        layout.RetainedDirectory.Exists.ShouldBeTrue();
        layout.Journal.Directory.Exists.ShouldBeTrue();
        layout.Journal.LostDirectory.Exists.ShouldBeTrue();
        layout.Journal.WaitingDirectory.Exists.ShouldBeTrue();
        layout.Touched.Directory.Exists.ShouldBeTrue();
        layout.LockFilePath.Exists.ShouldBeTrue();
        layout.SessionFilePath.Exists.ShouldBeTrue();

        var info = layout.ReadInfoFile();
        info.Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        info.RepositoryId.ShouldNotBeNull();
        info.RepositoryId.ShouldNotBe(Guid.Empty);
        info.Created.ShouldBe(h.Time.UtcNow.UtcDateTime);
        (info.IsBackupPolicyAttached, info.IsUpgrading, info.IsDetaching).ShouldBe((false, false, false));

        owner.RepositoryId.ShouldBe(info.RepositoryId.Value);
        owner.IsLockHeld.ShouldBeTrue();
        owner.SessionCount.ShouldBe(1);
        owner.SessionId.ShouldBe(h.ReadSessionIdOnDisk());
        owner.HasBackupPolicy.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Open_Create_ExistingRepository_KeepsItsIdAndItsFiles()
    {
        var h = new RepoOwnerTestHarness();
        Guid repositoryId;
        var file = Guid.Empty;

        await using (var first = await h.OpenNewOwnerAsync())
        {
            repositoryId = first.RepositoryId;
            file = h.CreateExistingFile();
        }

        await using var second = await h.OpenNewOwnerAsync(create: true);

        second.RepositoryId.ShouldBe(repositoryId);
        h.HasGroup(file).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Open_NoCreate_NotARepository_ThrowsThatItselfOnceItsBoundHasRunOut_AndCreatesNothing(bool baseDirectoryExists)
    {
        var h = new RepoOwnerTestHarness(createDirectory: baseDirectoryExists);

        // A wait of a second: long enough for a take to have failed at least once on a machine that is busy, which the assertions below need.
        await using var owner = h.NewOwner(accessWait: TimeSpan.FromSeconds(1));
        int takes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);
        };

        // A directory that is not a repository is what a volume that is away looks like, so the take is made again for as long as the bound
        // allows, as for an operation. Then the open throws what the last take failed with, as itself, and not a timeout that wraps it.
        var stopwatch = Stopwatch.StartNew();
        var ex = await Should.ThrowAsync<DirectoryNotFoundException>(() => owner.OpenAsync(create: false));

        stopwatch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(700));
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        Volatile.Read(ref takes).ShouldBeGreaterThan(1);
        ex.Message.ShouldContain(baseDirectoryExists ? "is not a FulcrumFS repository" : "was not found");

        // The take that was started as the bound ran out ends by itself. No take has left a lock file or anything else.
        await RepoOwnerTestHarness.WaitUntilAsync(() => !owner.IsTakeInProgress);
        owner.IsLockHeld.ShouldBeFalse();

        if (baseDirectoryExists)
            h.BaseDirectory.GetChildEntries().ShouldBeEmpty();
        else
            h.BaseDirectory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Open_Create_DirectoryWithForeignContent_ThrowsAndWritesNothing()
    {
        var h = new RepoOwnerTestHarness();
        File.WriteAllText(h.BaseDirectory.CombineFile("notes.txt").PathExport, "not a repository");
        await using var owner = h.NewOwner();
        int takes = 0;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);
        };

        // Trying again does not mend this, so it is thrown at once, by the one take.
        await Should.ThrowAsync<InvalidOperationException>(() => owner.OpenAsync(create: true));

        (takes, owner.IsTakeInProgress).ShouldBe((1, false));
        h.BaseDirectory.GetChildEntries().Select(e => e.Name).ShouldBe(["notes.txt"]);
    }

    [TestMethod]
    public async Task Open_Create_AfterACreationThatWasInterrupted_CompletesTheLayout()
    {
        var h = new RepoOwnerTestHarness();

        // A creation that stopped after the lock file, and one that stopped after the info file.
        File.WriteAllBytes(h.Layout.LockFilePath.PathExport, []);

        await using (var owner = h.NewOwner())
        {
            await owner.OpenAsync(create: true);
        }

        var repositoryId = h.Layout.ReadInfoFile().RepositoryId;
        h.Layout.RetainedDirectory.Delete();
        h.Layout.Touched.Directory.Delete();

        await using (var owner = h.NewOwner())
        {
            // A take that may not create does not repair either.
            var ex = await Should.ThrowAsync<DirectoryNotFoundException>(() => owner.TakeOnceAsync());
            ex.Message.ShouldContain("incomplete state");
            owner.IsLockHeld.ShouldBeFalse();

            await owner.OpenAsync(create: true);
        }

        h.Layout.RetainedDirectory.Exists.ShouldBeTrue();
        h.Layout.Touched.Directory.Exists.ShouldBeTrue();
        h.Layout.ReadInfoFile().RepositoryId.ShouldBe(repositoryId);
    }

    [TestMethod]
    [DataRow("version=2\nread-compat-version=1\nclean-compat-version=2\ncreated=2026-01-01T00:00:00.0000000Z\n", typeof(NotSupportedException))]
    [DataRow("version=4\nread-compat-version=3\nclean-compat-version=3\n", typeof(NotSupportedException))]
    [DataRow("version=3\nread-compat-version=3\nclean-compat-version=3\nid=0f8fad5b-d9cb-469f-a165-70867728950e\nupgrading=true\n", typeof(NotSupportedException))]
    [DataRow("version=3\nread-compat-version=3\nclean-compat-version=3\nid=0f8fad5b-d9cb-469f-a165-70867728950e\ndetaching=true\n", typeof(NotSupportedException))]
    [DataRow("version=3\nread-compat-version=3\nclean-compat-version=3\nid=not-an-id\n", typeof(InvalidDataException))]
    [DataRow("this is not an info file\n", typeof(InvalidDataException))]
    public async Task Open_RepositoryThatCannotBeOwned_IsRefusedAndNothingIsCreatedInIt(string infoFile, Type exceptionType)
    {
        var h = new RepoOwnerTestHarness();
        File.WriteAllText(h.Layout.InfoFilePath.PathExport, infoFile);

        foreach (bool create in new[] { false, true })
        {
            await using var owner = h.NewOwner();
            int takes = 0;

            owner.StepHook = step =>
            {
                if (step is RepoOwnerStep.TakeStarted)
                    Interlocked.Increment(ref takes);
            };

            // An open is refused at once too, by the one take it made.
            var ex = await Should.ThrowAsync<Exception>(() => owner.OpenAsync(create));

            ex.ShouldBeOfType(exceptionType);
            (takes, owner.IsLockHeld).ShouldBe((1, false));

            // An operation is refused at once, without waiting for a repository that will not get better.
            (await Should.ThrowAsync<Exception>(async () => await owner.EnsureLockAsync())).ShouldBeOfType(exceptionType);
        }

        h.Layout.FilesDirectory.Exists.ShouldBeFalse();
        h.Layout.Journal.Directory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Open_BackupPolicyFlag_IsReadAtTheSessionStart()
    {
        var h = new RepoOwnerTestHarness();

        await using (var owner = await h.OpenNewOwnerAsync())
        {
            owner.HasBackupPolicy.ShouldBeFalse();
        }

        h.Layout.ReadInfoFile().WithBackupPolicyAttached(true).Write(h.BaseDirectory);

        await using var next = await h.OpenNewOwnerAsync();

        next.HasBackupPolicy.ShouldBeTrue();
    }

    // The lock

    [TestMethod]
    public async Task SecondOwner_WhileTheFirstHoldsTheLock_CannotOpen()
    {
        var h = new RepoOwnerTestHarness();
        await using var first = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(first);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(first);
        var sessionId = h.ReadSessionIdOnDisk();

        // A wait of a second: long enough for a take to have failed at least once on a machine that is busy, which the assertions below need.
        await using var second = h.NewRealTimeOwner(accessWait: TimeSpan.FromSeconds(1));

        int takes = 0;

        second.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeStarted)
                Interlocked.Increment(ref takes);
        };

        // An open waits for the usual access wait, trying again, as an operation does. When the bound has run out it throws what the last take
        // failed with, as itself: the failure to open the lock file, and not a timeout that wraps it.
        var stopwatch = Stopwatch.StartNew();
        var error = await Should.ThrowAsync<IOException>(() => second.OpenAsync(create: false));

        stopwatch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(700));
        Volatile.Read(ref takes).ShouldBeGreaterThan(1);
        second.StepHook = null;

        // An operation waits as long and then gives up as for a repository that cannot be reached, with the same failure inside a timeout.
        stopwatch.Restart();
        var timeout = await Should.ThrowAsync<TimeoutException>(async () => await second.EnsureLockAsync());

        timeout.InnerException.ShouldNotBeNull().GetType().ShouldBe(error.GetType());

        timeout.InnerException.ShouldBeAssignableTo<IOException>();
        stopwatch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(700));

        var result = await second.TryEnsureLockAsync();
        (result.Status, result.IsTakeInProgress).ShouldBe((RepoLockStatus.TimedOut, false));
        result.Error.ShouldBeAssignableTo<IOException>();

        // Nothing of the first owner was touched: no session was started over it.
        second.SessionCount.ShouldBe(0);
        h.ReadSessionIdOnDisk().ShouldBe(sessionId);
        h.StateInJournal(open).ShouldBe(JournalReadState.NotStaged);
        h.StateInJournal(staged).ShouldBe(JournalReadState.Staged);
        h.HasGroup(openFile).ShouldBeTrue();
        first.ConfirmOwnership().ShouldBeTrue();
    }

    [TestMethod]
    public async Task SecondOwner_GetsTheLockOnceTheFirstIsDisposed_WithinItsWait()
    {
        var h = new RepoOwnerTestHarness();
        var first = await h.OpenNewOwnerAsync();
        await using var second = h.NewRealTimeOwner(accessWait: RepoOwnerTestHarness.Timeout);

        var waiting = second.EnsureLockAsync().AsTask();
        await Task.Delay(100);
        waiting.IsCompleted.ShouldBeFalse();

        await first.DisposeAsync();
        await waiting.WaitAsync(RepoOwnerTestHarness.Timeout);

        second.IsLockHeld.ShouldBeTrue();
        second.SessionCount.ShouldBe(1);
    }

    [TestMethod]
    public async Task Dispose_GivesTheLockUp_AndLeavesTheLockFile()
    {
        var h = new RepoOwnerTestHarness();
        var owner = await h.OpenNewOwnerAsync();
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);

        await owner.DisposeAsync();
        await owner.DisposeAsync();

        // The lock file is not deleted when its handle closes, and anybody can open it now.
        h.Layout.LockFilePath.Exists.ShouldBeTrue();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // A dispose leaves the journal's memory alone and appends nothing: no line says that a staged transaction is lost. Its session has ended.
        (staged.State, staged.Session.IsEnded).ShouldBe((JournalTransactionState.Staged, true));
        h.StateInJournal(staged).ShouldBe(JournalReadState.Staged);

        owner.IsLockHeld.ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await owner.EnsureLockAsync());
        await Should.ThrowAsync<ObjectDisposedException>(() => owner.OpenAsync(create: false));
        (await owner.TryEnsureLockAsync()).Status.ShouldBe(RepoLockStatus.Disposed);
        owner.TryEnterRun(out _).ShouldBe(RepoRunEntry.Disposed);
    }

    // The first session, and what a session start hands on

    [TestMethod]
    public async Task FirstTake_StartsASession_AndHandsOnWhatItFound()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();
        await using var owner = h.NewOwner();

        // No open is needed: the first operation takes the lock.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(1);
        var notice = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem();

        notice.Kind.ShouldBe(RepoOwnerNoticeKind.SessionStarted);
        var start = notice.SessionStart.ShouldNotBeNull();

        // SessionRestarted is not raised for an instance's first session.
        (start.Number, start.IsFirstSession).ShouldBe((1, true));
        start.SessionId.ShouldBe(h.ReadSessionIdOnDisk());
        start.Journal.ShouldBe(default(JournalSessionStartResult) with { InputLength = start.Journal.InputLength, WaitingDays = start.Journal.WaitingDays });

        // All that the journal held was the empty segment of the session that created the repository.
        start.Journal.InputLength.ShouldBe(JournalSessionTestHarness.HeaderText.Length);
        start.Journal.WaitingDays.ShouldBeEmpty();
        start.OldestDayFolder.ShouldBeNull();
        (start.TempEntriesLeft, start.LeftUnfinishedWork).ShouldBe((0, false));

        // A run always follows a session start.
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);
        owner.TakeRunDue().ShouldBe(RepoRunDue.SessionStarted);
        owner.RunDue.ShouldBe(RepoRunDue.None);
    }

    [TestMethod]
    public async Task SessionStart_TransactionsLeftByAnInstanceThatStopped_OpenIsRolledBackAndStagedIsLost()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(stopped);
        var (staged, stagedFile) = await RepoOwnerTestHarness.StagedWithFileAsync(stopped);
        var (committed, committedFile) = await RepoOwnerTestHarness.StagedWithFileAsync(stopped);
        stopped.Journal.Delete(open, h.CreateExistingFile());
        (await stopped.Journal.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // A working directory that the stopped instance left, and one it was still using, which no other instance knows of.
        using (var left = stopped.Temp.Reserve(openFile))
        {
            left.Path.Create();
            File.WriteAllText(left.Path.CombineFile("upload.tmp").PathExport, "half an upload");
        }

        // The process ends without a dispose: its handles go, and nothing else is done.
        RepoOwnerTestHarness.FailHealthCheck(stopped);
        h.Time.Advance(TimeSpan.FromMinutes(10));

        await using var owner = h.NewOwner();
        await owner.EnsureLockAsync();

        // A transaction that was not staged has no file that anything references: it is rolled back at once, with no question and no wait.
        h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
        h.HasGroup(openFile).ShouldBeFalse();

        // A staged one may have committed in the database: it is lost, and its files stay until a run resolves them.
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);
        h.HasGroup(stagedFile).ShouldBeTrue();

        // A committed one is carried as it is: a session start acts on nothing of it.
        h.StateInJournal(committed).ShouldBe(JournalReadState.Committed);
        h.HasGroup(committedFile).ShouldBeTrue();
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();

        start.IsFirstSession.ShouldBeTrue();
        (start.Journal.Abandoned, start.Journal.Lost).ShouldBe((0, 0));
        (start.Journal.TransactionsRolledBack, start.Journal.TransactionsMadeLost, start.Journal.RollbacksFinished).ShouldBe((1, 1, 1));
        start.LeftUnfinishedWork.ShouldBeFalse();

        // A transaction that the start made lost has no lost file until a run writes one: it is not in the count of names, and the session holds
        // it, with its file in the set.
        (start.Journal.LostFiles, start.Journal.OldestLostFileAge).ShouldBe((0, TimeSpan.Zero));
        (owner.Journal.TransactionCount, owner.Journal.FileCount).ShouldBe((1, 1));
    }

    [TestMethod]
    public async Task SessionStart_HandsOnTheCountAndAgeOfTheLostFiles_AndTheOldestDayFolderOfTheWaitingFiles()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        var journal = h.Layout.Journal;
        var now = h.Time.UtcNow.UtcDateTime;
        byte[] empty = JournalTestSupport.GetContent();

        // Two lost files, one of them reported to a backup, and waiting files in the folders of two days.
        var lost = new JournalLostFileName(JournalTransactionId.Create(), now.AddDays(-2));
        var reported = new JournalLostFileName(JournalTransactionId.Create(), now.AddDays(-5), isReported: true);

        foreach (var name in new[] { lost, reported })
            File.WriteAllBytes(name.GetFile(journal.LostDirectory).PathExport, empty);

        foreach (var time in new[] { now.AddDays(-1), now.AddDays(-4) })
        {
            var waiting = JournalWaitingFileName.ForRun(time, 1);
            File.WriteAllBytes(waiting.GetFile(journal.CreateWaitingDayFolder(time)).PathExport, empty);
        }

        h.Time.Advance(TimeSpan.FromDays(3));

        await using var owner = h.NewOwner();
        await owner.EnsureLockAsync();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();

        // For the warning about indeterminate files that are unresolved, from the listing of the lost files that the start made.
        (start.Journal.LostFiles, start.Journal.OldestLostFileAge).ShouldBe((2, TimeSpan.FromDays(8)));

        // The day folders are those of the waiting files, from the listing that the start made for the schedule: no second listing is made.
        start.Journal.WaitingDays.ShouldBe([now.AddDays(-4).Date, now.AddDays(-1).Date]);
        start.OldestDayFolder.ShouldBe(now.AddDays(-4).Date);
    }

    [TestMethod]
    public async Task SessionStart_FilesWhoseLocksAreHeld_WithTheSettingsOfProduction_HaveOneBudgetBetweenThem_AndTheFirstOperationDoesNotTimeOut()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var transaction = stopped.Journal.Begin();
        var files = new List<Guid>();

        for (int i = 0; i < 3; i++)
            files.Add(await RepoOwnerTestHarness.AddAsync(stopped, transaction));

        RepoOwnerTestHarness.FailHealthCheck(stopped);

        // As an application sets it up: the access wait, at its default of eight seconds, and nothing else. A session start that waited that long
        // for the lock of one file would use the whole bound of the first operation up.
        var accessWait = TimeSpan.FromSeconds(8);
        await using var owner = h.NewRealTimeOwner(accessWait);
        using var release = new ManualResetEventSlim();
        using var taken = new CountdownEvent(2);

        // Something of this instance holds the locks of two of the files, each on a thread of its own.
        var holders = new[] { files[0], files[2] }.Select(file => Task.Run(() =>
        {
            using (owner.FileLocks.Lock(file))
            {
                taken.Signal();
                release.Wait(RepoOwnerTestHarness.Timeout);
            }
        })).ToArray();

        taken.Wait(RepoOwnerTestHarness.Timeout).ShouldBeTrue();

        var stopwatch = Stopwatch.StartNew();
        var result = await owner.TryEnsureLockAsync();
        var elapsed = stopwatch.Elapsed;

        // The first operation gets the lock. The start waited its own share, an eighth of the access wait, for the two locks together and not
        // for each, and left the files.
        result.Status.ShouldBe(RepoLockStatus.Held);
        elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(750));
        elapsed.ShouldBeLessThan(accessWait - TimeSpan.FromSeconds(2));

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();

        (start.Journal.TransactionsRolledBack, start.Journal.RollbacksFinished, start.Journal.RollbacksUnfinished).ShouldBe((1, 0, 1));
        start.LeftUnfinishedWork.ShouldBeTrue();

        // What nothing holds was done, and a run is due sooner for the rest.
        (h.HasGroup(files[0]), h.HasGroup(files[1]), h.HasGroup(files[2])).ShouldBe((true, false, true));
        owner.TakeRunDue().ShouldBe(RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork);

        release.Set();
        await Task.WhenAll(holders);

        // The first step of a run tries again, from what is in memory.
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
            (await owner.Journal.FinishRollbacksAsync(run!.CancellationToken)).Finished.ShouldBe(1);

        files.ShouldAllBe(file => !h.HasGroup(file));
        h.StateInJournal(transaction).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public async Task SessionStart_FileWhoseLockIsHeld_DoesNotHoldTheTakeUp_AndARunRemovesItLater()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var transaction = stopped.Journal.Begin();
        var files = new List<Guid>();

        for (int i = 0; i < 3; i++)
            files.Add(await RepoOwnerTestHarness.AddAsync(stopped, transaction));

        RepoOwnerTestHarness.FailHealthCheck(stopped);

        await using var owner = h.NewOwner();

        // Something of this instance holds the lock of one of the files, as an add holds it from its line until it returns.
        using (owner.FileLocks.Lock(files[1]))
        {
            await owner.EnsureLockAsync().AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

            var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();

            (start.Journal.TransactionsRolledBack, start.Journal.RollbacksFinished, start.Journal.RollbacksUnfinished).ShouldBe((1, 0, 1));
            start.LeftUnfinishedWork.ShouldBeTrue();
            owner.RunDue.ShouldBe(RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork);

            // The file is left, with its rollback unfinished in memory, and is in the set of files of unfinished transactions.
            h.HasGroup(files[0]).ShouldBeFalse();
            h.HasGroup(files[1]).ShouldBeTrue();
            h.HasGroup(files[2]).ShouldBeFalse();
            h.StateInJournal(transaction).ShouldBe(JournalReadState.RollingBack);
            owner.Journal.TryGetFileStatus(files[1], out var status).ShouldBeTrue();
            status.Phase.ShouldBe(JournalFilePhase.RollingBack);
        }

        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
            (await owner.Journal.FinishRollbacksAsync(run!.CancellationToken)).Finished.ShouldBe(1);

        h.HasGroup(files[1]).ShouldBeFalse();
        h.StateInJournal(transaction).ShouldBe(JournalReadState.Ended);
    }

    [TestMethod]
    public async Task SessionStart_TimeForDeletingRunsOut_EveryGroupIsStillMovedOut_AndARunDeletesTheRest()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var transaction = stopped.Journal.Begin();
        var files = new List<Guid>();

        for (int i = 0; i < 5; i++)
            files.Add(await RepoOwnerTestHarness.AddAsync(stopped, transaction));

        // What a crash leaves in the working directory besides: the working directories of the uploads that were under way.
        for (int i = 0; i < 3; i++)
        {
            var left = h.Layout.TempDirectory.CombineDirectory("left " + i);
            left.Create();
            File.WriteAllText(left.CombineFile("upload.tmp").PathExport, "half an upload");
        }

        RepoOwnerTestHarness.FailHealthCheck(stopped);

        // The access wait is 30 seconds, so a session start deletes for 15 seconds from the beginning of its take. The time runs out while the
        // third group is being moved.
        await using var owner = h.NewOwner();
        int moves = 0;

        owner.Groups.MovingHook = _ =>
        {
            if (++moves is 3)
                h.Time.Advance(TimeSpan.FromSeconds(16));
        };

        await owner.EnsureLockAsync();

        // Every group is out of the files directory, which is what makes its file go for every reader, and the rollback is finished: nothing of
        // that is cut short.
        moves.ShouldBe(5);
        files.ShouldAllBe(file => owner.Groups.GetState(file) == RepoGroupState.NotFound);
        h.StateInJournal(transaction).ShouldBe(JournalReadState.Ended);
        owner.Journal.TransactionCount.ShouldBe(0);

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Journal.TransactionsRolledBack, start.Journal.RollbacksFinished, start.Journal.RollbacksUnfinished).ShouldBe((1, 1, 0));

        // The groups that were moved before the time was up are deleted. The two that came after it are in the working directory, and so is
        // what the crash left there, which the start did not get to.
        var entries = h.Layout.TempDirectory.GetChildEntries().Select(e => e.Name).ToList();

        entries.Count.ShouldBe(5);
        entries.Count(name => name.StartsWith("left ", StringComparison.Ordinal)).ShouldBe(3);
        entries.Count(name => name.StartsWith(files[3].ToString("D"), StringComparison.Ordinal)).ShouldBe(1);
        entries.Count(name => name.StartsWith(files[4].ToString("D"), StringComparison.Ordinal)).ShouldBe(1);
        (start.TempEntriesLeft, start.IsCleanupCutShort, start.LeftUnfinishedWork).ShouldBe((5, true, true));
        owner.Temp.ReservedCount.ShouldBe(0);

        // A run is due sooner for it, and what it does is clear the working directory.
        owner.TakeRunDue().ShouldBe(RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork);
        owner.TryEnterRun(out var run).ShouldBe(RepoRunEntry.Entered);

        using (run)
        {
            (await owner.Journal.FinishRollbacksAsync(run!.CancellationToken)).IsOwner.ShouldBeTrue();
            owner.Temp.Clear().ShouldBe(0);
        }

        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();

        // The limit belongs to the session start that set it. A removal that is made afterwards deletes what it moves.
        var later = h.CreateExistingFile();
        (await owner.RemoveGroupAsync(later, Timeout.InfiniteTimeSpan, CancellationToken.None)).ShouldBe(JournalGroupRemoval.Removed);
        h.Layout.TempDirectory.GetChildEntries().ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SessionStart_TimeForDeleting_IsHalfTheAccessWaitUnlessSet(bool none)
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var transaction = stopped.Journal.Begin();
        var files = new List<Guid>();

        for (int i = 0; i < 3; i++)
            files.Add(await RepoOwnerTestHarness.AddAsync(stopped, transaction));
        h.Layout.TempDirectory.CombineDirectory("left").Create();
        RepoOwnerTestHarness.FailHealthCheck(stopped);

        // With no time at all for it, a start deletes nothing; with the default, on a clock that does not move, it deletes everything.
        await using var owner = h.NewOwner(sessionStartCleanupWait: none ? TimeSpan.Zero : null);
        await owner.EnsureLockAsync();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();

        files.ShouldAllBe(file => owner.Groups.GetState(file) == RepoGroupState.NotFound);
        start.Journal.RollbacksFinished.ShouldBe(1);
        (start.TempEntriesLeft, start.IsCleanupCutShort, start.LeftUnfinishedWork).ShouldBe(none ? (4, true, true) : (0, false, false));
        h.Layout.TempDirectory.GetChildEntries().Count().ShouldBe(none ? 4 : 0);
        owner.RunDue.ShouldBe(none ? RepoRunDue.SessionStarted | RepoRunDue.SessionStartLeftWork : RepoRunDue.SessionStarted);
    }

    [TestMethod]
    public void Options_SessionStartWait_IsAnEighthOfTheAccessWaitUnlessSet_AndNeverNegative()
    {
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual }.SessionStartWait.ShouldBeNull();
        RepoOwnerOptions.SessionStartWaitFraction.ShouldBe(8);

        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, SessionStartWait = TimeSpan.Zero }.Validate();
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, AccessWait = TimeSpan.Zero }.Validate();

        Should.Throw<ArgumentOutOfRangeException>(
            () => new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, SessionStartWait = TimeSpan.FromMilliseconds(-1) }.Validate())
            .ParamName.ShouldBe(nameof(RepoOwnerOptions.SessionStartWait));

        // The time for deleting is set the same way, and is half of the access wait unless it is.
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual }.SessionStartCleanupWait.ShouldBeNull();
        RepoOwnerOptions.SessionStartCleanupFraction.ShouldBe(2);
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, SessionStartCleanupWait = TimeSpan.Zero }.Validate();

        Should.Throw<ArgumentOutOfRangeException>(
            () => new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, SessionStartCleanupWait = TimeSpan.FromMilliseconds(-1) }.Validate())
            .ParamName.ShouldBe(nameof(RepoOwnerOptions.SessionStartCleanupWait));

        // The floor of free space is 256 MB unless it is set, zero turns it off, and it is never negative.
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual }.MinimumFreeSpace.ShouldBe(256L * 1024 * 1024);
        new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, MinimumFreeSpace = 0 }.Validate();
        Should.Throw<ArgumentOutOfRangeException>(() => new RepoOwnerOptions { RemovalRule = RepoRemovalRule.Manual, Schedule = RepoHousekeepingSchedule.Manual, MinimumFreeSpace = -1 }.Validate());

        // The removal rule has no default, and the owner holds the one it is given for every run and every commit over it.
        Should.Throw<ArgumentNullException>(() => new RepoOwnerOptions { RemovalRule = null!, Schedule = RepoHousekeepingSchedule.Manual });
    }

    [TestMethod]
    public async Task SessionStart_TakeFailsAfterTheStartHasFinished_WhatTheStartFoundIsNotLost()
    {
        var h = new RepoOwnerTestHarness();
        var stopped = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(stopped);
        RepoOwnerTestHarness.FailHealthCheck(stopped);

        await using var owner = h.NewOwner();

        // The start has finished, and the take fails before the lock is seen as held.
        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.TakeCompleting)
                throw new IOException("The volume went away.");
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        (owner.IsLockHeld, owner.SessionCount).ShouldBe((false, 1));
        h.HasGroup(openFile).ShouldBeFalse();

        // What it found is queued already, and the run it makes due is noted.
        owner.NoticeCount.ShouldBe(1);
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);

        // The next take starts a session of its own, which finds nothing of what the first one found: that start consumed it. So the first
        // start's notice is the only thing that hands it on.
        owner.StepHook = null;
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);

        var starts = RepoOwnerTestHarness.DrainNotices(owner).Select(n => n.SessionStart.ShouldNotBeNull()).ToList();
        starts.Count.ShouldBe(2);
        (starts[0].Number, starts[0].Journal.TransactionsRolledBack, starts[0].Journal.RollbacksFinished).ShouldBe((1, 1, 1));
        (starts[1].Number, starts[1].Journal.TransactionsRolledBack, starts[1].Journal.RollbacksFinished).ShouldBe((2, 0, 0));
        owner.TakeRunDue().ShouldBe(RepoRunDue.SessionStarted);
    }

    // The queue of notices

    [TestMethod]
    public async Task Notices_AFileThatStaysDamaged_HoldsOnePlaceForEachKindOfReport_HoweverOftenItIsReported()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        RepoOwnerTestHarness.DrainNotices(owner);

        var now = h.Time.UtcNow.UtcDateTime;
        var waiting = JournalWaitingFileName.ForRun(now, 7);
        var lost = new JournalLostFileName(JournalTransactionId.Create(), now);
        var segment = JournalFileName.Segment(7);

        // A file that stays damaged or unreadable is reported each time it is read: at every run, and at every session start.
        for (int i = 0; i < RepoOwner.MaxQueuedNotices * 3; i++)
        {
            owner.ReportDamagedWaitingFile(waiting);
            owner.ReportUnreadableWaitingFile(waiting, new IOException("The file is held."));
            ((IJournalHost)owner).ReportDamagedJournalFile(segment);
        }

        owner.ReportDamagedLostFile(lost);
        owner.ReportUnreadableLostFile(lost, new IOException("The file is held."));

        (owner.NoticeCount, owner.DroppedNoticeCount).ShouldBe((5, 0));

        var notices = RepoOwnerTestHarness.DrainNotices(owner);

        notices.Select(n => (n.Kind, n.WaitingFile, n.LostFile, n.JournalFile)).ShouldBe(
        [
            (RepoOwnerNoticeKind.DamagedWaitingFile, waiting, default, default),
            (RepoOwnerNoticeKind.UnreadableWaitingFile, waiting, default, default),
            (RepoOwnerNoticeKind.DamagedJournalFile, default, default, segment),
            (RepoOwnerNoticeKind.DamagedLostFile, default, lost, default),
            (RepoOwnerNoticeKind.UnreadableLostFile, default, lost, default),
        ]);

        notices.Select(n => n.Error is IOException).ShouldBe([false, true, false, false, true]);

        // Once its notice has been taken, the next report of the file is queued again.
        owner.ReportDamagedWaitingFile(waiting);
        owner.ReportDamagedWaitingFile(waiting);

        owner.NoticeCount.ShouldBe(1);
        RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().WaitingFile.ShouldBe(waiting);
        owner.TryDequeueNotice(out _).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Notices_MoreFilesThanTheQueueHolds_AreCountedAndDropped_AndAReportNeverThrows()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        RepoOwnerTestHarness.DrainNotices(owner);

        var now = h.Time.UtcNow.UtcDateTime;
        var dropped = new List<JournalLostFileName>();

        for (int i = 0; i < RepoOwner.MaxQueuedNotices + 50; i++)
        {
            var name = new JournalLostFileName(JournalTransactionId.Create(), now);

            if (i >= RepoOwner.MaxQueuedNotices)
                dropped.Add(name);

            if (i % 2 is 0)
                owner.ReportDamagedLostFile(name);
            else
                owner.ReportUnreadableLostFile(name, new IOException("The file is held."));
        }

        (owner.NoticeCount, owner.DroppedNoticeCount).ShouldBe((RepoOwner.MaxQueuedNotices, 50));
        RepoOwnerTestHarness.DrainNotices(owner).Count.ShouldBe(RepoOwner.MaxQueuedNotices);
        owner.TryDequeueNotice(out _).ShouldBeFalse();

        // A report that was dropped is not taken for queued: the file is reported again at the next run, and then there is room.
        owner.ReportDamagedLostFile(dropped[0]);
        RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().LostFile.ShouldBe(dropped[0]);
    }

    [TestMethod]
    public async Task Notices_QueueFullOfReports_ASessionStartsNoticeIsStillKept()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        RepoOwnerTestHarness.DrainNotices(owner);

        // Nothing has raised the notices for a long time, and the runs have gone on reporting files.
        for (int i = 0; i < RepoOwner.MaxQueuedNotices + 50; i++)
            owner.ReportDamagedLostFile(new JournalLostFileName(JournalTransactionId.Create(), h.Time.UtcNow.UtcDateTime));

        (owner.NoticeCount, owner.DroppedNoticeCount).ShouldBe((RepoOwner.MaxQueuedNotices, 50));

        // The session of the instance ends, and the next operation starts a new one.
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        RepoOwnerTestHarness.FailHealthCheck(owner);

        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        open.State.ShouldBe(JournalTransactionState.Abandoned);

        // What that start found is reported once and never again, so it has a place that no number of reports can take.
        (owner.NoticeCount, owner.DroppedNoticeCount).ShouldBe((RepoOwner.MaxQueuedNotices + 1, 50));

        var notices = RepoOwnerTestHarness.DrainNotices(owner);
        var start = notices[^1].SessionStart.ShouldNotBeNull();

        notices.Count(n => n.Kind is RepoOwnerNoticeKind.SessionStarted).ShouldBe(1);
        (start.Number, start.IsFirstSession, start.Journal.Abandoned).ShouldBe((2, false, 1));
    }

    [TestMethod]
    public async Task Notices_MoreSessionStartsThanAreKept_TheOldestGoAndTheLatestStays()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        int extra = RepoOwner.MaxQueuedSessionStarts + 3;

        for (int i = 0; i < extra; i++)
        {
            RepoOwnerTestHarness.FailHealthCheck(owner);
            await owner.EnsureLockAsync();
        }

        owner.SessionCount.ShouldBe(extra + 1);
        (owner.NoticeCount, owner.DroppedNoticeCount).ShouldBe((RepoOwner.MaxQueuedSessionStarts, 4));

        var numbers = RepoOwnerTestHarness.DrainNotices(owner).Select(n => n.SessionStart.ShouldNotBeNull().Number).ToList();

        numbers.ShouldBe(Enumerable.Range(extra + 2 - RepoOwner.MaxQueuedSessionStarts, RepoOwner.MaxQueuedSessionStarts));
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);
    }

    // Confirming ownership

    [TestMethod]
    public async Task OwnershipCheck_WhileSomethingElseReadsTheSessionFile_StillConfirms()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var session = h.Layout.SessionFilePath;

        // A scanner or a backup agent can open the session file only in a way that shares what the owner's handle does, and that keeps nothing from
        // being read by its path.
        using (session.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            owner.ConfirmOwnership().ShouldBeTrue();
            owner.RunHealthCheck();
            owner.IsLockHeld.ShouldBeTrue();
        }

        // And nothing can open it in a way that would, for as long as the owner keeps its handle. So a session file that cannot be read by its path
        // is never the owner's own.
        Should.Throw<IOException>(() => session.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.None).Dispose());
        owner.ConfirmOwnership().ShouldBeTrue();
    }

    [TestMethod]
    public async Task SessionFileThatCannotBeReadForAWhile_CostsTheSession()
    {
        // Elsewhere a lock on a range is advisory and stops no read (see SessionFile_LockOnARangeOfIt in RepoGroupsTests).
        if (!OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("A lock on a range of a file keeps other handles from reading it only on Windows.");

        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var sessionId = h.ReadSessionIdOnDisk();
        RepoOwnerTestHarness.DrainNotices(owner);
        owner.TakeRunDue();

        // Something opens the session file as the sharing rules allow beside the owner's handle, to read and sharing everything, and locks a range
        // of it, as a backup or sync agent can. Until it lets go, no other handle can read or write those bytes, the owner's own included.
        using (var agent = h.Layout.SessionFilePath.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            agent.Lock(0, 1024);

            // A check cannot read the ID by its path. It cannot tell that from another file at the path, so it gives the lock up.
            owner.ConfirmOwnership().ShouldBeFalse();
            owner.IsLockHeld.ShouldBeFalse();

            // The takes that follow get the lock file and cannot write their ID. They fail, to be made again, and start no session.
            var result = await owner.TryEnsureLockAsync(TimeSpan.FromMilliseconds(500));

            result.Status.ShouldBe(RepoLockStatus.TimedOut);
            result.Error.ShouldBeAssignableTo<IOException>();
            owner.SessionCount.ShouldBe(1);
            RepoOwnerTestHarness.ReadSessionIdOnDisk(agent).ShouldBe(sessionId);

            agent.Unlock(0, 1024);
        }

        // Once the file can be written again, the take is complete. The file was the instance's own all along and nobody else has owned the
        // repository, and giving the lock up for it has cost the session all the same: every take starts a new one.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        owner.SessionId.ShouldNotBe(sessionId);
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull().Number.ShouldBe(2);
    }

    [TestMethod]
    public async Task OwnershipConfirmation_IsTimed_SoThatARunNeedNotConfirmAgainWithinASecond()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = h.NewOwner();
        var second = TimeSpan.FromSeconds(1);
        int probes = 0;

        // Without the lock there is nothing to confirm and nothing that stands.
        owner.TryGetLastOwnershipConfirmation(out _).ShouldBeFalse();
        owner.ConfirmOwnership(TimeSpan.FromHours(1)).ShouldBeFalse();

        h.Time.Advance(TimeSpan.FromMinutes(3));
        await owner.OpenAsync(create: true);

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.Probing)
                probes++;
        };

        // A take counts as a confirmation.
        owner.TryGetLastOwnershipConfirmation(out long confirmed).ShouldBeTrue();
        confirmed.ShouldBe(h.Time.GetTimestamp());

        // Less than a second old: it stands, and nothing is probed or read.
        h.Time.Advance(TimeSpan.FromMilliseconds(999));
        owner.ConfirmOwnership(second).ShouldBeTrue();
        probes.ShouldBe(0);
        owner.TryGetLastOwnershipConfirmation(out long unchanged).ShouldBeTrue();
        unchanged.ShouldBe(confirmed);

        // A second old: checked again, and the time of the check is kept.
        h.Time.Advance(TimeSpan.FromMilliseconds(1));
        owner.ConfirmOwnership(second).ShouldBeTrue();
        probes.ShouldBe(1);
        owner.TryGetLastOwnershipConfirmation(out confirmed).ShouldBeTrue();
        confirmed.ShouldBe(h.Time.GetTimestamp());

        // Zero always checks, and so do the check without an age and a health check.
        owner.ConfirmOwnership(TimeSpan.Zero).ShouldBeTrue();
        owner.ConfirmOwnership().ShouldBeTrue();
        owner.RunHealthCheck();
        probes.ShouldBe(4);

        // A check that fails gives the lock up, and no earlier confirmation stands after that, however recent.
        RepoOwnerTestHarness.FailNextProbe(owner);
        owner.ConfirmOwnership(TimeSpan.Zero).ShouldBeFalse();
        owner.ConfirmOwnership(TimeSpan.FromHours(1)).ShouldBeFalse();
        owner.TryGetLastOwnershipConfirmation(out _).ShouldBeFalse();

        // The take that follows is the next confirmation.
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await owner.EnsureLockAsync();
        owner.TryGetLastOwnershipConfirmation(out confirmed).ShouldBeTrue();
        confirmed.ShouldBe(h.Time.GetTimestamp());
    }

    // A failed health check with a transaction open, staged and unstaged

    [TestMethod]
    public async Task FailedHealthCheck_NobodyElseTookTheLock_TheNextTakeStartsANewSessionAllTheSame()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, stagedFile) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var firstId = h.ReadSessionIdOnDisk();
        RepoOwnerTestHarness.DrainNotices(owner);
        owner.TakeRunDue();

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // The check gave the lock up and took nothing back by itself, and no later check does either.
        owner.SessionId.ShouldBeNull();
        owner.RunHealthCheck();
        owner.ConfirmOwnership().ShouldBeFalse();
        owner.IsLockHeld.ShouldBeFalse();
        h.ReadSessionIdOnDisk().ShouldBe(firstId);

        // The application's next operation takes the lock again. The file holds the very ID that this instance wrote, and nobody else has owned the
        // repository in between. The take does not look: the session ended when the lock was given up, so it writes a new ID and starts a new
        // session.
        await owner.EnsureLockAsync();

        owner.IsLockHeld.ShouldBeTrue();
        owner.SessionCount.ShouldBe(2);
        owner.SessionId.ShouldNotBe(firstId);
        owner.SessionId.ShouldBe(h.ReadSessionIdOnDisk());

        // A transaction does not outlive its session: the one that was not staged is rolled back, and the staged one is lost.
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
        h.HasGroup(openFile).ShouldBeFalse();
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);
        h.HasGroup(stagedFile).ShouldBeTrue();

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Number, start.IsFirstSession, start.SessionId).ShouldBe((2, false, owner.SessionId!.Value));
        (start.Journal.Abandoned, start.Journal.Lost).ShouldBe((1, 1));
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);

        // And so does every take after it.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(3);
        RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull().Number.ShouldBe(3);
    }

    [TestMethod]
    public async Task FailedHealthCheck_AnotherInstanceTookTheLockInBetween_TheTransactionsAreEnded()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, stagedFile) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var (rollback, rollbackFile) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var empty = owner.Journal.Begin();
        RepoOwnerTestHarness.DrainNotices(owner);
        owner.TakeRunDue();

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // Another instance takes the lock, starts a session of its own over whatever it finds, and goes away again.
        await using (var other = h.NewOwner())
        {
            await other.EnsureLockAsync();

            h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
            h.HasGroup(openFile).ShouldBeFalse();
            h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);
        }

        // This instance knows that its session has ended, and nothing else: the states in its memory are as its own lines left them.
        (open.State, staged.State, open.Session.IsEnded).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged, true));

        // Its next operation takes the lock, which starts a new session and ends every transaction it has in memory.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        (open.State, empty.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Abandoned));
        (staged.State, rollback.State).ShouldBe((JournalTransactionState.Lost, JournalTransactionState.Lost));

        // What the new session holds is what its carry holds: the two lost transactions, which have no lost file yet, with their files.
        (owner.Journal.TransactionCount, owner.Journal.FileCount).ShouldBe((2, 2));

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();

        // This is what SessionRestarted reports: not the first session, and how many transactions were abandoned and how many ended as lost.
        (start.Number, start.IsFirstSession).ShouldBe((2, false));
        (start.Journal.Abandoned, start.Journal.Lost).ShouldBe((2, 2));

        // The other instance had decided both already, so this start decides nothing.
        (start.Journal.TransactionsRolledBack, start.Journal.TransactionsMadeLost, start.Journal.LostFiles).ShouldBe((0, 0, 0));
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);

        // An abandoned transaction is finished: it adds nothing and cannot be staged.
        var (added, refused) = await RepoOwnerTestHarness.TryAddAsync(owner, open);
        added.ShouldBe(JournalAddResult.TransactionEnded);
        h.HasGroup(refused).ShouldBeFalse();
        (await owner.Journal.StageAsync(open)).Outcome.ShouldBe(JournalStageOutcome.TransactionEnded);

        // A lost one has one right left: a database commit that was in flight and returns is still written, as a late commit.
        (await owner.Journal.CommitAsync(staged)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.StateInJournal(staged).ShouldBe(JournalReadState.Committed);
        h.HasGroup(stagedFile).ShouldBeTrue();

        // And a rollback of one removes nothing: it is resolved as a lost transaction.
        (await owner.Journal.RollbackAsync(rollback)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        h.StateInJournal(rollback).ShouldBe(JournalReadState.Lost);
        h.HasGroup(rollbackFile).ShouldBeTrue();
    }

    [TestMethod]
    public async Task FailedHealthCheck_AnotherInstanceStillHoldsTheLock_TheOperationGivesUp_AndNoSessionIsStarted()
    {
        var h = new RepoOwnerTestHarness();

        // A wait of a second: long enough for a take to have failed at least once on a machine that is busy.
        await using var owner = h.NewRealTimeOwner(accessWait: TimeSpan.FromSeconds(1));

        // One take without a bound: the access wait is short for the operations below, and an open is bounded by it.
        await owner.TakeOnceAsync(create: true);
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        owner.Journal.TryBeginAttempt(staged).ShouldBe(JournalAttemptResult.Started);

        RepoOwnerTestHarness.FailHealthCheck(owner);

        await using var other = await h.OpenNewOwnerAsync(create: false);

        // The lock cannot be had within the access wait. What each operation does then is its own business: this is what it is told.
        var result = await owner.TryEnsureLockAsync();

        (result.Status, result.IsTakeInProgress).ShouldBe((RepoLockStatus.TimedOut, false));
        result.Error.ShouldBeAssignableTo<IOException>();
        await Should.ThrowAsync<TimeoutException>(async () => await owner.EnsureLockAsync());

        // No session start was made by this instance, so its memory is as it was, but for the session that has ended.
        owner.SessionCount.ShouldBe(1);
        (open.State, staged.State, open.Session.IsEnded).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged, true));

        // A transaction does not outlive its session: an add is refused and creates nothing, and so is a staging.
        var (added, refused) = await RepoOwnerTestHarness.TryAddAsync(owner, open);
        added.ShouldBe(JournalAddResult.SessionEnded);
        h.HasGroup(refused).ShouldBeFalse();
        (await owner.Journal.StageAsync(open)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);

        // A commit that arrives is written as a late commit, whose take cannot be made while the other instance holds the lock. It was tried
        // once: the other owner holds the transaction as lost and will resolve it against the database.
        (await owner.Journal.CommitAsync(staged)).Outcome.ShouldBe(JournalCommitOutcome.LateCommitFailed);
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);
    }

    [TestMethod]
    public async Task OwnershipCheckOfTheJournal_Fails_GivesTheLockUp_AndTakesNothingBack()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, stagedFile) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);

        // The confirmed flush of a staging checks ownership after the flush. The check fails: the session has ended, and the lock is given up.
        RepoOwnerTestHarness.FailNextProbe(owner);
        var stage = await owner.Journal.StageAsync(open);

        stage.Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        (owner.IsLockHeld, owner.IsTakeInProgress, owner.JournalSession).ShouldBe((false, false, null));

        // A run does not start without the lock. Neither takes the lock back.
        owner.TryEnterRun(out _).ShouldBe(RepoRunEntry.NotOwner);
        owner.IsLockHeld.ShouldBeFalse();
        owner.SessionCount.ShouldBe(1);

        // The next operation of the application takes the lock, which starts a new session. The transactions ended with the one before. Both
        // have a staging in the journal, so both are lost, also the one whose database commit could never have run: the new session cannot
        // know that. Nothing of either is removed.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        (h.StateInJournal(open), h.StateInJournal(staged)).ShouldBe((JournalReadState.Lost, JournalReadState.Lost));
        (await owner.Journal.RollbackAsync(staged)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        (await owner.Journal.StageAsync(open)).Outcome.ShouldBe(JournalStageOutcome.TransactionEnded);
        (h.HasGroup(openFile), h.HasGroup(stagedFile)).ShouldBe((true, true));
    }

    // A session start that is interrupted

    [TestMethod]
    public async Task SessionStart_InterruptedAfterItWroteItsId_IsMadeAgainFromTheStart()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var firstId = h.ReadSessionIdOnDisk();
        RepoOwnerTestHarness.DrainNotices(owner);

        // The session ends, and the take that follows is interrupted once it has written its ID.
        RepoOwnerTestHarness.FailHealthCheck(owner);

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdWritten)
                throw new IOException("The volume went away again.");
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        // The start wrote its ID and did nothing else. The instance has no session and no lock, and nothing was ended or handed on.
        var interruptedId = h.ReadSessionIdOnDisk();
        interruptedId.ShouldNotBe(firstId);
        (owner.IsLockHeld, owner.IsTakeInProgress, owner.SessionCount).ShouldBe((false, false, 1));
        (open.State, staged.State).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged));
        RepoOwnerTestHarness.DrainNotices(owner).ShouldBeEmpty();
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // The instance takes the lock again. The file holds the very ID it wrote, which the take does not read: it starts a session again, from
        // the first step, under another ID.
        owner.StepHook = null;
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        h.ReadSessionIdOnDisk().ShouldNotBe(interruptedId);
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        h.HasGroup(openFile).ShouldBeFalse();
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Number, start.Journal.Abandoned, start.Journal.Lost).ShouldBe((2, 1, 1));
    }

    [TestMethod]
    public async Task SessionStart_InterruptedInsideTheJournal_IsMadeAgain_AndEndsNothingTwice()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        RepoOwnerTestHarness.DrainNotices(owner);

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // The journal has ended the transactions in memory and put its carry in place, and has created no segment and finished no rollback yet.
        owner.Journal.StepHook = (step, _) =>
        {
            if (step is JournalStep.SessionCarryMoved)
                throw new IOException("The volume went away again.");
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        (owner.IsLockHeld, owner.SessionCount).ShouldBe((false, 1));
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        h.StateInJournal(open).ShouldBe(JournalReadState.RollingBack);
        h.HasGroup(openFile).ShouldBeTrue();
        RepoOwnerTestHarness.DrainNotices(owner).ShouldBeEmpty();

        owner.Journal.StepHook = null;
        await owner.EnsureLockAsync();

        // The second start finds one carry with nothing above it, which holds the first start's decisions, and uses it as it is: the rollback
        // that was decided is finished, and nothing is ended, decided or counted twice.
        owner.SessionCount.ShouldBe(2);
        h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
        h.HasGroup(openFile).ShouldBeFalse();
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Journal.Abandoned, start.Journal.Lost, start.Journal.TransactionsRolledBack, start.Journal.TransactionsMadeLost).ShouldBe((0, 0, 0, 0));
        start.Journal.RollbacksFinished.ShouldBe(1);
    }

    [TestMethod]
    public async Task SessionStart_OfAnotherInstanceInterruptedAfterItWroteItsId_TheFirstInstanceStartsOver()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var firstId = h.ReadSessionIdOnDisk();

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // Another instance takes the lock, writes its ID, and stops before it has changed anything else.
        await using (var other = h.NewOwner())
        {
            other.StepHook = step =>
            {
                if (step is RepoOwnerStep.SessionIdWritten)
                    throw new IOException("The process was stopped.");
            };

            await Should.ThrowAsync<IOException>(() => other.TakeOnceAsync());
            other.SessionCount.ShouldBe(0);
        }

        h.ReadSessionIdOnDisk().ShouldNotBe(firstId);
        h.StateInJournal(open).ShouldBe(JournalReadState.NotStaged);
        h.StateInJournal(staged).ShouldBe(JournalReadState.Staged);

        // From the moment the other start wrote its ID, an ownership check of the first instance reads a value it did not write, even though that
        // start never finished and the records look untouched. Its next take starts over, as every take does.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        h.StateInJournal(open).ShouldBe(JournalReadState.Ended);
        h.HasGroup(openFile).ShouldBeFalse();
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);
    }

    [TestMethod]
    public async Task Take_SessionFileCannotBeOpened_TheTakeFails_AndTheNextStartsANewSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var firstId = h.ReadSessionIdOnDisk();

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // Something holds the session file, so the take cannot open it and fails with the lock, having written nothing.
        using (h.Layout.SessionFilePath.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());
        }

        (owner.IsLockHeld, owner.SessionCount).ShouldBe((false, 1));
        h.ReadSessionIdOnDisk().ShouldBe(firstId);
        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();

        // The ID on disk is still the one it wrote. The next take does not read it, and starts a new session.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        owner.SessionId.ShouldNotBe(firstId);
        open.State.ShouldBe(JournalTransactionState.Abandoned);
    }

    // A write of the session ID that fails: the take fails and is made again, and nothing goes on across a take

    [TestMethod]
    [DataRow(false, "nothing")]
    [DataRow(true, "nothing")]
    [DataRow(true, "the old ID")]
    [DataRow(false, "another instance")]
    [DataRow(true, "another instance")]
    [DataRow(false, "another ID")]
    [DataRow(true, "another ID")]
    [DataRow(false, "torn")]
    [DataRow(true, "torn")]
    [DataRow(false, "missing")]
    [DataRow(true, "missing")]
    public async Task Take_WhoseWriteOfTheIdFails_Fails_AndTheNextTakeStartsANewSession_WhateverTheFileHolds(bool reachesTheFile, string then)
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var firstId = h.ReadSessionIdOnDisk();
        RepoOwnerTestHarness.DrainNotices(owner);

        // The lock is lost, and the write of the next take's ID fails: before anything reaches the file, as on a volume that goes away again, or
        // after the new ID is in the file, as when the flush fails.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        await RepoOwnerTestHarness.FailTakeAtSessionIdWriteAsync(
            owner, reachesTheFile ? RepoOwnerStep.SessionIdWritten : RepoOwnerStep.SessionIdWriting);

        var triedOrFirstId = h.ReadSessionIdOnDisk();
        (triedOrFirstId == firstId).ShouldBe(!reachesTheFile);
        ShouldHoldNothingAndHaveStartedNoSession(h, owner);

        // Whatever the file comes to hold while the instance does not have the lock: the ID of its last session or the one that was tried, both
        // of which it wrote itself, the ID of another owner, or nothing that an instance writes.
        switch (then)
        {
            case "nothing":
                break;

            case "the old ID":
                h.WriteSessionIdOnDisk(firstId);
                break;

            case "another instance":
                await using (var other = h.NewOwner())
                {
                    await other.OpenAsync(create: false);
                }

                break;

            case "another ID":
                h.WriteSessionIdOnDisk(Guid.NewGuid());
                break;

            case "torn":
                File.WriteAllText(h.Layout.SessionFilePath.PathExport, triedOrFirstId.ToString("N")[..20]);
                break;

            default:
                File.Delete(h.Layout.SessionFilePath.PathExport);
                break;
        }

        // The take is made again. It reads nothing and accepts nothing: it writes a new ID and starts a new session, also over a file that holds
        // an ID of the instance's own.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        owner.SessionId.ShouldBe(h.ReadSessionIdOnDisk());
        new[] { firstId, triedOrFirstId }.ShouldNotContain(owner.SessionId!.Value);
        owner.ConfirmOwnership().ShouldBeTrue();

        // The transactions of the session before have ended with it.
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        h.HasGroup(openFile).ShouldBeFalse();

        // Another instance that started a session in between ended the transaction that was not staged, and its carry holds no line of it.
        h.StateInJournal(open).ShouldBe(then is "another instance" ? null : JournalReadState.Ended);
        h.StateInJournal(staged).ShouldBe(JournalReadState.Lost);

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.Number, start.SessionId).ShouldBe((2, owner.SessionId.Value));
    }

    [TestMethod]
    public async Task Take_WriteOfTheIdFailsSeveralTimesInARow_EachTakeFails_AndTheOneThatSucceedsStartsOneSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var ids = new List<Guid> { h.ReadSessionIdOnDisk() };
        RepoOwnerTestHarness.DrainNotices(owner);
        owner.TakeRunDue();

        RepoOwnerTestHarness.FailHealthCheck(owner);

        // Writes that do not reach the file and writes that do, in turn, and a take that cannot even open the session file between them.
        foreach (bool reachesTheFile in new[] { false, true, true, false, true, false })
        {
            await RepoOwnerTestHarness.FailTakeAtSessionIdWriteAsync(
                owner, reachesTheFile ? RepoOwnerStep.SessionIdWritten : RepoOwnerStep.SessionIdWriting);

            // Each write is of a value that was never written before, and a write that failed before it reached the file changed nothing.
            var onDisk = h.ReadSessionIdOnDisk();

            if (reachesTheFile)
                ids.ShouldNotContain(onDisk);
            else
                onDisk.ShouldBe(ids[^1]);

            if (reachesTheFile)
                ids.Add(onDisk);

            ShouldHoldNothingAndHaveStartedNoSession(h, owner);

            using (h.Layout.SessionFilePath.OpenStream(FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());
            }

            ShouldHoldNothingAndHaveStartedNoSession(h, owner);
        }

        // None of them was a session: nothing was handed on and no run was made due.
        owner.RunDue.ShouldBe(RepoRunDue.None);

        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        owner.SessionId.ShouldBe(h.ReadSessionIdOnDisk());
        ids.ShouldNotContain(owner.SessionId!.Value);
        open.State.ShouldBe(JournalTransactionState.Abandoned);

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        start.Number.ShouldBe(2);
        owner.RunDue.ShouldBe(RepoRunDue.SessionStarted);
    }

    [TestMethod]
    public async Task Take_WriteOfTheIdThatALockOnTheFileKeepsFromBeingMade_FailsTheTakes_AndTheOneThatFollowsStartsANewSession()
    {
        if (!OperatingSystem.IsWindows())
            throw new AssertInconclusiveException("A shared lock on a range of a file keeps every handle from writing the range only on Windows.");

        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var firstId = h.ReadSessionIdOnDisk();
        RepoOwnerTestHarness.DrainNotices(owner);
        owner.TakeRunDue();

        // Something opens the session file as the sharing rules allow beside the owner's handle and takes a shared lock on a range of it. Every
        // handle goes on reading the ID, so an ownership check still passes, and no handle can write it, the owner's own included.
        using (var agent = h.Layout.SessionFilePath.OpenHandle(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            SharedRangeLock.Lock(agent);
            owner.ConfirmOwnership().ShouldBeTrue();

            // The instance loses the lock for another reason. Each take that follows fails at the write of its ID, with nothing in between that
            // a test put there: these are writes that the file system refuses.
            RepoOwnerTestHarness.FailHealthCheck(owner);

            int writesTried = 0;
            int writesMade = 0;

            owner.StepHook = step =>
            {
                writesTried += step is RepoOwnerStep.SessionIdWriting ? 1 : 0;
                writesMade += step is RepoOwnerStep.SessionIdWritten ? 1 : 0;
            };

            // Several in a row, each one take that got as far as its write and no further.
            for (int i = 1; i <= 3; i++)
            {
                await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());
                (writesTried, writesMade).ShouldBe((i, 0));
            }

            h.ReadSessionIdOnDisk().ShouldBe(firstId);
            ShouldHoldNothingAndHaveStartedNoSession(h, owner);
        }

        // Once the write can be made, the take is complete, with a new session. That the file held the instance's own ID all along changes nothing.
        owner.StepHook = null;
        await owner.EnsureLockAsync();

        owner.SessionId.ShouldNotBe(firstId);
        (owner.SessionCount, open.State).ShouldBe((2, JournalTransactionState.Abandoned));
    }

    // After a take that failed at the write of its session ID: the instance holds nothing and confirms nothing, has started no session and handed
    // nothing on, and has closed what it opened.
    private static void ShouldHoldNothingAndHaveStartedNoSession(RepoOwnerTestHarness h, RepoOwner owner)
    {
        (owner.IsLockHeld, owner.IsTakeInProgress, owner.SessionCount).ShouldBe((false, false, 1));
        owner.SessionId.ShouldBeNull();
        owner.JournalSession.ShouldBeNull();
        owner.ConfirmOwnership().ShouldBeFalse();
        owner.ConfirmOwnership(TimeSpan.FromHours(1)).ShouldBeFalse();
        RepoOwnerTestHarness.DrainNotices(owner).ShouldBeEmpty();

        RepoLockFile.Open(h.Layout.LockFilePath).Dispose();
    }

    // A repository directory swapped under a live instance

    [TestMethod]
    public async Task DirectorySwappedUnderALiveInstance_IsCaughtByTheReadOfTheSessionId()
    {
        var h = new RepoOwnerTestHarness(createDirectory: false);
        var first = h.Root.CombineDirectory("first", PathOptions.None);
        var second = h.Root.CombineDirectory("second", PathOptions.None);

        // Another repository, with content and a session of its own.
        Guid secondRepositoryId;
        var secondFile = FileId.CreateSequential().Guid;

        await using (var other = h.NewOwner(second))
        {
            await other.OpenAsync(create: true);
            secondRepositoryId = other.RepositoryId;
            RepoOwnerTestHarness.CreateGroup(other.Layout, secondFile);
        }

        first.Create();
        DirectorySwap.Link(h.BaseDirectory, first);

        await using var owner = await h.OpenNewOwnerAsync();
        var firstRepositoryId = owner.RepositoryId;
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        owner.ConfirmOwnership().ShouldBeTrue();
        RepoOwnerTestHarness.DrainNotices(owner);

        // The path now leads to the other repository. Every handle of the instance stays on the files of the first: its lock handle still works, and
        // a read through its session handle still gives its own ID.
        DirectorySwap.Relink(h.BaseDirectory, second);

        owner.IsLockHeld.ShouldBeTrue();

        // Only the read of the session ID by its path catches it.
        owner.ConfirmOwnership().ShouldBeFalse();
        owner.IsLockHeld.ShouldBeFalse();

        // The instance treats that exactly as having lost the lock. Its next operation takes the lock of the directory that is there now and starts
        // a new session: its transactions are ended, and nothing of them is carried into the other repository.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        owner.RepositoryId.ShouldBe(secondRepositoryId);
        owner.RepositoryId.ShouldNotBe(firstRepositoryId);
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        (await RepoOwnerTestHarness.TryAddAsync(owner, open)).Result.ShouldBe(JournalAddResult.TransactionEnded);

        var start = RepoOwnerTestHarness.DrainNotices(owner).ShouldHaveSingleItem().SessionStart.ShouldNotBeNull();
        (start.IsFirstSession, start.Journal.Abandoned, start.Journal.Lost).ShouldBe((false, 1, 1));

        // The other repository is as it was: its journal holds no line of the two transactions. The first one keeps their lines for whoever
        // opens it next.
        h.ReadJournal().Lines.ShouldBeEmpty();
        h.HasGroup(secondFile).ShouldBeTrue();
        h.HasGroup(openFile).ShouldBeFalse();

        var firstLayout = new RepoLayout(first);
        var firstJournal = JournalReaderTestHarness.Read(JournalListing.Read(firstLayout.Journal.Directory));

        (firstJournal.StateOf(open.TransactionId), firstJournal.StateOf(staged.TransactionId))
            .ShouldBe((JournalReadState.NotStaged, JournalReadState.Staged));

        firstLayout.GetGroupDirectory(openFile).Exists.ShouldBeTrue();
    }

    [TestMethod]
    public async Task DirectorySwappedUnderALiveInstance_ToOneWhoseSessionFileCannotBeRead_CountsAsLost()
    {
        var h = new RepoOwnerTestHarness(createDirectory: false);
        var first = h.Root.CombineDirectory("first", PathOptions.None);
        var second = h.Root.CombineDirectory("second", PathOptions.None);

        await using (var other = h.NewOwner(second))
        {
            await other.OpenAsync(create: true);
        }

        first.Create();
        DirectorySwap.Link(h.BaseDirectory, first);

        await using var owner = await h.OpenNewOwnerAsync();
        var (open, _) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);

        DirectorySwap.Relink(h.BaseDirectory, second);

        // Something holds the session file of the directory that is at the path now, in a way that keeps it from being read.
        using (second.CombineFile(SessionFile.FileName, PathOptions.None).OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // The instance's own handles still work, and its own session file still holds its ID. But the file at the path cannot be its own file:
            // nothing can hold that one this way while the instance has it open. What cannot be read counts as lost, and is not answered from the
            // file that the instance still has open, which would say "still mine" for as long as the other file is held.
            owner.ConfirmOwnership().ShouldBeFalse();
            owner.IsLockHeld.ShouldBeFalse();
            open.State.ShouldBe(JournalTransactionState.Open);
        }

        // The next operation takes the lock of the directory that is there, and starts a new session over it.
        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        open.State.ShouldBe(JournalTransactionState.Abandoned);
    }

    [TestMethod]
    public async Task VolumeCameBackWithOtherContent_TheTakeStartsANewSession()
    {
        var h = new RepoOwnerTestHarness();
        await using var owner = await h.OpenNewOwnerAsync();
        var (open, openFile) = await RepoOwnerTestHarness.OpenWithFileAsync(owner);
        var (staged, _) = await RepoOwnerTestHarness.StagedWithFileAsync(owner);
        var repositoryId = owner.RepositoryId;

        // The volume goes, and the handles with it.
        RepoOwnerTestHarness.FailHealthCheck(owner);

        // What comes back at the path is an earlier state of the same repository: no records, no added groups, and no session ID of this instance.
        var later = h.Root.CombineDirectory("later", PathOptions.None);
        h.BaseDirectory.MoveTo(later);

        await using (var earlier = h.NewOwner())
        {
            await earlier.OpenAsync(create: true);
        }

        await owner.EnsureLockAsync();

        owner.SessionCount.ShouldBe(2);
        owner.RepositoryId.ShouldNotBe(repositoryId);
        (open.State, staged.State).ShouldBe((JournalTransactionState.Abandoned, JournalTransactionState.Lost));
        h.ReadJournal().Lines.ShouldBeEmpty();
        h.HasGroup(openFile).ShouldBeFalse();

        // A commit that still arrives for the lost transaction is written as a late commit: a line that commits a transaction of which this
        // journal holds no other line, and no lost file. The run that reads it finds nothing to act on.
        (await owner.Journal.CommitAsync(staged)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.StateInJournal(staged).ShouldBe(JournalReadState.LateCommit);
    }
}
