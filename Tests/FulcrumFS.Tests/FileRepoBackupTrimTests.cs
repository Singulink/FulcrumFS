using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The public call that trims a chain: each value of its result, brought about through the call alone, and what it does without a usable time source. It goes by the
// system clock, so the runs of these chains were made long ago. What the trim itself does is in BackupChainTrimTests.
[PrefixTestClass]
public sealed class FileRepoBackupTrimTests
{
    private const long ContentLength = 12;

    private static readonly DateTime _now = BackupTime.RoundDown(DateTime.UtcNow);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- What it does ---

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task Trim_RemovesWhatHasExpired_AndSaysWhatItDid(string kind)
    {
        await using var h = NewHarness(kind);
        h.Chain.Times = run => TimesAt(DaysAgo(run is 5 ? 10 : 200).AddHours(run));
        h.Chain.SetGroup("y", ("$main.txt", "content of y"), ("thumb.png", "a variant"));
        await h.Chain.BaseAsync(1, ["keep", "x", "y", "z"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");

        // A run that follows an interrupted one reports its deletions again. The file is counted once.
        await h.Chain.ApplyAsync(4, "D x");
        await h.Chain.ApplyAsync(5, "D z");

        var result = await TrimAsync(h, null);

        ShouldBeComplete(result);
        (result.IsChainRemoved, result.TrimmedRuns, result.DeletedFiles, result.TrimmedBytes, result.FinishedLeftovers).ShouldBe((false, 4, 2, 33, 0));
        (result.Chain.ChainId, result.Chain.TrimmedThroughRun, result.Chain.Bytes).ShouldBe((h.Chain.Address.ChainId, 4, h.Chain.Info.Bytes - 33));
        (await h.ShowAsync()).ShouldBe(("keep z", "5"));

        // Nothing more has expired.
        result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        (result.TrimmedRuns, result.DeletedFiles, result.TrimmedBytes, result.FinishedLeftovers).ShouldBe((0, 0, 0, 0));
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ClosedChainThatHasAgedOut_IsRemovedWhole_AndIsNotFoundAfterwards(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await CloseAsync(h, DaysAgo(100));

        var result = await TrimAsync(h, null);

        ShouldBeComplete(result);
        (result.IsChainRemoved, result.TrimmedRuns, result.DeletedFiles, result.TrimmedBytes).ShouldBe((true, 0, 0, 0));
        (result.Chain.IsBeingDeleted, result.Chain.Bytes).ShouldBe((true, h.Chain.Info.Bytes));
        (await h.ReadAsync()).ShouldBeEmpty();

        var failure = await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(h, null));
        failure.Kind.ShouldBe(BackupTargetErrorKind.NotFound);
        failure.Message.ShouldContain(h.Chain.Address.ToString());
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ClosedChainWithoutATime_GetsOne_AndStays(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await CloseAsync(h, null);

        var result = await TrimAsync(h, null);

        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeFalse();
        result.Chain.ClosedAt!.Value.UtcDateTime.ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(5));
        (await h.ReadInfoAsync()).Closing!.Value.Time.ShouldBe(result.Chain.ClosedAt.Value.UtcDateTime);
    }

    // It has nothing that could expire, so that no source was given is no problem.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task OpenChainWithNothingButItsFirstBackup_NeedsNoTime(string kind)
    {
        await using var h = NewHarness(kind);
        await h.Chain.BaseAsync(1, ["x"]);
        await GoByReferenceAsync(h);

        var result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        result.TrimmedRuns.ShouldBe(0);
    }

    // --- Without a usable time source ---

    // Whatever is wrong with the source: what an interrupted trim has left goes, nothing else does, and the reason is given. With a source that answers the rest goes.
    [TestMethod]
    [DataRow("fake", BackupTimeNotValidatedReason.NoTimeSource, false)]
    [DataRow("fake", BackupTimeNotValidatedReason.SourceFailed, false)]
    [DataRow("fake", BackupTimeNotValidatedReason.SourceFailed, true)]
    [DataRow("fake", BackupTimeNotValidatedReason.ClockTooFarOff, false)]
    [DataRow("file system", BackupTimeNotValidatedReason.NoTimeSource, false)]
    [DataRow("file system", BackupTimeNotValidatedReason.SourceFailed, false)]
    [DataRow("file system", BackupTimeNotValidatedReason.SourceFailed, true)]
    [DataRow("file system", BackupTimeNotValidatedReason.ClockTooFarOff, false)]
    public async Task ChainThatAsksForAReference_WithoutAUsableSource_OnlyGetsItsLeftoversFinished(string kind, BackupTimeNotValidatedReason reason, bool isSilent)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        await LeaveInterruptedTrimAsync(h);
        var left = h.Chain.Info;

        var exception = new IOException("The servers cannot be reached.");

        var source = reason switch
        {
            BackupTimeNotValidatedReason.NoTimeSource => null,
            BackupTimeNotValidatedReason.ClockTooFarOff => new ScriptedTimeSource { Offset = TimeSpan.FromHours(-2) },
            _ => new ScriptedTimeSource { Offset = null, Script = isSilent ? null : _ => throw exception },
        };

        for (int call = 0; call < 2; call++)
        {
            var result = await TrimAsync(h, source);

            result.IsComplete.ShouldBeFalse();
            (result.FinishedLeftovers, result.DeletedFiles).ShouldBe(call is 0 ? (2, 1) : (0, 0));
            (result.TrimmedRuns, result.TrimmedBytes, result.IsChainRemoved).ShouldBe((0, 0, false));
            (await h.ShowAsync()).ShouldBe(("keep y", "3 4"));
            (await h.ReadInfoAsync()).ShouldBe(left with { WriteId = (await h.ReadInfoAsync()).WriteId });

            var problem = result.TimeNotValidated.ShouldNotBeNull();
            problem.Reason.ShouldBe(reason);
            problem.Exception.ShouldBe(reason is BackupTimeNotValidatedReason.SourceFailed && !isSilent ? exception : null);
            problem.MeasuredOffset.ShouldBe(reason is BackupTimeNotValidatedReason.ClockTooFarOff ? TimeSpan.FromHours(-2) : null);
            (problem.MeasuredAt is not null).ShouldBe(reason is BackupTimeNotValidatedReason.ClockTooFarOff);

            // The second call comes before the source may be asked again, and says so.
            if (source is null)
                problem.NextTryAt.ShouldBeNull();
            else
                problem.NextTryAt!.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow);

            (source?.Calls ?? 1).ShouldBe(1);
        }

        ShouldBeComplete(await TrimAsync(h, new ScriptedTimeSource()));
        (await h.ShowAsync()).ShouldBe(("keep", string.Empty));
    }

