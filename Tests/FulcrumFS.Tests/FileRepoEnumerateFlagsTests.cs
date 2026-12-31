using FulcrumFS.Journal;

namespace FulcrumFS;

// The flags of the entries of the version 3 enumeration (the plan's section 13): each flag in each state of a file, from each place where the state is
// held (the journal's memory, a segment that no run has consumed, the carry, a waiting file, a lost file, the group's delete marker), and the same flags
// read by a second instance after a session start.
[PrefixTestClass]
public sealed class FileRepoEnumerateFlagsTests
{
    private const string None = "none";
    private const string Pending = "P";
    private const string Indeterminate = "I";
    private const string Absent = "absent";

    public required TestContext TestContext { get; set; }

    // Committed files

    [TestMethod]
    public async Task CommittedFile_HasNoFlag_WhetherTheJournalStillNamesItsAddOrNot()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var unnamed = h.CreateFile();
        var added = (await h.CommittedAsync(adds: 1)).Added[0];

        (await t.FlagsOfAsync(TestContext.CancellationToken, unnamed, added)).ShouldBe([None, None]);
    }

    // A retirement leaves the delete marker of the variant in the group and a touch for the run that removes what it left. Neither is a deletion of
    // the file.
    [TestMethod]
    public async Task FileWithARetiredVariant_HasNoFlag_BeforeAndAfterTheRunThatRemovesWhatTheRetirementLeft()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var fileId = FileRepoFetchTestHarness.CreateFile(t.Repo);

        await t.Repo.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(), TestContext.CancellationToken);
        await t.Repo.DeleteVariantsAsync(fileId, ["thumb"], TestContext.CancellationToken);

        (await t.FlagsOfAsync(TestContext.CancellationToken, fileId.Guid)).ShouldBe([None]);

        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        (await t.FlagsOfAsync(TestContext.CancellationToken, fileId.Guid)).ShouldBe([None]);
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await t.Repo.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken));
    }

    // Files being added, and deletions that are not committed

    [TestMethod]
    public async Task FileBeingAdded_ByATransactionThatIsNotStaged_IsIndeterminate_AndItsDeletionsShowNothing()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var deleted = h.CreateFile();
        var tx = await h.OpenAsync(adds: 1, deleted);

        (await t.FlagsOfAsync(TestContext.CancellationToken, tx.Added[0], deleted)).ShouldBe([Indeterminate, None]);
    }

    [TestMethod]
    public async Task StagedTransaction_ItsAddsAndItsDeletions_AreIndeterminate()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var deleted = h.CreateFile();
        var tx = await h.AttemptingAsync(adds: 1, deleted);

        (await t.FlagsOfAsync(TestContext.CancellationToken, tx.Added[0], deleted)).ShouldBe([Indeterminate, Indeterminate]);
    }

    [TestMethod]
    public async Task RollbackThatCouldNotRemoveTheGroup_IsIndeterminate_AndPendingDeletionByItsMarker()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var tx = await h.OpenAsync(adds: 1);
        var file = tx.Added[0];

        using (h.HoldGroup(file))
            (await h.Journal.RollbackAsync(tx.Transaction)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        h.HasDeletedMarker(file).ShouldBeTrue();
        (await t.FlagsOfAsync(TestContext.CancellationToken, file)).ShouldBe([Pending + Indeterminate]);

        // Without its marker, the rollback that is still in the journal is what gives the flag.
        t.DeleteDeletedMarker(file);
        (await t.FlagsOfAsync(TestContext.CancellationToken, file)).ShouldBe([Indeterminate]);
    }

    // Committed deletions

    [TestMethod]
    public async Task CommittedDeletion_InASegmentThatNoRunHasConsumed_IsPendingDeletion()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var file = await t.CommitDeletionAsync();

        (await t.FlagsOfAsync(TestContext.CancellationToken, file.Guid)).ShouldBe([Pending]);
    }

    [TestMethod]
    [DataRow("Manual")]
    [DataRow("After")]
    [DataRow("OnceBackedUp")]
    public async Task CommittedDeletion_FiledInAWaitingFile_IsPendingDeletion_UnderEachRuleThatFilesOne(string rule)
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync(GetRule(rule));
        var h = t.Journal;
        var file = await t.CommitDeletionAsync();

        // The run files the deletion, which is not due yet, and consumes the segment that held it.
        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        h.WaitingDeletions().ShouldBe([file.Guid]);
        h.Read().Lines.ShouldNotContain(l => l.FileGuid == file.Guid);

        (await t.FlagsOfAsync(TestContext.CancellationToken, file.Guid)).ShouldBe([Pending]);
    }

    [TestMethod]
    public async Task WaitingFile_DeleteLine_IsPendingDeletion_AndKeepLine_GivesNothing()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var (deleted, kept) = (h.CreateFile(), h.CreateFile());

        h.WriteWaiting(
            JournalWaitingFileName.ForRun(h.UtcNow, 9),
            RepoHousekeepingTestHarness.RecordContent(JournalLine.Delete(deleted), JournalLine.Keep(kept)));

        (await t.FlagsOfAsync(TestContext.CancellationToken, deleted, kept)).ShouldBe([Pending, None]);
    }

    [TestMethod]
    public async Task CommittedDeletion_UnderRemovalAtCommit_RemovesTheGroup_AndOneWhoseGroupCouldNotBeMoved_IsPendingDeletion()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync(DeletedFileRemoval.AtCommit);
        var h = t.Journal;
        var removed = await t.CommitDeletionAsync();
        var stuck = FileId.CreateSequential();

        RepoOwnerTestHarness.CreateGroup(h.Layout, stuck.Guid);

        using (h.HoldGroup(stuck.Guid))
        {
            var transaction = t.Repo.Transactions.Begin();
            await transaction.DeleteAsync(stuck, TestContext.CancellationToken);
            (await transaction.CommitWithoutDatabaseAsync(TestContext.CancellationToken)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        }

        (await t.FlagsOfAsync(TestContext.CancellationToken, removed.Guid, stuck.Guid)).ShouldBe([Absent, Pending]);
    }

    [TestMethod]
    public async Task ReleasedDeletion_WhoseGroupCouldNotBeRemoved_IsPendingDeletion_ByTheCarry_AndByTheMarker_UntilARunRemovesIt()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var file = (await t.CommitDeletionAsync()).Guid;

        h.Time.Advance(TimeSpan.FromSeconds(2));

        using (h.HoldGroup(file))
        {
            var result = await t.Repo.RunHousekeepingAsync(h.Time.GetUtcNow(), TestContext.CancellationToken);
            result.Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        }

        h.ReleasedDeletions().ShouldBe([file]);
        h.HasDeletedMarker(file).ShouldBeTrue();
        (await t.FlagsOfAsync(TestContext.CancellationToken, file)).ShouldBe([Pending]);

        // Without the marker, the P line of the carry gives the flag.
        t.DeleteDeletedMarker(file);
        (await t.FlagsOfAsync(TestContext.CancellationToken, file)).ShouldBe([Pending]);

        (await t.Repo.RunHousekeepingAsync(h.Time.GetUtcNow(), TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        (await t.FlagsOfAsync(TestContext.CancellationToken, file)).ShouldBe([Absent]);
    }

    [TestMethod]
    public async Task ReleasedDeletion_ThatARunFinished_IsNotListed()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var file = (await t.CommitDeletionAsync()).Guid;

        h.Time.Advance(TimeSpan.FromSeconds(2));
        (await t.Repo.RunHousekeepingAsync(h.Time.GetUtcNow(), TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        (await t.FlagsOfAsync(TestContext.CancellationToken, file)).ShouldBe([Absent]);
    }

    [TestMethod]
    public async Task DeletedMarker_WithNoLineOfTheJournal_IsPendingDeletion_AndADirectoryOfThatName_IsNot()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var (marked, notAMarker) = (h.CreateFile(), h.CreateFile());

        t.WriteDeletedMarker(marked);
        h.Layout.GetGroupDirectory(notAMarker).CombineDirectory(RepoLayout.DeletedMarkerName, PathOptions.None).Create();

        (await t.FlagsOfAsync(TestContext.CancellationToken, marked, notAMarker)).ShouldBe([Pending, None]);
    }

    [TestMethod]
    public async Task RollbackAfterAReport_ItsAddsArePendingDeletion_AndItsDeletionsShowNothing()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var deleted = h.CreateFile();
        var tx = await h.RolledBackAfterReportAsync(adds: 1, deleted);

        (await t.FlagsOfAsync(TestContext.CancellationToken, tx.Added[0], deleted)).ShouldBe([Pending, None]);
    }

    // Lost transactions

    [TestMethod]
    public async Task LostTransaction_IsIndeterminate_InMemoryAndItsSegment_AndInItsLostFile_UntilResolved()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        (await t.FlagsOfAsync(TestContext.CancellationToken, tx.Added[0], deleted)).ShouldBe([Indeterminate, Indeterminate]);

        // The run writes the lost file, and the journal's memory and its input no longer hold the transaction.
        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        h.LostFiles().ShouldHaveSingleItem();
        h.Set().ShouldBeEmpty();

        (await t.FlagsOfAsync(TestContext.CancellationToken, tx.Added[0], deleted)).ShouldBe([Indeterminate, Indeterminate]);
    }

    [TestMethod]
    public async Task LostFile_ReportedToABackup_IsIndeterminate()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var (added, deleted) = (h.CreateFile(), h.CreateFile());

        h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: true, JournalLine.Add(added), JournalLine.Delete(deleted));

        (await t.FlagsOfAsync(TestContext.CancellationToken, added, deleted)).ShouldBe([Indeterminate, Indeterminate]);
    }

    [TestMethod]
    public async Task LostFile_ResolvedToKeep_HasNoFlag_AndToDelete_IsPendingDeletion()
    {
        Guid kept = default;

        var resolver = IndeterminateFileResolver.Create((fileId, _) =>
            ValueTask.FromResult(fileId.Guid == kept ? IndeterminateResolution.Keep : IndeterminateResolution.Delete));

        await using var t = await FileRepoEnumerateTestHarness.CreateAsync(configure: o =>
        {
            o.IndeterminateFileResolver = resolver;
            o.MaxDatabaseCommitTime = TimeSpan.FromMinutes(1);
        });

        var h = t.Journal;
        var tx = await h.LostAsync(adds: 2);
        var deleted = tx.Added[1];

        kept = tx.Added[0];
        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        (await t.FlagsOfAsync(TestContext.CancellationToken, kept, deleted)).ShouldBe([Indeterminate, Indeterminate]);

        // Once the longest database commit is over, the next run resolves the lost file.
        h.Time.Advance(TimeSpan.FromMinutes(2));
        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        h.LostFiles().ShouldBeEmpty();
        h.WaitingDeletions().ShouldBe([deleted]);
        (await t.FlagsOfAsync(TestContext.CancellationToken, kept, deleted)).ShouldBe([None, Pending]);
    }

    [TestMethod]
    public async Task LostFile_OfALateCommit_IsReadAsCommitted()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        await h.CommitLateAsync(tx);

        // The input holds the C and no other line of the transaction, and its lost file is still there.
        h.Kinds(tx).ShouldBe("C");
        h.LostFiles().ShouldHaveSingleItem();

        (await t.FlagsOfAsync(TestContext.CancellationToken, tx.Added[0], deleted)).ShouldBe([None, Pending]);
    }

    // Across a session start

    [TestMethod]
    public async Task SecondInstance_AfterASessionStart_ReadsTheSameFlags_ButForTheAddsThatTheStartRolledBack()
    {
        var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;

        // A file that waits in a waiting file, and one in a lost file: each needs a run, which consumes the segment.
        var waiting = (await t.CommitDeletionAsync()).Guid;
        var lostInFile = (await h.LostAsync(adds: 1)).Added[0];
        (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        var plain = h.CreateFile();
        var marked = h.CreateFile();
        var inSegment = (await t.CommitDeletionAsync()).Guid;
        var staged = (await h.AttemptingAsync(adds: 1)).Added[0];
        var lostInMemory = (await h.LostAsync(adds: 1)).Added[0];
        var open = (await h.OpenAsync(adds: 1)).Added[0];

        t.WriteDeletedMarker(marked);

        var first = await t.FlagsAsync(TestContext.CancellationToken);

        first.ShouldBe(new Dictionary<Guid, string>
        {
            [waiting] = Pending,
            [lostInFile] = Indeterminate,
            [plain] = None,
            [marked] = Pending,
            [inSegment] = Pending,
            [staged] = Indeterminate,
            [lostInMemory] = Indeterminate,
            [open] = Indeterminate,
        }, ignoreOrder: true);

        await using var second = await t.RestartAsync();
        var flags = await second.FlagsAsync(TestContext.CancellationToken);

        // The start rolled back the transaction that was not staged, which removed its group, and made the staged one lost.
        first.Remove(open);
        flags.ShouldBe(first, ignoreOrder: true);
    }

    private static DeletedFileRemoval GetRule(string rule) => rule switch
    {
        "Manual" => DeletedFileRemoval.Manual,
        "After" => DeletedFileRemoval.After(TimeSpan.FromDays(1)),
        "OnceBackedUp" => DeletedFileRemoval.OnceBackedUp(_ => ValueTask.FromResult<DateTimeOffset?>(null)),
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };
}
