using FulcrumFS.Journal;
using DatabaseFailure = FulcrumFS.RepoTransactionTestHarness.DatabaseFailure;

namespace FulcrumFS;

// The stage form of a commit, for a framework that owns the database commit and offers only hooks around it: StageAsync, and the stage it hands
// out, whose commit, failure report and rollback end the staging (the plan's 5.4 and decision 87). No commit is honoured for a staging after a
// rollback of it that was accepted on the grounds that it did not commit, whatever that rollback came to (decision 61).
[PrefixTestClass]
public sealed class RepoTransactionStageTests
{
    // The three ends of a staging

    [TestMethod]
    public async Task Commit_CommitsTheStaging_AndTheTransactionHasAStageOfItsOwnForItsNextBatch()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, file) = await h.OpenTransactionAsync();
        await transaction.DeleteAsync(existing);
        var journal = transaction.Journal!;

        var stage = await transaction.StageAsync();

        // The staging was confirmed before the stage was handed out, and the first attempt is noted.
        (h.KindsOf(journal), h.UnflushedLength(), journal.AttemptInFlight).ShouldBe(("ADS", 0, true));
        stage.Transaction.ShouldBeSameAs(transaction);

        var result = await stage.CommitAsync();

        // A commit with a deletion waits for the confirmed flush of its line.
        (result.Outcome, stage.IsCommitted).ShouldBe((JournalCommitOutcome.Committed, true));
        (h.KindsOf(journal), h.UnflushedLength()).ShouldBe(("ADSC", 0));
        (h.HasGroup(file), h.HasGroup(existing)).ShouldBe((true, true));
        transaction.EndReason.ShouldBeNull();
        transaction.Journal.ShouldBeNull();

        var next = await RepoTransactionTestHarness.AddAsync(transaction, "next");
        var nextStage = await transaction.StageAsync();

        nextStage.ShouldNotBeSameAs(stage);
        (await nextStage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(next).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Rollback_RollsTheStagingBackOnTheCallersWordAlone_AndFinishesTheTransaction()
    {
        // No classifier, and a report that is therefore unknown: a rollback or a dispose of the transaction would make it lost.
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure());
        journal.IsKnownNotCommitted.ShouldBeFalse();

        (await stage.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);

        (h.KindsOf(journal), h.HasGroup(file), journal.RollbackAccepted).ShouldBe(("ASUE", false, true));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);

        // The staging has ended: a second rollback finds it rolled back and throws nothing, a commit is refused, and a report does nothing.
        (await stage.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.AlreadyRolledBack);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.RolledBack);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.StageAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.RolledBack);

        stage.ReportFailure(new DatabaseFailure());
        (h.KindsOf(journal), stage.IsCommitted).ShouldBe(("ASUE", false));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReportFailure_Definite_ThenARollbackOrADispose_RollsTheStagingBack(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: true));
        (journal.AttemptInFlight, journal.IsKnownNotCommitted).ShouldBe((false, true));

        await EndAsync(transaction, dispose);

        (h.KindsOf(journal), h.HasGroup(file), journal.State).ShouldBe(("ASUE", false, JournalTransactionState.RolledBack));
        transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReportFailure_NotDefinite_ThenARollbackOrADispose_MakesTheStagingLost(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: false));
        (journal.AttemptInFlight, journal.IsKnownNotCommitted).ShouldBe((false, false));

        await EndAsync(transaction, dispose);

        (h.KindsOf(journal), h.HasGroup(file), journal.State).ShouldBe(("ASL", true, JournalTransactionState.Lost));
        journal.RollbackAccepted.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReportFailure_ThenARetry_CommitsThroughTheSameStage(bool definite)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite));

        // The stage stays open after a report, as a transaction stays staged after a delegate that threw.
        (await transaction.StageAsync()).ShouldBeSameAs(stage);
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("ASC", true));
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    public async Task ReportFailure_IsNeverAskedAboutACancellation()
    {
        var asked = new List<Exception>();

        await using var h = await RepoTransactionTestHarness.CreateAsync(ex =>
        {
            asked.Add(ex);
            return true;
        });

        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // A cancellation once the database commit has been called is unknown, whatever a classifier would say: the commit can have landed.
        stage.ReportFailure(new OperationCanceledException());

        asked.ShouldBeEmpty();
        journal.IsKnownNotCommitted.ShouldBeFalse();

        await transaction.DisposeAsync();

        (journal.State, h.HasGroup(file)).ShouldBe((JournalTransactionState.Lost, true));
    }

    [TestMethod]
    public async Task ReportFailure_WithAClassifierThatThrows_MakesTheAttemptUnknown_IsNoted_AndDoesNotThrow()
    {
        var classifierFailure = new InvalidOperationException("The classifier is broken.");
        await using var h = await RepoTransactionTestHarness.CreateAsync(_ => throw classifierFailure);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: true));

        h.Factory.ClassifierFailureCount.ShouldBe(1);
        h.Factory.LastClassifierFailure.ShouldBeSameAs(classifierFailure);
        journal.IsKnownNotCommitted.ShouldBeFalse();

        await transaction.DisposeAsync();

        (journal.State, h.HasGroup(file)).ShouldBe((JournalTransactionState.Lost, true));
    }

    [TestMethod]
    public async Task ReportFailure_OfNull_Throws()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var stage = await transaction.StageAsync();

        Should.Throw<ArgumentNullException>(() => stage.ReportFailure(null!));
        transaction.Journal!.AttemptInFlight.ShouldBeTrue();
    }

    [TestMethod]
    public async Task ReportFailure_WhileAnotherCallHoldsTheTransaction_DoesNotWaitForIt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, _) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();
        var gate = new RepoOwnerTestHarness.Gate();

        // The framework retries, and its StageAsync is held up inside the transaction's lock before it notes the attempt.
        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.Staged)
                gate.Enter();
        };

        var again = Task.Run(async () => await transaction.StageAsync());
        gate.WaitUntilReached();

        // The failure hook of the first attempt returns all the same, and the report is recorded.
        stage.ReportFailure(new DatabaseFailure(definite: true));
        (journal.AttemptInFlight, journal.IsKnownNotCommitted).ShouldBe((false, true));

        gate.Open();
        (await again).ShouldBeSameAs(stage);
        h.Factory.StepHook = null;

        (journal.AttemptInFlight, journal.OutcomeUnknown).ShouldBe((true, false));
    }

    // A stage belongs to one staging

    [TestMethod]
    public async Task Stage_OfAStagingThatWasCommitted_CannotCommitOrRollBackALaterBatch_AndItsReportDoesNothing()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var stage = await transaction.StageAsync();

        await stage.CommitAsync();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await stage.CommitAsync())).Message.ShouldContain("committed through it");
        (await Should.ThrowAsync<InvalidOperationException>(async () => await stage.RollbackAsync())).Message.ShouldContain("committed through it");

        // A second staging of the same transaction, with a stage of its own.
        var later = await RepoTransactionTestHarness.AddAsync(transaction, "later");
        var laterJournal = transaction.Journal!;
        var laterStage = await transaction.StageAsync();

        laterStage.ShouldNotBeSameAs(stage);

        stage.ReportFailure(new DatabaseFailure());
        (await Should.ThrowAsync<InvalidOperationException>(async () => await stage.RollbackAsync())).Message.ShouldContain("committed through it");
        (await Should.ThrowAsync<InvalidOperationException>(async () => await stage.CommitAsync())).Message.ShouldContain("committed through it");

        // The later staging is as it was: its attempt is in flight, and it commits through its own stage.
        (laterJournal.AttemptInFlight, laterJournal.OutcomeUnknown, h.KindsOf(laterJournal)).ShouldBe((true, false, "AS"));
        (await laterStage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(later).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow((int)RepoTransactionEndReason.RolledBack, false)]
    [DataRow((int)RepoTransactionEndReason.Disposed, false)]
    [DataRow((int)RepoTransactionEndReason.Lost, false)]
    [DataRow((int)RepoTransactionEndReason.Lost, true)]
    public async Task Stage_OnceItsStagingHasEndedOtherwise_StageAsyncThrowsTheReason_AndItsReportDoesNothing(int reasonValue, bool byRun)
    {
        var reason = (RepoTransactionEndReason)reasonValue;
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // The attempt is given no report, so the staging may have committed, and every way of ending it makes it lost.
        switch (reason)
        {
            case RepoTransactionEndReason.RolledBack:
            case RepoTransactionEndReason.Disposed:
                await EndAsync(transaction, dispose: reason is RepoTransactionEndReason.Disposed);
                break;

            case RepoTransactionEndReason.Lost when byRun:
                h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
                (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);
                break;

            default:
                h.EndSession();
                break;
        }

        string kinds = h.KindsOf(journal);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.StageAsync())).Reason.ShouldBe(reason);

        // A report that comes now cannot make the staging look certainly not committed.
        stage.ReportFailure(new DatabaseFailure(definite: true));

        (journal.AttemptInFlight, journal.RollbackAccepted).ShouldBe((true, false));
        (h.KindsOf(journal), h.HasGroup(file), transaction.EndReason).ShouldBe((kinds, true, reason));
    }

    [TestMethod]
    [DataRow((int)RepoTransactionEndReason.RolledBack, false)]
    [DataRow((int)RepoTransactionEndReason.Disposed, false)]
    [DataRow((int)RepoTransactionEndReason.Lost, false)]
    [DataRow((int)RepoTransactionEndReason.Lost, true)]
    public async Task Rollback_OfAStagingThatHadEndedAsLost_ThrowsNothing_RollsNothingBack_AndTheStageCommitIsRefused(int reasonValue, bool byRun)
    {
        var reason = (RepoTransactionEndReason)reasonValue;
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();
        bool sessionEnded = false;

        // The attempt is given no report, so the staging may have committed, and every way of ending it makes it lost.
        switch (reason)
        {
            case RepoTransactionEndReason.RolledBack:
            case RepoTransactionEndReason.Disposed:
                await EndAsync(transaction, dispose: reason is RepoTransactionEndReason.Disposed);
                break;

            case RepoTransactionEndReason.Lost when byRun:
                h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
                (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);
                break;

            default:
                h.EndSession();
                sessionEnded = true;
                break;
        }

        string kinds = h.KindsOf(journal);

        // The caller's word that nothing committed is kept, and nothing else is done: nothing is written, and the file stays.
        var result = await stage.RollbackAsync();

        result.Outcome.ShouldBe(sessionEnded ? JournalRollbackOutcome.SessionEnded : JournalRollbackOutcome.BecameLost);
        (journal.RollbackAccepted, h.KindsOf(journal), h.HasGroup(file), transaction.EndReason).ShouldBe((true, kinds, true, reason));

        // A commit that the stage still makes contradicts that word. It is refused, and no deletion is carried out for it.
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason.ShouldBe(reason);
        (h.KindsOf(journal), h.HasGroup(file), stage.IsCommitted, transaction.EndReason).ShouldBe((kinds, true, false, reason));

        // The staging is lost, for a resolver, in this session or the next.
        await h.Owner.EnsureLockAsync();
        h.StateInJournal(journal).ShouldBe(JournalReadState.Lost);

        // A second rollback through the stage says the same and throws nothing.
        (await stage.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Commit_Late_AfterARollbackOrADisposeThatFoundTheStagingEnded_LeavesTheTransactionFinished(bool byRun, bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        if (byRun)
        {
            h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
            (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);
        }
        else
        {
            h.EndSession();
        }

        // The call finds the transaction finished and changes nothing, but it has ended the object for its caller.
        await EndAsync(transaction, dispose);
        (journal.RollbackAccepted, transaction.EndReason).ShouldBe((false, RepoTransactionEndReason.Lost));

        // The database commit did happen, and the stage commits it late. That does not make the object usable again.
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        (h.StateInJournal(journal), h.HasGroup(file), stage.IsCommitted).ShouldBe((JournalReadState.Committed, true, true));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Lost);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await RepoTransactionTestHarness.AddAsync(transaction, "next")))
            .Reason.ShouldBe(RepoTransactionEndReason.Lost);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.StageAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.Lost);
    }

    [TestMethod]
    public async Task Rollback_WithATokenThatIsCancelledAlready_StillEndsTheStaging()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, _) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // The token cancels only the wait for another call on the transaction and the waits for the locks of the files.
        var result = await stage.RollbackAsync(new CancellationToken(canceled: true));

        (journal.RollbackAccepted, transaction.EndReason).ShouldBe((true, RepoTransactionEndReason.RolledBack));
        result.Outcome.ShouldBeOneOf(JournalRollbackOutcome.RolledBack, JournalRollbackOutcome.Unfinished);
        h.KindsOf(journal).ShouldStartWith("ASU");

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_ThenARollbackOrADisposeOfTheTransaction_EndsTheObject_AndLeavesTheCommitAlone(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        await EndAsync(transaction, dispose);

        transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);
        (h.StateInJournal(journal), h.HasGroup(file), journal.RollbackAccepted).ShouldBe((JournalReadState.Committed, true, false));
        (await Should.ThrowAsync<InvalidOperationException>(async () => await stage.RollbackAsync())).Message.ShouldContain("committed through it");
    }

    [TestMethod]
    public async Task UnknownReport_ThenStageAgain_ThenADefiniteReport_ThenDispose_IsLost_AndTheStageCommitsLate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // The first attempt times out after it landed on the server, and the retry fails on a duplicate key because it did.
        stage.ReportFailure(new DatabaseFailure(definite: false));
        (await transaction.StageAsync()).ShouldBeSameAs(stage);
        stage.ReportFailure(new DatabaseFailure(definite: true));

        (journal.AttemptInFlight, journal.OutcomeUnknown).ShouldBe((false, true));

        // "Unknown" is never taken back: the dispose rolls nothing back on the strength of the last exception.
        await transaction.DisposeAsync();

        (h.KindsOf(journal), h.HasGroup(file), journal.RollbackAccepted).ShouldBe(("ASL", true, false));
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("ASLC", true));
    }

    // A stage's commit on a staging that ended as lost is a late commit

    [TestMethod]
    public async Task Commit_AfterAChangeOfSession_IsALateCommit_AndTheTransactionCanBeUsedAgain()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // The session ended while the database commit was in flight, and another operation of the instance has taken the lock again.
        await h.EndSessionAndTakeAgainAsync();

        (journal.State, h.StateInJournal(journal), transaction.EndReason).ShouldBe(
            (JournalTransactionState.Lost, JournalReadState.Lost, RepoTransactionEndReason.Lost));

        var result = await stage.CommitAsync();

        (result.Outcome, result.CompletionFailed, stage.IsCommitted).ShouldBe((JournalCommitOutcome.CommittedLate, false, true));
        (h.StateInJournal(journal), h.HasGroup(file)).ShouldBe((JournalReadState.Committed, true));

        // No call on the transaction finished it, so the commit frees it for its next batch.
        transaction.EndReason.ShouldBeNull();
        var next = await RepoTransactionTestHarness.AddAsync(transaction, "next");
        (await (await transaction.StageAsync()).CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        h.HasGroup(next).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Commit_AfterARunEndedTheStagingAsOverAge_IsALateCommit_InItsOwnSession_WithNoTake()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
        (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);

        (h.KindsOf(journal), transaction.EndReason).ShouldBe(("ASL", RepoTransactionEndReason.Lost));

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        (h.KindsOf(journal), h.Owner.SessionCount, h.HasGroup(file)).ShouldBe(("ASLC", 1, true));
        transaction.EndReason.ShouldBeNull();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Commit_AfterARollbackOrADisposeOfTheTransaction_ThatMadeItLost_IsALateCommit(bool dispose)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // The database commit is in flight, with no report, when the transaction is ended.
        await EndAsync(transaction, dispose);

        (h.KindsOf(journal), journal.RollbackAccepted).ShouldBe(("ASL", false));

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        (h.KindsOf(journal), h.HasGroup(file), stage.IsCommitted).ShouldBe(("ASLC", true, true));

        // The call that ended the transaction finished it, and the commit does not undo that.
        transaction.EndReason.ShouldBe(dispose ? RepoTransactionEndReason.Disposed : RepoTransactionEndReason.RolledBack);
    }

    [TestMethod]
    public async Task Commit_AfterTheInstanceStopped_WhileTheStageWasOpen_TheNextOwnerHoldsTheStagingAsLost_AndTheLateCommitFails()
    {
        var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        await h.Owner.DisposeAsync();
        await using var next = await h.Repo.OpenNewOwnerAsync(create: false);

        (h.StateInJournal(journal), h.HasGroup(file)).ShouldBe((JournalReadState.Lost, true));

        // The stale instance cannot take the lock, so its late commit fails, which was its one try: it touches nothing on disk and does not
        // throw.
        var result = await stage.CommitAsync();

        (result.Outcome, result.IsCommitted, result.CompletionFailed).ShouldBe((JournalCommitOutcome.LateCommitFailed, true, true));
        result.Error.ShouldBeOfType<ObjectDisposedException>();
        (h.StateInJournal(journal), h.HasGroup(file)).ShouldBe((JournalReadState.Lost, true));
    }

    // StageAsync before every attempt: decision 87

    [TestMethod]
    public async Task StageAgain_ReturnsTheSameStage_WithOneOwnershipCheckForEachAttemptAfterTheFirst()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, _) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        int probes = 0;

        h.Owner.StepHook = step => probes += step is RepoOwnerStep.Probing ? 1 : 0;

        // The confirmed flush of the staging is the check of the first attempt.
        var stage = await transaction.StageAsync();
        probes.ShouldBe(1);

        for (int i = 2; i <= 3; i++)
        {
            stage.ReportFailure(new DatabaseFailure(definite: true));
            journal.IsKnownNotCommitted.ShouldBeTrue();

            (await transaction.StageAsync()).ShouldBeSameAs(stage);

            (probes, journal.AttemptInFlight, journal.OutcomeUnknown).ShouldBe((i, true, false));
        }

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        probes.ShouldBe(3);
    }

    [TestMethod]
    public async Task StageAgain_RestartsTheTimeAfterWhichARunEndsTheStaging_ReportFailureDoesNot_AndTheStageCommitsLate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        h.Repo.Time.Advance(TimeSpan.FromMinutes(20));
        stage.ReportFailure(new DatabaseFailure(definite: true));
        await transaction.StageAsync();

        // Forty minutes since the staging, and twenty since the last StageAsync.
        h.Repo.Time.Advance(TimeSpan.FromMinutes(20));
        (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(0);

        // Eleven minutes since the report, and thirty-one since the last StageAsync: the run ends the staging as lost, never rolled back, also
        // though every attempt was reported as a definite failure, since a retry that the library cannot see may be running.
        stage.ReportFailure(new DatabaseFailure(definite: true));
        h.Repo.Time.Advance(TimeSpan.FromMinutes(11));
        (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);

        (h.KindsOf(journal), journal.IsKnownNotCommitted, transaction.EndReason).ShouldBe(("ASL", true, RepoTransactionEndReason.Lost));

        // No rollback was asked for, so the commit that still arrives is honoured.
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("ASLC", true));
    }

    [TestMethod]
    public async Task StageAgain_AfterAnAttemptThatWasGivenNoReport_MakesTheStagingUnknownForTheRestOfIt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // The framework retried without passing the failure hook.
        await transaction.StageAsync();
        stage.ReportFailure(new DatabaseFailure(definite: true));

        (journal.AttemptInFlight, journal.IsKnownNotCommitted).ShouldBe((false, false));

        await transaction.DisposeAsync();

        (journal.State, h.KindsOf(journal), h.HasGroup(file)).ShouldBe((JournalTransactionState.Lost, "ASL", true));
    }

    [TestMethod]
    public async Task StageAgain_WhoseOwnershipCheckFails_FinishesTheTransactionAsLost_AndTheEarlierAttemptCanStillCommitLate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        // Another instance took the lock since the first attempt. The check that precedes the second is the first to find out.
        RepoOwnerTestHarness.FailNextProbe(h.Owner);

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.StageAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.Lost);

        // The note of the second attempt was taken back, and what the first left stands: it was given no report, and may still land.
        (journal.AttemptInFlight, journal.OutcomeUnknown, journal.Session.IsEnded).ShouldBe((true, false, true));
        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("AS", true));

        // It lands, and the hook after it commits through the stage: a late commit, with the take that it needs.
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        (h.StateInJournal(journal), h.Owner.SessionCount).ShouldBe((JournalReadState.Committed, 2));
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.Lost);
    }

    [TestMethod]
    public async Task DefiniteReport_ThenStageAgainForARetryThatCommits_ThenDispose_IsLost_AndTheStageCommitsLate()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: true));

        // StageAsync before the retry, as the stage form requires. The retry commits, and the transaction is disposed before the hook after the
        // commit is reached.
        (await transaction.StageAsync()).ShouldBeSameAs(stage);
        await transaction.DisposeAsync();

        (journal.State, h.KindsOf(journal), h.HasGroup(file)).ShouldBe((JournalTransactionState.Lost, "ASL", true));

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        h.KindsOf(journal).ShouldBe("ASLC");
    }

    [TestMethod]
    public async Task DefiniteReport_ThenARetryThatSkipsStageAsync_ThenDispose_IsRolledBack_AndTheStageCommitIsRefused()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: true));

        // The retry is made without StageAsync, against the rule of the stage form, and commits. The library cannot see it: the staging is known
        // not to have committed, so the dispose rolls it back, and the commit that arrives after it is refused. This is what the rule is for.
        await transaction.DisposeAsync();

        (h.KindsOf(journal), h.HasGroup(file), journal.RollbackAccepted).ShouldBe(("ASUE", false, true));

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.Disposed);
        (h.KindsOf(journal), stage.IsCommitted).ShouldBe(("ASUE", false));
    }

    // The two forms on one staging

    [TestMethod]
    public async Task FormsMixed_StageAfterADelegateThatThrew_NotesAnAttemptWithAnOwnershipCheck_AndCommits()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.StagedTransactionAsync(new DatabaseFailure(definite: true));
        var journal = transaction.Journal!;
        int probes = 0;

        journal.IsKnownNotCommitted.ShouldBeTrue();
        h.Owner.StepHook = step => probes += step is RepoOwnerStep.Probing ? 1 : 0;

        var stage = await transaction.StageAsync();

        (probes, journal.AttemptInFlight).ShouldBe((1, true));
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("ASC", true));
    }

    [TestMethod]
    public async Task FormsMixed_WhileAStageIsOpen_TheTransactionsOwnCommitsAddsAndDeletionsThrow()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();
        bool called = false;

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitAsync(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        ex.Message.ShouldContain("stage open");
        called.ShouldBeFalse();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitWithoutDatabaseAsync()))
            .Message.ShouldContain("stage open");
        (await Should.ThrowAsync<InvalidOperationException>(() => RepoTransactionTestHarness.AddAsync(transaction)))
            .Message.ShouldContain("while it is staged");
        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.DeleteAsync(existing)))
            .Message.ShouldContain("while it is staged");

        // Nothing was noted or written by the calls that threw, and the stage commits.
        (journal.AttemptInFlight, journal.OutcomeUnknown, h.KindsOf(journal)).ShouldBe((true, false, "AS"));
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        (h.HasGroup(file), h.HasGroup(existing)).ShouldBe((true, true));
    }

    [TestMethod]
    public async Task FormsMixed_StageAsyncFromInsideTheDelegate_Throws()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();

        var result = await transaction.CommitAsync(async _ =>
        {
            (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.StageAsync()))
                .Message.ShouldContain("while its database commit is running");
        });

        (result.Outcome, h.HasGroup(file)).ShouldBe((JournalCommitOutcome.Committed, true));
    }

    // StageAsync itself

    [TestMethod]
    public async Task StageAsync_CancelledOnceTheTransactionIsStaged_HandsOutNoStage_AndIsNotAnAttempt()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        using var cancellation = new CancellationTokenSource();

        h.Factory.StepHook = (step, _) =>
        {
            if (step is RepoTransactionStep.Staged)
                cancellation.Cancel();
        };

        await Should.ThrowAsync<OperationCanceledException>(async () => await transaction.StageAsync(cancellation.Token));
        h.Factory.StepHook = null;

        // No stage was handed out, so no database commit ran: the staging is still certainly not committed, and a dispose rolls it back with no
        // classifier set.
        (journal.State, journal.AttemptInFlight, journal.IsKnownNotCommitted).ShouldBe((JournalTransactionState.Staged, false, true));

        await transaction.DisposeAsync();

        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("ASUE", false));
    }

    [TestMethod]
    public async Task StageAsync_WhoseFlushFails_FinishesTheTransactionWithItsSession_HandsOutNoStage_AndRollsNothingBack()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;

        RepoOwnerTestHarness.FailNextJournalFlush(h.Owner);

        var ex = await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await transaction.StageAsync());

        (ex.Reason, transaction.EndReason).ShouldBe((RepoTransactionEndReason.SessionEnded, RepoTransactionEndReason.SessionEnded));
        ex.InnerException.ShouldBeOfType<IOException>();
        (journal.State, journal.IsStagingConfirmed, journal.Session.IsEnded).ShouldBe((JournalTransactionState.Staged, false, true));
        (h.HasGroup(file), h.Owner.IsLockHeld).ShouldBe((true, false));
    }

    [TestMethod]
    public async Task StageAsync_OfAnEmptyBatch_ReachesNeitherTheJournalNorTheLock_AndItsStageCommitsAndRollsBack()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync();
        var existing = new FileId(h.Repo.CreateExistingFile());
        var transaction = h.Begin();

        // The volume is away: anything that reaches the lock fails.
        h.EndSession();
        using var away = h.FailTakes();

        var stage = await transaction.StageAsync();
        (await transaction.StageAsync()).ShouldBeSameAs(stage);

        // The transaction is staged while its stage is open.
        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.DeleteAsync(existing)))
            .Message.ShouldContain("while it is staged");
        (await Should.ThrowAsync<InvalidOperationException>(async () => await transaction.CommitWithoutDatabaseAsync()))
            .Message.ShouldContain("stage open");

        stage.ReportFailure(new DatabaseFailure());
        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.Committed);
        stage.IsCommitted.ShouldBeTrue();
        transaction.EndReason.ShouldBeNull();

        // A second empty batch, rolled back through its stage: the transaction is finished, and the stage cannot be used again.
        var second = await transaction.StageAsync();
        second.ShouldNotBeSameAs(stage);

        (await second.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.RolledBack);
        transaction.EndReason.ShouldBe(RepoTransactionEndReason.RolledBack);
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await second.CommitAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.RolledBack);

        (h.Owner.SessionCount, h.Owner.IsLockHeld).ShouldBe((1, false));
    }

    // Decision 61: no commit is honoured for a staging after a rollback of it that was accepted on the grounds that it did not commit

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task RollbackOnTheGroundsThatNothingCommitted_WhoseUIsNotConfirmed_RemovesNothing_AndTheStageCommitIsRefused(
        bool throughStage, bool uSurvives)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();
        var segment = ActiveSegmentFile(h);

        RepoOwnerTestHarness.FailNextJournalFlush(h.Owner);

        if (throughStage)
        {
            (await stage.RollbackAsync()).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        }
        else
        {
            stage.ReportFailure(new DatabaseFailure(definite: true));
            await transaction.DisposeAsync();
        }

        // The transaction is finished, and nothing is removed: the U is in the file, and was never confirmed.
        transaction.EndReason.ShouldBe(throughStage ? RepoTransactionEndReason.RolledBack : RepoTransactionEndReason.Disposed);
        (h.KindsOf(journal), h.HasGroup(file), h.Owner.IsLockHeld, journal.RollbackAccepted).ShouldBe(("ASU", true, false, true));

        if (!uSurvives)
        {
            // A power loss drops the U, which was never flushed.
            CutShort(segment, JournalSegmentFormat.StateLineLength);
            h.KindsOf(journal).ShouldBe("AS");
        }

        // The next session finishes the rollback if it reads the U, and holds the transaction as lost if it does not.
        await h.Owner.EnsureLockAsync();

        var expected = uSurvives ? JournalReadState.Ended : JournalReadState.Lost;
        (h.StateInJournal(journal), h.HasGroup(file)).ShouldBe((expected, !uSurvives));

        // Either way the commit that still arrives is refused, and writes nothing.
        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason
            .ShouldBe(transaction.EndReason!.Value);
        (h.StateInJournal(journal), h.HasGroup(file), stage.IsCommitted).ShouldBe((expected, !uSurvives, false));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DefiniteReport_ThenTheSessionEnds_ThenDispose_TheRollbackIsAccepted_AndTheStageCommitIsRefused(bool sessionStartBetween)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: true));

        if (sessionStartBetween)
            await h.EndSessionAndTakeAgainAsync();
        else
            h.EndSession();

        // The dispose does nothing else: the journal decides at the next session start. The grounds for the rollback are those of the report.
        await transaction.DisposeAsync();
        journal.RollbackAccepted.ShouldBeTrue();

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.Lost);

        // The refusal made no take, and wrote nothing. The staging is lost, with its file kept.
        h.Owner.SessionCount.ShouldBe(sessionStartBetween ? 2 : 1);
        await h.Owner.EnsureLockAsync();
        (h.StateInJournal(journal), h.HasGroup(file), stage.IsCommitted).ShouldBe((JournalReadState.Lost, true, false));
    }

    [TestMethod]
    public async Task DefiniteReport_ThenARunEndsTheStagingAsOverAge_ThenDispose_TheRollbackIsAccepted_AndTheStageCommitIsRefused()
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        stage.ReportFailure(new DatabaseFailure(definite: true));
        h.Repo.Time.Advance(TimeSpan.FromMinutes(31));
        (await h.RunFirstStepAsync()).EndedOverAge.ShouldBe(1);

        await transaction.DisposeAsync();
        journal.RollbackAccepted.ShouldBeTrue();

        (await Should.ThrowAsync<RepoTransactionFinishedException>(async () => await stage.CommitAsync())).Reason
            .ShouldBe(RepoTransactionEndReason.Lost);
        (h.KindsOf(journal), h.HasGroup(file)).ShouldBe(("ASL", true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoReportBeforeTheSessionEnded_ThenDispose_AcceptsNoRollback_AndTheStageCommitsLate(bool reportAfterTheEnd)
    {
        await using var h = await RepoTransactionTestHarness.CreateAsync(DatabaseFailure.IsDefinite);
        var (transaction, file) = await h.OpenTransactionAsync();
        var journal = transaction.Journal!;
        var stage = await transaction.StageAsync();

        h.EndSession();

        // A report on a staging whose session has ended does nothing: it cannot make the staging look certainly not committed.
        if (reportAfterTheEnd)
            stage.ReportFailure(new DatabaseFailure(definite: true));

        journal.AttemptInFlight.ShouldBeTrue();

        await transaction.DisposeAsync();
        journal.RollbackAccepted.ShouldBeFalse();

        (await stage.CommitAsync()).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        (h.StateInJournal(journal), h.HasGroup(file), h.Owner.SessionCount).ShouldBe((JournalReadState.Committed, true, 2));
    }

    private static async Task EndAsync(RepoTransaction transaction, bool dispose)
    {
        if (dispose)
            await transaction.DisposeAsync();
        else
            await transaction.RollbackAsync();
    }

    // The file of the segment that the owner's session appends to.
    private static IAbsoluteFilePath ActiveSegmentFile(RepoTransactionTestHarness h)
    {
        using var journal = h.Owner.JournalSession.ShouldNotBeNull().EnterLock();
        return journal.ActiveSegment.File;
    }

    // Cuts the end off a file of the journal, as a power loss does to what was never flushed.
    private static void CutShort(IAbsoluteFilePath file, int length)
    {
        using var stream = new FileStream(file.PathExport, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.SetLength(stream.Length - length);
    }
}
