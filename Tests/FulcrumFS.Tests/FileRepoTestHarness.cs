using FulcrumFS.Journal;

namespace FulcrumFS;

// A FileRepo on the base directory and the clock of a RepoOwnerTestHarness, for the tests of the public class. The schedule is the manual one and
// the floor of free space is off unless a test configures them, so that no run is made that a test did not ask for and no test depends on how full
// the volume of the machine is. The removal rule is Manual unless a test gives one. The access wait is the usual wait of the tests, which no take that
// succeeds uses up, however loaded the machine is.
internal static class FileRepoTestHarness
{
    public static FileRepoOptions NewOptions(RepoOwnerTestHarness owners, DeletedFileRemoval? removalRule = null)
    {
        return new FileRepoOptions(owners.BaseDirectory, RepoFormatVersion.Version3, removalRule ?? DeletedFileRemoval.Manual)
        {
            Housekeeping = HousekeepingSchedule.Manual,
            MaxAccessWaitOrRetryTime = RepoOwnerTestHarness.Timeout,
            MinimumFreeSpace = 0,
        };
    }

    // An instance that is not open yet: construction does no I/O.
    public static FileRepo NewRepo(RepoOwnerTestHarness owners, DeletedFileRemoval? removalRule = null, Action<FileRepoOptions>? configure = null)
    {
        var options = NewOptions(owners, removalRule);
        configure?.Invoke(options);

        return new FileRepo(options, owners.Time, scheduler: null);
    }

    // An instance that has created the repository and holds its lock.
    public static async Task<FileRepo> CreateAsync(
        RepoOwnerTestHarness owners, DeletedFileRemoval? removalRule = null, Action<FileRepoOptions>? configure = null)
    {
        var repo = NewRepo(owners, removalRule, configure);
        await repo.EnsureCreatedAsync();

        return repo;
    }

    // A file of the repository whose deletion a transaction has committed, at the current time of the clock.
    public static async Task<FileId> CommitDeletionAsync(FileRepo repo)
    {
        var fileId = FileId.CreateSequential();
        RepoOwnerTestHarness.CreateGroup(repo.Owner.Layout, fileId.Guid);

        var transaction = repo.Transactions.Begin();
        await transaction.DeleteAsync(fileId);
        (await transaction.CommitWithoutDatabaseAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        return fileId;
    }

    public static bool HasGroup(FileRepo repo, FileId fileId) => repo.Owner.Layout.GetGroupDirectory(fileId.Guid).Exists;

    // Holds the instance's housekeeping runs up at a step until the returned gate is opened. The run waits on the thread it runs on.
    public static RepoOwnerTestHarness.Gate HoldRunAt(FileRepo repo, RepoHousekeepingStep where)
    {
        var gate = new RepoOwnerTestHarness.Gate();
        var previous = repo.Housekeeping.StepHook;

        repo.Housekeeping.StepHook = (step, detail) =>
        {
            previous?.Invoke(step, detail);

            if (step == where)
                gate.Enter();
        };

        return gate;
    }

    // Another instance opens the repository, which it can only once this one has given the lock up.
    public static async Task ShouldOpenInAnotherInstanceAsync(RepoOwnerTestHarness owners)
    {
        await using var other = NewRepo(owners);
        await other.EnsureInitializedAsync();

        other.Owner.IsLockHeld.ShouldBeTrue();
    }
}
