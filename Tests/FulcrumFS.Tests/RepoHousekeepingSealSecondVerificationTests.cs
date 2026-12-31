using FulcrumFS.Backup;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// What outlives a run or a session in what the seal and the work on the targets remember, and what a run says that has nothing to report (see
// RepoHousekeepingSealVerificationTests).
[PrefixTestClass]
public sealed class RepoHousekeepingSealSecondVerificationTests
{
    // The target was refused for its number once, and the owner has seen to that. When it is asked again it is away, which has to bring a run every interval, as
    // for any other target that does not answer.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TargetThatWasRefused_AndThenDoesNotAnswer_BringsARunAgain(bool hangs)
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync(TimeSpan.FromSeconds(1), "local");
        var run = Over(h.Repo, h.Owner);
        h.Work.HighestRun = (_, _) => Task.FromResult(RepoBackupTargets.MaxHighestRun + 1);
        await run.Run.RunAsync();
        h.Targets.IsRunDue.ShouldBeFalse();

        h.Work.HighestRun = async (_, token) =>
        {
            if (hangs)
                await Task.Delay(Timeout.Infinite, token);

            throw new IOException("The target is away.");
        };

        await run.Run.RunAsync();
        h.Targets.IsRunDue.ShouldBeTrue($"{h.StatusOf("local").Failure?.Message}");
    }

    // A session start knows nothing of a refusal: the target may have been seen to while another instance owned the repository.
    [TestMethod]
    public async Task TargetThatWasRefused_BringsARunAgain_InANewSession()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        h.Work.HighestRun = (_, _) => Task.FromResult(RepoBackupTargets.MaxHighestRun + 1);
        await Over(h.Repo, h.Owner).Run.RunAsync();
        h.StatusOf("local").Failure.ShouldNotBeNull().Message.ShouldContain("The next housekeeping run asks the target again");
        h.Targets.IsRunDue.ShouldBeFalse();

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        await h.Owner.EnsureLockAsync();
        h.Targets.IsRunDue.ShouldBeTrue();
    }

    // Something put a change set with the highest number there is into the directory. Unnoticed, a run with nothing to report would start the work on the target up
    // to that number, and the run after it have backup/seq name the number as well, after which taking the change set away would help nothing.
    [TestMethod]
    public async Task HighestNumber_IsNoticedByARunWithNothingToReport_AndIsNotWrittenToTheSequenceFile()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);
        await run.Run.RunAsync();
        await h.WaitAsync(1);
        await h.Owner.DisposeAsync();

        var stray = h.Repo.Layout.Backup.GetChangeSetFile(BackupText.MaxRun);
        var reference = new ChangeSetReference(BackupText.MaxRun, Guid.NewGuid());
        var now = h.Repo.Time.UtcNow.UtcDateTime;

        await using (var stream = File.Create(stray.PathExport))
        {
            using var writer = new ChangeSetWriter(stream, new ChangeSetHeader(reference, null, new BackupRunTimes(now, now, now, validatedBy: null)));
            writer.Complete();
        }

        await h.OpenOwnerAsync();
        h.Work.Script("local", _ => throw new IOException("There is no such change set for the chain."));
        run = Over(h.Repo, h.Owner);
        var first = await run.Run.RunAsync();
        await run.Run.RunAsync();

        long inSequenceFile = new SealedChangeSets(h.Repo.Layout).InSequenceFile!.Value.Run;
        (first.NotSealed, inSequenceFile).ShouldBe((NotSealedReason.NumbersExhausted, 1));

        stray.Delete();
        await run.CommittedAsync(adds: 1);
        (await run.Run.RunAsync()).SealedRun.ShouldBe(2);
    }

    // The file can have been put back while the instance did not hold the lock.
    [TestMethod]
    public async Task SequenceFile_IsNotKnownInANewSession_UntilARunHasLooked()
    {
        await using var h = await CreateUnderPolicyAsync();

        for (int i = 0; i < 2; i++)
        {
            await h.CommittedAsync(adds: 1);
            await h.RunToCompletionAsync(RepoRunCutOff.None);
        }

        RepoOwnerTestHarness.FailHealthCheck(h.Owner);
        var first = new SealedChangeSets(h).All[0].Header.Reference;
        BackupKeyFile.Write(h.Layout.Backup.SequenceFile, new BackupSequenceFile(first).GetContent());
        await h.Owner.EnsureLockAsync();

        h.Owner.BackupTargets.IsSequenceFileUpTo(2).ShouldBeFalse();
    }

    // What the file names and what the last change set is are two things while the file is behind. The wrong yes would let the change set be deleted that alone
    // says which number was the last.
    [TestMethod]
    public async Task SequenceFile_ThatIsBehindWhenASessionReadsIt_IsKnownByWhatItNames()
    {
        RepoOwnerTestHarness.RequireWindows("A reader keeps a file from being replaced");
        await using var h = await CreateUnderPolicyAsync(new RepoHousekeepingOptions { SealFileWait = TimeSpan.FromMilliseconds(60) });
        var targets = h.Owner.BackupTargets;
        await h.CommittedAsync(adds: 1);
        await h.RunToCompletionAsync(RepoRunCutOff.None);
        await h.CommittedAsync(adds: 1);

        using (File.Open(h.Layout.Backup.SequenceFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            (await h.RunToCompletionAsync(RepoRunCutOff.None)).Sealed!.Value.Run.ShouldBe(2);
            await h.LoseAndRetakeLockAsync();

            // It cuts, so it reads the last number, and it has nothing to seal.
            await h.RolledBackAsync();
            await h.RunToCompletionAsync(RepoRunCutOff.None);
            (targets.IsSequenceFileUpTo(1), targets.IsSequenceFileUpTo(2)).ShouldBe((true, false));
        }

        await h.RunToCompletionAsync(RepoRunCutOff.None);
        targets.IsSequenceFileUpTo(2).ShouldBeTrue();
    }

    // A chain whose base is under way counts among those that the instance goes on with.
    [TestMethod]
    public async Task TargetsDirectoryLostInsideASession_WhileABaseIsUnderWay_IsReportedAsOneWhoseChainsAreKept()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        var run = Over(h.Repo, h.Owner);

        h.Work.Script("local", async pass =>
        {
            if (pass.StartsBase)
                await pass.WriteBaseAsync(new BackupBaseFile(Guid.NewGuid(), pass.Target.Content, pass.Through));

            throw new IOException("The target is full.");
        });

        await run.Run.RunAsync();
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.StatusOf("local").State is BackupTargetState.Failed);
        h.Targets.KnowsAnyChain.ShouldBeTrue();
        RepoOwnerTestHarness.DrainNotices(h.Owner);

        h.Repo.Layout.Backup.TargetsDirectory.Delete(recursive: true);
        await run.CommittedAsync(adds: 1);
        await run.RunToCompletionAsync(RepoRunCutOff.None);

        RepoOwnerTestHarness.DrainNotices(h.Owner).Single(n => n.Kind is RepoOwnerNoticeKind.MissingTargetsDirectory).AreChainsKept.ShouldBeTrue();
    }

    // The outcome of a run that has nothing to report

    // A session start makes a visit to every target due, so the first run of a session looks for the last change set. In a repository that is well it finds it.
    [TestMethod]
    public async Task FirstRunOfASession_OfAHealthyRepository_IsCompleted()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await Over(h.Repo, h.Owner).Run.RunAsync();
        await h.WaitAsync(1);

        for (int i = 0; i < 3; i++)
        {
            await h.Owner.DisposeAsync();
            await h.OpenOwnerAsync();
            var result = await Over(h.Repo, h.Owner).Run.RunAsync();

            (result.Outcome, result.NotSealed, result.Failure).ShouldBe((FileRepoRunOutcome.Completed, NotSealedReason.None, null));
            await h.WaitForStateAsync("local", BackupTargetState.UpToDate);
        }
    }

    // The run that cannot go on with a target says so, and has made its other steps: the touches are tidied and its time is recorded.
    [TestMethod]
    public async Task RunThatCannotGoOnWithATarget_HasMadeItsOtherSteps()
    {
        await using var h = await BackupTargetWorkTestHarness.OpenAsync("local");
        await Over(h.Repo, h.Owner).Run.RunAsync();
        await h.WaitAsync(1);
        await h.Owner.DisposeAsync();

        await File.WriteAllTextAsync(h.Repo.Layout.Backup.SequenceFile.PathExport, "garbage\n");
        await h.OpenOwnerAsync();
        var run = Over(h.Repo, h.Owner);
        h.Repo.Layout.LastRunFilePath.Delete();
        var touch = TouchMarker.ForGroup(run.CreateFile());
        h.Repo.Layout.Touched.TryCreate(touch).ShouldBeTrue();

        for (int i = 0; i < 2; i++)
        {
            var result = await run.Run.RunAsync();

            (result.Outcome, result.NotSealed, result.ConsecutiveFailures, result.Steps!.HasCut)
                .ShouldBe((FileRepoRunOutcome.NotSealed, NotSealedReason.LastChangeSetUnreadable, 0, false));
        }

        h.Repo.Layout.LastRunFilePath.Exists.ShouldBeTrue();
        h.Repo.Layout.Touched.TryCreate(touch).ShouldBeTrue("the touch was tidied");

        h.Repo.Layout.Backup.SequenceFile.Delete();
        (await run.Run.RunAsync()).Outcome.ShouldBe(FileRepoRunOutcome.Completed);
    }
}
