using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The enumeration of a read-only FileRepo (decision 132): its flags, read without the lock beside an owner that holds it, as the owner reads them for
// what the records hold; the reading made again from a new listing when the owner's housekeeping changed the records during it, and given up after
// three; damage that is not reported; and what it cannot know, a file that the owner adds after the reading.
[PrefixTestClass]
public sealed class FileRepoReadOnlyEnumerateTests
{
    private const string None = "none";
    private const string Pending = "P";
    private const string Indeterminate = "I";

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Flags_BesideTheOwner_AreThoseOfTheOwnersEnumeration_ForEveryStateThatTheRecordsHold()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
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
        var rolledBackAfterReport = (await h.RolledBackAfterReportAsync(adds: 1)).Added[0];

        t.WriteDeletedMarker(marked);

        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);
        var flags = await FlagsAsync(reader);

        flags.ShouldBe(new Dictionary<Guid, string>
        {
            [waiting] = Pending,
            [lostInFile] = Indeterminate,
            [plain] = None,
            [marked] = Pending,
            [inSegment] = Pending,
            [staged] = Indeterminate,
            [lostInMemory] = Indeterminate,
            [open] = Indeterminate,
            [rolledBackAfterReport] = Pending,
        }, ignoreOrder: true);

        flags.ShouldBe(await t.FlagsAsync(TestContext.CancellationToken), ignoreOrder: true);
        t.Repo.Owner.IsLockHeld.ShouldBeTrue();
    }

    [TestMethod]
    public async Task Enumeration_HoldsNothing_TheOwnerRunsAndAddsBetweenItsMoves_AndADisposeStopsItAtTheNextMove()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var files = h.CreateFiles(3);

        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);
        var given = new List<Guid>();

        await using (var enumerator = reader.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken))
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            given.Add(enumerator.Current.FileId.Guid);

            // The owner commits, runs and adds while the enumeration is under way, and nothing waits for the other.
            await t.CommitDeletionAsync();
            (await t.Repo.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
            await h.OpenAsync(adds: 1);

            while (await enumerator.MoveNextAsync())
                given.Add(enumerator.Current.FileId.Guid);
        }

        // The files that were there before the enumeration started are all given, once each; what the owner did meanwhile may or may not show.
        given.ShouldBeUnique();
        given.ShouldContain(files[0]);
        given.ShouldContain(files[1]);
        given.ShouldContain(files[2]);

        await using (var enumerator = reader.EnumerateFilesAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken))
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            await reader.DisposeAsync();

            await Should.ThrowAsync<ObjectDisposedException>(async () => await enumerator.MoveNextAsync());
        }
    }

    [TestMethod]
    public async Task RunBetweenTheListingAndTheReading_IsSeenByTheNextListing_AndTheReadingIsMadeAgain()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var file = (await t.CommitDeletionAsync()).Guid;

        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);
        var readings = new List<int>();
        var ct = TestContext.CancellationToken;

        // The first reading reads the segment that held the deletion, which the run consumes once it has filed the deletion in a waiting file.
        reader.ReadOnlyAccess.FlagsReadingHook = reading =>
        {
            readings.Add(reading);

            if (reading is 1)
                t.Repo.RunHousekeepingAsync(ct).GetAwaiter().GetResult().Outcome.ShouldBe(FileRepoRunOutcome.Completed);
        };

        (await FlagsAsync(reader)).ShouldBe(new Dictionary<Guid, string> { [file] = Pending });

        readings.ShouldBe([1, 2]);
        h.WaitingDeletions().ShouldBe([file]);
    }

    [TestMethod]
    public async Task LostFileThatIsRenamedAsReportedBetweenTheListingAndTheReading_IsReadUnderItsNewName()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var file = h.CreateFile();
        var name = new JournalLostFileName(JournalTransactionId.Create(), h.UtcNow);

        h.WriteLost(name.Transaction, name.Time, isReported: false, JournalLine.Add(file));

        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);
        var readings = new List<int>();

        // The first reading finds the name gone that it listed, which alone would leave the file without its flag.
        reader.ReadOnlyAccess.FlagsReadingHook = reading =>
        {
            readings.Add(reading);

            if (reading is 1)
                h.Journal.RenameLostFileToReported(name).ShouldBe(JournalLostFileChange.Made);
        };

        (await FlagsAsync(reader)).ShouldBe(new Dictionary<Guid, string> { [file] = Indeterminate });
        readings.ShouldBe([1, 2]);
    }

    [TestMethod]
    public async Task RecordsThatChangeDuringEachReading_FailTheEnumeration_AfterThreeReadings()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        h.CreateFile();

        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);
        var readings = new List<int>();

        reader.ReadOnlyAccess.FlagsReadingHook = reading =>
        {
            readings.Add(reading);
            h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Add(NewFileId()));
        };

        var error = await Should.ThrowAsync<IOException>(async () => await FlagsAsync(reader));

        error.Message.ShouldBe(
            $"The records of the FulcrumFS repository at '{t.Owners.BaseDirectory.PathDisplay}' changed during each of 3 readings, as the housekeeping " +
            "of the instance that owns the repository changes them, so the enumeration could not read the state of its files. Nothing was " +
            "enumerated. Enumerate again.");

        readings.ShouldBe([1, 2, 3]);

        // Once the records stay as they are, the next enumeration reads them.
        reader.ReadOnlyAccess.FlagsReadingHook = null;
        (await FlagsAsync(reader)).Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task DamageThatTheReadingFinds_IsNotReported_AndTheLinesOfADamagedRecordAreIndeterminate()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        var h = t.Journal;
        var named = h.CreateFile();
        byte[] line = RecordContent(JournalLine.Delete(named));

        File.WriteAllBytes(
            h.Directory.LostDirectory.CombineFile(LostName(JournalTransactionId.Create(), h.UtcNow), PathOptions.None).PathExport,
            [.. line, .. "garbage\n"u8, .. line[^39..]]);

        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);
        var raised = new List<RepoCorruptionInfo>();
        reader.CorruptionDetected += (_, info) => raised.Add(info);

        (await FlagsAsync(reader)).ShouldBe(new Dictionary<Guid, string> { [named] = Indeterminate });
        raised.ShouldBeEmpty();

        // The owner reads it the same way, and is the one that reports it.
        var ownerRaised = t.SubscribeCorruption();
        (await t.FlagsAsync(TestContext.CancellationToken)).ShouldBe(new Dictionary<Guid, string> { [named] = Indeterminate });
        ownerRaised.ShouldHaveSingleItem().Kind.ShouldBe(RepoCorruptionKind.DamagedJournalFile);
    }

    [TestMethod]
    public async Task FileThatTheOwnerAddsAfterTheReading_HasNoFlag_WhereTheOwnersReadingMarksIt()
    {
        await using var t = await FileRepoEnumerateTestHarness.CreateAsync();
        await using var reader = FileRepo.OpenReadOnly(t.Owners.BaseDirectory);

        using var readOnlyFlags = await reader.ReadOnlyAccess.ReadFileFlagsAsync(TestContext.CancellationToken);
        using var ownerFlags = (await t.Repo.Owner.TryReadFileFlagsAsync(TestContext.CancellationToken)).ShouldNotBeNull();

        var (_, added) = await t.OpenAddAsync();

        // The owner watches its own adds; a read-only instance has nothing to watch, which its documentation says.
        ownerFlags.Get(added).ShouldBe(JournalFileFlags.Indeterminate);
        readOnlyFlags.Get(added).ShouldBe(JournalFileFlags.None);

        // A new reading reads the add from the journal.
        using var again = await reader.ReadOnlyAccess.ReadFileFlagsAsync(TestContext.CancellationToken);
        again.Get(added).ShouldBe(JournalFileFlags.Indeterminate);
    }

    private async Task<Dictionary<Guid, string>> FlagsAsync(FileRepo reader)
    {
        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken);
        return entries.ToDictionary(e => e.Key, e => FileRepoEnumerateTestHarness.Flags(e.Value));
    }
}
