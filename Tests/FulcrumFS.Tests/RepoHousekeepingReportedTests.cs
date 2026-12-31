using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// The rename of a lost file to .reported once a run has reported it to a backup (the plan's 5.6 and 7.1 step 6): the operation of the journal, its
// place in the consume step, what an interruption around it leaves, and what a session remembers of the lost file under its new name.
//
// Which lost files a run reports is in RepoHousekeepingReportTests. Here a test stands for the report: it gives the run the names, after the point where a
// change set is committed, and the repository has no backup policy, so that the run does nothing else for a report.
[PrefixTestClass]
public sealed class RepoHousekeepingReportedTests
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    public required TestContext TestContext { get; set; }

    // The operation of the journal

    [TestMethod]
    public async Task Rename_KeepsTheContentAndTheTime_AndWhatTheJournalRemembersOfTheTransaction()
    {
        await using var h = await CreateAsync();
        var tx = await h.LostAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        var name = LostFileOf(h);
        h.Journal.TryGetLostTimestamp(tx.Id, out long lostSince).ShouldBeTrue();
        h.Time.Advance(Second);

        h.Journal.RenameLostFileToReported(name).ShouldBe(JournalLostFileChange.Made);

        // The time in the name stays, and so does the time from which the wait before a resolution is counted.
        h.LostFiles().ShouldBe([LostName(tx.Id, name.Time, isReported: true)]);
        h.ReadLost(h.LostFiles()[0]).ShouldBe([JournalLine.Add(tx.File)]);
        (h.Journal.TryGetLostTimestamp(tx.Id, out long since), since).ShouldBe((true, lostSince));

        await h.CommitLateAsync(tx);

        // The late commit finds the lost file under its new name.
        var result = await h.RunToCompletionAsync(h.Due);
        (result.LostFilesReadAsCommitted, result.LostFilesDeleted, h.LostFiles().Count).ShouldBe((1, 1, 0));
    }

    [TestMethod]
    public async Task Rename_ThatCannotBeMade_LeavesTheLostFileAsItIs()
    {
        await using var h = await CreateAsync();
        var (taken, gone) = (JournalTransactionId.Create(), JournalTransactionId.Create());
        var (first, second) = (NewFileId(), NewFileId());

        string lost = h.WriteLost(taken, h.UtcNow, isReported: false, JournalLine.Add(first));
        string reported = h.WriteLost(taken, h.UtcNow, isReported: true, JournalLine.Add(second));

        // The name is never overwritten.
        var name = new JournalLostFileName(taken, h.UtcNow);
        h.Journal.RenameLostFileToReported(name).ShouldBe(JournalLostFileChange.NameTaken);
        (h.ReadLost(lost)[0], h.ReadLost(reported)[0]).ShouldBe((JournalLine.Add(first), JournalLine.Add(second)));

        h.Journal.RenameLostFileToReported(new JournalLostFileName(gone, h.UtcNow)).ShouldBe(JournalLostFileChange.Failed);
        Should.Throw<ArgumentException>(() => h.Journal.RenameLostFileToReported(name.AsReported()));

        // An operation of an ended session changes nothing.
        File.Delete(h.Directory.LostDirectory.CombineFile(reported, PathOptions.None).PathExport);
        h.Owner.JournalSession!.End(JournalSessionEndReason.FlushFailed);
        h.Journal.RenameLostFileToReported(name).ShouldBe(JournalLostFileChange.SessionEnded);
        h.LostFiles().ShouldBe([lost]);
    }

    // The consume step

    [TestMethod]
    public async Task Run_RenamesTheLostFilesThatItReported_AndNoOthers_AndALaterRunRenamesNothing()
    {
        await using var h = await CreateAsync();
        string old = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));
        string other = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));
        string before = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: true, JournalLine.Add(h.CreateFile()));

        // One that this run writes itself, one that was there, and one that an earlier run had reported, which is reported again.
        var tx = await h.LostAsync(adds: 1);
        string own = LostName(tx.Id, h.UtcNow);

        Report(h, own, old, before);
        var renaming = h.RecordSteps();
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        // What covers the renames is the second check of the consume step, so none comes before it.
        renaming.Count(step => step is RepoHousekeepingStep.LostFileRenamingToReported).ShouldBe(2);
        renaming.ShouldContain(RepoHousekeepingStep.OwnershipConfirmedAfterCarry);
        renaming.IndexOf(RepoHousekeepingStep.LostFileRenamingToReported)
            .ShouldBeGreaterThan(renaming.IndexOf(RepoHousekeepingStep.OwnershipConfirmedAfterCarry));

        h.LostFiles().ShouldBe([other, before, Reported(own), Reported(old)], ignoreOrder: true);
        h.Run.ReportedLostFiles.ShouldBeEmpty();

        // The next run reports nothing, so it renames nothing, and it takes the lost file for the one that is written.
        await h.LostAsync(adds: 1);
        var steps = h.RecordSteps();
        await h.RunToCompletionAsync(RepoRunCutOff.None);

        steps.ShouldNotContain(RepoHousekeepingStep.LostFileRenamingToReported);
        h.LostFiles().Count.ShouldBe(5);
        h.LostFiles().Count(name => name.EndsWith(".reported", StringComparison.Ordinal)).ShouldBe(3);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Run_InterruptedBeforeOrAfterARename_LeavesEachLostFileOnce_ForTheNextRunToReportAgain(bool restarts)
    {
        var h = await CreateAsync();

        try
        {
            string first = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));
            string second = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));

            // After the rename of the first and before that of the second.
            await h.LostAsync(adds: 0, h.CreateFile());
            Report(h, first, second);

            int renames = 0;
            var report = h.Run.StepHook!;

            h.Run.StepHook = (step, name) =>
            {
                report(step, name);

                if (step is RepoHousekeepingStep.LostFileRenamingToReported && ++renames is 2)
                    throw new SimulatedCrashException();
            };

            await Should.ThrowAsync<SimulatedCrashException>(async () => await h.RunAsync(RepoRunCutOff.None));
            h.Run.StepHook = null;

            h.LostFiles().ShouldContain(Reported(first));
            h.LostFiles().ShouldContain(second);
            h.Run.ReportedLostFiles.ShouldBeEmpty();

            if (restarts)
            {
                h = await h.RestartAsync();

                // The session start counts both alike.
                h.Owner.LastSessionStart!.Journal.LostFiles.ShouldBe(3);
            }

            // The next run reports the one that still has its old name.
            await h.LostAsync(adds: 1);
            Report(h, second);
            await h.RunToCompletionAsync(RepoRunCutOff.None);

            h.LostFiles().Count.ShouldBe(4);
            h.LostFiles().ShouldContain(Reported(first));
            h.LostFiles().ShouldContain(Reported(second));
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Run_WhoseRenameFails_GoesOn_AndLeavesTheLostFileForTheNextRun()
    {
        await using var h = await CreateAsync();
        string held = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));
        string free = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));

        await h.OpenAsync(adds: 1);
        Report(h, held, free);
        h.At(RepoHousekeepingStep.LostFileRenamingToReported, () => throw new IOException("Something holds the file."));

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        h.LostFiles().ShouldBe([held, Reported(free)], ignoreOrder: true);
    }

    [TestMethod]
    public async Task Run_WhoseSessionEndsBeforeARename_ChangesNothingMore()
    {
        await using var h = await CreateAsync();
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));

        await h.OpenAsync(adds: 1);
        Report(h, name);
        h.At(RepoHousekeepingStep.LostFileRenamingToReported, () => h.Owner.JournalSession!.End(JournalSessionEndReason.FlushFailed));

        (await h.RunAsync(RepoRunCutOff.None)).Outcome.ShouldBe(RepoRunStepsOutcome.Failed);
        h.LostFiles().ShouldBe([name]);
    }

    // What the session remembers

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Flag_OfALostFileWhoseFilesHaveGone_FollowsTheRename_InTheSameRunAndInTheNext(bool isInterrupted)
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow, isReported: false, JournalLine.Delete(deleted));

        await h.CommittedAsync(adds: 0, deleted);
        h.Time.Advance(2 * Second);
        Report(h, name);

        // The run flags it at the deletion of its only file, renames it, and deletes it last, or fails to.
        if (isInterrupted)
            h.At(RepoHousekeepingStep.FlaggedLostFileDeleting, () => throw new IOException("Something holds the file."));

        var result = await h.RunToCompletionAsync(h.Due);
        (result.LostFilesFlagged, result.FlaggedLostFilesDeleted).ShouldBe((1, isInterrupted ? 0 : 1));

        if (isInterrupted)
        {
            h.LostFiles().ShouldBe([Reported(name)]);
            (await h.RunToCompletionAsync(h.Due)).FlaggedLostFilesDeleted.ShouldBe(1);
        }

        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ResolverFailure_IsRememberedUnderTheNewName_SoTheOtherLostFilesComeFirst()
    {
        var failure = new InvalidOperationException("No row can be read for this file.");
        var bad = new HashSet<Guid>();
        var resolver = new TestFileResolver { Answer = id => bad.Contains(id) ? throw failure : IndeterminateResolution.Keep };
        await using var h = await CreateAsync(resolver: resolver);

        // The one that the resolver fails on is listed first, whatever order the volume lists names in: it is the only one.
        bad.Add(h.CreateFile());
        string name = h.WriteLost(new JournalTransactionId(1), h.UtcNow - Day, isReported: false, JournalLine.Add(bad.Single()));

        await h.OpenAsync(adds: 1);
        Report(h, name);
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).ResolverFailure.ShouldBeSameAs(failure);
        h.LostFiles().ShouldBe([Reported(name)]);

        // Others on both sides of it. Each is asked about before the one that failed, which ends the asking.
        var good = h.CreateFiles(6);

        for (int i = 0; i < good.Length; i++)
        {
            ulong id = i % 2 is 0 ? (ulong)(i + 2) : ulong.MaxValue - (ulong)i;
            h.WriteLost(new JournalTransactionId(id), h.UtcNow - Day, isReported: i < 3, JournalLine.Add(good[i]));
        }

        int askedBefore = resolver.Asked.Count;
        var second = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (second.LostFilesResolved, second.ResolverFailure).ShouldBe((good.Length, failure));
        resolver.Asked[askedBefore..^1].ShouldBe(good, ignoreOrder: true);
        resolver.Asked[^1].ShouldBe(bad.Single());

        // A reported lost file is resolved like any other.
        bad.Clear();
        (await h.RunToCompletionAsync(RepoRunCutOff.None)).LostFilesResolved.ShouldBe(1);
        h.LostFiles().ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ResolvedLostFileThatCouldNotBeDeleted_IsRememberedUnderTheNewName_AndNotAskedAboutAgain()
    {
        RepoOwnerTestHarness.RequireWindows("A handle that does not share deletion keeps a deletion out");

        var resolver = new TestFileResolver();
        await using var h = await CreateAsync(resolver: resolver);
        string name = h.WriteLost(JournalTransactionId.Create(), h.UtcNow - Day, isReported: false, JournalLine.Add(h.CreateFile()));
        FileStream? held = null;

        await h.OpenAsync(adds: 1);
        Report(h, name);
        h.At(RepoHousekeepingStep.ResolutionMoving, () => held = OpenLost(h, name));
        h.At(RepoHousekeepingStep.Cut, () => held!.Dispose());

        try
        {
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }
        finally
        {
            held?.Dispose();
        }

        h.LostFiles().ShouldBe([Reported(name)]);
        resolver.Calls.Count.ShouldBe(1);

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        (h.LostFiles().Count, resolver.Calls.Count).ShouldBe((0, 1));
    }

    // Gives the run that is made next the names of the lost files that its change set would have reported, once what it read has been acted on.
    private static void Report(RepoHousekeepingTestHarness h, params string[] names)
    {
        h.At(RepoHousekeepingStep.DeletionsCarriedOut, () => h.Run.ReportedLostFiles.AddRange(names.Select(Parse)));
    }

    private static JournalLostFileName Parse(string name)
    {
        JournalLostFileName.TryParse(name, out var parsed).ShouldBeTrue();
        return parsed;
    }

    private static string Reported(string name) => Parse(name).AsReported().ToString();

    private static JournalLostFileName LostFileOf(RepoHousekeepingTestHarness h) => Parse(h.LostFiles().ShouldHaveSingleItem());

    private static FileStream OpenLost(RepoHousekeepingTestHarness h, string name)
    {
        return File.Open(h.Directory.LostDirectory.CombineFile(name, PathOptions.None).PathExport, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
}
