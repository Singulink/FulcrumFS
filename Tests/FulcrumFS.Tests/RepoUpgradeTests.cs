using System.Globalization;
using FulcrumFS.Journal;

namespace FulcrumFS;

// The upgrade of a repository of format version 1 or 2 to format version 3, in place, by the owner's open (the plan's section 12): each row of the
// table alone and together, what an upgrade leaves and reports, the dry run, and what refuses or holds an upgrade up. Every repository is written as
// the library of the earlier format leaves it, entries of its cleanup directory that only a crash leaves behind among them (EarlierFormatRepoWriter); no
// code of that library runs.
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
        var files = h.AddFiles(3);
        h.DeleteFiles(files[0], files[1]);

        h.CleanupEntries().ShouldHaveSingleItem().ShouldEndWith(CleanupDirectoryFormat.CommittedJournalExtension);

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
    public async Task Upgrade_CommittedJournalThatFailsValidation_IsReportedAsDamaged_ItsLinesBecomeALostFile_AndItIsSetAsideUnchanged()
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

        // Where a person can look at it, with the content it had.
        upgrade.SetAside.ShouldBe([damaged]);
        upgrade.LeftoversDirectory.ShouldBe(h.LeftoversDirectory);

        var report = reports.ShouldHaveSingleItem();
        (report.Kind, report.CleanupEntry).ShouldBe((RepoOwnerNoticeKind.DamagedCleanupJournal, damaged));

        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_DamagedJournal_IsConvertedOnce_ThoughTheUpgradeTakesSeveralOpensToComplete()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDamagedJournal(files: 2);
        string held = h.WriteIndeterminateMarker(out _);

        // An entry held open keeps the upgrade under way for two opens. The damaged journal is set aside by the first, and nothing reads it again.
        using (var handle = EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
        {
            var first = (await h.UpgradeAsync()).ShouldNotBeNull();
            (first.IsComplete, first.LostLines, first.DamagedJournals.Count, first.SetAside.Count).ShouldBe((false, 2, 1, 1));

            var second = (await h.UpgradeAsync()).ShouldNotBeNull();
            (second.IsComplete, second.LostLines, second.DamagedJournals.Count, second.SetAside.Count).ShouldBe((false, 0, 0, 0));
        }

        var last = (await h.UpgradeAsync()).ShouldNotBeNull();
        ShouldBeComplete(last, fromVersion: 3);
        (last.LostLines, last.DamagedJournals.Count).ShouldBe((1, 0));

        // Each line once: the two of the journal and the one of the marker.
        h.LostLineCount().ShouldBe(3);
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
    public async Task Upgrade_VariantHintWithAnIdLongerThanANewVariantCanHave_BecomesTheTouchOfTheVariant()
    {
        var h = new RepoUpgradeTestHarness();

        // The longest that a hint of format version 2 has room for: "{fileId} {variantId}.del" in a name of 255 characters.
        string longest = new('a', 255 - 36 - 1 - CleanupDirectoryFormat.DeleteMarkerExtension.Length);
        longest.Length.ShouldBeGreaterThan(RepoVariants.MaxVariantIdLength);

        h.WriteVariantHint(longest);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        (upgrade.GetCount(RepoUpgradeEntryKind.VariantHint), upgrade.TouchesCreated).ShouldBe((1, 1));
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
        WriteEveryKind(h);

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);

        foreach (var kind in Enum.GetValues<RepoUpgradeEntryKind>())
        {
            bool isTwice = kind is RepoUpgradeEntryKind.IndeterminateMarker or RepoUpgradeEntryKind.VariantHint or RepoUpgradeEntryKind.Unrecognized;
            upgrade.GetCount(kind).ShouldBe(isTwice ? 2 : 1, kind.ToString());
        }

        // 2 markers, 3 of the staged journal and 2 of the damaged one; 1 marker and 2 of the committed journal.
        (upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles, upgrade.TouchesCreated).ShouldBe((7, 1, 3, 1, 2));

        // The damaged journal, the file and the directory that are not recognized.
        upgrade.SetAside.Count.ShouldBe(3);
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
        WriteEveryKind(h);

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
            (upgrade.IsComplete, upgrade.Left.Count).ShouldBe((false, 0));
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
    public async Task Upgrade_EntriesThatAreNotRecognized_AreSetAsideUnchanged_AndReported()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        // A name that a cleaner of format version 2 would not act on: another extension, a file ID in capitals, a journal ID that is not one, a
        // variant ID that is not normalized, no extension, and directories, one with files in it.
        string[] unrecognized =
        [
            h.WriteUnrecognized("notes.txt", "Kept for a person to read."),
            h.WriteUnrecognized(FileId.CreateSequential().ToString().ToUpperInvariant() + CleanupDirectoryFormat.DeleteMarkerExtension),
            h.WriteUnrecognized("not-a-journal" + CleanupDirectoryFormat.CommittedJournalExtension),
            h.WriteUnrecognized(FileId.CreateSequential() + " Thumb" + CleanupDirectoryFormat.DeleteMarkerExtension),
            h.WriteUnrecognized("README"),
            h.CreateUnrecognizedDirectory("old"),
            h.CreateUnrecognizedDirectory("backup", "a.txt", "b.txt"),
        ];

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.Unrecognized.ShouldBe(unrecognized, ignoreOrder: true);
        upgrade.SetAside.ShouldBe(unrecognized, ignoreOrder: true);
        upgrade.GetCount(RepoUpgradeEntryKind.Unrecognized).ShouldBe(unrecognized.Length);
        h.ShouldBeUpgraded();

        // A directory is set aside whole.
        var directory = h.LeftoversDirectory.CombineDirectory("backup", PathOptions.None);
        directory.GetChildFiles().Select(f => f.Name).ShouldBe(["a.txt", "b.txt"], ignoreOrder: true);

        // Nothing of format version 3 looks in the leftovers directory: the next open finds nothing to do.
        (await h.UpgradeAsync()).ShouldBeNull();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_LeftoversDirectoryThatHoldsTheNameAlready_SetsTheEntryAsideUnderANumberedName_AndKeepsWhatWasThere()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal();
        h.WriteEntry("notes.txt", "From the cleanup directory."u8.ToArray());
        h.CleanupDirectory.CombineDirectory("old", PathOptions.None).Create();

        // Put there by a person, or by an earlier upgrade: a file of the same name, the first numbered form of it, and a directory of the same name.
        h.LeftoversDirectory.Create();
        File.WriteAllText(h.LeftoversDirectory.CombineFile("notes.txt", PathOptions.None).PathExport, "A person's notes.");
        File.WriteAllText(h.LeftoversDirectory.CombineFile("notes.txt.1", PathOptions.None).PathExport, "More of them.");
        h.LeftoversDirectory.CombineDirectory("old", PathOptions.None).Create();

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(upgrade, fromVersion: 2);
        upgrade.SetAside.ShouldBe([damaged, "notes.txt.2", "old.1"], ignoreOrder: true);
        h.CleanupEntries().ShouldBeNull();

        h.Leftovers().ShouldBe([damaged, "notes.txt", "notes.txt.1", "notes.txt.2", "old", "old.1"], ignoreOrder: true);
        File.ReadAllText(h.LeftoversDirectory.CombineFile("notes.txt", PathOptions.None).PathExport).ShouldBe("A person's notes.");
        File.ReadAllText(h.LeftoversDirectory.CombineFile("notes.txt.1", PathOptions.None).PathExport).ShouldBe("More of them.");
        File.ReadAllText(h.LeftoversDirectory.CombineFile("notes.txt.2", PathOptions.None).PathExport).ShouldBe("From the cleanup directory.");
    }

    [TestMethod]
    public async Task Upgrade_LeftoversDirectoryThatCannotBeCreated_LeavesWhatItWouldSetAside_AndKeepsTheFlag_UntilItCanBe()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal(files: 2);
        h.WriteUnrecognized("notes.txt");
        h.WriteDeleteMarker(out _);

        // A file in the way of the directory.
        var inTheWay = h.BaseDirectory.CombineFile(RepoUpgrade.LeftoversDirectoryName, PathOptions.None);
        File.WriteAllText(inTheWay.PathExport, "In the way.");

        var (owner, start, _) = await h.OpenAsync();

        await using (owner)
        {
            // The session starts all the same.
            owner.IsLockHeld.ShouldBeTrue();

            var upgrade = start.Upgrade.ShouldNotBeNull();
            (upgrade.IsComplete, upgrade.SetAside.Count, upgrade.WaitingLines, upgrade.LostLines).ShouldBe((false, 0, 1, 2));

            var left = upgrade.Left.ShouldHaveSingleItem();
            (left.Name, left.Kind).ShouldBe(("notes.txt", RepoUpgradeEntryKind.Unrecognized));
            left.Failure.ShouldBeAssignableTo<IOException>();

            // Its lines are in place, and it could not be set aside.
            var notSetAside = upgrade.ConvertedNotRemoved.ShouldHaveSingleItem();
            (notSetAside.Name, notSetAside.Kind).ShouldBe((damaged, RepoUpgradeEntryKind.DamagedJournal));

            h.CleanupEntries().ShouldBe([damaged, "notes.txt"], ignoreOrder: true);
            h.ReadInfo().IsUpgrading.ShouldBeTrue();
        }

        inTheWay.Delete();

        // The damaged journal is converted again, its lines a second time, and set aside.
        var carriedOn = (await h.UpgradeAsync()).ShouldNotBeNull();

        ShouldBeComplete(carriedOn, fromVersion: 3);
        carriedOn.SetAside.ShouldBe([damaged, "notes.txt"], ignoreOrder: true);
        carriedOn.LostLines.ShouldBe(2);
        h.ShouldBeUpgraded();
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

    [TestMethod]
    public async Task Upgrade_RecordsTheTimeOfItsFirstOpenAsTheLastRun_AndAnOpenThatCarriesItOnKeepsIt()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
        var start = RepoOwnerTestHarness.StartTime;

        h.Layout.LastRunFilePath.Exists.ShouldBeFalse();

        // An upgrade that is not complete records the time all the same, and the session start counts from it.
        using (EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
        {
            var (owner, session, _) = await h.OpenAsync();

            await using (owner)
            {
                session.Upgrade.ShouldNotBeNull().IsComplete.ShouldBeFalse();
                (session.LastCompletedRun, session.HousekeepingOverdue).ShouldBe((start, null));
            }
        }

        // A time that the repository records already is kept: an upgrade that takes many opens does not keep its housekeeping from being found
        // overdue.
        h.Owners.Time.Advance(TimeSpan.FromDays(8));

        var (carrier, carriedOn, _) = await h.OpenAsync();

        await using (carrier)
        {
            carriedOn.Upgrade.ShouldNotBeNull().IsComplete.ShouldBeTrue();
            carriedOn.LastCompletedRun.ShouldBe(start);
            carriedOn.HousekeepingOverdue.ShouldNotBeNull().LastCompletedRun.ShouldBe(start);
        }

        RepoLastRunFile.Read(h.Layout.LastRunFilePath, h.Owners.Time.GetUtcNow()).ShouldBe(start);
        h.ShouldBeUpgraded();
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
        using (var handle = EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
        {
            var (owner, start, _) = await h.OpenAsync();

            await using (owner)
            {
                owner.IsLockHeld.ShouldBeTrue();

                var upgrade = start.Upgrade.ShouldNotBeNull();
                upgrade.IsComplete.ShouldBeFalse();

                var left = upgrade.Left.ShouldHaveSingleItem();
                (left.Name, left.Kind).ShouldBe((held, RepoUpgradeEntryKind.IndeterminateMarker));
                left.Failure.ShouldBeAssignableTo<IOException>();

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
    public async Task Upgrade_EntryThatCannotBeRemoved_IsReportedAsConvertedAndNotRemoved_KeepsTheFlag_AndTheNextOpenConvertsItAgainAndRemovesIt()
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

            // What it recorded is in place, and nothing else can say so: it keeps the cleanup directory, and the flag with it.
            var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();
            (upgrade.IsComplete, upgrade.Left.Count).ShouldBe((false, 0));
            upgrade.ConvertedNotRemoved.ShouldHaveSingleItem().Name.ShouldBe(blocked);

            // Converted once: the listing after the first only tries to remove it again.
            upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker).ShouldBe(1);
            upgrade.WaitingLines.ShouldBe(1);

            h.ReadInfo().IsUpgrading.ShouldBeTrue();
            h.CleanupEntries().ShouldBe([blocked]);
        }

        handle.ShouldNotBeNull().Dispose();

        // The next take converts it again, which writes its line a second time, harmlessly, and removes it.
        var carriedOn = (await h.UpgradeAsync(allowUpgrade: false)).ShouldNotBeNull();

        ShouldBeComplete(carriedOn, fromVersion: 3);
        (carriedOn.GetCount(RepoUpgradeEntryKind.DeleteMarker), carriedOn.WaitingLines).ShouldBe((1, 1));
        h.WaitingFiles().Count.ShouldBe(2);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_ConvertedEntryThatIsReadOnly_IsSetAside_AndTheUpgradeCompletes_HavingConvertedItOnce()
    {
        RepoOwnerTestHarness.RequireWindows("A read-only file cannot be deleted");

        var h = new RepoUpgradeTestHarness();
        string readOnly = h.WriteDeleteMarker(out _);
        h.WriteIndeterminateMarker(out _);

        File.SetAttributes(h.GetEntry(readOnly).PathExport, FileAttributes.ReadOnly);
        h.Expected.SetAside.Add(readOnly, File.ReadAllBytes(h.GetEntry(readOnly).PathExport));

        try
        {
            // Nothing holds it, and it cannot be removed where it is: left there, every take would convert it again.
            var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

            ShouldBeComplete(upgrade, fromVersion: 2);
            upgrade.ConvertedNotRemoved.ShouldBeEmpty();
            upgrade.SetAside.ShouldBe([readOnly]);
            (upgrade.GetCount(RepoUpgradeEntryKind.DeleteMarker), upgrade.WaitingLines, upgrade.LostLines).ShouldBe((1, 1, 1));

            h.Leftovers().ShouldBe([readOnly]);
            h.WaitingFiles().Count.ShouldBe(1);
            h.ShouldBeUpgraded();

            (await h.UpgradeAsync()).ShouldBeNull();
            h.WaitingFiles().Count.ShouldBe(1);
        }
        finally
        {
            foreach (var file in new[] { h.GetEntry(readOnly), h.LeftoversDirectory.CombineFile(readOnly, PathOptions.None) })
            {
                if (file.Exists)
                    File.SetAttributes(file.PathExport, FileAttributes.Normal);
            }
        }
    }

    [TestMethod]
    public async Task Upgrade_EntryThatEveryListingGivesAndNoMoveFinds_IsLeft_AndKeepsTheFlag_AndIsNotListedWithoutEnd()
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteDeleteMarker(out _);

        const string Name = "notes.txt";
        int listings = 0;

        await using (var owner = h.NewOwner())
        {
            // As an entry whose name cannot be addressed, which a name that is not valid UTF-8 is on Linux: every listing gives it, and it is not there
            // under the name that the listing gave.
            owner.UpgradeStepHook = (step, name) =>
            {
                if (step is RepoUpgradeStep.Listing)
                {
                    (++listings).ShouldBeLessThan(20);
                    h.WriteEntry(Name);
                }
                else if (step is RepoUpgradeStep.EntrySettingAside && name == Name)
                {
                    h.GetEntry(Name).Delete();
                }
            };

            await owner.OpenAsync(create: false);

            var upgrade = RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull();

            // The first listing took the delete marker out, so a second was made, which took nothing out.
            listings.ShouldBe(2);
            (upgrade.IsComplete, upgrade.SetAside.Count, upgrade.WaitingLines).ShouldBe((false, 0, 1));
            upgrade.GetCount(RepoUpgradeEntryKind.Unrecognized).ShouldBe(0);

            var left = upgrade.Left.ShouldHaveSingleItem();
            (left.Name, left.Kind).ShouldBe((Name, RepoUpgradeEntryKind.Unrecognized));
            left.Failure.ShouldBeOfType<IOException>().Message.ShouldContain("was not found under its name");

            h.ReadInfo().IsUpgrading.ShouldBeTrue();
        }

        // It is gone now, and the next take finishes. The leftovers directory was made for it, and holds nothing.
        (await h.UpgradeAsync()).ShouldNotBeNull().IsComplete.ShouldBeTrue();

        h.CleanupEntries().ShouldBeNull();
        h.Leftovers().ShouldNotBeNull().ShouldBeEmpty();
        h.ReadInfo().IsUpgrading.ShouldBeFalse();
    }

    [TestMethod]
    public async Task Upgrade_EntryThatIsNotRecognizedAndHeldOpen_IsLeft_AndKeepsTheFlag_AndTheNextOpenSetsItAsideOnceItIsLetGo()
    {
        RepoOwnerTestHarness.RequireWindows("A file held open without sharing its deletion, or a directory with a file open in it, cannot be moved");

        var h = new RepoUpgradeTestHarness();
        string file = h.WriteUnrecognized("notes.txt", "Held.");
        string directory = h.CreateUnrecognizedDirectory("old", "open.txt");
        h.WriteDeleteMarker(out _);

        // Without sharing its deletion; and a file in the directory, sharing everything, which keeps the directory from being moved all the same.
        using (h.GetEntry(file).OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (h.CleanupDirectory.CombineDirectory(directory, PathOptions.None).CombineFile("open.txt", PathOptions.None)
            .OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var (owner, start, _) = await h.OpenAsync();

            await using (owner)
            {
                owner.IsLockHeld.ShouldBeTrue();

                var upgrade = start.Upgrade.ShouldNotBeNull();
                (upgrade.IsComplete, upgrade.WaitingLines, upgrade.SetAside.Count).ShouldBe((false, 1, 0));
                upgrade.Unrecognized.ShouldBe([file, directory], ignoreOrder: true);
                upgrade.Left.Select(e => (e.Name, e.Kind)).ShouldBe(
                    [(file, RepoUpgradeEntryKind.Unrecognized), (directory, RepoUpgradeEntryKind.Unrecognized)], ignoreOrder: true);

                h.CleanupEntries().ShouldBe([file, directory], ignoreOrder: true);
                h.ReadInfo().IsUpgrading.ShouldBeTrue();
            }
        }

        var carriedOn = (await h.UpgradeAsync(allowUpgrade: false)).ShouldNotBeNull();

        ShouldBeComplete(carriedOn, fromVersion: 3);
        carriedOn.SetAside.ShouldBe([file, directory], ignoreOrder: true);
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Upgrade_EntryThatComesAfterTheLastListing_WhileAnEntryThatIsNotRecognizedIsSetAside_KeepsTheFlag()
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
        string held = h.Writer.WritePendingDeleteMarker(FileId.CreateSecure());
        h.WriteDeleteMarker(out _);

        var handle = EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held));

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
    public async Task Open_WhoseTakeFailsAfterAnUpgradeThatIsNotComplete_HandsItOnBeforeWhatTheNextTakeCarriesOn()
    {
        var h = new RepoUpgradeTestHarness();
        string held = h.WriteIndeterminateMarker(out _);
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

        // The first take converts and sets aside what it can, leaves the entry that is held, and fails before its session start.
        using (EarlierFormatLibrary.HoldPendingDelete(h.GetEntry(held)))
            await Should.ThrowAsync<IOException>(() => owner.TakeOnceAsync());

        h.ReadInfo().IsUpgrading.ShouldBeTrue();

        // The next take carries the upgrade on, and hands on what both did, each on its own and the first take's first.
        await owner.OpenAsync(create: false);

        var start = RepoUpgradeTestHarness.TakeSessionStart(owner).Start;
        start.Upgrades.Count.ShouldBe(2);

        var first = start.Upgrades[0];
        (first.IsCarriedOn, first.IsComplete, first.GetCount(RepoUpgradeEntryKind.DeleteMarker)).ShouldBe((false, false, 1));
        first.Unrecognized.ShouldBe(["desktop.ini"]);
        first.Left.ShouldHaveSingleItem().Name.ShouldBe(held);

        var carriedOn = start.Upgrades[1];
        carriedOn.ShouldBeSameAs(start.Upgrade);
        (carriedOn.IsCarriedOn, carriedOn.IsComplete, carriedOn.GetCount(RepoUpgradeEntryKind.IndeterminateMarker)).ShouldBe((true, true, 1));
        (carriedOn.GetCount(RepoUpgradeEntryKind.DeleteMarker), carriedOn.Unrecognized.Count).ShouldBe((0, 0));

        // Handed on once: the session start after that has none.
        RepoOwnerTestHarness.FailHealthCheck(owner);
        await owner.OpenAsync(create: false);

        RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrades.ShouldBeEmpty();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Open_UpgradeThatTakesLongerThanTheAccessWait_IsWaitedFor(bool isUpgradingBefore)
    {
        var h = new RepoUpgradeTestHarness();
        h.WriteIndeterminateMarker(out _);

        // The upgrade begins before the open or while the open waits, and goes on until the wait has run out. In the second case it has to begin before that:
        // the take is held right before the upgrade, and what is left has all of a long wait.
        var accessWait = isUpgradingBefore ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(5);
        await using var owner = h.NewOwner(accessWait: accessWait);
        var takeGate = new RepoOwnerTestHarness.Gate();
        var gate = new RepoOwnerTestHarness.Gate();

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockOpened)
                takeGate.Enter();
        };

        owner.UpgradeStepHook = (step, _) =>
        {
            if (step is RepoUpgradeStep.EntryRead)
                gate.Enter();
        };

        Task open;

        if (isUpgradingBefore)
        {
            takeGate.Open();
            (await owner.TryEnsureLockAsync(TimeSpan.Zero)).Status.ShouldBe(RepoLockStatus.TimedOut);
            gate.WaitUntilReached();
            open = owner.OpenAsync(create: false);
        }
        else
        {
            // The open waits for the take once the call has returned.
            open = owner.OpenAsync(create: false);
            takeGate.WaitUntilReached();
            takeGate.Open();
            gate.WaitUntilReached();
        }

        await Task.Delay(accessWait + TimeSpan.FromSeconds(1));
        open.IsCompleted.ShouldBeFalse();

        gate.Open();
        await open.WaitAsync(RepoOwnerTestHarness.Timeout);

        owner.IsLockHeld.ShouldBeTrue();
        RepoUpgradeTestHarness.TakeSessionStart(owner).Start.Upgrade.ShouldNotBeNull().IsComplete.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task Dispose_DuringAnUpgrade_StopsItAtTheNextEntry_AndTheNextOpenCarriesItOn()
    {
        var h = new RepoUpgradeTestHarness();
        WriteEveryKind(h);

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

        await dispose.WaitAsync(RepoOwnerTestHarness.Timeout);
        await Should.ThrowAsync<ObjectDisposedException>(open.WaitAsync(RepoOwnerTestHarness.Timeout));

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
            ex.Message.ShouldContain("set FileRepoOptions.MinimumFormatVersion to Version3 or Latest");
            ex.Message.ShouldContain("FileRepo.DryRunUpgrade reports what the upgrade would do without changing anything.");
        }

        h.Snapshot().ShouldBe(before);

        // Not even a lock file, which the snapshot leaves out: the refusal comes before the lock file is opened, which would create it.
        h.Layout.LockFilePath.Exists.ShouldBeFalse();

        // And an instance of the earlier format still opens it.
        h.ShouldOpenWithTheEarlierFormat();
    }

    [TestMethod]
    public async Task Open_LibraryOfFormatVersion2_IsRefusedFromTheMomentTheInfoFileIsWritten()
    {
        var h = new RepoUpgradeTestHarness();
        WriteEveryKind(h);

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
                // Before then nothing has changed, and a library of format version 2 opens the repository.
                h.ShouldOpenWithTheEarlierFormat();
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
        WriteEveryKind(h);
        h.WriteUnrecognized("notes.txt");
        h.WriteStagedJournal(files: 1500);

        RepoUpgradeResult dryRun;

        // An instance of format version 2 holds the lock file while it has the repository open.
        using (EarlierFormatLibrary.HoldLockFile(h.BaseDirectory))
        {
            string before = h.Snapshot();

            dryRun = RepoUpgrade.DryRun(h.BaseDirectory);

            h.Snapshot().ShouldBe(before);
        }

        (dryRun.IsDryRun, dryRun.IsNeeded, dryRun.FromFormatVersion, dryRun.IsComplete, dryRun.Left.Count)
            .ShouldBe((true, true, RepoFormatVersion.Version2, true, 0));

        var upgrade = (await h.UpgradeAsync()).ShouldNotBeNull();

        upgrade.IsDryRun.ShouldBeFalse();

        foreach (var kind in Enum.GetValues<RepoUpgradeEntryKind>())
            dryRun.GetCount(kind).ShouldBe(upgrade.GetCount(kind), kind.ToString());

        (dryRun.LostLines, dryRun.LostFiles, dryRun.WaitingLines, dryRun.WaitingFiles, dryRun.TouchesCreated)
            .ShouldBe((upgrade.LostLines, upgrade.LostFiles, upgrade.WaitingLines, upgrade.WaitingFiles, upgrade.TouchesCreated));

        (dryRun.LostLines, dryRun.LostFiles).ShouldBe((1507, 2));
        dryRun.Unrecognized.ShouldBe(upgrade.Unrecognized, ignoreOrder: true);
        dryRun.DamagedJournals.ShouldBe(upgrade.DamagedJournals, ignoreOrder: true);

        // What it would set aside, and where.
        dryRun.SetAside.ShouldBe(upgrade.SetAside, ignoreOrder: true);
        dryRun.SetAside.Count.ShouldBe(4);
        dryRun.LeftoversDirectory.ShouldBe(h.LeftoversDirectory);
        upgrade.IsComplete.ShouldBeTrue();
        h.ShouldBeUpgraded();
    }

    [TestMethod]
    public async Task DryRun_WithAFileInThePlaceOfTheLeftoversDirectory_ReportsWhatTheUpgradeThenLeaves_AndIsNotComplete()
    {
        var h = new RepoUpgradeTestHarness();
        string damaged = h.WriteDamagedJournal(files: 2);
        h.WriteUnrecognized("notes.txt");
        h.WriteDeleteMarker(out _);

        File.WriteAllText(h.BaseDirectory.CombineFile(RepoUpgrade.LeftoversDirectoryName, PathOptions.None).PathExport, "In the way.");

        string before = h.Snapshot();
        var dryRun = RepoUpgrade.DryRun(h.BaseDirectory);
        h.Snapshot().ShouldBe(before);

        (dryRun.IsComplete, dryRun.SetAside.Count, dryRun.WaitingLines, dryRun.LostLines).ShouldBe((false, 0, 1, 2));
        dryRun.Left.Select(e => (e.Name, e.Kind)).ShouldBe([("notes.txt", RepoUpgradeEntryKind.Unrecognized)]);
        dryRun.ConvertedNotRemoved.Select(e => (e.Name, e.Kind)).ShouldBe([(damaged, RepoUpgradeEntryKind.DamagedJournal)]);

        // As the upgrade itself then reports.
        var (owner, start, _) = await h.OpenAsync();

        await using (owner)
        {
            var upgrade = start.Upgrade.ShouldNotBeNull();

            (upgrade.IsComplete, upgrade.SetAside.Count, upgrade.WaitingLines, upgrade.LostLines).ShouldBe((false, 0, 1, 2));
            upgrade.Left.Select(e => (e.Name, e.Kind)).ShouldBe(dryRun.Left.Select(e => (e.Name, e.Kind)));
            upgrade.ConvertedNotRemoved.Select(e => (e.Name, e.Kind)).ShouldBe(dryRun.ConvertedNotRemoved.Select(e => (e.Name, e.Kind)));

            foreach (var kind in Enum.GetValues<RepoUpgradeEntryKind>())
                dryRun.GetCount(kind).ShouldBe(upgrade.GetCount(kind), kind.ToString());
        }
    }

    [TestMethod]
    public async Task DryRun_RepositoryOfFormatVersion3_NeedsNoUpgrade()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        var dryRun = RepoUpgrade.DryRun(h.BaseDirectory);

        (dryRun.IsNeeded, dryRun.IsComplete, dryRun.FromFormatVersion, dryRun.LostFiles, dryRun.WaitingFiles)
            .ShouldBe((false, true, RepoFormatVersion.Version3, 0, 0));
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
        var files = h.AddFiles(3);

        // Format version 1 has no journals: a deferred deletion leaves a delete marker for each file.
        h.DeleteFiles(files[0], files[1]);
        h.CleanupEntries().ShouldNotBeNull().ShouldAllBe(e => e.EndsWith(CleanupDirectoryFormat.DeleteMarkerExtension, StringComparison.Ordinal));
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
        var files = h.AddFiles(4);
        h.DeleteFiles(files[0], files[1]);

        // The marker of a file that is in the repository: a lost file whose files have all gone is deleted by a run.
        var indeterminate = files[3].Guid;
        h.Writer.WritePendingDeleteMarker(files[3]);

        string touch = TouchMarker.ForVariant(files[2].Guid, "thumb").ToString();
        h.Writer.WriteVariantHint(files[2], "thumb");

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

        owner.Events.CorruptionDetected = info => raised.Add($"{info.Kind} {info.JournalFilePath}");
        owner.Events.RepositoryUpgraded = upgrade => raised.Add($"upgraded, complete {upgrade.IsComplete}");

        await owner.OpenAsync(create: false);
        raised.ShouldBeEmpty();

        owner.Events.RaiseQueued();

        raised.ShouldBe([$"{RepoCorruptionKind.DamagedJournalFile} cleanup/{damaged}", "upgraded, complete True"]);
    }

    // One entry of each kind of the table, and a file deleted by an instance of format version 2 among them. What is not recognized is a file and a
    // directory with a file in it.
    internal static void WriteEveryKind(RepoUpgradeTestHarness h)
    {
        var files = h.AddFiles(2);
        h.DeleteFiles(files[0], files[1]);

        h.WriteIndeterminateMarker(out _);
        h.WriteIndeterminateMarker(out _);
        h.WriteStagedJournal(files: 3);
        h.WriteTornStagedJournal();
        h.WriteDeleteMarker(out _);
        h.WriteDamagedJournal(files: 2);
        h.WriteVariantHint("thumb");
        h.WriteVariantHint("large");
        h.WriteCleanupLock();
        h.WriteUnrecognized("Thumbs.db", "Written by Windows Explorer.");
        h.CreateUnrecognizedDirectory("old", "notes.txt");
    }

    private static void ShouldBeComplete(RepoUpgradeResult upgrade, int fromVersion)
    {
        (upgrade.IsDryRun, upgrade.IsNeeded, (int)upgrade.FromFormatVersion, upgrade.IsComplete).ShouldBe((false, true, fromVersion, true));
        upgrade.Left.ShouldBeEmpty();
    }
}
