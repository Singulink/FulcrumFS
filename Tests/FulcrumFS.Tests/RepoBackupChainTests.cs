namespace FulcrumFS;

// The refusal of a directory whose info file marks it as a backup chain (the plan's section 4 and 10.7): by an open with full access, before the lock
// file is opened and again under the lock, by a read-only open and by the dry run of an upgrade, with nothing created or changed in the chain. The entry point
// that opens one is in FileRepoBackupOpenChainReadOnlyTests.
[PrefixTestClass]
public sealed class RepoBackupChainTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow("")]
    [DataRow("backup-policy=true\n")]
    [DataRow("upgrading=true\n")]
    [DataRow("detaching=true\n")]
    public async Task Open_IsRefusedBeforeTheLockFileIsOpened_AndChangesNothing(string otherFlags)
    {
        var h = CreateChain();
        await File.AppendAllTextAsync(h.Layout.InfoFilePath.PathExport, otherFlags, TestContext.CancellationToken);

        string before = RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory);

        foreach (bool create in new[] { false, true })
        {
            foreach (bool allowUpgrade in new[] { false, true })
            {
                await using var owner = h.NewOwner(allowUpgrade: allowUpgrade);
                var steps = new List<RepoOwnerStep>();
                owner.StepHook = steps.Add;

                await ShouldBeRefusedAsync(h, () => owner.OpenAsync(create, TestContext.CancellationToken));

                // Refused at once, by the one take that the open made.
                steps.ShouldBe([RepoOwnerStep.TakeStarted]);
                owner.IsLockHeld.ShouldBeFalse();

                // So is an operation that takes the lock itself.
                await ShouldBeRefusedAsync(h, async () => await owner.EnsureLockAsync(TestContext.CancellationToken));

                steps.ShouldNotContain(RepoOwnerStep.LockOpened);
            }
        }

        // The snapshot has every file, so there is no lock file and no session file, and the directories that a chain lacks were not restored.
        RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory).ShouldBe(before);
    }

    [TestMethod]
    public async Task FileRepo_IsRefused_ByEveryWayToOpenIt_AndChangesNothing()
    {
        var h = CreateChain();
        string before = RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory);

        await using (var repo = FileRepoTestHarness.NewRepo(h))
        {
            await ShouldBeRefusedAsync(h, () => repo.EnsureCreatedAsync(TestContext.CancellationToken));
            await ShouldBeRefusedAsync(h, () => repo.EnsureInitializedAsync(TestContext.CancellationToken));
        }

        RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory).ShouldBe(before);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Open_DirectoryThatIsMarkedOnceTheLockFileIsOpen_IsRefusedUnderTheLock_AndNothingElseIsCreated(bool create, bool allowUpgrade)
    {
        var h = CreateChain();
        Mark(h, false);

        await using var owner = h.NewOwner(allowUpgrade: allowUpgrade);

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockOpened)
                Mark(h, true);
        };

        await ShouldBeRefusedAsync(h, () => owner.OpenAsync(create, TestContext.CancellationToken));
        owner.IsLockHeld.ShouldBeFalse();

        h.BaseDirectory.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(
            [FileRepoPaths.FilesDirectoryName, FileRepoPaths.InfoFileName, FileRepoPaths.RepoLockFileName]);
    }

    // A chain.info says the same as the mark, and is looked for again before an info file is created or read under the lock.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Open_DirectoryThatGetsAChainInfoOnceTheLockFileIsOpen_IsRefusedUnderTheLock_AndNothingElseIsCreated(bool create, bool isEmpty)
    {
        var h = new RepoOwnerTestHarness();

        if (!isEmpty)
            InfoFile.CreateNew(h.Time.UtcNow.UtcDateTime).Write(h.BaseDirectory);

        await using var owner = h.NewOwner();

        owner.StepHook = step =>
        {
            if (step is RepoOwnerStep.LockOpened)
                File.WriteAllText(h.BaseDirectory.CombineFile("chain.info").PathExport, string.Empty);
        };

        var ex = await Should.ThrowAsync<NotSupportedException>(() => owner.OpenAsync(create, TestContext.CancellationToken));
        ex.Message.ShouldContain("holds a 'chain.info'");
        ex.Message.ShouldContain("FileRepoBackup.OpenChainReadOnly");

        h.BaseDirectory.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe(
            isEmpty ? ["chain.info", FileRepoPaths.RepoLockFileName] : ["chain.info", FileRepoPaths.InfoFileName, FileRepoPaths.RepoLockFileName]);
    }

    [TestMethod]
    public async Task ReadOnlyOpen_IsRefused_WhateverOperationMakesIt_AndChangesNothing()
    {
        var h = CreateChain(out var fileId);
        string before = RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory);

        await using (var reader = FileRepo.OpenReadOnly(h.BaseDirectory))
        {
            await ShouldBeRefusedAsync(h, () => reader.EnsureInitializedAsync(TestContext.CancellationToken));

            // The file is there, and is not served.
            await ShouldBeRefusedAsync(h, async () => await reader.GetAsync(fileId, TestContext.CancellationToken));

            await ShouldBeRefusedAsync(h, async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken));
        }

        RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory).ShouldBe(before);
    }

    [TestMethod]
    public async Task ReadOnlyInstance_ThatIsOpenWhenTheDirectoryIsMarked_RefusesTheNextReadingOfTheInfoFile()
    {
        var h = new RepoOwnerTestHarness();
        await h.CreateRepositoryAsync();

        await using var reader = FileRepo.OpenReadOnly(h.BaseDirectory);
        await reader.EnsureInitializedAsync(TestContext.CancellationToken);

        Mark(h, true);

        await ShouldBeRefusedAsync(h, async () => await FileRepoEnumerateTestHarness.EnumerateAsync(reader, TestContext.CancellationToken));

        await ShouldBeRefusedAsync(h, () => reader.EnsureInitializedAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public void DryRunUpgrade_IsRefused_AndChangesNothing()
    {
        var h = CreateChain();
        string before = RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory);

        ShouldNameTheEntryPoint(h, Should.Throw<NotSupportedException>(() => FileRepo.DryRunUpgrade(h.BaseDirectory)));
        RepoOwnerTestHarness.TreeSnapshot(h.BaseDirectory).ShouldBe(before);
    }

    private static RepoOwnerTestHarness CreateChain() => CreateChain(out _);

    // What a chain has in common with a repository: the info file, with the mark, and the files directory, which holds one file.
    private static RepoOwnerTestHarness CreateChain(out FileId fileId)
    {
        var h = new RepoOwnerTestHarness();
        fileId = FileId.CreateSequential();

        InfoFile.CreateNew(h.Time.UtcNow.UtcDateTime).WithBackupChain(true).Write(h.BaseDirectory);
        RepoOwnerTestHarness.CreateGroup(h.Layout, fileId.Guid);

        return h;
    }

    private static void Mark(RepoOwnerTestHarness h, bool isBackupChain)
    {
        InfoFile.Read(h.BaseDirectory).File!.WithBackupChain(isBackupChain).Write(h.BaseDirectory);
    }

    private static async Task ShouldBeRefusedAsync(RepoOwnerTestHarness h, Func<Task> open)
    {
        ShouldNameTheEntryPoint(h, await Should.ThrowAsync<NotSupportedException>(open));
    }

    private static void ShouldNameTheEntryPoint(RepoOwnerTestHarness h, NotSupportedException ex)
    {
        ex.Message.ShouldBe(
            $"The directory '{h.BaseDirectory.PathDisplay}' is a backup chain of a FulcrumFS repository and cannot be opened as a repository: it still " +
            "holds files that the repository has deleted. To read it, open it with FileRepoBackup.OpenChainReadOnly.");
    }
}
