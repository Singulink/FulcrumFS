using FulcrumFS.Journal;

namespace FulcrumFS;

// What the results of the journal's operations say, when a transaction is finished for its caller, and the settings.
[PrefixTestClass]
public sealed class JournalEngineResultTests
{
    [TestMethod]
    public void CommitResults_SayWhetherTheCommitStands_AndWhetherItsCompletionFailed()
    {
        var failure = new IOException("The volume has gone.");

        (JournalCommitResult Result, bool IsCommitted, bool CompletionFailed)[] cases =
        [
            (new(JournalCommitOutcome.Committed), true, false),
            (new(JournalCommitOutcome.CommittedLate), true, false),
            (new(JournalCommitOutcome.LateCommitFailed, failure), true, true),
            (new(JournalCommitOutcome.TransactionEnded), false, false),
        ];

        // Every outcome is one of these: a new one has to say which it is.
        cases.Select(c => c.Result.Outcome).ShouldBe(Enum.GetValues<JournalCommitOutcome>());

        foreach (var (result, isCommitted, completionFailed) in cases)
            (result.IsCommitted, result.CompletionFailed).ShouldBe((isCommitted, completionFailed), result.Outcome.ToString());

        cases[2].Result.Error.ShouldBeSameAs(failure);
        default(JournalCommitResult).Outcome.ShouldBe(JournalCommitOutcome.Committed);
    }

    [TestMethod]
    public void RollbackResults_SayWhatIsLeftToARun_AndWhetherTheFilesAreIndeterminate()
    {
        (JournalRollbackOutcome Outcome, bool IsLeftToRun, bool FilesAreIndeterminate)[] cases =
        [
            (JournalRollbackOutcome.RolledBack, false, false),
            (JournalRollbackOutcome.Unfinished, true, false),
            (JournalRollbackOutcome.BecameLost, false, true),
            (JournalRollbackOutcome.SentThroughRun, true, false),
            (JournalRollbackOutcome.AlreadyCommitted, false, false),
            (JournalRollbackOutcome.AlreadyRolledBack, false, false),
            (JournalRollbackOutcome.SessionEnded, false, false),
        ];

        cases.Select(c => c.Outcome).ShouldBe(Enum.GetValues<JournalRollbackOutcome>());

        foreach (var (outcome, isLeftToRun, filesAreIndeterminate) in cases)
        {
            var result = new JournalRollbackResult(outcome);

            (result.IsLeftToRun, result.FilesAreIndeterminate, result.IsCancelled).ShouldBe((isLeftToRun, filesAreIndeterminate, false), outcome.ToString());
        }

        // A rollback that was cut short says how far it got, and carries the cancellation. Any other failure is not one.
        new JournalRollbackResult(JournalRollbackOutcome.Unfinished, new OperationCanceledException()).IsCancelled.ShouldBeTrue();
        new JournalRollbackResult(JournalRollbackOutcome.Unfinished, new TaskCanceledException()).IsCancelled.ShouldBeTrue();
        new JournalRollbackResult(JournalRollbackOutcome.Unfinished, new IOException()).IsCancelled.ShouldBeFalse();
    }

    [TestMethod]
    public async Task IsFinished_IsTrueOnceTheTransactionIsOverForItsCaller_AndForEveryTransactionOfASessionThatHasEnded()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync();
        var staged = await h.Main.StagedAsync();
        var committed = await h.Main.AttemptingAsync();
        var rolledBack = await h.Main.OpenAsync();
        var lost = await h.Main.AttemptingAsync();

        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (await h.Engine.RollbackAsync(rolledBack)).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        (await h.Engine.RollbackAsync(lost)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);

        (open.State, open.IsFinished).ShouldBe((JournalTransactionState.Open, false));
        (staged.State, staged.IsFinished).ShouldBe((JournalTransactionState.Staged, false));
        (committed.State, committed.IsFinished).ShouldBe((JournalTransactionState.Committed, true));
        (rolledBack.State, rolledBack.IsFinished).ShouldBe((JournalTransactionState.RolledBack, true));
        (lost.State, lost.IsFinished).ShouldBe((JournalTransactionState.Lost, true));

        // The session ends, and every transaction with it, whatever its state says: the states are left as they were, and the next session
        // start decides from the journal.
        h.Main.Session.ShouldNotBeNull().End(JournalSessionEndReason.LockGivenUp);

        (open.State, open.IsFinished).ShouldBe((JournalTransactionState.Open, true));
        (staged.State, staged.IsFinished).ShouldBe((JournalTransactionState.Staged, true));

        // Nothing can be added to or deleted through either, neither can be staged or attempted, and a rollback does nothing.
        (await h.Main.TryAddAsync(open)).Result.ShouldBe(JournalAddResult.SessionEnded);
        h.Engine.Delete(open, h.CreateExistingFile()).ShouldBe(JournalDeleteResult.SessionEnded);
        (await h.Engine.StageAsync(open)).Outcome.ShouldBe(JournalStageOutcome.SessionEnded);
        h.Engine.TryBeginAttempt(staged).ShouldBe(JournalAttemptResult.SessionEnded);
        (await h.Engine.RollbackAsync(open)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        (await h.Engine.RollbackAsync(staged)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);

        // A commit of the one that was never staged is refused without an exception: there is no database commit to honour.
        (await h.Engine.CommitAsync(open)).Outcome.ShouldBe(JournalCommitOutcome.TransactionEnded);
        (h.Kinds(open), h.Kinds(staged)).ShouldBe(("A", "AS"));
    }

    [TestMethod]
    public void Options_Defaults_AndWhatIsRefused()
    {
        var options = new JournalEngineOptions();

        options.Validate();

        // The longest database commit covers only the time from the start of a database commit until its outcome is final, not a whole
        // transaction.
        options.LongestDatabaseCommit.ShouldBe(TimeSpan.FromMinutes(30));
        options.LongestTransactionIdle.ShouldBe(TimeSpan.FromHours(24));
        options.DeletionSpillThreshold.ShouldBe(1000);
        options.TotalDeletionSpillThreshold.ShouldBe(100_000);
        options.OwnershipRecheckInterval.ShouldBe(TimeSpan.FromSeconds(1));

        new JournalEngineOptions {
            DeletionSpillThreshold = 1,
            TotalDeletionSpillThreshold = 1,
            OwnershipRecheckInterval = TimeSpan.Zero,
            LongestDatabaseCommit = TimeSpan.FromTicks(1),
            LongestTransactionIdle = TimeSpan.FromTicks(1),
        }.Validate();

        Should.Throw<ArgumentOutOfRangeException>(() => new JournalEngineOptions { DeletionSpillThreshold = 0 }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalEngineOptions { TotalDeletionSpillThreshold = 0 }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalEngineOptions { OwnershipRecheckInterval = TimeSpan.FromTicks(-1) }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalEngineOptions { LongestDatabaseCommit = TimeSpan.Zero }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalEngineOptions { LongestTransactionIdle = TimeSpan.Zero }.Validate());

        // The engine checks what it is given.
        Should.Throw<ArgumentOutOfRangeException>(() => new JournalEngineTestHarness(new JournalEngineOptions { DeletionSpillThreshold = 0 }));
    }
}
