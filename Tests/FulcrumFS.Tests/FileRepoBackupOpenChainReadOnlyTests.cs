using FulcrumFS.Backup;

namespace FulcrumFS;

// The entry point that opens a backup chain read-only (the plan's 10.7; see FileRepoBackup.OpenChainReadOnly), over chains that the file-system target wrote.
// That every other way to open a directory refuses a chain is in RepoBackupChainTests, and once more here for a chain that a target wrote.
[PrefixTestClass]
public sealed class FileRepoBackupOpenChainReadOnlyTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(BackupChecksum.None)]
    [DataRow(BackupChecksum.Crc32C)]
    public async Task Open_ReadsWhatTheChainHolds_AsARepository_AndChangesNothing(BackupChecksum checksum)
    {
        await using var chain = new FileSystemBackupTestChain(checksum);
        var (live, unresolved) = (FileId.CreateSecure(), FileId.CreateSecure());

        // The repository has deleted the file of the second manifest, and the chain keeps it for its retention. Nothing in the group says so.
        var deleted = FileId.CreateSecure();

        await using (var writer = await chain.CreateAsync())
        {
            await FileSystemBackupTestChain.PutAsync(
                writer, (MainKey(live), "live"), (VariantKey(live), "thumb"), (MainKey(deleted), "deleted"), (MainKey(unresolved), "unresolved"),
                (BackupChainLayout.GetIndeterminateKey(unresolved.Guid), string.Empty));

            // One whose file the chain does not have, as a run that is being applied can leave it for a moment.
            await FileSystemBackupTestChain.PutAsync(writer, (BackupChainLayout.GetIndeterminateKey(FileId.CreateSecure().Guid), string.Empty));
        }

        string before = RepoOwnerTestHarness.TreeSnapshot(chain.Host.Directory);

        await using (var repo = await OpenAsync(chain))
        {
            repo.IsReadOnly.ShouldBeTrue();
            repo.BaseDirectory.ShouldBe(chain.Directory);

            (await FileRepoFetchTestHarness.ReadTextAsync(await repo.GetAsync(live, Token), Token)).ShouldBe("live");
            (await FileRepoFetchTestHarness.ReadTextAsync(await repo.GetVariantAsync(live, "thumb", Token), Token)).ShouldBe("thumb");
            (await FileRepoFetchTestHarness.ReadTextAsync(await repo.GetAsync(deleted, Token), Token)).ShouldBe("deleted");
            (await repo.GetGroupAsync(live, Token)).VariantFiles.Count.ShouldBe(1);
            repo.RepositoryId.ShouldBe(chain.Address.RepositoryId);

            await Should.ThrowAsync<RepoFileNotFoundException>(async () => await repo.GetAsync(FileId.CreateSecure(), Token));

            var entries = await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token);
            entries.Keys.ShouldBe([live.Guid, deleted.Guid, unresolved.Guid], ignoreOrder: true);
            entries.Values.ShouldAllBe(e => !e.IsPendingDeletion);
            entries.Values.Where(e => e.IsIndeterminate).ShouldHaveSingleItem().FileId.ShouldBe(unresolved);

            await Should.ThrowAsync<InvalidOperationException>(async () => await repo.BeginTransactionAsync());
        }

        RepoOwnerTestHarness.TreeSnapshot(chain.Host.Directory).ShouldBe(before);
    }

    [TestMethod]
    public async Task Open_ChainThatIsClosed_AndOneOfDeletedFilesOnly_Opens()
    {
        await using var chain = new FileSystemBackupTestChain();
        var deleted = FileId.CreateSecure();

        await CreateAsync(chain, NewInfo(chain, BackupTargetContent.DeletedFilesOnly) with { Closing = new BackupChainClosing(null, null) }, deleted);
        await using var repo = await OpenAsync(chain);

        (await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token)).Keys.ShouldBe([deleted.Guid]);
    }

    // It takes no lock: a writer holds the chain before it, and another opens it afterwards. What is settled shows in the next enumeration.
    [TestMethod]
    public async Task Open_WhileAWriterHoldsTheChain_ReadsIt_AndDoesNotHoldItUp()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();
        string marker = BackupChainLayout.GetIndeterminateKey(file.Guid);
        await using var writer = await chain.CreateAsync();

        await FileSystemBackupTestChain.PutAsync(writer, (MainKey(file), "text"), (marker, string.Empty));
        await using var repo = await OpenAsync(chain);
        (await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token))[file.Guid].IsIndeterminate.ShouldBeTrue();

        (await writer.DeleteAsync([marker], Token)).ShouldBeEmpty();
        await writer.FlushAsync(Token);
        (await FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token))[file.Guid].IsIndeterminate.ShouldBeFalse();

        await writer.DisposeAsync();
        await (await chain.OpenWriterAsync()).DisposeAsync();
    }

    [TestMethod]
    public async Task Open_ChainThatIsBeingDeleted_IsRefused()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();
        var info = NewInfo(chain) with { Closing = new BackupChainClosing(null, null), IsBeingDeleted = true };

        await CreateAsync(chain, info, file);
        await ShouldBeRefusedAsync<InvalidOperationException>(chain, file, "is being deleted");
    }

    // One whose deletion begins after the open: the next enumeration and the next open say so.
    [TestMethod]
    public async Task Enumerate_ChainThatIsMarkedForDeletionAfterTheOpen_IsRefused()
    {
        await using var chain = new FileSystemBackupTestChain();
        await CreateAsync(chain, NewInfo(chain), FileId.CreateSecure());

        await using var repo = await OpenAsync(chain);
        await repo.EnsureInitializedAsync(Token);

        byte[] deleting = (NewInfo(chain) with { Closing = new BackupChainClosing(null, null), IsBeingDeleted = true }).GetContent(Guid.NewGuid());
        await File.WriteAllBytesAsync(chain.GetFile(BackupChainLayout.ChainInfoFileKey).PathExport, deleting, Token);

        await Should.ThrowAsync<InvalidOperationException>(() => FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token));
        await Should.ThrowAsync<InvalidOperationException>(() => repo.EnsureInitializedAsync(Token));
    }

    [TestMethod]
    public async Task Open_OrdinaryRepository_IsRefused_AndNamesTheOtherEntryPoint()
    {
        await using var chain = new FileSystemBackupTestChain();
        var layout = new RepoLayout(chain.Directory);
        var file = FileId.CreateSecure();

        chain.Directory.Create();
        InfoFile.CreateNew(DateTime.UtcNow).Write(chain.Directory);
        RepoOwnerTestHarness.CreateGroup(layout, file.Guid);

        await ShouldBeRefusedAsync<InvalidOperationException>(chain, file, "FileRepo.OpenReadOnly");
    }

    // With everything else that a chain has, it is a damaged chain and not a repository, which the other entry point says as well.
    [TestMethod]
    public async Task Open_ChainWithoutTheMark_IsRefused()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();

        await CreateAsync(chain, NewInfo(chain), file);
        InfoFile.Read(chain.Directory).File!.WithBackupChain(false).Write(chain.Directory);

        await ShouldBeRefusedAsync<InvalidDataException>(chain, file, "does not mark");

        await using var reader = FileRepo.OpenReadOnly(chain.Directory);
        (await Should.ThrowAsync<NotSupportedException>(async () => await reader.GetAsync(file, Token))).Message.ShouldContain("holds a 'chain.info'");
    }

    // Even if its files could be read, as those of a repository are then: nothing says whether it is a chain.
    [TestMethod]
    public async Task Open_ChainOfANewerFormat_IsRefused()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();

        await CreateAsync(chain, NewInfo(chain), file);
        await File.WriteAllTextAsync(chain.GetFile(BackupChainLayout.InfoFileKey).PathExport, "version=4\nread-compat-version=3\nclean-compat-version=4\n", Token);

        await ShouldBeRefusedAsync<NotSupportedException>(chain, file, "format version 4");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_ChainThatIsNotThere_OrHasNoChainInfo_IsNotFound_AndCreatesNothing(bool isHalfCreated)
    {
        await using var chain = new FileSystemBackupTestChain();

        if (isHalfCreated)
            await (await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing)).DisposeAsync();

        await ShouldBeRefusedAsync<DirectoryNotFoundException>(chain, FileId.CreateSecure(), "There is no backup chain");
    }

    [TestMethod]
    public async Task Open_ChainWhoseFilesDirectoryIsGone_IsNotFound_BeforeAndAfterTheOpen()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();
        await CreateAsync(chain, NewInfo(chain), file);

        await using var repo = await OpenAsync(chain);
        await repo.EnsureInitializedAsync(Token);
        Directory.Delete(repo.FilesDirectory.PathExport, recursive: true);

        // Not that the file does not exist.
        (await Should.ThrowAsync<DirectoryNotFoundException>(async () => await repo.GetAsync(file, Token))).Message.ShouldContain("backup chain");
        await ShouldBeRefusedAsync<DirectoryNotFoundException>(chain, file, "files directory");
    }

    [TestMethod]
    public async Task Open_OnATargetThatIsNotThere_SaysSo()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();
        await CreateAsync(chain, NewInfo(chain), file);
        await using var repo = await OpenAsync(chain);

        Directory.Delete(chain.Host.Directory.PathExport, recursive: true);

        (await Should.ThrowAsync<BackupTargetException>(async () => await repo.GetAsync(file, Token))).Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
        Directory.CreateDirectory(chain.Host.Directory.PathExport);
    }

    [TestMethod]
    public async Task Open_ChainWhoseChainInfoCannotBeRead_IsRefused()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();
        await CreateAsync(chain, NewInfo(chain), file);
        string path = chain.GetFile(BackupChainLayout.ChainInfoFileKey).PathExport;
        string text = await File.ReadAllTextAsync(path, Token);

        await File.WriteAllTextAsync(path, text[..^10], Token);
        await ShouldBeRefusedAsync<InvalidDataException>(chain, file, chain.Address.ToString());

        string other = text.Replace(chain.Address.ChainId.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
        await File.WriteAllBytesAsync(path, BackupTestSupport.WithChecksum(other), Token);
        await ShouldBeRefusedAsync<InvalidDataException>(chain, file, "another chain");

        await File.WriteAllTextAsync(path, text.Replace("version=1\n", "version=2\n", StringComparison.Ordinal), Token);
        await ShouldBeRefusedAsync<NotSupportedException>(chain, file, chain.Address.ToString());
    }

    [TestMethod]
    public async Task EveryOtherWayToOpen_RefusesTheChainOfATarget_AndChangesNothing()
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = FileId.CreateSecure();
        await CreateAsync(chain, NewInfo(chain), file);
        string before = RepoOwnerTestHarness.TreeSnapshot(chain.Host.Directory);

        await using (var reader = FileRepo.OpenReadOnly(chain.Directory))
            (await Should.ThrowAsync<NotSupportedException>(async () => await reader.GetAsync(file, Token))).Message.ShouldContain("OpenChainReadOnly");

        await using (var owner = new FileRepo(chain.Directory, RepoFormatVersion.Latest, DeletedFileRemoval.After(TimeSpan.FromDays(1))))
            (await Should.ThrowAsync<NotSupportedException>(() => owner.EnsureCreatedAsync(Token))).Message.ShouldContain("OpenChainReadOnly");

        Should.Throw<NotSupportedException>(() => FileRepo.DryRunUpgrade(chain.Directory)).Message.ShouldContain("OpenChainReadOnly");
        RepoOwnerTestHarness.TreeSnapshot(chain.Host.Directory).ShouldBe(before);
    }

    [TestMethod]
    public async Task Open_RefusesMissingArguments_AndReadsNothing()
    {
        await using var chain = new FileSystemBackupTestChain();
        var target = (FileSystemBackupTarget)chain.Target;
        var info = new BackupChainInfo(NewInfo(chain));

        Should.Throw<ArgumentNullException>(() => FileRepoBackup.OpenChainReadOnly(null!, info)).ParamName.ShouldBe("target");
        Should.Throw<ArgumentNullException>(() => FileRepoBackup.OpenChainReadOnly(target, null!)).ParamName.ShouldBe("chain");

        // There is no such chain, which the first operation finds.
        await using var repo = FileRepoBackup.OpenChainReadOnly(target, info);
        Should.Throw<InvalidOperationException>(() => repo.RepositoryId);
    }

    private static string MainKey(FileId file) => $"{BackupChainLayout.GetGroupKey(file.Guid)}/{FileRepoPaths.MainFileName}.txt";

    private static string VariantKey(FileId file) => $"{BackupChainLayout.GetGroupKey(file.Guid)}/thumb.txt";

    private static BackupChainInfoFile NewInfo(FileSystemBackupTestChain chain, BackupTargetContent content = BackupTargetContent.AllFiles)
    {
        return new(chain.Address.ChainId, chain.Address.RepositoryId, content, new BackupPolicy(TimeSpan.FromDays(90), "target"));
    }

    // The chain with one file in it.
    private static async Task CreateAsync(FileSystemBackupTestChain chain, BackupChainInfoFile info, FileId file)
    {
        await using var writer = await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing);
        var content = BackupContent.FromBytes(info.GetContent(Guid.NewGuid()));

        await FileSystemBackupTestChain.PutAsync(writer, (MainKey(file), "text"));
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, content, BackupCondition.MustNotExist, default);
    }

    // As an application opens it: with what the listing gave.
    private async Task<FileRepo> OpenAsync(FileSystemBackupTestChain chain)
    {
        await foreach (var info in FileRepoBackup.ListChainsAsync(chain.Target, chain.Address.RepositoryId, Token))
            return FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)chain.Target, info);

        throw new ShouldAssertException("The chain is not listed.");
    }

    // By every operation that opens it, with nothing created or changed.
    private async Task ShouldBeRefusedAsync<TException>(FileSystemBackupTestChain chain, FileId file, string message)
        where TException : Exception
    {
        string before = RepoOwnerTestHarness.TreeSnapshot(chain.Host.Directory);

        await using (var repo = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)chain.Target, new BackupChainInfo(NewInfo(chain))))
        {
            (await Should.ThrowAsync<TException>(() => repo.EnsureInitializedAsync(Token))).Message.ShouldContain(message);
            (await Should.ThrowAsync<TException>(async () => await repo.GetAsync(file, Token))).Message.ShouldContain(message);
            (await Should.ThrowAsync<TException>(() => FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token))).Message.ShouldContain(message);
        }

        RepoOwnerTestHarness.TreeSnapshot(chain.Host.Directory).ShouldBe(before);
    }
}
