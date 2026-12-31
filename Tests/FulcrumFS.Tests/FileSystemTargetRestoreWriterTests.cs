using FulcrumFS.Backup;

namespace FulcrumFS;

// Restores from a target in a directory.
[PrefixTestClass]
public sealed class FileSystemTargetRestoreWriterTests : RestoreWriterTests
{
    [TestMethod]
    public Task Restore_ManyIndeterminateFiles_AreInSeveralLostFiles() => RestoreManyIndeterminateFilesAsync();

    // The two look alike on disk, and only one of them is a repository.
    [TestMethod]
    public async Task Chain_CannotBeOpenedAsARepository_AndWhatIsRestoredFromItCan()
    {
        var host = new FileSystemBackupTargetTestHost(BackupChecksum.None);
        await using var h = new RestoreWriterTestHarness(host, hasChecksums: false);
        await h.Chain.BaseAsync(1, ["x"]);
        await h.RestoreAsync(2, 1);

        var chainDirectory = host.Directory.CombineDirectory(h.Chain.Address.ToString(), PathFormat.Universal);
        var options = new FileRepoOptions(chainDirectory, RepoFormatVersion.Version3, DeletedFileRemoval.Manual) { Housekeeping = HousekeepingSchedule.Manual };

        await using (var chainAsRepo = new FileRepo(options))
            (await Should.ThrowAsync<NotSupportedException>(() => chainAsRepo.EnsureInitializedAsync(Token))).Message.ShouldContain("backup chain");

        await using var repo = FileRepoTestHarness.NewRepo(h.Owners);
        await repo.EnsureInitializedAsync(Token);
        (await repo.GetAsync(new FileId(h.Chain["x"]), Token)).Length.ShouldBe("content of x".Length);
    }

    private protected override RestoreWriterTestHarness CreateHarness(BackupTargetContent content)
    {
        return new(new FileSystemBackupTargetTestHost(BackupChecksum.None), hasChecksums: false, content);
    }
}

[PrefixTestClass]
public sealed class FileSystemTargetChecksumRestoreWriterTests : RestoreWriterTests
{
    // A bit that has flipped on the target.
    [TestMethod]
    public async Task Restore_FileThatHasChangedInTheChain_IsLeftOut()
    {
        var host = new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C);
        await using var h = new RestoreWriterTestHarness(host, hasChecksums: true);
        await h.Chain.BaseAsync(1, ["x", "y"]);

        var chainDirectory = host.Directory.CombineDirectory(h.Chain.Address.ToString(), PathFormat.Universal);
        var file = chainDirectory.CombineFile(h.Chain.KeyOf("y", "$main.txt"), PathFormat.Universal, PathOptions.None);
        await File.WriteAllTextAsync(file.PathExport, "content of Y", Token);

        var result = await h.RestoreAsync(2, 1);
        result.FileProblems.Single().Message.ShouldContain(h.Chain.KeyOf("y", "$main.txt"));
        h.RestoredFiles().ShouldBe(["x"]);
    }

    private protected override RestoreWriterTestHarness CreateHarness(BackupTargetContent content)
    {
        return new(new FileSystemBackupTargetTestHost(BackupChecksum.Crc32C), hasChecksums: true, content);
    }
}
