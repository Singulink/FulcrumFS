using System.Globalization;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The upgrade of a repository of format version 1 or 2 to format version 3, in place, by the owner's open (the plan's section 12): each row of the
// table alone and together, what an upgrade leaves and reports, the dry run, and what refuses or holds an upgrade up. Every repository is made with the
// FileRepo of the earlier format; the entries of its cleanup directory that no call of that library leaves behind, such as the record of a transaction
// that a crash cut off, are written as the earlier format writes them.
//
// The upgrade stopped at every point, and carried on, is in RepoUpgradeInterruptionTests.
[PrefixTestClass]
public sealed class RepoUpgradeTests
{
    // Each row of the table alone

    [TestMethod]
    public async Task Upgrade_IndeterminateMarker_BecomesALineOfALostFile()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.IndeterminateMarker).ShouldBe(1);
        (upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingFiles, upgrade.TouchesCreated).ShouldBe((1, 1, 0, 0));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_ValidStagedJournal_BecomesLinesOfALostFile()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteStagedJournal(files: 3);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.StagedJournal).ShouldBe(1);
        (upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingFiles).ShouldBe((3, 1, 0));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_TornStagedJournal_BecomesNothing()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteTornStagedJournal();

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.TornStagedJournal).ShouldBe(1);
        (upgrade.LostFiles, upgrade.WaitingFiles, upgrade.DamagedJournals.Count).ShouldBe((0, 0, 0));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_DeleteMarker_BecomesALineOfAWaitingFile()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDeleteMarker(out _);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker).ShouldBe(1);
        (upgrade.WaitingLines, upgrade.WaitingFiles, upgrade.LostFiles).ShouldBe((1, 1, 0));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_CommittedJournalOfADeletion_BecomesLinesOfAWaitingFile_FiledOnTheDayOfTheUpgrade()
    {
        var h = new RepoUpgradeTestHarness();
        var files = await h.AddFilesAsync(3);
        await h.DeleteFilesAsync(files[0], files[1]);

        h.CleanupEntries().ShouldHaveSingleItem().ShouldEndWith(FileRepoPaths.CommittedJournalExtension);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.CommittedJournal).ShouldBe(1);
        (upgrade.WaitingLines, upgrade.WaitingFiles, upgrade.LostFiles).ShouldBe((2, 1, 0));
        h.ShouldBeUpgraded();

        // Named for a transaction of its own, at the time of the upgrade, which the removal rule counts from.
        var waiting = h.WaitingFiles().ShouldHaveSingleItem();
        JournalWaitingFileName.TryParse(waiting.Name, out var name).ShouldBeTrue();
        name.Time.ShouldBe(RepoOwnerTestHarness.StartTime.UtcDateTime);
        name.Transaction.IsDefault.ShouldBeFalse();
        waiting.ParentDirectory.Name.ShouldBe(RepoOwnerTestHarness.StartTime.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task Upgrade_CommittedJournalThatFailsValidation_IsReportedAsDamaged_AndItsLinesBecomeALostFile()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal(files: 2);

        var (owner, start, reports) = await h.OpenAsync();
        await owner.DisposeAsync();

        var upgrade = start.Upgrade.ShouldNotBeNull();
        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.DamagedJournal).ShouldBe(1);
        upgrade.DamagedJournals.ShouldBe([damaged]);
        (upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingFiles).ShouldBe((2, 1, 0));

        var report = reports.ShouldHaveSingleItem();
        (report.Kind, report.CleanupEntry).ShouldBe((RepoOwnerNoticeKind.DamagedCleanupJournal, damaged));

        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_VariantHint_BecomesTheTouchOfTheVariant()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteVariantHint("thumb");
        h.WriteVariantHint("large-2x");

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.VariantHint).ShouldBe(2);
        (upgrade.TouchesCreated, upgrade.LostFiles, upgrade.WaitingFiles).ShouldBe((2, 0, 0));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_LockFileOfACleanerLeftBehind_IsRemoved()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteCleanupLock();

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.CleanupLock).ShouldBe(1);
        h.ShouldBeUpgraded();
    }

    // Together, and the cleanup directory

    [TestMethod]
    public async Task Upgrade_EveryKindOfEntryTogether_ConvertsEachAsItIsConvertedAlone()
    {
        var h = new RepoUpgradeTestHarness();
        await WriteEveryKindAsync(h);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);

        foreach (var kind in Enum.GetValues<RepoUpgradeEntryKind>())
            upgrade.GetCount(kind).ShouldBe(kind is RepoUpgradeEntryKind.IndeterminateMarker or RepoUpgradeEntryKind.VariantHint ? 2 : 1, kind.ToString());

        // 2 markers, 3 of the staged journal and 2 of the damaged one; 1 marker and 2 of the committed journal.
        (upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles, upgrade.TouchesCreated).ShouldBe((7, 1, 3, 1, 2));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_EmptyCleanupDirectory_RemovesIt_AndCreatesTheDirectoriesOfFormatVersion3()
    {
        var h = new RepoUpgradeTestHarness();
        h.CleanupEntries().ShouldBeEmpty();

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        (upgrade.LostFiles, upgrade.WaitingFiles, upgrade.TouchesCreated).ShouldBe((0, 0, 0));
        h.ShouldBeUpgraded();

        h.Layout.Journal.LostDirectory.Exists.ShouldBeTrue();
        h.Layout.Journal.WaitingDirectory.Exists.ShouldBeTrue();
        h.Layout.Touched.Directory.Exists.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Upgrade_NoCleanupDirectory_Completes()
    {
        var h = new RepoUpgradeTestHarness();
        h.CleanupDirectory.Delete(recursive: false);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_KeepsTheCreationTimeAndGivesTheRepositoryAnId()
    {
        var h = new RepoUpgradeTestHarness();
        var created = InfoFile.Read(h.BaseDirectory).File.ShouldNotBeNull().Created;

        await h.UpgradeAsync();

        var info = h.ReadInfo();
        info.Created.ShouldBe(created);
        info.RepositoryId.ShouldNotBeNull().ShouldNotBe(Guid.Empty);
    }

    [TestMethod]
    public async Task Upgrade_MadeTwice_TheSecondOpenFindsNothingToDo()
    {
        var h = new RepoUpgradeTestHarness();
        await WriteEveryKindAsync(h);

        (await h.UpgradeAsync()).ShouldNotBeNull().IsComplete.ShouldBeTrue();
        var lost = h.LostFiles().Select(f => f.Name).ToList();
        var waiting = h.WaitingFiles().Select(f => f.Name).ToList();

        // Not allowed to upgrade: there is nothing of an earlier format left to refuse.
        (await h.UpgradeAsync(allowUpgrade: false)).ShouldBeNull();

        h.ShouldBeUpgraded();
        h.LostFiles().Select(f => f.Name).ShouldBe(lost);
        h.WaitingFiles().Select(f => f.Name).ShouldBe(waiting);
    }

    [TestMethod]
    public async Task Upgrade_EntryWrittenAfterTheFirstListing_IsConvertedByAListingAfterIt()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        await using var owner = h.NewOwner();
        int listings = 0;

        // An instance of format version 2 that has lost the lock and is still running writes a delete marker once the first listing is over.
        owner.UpgradeStepHook = (step, _) =>
        {
            if (step is RepoUpgradeStep.Listing && ++listings is 2)
                h.WriteDeleteMarker(out Guid _);
        };

        await owner.OpenAsync(create: false);

        var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();
        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker).ShouldBe(1);
        listings.ShouldBe(3);

        await owner.DisposeAsync();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_EntryWrittenAfterTheLastListing_KeepsTheFlag_AndTheNextOpenConvertsIt()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        await using (var owner = h.NewOwner())
        {
            owner.UpgradeStepHook = (step, _) =>
            {
                if (step is RepoUpgradeStep.CleanupLockRemoving)
                    h.WriteDeleteMarker(out Guid _);
            };

            await owner.OpenAsync(create: false);

            var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();
            (upgrade.IsComplete, upgrade.IsCleanupDirectoryRemoved, upgrade.Left.Count).ShouldBe((false, false, 0));
            h.ReadInfo().IsUpgrading.ShouldBeTrue();
        }

        // Carried on by an owner that is not allowed to upgrade: the repository is of format version 3 already.
        var carriedOn = (await h.UpgradeAsync(allowUpgrade: false)).ShouldNotBeNull();

        ShouldBeComplete(carriedOn, fromVersion: 3);
        carriedOn.IsCarriedOn.ShouldBeTrue();
        carriedOn.GetCount(RepoUpgradeEntryKind.DeleteMarker).ShouldBe(1);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_EntriesThatAreNotRecognized_AreLeftInTheCleanupDirectory_AndReported()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        // A name that a cleaner of format version 2 would not act on: another extension, a file ID in capitals, a journal ID that is not one, a
        // variant ID that is not normalized, no extension, and a directory.
        string[] unrecognized =
        [
            h.WriteUnrecognized("notes.txt"),
            h.WriteUnrecognized(FileId.CreateSequential().ToString().ToUpperInvariant() + FileRepoPaths.DeleteMarkerExtension),
            h.WriteUnrecognized("not-a-journal" + FileRepoPaths.CommittedJournalExtension),
            h.WriteUnrecognized(FileId.CreateSequential() + " Thumb" + FileRepoPaths.DeleteMarkerExtension),
            h.WriteUnrecognized("README"),
            h.CreateUnrecognizedDirectory("old"),
        ];

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        (upgrade.IsComplete, upgrade.IsCleanupDirectoryRemoved).ShouldBe((true, false));
        upgrade.Unrecognized.ShouldBe(unrecognized, ignoreOrder: true);
        upgrade.Left.ShouldBeEmpty();
        h.ShouldBeUpgraded();

        // Format version 3 does not look in the cleanup directory: the next open finds nothing to do.
        (await h.UpgradeAsync()).ShouldBeNull();
    }

    [TestMethod]
    public async Task Upgrade_MoreThanAThousandLines_AreSplitIntoFilesOfAThousandEach_EachOfItsOwnTransaction()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteStagedJournal(files: 2500);
        h.WriteCommittedJournal(files: 1001);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        (upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles).ShouldBe((2500, 3, 1001, 2));
        h.ShouldBeUpgraded();

        RepoUpgradeTestHarness.LineCounts(h.LostFiles()).ShouldBe([1000, 1000, 500], ignoreOrder: true);
        RepoUpgradeTestHarness.LineCounts(h.WaitingFiles()).ShouldBe([1000, 1], ignoreOrder: true);

        var transactions = h.LostFiles().Select(f => JournalLostFileName.TryParse(f.Name, out var name) ? name.Transaction : default).ToList();
        transactions.ShouldNotContain(default(JournalTransactionId));
        transactions.Distinct().Count().ShouldBe(3);
    }

    // What holds an upgrade up

    [TestMethod]
    public async Task Upgrade_EntryHeldOpen_IsLeft_AndTheSessionStartsAllTheSame_AndAnOpenNotAllowedToUpgradeFinishesItOnceItIsLetGo()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
        h.WriteDeleteMarker(out _);
        h.WriteStagedJournal();

        // As a transaction of format version 2 that is still running holds its records.
        using (var handle = h.GetEntry(held).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (owner, start, _) = await h.OpenAsync();

            await using (owner)
            {
                owner.IsLockHeld.ShouldBeTrue();

                var upgrade = start.Upgrade.ShouldNotBeNull();
                (upgrade.IsComplete, upgrade.IsCleanupDirectoryRemoved).ShouldBe((false, false));

                var left = upgrade.Left.ShouldHaveSingleItem();
                (left.Name, left.Kind).ShouldBe((held, RepoUpgradeEntryKind.IndeterminateMarker));
                left.Error.ShouldBeAssignableTo<IOException>();

                // Nothing was read from it; everything else was converted.
                upgrade.GetCount(RepoUpgradeEntryKind.IndeterminateMarker).ShouldBe(0);
                (upgrade.LostLines, upgrade.WaitingLines).ShouldBe((3, 1));
                h.CleanupEntries().ShouldBe([held]);
                h.ReadInfo().IsUpgrading.ShouldBeTrue();
            }
        }

        var carriedOn = (await h.UpgradeAsync(allowUpgrade: false)).ShouldNotBeNull();

        ShouldBeComplete(carriedOn, fromVersion: 3);
        carriedOn.GetCount(RepoUpgradeEntryKind.IndeterminateMarker).ShouldBe(1);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_EntryThatCannotBeRemoved_IsReportedAsConvertedAndNotRemoved_AndDoesNotKeepTheFlag()
    {
        RepoOwnerTestHarness.RequireWindows("A file held open without sharing its deletion cannot be removed");

        var h = new RepoUpgradeTestHarness();
        string blocked = h.WriteDeleteMarker(out _);
        h.WriteIndeterminateMarker(out _);

        FileStream? handle = null;

        await using (var owner = h.NewOwner())
        {
            // Read and converted, and then held without sharing its deletion before it is removed.
            owner.UpgradeStepHook = (step, name) =>
            {
                if (step is RepoUpgradeStep.EntryRemoving && name == blocked)
                    handle ??= h.GetEntry(blocked).OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            };

            await owner.OpenAsync(create: false);

            // What it recorded is in place, so the upgrade is complete: the entry keeps the cleanup directory, as one that is not recognized does.
            var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();
            (upgrade.IsComplete, upgrade.IsCleanupDirectoryRemoved, upgrade.Left.Count).ShouldBe((true, false, 0));
            upgrade.ConvertedNotRemoved.ShouldHaveSingleItem().Name.ShouldBe(blocked);

            // Converted once: the listing after the first only tries to remove it again.
            upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker).ShouldBe(1);
            upgrade.WaitingLines.ShouldBe(1);
        }

        handle.ShouldNotBeNull().Dispose();

        // No later take converts it again: the flag is cleared, and the entry stays where it is.
        h.ReadInfo().IsUpgrading.ShouldBeFalse();
        (await h.UpgradeAsync(allowUpgrade: false)).ShouldBeNull();

        h.CleanupEntries().ShouldBe([blocked]);
        h.WaitingLines().Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task Upgrade_EntryThatComesAfterTheLastListing_WhileAnEntryThatIsNotRecognizedKeepsTheCleanupDirectory_KeepsTheFlag()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteUnrecognized("desktop.ini");
        h.WriteDeleteMarker(out _);

        string? late = null;

        await using (var owner = h.NewOwner())
        {
            // What an instance of format version 2 that has lost its lock still writes: an entry after the upgrade's last listing.
            owner.UpgradeStepHook = (step, _) =>
            {
                if (step is RepoUpgradeStep.CleanupLockRemoving)
                    late ??= h.WriteIndeterminateMarker(out var lateFile);
            };

            await owner.OpenAsync(create: false);

            var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();

            (upgrade.IsComplete, upgrade.Left.Count).ShouldBe((false, 0));
            h.ReadInfo().IsUpgrading.ShouldBeTrue();
            h.CleanupEntries().ShouldNotBeNull().ShouldContain(late.ShouldNotBeNull());
        }

        // The next take converts it.
        (await h.UpgradeAsync()).ShouldNotBeNull().IsComplete.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_EntryHeldOpenInOneListing_AndGoneByTheNext_IsNotLeft()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteEntry(Guid.NewGuid().ToString("D") + FileRepoPaths.IndeterminateMarkerExtension);
        h.WriteDeleteMarker(out _);

        var handle = h.GetEntry(held).OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read);

        try
        {
            await using var owner = h.NewOwner();
            int listings = 0;

            // The transaction of format version 2 that holds the entry finishes it between two listings.
            owner.UpgradeStepHook = (step, _) =>
            {
                if (step is RepoUpgradeStep.Listing && ++listings is 2)
                {
                    handle.Dispose();
                    h.GetEntry(held).Delete();
                }
            };

            await owner.OpenAsync(create: false);

            var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();

            listings.ShouldBe(2);
            (upgrade.IsComplete, upgrade.Left.Count).ShouldBe((true, 0));
        }
        finally
        {
            handle.Dispose();
        }

        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Open_WhoseTakeFailsAfterTheUpgrade_HandsTheUpgradeOnWithTheSessionStartOfTheNextTake()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDeleteMarker(out _);
        h.WriteUnrecognized("desktop.ini");

        await using var owner = h.NewOwner();
        bool hasFailed = false;

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.SessionIdWriting && !hasFailed)
            {
                hasFailed = true;
                throw new IOException("The session file could not be written.");
            }
        };

        await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());
        h.ReadInfo().IsUpgrading.ShouldBeFalse();

        // The next take finds a repository that needs no upgrade, and still says what the upgrade did.
        await owner.OpenAsync(create: false);

        var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();

        (upgrade.IsComplete, upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker)).ShouldBe((true, 1));
        upgrade.Unrecognized.ShouldBe(["desktop.ini"]);
    }

    [TestMethod]
    public async Task Open_UpgradeThatTakesLongerThanTheAccessWait_IsWaitedFor()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        // The take is upgrading long before the wait runs out, and goes on for longer than the wait.
        await using var owner = h.NewOwner(accessWait: TimeSpan.FromSeconds(2));

        owner.UpgradeStepHook = (step, _) =>
        {
            if (step is RepoUpgradeStep.EntryRead)
                Thread.Sleep(3000);
        };

        await owner.OpenAsync(create: false);

        owner.IsLockHeld.ShouldBeTrue();
        RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull().IsComplete.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Dispose_DuringAnUpgrade_StopsItAtTheNextEntry_AndTheNextOpenCarriesItOn()
    {
        var h = new RepoUpgradeTestHarness();
        await WriteEveryKindAsync(h);

        var owner = h.NewOwner();
        var gate = new RepoOwnerTestHarness.Gate();
        bool held = false;

        owner.UpgradeStepHook = (step, _) =>
        {
            if (step is RepoUpgradeStep.EntryRead && !held)
            {
                held = true;
                gate.Enter();
            }
        };

        var open = owner.OpenAsync(create: false);
        gate.WaitUntilReached();

        var dispose = owner.DisposeAsync().AsTask();
        gate.Open();

        await dispose;
        await Should.ThrowAsync<ObjectDisposedException>(open);

        h.ReadInfo().IsUpgrading.ShouldBeTrue();
        h.CleanupEntries().ShouldNotBeNull().ShouldNotBeEmpty();

        (await h.UpgradeAsync(allowUpgrade: false)).ShouldNotBeNull().IsComplete.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    // What refuses an upgrade

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task Open_NotAllowedToUpgrade_RefusesTheRepository_AndChangesNothingInIt(RepoFormatVersion formatVersion)
    {
        var h = new RepoUpgradeTestHarness(formatVersion);
        h.WriteIndeterminateMarker(out _);
        h.WriteDeleteMarker(out _);

        string before = h.Snapshot();

        foreach (bool create in new[] { false, true })
        {
            await using var owner = h.NewOwner(allowUpgrade: false);

            var ex = await Should.ThrowAsync<NotSupportedException>(() => owner.OpenAsync(create));
            ex.Message.ShouldContain($"format version {(int)formatVersion}");
            ex.Message.ShouldContain(nameof(FileRepoOptions.MinimumFormatVersion));
        }

        h.Snapshot().ShouldBe(before);

        // Not even a lock file, which the snapshot leaves out: the refusal comes before the lock file is opened, which would create it.
        h.Layout.LockFilePath.Exists.ShouldBeFalse();

        // And an instance of the earlier format still opens it.
        using var repo = h.NewFileRepo();
        repo.EnsureCreated();
    }

    [TestMethod]
    public async Task Open_LibraryOfFormatVersion2_IsRefusedFromTheMomentTheInfoFileIsWritten()
    {
        var h = new RepoUpgradeTestHarness();
        await WriteEveryKindAsync(h);

        await using var owner = h.NewOwner();
        var reached = new List<RepoUpgradeStep>();
        bool isWritten = false;

        owner.UpgradeStepHook = (step, _) =>
        {
            reached.Add(step);
            isWritten |= step is RepoUpgradeStep.InfoFileWritten;

            if (isWritten)
            {
                h.ShouldRefuseVersion2();
            }
            else
            {
                // Before then nothing has changed, and a reader of format version 2 opens the repository.
                using var reader = h.NewFileRepo(readOnly: true);
                reader.EnsureInitialized();
            }
        };

        await owner.OpenAsync(create: false);

        reached.ShouldContain(RepoUpgradeStep.CleanupLockTaken);
        reached.ShouldContain(RepoUpgradeStep.InfoFileCleared);
        h.ShouldRefuseVersion2();
    }

    // The dry run

    [TestMethod]
    public async Task DryRun_WhileAnInstanceOfFormatVersion2UsesTheRepository_ReportsWhatTheUpgradeThenDoes_AndChangesNothing()
    {
        var h = new RepoUpgradeTestHarness();
        await WriteEveryKindAsync(h);
        h.WriteUnrecognized("notes.txt");
        h.WriteStagedJournal(files: 1500);

        RepoUpgradeResult dryRun;

        using (var repo = h.NewFileRepo())
        {
            repo.EnsureCreated();
            string before = h.Snapshot();

            dryRun = RepoUpgrade.DryRun(h.BaseDirectory);

            h.Snapshot().ShouldBe(before);
        }

        (dryRun.IsDryRun, dryRun.IsNeeded, dryRun.FromFormatVersion, dryRun.IsComplete, dryRun.Left.Count).ShouldBe((true, true, 2, true, 0));

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        upgrade.IsDryRun.ShouldBeFalse();

        foreach (var kind in Enum.GetValues<RepoUpgradeEntryKind>())
            dryRun.GetCount(kind).ShouldBe(upgrade.GetCount(kind), kind.ToString());

        (dryRun.LostLines, dryRun.LostFiles, dryRun.WaitingLines, dryRun.WaitingFiles, dryRun.TouchesCreated)
            .ShouldBe((upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles, upgrade.TouchesCreated));

        (dryRun.LostLines, dryRun.LostFiles).ShouldBe((1507, 2));
        dryRun.Unrecognized.ShouldBe(upgrade.Unrecognized, ignoreOrder: true);
        dryRun.DamagedJournals.ShouldBe(upgrade.DamagedJournals, ignoreOrder: true);
        (dryRun.IsCleanupDirectoryRemoved, upgrade.IsCleanupDirectoryRemoved).ShouldBe((false, false));
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task DryRun_RepositoryOfFormatVersion3_NeedsNoUpgrade()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        var dryRun = RepoUpgrade.DryRun(h.BaseDirectory);

        (dryRun.IsNeeded, dryRun.IsComplete, dryRun.FromFormatVersion, dryRun.LostFiles, dryRun.WaitingFiles).ShouldBe((false, true, 3, 0, 0));
    }

    [TestMethod]
    public void DryRun_DirectoryThatIsNotARepository_Throws()
    {
        var h = new RepoOwnerTestHarness();
        Should.Throw<DirectoryNotFoundException>(() => RepoUpgrade.DryRun(h.BaseDirectory));
    }

    // Format version 1

    [TestMethod]
    public async Task Upgrade_RepositoryOfFormatVersion1_IsConvertedAsOneOfFormatVersion2Is()
    {
        var h = new RepoUpgradeTestHarness(RepoFormatVersion.Version1);
        var files = await h.AddFilesAsync(3);

        // Format version 1 has no journals: a deferred deletion leaves a delete marker for each file.
        await h.DeleteFilesAsync(files[0], files[1]);
        h.CleanupEntries().ShouldNotBeNull().ShouldAllBe(e => e.EndsWith(FileRepoPaths.DeleteMarkerExtension, StringComparison.Ordinal));
        h.WriteIndeterminateMarker(out _);
        h.WriteCleanupLock();

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 1);
        upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker).ShouldBe(2);
        upgrade.GetCount(RepoUpgradeEntryKind.IndeterminateMarker).ShouldBe(1);
        upgrade.GetCount(RepoUpgradeEntryKind.CleanupLock).ShouldBe(1);
        h.ShouldBeUpgraded();
        h.ShouldRefuseVersion2();
    }

    // After the upgrade

    [TestMethod]
    public async Task HousekeepingRun_AfterAnUpgrade_FindsWhatWasConverted_AndCarriesOutTheDeletionsOnceTheyAreDue()
    {
        var h = new RepoUpgradeTestHarness();
        var files = await h.AddFilesAsync(4);
        await h.DeleteFilesAsync(files[0], files[1]);

        // The marker of a file that is in the repository: a lost file whose files have all gone is deleted by a run.
        var indeterminate = files[3].Guid;
        h.WriteEntry(indeterminate.ToString("D") + FileRepoPaths.IndeterminateMarkerExtension);

        string touch = TouchMarker.ForVariant(files[2].Guid, "thumb").ToString();
        h.WriteEntry(RepoFileSystem.GetFileIdAndVariantString(files[2], "thumb") + FileRepoPaths.DeleteMarkerExtension);

        var (owner, start, _) = await h.OpenAsync();
        await using var run = RepoHousekeepingTestHarness.Over(h.Owners, owner);

        // The session start counts the lost file and the day folder of the waiting file.
        start.Journal.LostFiles.ShouldBe(1);
        start.OldestDayFolder.ShouldBe(RepoOwnerTestHarness.StartTime.UtcDateTime.Date);
        h.Touches().ShouldBe([touch]);

        // Not yet due: the removal rule counts from the upgrade.
        await run.RunToCompletionAsync(RepoRunCutOff.At(RepoOwnerTestHarness.StartTime.UtcDateTime - RepoHousekeepingTestHarness.Second));
        run.IsInFiles(files[0].Guid).ShouldBeTrue();

        run.Time.Advance(TimeSpan.FromSeconds(2));
        await run.RunToCompletionAsync(run.Due);

        (run.IsInFiles(files[0].Guid), run.IsInFiles(files[1].Guid), run.IsInFiles(files[2].Guid)).ShouldBe((false, false, true));
        run.WaitingFiles().ShouldBeEmpty();

        // The lost file waits for a resolver, which this instance has none of. It is a lost file like any other.
        run.LostFiles().ShouldHaveSingleItem();
        run.ReadLost(run.LostFiles()[0]).ShouldHaveSingleItem().ShouldBe(JournalLine.Delete(indeterminate));
        run.IsInFiles(indeterminate).ShouldBeTrue();

        // The touch is a touch like any other: the runs tidied its group, which holds nothing of the variant, and removed it.
        h.Touches().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task Events_OfAnUpgrade_AreRaisedByTheNextOperation_TheDamagedJournalBeforeTheUpgrade()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal();
        h.WriteDeleteMarker(out _);

        await using var owner = h.NewOwner();
        var raised = new List<string>();

        owner.Events.CorruptionDetected = notice => raised.Add($"{notice.Kind} {notice.CleanupEntry}");
        owner.Events.RepositoryUpgraded = upgrade => raised.Add($"upgraded, complete {upgrade.IsComplete}");

        await owner.OpenAsync(create: false);
        raised.ShouldBeEmpty();

        owner.Events.RaiseQueued();

        raised.ShouldBe([$"{RepoOwnerNoticeKind.DamagedCleanupJournal} {damaged}", "upgraded, complete True"]);
    }

    // One entry of each kind of the table, and a file deleted by an instance of format version 2 among them.
    internal static async Task WriteEveryKindAsync(RepoUpgradeTestHarness h)
    {
        var files = await h.AddFilesAsync(2);
        await h.DeleteFilesAsync(files[0], files[1]);

        h.WriteIndeterminateMarker(out _);
        h.WriteIndeterminateMarker(out _);
        h.WriteStagedJournal(files: 3);
        h.WriteTornStagedJournal();
        h.WriteDeleteMarker(out _);
        h.WriteDamagedJournal(files: 2);
        h.WriteVariantHint("thumb");
        h.WriteVariantHint("large");
        h.WriteCleanupLock();
    }

    private static void ShouldBeComplete(RepoUpgradeResult upgrade, int fromVersion)
    {
        (upgrade.IsDryRun, upgrade.IsNeeded, upgrade.FromFormatVersion, upgrade.IsComplete).ShouldBe((false, true, fromVersion, true));
        upgrade.Left.ShouldBeEmpty();
    }
}
