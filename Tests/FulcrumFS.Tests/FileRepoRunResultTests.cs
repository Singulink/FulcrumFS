using FulcrumFS.Journal;

namespace FulcrumFS;

// What the public result of a housekeeping run shows of the run's steps, and in which form: the cut-off as a time, the input file that could not be
// read as a path, and nothing of a step that the run did not make.
[PrefixTestClass]
public sealed class FileRepoRunResultTests
{
    // The start of a run at an offset other than UTC, as a time provider can give it.
    private static readonly DateTimeOffset StartedAt = new(2026, 11, 11, 4, 0, 4, TimeSpan.FromHours(2));

    [TestMethod]
    public void Result_OfARunThatMadeNoStep_ShowsNothingOfTheSteps()
    {
        var result = new FileRepoRunResult(FileRepoRunTrigger.Scheduled, StartedAt);

        (result.Trigger, result.StartedAt, result.Steps).ShouldBe((FileRepoRunTrigger.Scheduled, StartedAt, null));
        (result.RemovalCutoff, result.RemovalCutoffFailure, result.FilesRemoved, result.UnreadableInputFile).ShouldBe((null, null, 0, null));
        (result.FilesResolvedKept, result.FilesResolvedDeleted, result.ResolverFailure, result.OldestBlockingTransactionAge).ShouldBe((0, 0, null, null));
        (result.RollbacksUnfinished, result.TransactionsEndedAsLost, result.TransactionsRolledBackAsIdle).ShouldBe((0, 0, 0));
        (result.DamagedLostFiles, result.UnreadableLostFiles, result.DamagedWaitingFiles, result.UnreadableWaitingFiles).ShouldBe((0, 0, 0, 0));

        // What the call fills in from the run's own state, which it has not done here.
        (result.DeletionDaysWaiting, result.OldestDeletionDayWaiting, result.LostFileCount, result.OldestLostFileAge).ShouldBe((0, null, 0, null));
        (result.UnconsumedJournalLength, result.LastClassifierFailure, result.Failure, result.NextRunDue).ShouldBe((null, null, null, null));
        result.EventHandlerExceptions.ShouldBeEmpty();
    }

    [TestMethod]
    public void Result_ShowsEachCountOfTheSteps_AsItWasCounted()
    {
        var cutOffFailure = new InvalidOperationException("The removal policy failed.");
        var resolverFailure = new InvalidOperationException("The database is not there.");

        var result = WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Completed)
        {
            CutOffFailure = cutOffFailure,
            FilesRemoved = 3_000_000_000,
            FilesResolvedKept = 4,
            FilesResolvedDeleted = 5,
            ResolverFailure = resolverFailure,
            OldestBlockingTransactionAge = TimeSpan.FromHours(6),
            RollbacksUnfinished = 7,
            EndedOverAge = 8,
            RolledBackAsIdle = 13,
            DamagedLostFiles = 9,
            UnreadableLostFiles = 10,
            DamagedWaitingFiles = 11,
            UnreadableWaitingFiles = 12,
        });

        (result.RemovalCutoffFailure, result.FilesRemoved).ShouldBe((cutOffFailure, 3_000_000_000));
        (result.FilesResolvedKept, result.FilesResolvedDeleted, result.ResolverFailure, result.OldestBlockingTransactionAge)
            .ShouldBe((4, 5, resolverFailure, TimeSpan.FromHours(6)));
        (result.RollbacksUnfinished, result.TransactionsEndedAsLost, result.TransactionsRolledBackAsIdle).ShouldBe((7, 8, 13));
        (result.DamagedLostFiles, result.UnreadableLostFiles, result.DamagedWaitingFiles, result.UnreadableWaitingFiles).ShouldBe((9, 10, 11, 12));
    }

    [TestMethod]
    public void RemovalCutoff_OfARunUnderWhichNoDeletionWasDue_IsNull()
    {
        WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Completed) { CutOff = RepoRunCutOff.None }).RemovalCutoff.ShouldBeNull();
    }

    [TestMethod]
    public void RemovalCutoff_AtAnInstant_IsThatInstant_InUtc()
    {
        var instant = new DateTime(2026, 11, 4, 2, 0, 4, DateTimeKind.Utc);
        var result = WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Completed) { CutOff = RepoRunCutOff.At(instant) });

        var cutoff = result.RemovalCutoff.ShouldNotBeNull();
        (cutoff.UtcDateTime, cutoff.Offset).ShouldBe((instant, TimeSpan.Zero));
    }

    [TestMethod]
    public void RemovalCutoff_UnderWhichEveryDeletionWasDue_IsTheStartOfTheRun()
    {
        var result = WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Completed) { CutOff = RepoRunCutOff.Everything });

        var cutoff = result.RemovalCutoff.ShouldNotBeNull();
        (cutoff, cutoff.Offset).ShouldBe((StartedAt, StartedAt.Offset));
    }

    [TestMethod]
    public void UnreadableInputFile_IsThePathOfTheFileFromTheBaseDirectory()
    {
        WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Failed) { UnreadableInputFile = JournalFileName.Segment(42) })
            .UnreadableInputFile.ShouldBe("journal/0000000042.log");

        WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Failed) { UnreadableInputFile = JournalFileName.Carry(7) })
            .UnreadableInputFile.ShouldBe("journal/0000000007.carry");

        WithSteps(new RepoRunStepsResult(RepoRunStepsOutcome.Failed)).UnreadableInputFile.ShouldBeNull();
    }

    private static FileRepoRunResult WithSteps(RepoRunStepsResult steps) => new(FileRepoRunTrigger.Called, StartedAt) { Steps = steps };
}
