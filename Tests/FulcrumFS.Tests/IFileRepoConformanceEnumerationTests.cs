namespace FulcrumFS;

/// <summary>
/// The enumeration of the files of a repository.
/// See <see cref="IFileRepoConformanceTestBase"/> for what the tests use.
/// </summary>
[PrefixTestClass]
public sealed class IFileRepoConformanceEnumerationTests : IFileRepoConformanceTestBase
{
    [TestMethod]
    public async Task EnumerateFiles_ReportsEveryFileGroup()
    {
        var repo = CreateRepo(NewRepoDir(), DeleteMode.DeferredUntilClean);

        try
        {
            var fileIds = new[] { await AddSampleFileAsync(repo), await AddSampleFileAsync(repo), await AddSampleFileAsync(repo) };

            await using (var txn = await repo.BeginTransactionAsync())
            {
                await txn.DeleteAsync(fileIds[0], TestContext.CancellationToken);
                await txn.CommitAsync(TestContext.CancellationToken);
            }

            var entries = new List<RepoFileEntry>();

            await foreach (var entry in repo.EnumerateFilesAsync(TestContext.CancellationToken))
                entries.Add(entry);

            entries.Select(e => e.FileId).ShouldBe(fileIds, ignoreOrder: true);
            entries.Single(e => e.FileId == fileIds[0]).IsPendingDeletion.ShouldBeTrue();
            entries.Where(e => e.FileId != fileIds[0]).ShouldAllBe(e => !e.IsPendingDeletion && !e.IsIndeterminate);
        }
        finally
        {
            DisposeRepo(repo);
        }
    }
}