    // Not removed, and no time is recorded for the close of one that has none.
    [TestMethod]
    [DataRow("fake", true)]
    [DataRow("fake", false)]
    [DataRow("file system", true)]
    [DataRow("file system", false)]
    public async Task ClosedChainThatAsksForAReference_StaysAsItIs_WithoutASource(string kind, bool hasTime)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        await CloseAsync(h, hasTime ? DaysAgo(100) : null);
        string[] before = await h.Chain.GetSnapshotAsync();

        (await TrimAsync(h, null)).TimeNotValidated!.Reason.ShouldBe(BackupTimeNotValidatedReason.NoTimeSource);
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);

        var result = await TrimAsync(h, new ScriptedTimeSource());
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBe(hasTime);
        result.Chain.ClosedAt.ShouldNotBeNull();
    }

    // The mark says that it has aged out already.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task RemovalThatHadBegun_GoesOnWithoutASource(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        await CloseAsync(h, DaysAgo(100));
        await h.Chain.SetInfoAsync(i => i with { IsBeingDeleted = true });

        var result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeTrue();
        (await h.ReadAsync()).ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ChainThatGoesByTheSystemClock_DoesNotAskTheSource(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromDays(1000) };

        var result = await TrimAsync(h, source);
        ShouldBeComplete(result);
        (result.TrimmedRuns, source.Calls).ShouldBe((4, 0));
    }

    // The offset of the chain counts, and not a default.
    [TestMethod]
    [DataRow(3, false)]
    [DataRow(1, true)]
    public async Task AllowedOffset_IsThatOfTheChain(int minutes, bool isValidated)
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        await GoByReferenceAsync(h, TimeSpan.FromMinutes(2));

        var result = await TrimAsync(h, new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(minutes) });
        (result.TimeNotValidated?.Reason).ShouldBe(isValidated ? null : BackupTimeNotValidatedReason.ClockTooFarOff);
        result.TrimmedRuns.ShouldBe(isValidated ? 4 : 0);
    }

    // What takes time to come about, on a clock of the test.
    [TestMethod]
    public async Task SourceThatDoesNotAnswerInTime_OrAClockThatIsSet_IsSaidAsWhatItIs()
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        var clock = new ManualTimeProvider(_now);
        var validation = new ReferenceTimeValidation(clock, clock.ManualTimers);

        // A source that hangs whatever becomes of its token.
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        (await TrimWhileTimePassesAsync(source)).ShouldBe(BackupTimeNotValidatedReason.SourceNotReturned);
        held.SetResult(TimeSpan.Zero);

        // One that ends when its token is cancelled. It had its time all the same.
        source = new ScriptedTimeSource();
        var returned = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);

        source.Script = token =>
        {
            token.Register(() => returned.TrySetCanceled(token));
            return new(returned.Task);
        };

        await TrimWhileTimePassesAsync(source);
        await RepoOwnerTestHarness.WaitUntilAsync(() => returned.Task.IsCompleted);
        var reason = BackupTimeNotValidatedReason.SourceNotReturned;

        // The call returns a moment after the token was cancelled.
        for (var end = DateTime.UtcNow + RepoOwnerTestHarness.Timeout; reason is BackupTimeNotValidatedReason.SourceNotReturned && DateTime.UtcNow < end;)
            reason = (await TrimOnceAsync(source)).TimeNotValidated!.Reason;

        reason.ShouldBe(BackupTimeNotValidatedReason.SourceTimedOut);

        // The clock is set during each call of the source. After two no third is made within the minute.
        source = new ScriptedTimeSource
        {
            Script = _ =>
            {
                clock.UtcNow = clock.UtcNow.AddMinutes(1);
                return new(TimeSpan.Zero);
            },
        };

        (await TrimOnceAsync(source)).TimeNotValidated!.Reason.ShouldBe(BackupTimeNotValidatedReason.ClockWasSet);
        source.Calls.ShouldBe(2);
        (await h.ShowAsync()).ShouldBe(("keep x y", "1 2 3 4"));

        Task<BackupChainTrimResult> TrimOnceAsync(IReferenceTimeSource s)
        {
            return FileRepoBackup.TrimCoreAsync(h.Host.GetTarget(), h.Chain.Address, s, validation, TimeProvider.System, Token);
        }

        async Task<BackupTimeNotValidatedReason> TrimWhileTimePassesAsync(ScriptedTimeSource s)
        {
            var trim = TrimOnceAsync(s);
            await s.Asked.WaitAsync(RepoOwnerTestHarness.Timeout, Token);
            clock.Advance(SourceTimeValidation.QuestionLimit);

            return (await trim.WaitAsync(RepoOwnerTestHarness.Timeout, Token)).TimeNotValidated!.Reason;
        }
    }

    [TestMethod]
    public void EveryReasonOfALook_HasAReasonOfItsOwn()
    {
        var reasons = Enum.GetValues<TimeNotValidatedReason>().Select(r => new BackupTimeNotValidated(new TimeNotValidated(r)).Reason).ToList();
        reasons.ShouldBe(Enum.GetValues<BackupTimeNotValidatedReason>(), ignoreOrder: true);
        new BackupTimeNotValidated(new TimeNotValidated(TimeNotValidatedReason.NoAnswerYet)).Reason.ShouldBe(BackupTimeNotValidatedReason.NoRecentAnswer);
    }

    // --- An interrupted trim ---

    // Wherever a trim ends, or at every fourth of its calls on the slower target: a call without a source finishes what it had begun with and no more, and one with a source comes to the end of a trim that nothing stopped.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task TrimThatEndedAtAnyCall_IsFinishedByTheNext(string kind)
    {
        await using var h = NewHarness(kind);
        var target = new EndingBackupTarget(h.Host);
        await ArrangeReferenceAsync();
        ShouldBeComplete(await TrimAsync(h, new ScriptedTimeSource(), target));
        string expected = await h.DescribeByNamesAsync();
        int count = target.Calls;
        long finished = 0;

        for (int end = 1; end <= count; end += kind is "fake" ? 1 : 4)
        {
            string at = $"the call {end} of {count}";
            h.UseNewChain();
            await ArrangeReferenceAsync();
            (target.Calls, target.EndAt, target.How) = (0, end, BackupCallEnd.Process);

            try
            {
                await TrimAsync(h, new ScriptedTimeSource(), target);
            }
            catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unreachable)
            {
            }

            target.EndAt = 0;
            await h.Host.WaitForAbandonedLeaseAsync(Token);
            long through = (await h.ReadInfoAsync()).TrimmedThrough?.Run ?? 0;
            long left = BackupTrimTestHarness.ManifestRuns(await h.ReadAsync()).Count(r => r <= through);

            var result = await TrimAsync(h, null);
            (result.FinishedLeftovers, result.TrimmedRuns, result.TrimmedBytes).ShouldBe((left, 0, 0), at);
            (result.Chain.TrimmedThroughRun ?? 0).ShouldBe(through, at);
            BackupTrimTestHarness.ManifestRuns(await h.ReadAsync()).ShouldAllBe(r => r > through, at);
            finished += left;

            ShouldBeComplete(await TrimAsync(h, new ScriptedTimeSource()));
            (await h.DescribeByNamesAsync()).ShouldBe(expected, at);
        }

        finished.ShouldBeGreaterThan(0);

        async Task ArrangeReferenceAsync()
        {
            await ArrangeAsync(h);
            await GoByReferenceAsync(h);
        }
    }

    // As a bad sector does. The error names the file, and once that is out of the chain the trim goes on. A restore needs nothing of it.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task LeftoverThatCannotBeReached_FailsTheCall_UntilItIsMovedAway(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await LeaveInterruptedTrimAsync(h);
        string key = BackupChainLayout.GetManifestKey(2);

        using (HoldUnreadable(h, key))
        {
            for (int call = 0; call < 2; call++)
            {
                var failure = await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(h, null, GetImpatientTarget(h)));
                failure.Kind.ShouldBe(BackupTargetErrorKind.Unreachable);
                failure.Message.ShouldContain(key);
            }
        }

        (await h.ReadInfoAsync()).TrimmedThrough!.Value.Run.ShouldBe(2);
        await h.Chain.LoseAsync(key);
        var result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        result.TrimmedRuns.ShouldBe(2);

        // What the interrupted trim had not come to stays, and nothing knows of it any more.
        (await h.ShowAsync()).ShouldBe(("keep x", string.Empty));

        var restored = await FileRepoBackup.RestoreAsync(
            h.Host.GetTarget(), h.Chain.Description, 5, RestoreEnd.AtRun(4), RestoreIdentity.Copy, h.WorkDirectory.CombineDirectory("restored"), Token);

        (restored.RestoredFiles, restored.IndeterminateFiles, restored.SizeCheck).ShouldBe((2, 0, RestoreSizeCheck.MoreThanRecorded));
        (restored.MissingFiles.Count, restored.FileProblems.Count, restored.Gaps.Count).ShouldBe((0, 0, 0));
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task DamagedLeftover_IsNamed_AndKeepsNothingElse(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await LeaveInterruptedTrimAsync(h);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetManifestKey(2), h.Chain.GetManifest(2)[..^1]);

        // Also while it is the last run that the chain is trimmed through, and beside another problem.
        await GoByReferenceAsync(h);
        var result = await TrimAsync(h, null);
        result.TimeNotValidated.ShouldNotBeNull();
        result.UnreadableLeftovers.Select(r => r.Run).ShouldBe([2L]);
        result.UnreadableRuns.ShouldBeEmpty();
        (result.FinishedLeftovers, result.DeletedFiles).ShouldBe((1, 0));

        result = await TrimAsync(h, new ScriptedTimeSource());
        result.IsComplete.ShouldBeFalse();
        result.UnreadableLeftovers.Select(r => r.Run).ShouldBe([2L]);
        result.UnreadableRuns.ShouldBeEmpty();
        (result.FinishedLeftovers, result.TrimmedRuns, result.DeletedFiles).ShouldBe((0, 2, 1));
        (await h.ShowAsync()).ShouldBe(("keep x", "2"));

        // It goes with its chain, and is no problem then.
        await h.Chain.RefreshAsync();
        await CloseAsync(h, DaysAgo(100));
        result = await TrimAsync(h, new ScriptedTimeSource());
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeTrue();
    }

    // --- What keeps it from doing everything ---

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task DamagedRun_IsNamed_AndNothingExpiresFromThereOn_UntilItIsMovedAway(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await CloseAsync(h, DaysAgo(100));
        string key = BackupChainLayout.GetManifestKey(3);
        await h.Chain.ReplaceAsync(key, h.Chain.GetManifest(3)[..^1]);

        var result = await TrimAsync(h, null);
        (result.IsComplete, result.IsChainRemoved, result.TrimmedRuns, result.Chain.TrimmedThroughRun).ShouldBe((false, false, 2, 2));
        result.UnreadableRuns.Select(r => r.Run).ShouldBe([3L]);
        result.UnreadableRuns[0].Failure.ShouldBeOfType<InvalidDataException>();
        result.UnreadableLeftovers.ShouldBeEmpty();
        (await h.ShowAsync()).ShouldBe(("keep y", "3 4"));

        // An open chain goes on, and the file that was deleted in the run stays.
        await h.Chain.LoseAsync(key);
        await h.Chain.RefreshAsync();
        await h.Chain.SetInfoAsync(i => i with { Closing = null });
        result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        (await h.ShowAsync()).ShouldBe(("keep y", string.Empty));
        (await h.TryRestoreAsync(5, 4, null)).ShouldBe("live keep y; indeterminate ");

        // And a closed one goes whole.
        await h.Chain.RefreshAsync();
        await CloseAsync(h, DaysAgo(100));
        (await TrimAsync(h, null)).IsChainRemoved.ShouldBeTrue();
    }

    // Only an InvalidDataException says that a record is damaged, and can be moved away.
    [TestMethod]
    [DataRow("of another run", typeof(InvalidDataException))]
    [DataRow("of another chain", typeof(InvalidDataException))]
    [DataRow("not as the target says", typeof(InvalidDataException))]
    [DataRow("cannot be reached", typeof(BackupTargetException))]
    public async Task RecordThatCannotBeUsed_IsNamedWithTheReason(string what, Type expected)
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        string key = BackupChainLayout.GetManifestKey(3);

        if (what is "of another run")
        {
            await h.Chain.ReplaceAsync(key, h.Chain.GetManifest(4));
        }
        else if (what is "of another chain")
        {
            await h.Chain.ReplaceAsync(key, RestoreTestHarness.Write(RestoreTestHarness.Header(3), []));
        }
        else
        {
            var kind = what is "cannot be reached" ? BackupTargetErrorKind.Unreachable : BackupTargetErrorKind.Mismatch;
            ((FakeBackupTarget)h.Host.GetTarget()).Fail(new FakeBackupFailure(FakeBackupOperation.OpenRead, kind) { Key = key, Times = int.MaxValue });
        }

        var record = (await TrimAsync(h, null)).UnreadableRuns.ShouldHaveSingleItem();
        (record.Run, record.Failure.GetType()).ShouldBe((3, expected));
        record.Failure.Message.ShouldNotBeEmpty();
    }

    // Its backup ended between its manifest and chain.info. It is reported once it would have expired, and not without a time, and a closed chain goes with it.
    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task RunWhoseBackupDidNotFinish_IsReportedOnceItIsOldEnough(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        h.Chain.Times = run => TimesAt(DaysAgo(80));
        await h.Chain.ApplyAsync(5, "D keep", BackupTestApplyStep.ManifestCommitted);
        await GoByReferenceAsync(h);

        var result = await TrimAsync(h, null);
        (result.TimeNotValidated is null, result.RunHeldByUnfinishedBackup).ShouldBe((false, null));
        result = await TrimAsync(h, new ScriptedTimeSource());
        ShouldBeComplete(result);
        result.TrimmedRuns.ShouldBe(4);

        // With a shorter retention it is.
        await h.Chain.RefreshAsync();
        await h.Chain.SetInfoAsync(i => i.WithPolicyValues(new BackupPolicy(TimeSpan.FromDays(70), "target")));
        result = await TrimAsync(h, new ScriptedTimeSource());
        (result.IsComplete, result.RunHeldByUnfinishedBackup, result.TrimmedRuns).ShouldBe((false, 5, 0));
        (await h.ShowAsync()).ShouldBe(("keep", "5"));

        await CloseAsync(h, DaysAgo(75));
        result = await TrimAsync(h, new ScriptedTimeSource());
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeTrue();
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task PlanThatCannotBeRead_HoldsTheRuns_AndNotAClosedChain(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        await h.Chain.ApplyAsync(5, "D y", BackupTestApplyStep.PlanCommitted);
        await h.Chain.ReplaceAsync(BackupChainLayout.GetPlanKey(5), Encoding.UTF8.GetBytes("damaged"));

        var result = await TrimAsync(h, null);
        (result.IsComplete, result.RunHeldByUnfinishedBackup, result.TrimmedRuns, result.DeletedFiles).ShouldBe((false, 1, 0, 0));
        result.UnreadableRuns.ShouldBeEmpty();
        (await h.ShowAsync()).ShouldBe(("keep x y", "1 2 3 4"));

        await CloseAsync(h, DaysAgo(100));
        result = await TrimAsync(h, null);
        ShouldBeComplete(result);
        result.IsChainRemoved.ShouldBeTrue();
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ObjectThatCannotBeDeleted_IsCounted_WithTheReason_AndTriedAgain(string kind)
    {
        // Elsewhere a file that is open is deleted all the same.
        if (kind is "file system" && !OperatingSystem.IsWindows())
            return;

        await using var h = NewHarness(kind);
        h.Chain.SetGroup("x", ("$main.txt", "content of x"), ("thumb.png", "a variant"));
        await ArrangeAsync(h);
        string key = h.Chain.KeyOf("x", "$main.txt");

        using (HoldUndeletable(h, key))
        {
            var result = await TrimAsync(h, null, GetImpatientTarget(h));
            (result.IsComplete, result.FailedDeletions, result.TrimmedRuns, result.DeletedFiles).ShouldBe((false, 1, 4, 1));
            result.TrimmedBytes.ShouldBe((2 * ContentLength) + 9);
            result.FirstDeletionFailure!.Message.ShouldContain(key);
            result.FirstDeletionFailure.InnerException.ShouldBeOfType<BackupTargetException>().Kind.ShouldBe(result.FirstDeletionFailure.Kind);
            (await h.ShowAsync()).ShouldBe(("keep x", "2"));
        }

        var next = await TrimAsync(h, null);
        ShouldBeComplete(next);
        (next.FinishedLeftovers, next.DeletedFiles, next.TrimmedBytes).ShouldBe((1, 1, 0));
        (await h.ShowAsync()).ShouldBe(("keep", string.Empty));
    }

    // --- Warnings ---

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ClockThatIsBehindARun_IsAWarning(string kind)
    {
        await using var h = NewHarness(kind);
        h.Chain.Times = run => TimesAt(DaysAgo(-run));
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2, "D x");

        var result = await TrimAsync(h, null);
        (result.IsComplete, result.IsClockBehindChain, result.TrimmedRuns).ShouldBe((true, true, 0));
    }

    // Both can be off by an hour, so up to two hours are nothing to report.
    [TestMethod]
    [DataRow("fake", 150, false)]
    [DataRow("fake", 180, true)]
    [DataRow("file system", 180, true)]
    public async Task RunThatIsLaterThanTheClose_KeepsTheChain_AndIsAWarningIfItIsMuchLater(string kind, int minutesAfterClose, bool isReported)
    {
        await using var h = NewHarness(kind);
        var closed = DaysAgo(90).AddMinutes(-150);
        h.Chain.Times = run => TimesAt(run is 2 ? closed.AddMinutes(minutesAfterClose - (isReported ? 0 : 31)) : DaysAgo(200));
        await h.Chain.BaseAsync(1, ["x"]);
        await h.Chain.ApplyAsync(2);
        await CloseAsync(h, closed);

        var result = await TrimAsync(h, null);
        (result.IsComplete, result.IsChainRemoved).ShouldBe((true, false));
        (result.TimeThatKeepsChain?.UtcDateTime).ShouldBe(isReported ? h.Chain.Times(2).SealedAt : null);
    }

    // --- What fails ---

    [TestMethod]
    public async Task TargetThatTrimsItself_IsRefused_AndNothingIsDone()
    {
        await using var h = new BackupTrimTestHarness(new FakeBackupTargetTestHost(new FakeBackupTarget(1) { IsTrimmingItself = true }, null));
        await ArrangeAsync(h);
        await GoByReferenceAsync(h);
        await LeaveInterruptedTrimAsync(h);
        string[] before = await h.Chain.GetSnapshotAsync();
        var source = new ScriptedTimeSource();

        (await Should.ThrowAsync<NotSupportedException>(() => TrimAsync(h, source))).Message.ShouldContain("trims its chains by itself");
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
        source.Calls.ShouldBe(0);
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ChainThatAWriterHolds_IsRefused_AndNotChanged(string kind)
    {
        await using var h = NewHarness(kind);
        await ArrangeAsync(h);
        string[] before = await h.Chain.GetSnapshotAsync();

        await using (await h.Host.GetTarget().OpenWriterAsync(h.Chain.Address, BackupChainOpenMode.Existing, Token))
        {
            (await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(h, null))).Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
            (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
        }

        (await TrimAsync(h, null)).TrimmedRuns.ShouldBe(4);
    }

    // Where a target cannot tell whether the holder has ended, the call waits for as long as that takes. A holder that goes on keeps it.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LeaseWithAPeriod_IsWaitedForOnce(bool isHolderAlive)
    {
        var time = new ManualTimeProvider(_now);
        var target = new FakeBackupTarget(1, time) { LeasePeriod = TimeSpan.FromMinutes(1) };
        await using var h = new BackupTrimTestHarness(new FakeBackupTargetTestHost(target, time));
        await ArrangeAsync(h);
        var holder = await target.OpenWriterAsync(h.Chain.Address, BackupChainOpenMode.Existing, Token);

        if (!isHolderAlive)
            target.CrashWriter(h.Chain.Address);

        var trim = FileRepoBackup.TrimCoreAsync(target, h.Chain.Address, null, ReferenceTimeValidation.Shared, time.ManualTimers, Token);
        await RepoOwnerTestHarness.WaitUntilAsync(() => time.ManualTimersSet is 1);
        time.Advance(TimeSpan.FromMinutes(1));
        trim.IsCompleted.ShouldBeFalse();
        time.Advance(BackupChainLease.Margin);

        if (isHolderAlive)
        {
            (await Should.ThrowAsync<BackupTargetException>(() => trim.WaitAsync(RepoOwnerTestHarness.Timeout, Token))).Kind.ShouldBe(BackupTargetErrorKind.LeaseHeld);
            await holder.DisposeAsync();
        }
        else
        {
            (await trim.WaitAsync(RepoOwnerTestHarness.Timeout, Token)).TrimmedRuns.ShouldBe(4);
        }
    }

    [TestMethod]
    [DataRow("fake")]
    [DataRow("file system")]
    public async Task ChainThatIsNotThere_OrCannotBeRead_Fails_AndChangesNothing(string kind)
    {
        await using var h = NewHarness(kind);
        var failure = await Should.ThrowAsync<BackupTargetException>(() => TrimAsync(h, null));
        failure.Kind.ShouldBe(BackupTargetErrorKind.NotFound);
        failure.Message.ShouldContain(h.Chain.Address.ToString());
        (await FileRepoBackup.ListChainsAsync(h.Host.GetTarget(), null, Token).AnyAsync(Token)).ShouldBeFalse();

        await ArrangeAsync(h);

        await ShouldFailAsync<InvalidDataException>("version=1\n");
        await ShouldFailAsync<NotSupportedException>("version=2\n");

        async Task ShouldFailAsync<T>(string info) where T : Exception
        {
            await h.Chain.ReplaceAsync(BackupChainLayout.ChainInfoFileKey, Encoding.UTF8.GetBytes(info));
            string[] before = await h.Chain.GetSnapshotAsync();

            // As it is listed, without a description.
            var listed = await FileRepoBackup.ListChainsAsync(h.Host.GetTarget(), null, Token).SingleAsync(Token);
            await Should.ThrowAsync<T>(() => FileRepoBackup.TrimChainAsync(h.Host.GetTarget(), listed, null, Token));
            (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
        }
    }

    [TestMethod]
    public async Task ArgumentsThatAreMissing_AndACancelledToken_AreRefused()
    {
        await using var h = NewHarness("fake");
        await ArrangeAsync(h);
        string[] before = await h.Chain.GetSnapshotAsync();

        Should.Throw<ArgumentNullException>(() => { _ = FileRepoBackup.TrimChainAsync(null!, h.Chain.Description, null, Token); }).ParamName.ShouldBe("target");
        Should.Throw<ArgumentNullException>(() => { _ = FileRepoBackup.TrimChainAsync(h.Host.GetTarget(), null!, null, Token); }).ParamName.ShouldBe("chain");

        await Should.ThrowAsync<OperationCanceledException>(
            () => FileRepoBackup.TrimChainAsync(h.Host.GetTarget(), h.Chain.Description, null, new CancellationToken(true)));

        // While it waits for the source.
        await GoByReferenceAsync(h);
        before = await h.Chain.GetSnapshotAsync();
        using var cancellation = new CancellationTokenSource();
        var source = new ScriptedTimeSource();
        var held = source.Hold();
        var trim = FileRepoBackup.TrimChainAsync(h.Host.GetTarget(), h.Chain.Description, source, cancellation.Token);
        await source.Asked.WaitAsync(RepoOwnerTestHarness.Timeout, Token);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => trim.WaitAsync(RepoOwnerTestHarness.Timeout, Token));
        held.SetResult(TimeSpan.Zero);
        (await h.Chain.GetSnapshotAsync()).ShouldBe(before);
    }

    // --- Helpers ---

    private static BackupTrimTestHarness NewHarness(string kind) => new(BackupTrimTestHarness.NewHost(kind));

    private static DateTime DaysAgo(double days) => _now.AddDays(-days);

    private static BackupRunTimes TimesAt(DateTime sealedAt) => new(
        sealedAt.AddMinutes(-2), sealedAt.AddMinutes(-1), sealedAt, BackupTimeValidation.ReferenceSource);

    private Task<BackupChainTrimResult> TrimAsync(BackupTrimTestHarness h, IReferenceTimeSource? source, BackupTarget? target = null)
    {
        return FileRepoBackup.TrimChainAsync(target ?? h.Host.GetTarget(), h.Chain.Description, source, Token);
    }

    // Four runs that have all expired, of which the second deleted x and the third y. The chain goes by the system clock.
    private static async Task ArrangeAsync(BackupTrimTestHarness h)
    {
        h.Chain.Times = run => TimesAt(DaysAgo(200).AddHours(run));
        await h.Chain.BaseAsync(1, ["keep", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D y");
        await h.Chain.ApplyAsync(4);
    }

    private static Task GoByReferenceAsync(BackupTrimTestHarness h, TimeSpan? allowedOffset = null)
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(90), "target") { AllowedClockOffset = allowedOffset ?? TimeSpan.FromMinutes(5) };
        return h.Chain.SetInfoAsync(i => i.WithPolicyValues(policy));
    }

    private static Task CloseAsync(BackupTrimTestHarness h, DateTime? time)
    {
        return h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(i.AsOf?.Run, time) });
    }

    // As a trim that ended right after it had said that the chain is trimmed through the second run.
    private static Task LeaveInterruptedTrimAsync(BackupTrimTestHarness h) => h.Chain.SetInfoAsync(
        i => i with { TrimmedThrough = new BackupRunBound(2, h.Chain.Times(2).ReadTo), Bytes = i.Bytes - ContentLength });

    private static void ShouldBeComplete(BackupChainTrimResult result)
    {
        result.TimeNotValidated.ShouldBeNull();
        result.UnreadableRuns.ShouldBeEmpty();
        result.UnreadableLeftovers.ShouldBeEmpty();
        (result.RunHeldByUnfinishedBackup, result.FailedDeletions, result.FirstDeletionFailure).ShouldBe((null, 0, null));
        (result.IsClockBehindChain, result.TimeThatKeepsChain).ShouldBe((false, null));
        result.IsComplete.ShouldBeTrue();
    }

    // A target that does not wait for long for a file that the test holds open.
    private static BackupTarget GetImpatientTarget(BackupTrimTestHarness h) => h.Host is FileSystemBackupTargetTestHost host
        ? new FileSystemBackupTarget(host.Directory) { AccessWait = TimeSpan.FromMilliseconds(100) }
        : h.Host.GetTarget();

    private static IDisposable HoldUnreadable(BackupTrimTestHarness h, string key)
    {
        return Hold(h, key, FileShare.None, new FakeBackupFailure(FakeBackupOperation.OpenRead, BackupTargetErrorKind.Unreachable) { Key = key, Times = int.MaxValue });
    }

    private static IDisposable HoldUndeletable(BackupTrimTestHarness h, string key)
    {
        return Hold(
            h, key, FileShare.Read, new FakeBackupFailure(FakeBackupOperation.DeleteKey, BackupTargetErrorKind.AccessDenied) { Key = key, Times = int.MaxValue });
    }

    private static IDisposable Hold(BackupTrimTestHarness h, string key, FileShare share, FakeBackupFailure failure)
    {
        if (h.Host is FileSystemBackupTargetTestHost host)
        {
            var file = host.Directory.CombineFile($"{h.Chain.Address}/{key}", PathFormat.Universal, PathOptions.None);
            return new FileStream(file.PathExport, FileMode.Open, FileAccess.Read, share);
        }

        var target = (FakeBackupTarget)h.Host.GetTarget();
        target.Fail(failure);

        return new BackupTargetTestScope(() => target.Stop(failure));
    }
}
