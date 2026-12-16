using System.Security.Cryptography;
using static FulcrumFS.FileRepoFetchTestHarness;

namespace FulcrumFS;

// The read-only FileRepo of format version 3 (FileRepo.OpenReadOnly; the plan's section 13 and decisions 79, 139 and 146): its fetches and opens beside
// an owner that works on the repository, on format version 2 and under the upgrading flag, and its refusal of format version 1; the refusal of every
// write, before anything else; that it creates, changes and locks nothing; its dispose; and the one event it raises. Its enumeration is in the
// FileRepoReadOnlyEnumerateTests.
[PrefixTestClass]
public sealed class FileRepoReadOnlyTests
{
    public required TestContext TestContext { get; set; }

    // Construction and the open

    [TestMethod]
    public async Task OpenReadOnly_SetsOnlyTheBaseDirectory_ReadsNothing_AndTheFirstOperationOpens()
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);

        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        var options = reader.Options;

        (reader.IsReadOnly, reader.BaseDirectory, reader.FilesDirectory).ShouldBe((true, owners.BaseDirectory, owners.Layout.FilesDirectory));
        (options.IsFrozen, options.ReadOnly, options.MinimumFormatVersion, options.DeletedFileRemoval).ShouldBe(
            (true, true, RepoFormatVersion.Unspecified, null));

        ((IFileRepo)reader).IsReadOnly.ShouldBeTrue();
        reader.LastRun.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => reader.RepositoryId).Message.ShouldBe(
            "The ID of the repository is not known until the repository has been opened. Call 'EnsureInitializedAsync' first.");

        // No directory is there, and the open says so, without waiting for it.
        (await Should.ThrowAsync<DirectoryNotFoundException>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken)))
            .Message.ShouldContain("was not found");

        owners.BaseDirectory.Exists.ShouldBeFalse();

        // Once a repository is there, the same instance opens it: a failed open is made again.
        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
        {
            await reader.EnsureInitializedAsync(TestContext.CancellationToken);
            reader.RepositoryId.ShouldBe(owner.RepositoryId);
        }

        Should.Throw<ArgumentNullException>(() => FileRepo.OpenReadOnly(null!));
    }

    [TestMethod]
    public async Task Open_OfADirectoryThatIsNotARepository_Fails_AndLeavesTheDirectoryEmpty()
    {
        var owners = new RepoOwnerTestHarness();
        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);

        (await Should.ThrowAsync<DirectoryNotFoundException>(() => reader.GetAsync(FileId.CreateSequential(), TestContext.CancellationToken).AsTask()))
            .Message.ShouldContain("is not a FulcrumFS repository");

        owners.BaseDirectory.GetChildEntries().ShouldBeEmpty();
    }

    // Beside an owner

    [TestMethod]
    public async Task Fetches_BesideAnOwnerThatHoldsTheLock_SeeWhatTheOwnerAdds_RetiresAndRemoves()
    {
        var owners = new RepoOwnerTestHarness();
        await using var owner = await FileRepoTestHarness.CreateAsync(owners);
        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);

        var fileId = CreateFile(owner);
        await owner.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData("thumb"u8.ToArray()), TestContext.CancellationToken);
        await owner.AddVariantAsync(fileId, "same", VariantPipelines.Alias(), TestContext.CancellationToken);

        // Every fetch and open, through the class and through the interface, while the owner holds the lock.
        await reader.EnsureInitializedAsync(TestContext.CancellationToken);
        owner.Owner.IsLockHeld.ShouldBeTrue();

        (await ReadTextAsync(await reader.GetAsync(fileId, TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe(MainContent(fileId));

        var group = await reader.GetGroupAsync(fileId, TestContext.CancellationToken);
        group.VariantFiles.Select(v => v.VariantId).ShouldBe(["same", "thumb"], ignoreOrder: true);

        (await ReadTextAsync(await reader.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken))
            .ShouldBe("thumb");

        await using (var stream = await reader.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
            (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));

        await using (var stream = await reader.OpenVariantAsync(fileId, "same", FileAccessPattern.Random, TestContext.CancellationToken))
            (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));

        IReadOnlyFileRepo view = reader;
        (await ReadTextAsync(await view.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("thumb");

        // What the owner adds, retires and removes afterwards is seen by the next fetch.
        var added = await AddFileAsync(owner, "added"u8.ToArray(), cancellationToken: TestContext.CancellationToken);
        (await ReadAllAsync(await reader.GetAsync(added.FileId, TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("added"u8.ToArray());

        await owner.DeleteVariantsAsync(fileId, ["thumb"], TestContext.CancellationToken);
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await reader.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken));

        var deleted = await FileRepoTestHarness.CommitDeletionAsync(owner);
        (await reader.GetAsync(deleted, TestContext.CancellationToken)).FileId.ShouldBe(deleted);

        owners.Time.Advance(TimeSpan.FromSeconds(2));
        (await owner.RunHousekeepingAsync(owners.Time.GetUtcNow(), TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await reader.GetAsync(deleted, TestContext.CancellationToken));
        owner.Owner.IsLockHeld.ShouldBeTrue();
    }

    // A stream that the instance opened goes on reading the file that it opened, whatever the owner does with the file meanwhile: on Windows the open
    // stream keeps the group where it is until it is closed, and elsewhere the group is moved out and removed under it.
    [TestMethod]
    public async Task Stream_OpenWhileTheOwnerDeletesTheFileAndARunRemovesIt_ReadsToTheEnd_AndTheFileIsGoneOnceItIsClosed()
    {
        var owners = new RepoOwnerTestHarness();
        await using var owner = await FileRepoTestHarness.CreateAsync(owners);
        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);

        byte[] content = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31))];
        var fileId = (await AddFileAsync(owner, content, cancellationToken: TestContext.CancellationToken)).FileId;

        await using (var stream = await reader.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
        {
            byte[] start = new byte[1000];
            await stream.ReadExactlyAsync(start, TestContext.CancellationToken);

            await using (var transaction = await owner.BeginTransactionAsync())
            {
                await transaction.DeleteAsync(fileId, TestContext.CancellationToken);
                await transaction.CommitWithoutDatabaseAsync(TestContext.CancellationToken);
            }

            owners.Time.Advance(TimeSpan.FromSeconds(2));
            (await owner.RunHousekeepingAsync(owners.Time.GetUtcNow(), TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

            byte[] rest = await ReadAllAsync(stream, TestContext.CancellationToken);
            ((byte[])[.. start, .. rest]).ShouldBe(content);
        }

        owners.Time.Advance(TimeSpan.FromSeconds(2));
        (await owner.RunHousekeepingAsync(owners.Time.GetUtcNow(), TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await reader.GetAsync(fileId, TestContext.CancellationToken));
        Group(owner, fileId).Exists.ShouldBeFalse();
    }

    // Format versions

    [TestMethod]
    public async Task Version1_IsRefused_WithAMessageThatSaysToUpgradeIt_AndIsReadOnceAnOwnerHasUpgradedIt()
    {
        var h = new RepoUpgradeTestHarness(RepoFormatVersion.Version1);
        var fileId = h.AddFiles(1)[0];
        string before = h.Snapshot();

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);

        var refused = await Should.ThrowAsync<NotSupportedException>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken));
        refused.Message.ShouldBe(
            $"The FulcrumFS repository at '{h.BaseDirectory.PathDisplay}' has format version 1, which a read-only instance does not read. Upgrade it " +
            "first: an instance that is not read-only, with FileRepoOptions.MinimumFormatVersion set to Version3 or Latest, upgrades it to format " +
            "version 3 in place when it opens it, which cannot be undone; FileRepo.DryRunUpgrade reports what the upgrade would do without changing " +
            "anything. To keep the repository as it is, read it with FulcrumFS 2.x.");

        await Should.ThrowAsync<NotSupportedException>(async () => await reader.GetAsync(fileId, TestContext.CancellationToken));
        await Should.ThrowAsync<NotSupportedException>(async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken));

        h.Snapshot().ShouldBe(before);
        h.Layout.LockFilePath.Exists.ShouldBeFalse();

        // The refusal is not kept: once an owner has upgraded the repository, the same instance reads it.
        (await h.UpgradeAsync()).ShouldNotBeNull();

        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
        reader.RepositoryId.ShouldBe(h.ReadInfo().RepositoryId.ShouldNotBeNull());
    }

    [TestMethod]
    public async Task Version2_IsFetchedAndOpenedAsItStands_EnumerationIsRefused_AndItHasNoId()
    {
        var h = new RepoUpgradeTestHarness(RepoFormatVersion.Version2);
        var files = h.AddFiles(2);
        var (fileId, deleted) = (files[0], files[1]);

        h.Writer.WriteVariant(fileId, "thumb", ".bin", "thumb"u8);
        h.Writer.WriteAlias(fileId, "same", sourceVariantId: null, ".jpg");
        h.DeleteFiles(deleted);

        string before = h.Snapshot();
        byte[] main = await File.ReadAllBytesAsync(DirectoryPath.GetAppBase().CombineDirectory("SampleFiles").CombineFile("sample.jpg").PathExport,
            TestContext.CancellationToken);

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);

        (await ReadAllAsync(await reader.GetAsync(fileId, TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe(main);
        (await reader.GetGroupAsync(fileId, TestContext.CancellationToken)).VariantFiles.Select(v => v.VariantId).ShouldBe(["same", "thumb"], ignoreOrder: true);
        (await ReadTextAsync(await reader.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe("thumb");

        await using (var stream = await reader.OpenVariantAsync(fileId, "same", FileAccessPattern.Sequential, TestContext.CancellationToken))
            (await ReadAllAsync(stream, TestContext.CancellationToken)).ShouldBe(main);

        // A deletion of format version 2 is in its cleanup directory, and its group stays until it is removed: the file is still fetched.
        (await reader.GetAsync(deleted, TestContext.CancellationToken)).FileId.ShouldBe(deleted);

        var refused = await Should.ThrowAsync<NotSupportedException>(
            async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken));

        refused.Message.ShouldBe(
            $"The FulcrumFS repository at '{h.BaseDirectory.PathDisplay}' has format version 2: a read-only instance fetches and opens its files, " +
            "and does not enumerate them, because that format keeps what the flags of an enumeration say in its cleanup directory. Enumerate it " +
            "once it has been upgraded to format version 3.");

        Should.Throw<InvalidOperationException>(() => reader.RepositoryId).Message.ShouldBe(
            $"The FulcrumFS repository at '{h.BaseDirectory.PathDisplay}' had format version 2 when this read-only instance opened it, and a " +
            "repository of that format version has no ID: it is given one when it is upgraded. Once it has been upgraded, call " +
            "'EnsureInitializedAsync', which reads the repository again.");

        h.Snapshot().ShouldBe(before);
        h.Layout.LockFilePath.Exists.ShouldBeFalse();
        h.ShouldOpenWithTheEarlierFormat();
    }

    // An instance that lives across the upgrade, as a service that serves the files does: its fetches go on, and it knows the ID that the upgrade
    // gave the repository once it is asked to open again.
    [TestMethod]
    public async Task Version2_OpenedBeforeItsUpgrade_GoesOnFetching_AndKnowsTheIdOnceItIsAskedToOpenAgain()
    {
        var h = new RepoUpgradeTestHarness(RepoFormatVersion.Version2);
        var fileId = h.AddFiles(1)[0];

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);
        await reader.EnsureInitializedAsync(TestContext.CancellationToken);

        (await h.UpgradeAsync()).ShouldNotBeNull();

        // A fetch reads the info file only until one open has succeeded.
        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
        Should.Throw<InvalidOperationException>(() => reader.RepositoryId).Message.ShouldContain("had format version 2 when this read-only instance");

        await reader.EnsureInitializedAsync(TestContext.CancellationToken);

        reader.RepositoryId.ShouldBe(h.ReadInfo().RepositoryId.ShouldNotBeNull());
        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
    }

    // The instance makes no health checks. With its repository gone, every group reads as not found: the fetch says that the repository is gone,
    // and not that the file is.
    [TestMethod]
    public async Task Fetch_OnceTheRepositoryHasGone_FailsForTheRepository_NotForTheFile_AndReadsAgainOnceItIsBack()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
            fileId = CreateFile(owner);

        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);

        // A file that is not there, in a repository that is.
        await Should.ThrowAsync<RepoFileNotFoundException>(async () => await reader.GetAsync(FileId.CreateSequential(), TestContext.CancellationToken));

        string away = owners.BaseDirectory.ParentDirectory!.CombineDirectory(owners.BaseDirectory.Name + "-away").PathExport;
        Directory.Move(owners.BaseDirectory.PathExport, away);

        try
        {
            var gone = await Should.ThrowAsync<DirectoryNotFoundException>(async () => await reader.GetAsync(fileId, TestContext.CancellationToken));
            gone.Message.ShouldContain("is no longer there");
            gone.InnerException.ShouldBeOfType<RepoFileNotFoundException>();

            await Should.ThrowAsync<DirectoryNotFoundException>(
                async () => await reader.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken));

            // The open was forgotten, so the next operation opens again, and fails as an open of a directory that holds no repository does.
            Should.Throw<InvalidOperationException>(() => reader.RepositoryId);
            await Should.ThrowAsync<DirectoryNotFoundException>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken));
        }
        finally
        {
            Directory.Move(away, owners.BaseDirectory.PathExport);
        }

        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
    }

    [TestMethod]
    public async Task UpgradingFlag_TheFilesAreFetchedAndOpened_AndEnumerationIsRefused_UntilTheUpgradeIsDone()
    {
        var h = new RepoUpgradeTestHarness(RepoFormatVersion.Version2);
        var fileId = h.AddFiles(1)[0];

        h.ReadInfo().StartUpgrade().Write(h.BaseDirectory);
        string before = h.Snapshot();

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);

        (await reader.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);

        await using (var stream = await reader.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken))
            stream.Length.ShouldBeGreaterThan(0);

        reader.RepositoryId.ShouldBe(h.ReadInfo().RepositoryId.ShouldNotBeNull());

        (await Should.ThrowAsync<NotSupportedException>(async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken)))
            .Message.ShouldBe(
                $"The FulcrumFS repository at '{h.BaseDirectory.PathDisplay}' is being upgraded to format version 3: a read-only instance fetches and " +
                "opens its files meanwhile, and does not enumerate them until the upgrade is done. The instance that owns the repository finishes the " +
                "upgrade when it opens it.");

        h.Snapshot().ShouldBe(before);

        // An owner carries the upgrade on, and the same instance enumerates then: each enumeration reads the info file again.
        await h.UpgradeAsync();

        (await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken)).Keys.ShouldBe([fileId.Guid]);
    }

    [TestMethod]
    public async Task NewerFormat_IsReadIfItsReadCompatVersionAllows_WithoutEnumeration_AndRefusedIfNot()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
            fileId = CreateFile(owner);

        string infoFile = owners.Layout.InfoFilePath.PathExport;
        await File.WriteAllTextAsync(infoFile, "version=4\nread-compat-version=3\nclean-compat-version=4\n", TestContext.CancellationToken);

        await using (var reader = FileRepo.OpenReadOnly(owners.BaseDirectory))
        {
            (await ReadTextAsync(await reader.GetAsync(fileId, TestContext.CancellationToken), TestContext.CancellationToken)).ShouldBe(MainContent(fileId));
            Should.Throw<InvalidOperationException>(() => reader.RepositoryId).Message.ShouldContain("had format version 4");

            (await Should.ThrowAsync<NotSupportedException>(
                async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken))).Message.ShouldContain(
                    "has format version 4, which is newer than this version of FulcrumFS supports (3)");
        }

        await File.WriteAllTextAsync(infoFile, "version=4\nread-compat-version=4\n", TestContext.CancellationToken);

        await using (var reader = FileRepo.OpenReadOnly(owners.BaseDirectory))
        {
            (await Should.ThrowAsync<NotSupportedException>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken))).Message.ShouldBe(
                $"The FulcrumFS repository at '{owners.BaseDirectory.PathDisplay}' has format version 4, whose files only a library that supports " +
                "format version 4 reads. This version of FulcrumFS supports format version 3.");
        }
    }

    // Writes

    [TestMethod]
    public async Task EveryWrite_IsRefused_ThroughItsTask_BeforeTheTokenAndTheDisposeAreLookedAt()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
        {
            fileId = CreateFile(owner);
            await owner.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(), TestContext.CancellationToken);
        }

        string before = TreeSnapshot(owners.BaseDirectory);
        var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        await reader.EnsureInitializedAsync(TestContext.CancellationToken);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        foreach (bool disposed in new[] { false, true })
        {
            if (disposed)
                await reader.DisposeAsync();

            var writes = Writes(reader, fileId, cancelled.Token);

            foreach (var (member, write) in writes)
            {
                // Called without an await, and each member itself outside any asynchronous method: nothing is thrown before the task is.
                var task = write();
                var refusal = await Should.ThrowAsync<InvalidOperationException>(task, member);

                refusal.Message.ShouldBe(
                    $"'{member}' is not allowed because the FulcrumFS repository at '{owners.BaseDirectory.PathDisplay}' was opened read-only: a " +
                    "read-only instance fetches, opens and enumerates files, and does nothing else.");
            }
        }

        reader.LastRun.ShouldBeNull();
        TreeSnapshot(owners.BaseDirectory).ShouldBe(before);
    }

    [TestMethod]
    public async Task GetOrAddVariant_IsRefused_EvenWhereEveryVariantExists()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
        {
            fileId = CreateFile(owner);
            await owner.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(), TestContext.CancellationToken);
        }

        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        var listings = OnListed(reader);

        await Should.ThrowAsync<InvalidOperationException>(
            async () => await reader.GetOrAddVariantAsync(fileId, "thumb", VariantPipelines.RealData(), TestContext.CancellationToken));

        // Refused before the group was read.
        listings.Value.ShouldBe(0);
    }

    // Nothing created, changed or locked

    [TestMethod]
    public async Task ReadOnlyInstance_CreatesChangesAndLocksNothing_AndAnOwnerOpensAndRunsBesideIt()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId, deleted;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
        {
            fileId = CreateFile(owner);
            await owner.AddVariantAsync(fileId, "thumb", VariantPipelines.RealData(), TestContext.CancellationToken);

            var journal = RepoHousekeepingTestHarness.Over(owners, owner.Owner);
            await journal.LostAsync(adds: 1);
            deleted = await FileRepoTestHarness.CommitDeletionAsync(owner);
            (await owner.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
            await FileRepoTestHarness.CommitDeletionAsync(owner);
        }

        // What an owner has in its working directory is its own: a read-only instance clears nothing.
        owners.Layout.TempDirectory.Create();
        File.WriteAllText(owners.Layout.TempDirectory.CombineFile("work.tmp", PathOptions.None).PathExport, "work");

        string before = TreeSnapshot(owners.BaseDirectory);
        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);

        // Every read, an open stream that is kept, the enumeration and the refusals.
        await reader.EnsureInitializedAsync(TestContext.CancellationToken);
        await reader.GetGroupAsync(fileId, TestContext.CancellationToken);
        await reader.GetVariantAsync(fileId, "thumb", TestContext.CancellationToken);
        await using var kept = await reader.OpenAsync(deleted, FileAccessPattern.Sequential, TestContext.CancellationToken);

        var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken);
        entries[deleted.Guid].IsPendingDeletion.ShouldBeTrue();

        await Should.ThrowAsync<InvalidOperationException>(() => reader.EnsureCreatedAsync(TestContext.CancellationToken));
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.BeginTransactionAsync());

        TreeSnapshot(owners.BaseDirectory).ShouldBe(before);

        // No lock is held: an owner takes the lock, adds, and runs housekeeping beside the reader.
        await using var other = await FileRepoTestHarness.CreateAsync(owners);
        other.Owner.IsLockHeld.ShouldBeTrue();

        var added = await AddFileAsync(other, "added"u8.ToArray(), cancellationToken: TestContext.CancellationToken);
        (await other.RunHousekeepingAsync(TestContext.CancellationToken)).Outcome.ShouldBe(FileRepoRunOutcome.Completed);

        (await reader.GetAsync(added.FileId, TestContext.CancellationToken)).FileId.ShouldBe(added.FileId);
    }

    // Dispose

    [TestMethod]
    public async Task Dispose_ReadsThrowObjectDisposed_WritesGoOnRefusing_AndAStreamThatItOpenedStaysReadable()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
            fileId = CreateFile(owner);

        var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        await using var stream = await reader.OpenAsync(fileId, FileAccessPattern.Sequential, TestContext.CancellationToken);

        reader.Dispose();
        await reader.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(async () => await reader.GetAsync(fileId, TestContext.CancellationToken));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await reader.OpenVariantAsync(fileId, "thumb", FileAccessPattern.Sequential, TestContext.CancellationToken));
        await Should.ThrowAsync<ObjectDisposedException>(() => reader.EnsureInitializedAsync(TestContext.CancellationToken));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken));

        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.BeginTransactionAsync());
        await Should.ThrowAsync<InvalidOperationException>(() => reader.RunHousekeepingAsync(TestContext.CancellationToken));

        (await ReadTextAsync(stream, TestContext.CancellationToken)).ShouldBe(MainContent(fileId));

        // What the instance knew from its open stays known.
        reader.RepositoryId.ShouldNotBe(Guid.Empty);
    }

    // Events

    [TestMethod]
    public async Task CorruptionThatAFetchFinds_IsRaisedByTheFetch_WhoseHandlerExceptionComesOut_OrIsDroppedWhenTheFetchFails()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
        {
            fileId = CreateFile(owner);
            var pipeline = VariantPipelines.RealData("a"u8.ToArray()).WithVariant("b", VariantPipelines.Alias());
            await owner.AddVariantAsync(fileId, "a", pipeline, TestContext.CancellationToken);
            Entry(owner, fileId, "a.txt").Delete();
        }

        await using var reader = FileRepo.OpenReadOnly(owners.BaseDirectory);
        var raised = TrackCorruption(reader);
        var thrown = new InvalidOperationException("The handler failed.");

        // A fetch that succeeds raises what it found, and nothing else.
        var group = await reader.GetGroupAsync(fileId, TestContext.CancellationToken);
        group.DanglingAliases.ShouldHaveSingleItem().VariantId.ShouldBe("b");

        var (sender, info) = raised.ShouldHaveSingleItem();
        sender.ShouldBeSameAs(reader);
        (info.Kind, info.FileId, info.VariantId).ShouldBe((RepoCorruptionKind.DanglingAlias, fileId, "b"));

        // A handler's exception comes out of a fetch that succeeded.
        reader.CorruptionDetected += (_, _) => throw thrown;
        (await Should.ThrowAsync<InvalidOperationException>(async () => await reader.GetGroupAsync(fileId, TestContext.CancellationToken))).ShouldBeSameAs(thrown);

        // A fetch that fails throws its own exception, and drops the handler's: a read-only instance has no run to list it in.
        await Should.ThrowAsync<DanglingAliasException>(async () => await reader.GetVariantAsync(fileId, "b", TestContext.CancellationToken));
        raised.Count.ShouldBe(3);
    }

    // The writes of the instance, each through the member that the refusal names, the interface's among them.
    private static List<(string Member, Func<Task> Write)> Writes(FileRepo reader, FileId fileId, CancellationToken token)
    {
        IFileRepo view = reader;
        var pipeline = VariantPipelines.RealData();

        return [
            ("EnsureCreatedAsync", () => reader.EnsureCreatedAsync(token)),
            ("BeginTransactionAsync", () => reader.BeginTransactionAsync().AsTask()),
            ("BeginTransactionAsync", () => view.BeginTransactionAsync().AsTask()),
            ("AddVariantAsync", () => Await(reader.AddVariantAsync(fileId, "new", pipeline, token))),
            ("AddVariantAsync", () => Await(reader.AddVariantAsync(fileId, "new", "thumb", pipeline, token))),
            ("AddVariantAsync", () => Await(view.AddVariantAsync(fileId, "new", pipeline, token))),
            ("TryAddVariantAsync", () => Await(reader.TryAddVariantAsync(fileId, "new", pipeline, token))),
            ("TryAddVariantAsync", () => Await(view.TryAddVariantAsync(fileId, "new", "thumb", pipeline, token))),
            ("GetOrAddVariantAsync", () => Await(reader.GetOrAddVariantAsync(fileId, "thumb", pipeline, token))),
            ("GetOrAddVariantAsync", () => Await(view.GetOrAddVariantAsync(fileId, "thumb", null, pipeline, token))),
            ("ReplaceVariantAsync", () => Await(reader.ReplaceVariantAsync(fileId, "thumb", pipeline, token))),
            ("ReplaceVariantAsync", () => Await(view.ReplaceVariantAsync(fileId, "thumb", "new", pipeline, token))),
            ("DeleteVariantsAsync", () => reader.DeleteVariantsAsync(fileId, ["thumb"], token).AsTask()),
            ("DeleteVariantsAsync", () => view.DeleteVariantsAsync(fileId, ["thumb"], token).AsTask()),
            ("RunHousekeepingAsync", () => reader.RunHousekeepingAsync(token)),
            ("RunHousekeepingAsync", () => reader.RunHousekeepingAsync(DateTimeOffset.UtcNow, token)),
        ];
    }

    // Awaits a task that the caller has made already, so that the member that made it ran outside this asynchronous method.
    private static async Task Await<T>(TaskWithProgress<T> task) => await task;

    // Every file and directory under a directory: its path, and for a file its length, its last write time and a hash of its content.
    private static string TreeSnapshot(IAbsoluteDirectoryPath directory)
    {
        var lines = Directory.EnumerateFileSystemEntries(directory.PathExport, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(directory.PathExport, p) + (File.Exists(p) ? ":" + Describe(p) : "/"))
            .Order(StringComparer.Ordinal);

        return string.Join("\n", lines);

        static string Describe(string file)
        {
            var info = new FileInfo(file);
            byte[] content = File.ReadAllBytes(file);

            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}:{Convert.ToHexString(SHA256.HashData(content))}";
        }
    }
}
