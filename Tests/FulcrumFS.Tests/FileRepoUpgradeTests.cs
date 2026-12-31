using FulcrumFS.Journal;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The upgrade of a repository of format version 1 or 2 through the public class (the plan's section 12, and 15.1 for the event): the operation whose
// open makes the upgrade raises RepositoryUpgraded at its end, once, with the repository as the sender and what the upgrade did, after the corruption
// of the journals that the upgrade found damaged and before the other events of the session start; an upgrade that takes several opens raises it for
// each; what a handler throws is listed in the next run's result; the dry run changes nothing and says what the upgrade that follows does; and what
// refuses an upgrade, or a repository that has been upgraded, says what to do.
//
// What the upgrade makes of each entry, and how it is stopped and carried on, is for RepoUpgradeTests and RepoUpgradeInterruptionTests.
[PrefixTestClass]
public sealed class FileRepoUpgradeTests
{
    public required TestContext TestContext { get; set; }

    // The operation that upgrades

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1, nameof(FileRepo.EnsureInitializedAsync))]
    [DataRow(RepoFormatVersion.Version1, nameof(FileRepo.EnsureCreatedAsync))]
    [DataRow(RepoFormatVersion.Version1, nameof(FileRepo.RunHousekeepingAsync))]
    [DataRow(RepoFormatVersion.Version2, nameof(FileRepo.EnsureInitializedAsync))]
    [DataRow(RepoFormatVersion.Version2, nameof(FileRepo.EnsureCreatedAsync))]
    [DataRow(RepoFormatVersion.Version2, nameof(FileRepo.RunHousekeepingAsync))]
    public async Task RepositoryUpgraded_IsRaisedOnceAtTheEndOfTheOperationThatOpensARepositoryOfAnEarlierFormat_WithWhatTheUpgradeDid(
        RepoFormatVersion formatVersion, string operation)
    {
        var h = new RepoUpgradeTestHarness(formatVersion);
        var files = h.AddFiles(2);
        h.DeleteFiles(files[0]);
        h.WriteIndeterminateMarker(out _);
        h.WriteUnrecognized("Thumbs.db", "Written by Windows Explorer.");

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<(FileRepo Sender, RepoUpgradeResult Upgrade)>();

        repo.RepositoryUpgraded += (sender, upgrade) => raised.Add((sender, upgrade));

        await OpenByAsync(repo, operation);

        var (sender, upgrade) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(repo);

        (upgrade.IsDryRun, upgrade.IsNeeded, upgrade.FromFormatVersion, upgrade.IsCarriedOn, upgrade.IsComplete)
            .ShouldBe((false, true, formatVersion, false, true));

        (upgrade.GetCount(RepoUpgradeEntryKind.IndeterminateMarker), upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles)
            .ShouldBe((1, 1, 1, 1, 1));

        upgrade.Unrecognized.ShouldBe(["Thumbs.db"]);
        upgrade.SetAside.ShouldBe(["Thumbs.db"]);
        upgrade.LeftoversDirectory.ShouldBe(h.LeftoversDirectory);
        (upgrade.Left.Count, upgrade.ConvertedNotRemoved.Count, upgrade.DamagedJournals.Count).ShouldBe((0, 0, 0));

        h.ReadInfo().Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        h.CleanupEntries().ShouldBeNull();
        h.ShouldRefuseVersion2();

        // Raised once: the operations after it find a repository that needs no upgrade.
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);
        await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        raised.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task RepositoryUpgraded_ComesAfterCorruptionDetectedForEachJournalThatTheUpgradeFoundDamaged()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal(files: 2);
        h.WriteDeleteMarker(out _);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<string>();
        var senders = new List<object>();

        repo.CorruptionDetected += (sender, info) =>
        {
            senders.Add(sender);
            raised.Add($"{info.Kind} {info.JournalFilePath}");
        };

        repo.RepositoryUpgraded += (sender, upgrade) =>
        {
            senders.Add(sender);
            raised.Add($"upgraded, damaged {string.Join(", ", upgrade.DamagedJournals)}");
        };

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        raised.ShouldBe([$"{RepoCorruptionKind.DamagedJournalFile} cleanup/{damaged}", $"upgraded, damaged {damaged}"]);
        senders.ShouldAllBe(s => ReferenceEquals(s, repo));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task RepositoryUpgraded_UpgradeThatTakesSeveralOpens_IsRaisedForEachTake_BeforeTheOtherEventsOfItsSessionStart()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
        h.WriteDeleteMarker(out _);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var upgrades = new List<RepoUpgradeResult>();
        var overdue = new List<RepoHousekeepingOverdueInfo>();
        var raised = new List<string>();

        repo.RepositoryUpgraded += (_, upgrade) =>
        {
            upgrades.Add(upgrade);
            raised.Add(nameof(repo.RepositoryUpgraded));
        };

        repo.SessionRestarted += (_, _) => raised.Add(nameof(repo.SessionRestarted));

        repo.HousekeepingOverdue += (_, info) =>
        {
            overdue.Add(info);
            raised.Add(nameof(repo.HousekeepingOverdue));
        };

        // As a transaction of format version 2 that is still running holds its records: the upgrade leaves the entry, and the repository is used all
        // the same.
        using (EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
            await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        raised.ShouldBe([nameof(repo.RepositoryUpgraded)]);

        var first = upgrades[0];
        (first.FromFormatVersion, first.IsCarriedOn, first.IsComplete, first.LostLines, first.WaitingLines)
            .ShouldBe((RepoFormatVersion.Version2, false, false, 0, 1));

        var left = first.Left.ShouldHaveSingleItem();
        (left.Name, left.Kind).ShouldBe((held, RepoUpgradeEntryKind.IndeterminateMarker));
        left.Failure.ShouldBeAssignableTo<IOException>();
        left.ToString().ShouldStartWith($"{held} ({nameof(RepoUpgradeEntryKind.IndeterminateMarker)}): ");

        // More than a week later the session ends, and the next operation's take carries the upgrade on. The time of the first take stands in for the
        // last run, which no take has completed: the carried on take keeps it.
        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);
        h.Owners.Time.Advance(TimeSpan.FromDays(8));
        raised.Clear();

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        raised.ShouldBe([nameof(repo.RepositoryUpgraded), nameof(repo.SessionRestarted), nameof(repo.HousekeepingOverdue)]);

        var carriedOn = upgrades[1];
        (carriedOn.FromFormatVersion, carriedOn.IsCarriedOn, carriedOn.IsComplete, carriedOn.LostLines, carriedOn.WaitingLines)
            .ShouldBe((RepoFormatVersion.Version3, true, true, 1, 0));

        carriedOn.GetCount(RepoUpgradeEntryKind.IndeterminateMarker).ShouldBe(1);
        carriedOn.Left.ShouldBeEmpty();

        var info = overdue.ShouldHaveSingleItem();
        (info.Reason, info.LastCompletedRun).ShouldBe((RepoHousekeepingOverdueReason.LastRunTooOld, RepoOwnerTestHarness.StartTime));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task RepositoryUpgraded_UpgradeStoppedByACrash_IsNotRaisedForTheOpenThatFailed_AndIsRaisedByTheInstanceThatCarriesItOn()
    {
        var h = new RepoUpgradeTestHarness();
        RepoUpgradeTests.WriteEveryKind(h);

        var raised = new List<RepoUpgradeResult>();

        // The first lost file is in place when the process ends.
        await using (var crashed = FileRepoTestHarness.NewRepo(h.Owners))
        {
            crashed.RepositoryUpgraded += (_, upgrade) => raised.Add(upgrade);

            crashed.Owner.UpgradeStepHook = (step, _) =>
            {
                if (step is RepoUpgradeStep.FileMoved)
                    throw new SimulatedCrashException();
            };

            await Should.ThrowAsync<SimulatedCrashException>(() => crashed.EnsureInitializedAsync(TestContext.CancellationToken));
        }

        raised.ShouldBeEmpty();
        h.ReadInfo().IsUpgrading.ShouldBeTrue();

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        repo.RepositoryUpgraded += (_, upgrade) => raised.Add(upgrade);

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        var carriedOn = raised.ShouldHaveSingleItem();
        (carriedOn.FromFormatVersion, carriedOn.IsCarriedOn, carriedOn.IsComplete).ShouldBe((RepoFormatVersion.Version3, true, true));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task RepositoryUpgraded_UpgradeThatCannotSetEntriesAside_ReportsWhatItLeft_AndTheTakeThatCarriesItOnReportsThemSetAside()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal(files: 2);
        h.WriteUnrecognized("notes.txt", "A person's notes.");
        h.WriteDeleteMarker(out _);

        // A file in the way of the leftovers directory.
        var inTheWay = h.BaseDirectory.CombineFile(RepoUpgrade.LeftoversDirectoryName, PathOptions.None);
        File.WriteAllText(inTheWay.PathExport, "In the way.");

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<RepoUpgradeResult>();

        repo.RepositoryUpgraded += (_, upgrade) => raised.Add(upgrade);

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        var first = raised.ShouldHaveSingleItem();
        (first.IsComplete, first.SetAside.Count, first.LostLines, first.WaitingLines).ShouldBe((false, 0, 2, 1));
        first.DamagedJournals.ShouldBe([damaged]);
        first.Left.Select(e => (e.Name, e.Kind)).ShouldBe([("notes.txt", RepoUpgradeEntryKind.Unrecognized)]);
        first.ConvertedNotRemoved.Select(e => (e.Name, e.Kind)).ShouldBe([(damaged, RepoUpgradeEntryKind.DamagedJournal)]);

        // Once the file is out of the way, the next take sets both aside.
        inTheWay.Delete();
        RepoOwnerTestHarness.FailHealthCheck(repo.Owner);

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        raised.Count.ShouldBe(2);
        var carriedOn = raised[1];

        (carriedOn.IsCarriedOn, carriedOn.IsComplete).ShouldBe((true, true));
        carriedOn.SetAside.ShouldBe([damaged, "notes.txt"], ignoreOrder: true);
        carriedOn.LeftoversDirectory.Exists.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task RepositoryUpgraded_OperationThatGivesUpWhileTheUpgradeGoesOn_LeavesTheEventToTheNextOperation()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners, configure: o => o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1));
        var raised = new List<RepoUpgradeResult>();
        var gate = new RepoOwnerTestHarness.Gate();

        repo.RepositoryUpgraded += (_, upgrade) => raised.Add(upgrade);

        repo.Owner.UpgradeStepHook = (step, _) =>
        {
            if (step is RepoUpgradeStep.EntryRead)
                gate.Enter();
        };

        // The implicit open of an operation waits no longer than the access wait for an upgrade, as it does for anything else, and the take goes on.
        await Should.ThrowAsync<TimeoutException>(() => repo.EnsureOpenAsync(TestContext.CancellationToken).AsTask());
        repo.EndOperation(isFailing: true);

        raised.ShouldBeEmpty();

        gate.Open();

        // The short access wait is for the operation that gives up. The rest of the take can be slower than that on a loaded machine.
        (await repo.Owner.TryEnsureLockAsync(RepoOwnerTestHarness.Timeout, TestContext.CancellationToken)).Status.ShouldBe(RepoLockStatus.Held);
        raised.ShouldBeEmpty();
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        raised.ShouldHaveSingleItem().IsComplete.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    // What a handler throws

    [TestMethod]
    public async Task RepositoryUpgraded_HandlersThatThrow_DoNotFailTheOpen_EachSubscriberIsCalled_AndTheNextRunListsWhatEachThrew()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDeleteMarker(out _);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var first = new InvalidOperationException("The first handler failed.");
        var second = new InvalidOperationException("The second handler failed.");
        var called = new List<string>();

        repo.RepositoryUpgraded += (_, _) =>
        {
            called.Add("first");
            throw first;
        };

        repo.RepositoryUpgraded += (_, _) => called.Add("between");

        repo.RepositoryUpgraded += (_, _) =>
        {
            called.Add("second");
            throw second;
        };

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        called.ShouldBe(["first", "between", "second"]);
        repo.Owner.IsLockHeld.ShouldBeTrue();
        h.ShouldBeUpgraded();

        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBe([first, second]);
        (await repo.RunHousekeepingAsync(TestContext.CancellationToken)).EventHandlerExceptions.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task RepositoryUpgraded_OpenThatFailsAfterItUpgraded_IsRaisedByTheNextOpen_BeforeThatOpensOwn()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
        h.WriteDeleteMarker(out _);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<RepoUpgradeResult>();
        bool hasFailed = false;

        repo.RepositoryUpgraded += (_, upgrade) => raised.Add(upgrade);

        repo.Owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdWriting && !hasFailed)
            {
                hasFailed = true;
                throw new IOException("The session file could not be written.");
            }
        };

        // An attempt that upgrades what it can and then fails raises nothing: it has no session start to hand its result on with.
        using (EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
            await Should.ThrowAsync<IOException>(() => repo.Owner.TakeOnceAsync());

        raised.ShouldBeEmpty();

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        raised.Count.ShouldBe(2);
        (raised[0].IsCarriedOn, raised[0].IsComplete, raised[0].GetCount(RepoUpgradeEntryKind.DeleteMarker)).ShouldBe((false, false, 1));
        raised[0].Left.ShouldHaveSingleItem().Name.ShouldBe(held);
        (raised[1].IsCarriedOn, raised[1].IsComplete, raised[1].GetCount(RepoUpgradeEntryKind.IndeterminateMarker)).ShouldBe((true, true, 1));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task RepositoryUpgraded_WhenARunOpensTheRepository_ComesBeforeTheWarningOfUnresolvedFilesOfThatOpen()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDeleteMarker(out _);

        // Lost files at the threshold, as an upgrade that was stopped could have left them: the session start counts them.
        var lost = h.Layout.Journal.LostDirectory;
        lost.Create();

        for (int i = 0; i < RepoEvents.IndeterminateFilesThreshold; i++)
        {
            string name = RepoHousekeepingTestHarness.LostName(JournalTransactionId.Create(), RepoOwnerTestHarness.StartTime.UtcDateTime);
            File.WriteAllBytes(lost.CombineFile(name, PathOptions.None).PathExport, RepoHousekeepingTestHarness.RecordContent());
        }

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<string>();

        repo.RepositoryUpgraded += (_, _) => raised.Add(nameof(repo.RepositoryUpgraded));
        repo.IndeterminateFilesUnresolved += (_, _) => raised.Add(nameof(repo.IndeterminateFilesUnresolved));
        repo.HousekeepingRunCompleted += (_, _) => raised.Add(nameof(repo.HousekeepingRunCompleted));

        await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        raised.ShouldBe([nameof(repo.RepositoryUpgraded), nameof(repo.IndeterminateFilesUnresolved), nameof(repo.HousekeepingRunCompleted)]);
    }

    [TestMethod]
    public async Task RepositoryUpgraded_HandlerThatThrows_WhenARunOpensTheRepository_IsListedInThatRunsResult()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDeleteMarker(out _);

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var thrown = new InvalidOperationException("The handler failed.");

        repo.RepositoryUpgraded += (_, _) => throw thrown;

        var result = await repo.RunHousekeepingAsync(TestContext.CancellationToken);

        (result.Outcome, result.Failure).ShouldBe((FileRepoRunOutcome.Completed, null));
        result.EventHandlerExceptions.ShouldBe([thrown]);
    }

    // The dry run

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task Open_WhileAnInstanceOfTheEarlierFormatHoldsTheLock_UpgradesNothing_UntilItHasTheLock(RepoFormatVersion formatVersion)
    {
        // The upgrade is made under the repository's lock, so the format does not change underneath an instance of the earlier format.
        var h = new RepoUpgradeTestHarness(formatVersion);
        h.AddFiles(1);

        await using var repo = new FileRepo(h.BaseDirectory, RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit, o =>
        {
            o.Housekeeping = HousekeepingSchedule.Manual;
            o.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(1);
            o.MinimumFreeSpace = 0;
        });

        using (EarlierFormatLibrary.HoldLockFile(h.BaseDirectory))
        {
            string before = h.Snapshot();

            await Should.ThrowAsync<IOException>(() => repo.EnsureInitializedAsync(TestContext.CancellationToken));

            h.Snapshot().ShouldBe(before);
            h.ShouldOpenWithTheEarlierFormat();
        }

        // The short access wait is for the open that fails. This take succeeds, and can be slower than that on a loaded machine.
        await repo.Owner.TakeOnceAsync(cancellationToken: TestContext.CancellationToken).WaitAsync(RepoOwnerTestHarness.Timeout);
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);
        h.ReadInfo().Versions.Format.ShouldBe(3);
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task DryRunUpgrade_WhileAnInstanceOfTheEarlierFormatUsesTheRepository_ChangesNothing_AndSaysWhatTheUpgradeThenDoes(
        RepoFormatVersion formatVersion)
    {
        var h = new RepoUpgradeTestHarness(formatVersion);
        WriteEntries(h);

        RepoUpgradeResult dryRun;

        // An instance of the earlier format holds the lock file while it has the repository open.
        using (EarlierFormatLibrary.HoldLockFile(h.BaseDirectory))
        {
            string before = h.Snapshot();

            dryRun = FileRepo.DryRunUpgrade(h.BaseDirectory);

            h.Snapshot().ShouldBe(before);
        }

        (dryRun.IsDryRun, dryRun.IsNeeded, dryRun.FromFormatVersion, dryRun.IsCarriedOn, dryRun.IsComplete)
            .ShouldBe((true, true, formatVersion, false, true));

        h.ShouldOpenWithTheEarlierFormat();

        var upgrade = await UpgradeThroughTheOpenAsync(h);

        ShouldAgree(dryRun, upgrade);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task DryRunUpgrade_EntryThatATransactionOfFormatVersion2HoldsOpen_IsCountedAsWhatItIs()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
        h.WriteDeleteMarker(out _);

        using (EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
        {
            var dryRun = FileRepo.DryRunUpgrade(h.BaseDirectory);

            (dryRun.IsComplete, dryRun.Left.Count).ShouldBe((true, 0));
            (dryRun.GetCount(RepoUpgradeEntryKind.IndeterminateMarker), dryRun.LostLines, dryRun.WaitingLines).ShouldBe((1, 1, 1));

            // An upgrade made while the transaction holds it leaves it.
            var upgrade = await UpgradeThroughTheOpenAsync(h);

            (upgrade.IsComplete, upgrade.GetCount(RepoUpgradeEntryKind.IndeterminateMarker)).ShouldBe((false, 0));
            upgrade.Left.ShouldHaveSingleItem().Name.ShouldBe(held);
        }
    }

    [TestMethod]
    public async Task DryRunUpgrade_UpgradeThatIsNotComplete_IsReportedAsTheNextOpenCarriesItOn_AndChangesNothing()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
        h.WriteDeleteMarker(out _);
        h.WriteUnrecognized("Thumbs.db");

        using (EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
            (await UpgradeThroughTheOpenAsync(h)).IsComplete.ShouldBeFalse();

        string before = h.Snapshot();
        var dryRun = FileRepo.DryRunUpgrade(h.BaseDirectory);
        h.Snapshot().ShouldBe(before);

        (dryRun.IsDryRun, dryRun.IsNeeded, dryRun.FromFormatVersion, dryRun.IsCarriedOn, dryRun.IsComplete)
            .ShouldBe((true, true, RepoFormatVersion.Version3, true, true));

        (dryRun.GetCount(RepoUpgradeEntryKind.IndeterminateMarker), dryRun.LostLines, dryRun.WaitingLines).ShouldBe((1, 1, 0));
        dryRun.SetAside.ShouldBeEmpty();

        var carriedOn = await UpgradeThroughTheOpenAsync(h);

        ShouldAgree(dryRun, carriedOn);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DryRunUpgrade_RepositoryOfFormatVersion3_NeedsNoUpgrade_AndChangesNothing(bool wasUpgraded)
    {
        IAbsoluteDirectoryPath baseDirectory;

        if (wasUpgraded)
        {
            var h = new RepoUpgradeTestHarness();
            h.WriteDeleteMarker(out _);
            await UpgradeThroughTheOpenAsync(h);

            baseDirectory = h.BaseDirectory;
        }
        else
        {
            var owners = new RepoOwnerTestHarness();
            await (await FileRepoTestHarness.CreateAsync(owners)).DisposeAsync();

            baseDirectory = owners.BaseDirectory;
        }

        string before = Snapshot(baseDirectory);
        var dryRun = FileRepo.DryRunUpgrade(baseDirectory);
        Snapshot(baseDirectory).ShouldBe(before);

        (dryRun.IsDryRun, dryRun.IsNeeded, dryRun.FromFormatVersion, dryRun.IsCarriedOn, dryRun.IsComplete)
            .ShouldBe((true, false, RepoFormatVersion.Version3, false, true));

        (dryRun.LostLines, dryRun.LostFiles, dryRun.WaitingLines, dryRun.WaitingFiles).ShouldBe((0, 0, 0, 0));
        Enum.GetValues<RepoUpgradeEntryKind>().ShouldAllBe(kind => dryRun.GetCount(kind) == 0);
        (dryRun.Left.Count, dryRun.ConvertedNotRemoved.Count, dryRun.SetAside.Count, dryRun.Unrecognized.Count).ShouldBe((0, 0, 0, 0));
    }

    [TestMethod]
    public void DryRunUpgrade_DirectoryThatHoldsNoRepository_ThrowsDirectoryNotFoundException_AndChangesNothing()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);

        Should.Throw<DirectoryNotFoundException>(() => FileRepo.DryRunUpgrade(owners.BaseDirectory));
        owners.BaseDirectory.Exists.ShouldBeFalse();

        owners.BaseDirectory.Create();
        Should.Throw<DirectoryNotFoundException>(() => FileRepo.DryRunUpgrade(owners.BaseDirectory));

        File.WriteAllText(owners.BaseDirectory.CombineFile("notes.txt", PathOptions.None).PathExport, "Not a repository.");
        Should.Throw<DirectoryNotFoundException>(() => FileRepo.DryRunUpgrade(owners.BaseDirectory));

        owners.BaseDirectory.GetChildEntries().Select(e => e.Name).ShouldBe(["notes.txt"]);

        Should.Throw<ArgumentNullException>(() => FileRepo.DryRunUpgrade(null!)).ParamName.ShouldBe("baseDirectory");
    }

    [TestMethod]
    public void GetCount_KindThatIsNotDefined_Throws()
    {
        var h = new RepoUpgradeTestHarness();
        var dryRun = FileRepo.DryRunUpgrade(h.BaseDirectory);

        Should.Throw<ArgumentOutOfRangeException>(() => dryRun.GetCount((RepoUpgradeEntryKind)(-1))).ParamName.ShouldBe("kind");
        Should.Throw<ArgumentOutOfRangeException>(() => dryRun.GetCount((RepoUpgradeEntryKind)100)).ParamName.ShouldBe("kind");
    }

    // The groups

    // The upgrade leaves the groups as they are: format version 2 wrote only the names of generation 0, which format version 3 reads as they stand
    // (the plan's 8.3). A variant that version 2 retired is added again at the generation after its delete marker, and the tidy of that add removes
    // what the retirement left.
    [TestMethod]
    public async Task Upgrade_LeavesAGroupOfFormatVersion2ReadingAsItDid_AndAVariantThatItRetiredIsAddedAgainAtTheNextGeneration()
    {
        var h = new RepoUpgradeTestHarness(RepoFormatVersion.Version2);
        var fileId = h.AddFiles(1)[0];
        var group = h.Writer.GetGroupDirectory(fileId);
        byte[] main = await File.ReadAllBytesAsync(group.CombineFile("$main.jpg", PathOptions.None).PathExport, TestContext.CancellationToken);

        h.Writer.WriteVariant(fileId, "thumb", ".bin", "thumb"u8);
        h.Writer.WriteAlias(fileId, "same", sourceVariantId: null, ".jpg");
        h.Writer.WriteAlias(fileId, "small", "thumb", ".bin");
        h.Writer.WriteVariant(fileId, "old", ".bin", "old"u8);
        h.Writer.WriteRetiredVariantMarker(fileId, "old");

        List<string> Names() => [.. group.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];
        var before = Names();

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        h.ReadInfo().Versions.ShouldBe(new InfoFileVersions(3, 3, 3));
        Names().ShouldBe(before);

        (await repo.GetGroupAsync(fileId, TestContext.CancellationToken)).VariantFiles.Select(v => v.VariantId)
            .ShouldBe(["same", "small", "thumb"], ignoreOrder: true);
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("thumb");
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "small", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("thumb");
        (await ReadAllAsync(await repo.GetVariantAsync(fileId, "same", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe(main);
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetVariantAsync(fileId, "old", TestContext.CancellationToken));

        await repo.AddVariantAsync(fileId, "old", VariantPipelines.RealData("again"u8.ToArray()), TestContext.CancellationToken);

        Names().ShouldBe(["$main.jpg", "old@1.jpg", "same.$main.jpg.alias", "small.thumb.bin.alias", "thumb.bin"]);
        (await ReadTextAsync(await repo.GetVariantAsync(fileId, "old", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("again");

        // A variant that is new to the group starts at generation 0.
        await repo.AddVariantAsync(fileId, "new", VariantPipelines.RealData("new"u8.ToArray()), TestContext.CancellationToken);
        Names().ShouldBe(["$main.jpg", "new.jpg", "old@1.jpg", "same.$main.jpg.alias", "small.thumb.bin.alias", "thumb.bin"]);
    }

    // What says what to do

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public void Options_ThatWouldNotUpgrade_AreRefused_WithAMessageThatSaysHowToAllowTheUpgrade_AndNamesTheDryRun(RepoFormatVersion formatVersion)
    {
        var baseDirectory = new RepoOwnerTestHarness(createDirectory: false).BaseDirectory;

        var ex = Should.Throw<ArgumentOutOfRangeException>(() => new FileRepoOptions(baseDirectory, formatVersion, DeletedFileRemoval.Manual));

        ex.Message.ShouldContain("Set it to Version3 or Latest to allow that upgrade");
        ex.Message.ShouldContain("FileRepo.DryRunUpgrade reports what the upgrade would do without changing anything.");

        // And options that do not say.
        var unset = Activator.CreateInstance<FileRepoOptions>();

        unset.GetProblems().ShouldContain(
            "FileRepoOptions.MinimumFormatVersion must be set to Version3 or Latest. Either one upgrades a repository of format version 1 or 2 in place " +
            "when it is opened, after which FulcrumFS 2.x cannot open it; FileRepo.DryRunUpgrade reports what the upgrade would do without changing " +
            "anything.");
    }

    // Upgrades the repository in a new instance, which gives it up again, and returns what the event of that instance said.
    private async Task<RepoUpgradeResult> UpgradeThroughTheOpenAsync(RepoUpgradeTestHarness h)
    {
        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        var raised = new List<RepoUpgradeResult>();

        repo.RepositoryUpgraded += (_, upgrade) => raised.Add(upgrade);
        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        return raised.ShouldHaveSingleItem();
    }

    // Opens the repository by the operation named: one of those that open it up front, or a housekeeping run, which opens it itself as every operation
    // does.
    private async Task OpenByAsync(FileRepo repo, string operation)
    {
        var cancellationToken = TestContext.CancellationToken;

        switch (operation)
        {
            case nameof(FileRepo.EnsureInitializedAsync):
                await repo.EnsureInitializedAsync(cancellationToken);
                break;

            case nameof(FileRepo.EnsureCreatedAsync):
                await repo.EnsureCreatedAsync(cancellationToken);
                break;

            case nameof(FileRepo.RunHousekeepingAsync):
                (await repo.RunHousekeepingAsync(cancellationToken)).EventHandlerExceptions.ShouldBeEmpty();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    // Entries as an instance of the format version leaves them: files deleted in a committed transaction, a deletion left pending, the lock file of a
    // cleaner left by a crash, and a file that the format does not know of. Format version 2 has journals as well, one of them damaged, and the hints of
    // retired variants.
    private static void WriteEntries(RepoUpgradeTestHarness h)
    {
        var files = h.AddFiles(3);
        h.DeleteFiles(files[0], files[1]);
        h.WriteIndeterminateMarker(out _);
        h.WriteCleanupLock();
        h.WriteUnrecognized("Thumbs.db", "Written by Windows Explorer.");

        if (h.FormatVersion is RepoFormatVersion.Version2)
        {
            h.WriteStagedJournal(files: 1500);
            h.WriteTornStagedJournal();
            h.WriteDamagedJournal(files: 2);
            h.WriteVariantHint("thumb");
        }
    }

    // What a dry run said, and what the upgrade made then did, agree.
    private static void ShouldAgree(RepoUpgradeResult dryRun, RepoUpgradeResult upgrade)
    {
        (dryRun.IsDryRun, upgrade.IsDryRun).ShouldBe((true, false));

        (dryRun.IsNeeded, dryRun.FromFormatVersion, dryRun.IsCarriedOn, dryRun.IsComplete)
            .ShouldBe((upgrade.IsNeeded, upgrade.FromFormatVersion, upgrade.IsCarriedOn, upgrade.IsComplete));

        foreach (var kind in Enum.GetValues<RepoUpgradeEntryKind>())
            dryRun.GetCount(kind).ShouldBe(upgrade.GetCount(kind), kind.ToString());

        (dryRun.LostLines, dryRun.LostFiles, dryRun.WaitingLines, dryRun.WaitingFiles)
            .ShouldBe((upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles));

        dryRun.Unrecognized.ShouldBe(upgrade.Unrecognized, ignoreOrder: true);
        dryRun.DamagedJournals.ShouldBe(upgrade.DamagedJournals, ignoreOrder: true);
        dryRun.SetAside.ShouldBe(upgrade.SetAside, ignoreOrder: true);
        dryRun.LeftoversDirectory.ShouldBe(upgrade.LeftoversDirectory);
        dryRun.Left.Select(e => (e.Name, e.Kind)).ShouldBe(upgrade.Left.Select(e => (e.Name, e.Kind)), ignoreOrder: true);
        dryRun.ConvertedNotRemoved.Select(e => (e.Name, e.Kind)).ShouldBe(upgrade.ConvertedNotRemoved.Select(e => (e.Name, e.Kind)), ignoreOrder: true);
    }

    // Every entry under the base directory by its path, with the content of each file, but for the lock file, which an instance creates when it first
    // takes the lock.
    private static string Snapshot(IAbsoluteDirectoryPath baseDirectory)
    {
        var lines = Directory.EnumerateFileSystemEntries(baseDirectory.PathExport, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != FileRepoPaths.RepoLockFileName)
            .Select(p => Path.GetRelativePath(baseDirectory.PathExport, p) + (File.Exists(p) ? ":" + Convert.ToHexString(File.ReadAllBytes(p)) : "/"))
            .Order(StringComparer.Ordinal);

        return string.Join("\n", lines);
    }
}
