namespace FulcrumFS;

// HousekeepingOverdue for a repository that records no completed run (decision 169 of the plan), through the public class: the time at which the
// repository was created stands in for the last run, so the open of a repository over a week old that has never completed a run, or has lost the
// record of its last one, raises the event. A creation time ahead of the clock counts as none. An upgrade records its own time as the last run where
// the repository records none, so an upgraded repository is counted from its upgrade and not from its creation. The stand-in is the event's alone:
// nothing is written for it, and the schedule of the runs counts from a recorded run only (RepoHousekeepingScheduleTests).
[PrefixTestClass]
public sealed class FileRepoHousekeepingOverdueTests
{
    private static readonly DateTimeOffset Start = RepoOwnerTestHarness.StartTime;

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(7 * 24 * 60 * 60, false)]
    [DataRow((7 * 24 * 60 * 60) + 1, true)]
    [DataRow(365 * 24 * 60 * 60, true)]
    public async Task Open_OfARepositoryThatHasNeverCompletedARun_IsOverdueOnceTheRepositoryIsOverAWeekOld(int secondsOld, bool isOverdue)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        owners.Time.Advance(TimeSpan.FromSeconds(secondsOld));

        var (senders, repo, raised) = await OpenAsync(owners);

        if (isOverdue)
            ShouldBeOverdueSince(raised, Start);
        else
            raised.ShouldBeEmpty();

        senders.ShouldAllBe(s => ReferenceEquals(s, repo));

        // Nothing is recorded for it, and the schedule counts from no run.
        owners.Layout.LastRunFilePath.Exists.ShouldBeFalse();
        repo.Owner.LastSessionStart.ShouldNotBeNull().LastCompletedRun.ShouldBeNull();
    }

    [TestMethod]
    [DataRow("kept")]
    [DataRow("missing")]
    [DataRow("not a time")]
    [DataRow("a directory")]
    [DataRow("ahead of the clock")]
    public async Task Open_OfARepositoryWhoseRecordOfTheLastRunIsLostOrCannotBeRead_IsCountedFromItsCreation(string record)
    {
        var owners = new RepoOwnerTestHarness();
        await owners.CreateRepositoryAsync();

        // A run two days after the creation, and an open eight days after the run.
        var lastRun = Start + TimeSpan.FromDays(2);
        var file = owners.Layout.LastRunFilePath;
        RepoLastRunFile.Write(file, lastRun).ShouldBeTrue();

        switch (record)
        {
            case "missing":
                file.Delete();
                break;

            case "not a time":
                File.WriteAllText(file.PathExport, "yesterday\n");
                break;

            case "a directory":
                file.Delete();
                owners.BaseDirectory.CombineDirectory(RepoLastRunFile.FileName, PathOptions.None).Create();
                break;

            case "ahead of the clock":
                RepoLastRunFile.Write(file, Start + TimeSpan.FromDays(30)).ShouldBeTrue();
                break;
        }

        owners.Time.Advance(TimeSpan.FromDays(10));

        var (_, _, raised) = await OpenAsync(owners);

        ShouldBeOverdueSince(raised, record is "kept" ? lastRun : Start);
    }

    [TestMethod]
    public async Task Open_OfARepositoryWhoseCreationTimeIsAheadOfTheClock_IsNotOverdue_UntilTheClockIsAWeekPastIt()
    {
        var owners = new RepoOwnerTestHarness();
        var created = Start + TimeSpan.FromDays(30);

        // Created while the system clock was a month ahead, and opened once it had been set right.
        owners.Time.UtcNow = created;
        await owners.CreateRepositoryAsync();
        owners.Time.UtcNow = Start + TimeSpan.FromDays(8);

        (await OpenAsync(owners)).Raised.ShouldBeEmpty();

        owners.Time.UtcNow = created + TimeSpan.FromDays(8);

        ShouldBeOverdueSince((await OpenAsync(owners)).Raised, created);
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public async Task Open_OfARepositoryUpgradedAndNeverRun_IsCountedFromTheUpgrade_NotFromItsCreation(RepoFormatVersion formatVersion)
    {
        var h = new RepoUpgradeTestHarness(formatVersion);
        var created = Start - TimeSpan.FromDays(1000);

        // Created years before the upgrade. The earlier formats keep no record of a run.
        File.WriteAllText(h.Writer.InfoFile.PathExport, EarlierFormatRepoWriter.GetInfoFileText((int)formatVersion, created.UtcDateTime));
        h.WriteDeleteMarker(out _);

        var (_, upgrading, raised) = await OpenAsync(h.Owners);

        raised.ShouldBeEmpty();
        h.ReadInfo().Created.ShouldBe(created.UtcDateTime);

        // The upgrade's time is recorded as the last run, and the schedule counts from it.
        RepoLastRunFile.Read(h.Layout.LastRunFilePath, h.Owners.Time.GetUtcNow()).ShouldBe(Start);
        upgrading.Owner.LastSessionStart.ShouldNotBeNull().LastCompletedRun.ShouldBe(Start);

        h.Owners.Time.Advance(TimeSpan.FromDays(7));
        (await OpenAsync(h.Owners)).Raised.ShouldBeEmpty();

        h.Owners.Time.Advance(TimeSpan.FromSeconds(1));
        ShouldBeOverdueSince((await OpenAsync(h.Owners)).Raised, Start);
    }

    // Opens the repository in a new instance, which gives it up again, and returns the senders and the infos of the event it raised.
    private async Task<(List<FileRepo> Senders, FileRepo Repo, List<RepoHousekeepingOverdueInfo> Raised)> OpenAsync(RepoOwnerTestHarness owners)
    {
        var senders = new List<FileRepo>();
        var raised = new List<RepoHousekeepingOverdueInfo>();

        await using var repo = FileRepoTestHarness.NewRepo(owners);

        repo.HousekeepingOverdue += (sender, info) =>
        {
            senders.Add(sender);
            raised.Add(info);
        };

        await repo.EnsureInitializedAsync(TestContext.CancellationToken);

        return (senders, repo, raised);
    }

    private static void ShouldBeOverdueSince(List<RepoHousekeepingOverdueInfo> raised, DateTimeOffset since)
    {
        var info = raised.ShouldHaveSingleItem();
        (info.Reason, info.LastCompletedRun, info.UnconsumedJournalLength).ShouldBe((RepoHousekeepingOverdueReason.LastRunTooOld, since, null));
    }
}
